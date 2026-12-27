import Foundation
import Network
import CryptoKit

public enum TransferError: Error, Equatable, Sendable {
    case invalidFileCount(Int)
    case fileNotFound(String)
    case itemSizeExceeded(String, Int64)
    case batchSizeExceeded(Int64)
    case peerDisconnected
    case bootstrapRejected(String)
    case offerRejected
    case recipientRejected
    case verificationFailed(String)
    case protocolViolation(String)
    case cancelled
    case timedOut
    case busy
    case insufficientStorage
    case limitExceeded(String)
    case identityChanged
    case untrustedPeer
}

public struct TransferItemInfo: Sendable, Equatable {
    public let itemId: String
    public let name: String
    public let sizeBytes: Int64
    public let relativePath: String

    public init(itemId: String, name: String, sizeBytes: Int64, relativePath: String) {
        self.itemId = itemId
        self.name = name
        self.sizeBytes = sizeBytes
        self.relativePath = relativePath
    }
}

/// Profile 1 production transfer engine for Apple platforms (iOS, iPadOS, macOS).
/// Strictly complies with framing, quarantine staging, independent receiver SHA-256 verification,
/// atomic commits, and mutual consent.
public final class GlideTransferEngine: @unchecked Sendable {
    public static let shared = GlideTransferEngine()

    public static let maxItemBytes: Int64 = 68_719_476_736 // 64 GiB
    public static let maxBatchBytes: Int64 = 274_877_906_944 // 256 GiB
    public static let maxBatchFiles = 1_000
    public static let maxOfferPageItems = 32
    public static let streamChunkBytes = 65_520

    public let historyStore: PersistentHistoryStore
    public let trustStore: PersistentTrustStore
    public let enablePackStreaming: Bool
    private let sessionLock = NSLock()
    private var activeSessionId: String?

    public init(storageDirectory: URL? = nil, enablePackStreaming: Bool = true) {
        self.historyStore = PersistentHistoryStore(storageDirectory: storageDirectory)
        self.trustStore = PersistentTrustStore(storageDirectory: storageDirectory)
        self.enablePackStreaming = enablePackStreaming
    }

    private final class ProgressPacer: @unchecked Sendable {
        private static let minIntervalNs: UInt64 = 200_000_000 // 5 Hz
        private let lock = NSLock()
        private let callback: (@Sendable (Double, Int64, Int64, String) -> Void)?
        private var lastEmitNs: UInt64 = 0
        private var hasEmitted = false
        private var lastFraction: Double = 0.0

        init(callback: (@Sendable (Double, Int64, Int64, String) -> Void)?) {
            self.callback = callback
        }

        func emit(bytesDone: Int64, totalBytes: Int64, itemName: String, force: Bool = false) {
            guard let callback else { return }
            let rawFraction = totalBytes > 0 ? Double(bytesDone) / Double(totalBytes) : 1.0
            let clamped = min(1.0, max(0.0, rawFraction))
            let nowNs = DispatchTime.now().uptimeNanoseconds

            let shouldEmit: Bool
            let emitFraction: Double
            lock.lock()
            if !hasEmitted || force || (nowNs &- lastEmitNs) >= Self.minIntervalNs {
                hasEmitted = true
                lastEmitNs = nowNs
                emitFraction = max(lastFraction, clamped)
                lastFraction = emitFraction
                shouldEmit = true
            } else {
                shouldEmit = false
                emitFraction = lastFraction
            }
            lock.unlock()

            if shouldEmit {
                callback(emitFraction, bytesDone, totalBytes, itemName)
            }
        }
    }

    private final class FilePackByteSource: PackByteSource, @unchecked Sendable {
        private let url: URL
        private let lock = NSLock()
        private var handle: FileHandle?
        private var closed = false

        init(url: URL) {
            self.url = url
        }

        func read(maxLength: Int) async throws -> Data {
            lock.lock()
            if closed {
                lock.unlock()
                return Data()
            }
            if handle == nil {
                do {
                    handle = try FileHandle(forReadingFrom: url)
                } catch {
                    lock.unlock()
                    throw error
                }
            }
            let activeHandle = handle
            lock.unlock()

            let chunk = try activeHandle?.read(upToCount: maxLength) ?? Data()
            if chunk.isEmpty {
                close()
            }
            return chunk
        }

        func close() {
            lock.lock()
            if !closed {
                closed = true
                let h = handle
                handle = nil
                lock.unlock()
                try? h?.close()
            } else {
                lock.unlock()
            }
        }
    }

    private actor LanPackRecordWriter: PackByteSink {
        private let channel: LanRecordChannel
        private let bulkRef: UUID
        private let maxChunkBytes: Int
        private var buffer = Data()

        init(channel: LanRecordChannel, bulkRef: UUID, maxChunkBytes: Int = GlideTransferEngine.streamChunkBytes) {
            self.channel = channel
            self.bulkRef = bulkRef
            self.maxChunkBytes = min(max(4_096, maxChunkBytes), GlideTransferEngine.streamChunkBytes)
            self.buffer.reserveCapacity(self.maxChunkBytes)
        }

        func write(_ data: Data) async throws {
            var offset = 0
            let total = data.count
            while offset < total {
                let space = maxChunkBytes - buffer.count
                let take = min(space, total - offset)
                let startIdx = data.index(data.startIndex, offsetBy: offset)
                let endIdx = data.index(startIdx, offsetBy: take)
                buffer.append(data[startIdx..<endIdx])
                offset += take
                if buffer.count == maxChunkBytes {
                    try await flushBuffer()
                }
            }
        }

        func flush() async throws {
            try await flushBuffer()
            try await channel.flushPendingWrites()
        }

        private func flushBuffer() async throws {
            guard !buffer.isEmpty else { return }
            let encoded = try LanRecordCodec.encode(.data(bulkRef: bulkRef, chunk: buffer))
            buffer.removeAll(keepingCapacity: true)
            try await channel.enqueueDataFrame(encoded)
        }
    }

    private actor LanPackRecordReader: PackByteSource {
        private let channel: LanRecordChannel
        private let bulkRef: UUID
        private let expectedStreamBytes: Int64
        private var totalRead: Int64 = 0
        private var buffered = Data()
        private var bufferedOffset = 0
        private var streamEnded = false

        init(channel: LanRecordChannel, bulkRef: UUID, expectedStreamBytes: Int64) {
            self.channel = channel
            self.bulkRef = bulkRef
            self.expectedStreamBytes = expectedStreamBytes
        }

        func read(maxLength: Int) async throws -> Data {
            guard maxLength > 0 else { return Data() }
            while bufferedOffset >= buffered.count {
                buffered = Data()
                bufferedOffset = 0
                if streamEnded {
                    return Data()
                }
                let record = try await channel.readRecord()
                switch record {
                case .data(let dataRef, let chunk):
                    guard dataRef == bulkRef else {
                        throw TransferError.protocolViolation("BulkRef mismatch in packed DATA record")
                    }
                    let (nextTotal, overflow) = totalRead.addingReportingOverflow(Int64(chunk.count))
                    guard !overflow, nextTotal <= expectedStreamBytes else {
                        throw TransferError.protocolViolation("Packed stream exceeded declared packedStreamBytes")
                    }
                    totalRead = nextTotal
                    if !chunk.isEmpty {
                        buffered = chunk
                        bufferedOffset = 0
                    }

                case .streamEnd(let endRef, let actualBytes):
                    guard endRef == bulkRef else {
                        throw TransferError.protocolViolation("BulkRef mismatch in packed STREAM_END record")
                    }
                    guard Int64(actualBytes) == totalRead && totalRead == expectedStreamBytes else {
                        throw TransferError.protocolViolation(
                            "Packed STREAM_END byte count mismatch: got \(actualBytes), read \(totalRead), expected \(expectedStreamBytes)"
                        )
                    }
                    streamEnded = true
                    return Data()

                default:
                    throw TransferError.protocolViolation("Unexpected record during packed data stream")
                }
            }

            let take = min(maxLength, buffered.count - bufferedOffset)
            let startIdx = buffered.index(buffered.startIndex, offsetBy: bufferedOffset)
            let endIdx = buffered.index(startIdx, offsetBy: take)
            let result = Data(buffered[startIdx..<endIdx])
            bufferedOffset += take
            if bufferedOffset >= buffered.count {
                buffered = Data()
                bufferedOffset = 0
            }
            return result
        }
    }

    private final class PackStagerBox {
        var current: QuarantineStagingStore?
        var verifiedCount = 0
        var verifiedBytes: Int64 = 0
    }

    private func tryAcquireSession(_ id: String) -> Bool {
        sessionLock.lock()
        defer { sessionLock.unlock() }
        if activeSessionId != nil { return false }
        activeSessionId = id
        return true
    }

    private func releaseSession(_ id: String) {
        sessionLock.lock()
        defer { sessionLock.unlock() }
        if activeSessionId == id {
            activeSessionId = nil
        }
    }

    /// Responds to a second Profile 2 connection without disturbing the active session.
    public static func rejectBusyConnection(_ connection: NWConnection) async {
        let channel = LanRecordChannel(connection: connection)
        let deadline = Task {
            try? await Task.sleep(nanoseconds: 3_000_000_000)
            if !Task.isCancelled { connection.cancel() }
        }
        do {
            if try await channel.inspectSessionPreamble() == .profile2Gld2 {
                let data = try await channel.readProfile2MessageData()
                let open = try JSONDecoder().decode(Profile2SessionOpen.self, from: data)
                let response = Profile2SessionOpenAck(
                    sessionId: open.sessionId, accepted: false, errorCode: "BUSY")
                try await channel.writeProfile2Message(response)
            }
        } catch {
            // A busy listener has no transfer state to report for malformed sessions.
        }
        deadline.cancel()
        await channel.close()
    }

    // MARK: - Sender Outbound Flow (SendAsync -> remote Receiver listener)

    public func sendFiles(
        fileUrls: [URL],
        to invitation: LanInvitation,
        localDeviceName: String = "",
        onProgress: (@Sendable (Double, Int64, Int64, String) -> Void)? = nil
    ) async throws -> Int {
        guard !fileUrls.isEmpty else {
            throw TransferError.invalidFileCount(0)
        }
        guard fileUrls.count <= Self.maxBatchFiles else {
            throw TransferError.invalidFileCount(fileUrls.count)
        }

        var totalBatchBytes: Int64 = 0
        for url in fileUrls {
            guard FileManager.default.fileExists(atPath: url.path) else {
                throw TransferError.fileNotFound(url.path)
            }
            let attrs = try FileManager.default.attributesOfItem(atPath: url.path)
            guard let sizeNum = attrs[.size] as? NSNumber else {
                throw TransferError.fileNotFound(url.path)
            }
            let size = sizeNum.int64Value
            guard size >= 0 && size <= Self.maxItemBytes else {
                throw TransferError.itemSizeExceeded(url.lastPathComponent, size)
            }
            let (nextTotal, overflow) = totalBatchBytes.addingReportingOverflow(size)
            guard !overflow && nextTotal <= Self.maxBatchBytes else {
                throw TransferError.batchSizeExceeded(nextTotal)
            }
            totalBatchBytes = nextTotal
        }

        guard !invitation.isExpired() else {
            throw TransferError.protocolViolation("Invitation has expired.")
        }
        guard invitation.invitationHash.count == 64 else {
            throw TransferError.protocolViolation("Invitation hash must be 64 characters.")
        }

        let client = GlideNetworkClient()
        var connectedChannel: LanRecordChannel?
        var lastError: Error?

        for endpoint in invitation.endpoints {
            do {
                connectedChannel = try await client.connect(
                    host: endpoint.address,
                    port: UInt16(endpoint.port),
                    expectedSpkiSha256Hex: invitation.spkiSha256,
                    timeoutSeconds: 3.0
                )
                break
            } catch {
                lastError = error
            }
        }

        guard let channel = connectedChannel else {
            throw lastError ?? TransferError.peerDisconnected
        }

        return try await runSenderSession(
            channel: channel,
            fileUrls: fileUrls,
            totalBatchBytes: totalBatchBytes,
            invitation: invitation,
            localDeviceName: localDeviceName,
            isHostedSender: false,
            onConfirmRecipient: nil,
            onProgress: onProgress
        )
    }

    // MARK: - Receiver Inbound Flow from Invitation (ReceiveFromInvitationAsync -> hosted sender)

    public func receiveFromInvitation(
        invitation: LanInvitation,
        destinationDirectory: URL,
        localDeviceName: String = "",
        onConsent: @escaping @Sendable (String, Int, Int64) async -> Bool,
        onProgress: (@Sendable (Double, Int64, Int64, String) -> Void)? = nil
    ) async throws -> Int {
        guard !invitation.isExpired() else {
            throw TransferError.protocolViolation("Invitation has expired.")
        }
        guard invitation.invitationHash.count == 64 else {
            throw TransferError.protocolViolation("Invitation hash must be 64 characters.")
        }

        let client = GlideNetworkClient()
        var connectedChannel: LanRecordChannel?
        var lastError: Error?

        for endpoint in invitation.endpoints {
            do {
                connectedChannel = try await client.connect(
                    host: endpoint.address,
                    port: UInt16(endpoint.port),
                    expectedSpkiSha256Hex: invitation.spkiSha256,
                    timeoutSeconds: 3.0
                )
                break
            } catch {
                lastError = error
            }
        }

        guard let channel = connectedChannel else {
            throw lastError ?? TransferError.peerDisconnected
        }

        return try await runReceiverSession(
            channel: channel,
            invitation: invitation,
            authority: nil,
            destinationDirectory: destinationDirectory,
            localDeviceName: localDeviceName,
            isConnectingToHostedSender: true,
            onConsent: onConsent,
            onProgress: onProgress
        )
    }

    // MARK: - Listener Inbound Receive Dispatch (Accepted socket on receiver listener)

    public func receiveInboundConnection(
        connection: NWConnection,
        authority: LanInvitationAuthority,
        destinationDirectory: URL,
        localDeviceName: String = "",
        onConsent: @escaping @Sendable (String, Int, Int64) async -> Bool,
        onProgress: (@Sendable (Double, Int64, Int64, String) -> Void)? = nil
    ) async throws -> Int {
        let channel = LanRecordChannel(connection: connection)
        return try await receiveInboundChannel(
            channel: channel, authority: authority,
            destinationDirectory: destinationDirectory,
            localDeviceName: localDeviceName, onConsent: onConsent,
            onProgress: onProgress)
    }

    public func receiveInboundChannel(
        channel: LanRecordChannel,
        authority: LanInvitationAuthority,
        destinationDirectory: URL,
        localDeviceName: String = "",
        onConsent: @escaping @Sendable (String, Int, Int64) async -> Bool,
        onProgress: (@Sendable (Double, Int64, Int64, String) -> Void)? = nil
    ) async throws -> Int {
        return try await runReceiverSession(
            channel: channel,
            invitation: nil,
            authority: authority,
            destinationDirectory: destinationDirectory,
            localDeviceName: localDeviceName,
            isConnectingToHostedSender: false,
            onConsent: onConsent,
            onProgress: onProgress
        )
    }

    // MARK: - Listener Hosted Send Dispatch (Accepted socket on hosted sender listener)

    public func sendHostedInboundConnection(
        connection: NWConnection,
        authority: LanInvitationAuthority,
        fileUrls: [URL],
        localDeviceName: String = "",
        onConfirmRecipient: @escaping @Sendable (String) async -> Bool,
        onProgress: (@Sendable (Double, Int64, Int64, String) -> Void)? = nil
    ) async throws -> Int {
        var totalBatchBytes: Int64 = 0
        for url in fileUrls {
            let attrs = try FileManager.default.attributesOfItem(atPath: url.path)
            guard let sizeNum = attrs[.size] as? NSNumber else {
                throw TransferError.fileNotFound(url.path)
            }
            let size = sizeNum.int64Value
            let (nextTotal, overflow) = totalBatchBytes.addingReportingOverflow(size)
            guard !overflow && nextTotal <= Self.maxBatchBytes else {
                throw TransferError.batchSizeExceeded(nextTotal)
            }
            totalBatchBytes = nextTotal
        }

        let channel = LanRecordChannel(connection: connection)
        return try await runSenderSession(
            channel: channel,
            fileUrls: fileUrls,
            totalBatchBytes: totalBatchBytes,
            invitation: nil,
            authority: authority,
            localDeviceName: localDeviceName,
            isHostedSender: true,
            onConfirmRecipient: onConfirmRecipient,
            onProgress: onProgress
        )
    }

    // MARK: - Trusted Reconnect Outbound Flow (TRUSTED_SEND -> saved peer without fresh invitation)

    public func sendFilesToTrustedPeer(
        fileUrls: [URL],
        peerFingerprintHex: String,
        endpoints: [LanEndpoint],
        expectedPresenceId: String? = nil,
        localDeviceName: String = "",
        localPlatform: String = "macos",
        onProgress: (@Sendable (Double, Int64, Int64, String) -> Void)? = nil
    ) async throws -> Int {
        try await sendFilesToTrustedPeer(
            fileUrls: fileUrls, peerFingerprintHex: peerFingerprintHex,
            candidates: endpoints.map { TrustedEndpointCandidate(endpoint: $0, presenceId: expectedPresenceId) },
            localDeviceName: localDeviceName, localPlatform: localPlatform,
            onProgress: onProgress)
    }

    public func sendFilesToTrustedPeer(
        fileUrls: [URL],
        peerFingerprintHex: String,
        candidates: [TrustedEndpointCandidate],
        localDeviceName: String = "",
        localPlatform: String = "macos",
        onProgress: (@Sendable (Double, Int64, Int64, String) -> Void)? = nil
    ) async throws -> Int {
        guard !fileUrls.isEmpty else {
            throw TransferError.invalidFileCount(0)
        }
        guard fileUrls.count <= Self.maxBatchFiles else {
            throw TransferError.invalidFileCount(fileUrls.count)
        }
        guard let enrolledPeer = trustStore.getPeer(fingerprintHex: peerFingerprintHex) else {
            throw TransferError.identityChanged
        }
        guard !candidates.isEmpty else {
            throw TransferError.peerDisconnected
        }

        var totalBatchBytes: Int64 = 0
        for url in fileUrls {
            guard FileManager.default.fileExists(atPath: url.path) else {
                throw TransferError.fileNotFound(url.path)
            }
            let attrs = try FileManager.default.attributesOfItem(atPath: url.path)
            guard let sizeNum = attrs[.size] as? NSNumber else {
                throw TransferError.fileNotFound(url.path)
            }
            let size = sizeNum.int64Value
            guard size >= 0 && size <= Self.maxItemBytes else {
                throw TransferError.itemSizeExceeded(url.lastPathComponent, size)
            }
            let (nextTotal, overflow) = totalBatchBytes.addingReportingOverflow(size)
            guard !overflow && nextTotal <= Self.maxBatchBytes else {
                throw TransferError.batchSizeExceeded(nextTotal)
            }
            totalBatchBytes = nextTotal
        }

        let client = GlideNetworkClient()
        var lastError: Error?
        var authenticated: (LanRecordChannel, String)?
        for candidate in candidates.prefix(TrustedEndpointResolver.maximumCandidates) {
            let endpoint = candidate.endpoint
            guard let port = UInt16(exactly: endpoint.port), port > 0,
                  !endpoint.address.isEmpty else { continue }
            var channel: LanRecordChannel?
            do {
                let connected = try await client.connect(
                    host: endpoint.address,
                    port: port,
                    expectedSpkiSha256Hex: nil,
                    timeoutSeconds: 3.0
                )
                channel = connected
                let sessionId = try await openTrustedSession(
                    channel: connected, enrolledPeer: enrolledPeer,
                    expectedPresenceId: candidate.presenceId,
                    localDeviceName: localDeviceName, localPlatform: localPlatform)
                authenticated = (connected, sessionId)
                break
            } catch TransferError.identityChanged {
                if let channel { await channel.close() }
                lastError = TransferError.identityChanged
            } catch TransferError.untrustedPeer {
                if let channel { await channel.close() }
                lastError = TransferError.identityChanged
            } catch TransferError.busy {
                if let channel { await channel.close() }
                lastError = TransferError.busy
            } catch {
                if let channel { await channel.close() }
                lastError = error
            }
        }
        guard let (channel, sessionId) = authenticated else {
            throw lastError ?? TransferError.peerDisconnected
        }
        // Once authenticated, never retry another endpoint: the offer may reach the receiver.
        return try await runSenderSession(
            channel: channel, fileUrls: fileUrls,
            totalBatchBytes: totalBatchBytes, invitation: nil,
            authority: nil, localDeviceName: localDeviceName,
            isHostedSender: false,
            preEstablishedTrustedSessionId: sessionId,
            trustedPeer: enrolledPeer, onConfirmRecipient: nil,
            onProgress: onProgress)
    }

    private func openTrustedSession(
        channel: LanRecordChannel,
        enrolledPeer: PersistentTrustedPeer,
        expectedPresenceId: String?,
        localDeviceName: String,
        localPlatform: String
    ) async throws -> String {
        let sessionId = UUID().uuidString.lowercased()
        let localSpki = try KeychainIdentityManager.shared.getPublicKeySpkiData()
        var nonceBytes = [UInt8](repeating: 0, count: 32)
        for i in 0..<32 { nonceBytes[i] = UInt8.random(in: 0...255) }

        let openMsg = Profile2SessionOpen(
            sessionId: sessionId,
            purpose: Profile2Constants.purposeTrustedSend,
            authMethod: Profile2Constants.authMethodIdentityV1,
            initiatorNonce: InvitationCodec.toUnpaddedBase64Url(Data(nonceBytes)),
            initiatorDeviceName: localDeviceName.isEmpty ? "Apple Device" : localDeviceName,
            initiatorPlatform: localPlatform,
            initiatorIdentityPublicKey: InvitationCodec.toUnpaddedBase64Url(localSpki),
            expectedPresenceId: expectedPresenceId,
            expectedPeerIdentityFingerprint: enrolledPeer.fingerprintHex
        )

        try await channel.writeGld2Preamble()
        try await channel.writeProfile2Message(openMsg)

        let ackData = try await channel.readProfile2MessageData()
        let ack = try JSONDecoder().decode(Profile2SessionOpenAck.self, from: ackData)
        guard ack.sessionId == sessionId else {
            throw TransferError.protocolViolation("SessionId mismatch in SESSION_OPEN_ACK")
        }
        if !ack.accepted {
            if ack.errorCode == "BUSY" {
                throw TransferError.busy
            }
            if ack.errorCode == "IDENTITY_CHANGED" || ack.errorCode == "UNTRUSTED_PEER" || ack.errorCode == "AUTH_FAILED" {
                throw TransferError.identityChanged
            }
            throw TransferError.bootstrapRejected(ack.errorCode ?? "REJECTED")
        }

        guard let respKeyB64 = ack.responderIdentityPublicKey,
              let respKeyDer = try? InvitationCodec.fromUnpaddedBase64Url(respKeyB64) else {
            throw TransferError.identityChanged
        }
        let respFp = SHA256.hash(data: respKeyDer).map { String(format: "%02x", $0) }.joined()
        let respHex = respKeyDer.map { String(format: "%02x", $0) }.joined()
        guard respFp == enrolledPeer.fingerprintHex && respHex == enrolledPeer.publicKeyDerHex else {
            throw TransferError.identityChanged
        }
        return sessionId
    }

    // MARK: - Trusted Reconnect Inbound Receive Dispatch (TRUSTED_SEND on listener)

    public func receiveTrustedInboundConnection(
        channel: LanRecordChannel,
        open: Profile2SessionOpen,
        destinationDirectory: URL,
        localDeviceName: String = "",
        localPlatform: String = "macos",
        currentPresenceId: String? = nil,
        onConsent: @escaping @Sendable (String, Int, Int64) async -> Bool,
        onProgress: (@Sendable (Double, Int64, Int64, String) -> Void)? = nil
    ) async throws -> Int {
        guard open.purpose == Profile2Constants.purposeTrustedSend,
              open.authMethod == Profile2Constants.authMethodIdentityV1,
              open.v == Profile2Constants.wireVersion,
              open.type == "SESSION_OPEN" else {
            let ack = Profile2SessionOpenAck(
                sessionId: open.sessionId,
                accepted: false,
                errorCode: "PROTOCOL_ORDER",
                message: "Invalid session purpose for TRUSTED_SEND",
                responderDeviceName: localDeviceName.isEmpty ? "Apple Receiver" : localDeviceName
            )
            try? await channel.writeProfile2Message(ack)
            await channel.close()
            throw TransferError.protocolViolation("Invalid session purpose for TRUSTED_SEND")
        }

        if let expected = open.expectedPresenceId {
            guard let currentPresenceId, expected == currentPresenceId else {
                let rejection = Profile2SessionOpenAck(
                    sessionId: open.sessionId, accepted: false,
                    errorCode: "STALE_PRESENCE")
                try? await channel.writeProfile2Message(rejection)
                await channel.close()
                throw TransferError.bootstrapRejected("STALE_PRESENCE")
            }
        }

        guard let initSpki = try? InvitationCodec.fromUnpaddedBase64Url(open.initiatorIdentityPublicKey) else {
            let ack = Profile2SessionOpenAck(
                sessionId: open.sessionId,
                accepted: false,
                errorCode: "AUTH_FAILED",
                message: "Identity changed — pair again",
                responderDeviceName: localDeviceName.isEmpty ? "Apple Receiver" : localDeviceName
            )
            try? await channel.writeProfile2Message(ack)
            await channel.close()
            throw TransferError.untrustedPeer
        }

        let initFp = SHA256.hash(data: initSpki).map { String(format: "%02x", $0) }.joined()
        let initHex = initSpki.map { String(format: "%02x", $0) }.joined()
        guard let enrolledSender = trustStore.getPeer(fingerprintHex: initFp),
              enrolledSender.publicKeyDerHex == initHex else {
            let ack = Profile2SessionOpenAck(
                sessionId: open.sessionId,
                accepted: false,
                errorCode: "UNTRUSTED_PEER",
                message: "Identity changed — pair again",
                responderDeviceName: localDeviceName.isEmpty ? "Apple Receiver" : localDeviceName
            )
            try? await channel.writeProfile2Message(ack)
            await channel.close()
            throw TransferError.untrustedPeer
        }

        let localSpki = try KeychainIdentityManager.shared.getPublicKeySpkiData()
        if let expected = open.expectedPeerIdentityFingerprint,
           expected != SHA256.hash(data: localSpki).map({ String(format: "%02x", $0) }).joined() {
            let rejection = Profile2SessionOpenAck(
                sessionId: open.sessionId, accepted: false,
                errorCode: "IDENTITY_CHANGED")
            try? await channel.writeProfile2Message(rejection)
            await channel.close()
            throw TransferError.identityChanged
        }
        var nonceBytes = [UInt8](repeating: 0, count: 32)
        for i in 0..<32 { nonceBytes[i] = UInt8.random(in: 0...255) }

        let ack = Profile2SessionOpenAck(
            sessionId: open.sessionId,
            accepted: true,
            responderNonce: InvitationCodec.toUnpaddedBase64Url(Data(nonceBytes)),
            responderDeviceName: localDeviceName.isEmpty ? "Apple Receiver" : localDeviceName,
            responderPlatform: localPlatform,
            responderIdentityPublicKey: InvitationCodec.toUnpaddedBase64Url(localSpki)
        )
        try await channel.writeProfile2Message(ack)

        return try await runReceiverSession(
            channel: channel,
            invitation: nil,
            authority: nil,
            destinationDirectory: destinationDirectory,
            localDeviceName: localDeviceName,
            isConnectingToHostedSender: false,
            preEstablishedTrustedSessionId: open.sessionId.lowercased(),
            trustedPeer: enrolledSender,
            onConsent: onConsent,
            onProgress: onProgress
        )
    }

    // MARK: - Internal Sender Session Implementation

    private func runSenderSession(
        channel: LanRecordChannel,
        fileUrls: [URL],
        totalBatchBytes: Int64,
        invitation: LanInvitation? = nil,
        authority: LanInvitationAuthority? = nil,
        localDeviceName: String,
        isHostedSender: Bool,
        preEstablishedTrustedSessionId: String? = nil,
        trustedPeer: PersistentTrustedPeer? = nil,
        onConfirmRecipient: (@Sendable (String) async -> Bool)?,
        onProgress: (@Sendable (Double, Int64, Int64, String) -> Void)?
    ) async throws -> Int {
        var sessionId = preEstablishedTrustedSessionId ?? UUID().uuidString.lowercased()
        let sequence = LanControlSequence()

        // 1. BOOTSTRAP
        if let trustedSessionId = preEstablishedTrustedSessionId {
            sessionId = trustedSessionId
            guard tryAcquireSession(sessionId) else {
                await channel.close()
                throw TransferError.busy
            }
        } else if !isHostedSender {
            guard tryAcquireSession(sessionId) else {
                await channel.close()
                throw TransferError.busy
            }
            guard let inv = invitation else { throw TransferError.protocolViolation("Missing invitation") }
            let bootstrap = try LanBootstrapMessage(
                invitationId: inv.invitationId,
                token: inv.token,
                invitationHash: inv.invitationHash,
                sessionId: sessionId,
                role: "sender"
            )
            let bootstrapRecord = try LanRecord.bootstrap(jsonBytes: LanBootstrapCodec.encode(bootstrap))
            try await channel.writeRecord(bootstrapRecord)

            let resultRecord = try await channel.readRecord()
            guard case .bootstrapResult(let jsonBytes) = resultRecord else {
                throw TransferError.protocolViolation("Expected BOOTSTRAP_RESULT")
            }
            let bootstrapResult = try LanBootstrapCodec.decodeResult(jsonBytes)
            guard bootstrapResult.status == "accepted" else {
                throw TransferError.bootstrapRejected(bootstrapResult.code ?? "REJECTED")
            }
            guard bootstrapResult.sessionId == sessionId else {
                throw TransferError.protocolViolation("SessionId mismatch in bootstrap result")
            }
        } else {
            guard let auth = authority else { throw TransferError.protocolViolation("Missing authority") }
            let firstRecord = try await channel.readRecord()
            guard case .bootstrap(let jsonBytes) = firstRecord else {
                throw TransferError.protocolViolation("Expected BOOTSTRAP as first record")
            }
            let bootstrap = try LanBootstrapCodec.decodeBootstrap(jsonBytes)
            sessionId = bootstrap.sessionId.lowercased()
            guard tryAcquireSession(sessionId) else {
                let busyResult = try LanBootstrapResult.rejected(code: "BUSY")
                let record = try LanRecord.bootstrapResult(jsonBytes: LanBootstrapCodec.encode(busyResult))
                try await channel.writeRecord(record)
                await channel.close()
                throw TransferError.busy
            }
            let result = try auth.consume(bootstrap, expectedRole: "receiver")
            let resultRecord = try LanRecord.bootstrapResult(jsonBytes: LanBootstrapCodec.encode(result))
            try await channel.writeRecord(resultRecord)
            guard result.status == "accepted" else {
                throw TransferError.bootstrapRejected(result.code ?? "REJECTED")
            }
        }
        defer {
            releaseSession(sessionId)
            channel.close()
        }

        // 2. HELLO / HELLO_ACK
        let name = localDeviceName.isEmpty ? "Apple Device" : localDeviceName
        var optionalCaps: [AnySendable] = [.string(LanProtocolCapabilities.folderV1)]
        if enablePackStreaming {
            optionalCaps.append(.string(LanProtocolCapabilities.packV1))
        }
        if trustedPeer != nil {
            optionalCaps.append(.string(LanProtocolCapabilities.identityV1))
        }
        let helloBody: [String: AnySendable] = [
            "supportedMajors": .array([.int(1)]),
            "requiredCapabilities": .array([
                .string(LanProtocolCapabilities.streamV1),
                .string(LanProtocolCapabilities.sha256)
            ]),
            "optionalCapabilities": .array(optionalCaps),
            "role": .string("sender"),
            "ephemeralPeerId": .string(UUID().uuidString.lowercased()),
            "displayName": .string(name)
        ]
        let helloRecord = try await sequence.createRecord(
            type: LanMessageTypes.hello,
            sessionId: sessionId,
            body: helloBody
        )
        try await channel.writeRecord(helloRecord)

        let helloAck = try await sequence.readEnvelope(from: channel, expectedType: LanMessageTypes.helloAck, sessionId: sessionId)
        let peerName = helloAck.body["displayName"]?.stringValue ?? "Peer Device"
        let negotiatedCaps = helloAck.body["capabilities"]?.arrayValue?.compactMap { $0.stringValue } ?? []

        if let trustedPeer {
            guard let raw = helloAck.body["capabilities"]?.arrayValue else {
                throw TransferError.identityChanged
            }
            let negotiated = raw.compactMap { $0.stringValue }
            guard negotiated.count == raw.count,
                  Set(negotiated).count == negotiated.count,
                  Set(AppleTrustedSessionAuthenticator.capabilities).isSubset(of: Set(negotiated)),
                  Set(negotiated).isSubset(of: Set([
                      LanProtocolCapabilities.streamV1,
                      LanProtocolCapabilities.sha256,
                      LanProtocolCapabilities.folderV1,
                      LanProtocolCapabilities.packV1,
                      LanProtocolCapabilities.identityV1
                  ])) else {
                throw TransferError.identityChanged
            }
            try await AppleTrustedSessionAuthenticator.authenticateSender(
                channel: channel, sequence: sequence, sessionId: sessionId,
                peer: trustedPeer, negotiatedCapabilities: negotiated)
            guard trustStore.isTrusted(fingerprintHex: trustedPeer.fingerprintHex) else {
                throw TransferError.untrustedPeer
            }
        }
        let packV1Negotiated = enablePackStreaming && negotiatedCaps.contains(LanProtocolCapabilities.packV1)

        if isHostedSender, let onConfirm = onConfirmRecipient {
            let confirmed = await onConfirm(peerName)
            guard confirmed else {
                throw TransferError.recipientRejected
            }
        }

        // 3. Paged OFFERS
        struct PreparedItem {
            let itemId: String
            let url: URL
            let name: String
            let sizeBytes: Int64
        }
        var preparedItems = [PreparedItem]()
        for url in fileUrls {
            let attrs = try FileManager.default.attributesOfItem(atPath: url.path)
            let size = (attrs[.size] as? NSNumber)?.int64Value ?? 0
            preparedItems.append(PreparedItem(
                itemId: UUID().uuidString.lowercased(),
                url: url,
                name: url.lastPathComponent,
                sizeBytes: size
            ))
        }

        let batchId = UUID().uuidString.lowercased()
        let pages = stride(from: 0, to: preparedItems.count, by: Self.maxOfferPageItems).map {
            Array(preparedItems[$0..<min($0 + Self.maxOfferPageItems, preparedItems.count)])
        }

        let offerBeginBody: [String: AnySendable] = [
            "batchId": .string(batchId),
            "itemCount": .int(Int64(preparedItems.count)),
            "totalBytes": .string(String(totalBatchBytes)),
            "pageCount": .int(Int64(pages.count))
        ]
        let offerBeginRecord = try await sequence.createRecord(
            type: LanMessageTypes.offerBegin,
            sessionId: sessionId,
            body: offerBeginBody
        )
        try await channel.writeRecord(offerBeginRecord)

        for (pageIndex, pageItems) in pages.enumerated() {
            let itemArray: [AnySendable] = pageItems.map { item in
                .object([
                    "itemId": .string(item.itemId),
                    "name": .string(item.name),
                    "mime": .string("application/octet-stream"),
                    "sizeBytes": .string(String(item.sizeBytes)),
                    "relativePath": .string(item.name)
                ])
            }
            let pageBody: [String: AnySendable] = [
                "batchId": .string(batchId),
                "pageIndex": .int(Int64(pageIndex)),
                "items": .array(itemArray)
            ]
            let pageRecord = try await sequence.createRecord(
                type: LanMessageTypes.offerPage,
                sessionId: sessionId,
                body: pageBody
            )
            try await channel.writeRecord(pageRecord)
        }

        let offerEndBody: [String: AnySendable] = ["batchId": .string(batchId)]
        let offerEndRecord = try await sequence.createRecord(
            type: LanMessageTypes.offerEnd,
            sessionId: sessionId,
            body: offerEndBody
        )
        try await channel.writeRecord(offerEndRecord)

        // 4. OFFER_DECISION
        let decisionEnvelope = try await sequence.readEnvelope(from: channel, expectedType: LanMessageTypes.offerDecision, sessionId: sessionId)
        guard decisionEnvelope.body["batchId"]?.stringValue == batchId else {
            throw TransferError.protocolViolation("BatchId mismatch in OFFER_DECISION")
        }
        guard decisionEnvelope.body["accepted"]?.boolValue == true else {
            throw TransferError.offerRejected
        }

        // 5. Stream Items (pack-v1 coalesced streaming when negotiated, single-item fallback otherwise)
        let pacer = ProgressPacer(callback: onProgress)
        let planItems = preparedItems.map {
            PackPlanItem(itemId: $0.itemId, name: $0.name, sizeBytes: $0.sizeBytes)
        }
        let executionUnits = try BatchPackagePlanner.plan(
            items: planItems,
            packV1Negotiated: packV1Negotiated,
            resumeV1Negotiated: false
        )
        let preparedById = Dictionary(uniqueKeysWithValues: preparedItems.map { ($0.itemId, $0) })

        var cumulativeBytes: Int64 = 0
        var verifiedCount = 0

        for unit in executionUnits {
            switch unit {
            case .coalescedPack(let startIndex, let packItems, let expectedPackedStreamBytes):
                let packId = UUID().uuidString.lowercased()
                let bulkRef = UUID()
                let packPayloadBytes = packItems.reduce(Int64(0)) { $0 + $1.sizeBytes }

                let packStartRecord = try await sequence.createRecord(
                    type: LanMessageTypes.packStart,
                    sessionId: sessionId,
                    body: [
                        "batchId": .string(batchId),
                        "packId": .string(packId),
                        "bulkRef": .string(bulkRef.uuidString.lowercased()),
                        "startItemIndex": .int(Int64(startIndex)),
                        "itemCount": .int(Int64(packItems.count)),
                        "packedStreamBytes": .string(String(expectedPackedStreamBytes))
                    ]
                )
                try await channel.writeRecord(packStartRecord)

                let packReady = try await sequence.readEnvelope(
                    from: channel,
                    expectedType: LanMessageTypes.packReady,
                    sessionId: sessionId
                )
                guard packReady.body["batchId"]?.stringValue == batchId &&
                      packReady.body["packId"]?.stringValue == packId else {
                    throw TransferError.protocolViolation("PackReady mismatch")
                }

                let writer = LanPackRecordWriter(channel: channel, bulkRef: bulkRef)
                let cumulativeBeforePack = cumulativeBytes
                let writeResult = try await GlidePackStreamCodec.writePackStream(
                    items: packItems,
                    openSource: { planItem in
                        guard let prepared = preparedById[planItem.itemId] else {
                            throw TransferError.fileNotFound(planItem.name)
                        }
                        return FilePackByteSource(url: prepared.url)
                    },
                    sink: writer,
                    onProgress: { _, planItem, packBytesSoFar in
                        pacer.emit(
                            bytesDone: cumulativeBeforePack + packBytesSoFar,
                            totalBytes: totalBatchBytes,
                            itemName: planItem.name
                        )
                    }
                )

                guard writeResult.actualStreamBytes == expectedPackedStreamBytes else {
                    throw TransferError.protocolViolation(
                        "Packed stream byte mismatch: emitted \(writeResult.actualStreamBytes), expected \(expectedPackedStreamBytes)"
                    )
                }

                let streamEndRecord = try LanRecord.streamEnd(
                    bulkRef: bulkRef,
                    actualBytes: UInt64(writeResult.actualStreamBytes)
                )
                try await channel.writeRecord(streamEndRecord)

                let packEndRecord = try await sequence.createRecord(
                    type: LanMessageTypes.packEnd,
                    sessionId: sessionId,
                    body: [
                        "batchId": .string(batchId),
                        "packId": .string(packId),
                        "actualStreamBytes": .string(String(writeResult.actualStreamBytes)),
                        "sha256": .string(writeResult.packDigestHex)
                    ]
                )
                try await channel.writeRecord(packEndRecord)

                let packResult = try await sequence.readEnvelope(
                    from: channel,
                    expectedType: LanMessageTypes.packResult,
                    sessionId: sessionId
                )
                guard packResult.body["batchId"]?.stringValue == batchId &&
                      packResult.body["packId"]?.stringValue == packId else {
                    throw TransferError.protocolViolation("PackResult mismatch")
                }
                guard packResult.body["status"]?.stringValue == "verified" else {
                    let code = packResult.body["code"]?.stringValue ?? LanWireErrorCodes.writeFailure
                    throw TransferError.verificationFailed("Receiver rejected package (\(code))")
                }
                guard packResult.body["verifiedCount"]?.intValue == Int64(packItems.count),
                      packResult.body["totalVerifiedBytes"]?.intValue == packPayloadBytes,
                      packResult.body["sha256"]?.stringValue == writeResult.packDigestHex else {
                    throw TransferError.verificationFailed("PackResult verification totals mismatch")
                }

                verifiedCount += packItems.count
                cumulativeBytes += packPayloadBytes
                pacer.emit(
                    bytesDone: cumulativeBytes,
                    totalBytes: totalBatchBytes,
                    itemName: packItems.last?.name ?? "",
                    force: cumulativeBytes == totalBatchBytes
                )

            case .singleItem(let itemIndex, _):
                let item = preparedItems[itemIndex]
                let bulkRef = UUID()
                let itemStartBody: [String: AnySendable] = [
                    "batchId": .string(batchId),
                    "itemId": .string(item.itemId),
                    "bulkRef": .string(bulkRef.uuidString.lowercased()),
                    "sizeBytes": .string(String(item.sizeBytes))
                ]
                let itemStartRecord = try await sequence.createRecord(
                    type: LanMessageTypes.itemStart,
                    sessionId: sessionId,
                    body: itemStartBody
                )
                try await channel.writeRecord(itemStartRecord)

                let itemReady = try await sequence.readEnvelope(from: channel, expectedType: LanMessageTypes.itemReady, sessionId: sessionId)
                guard itemReady.body["batchId"]?.stringValue == batchId &&
                      itemReady.body["itemId"]?.stringValue == item.itemId else {
                    throw TransferError.protocolViolation("ItemReady mismatch")
                }

                var hasher = SHA256()
                let handle = try FileHandle(forReadingFrom: item.url)
                defer { try? handle.close() }

                var streamedBytes: Int64 = 0
                while true {
                    let chunk = try handle.read(upToCount: Self.streamChunkBytes) ?? Data()
                    if chunk.isEmpty { break }
                    hasher.update(data: chunk)
                    streamedBytes += Int64(chunk.count)
                    cumulativeBytes += Int64(chunk.count)

                    let dataRecord = try LanRecord.data(bulkRef: bulkRef, chunk: chunk)
                    try await channel.writeRecord(dataRecord)

                    pacer.emit(
                        bytesDone: cumulativeBytes,
                        totalBytes: totalBatchBytes,
                        itemName: item.name
                    )
                }

                let computedDigest = hasher.finalize().map { String(format: "%02x", $0) }.joined()
                let streamEndRecord = try LanRecord.streamEnd(bulkRef: bulkRef, actualBytes: UInt64(streamedBytes))
                try await channel.writeRecord(streamEndRecord)

                let itemEndBody: [String: AnySendable] = [
                    "batchId": .string(batchId),
                    "itemId": .string(item.itemId),
                    "actualBytes": .string(String(streamedBytes)),
                    "sha256": .string(computedDigest)
                ]
                let itemEndRecord = try await sequence.createRecord(
                    type: LanMessageTypes.itemEnd,
                    sessionId: sessionId,
                    body: itemEndBody
                )
                try await channel.writeRecord(itemEndRecord)

                let itemResult = try await sequence.readEnvelope(from: channel, expectedType: LanMessageTypes.itemResult, sessionId: sessionId)
                guard itemResult.body["batchId"]?.stringValue == batchId &&
                      itemResult.body["itemId"]?.stringValue == item.itemId else {
                    throw TransferError.protocolViolation("ItemResult mismatch")
                }
                if itemResult.body["status"]?.stringValue == "verified" {
                    verifiedCount += 1
                }
            }
        }
        pacer.emit(
            bytesDone: cumulativeBytes,
            totalBytes: totalBatchBytes,
            itemName: preparedItems.last?.name ?? "",
            force: true
        )

        // 6. BATCH_END / BATCH_RESULT
        let batchEndBody: [String: AnySendable] = ["batchId": .string(batchId)]
        let batchEndRecord = try await sequence.createRecord(
            type: LanMessageTypes.batchEnd,
            sessionId: sessionId,
            body: batchEndBody
        )
        try await channel.writeRecord(batchEndRecord)

        let terminal = try await sequence.readEnvelopeOneOf(
            from: channel,
            expectedTypes: [LanMessageTypes.batchResult, LanMessageTypes.error],
            sessionId: sessionId
        )
        if terminal.type == LanMessageTypes.error {
            throw TransferError.verificationFailed(terminal.body["detail"]?.stringValue ?? "Remote error")
        }

        guard terminal.body["batchId"]?.stringValue == batchId,
              terminal.body["status"]?.stringValue == "completed",
              terminal.body["verifiedCount"]?.intValue == Int64(verifiedCount) else {
            throw TransferError.verificationFailed("BatchResult verification totals mismatch")
        }

        await channel.close()
        try? historyStore.addEntry(PersistentHistoryEntry(
            direction: "send",
            peerName: peerName,
            fileCount: verifiedCount,
            totalBytes: cumulativeBytes,
            status: "completed",
            destinationPath: nil
        ))
        return verifiedCount
    }

    // MARK: - Internal Receiver Session Implementation

    private func runReceiverSession(
        channel: LanRecordChannel,
        invitation: LanInvitation? = nil,
        authority: LanInvitationAuthority? = nil,
        destinationDirectory: URL,
        localDeviceName: String,
        isConnectingToHostedSender: Bool,
        preEstablishedTrustedSessionId: String? = nil,
        trustedPeer: PersistentTrustedPeer? = nil,
        onConsent: @escaping @Sendable (String, Int, Int64) async -> Bool,
        onProgress: (@Sendable (Double, Int64, Int64, String) -> Void)?
    ) async throws -> Int {
        var sessionId = preEstablishedTrustedSessionId ?? UUID().uuidString.lowercased()
        let sequence = LanControlSequence()

        // 1. BOOTSTRAP
        if let trustedSessionId = preEstablishedTrustedSessionId {
            sessionId = trustedSessionId
            guard tryAcquireSession(sessionId) else {
                await channel.close()
                throw TransferError.busy
            }
        } else if isConnectingToHostedSender {
            guard let inv = invitation else { throw TransferError.protocolViolation("Missing invitation") }
            guard tryAcquireSession(sessionId) else {
                await channel.close()
                throw TransferError.busy
            }
            let bootstrap = try LanBootstrapMessage(
                invitationId: inv.invitationId,
                token: inv.token,
                invitationHash: inv.invitationHash,
                sessionId: sessionId,
                role: "receiver"
            )
            let bootstrapRecord = try LanRecord.bootstrap(jsonBytes: LanBootstrapCodec.encode(bootstrap))
            try await channel.writeRecord(bootstrapRecord)

            let resultRecord = try await channel.readRecord()
            guard case .bootstrapResult(let jsonBytes) = resultRecord else {
                throw TransferError.protocolViolation("Expected BOOTSTRAP_RESULT")
            }
            let bootstrapResult = try LanBootstrapCodec.decodeResult(jsonBytes)
            guard bootstrapResult.status == "accepted" else {
                throw TransferError.bootstrapRejected(bootstrapResult.code ?? "REJECTED")
            }
        } else {
            guard let auth = authority else { throw TransferError.protocolViolation("Missing authority") }
            let firstRecord = try await channel.readRecord()
            guard case .bootstrap(let jsonBytes) = firstRecord else {
                throw TransferError.protocolViolation("Expected BOOTSTRAP as first record")
            }
            let bootstrap = try LanBootstrapCodec.decodeBootstrap(jsonBytes)
            sessionId = bootstrap.sessionId.lowercased()
            guard tryAcquireSession(sessionId) else {
                let busyResult = try LanBootstrapResult.rejected(code: "BUSY")
                let record = try LanRecord.bootstrapResult(jsonBytes: LanBootstrapCodec.encode(busyResult))
                try await channel.writeRecord(record)
                await channel.close()
                throw TransferError.busy
            }

            let result = try auth.consume(bootstrap, expectedRole: "sender")
            let resultRecord = try LanRecord.bootstrapResult(jsonBytes: LanBootstrapCodec.encode(result))
            try await channel.writeRecord(resultRecord)
            guard result.status == "accepted" else {
                throw TransferError.bootstrapRejected(result.code ?? "REJECTED")
            }
        }

        defer {
            releaseSession(sessionId)
            channel.close()
        }

        // 2. HELLO / HELLO_ACK
        let hello = try await sequence.readEnvelope(from: channel, expectedType: LanMessageTypes.hello, sessionId: sessionId)
        let peerName = hello.body["displayName"]?.stringValue ?? "Peer Device"

        let name = localDeviceName.isEmpty ? "Apple Receiver" : localDeviceName
        let offeredOptional = hello.body["optionalCapabilities"]?.arrayValue?.compactMap { $0.stringValue } ?? []
        if trustedPeer != nil {
            guard offeredOptional.contains(LanProtocolCapabilities.identityV1) else {
                throw TransferError.identityChanged
            }
        }
        let packV1Negotiated = enablePackStreaming && offeredOptional.contains(LanProtocolCapabilities.packV1)
        let baseCapabilities = trustedPeer == nil
            ? [LanProtocolCapabilities.sha256, LanProtocolCapabilities.streamV1]
            : AppleTrustedSessionAuthenticator.capabilities
        let negotiated = Array(Set(
            baseCapabilities + (packV1Negotiated ? [LanProtocolCapabilities.packV1] : [])
        )).sorted()
        let helloAckBody: [String: AnySendable] = [
            "selectedMajor": .int(1),
            "capabilities": .array(negotiated.map { .string($0) }),
            "role": .string("receiver"),
            "ephemeralPeerId": .string(UUID().uuidString.lowercased()),
            "displayName": .string(name),
            "limits": .object([
                "maxItems": .int(1000),
                "maxItemBytes": .string(String(Self.maxItemBytes)),
                "maxBatchBytes": .string(String(Self.maxBatchBytes)),
                "maxControlBytes": .int(16384)
            ])
        ]
        let helloAckRecord = try await sequence.createRecord(
            type: LanMessageTypes.helloAck,
            sessionId: sessionId,
            body: helloAckBody
        )
        try await channel.writeRecord(helloAckRecord)

        if let trustedPeer {
            let serverSpki = try KeychainIdentityManager.shared.getTlsCertificateSpkiSha256Hex()
            try await AppleTrustedSessionAuthenticator.authenticateReceiver(
                channel: channel, sequence: sequence, sessionId: sessionId,
                peer: trustedPeer, localServerSpkiHex: serverSpki,
                negotiatedCapabilities: negotiated)
            guard trustStore.isTrusted(fingerprintHex: trustedPeer.fingerprintHex) else {
                throw TransferError.untrustedPeer
            }
        }

        // 3. Paged OFFERS
        let offerBegin = try await sequence.readEnvelope(from: channel, expectedType: LanMessageTypes.offerBegin, sessionId: sessionId)
        guard let batchId = offerBegin.body["batchId"]?.stringValue,
              let declaredItemCount = offerBegin.body["itemCount"]?.intValue,
              let declaredTotalBytes = offerBegin.body["totalBytes"]?.intValue,
              let pageCount = offerBegin.body["pageCount"]?.intValue else {
            throw TransferError.protocolViolation("Malformed OFFER_BEGIN")
        }

        guard declaredItemCount <= Int64(Self.maxBatchFiles), declaredTotalBytes <= Self.maxBatchBytes else {
            let limitBody: [String: AnySendable] = [
                "batchId": .string(batchId),
                "accepted": .bool(false),
                "code": .string(LanWireErrorCodes.limitExceeded)
            ]
            let decisionRecord = try await sequence.createRecord(
                type: LanMessageTypes.offerDecision,
                sessionId: sessionId,
                body: limitBody
            )
            try await channel.writeRecord(decisionRecord)
            throw TransferError.limitExceeded("Batch exceeded limits")
        }

        var items = [TransferItemInfo]()
        for pageIdx in 0..<pageCount {
            let pageEnvelope = try await sequence.readEnvelope(from: channel, expectedType: LanMessageTypes.offerPage, sessionId: sessionId)
            guard pageEnvelope.body["batchId"]?.stringValue == batchId,
                  pageEnvelope.body["pageIndex"]?.intValue == Int64(pageIdx),
                  let rawItems = pageEnvelope.body["items"]?.arrayValue else {
                throw TransferError.protocolViolation("Malformed OFFER_PAGE")
            }
            for raw in rawItems {
                guard let obj = raw.objectValue,
                      let itemId = obj["itemId"]?.stringValue,
                      let itemName = obj["name"]?.stringValue,
                      let sizeBytes = obj["sizeBytes"]?.intValue else {
                    throw TransferError.protocolViolation("Malformed item in OFFER_PAGE")
                }
                guard DarwinPathSanitizer.isSafeFilename(itemName) else {
                    throw TransferError.protocolViolation("Unsafe filename: \(itemName)")
                }
                let relPath = obj["relativePath"]?.stringValue ?? itemName
                guard DarwinPathSanitizer.isSafeRelativePath(relPath) else {
                    throw TransferError.protocolViolation("Unsafe relative path: \(relPath)")
                }
                items.append(TransferItemInfo(itemId: itemId, name: itemName, sizeBytes: sizeBytes, relativePath: relPath))
            }
        }

        let offerEnd = try await sequence.readEnvelope(from: channel, expectedType: LanMessageTypes.offerEnd, sessionId: sessionId)
        guard offerEnd.body["batchId"]?.stringValue == batchId,
              items.count == Int(declaredItemCount) else {
            throw TransferError.protocolViolation("OFFER_END count mismatch")
        }

        // 4. CONSENT
        let consentGranted = await onConsent(peerName, items.count, declaredTotalBytes)
        if let trustedPeer, !trustStore.isTrusted(fingerprintHex: trustedPeer.fingerprintHex) {
            throw TransferError.untrustedPeer
        }
        var consentBody: [String: AnySendable] = [
            "batchId": .string(batchId),
            "accepted": .bool(consentGranted)
        ]
        if !consentGranted {
            consentBody["code"] = .string(LanWireErrorCodes.userRejected)
        }
        let decisionRecord = try await sequence.createRecord(
            type: LanMessageTypes.offerDecision,
            sessionId: sessionId,
            body: consentBody
        )
        try await channel.writeRecord(decisionRecord)
        guard consentGranted else {
            channel.close()
            return 0
        }

        // 5. Receive Items (accepts PACK_START when pack-v1 negotiated, or ITEM_START)
        let pacer = ProgressPacer(callback: onProgress)
        let allowedItemStarts: Set<String> = packV1Negotiated
            ? [LanMessageTypes.packStart, LanMessageTypes.itemStart]
            : [LanMessageTypes.itemStart]

        var cumulativeBytes: Int64 = 0
        var verifiedCount = 0
        var processedItems = 0

        while processedItems < items.count {
            let unitStart = try await sequence.readEnvelopeOneOf(
                from: channel,
                expectedTypes: allowedItemStarts,
                sessionId: sessionId
            )

            if unitStart.type == LanMessageTypes.packStart {
                guard unitStart.body["batchId"]?.stringValue == batchId,
                      let packId = unitStart.body["packId"]?.stringValue,
                      let bulkRefStr = unitStart.body["bulkRef"]?.stringValue,
                      let bulkRef = UUID(uuidString: bulkRefStr),
                      let startIndexLong = unitStart.body["startItemIndex"]?.intValue,
                      let itemCountLong = unitStart.body["itemCount"]?.intValue,
                      let declaredPackedBytes = unitStart.body["packedStreamBytes"]?.intValue else {
                    throw TransferError.protocolViolation("Malformed PACK_START")
                }

                let startIndex = Int(startIndexLong)
                let itemCount = Int(itemCountLong)
                guard startIndex == processedItems,
                      itemCount >= 1,
                      startIndex + itemCount <= items.count else {
                    throw TransferError.protocolViolation("PACK_START slice out of order or bounds")
                }

                let sliceOffers = Array(items[startIndex..<(startIndex + itemCount)])
                let slicePlan = sliceOffers.map {
                    PackPlanItem(itemId: $0.itemId, name: $0.name, sizeBytes: $0.sizeBytes)
                }
                let expectedPackedBytes = try GlidePackStreamCodec.expectedPackedBytes(for: slicePlan)
                guard declaredPackedBytes == expectedPackedBytes else {
                    throw TransferError.protocolViolation("PACK_START packedStreamBytes mismatch")
                }

                let packReadyRecord = try await sequence.createRecord(
                    type: LanMessageTypes.packReady,
                    sessionId: sessionId,
                    body: [
                        "batchId": .string(batchId),
                        "packId": .string(packId)
                    ]
                )
                try await channel.writeRecord(packReadyRecord)

                let stagerBox = PackStagerBox()
                let offersById = Dictionary(uniqueKeysWithValues: sliceOffers.map { ($0.itemId, $0) })
                let cumulativeBeforePack = cumulativeBytes
                let reader = LanPackRecordReader(
                    channel: channel,
                    bulkRef: bulkRef,
                    expectedStreamBytes: expectedPackedBytes
                )

                let readResult: PackReadResult
                do {
                    readResult = try await GlidePackStreamCodec.demuxPackStream(
                        source: reader,
                        expectedItems: slicePlan,
                        openEntryStaging: { planItem in
                            let stager = QuarantineStagingStore(
                                baseDirectory: destinationDirectory,
                                sessionId: sessionId,
                                itemId: planItem.itemId
                            )
                            try stager.open()
                            stagerBox.current = stager
                        },
                        writeEntryChunk: { _, chunk in
                            guard let stager = stagerBox.current else {
                                throw TransferError.protocolViolation("Quarantine stager not open for packed entry")
                            }
                            try stager.writeChunk(chunk)
                        },
                        onEntryVerified: { _, planItem, actualBytes, digestHex in
                            guard let stager = stagerBox.current,
                                  let offerItem = offersById[planItem.itemId] else {
                                throw TransferError.protocolViolation("Missing quarantine stager for verified packed entry")
                            }
                            stagerBox.current = nil
                            // Commit immediately so FDs are never held open across 1,000-file packs.
                            _ = try stager.finalizeAndCommit(
                                expectedSha256Hex: digestHex,
                                expectedLengthBytes: actualBytes,
                                destinationDirectory: destinationDirectory,
                                rawFilename: offerItem.name
                            )
                            stagerBox.verifiedCount += 1
                            stagerBox.verifiedBytes += actualBytes
                        },
                        onEntryFailed: { _, _, _ in
                            stagerBox.current?.purge()
                            stagerBox.current = nil
                        },
                        onProgress: { _, planItem, packBytesSoFar in
                            pacer.emit(
                                bytesDone: cumulativeBeforePack + packBytesSoFar,
                                totalBytes: declaredTotalBytes,
                                itemName: planItem.name
                            )
                        }
                    )
                } catch {
                    stagerBox.current?.purge()
                    stagerBox.current = nil
                    let failRecord = try await sequence.createRecord(
                        type: LanMessageTypes.packResult,
                        sessionId: sessionId,
                        body: [
                            "batchId": .string(batchId),
                            "packId": .string(packId),
                            "status": .string("failed"),
                            "verifiedCount": .int(Int64(stagerBox.verifiedCount)),
                            "totalVerifiedBytes": .string(String(stagerBox.verifiedBytes)),
                            "code": .string(LanWireErrorCodes.integrityMismatch)
                        ]
                    )
                    try? await channel.writeRecord(failRecord)
                    throw error
                }

                let packEnd = try await sequence.readEnvelope(
                    from: channel,
                    expectedType: LanMessageTypes.packEnd,
                    sessionId: sessionId
                )
                guard packEnd.body["batchId"]?.stringValue == batchId,
                      packEnd.body["packId"]?.stringValue == packId,
                      packEnd.body["actualStreamBytes"]?.intValue == readResult.actualStreamBytes,
                      let declaredPackSha = packEnd.body["sha256"]?.stringValue else {
                    stagerBox.current?.purge()
                    stagerBox.current = nil
                    let failRecord = try await sequence.createRecord(
                        type: LanMessageTypes.packResult,
                        sessionId: sessionId,
                        body: [
                            "batchId": .string(batchId),
                            "packId": .string(packId),
                            "status": .string("failed"),
                            "verifiedCount": .int(Int64(stagerBox.verifiedCount)),
                            "totalVerifiedBytes": .string(String(stagerBox.verifiedBytes)),
                            "code": .string(LanWireErrorCodes.integrityMismatch)
                        ]
                    )
                    try? await channel.writeRecord(failRecord)
                    throw TransferError.protocolViolation("Malformed PACK_END")
                }

                guard declaredPackSha == readResult.packDigestHex else {
                    stagerBox.current?.purge()
                    stagerBox.current = nil
                    let failRecord = try await sequence.createRecord(
                        type: LanMessageTypes.packResult,
                        sessionId: sessionId,
                        body: [
                            "batchId": .string(batchId),
                            "packId": .string(packId),
                            "status": .string("failed"),
                            "verifiedCount": .int(Int64(stagerBox.verifiedCount)),
                            "totalVerifiedBytes": .string(String(stagerBox.verifiedBytes)),
                            "code": .string(LanWireErrorCodes.integrityMismatch)
                        ]
                    )
                    try? await channel.writeRecord(failRecord)
                    throw TransferError.verificationFailed("PACK_END sha256 mismatch")
                }

                let packResultRecord = try await sequence.createRecord(
                    type: LanMessageTypes.packResult,
                    sessionId: sessionId,
                    body: [
                        "batchId": .string(batchId),
                        "packId": .string(packId),
                        "status": .string("verified"),
                        "verifiedCount": .int(Int64(readResult.verifiedCount)),
                        "totalVerifiedBytes": .string(String(readResult.totalVerifiedBytes)),
                        "sha256": .string(readResult.packDigestHex)
                    ]
                )
                try await channel.writeRecord(packResultRecord)

                verifiedCount += stagerBox.verifiedCount
                cumulativeBytes += readResult.totalVerifiedBytes
                processedItems += itemCount
                pacer.emit(
                    bytesDone: cumulativeBytes,
                    totalBytes: declaredTotalBytes,
                    itemName: sliceOffers.last?.name ?? "",
                    force: cumulativeBytes == declaredTotalBytes
                )
            } else {
                let item = items[processedItems]
                guard unitStart.body["batchId"]?.stringValue == batchId,
                      unitStart.body["itemId"]?.stringValue == item.itemId,
                      let bulkRefStr = unitStart.body["bulkRef"]?.stringValue,
                      let bulkRef = UUID(uuidString: bulkRefStr) else {
                    throw TransferError.protocolViolation("Malformed ITEM_START")
                }

                let readyBody: [String: AnySendable] = [
                    "batchId": .string(batchId),
                    "itemId": .string(item.itemId)
                ]
                let itemReadyRecord = try await sequence.createRecord(
                    type: LanMessageTypes.itemReady,
                    sessionId: sessionId,
                    body: readyBody
                )
                try await channel.writeRecord(itemReadyRecord)

                let stager = QuarantineStagingStore(baseDirectory: destinationDirectory, sessionId: sessionId, itemId: item.itemId)
                try stager.open()

                var itemReceivedBytes: Int64 = 0
                while true {
                    let record = try await channel.readRecord()
                    switch record {
                    case .data(let dataRef, let chunk):
                        guard dataRef == bulkRef else {
                            stager.purge()
                            throw TransferError.protocolViolation("BulkRef mismatch in DATA record")
                        }
                        try stager.writeChunk(chunk)
                        itemReceivedBytes += Int64(chunk.count)
                        cumulativeBytes += Int64(chunk.count)
                        pacer.emit(
                            bytesDone: cumulativeBytes,
                            totalBytes: declaredTotalBytes,
                            itemName: item.name
                        )

                    case .streamEnd(let endRef, let actualBytes):
                        guard endRef == bulkRef else {
                            stager.purge()
                            throw TransferError.protocolViolation("BulkRef mismatch in STREAM_END record")
                        }
                        guard Int64(actualBytes) == itemReceivedBytes && itemReceivedBytes == item.sizeBytes else {
                            stager.purge()
                            throw TransferError.protocolViolation("STREAM_END byte count mismatch")
                        }

                    default:
                        stager.purge()
                        throw TransferError.protocolViolation("Unexpected record during data stream")
                    }

                    if case .streamEnd = record {
                        break
                    }
                }

                let itemEnd = try await sequence.readEnvelope(from: channel, expectedType: LanMessageTypes.itemEnd, sessionId: sessionId)
                guard itemEnd.body["batchId"]?.stringValue == batchId,
                      itemEnd.body["itemId"]?.stringValue == item.itemId,
                      let declaredSha = itemEnd.body["sha256"]?.stringValue else {
                    stager.purge()
                    throw TransferError.protocolViolation("Malformed ITEM_END")
                }

                do {
                    _ = try stager.finalizeAndCommit(
                        expectedSha256Hex: declaredSha,
                        expectedLengthBytes: item.sizeBytes,
                        destinationDirectory: destinationDirectory,
                        rawFilename: item.name
                    )
                    verifiedCount += 1

                    let verifiedBody: [String: AnySendable] = [
                        "batchId": .string(batchId),
                        "itemId": .string(item.itemId),
                        "status": .string("verified"),
                        "sizeBytes": .string(String(item.sizeBytes)),
                        "sha256": .string(declaredSha)
                    ]
                    let itemResultRecord = try await sequence.createRecord(
                        type: LanMessageTypes.itemResult,
                        sessionId: sessionId,
                        body: verifiedBody
                    )
                    try await channel.writeRecord(itemResultRecord)
                } catch {
                    stager.purge()
                    let failureBody: [String: AnySendable] = [
                        "batchId": .string(batchId),
                        "itemId": .string(item.itemId),
                        "status": .string("failed"),
                        "code": .string(LanWireErrorCodes.integrityMismatch)
                    ]
                    let itemResultRecord = try await sequence.createRecord(
                        type: LanMessageTypes.itemResult,
                        sessionId: sessionId,
                        body: failureBody
                    )
                    try await channel.writeRecord(itemResultRecord)
                }

                processedItems += 1
            }
        }
        pacer.emit(
            bytesDone: cumulativeBytes,
            totalBytes: declaredTotalBytes,
            itemName: items.last?.name ?? "",
            force: true
        )

        // 6. BATCH_END / BATCH_RESULT
        let batchEnd = try await sequence.readEnvelope(from: channel, expectedType: LanMessageTypes.batchEnd, sessionId: sessionId)
        guard batchEnd.body["batchId"]?.stringValue == batchId else {
            throw TransferError.protocolViolation("Malformed BATCH_END")
        }

        let batchResultBody: [String: AnySendable] = [
            "batchId": .string(batchId),
            "status": .string("completed"),
            "verifiedCount": .int(Int64(verifiedCount)),
            "totalVerifiedBytes": .string(String(cumulativeBytes))
        ]
        let batchResultRecord = try await sequence.createRecord(
            type: LanMessageTypes.batchResult,
            sessionId: sessionId,
            body: batchResultBody
        )
        try await channel.writeRecord(batchResultRecord)

        await channel.close()
        try? historyStore.addEntry(PersistentHistoryEntry(
            direction: "receive",
            peerName: peerName,
            fileCount: verifiedCount,
            totalBytes: cumulativeBytes,
            status: "completed",
            destinationPath: destinationDirectory.path
        ))
        return verifiedCount
    }
}
