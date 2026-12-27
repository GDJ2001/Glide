import Foundation
import SwiftUI
import Combine
import Network
import GlideCoreKit

#if os(macOS)
import AppKit
#endif

public enum MacSendMethod: String, CaseIterable, Sendable {
    case quickShareQr = "Quick share with QR"
    case pairedDevice = "Paired device"
}

public enum MacPairingPhase: Equatable, Sendable {
    case idle
    case scanning
    case peersFound
    case empty
    case targetReady
    case initiatorPinEntry
    case manualEntry
    case useLink
    case targetApproval
    case verifying
    case success
    case failed
}

public struct MacHistoryItem: Identifiable, Sendable {
    public let id: String
    public let timestamp: Date
    public let direction: String
    public let peerName: String
    public let fileCount: Int
    public let totalBytes: Int64
    public let status: String
    public let destinationUrl: URL?

    public var formattedSize: String {
        ByteCountFormatter.string(fromByteCount: totalBytes, countStyle: .file)
    }

    private static let historyDateFormatter: DateFormatter = {
        let formatter = DateFormatter()
        formatter.dateStyle = .medium
        formatter.timeStyle = .short
        return formatter
    }()

    public var formattedDate: String {
        Self.historyDateFormatter.string(from: timestamp)
    }
}
@MainActor
public final class MacTransferViewModel: ObservableObject {
    @Published public var selectedSidebarTab: String = "send" {
        didSet {
            if oldValue == "pair" && selectedSidebarTab != "pair" {
                cancelPairing()
            }
        }
    }
    @Published public var stagedUrls: [URL] = []
    @Published public var stagedSize: Int64 = 0
    @Published public var sendMethod: MacSendMethod = .quickShareQr
    @Published public var invitationInput: String = ""
    @Published public var currentInvitationUri: String = ""
    private var receivePresenceId: String = String(repeating: "0", count: 32)
    @Published public var isListening: Bool = false
    @Published public var listeningPort: UInt16 = 42424

    // Trusted peers & discovery
    @Published public var trustedPeers: [PersistentTrustedPeer] = []
    @Published public var selectedTrustedPeer: PersistentTrustedPeer?
    @Published public var selectedPeerEndpoint: String = ""
    @Published public var discoveredPairPeers: [BonjourPeer] = []
    @Published public var availablePeers: [BonjourPeer] = []
    @Published public var selectedPairPeer: BonjourPeer?

    // Pair-only state machine
    @Published public var pairingPhase: MacPairingPhase = .idle
    @Published public var pairingCodeDisplay: String = ""
    @Published public var pairingExpirySeconds: Int = 0
    @Published public var pairingQrUri: String = ""
    @Published public var isPairQrVisible: Bool = false
    @Published public var pairingPeerName: String = ""
    @Published public var pairingPinInput: String = ""
    @Published public var pairingManualEndpointInput: String = ""
    @Published public var pairingLinkInput: String = ""
    @Published public var pairingMessage: String = ""
    @Published public var pairingDiagnostic: String = ""
    @Published public var pairingRecoveryAction: String = "Try again"

    private var activePairWindow: PairReadyWindowAuthority?
    private var pairTimer: Timer?
    private var pairApprovalContinuation: CheckedContinuation<Bool, Never>?
    private var pairStartPending = false
    private var pairSessionActive = false
    private var pairTask: Task<Void, Never>?
    private lazy var pairBrowser = GlidePeerBrowser { [weak self] peers in
        Task { @MainActor in
            guard let self else { return }
            self.availablePeers = peers
            self.discoveredPairPeers = peers.filter {
                $0.isPairReady && $0.presenceToken != self.activePairWindow?.presenceId
            }
            if self.pairingPhase == .scanning || self.pairingPhase == .empty ||
                self.pairingPhase == .peersFound {
                self.pairingPhase = self.discoveredPairPeers.isEmpty ? .empty : .peersFound
            }
        }
    }

    // Active transfer
    @Published public var isTransferActive: Bool = false
    @Published public var transferProgress: Double = 0.0
    @Published public var transferStatusText: String = "Ready"
    @Published public var transferredBytesText: String = ""
    @Published public var currentFileName: String = ""
    @Published public var lastTransferResult: TransferFeedback?

    // SAS Mutual Authentication
    @Published public var isSasConfirmationVisible: Bool = false
    @Published public var sasCode: String = ""
    @Published public var sasPeerName: String = ""
    private var sasContinuation: CheckedContinuation<Bool, Never>?

    // Incoming offer
    @Published public var isIncomingOfferVisible: Bool = false
    @Published public var incomingOfferPeer: String = ""
    @Published public var incomingOfferSummary: String = ""
    @Published public var incomingOfferTotalBytes: Int64 = 0
    private var offerContinuation: CheckedContinuation<Bool, Never>?

    // Settings
    @Published public var deviceName: String = Host.current().localizedName ?? "Mac"
    @Published public private(set) var downloadDirectory: URL = FileManager.default
        .urls(for: .downloadsDirectory, in: .userDomainMask)[0]
        .appendingPathComponent("Glide", isDirectory: true)
    private var scopedDownloadDirectory: URL?
    private let downloadBookmarkKey = "glide.mac.downloadFolderBookmark"

    // History
    @Published public var historyItems: [MacHistoryItem] = []

    private let engine = GlideTransferEngine.shared
    private let listener = GlideNetworkListener()
    private let authority = LanInvitationAuthority()

    public init() {
        restoreDownloadDirectory()
        refreshTrustedPeers()
        generateLocalInvitation()
        pairBrowser.start()
    }

    public func chooseDownloadDirectory(_ url: URL) {
        do {
            let bookmark = try url.bookmarkData(options: [.withSecurityScope],
                                                includingResourceValuesForKeys: nil,
                                                relativeTo: nil)
            guard url.startAccessingSecurityScopedResource() else {
                throw CocoaError(.fileReadNoPermission)
            }
            scopedDownloadDirectory?.stopAccessingSecurityScopedResource()
            scopedDownloadDirectory = url
            downloadDirectory = url
            UserDefaults.standard.set(bookmark, forKey: downloadBookmarkKey)
        } catch {
            transferStatusText = "Could not use this receive folder. Choose another folder."
        }
    }

    private func restoreDownloadDirectory() {
        guard let data = UserDefaults.standard.data(forKey: downloadBookmarkKey) else { return }
        var stale = false
        guard let url = try? URL(resolvingBookmarkData: data,
                                 options: [.withSecurityScope],
                                 relativeTo: nil, bookmarkDataIsStale: &stale),
              url.startAccessingSecurityScopedResource() else { return }
        scopedDownloadDirectory = url
        downloadDirectory = url
        if stale {
            if let refreshed = try? url.bookmarkData(
                options: [.withSecurityScope],
                includingResourceValuesForKeys: nil, relativeTo: nil) {
                UserDefaults.standard.set(refreshed, forKey: downloadBookmarkKey)
            }
        }
    }

    private func recordFailure(_ error: Error, peerName: String) {
        let kind: TransferResultKind
        let message: String
        switch error {
        case TransferError.offerRejected, TransferError.recipientRejected:
            kind = .declined
            message = "The receiver declined this transfer."
        case TransferError.cancelled, is CancellationError:
            kind = .cancelled
            message = "The transfer was cancelled."
        case TransferError.identityChanged, TransferError.untrustedPeer:
            kind = .failed
            message = "Device identity changed. Pair again before sending."
        case TransferError.busy:
            kind = .failed
            message = "This device is busy. Try again."
        case TransferError.peerDisconnected, NetworkClientError.connectionTimedOut:
            kind = .failed
            message = "Could not reach this device. Keep Glide open on both devices."
        default:
            kind = .failed
            message = "The transfer stopped. Try again."
        }
        transferStatusText = message
        lastTransferResult = TransferFeedback(
            kind: kind, peerName: peerName, message: message,
            technicalDetails: String(describing: error))
    }

    public var pairingExpiryText: String {
        guard pairingExpirySeconds > 0 else { return "" }
        return String(format: "Expires in %d:%02d", pairingExpirySeconds / 60, pairingExpirySeconds % 60)
    }

    public func refreshTrustedPeers() {
        engine.trustStore.load()
        trustedPeers = engine.trustStore.allPeers().sorted { $0.lastSeenAtUnixMs > $1.lastSeenAtUnixMs }
        if selectedTrustedPeer == nil ||
            !trustedPeers.contains(where: { $0.fingerprintHex == selectedTrustedPeer?.fingerprintHex }) {
            selectedTrustedPeer = trustedPeers.first
        }
    }

    public func revokeTrustedPeer(_ peer: PersistentTrustedPeer) {
        try? engine.trustStore.revokePeer(fingerprintHex: peer.fingerprintHex)
        if selectedTrustedPeer?.fingerprintHex == peer.fingerprintHex {
            selectedTrustedPeer = nil
        }
        refreshTrustedPeers()
    }

    // MARK: - Pair-only actions

    public func beginFindDevices() {
        cancelPairWindowOnly()
        selectedPairPeer = nil
        discoveredPairPeers = []
        pairBrowser.start()
        pairingPhase = .scanning
        pairingMessage = "Looking for Glide devices…"
        pairingDiagnostic = ""
        pairingRecoveryAction = "Try again"

        Task { @MainActor in
            try? await Task.sleep(nanoseconds: 1_500_000_000)
            guard self.pairingPhase == .scanning else { return }
            if self.discoveredPairPeers.isEmpty {
                self.pairingPhase = .empty
                self.pairingMessage = "Open Glide on the other computer and choose Show my QR and code."
            } else {
                self.pairingPhase = .peersFound
                self.pairingMessage = ""
            }
        }
    }

    public func startReadyToPair() {
        cancelPairWindowOnly()
        selectedPairPeer = nil
        isPairQrVisible = false

        guard !isTransferActive && !pairSessionActive else {
            failPairing(message: "This device is busy — try again",
                        diagnostic: "An operation is already active.", action: "Try again")
            return
        }
        if !listener.isListening {
            pairStartPending = true
            pairingPhase = .verifying
            pairingMessage = "Starting pairing…"
            generateLocalInvitation()
            return
        }

        do {
            let identity = try KeychainIdentityManager.shared.getOrCreateTlsIdentity()
            let spkiHex = try AppleCertificateSpki.extractSpkiSha256Hex(from: identity)
            let endpoints = AppleInvitationManager.localEndpoints(port: listeningPort)
            guard !endpoints.isEmpty else { throw ApplePairSessionError.unreachable }
            var presenceBytes = [UInt8](repeating: 0, count: 16)
            for i in 0..<16 { presenceBytes[i] = UInt8.random(in: 0...255) }
            let presenceHex = presenceBytes.map { String(format: "%02x", $0) }.joined()

            let window = try PairReadyWindowAuthority(
                presenceId: presenceHex,
                deviceName: deviceName,
                platform: "macos",
                endpoints: endpoints,
                serverSpkiSha256Hex: spkiHex
            )
            activePairWindow = window
            listener.updateAdvertisement(name: deviceName, presenceTokenHex: window.presenceId,
                                         isPairReady: true)
            pairingCodeDisplay = window.formattedPinDisplay
            pairingExpirySeconds = Profile2Constants.defaultPairWindowSeconds
            pairingQrUri = window.qrInvitationUri
            isPairQrVisible = true
            pairingMessage = "Scan the QR on your phone or enter the code on another computer."
            pairingDiagnostic = window.qrInvitation.endpoints.map { "\($0.address):\($0.port)" }.joined(separator: ", ")
            pairingPhase = .targetReady

            pairTimer?.invalidate()
            pairTimer = Timer.scheduledTimer(withTimeInterval: 1.0, repeats: true) { [weak self] _ in
                Task { @MainActor in
                    self?.tickPairWindow()
                }
            }
        } catch {
            failPairing(
                message: "Couldn’t reach this device — check the local network",
                diagnostic: error.localizedDescription,
                action: "Try again"
            )
        }
    }

    private func tickPairWindow() {
        guard let window = activePairWindow else { return }
        if !window.isActive() {
            cancelPairWindowOnly()
            failPairing(
                message: "Code expired — get a new code",
                diagnostic: "Ready window expired or failed attempt limit reached.",
                action: "Get a new code"
            )
            return
        }
        let remaining = max(0, Int(window.expiresAt.timeIntervalSinceNow.rounded(.up)))
        pairingExpirySeconds = remaining
    }

    public func selectPairPeer(_ peer: BonjourPeer) {
        selectedPairPeer = peer
        pairingPeerName = peer.name
        pairingPinInput = ""
        pairingPhase = .initiatorPinEntry
        pairingMessage = ""
        pairingDiagnostic = peer.endpoint
    }

    public func showManualPairEntry() {
        cancelPairWindowOnly()
        selectedPairPeer = nil
        pairingPinInput = ""
        pairingPhase = .manualEntry
        pairingMessage = ""
        pairingDiagnostic = ""
    }

    public func showPairLinkEntry() {
        cancelPairWindowOnly()
        selectedPairPeer = nil
        pairingLinkInput = ""
        pairingPhase = .useLink
        pairingMessage = ""
        pairingDiagnostic = ""
    }

    public func submitInitiatorPinPairing() {
        let cleanPin = pairingPinInput.filter { $0.isNumber }
        guard cleanPin.count == 6 else { return }
        let endpoint = selectedPairPeer?.endpoint ?? pairingManualEndpointInput.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !endpoint.isEmpty else {
            failPairing(
                message: "Couldn’t reach this device — check the local network",
                diagnostic: "Enter a reachable local-network IPv4 address and port.",
                action: "Try again"
            )
            return
        }
        let parts = endpoint.split(separator: ":", omittingEmptySubsequences: false)
        guard parts.count == 2, let port = UInt16(parts[1]), port > 0 else {
            failPairing(message: "Couldn’t reach this device — check the local network",
                        diagnostic: "Use a local address and port, for example 192.168.1.20:42424.",
                        action: "Try again")
            return
        }
        let host = String(parts[0])
        let presence = selectedPairPeer?.presenceToken
        pairingPhase = .verifying
        pairingMessage = "Verifying…"
        pairTask = Task {
            do {
                let saved = try await AppleProfile2PairingSession.initiatePin(
                    host: host, port: port, expectedPresence: presence, pin: cleanPin,
                    localDeviceName: deviceName, platform: "macos",
                    trustStore: engine.trustStore,
                    approve: { [weak self] name in
                        guard let self else { return false }
                        return await self.requestPairApproval(name: name)
                    })
                refreshTrustedPeers()
                pairingPeerName = saved.displayName
                pairingMessage = "Paired with \(saved.displayName)"
                pairingPhase = .success
                pairingPinInput = ""
            } catch {
                failPairing(message: error.localizedDescription,
                            diagnostic: "Pairing did not complete.", action: "Try again")
            }
            pairTask = nil
        }
    }

    public func submitPairLink() {
        let trimmed = pairingLinkInput.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        do {
            let parsed = try InvitationCodec.decodeAny(trimmed)
            guard case .pairOnlyV2(let inv) = parsed else {
                failPairing(
                    message: "This link sends files — open Receive to use it",
                    diagnostic: "Link purpose is not pair-only.",
                    action: "Try again"
                )
                return
            }
            pairingPeerName = inv.name
            pairingPhase = .verifying
            pairingMessage = "Verifying…"
            pairTask = Task {
                do {
                    let saved = try await AppleProfile2PairingSession.initiateQr(
                        invitation: inv, localDeviceName: deviceName, platform: "macos",
                        trustStore: engine.trustStore,
                        approve: { [weak self] name in
                            guard let self else { return false }
                            return await self.requestPairApproval(name: name)
                        })
                    refreshTrustedPeers()
                    pairingPeerName = saved.displayName
                    pairingMessage = "Paired with \(saved.displayName)"
                    pairingPhase = .success
                    pairingLinkInput = ""
                } catch {
                    failPairing(message: error.localizedDescription,
                                diagnostic: "Pairing did not complete.", action: "Try again")
                }
                pairTask = nil
            }
        } catch {
            failPairing(
                message: "Code expired — get a new code",
                diagnostic: error.localizedDescription,
                action: "Get a new code"
            )
        }
    }

    public func approveIncomingPair(accept: Bool) {
        if accept {
            pairingPhase = .verifying
            pairingMessage = "Verifying…"
        }
        pairApprovalContinuation?.resume(returning: accept)
        pairApprovalContinuation = nil
    }

    public func executePairRecovery() {
        if pairingRecoveryAction == "Get a new code" {
            startReadyToPair()
        } else {
            beginFindDevices()
        }
    }

    public func cancelPairing() {
        pairTask?.cancel()
        pairTask = nil
        pairStartPending = false
        cancelPairWindowOnly()
        pairApprovalContinuation?.resume(returning: false)
        pairApprovalContinuation = nil
        selectedPairPeer = nil
        isPairQrVisible = false
        pairingPhase = .idle
        pairingMessage = ""
        pairingDiagnostic = ""
    }

    private func cancelPairWindowOnly() {
        pairTimer?.invalidate()
        pairTimer = nil
        let hadWindow = activePairWindow != nil
        activePairWindow?.cancel()
        activePairWindow = nil
        if hadWindow && listener.isListening {
            if isListening {
                listener.updateAdvertisement(name: deviceName,
                    presenceTokenHex: receivePresenceId, isPairReady: false)
            } else {
                listener.stop()
            }
        }
    }

    private func requestPairApproval(name: String) async -> Bool {
        pairingPeerName = name
        pairingPhase = .targetApproval
        pairingMessage = ""
        return await withCheckedContinuation { continuation in
            pairApprovalContinuation = continuation
        }
    }

    private func failPairing(message: String, diagnostic: String, action: String) {
        pairingPhase = .failed
        pairingMessage = message
        pairingDiagnostic = diagnostic
        pairingRecoveryAction = action
    }

    // MARK: - Staging & Transfer

    public func stageUrls(_ urls: [URL]) {
        for url in urls {
            if !stagedUrls.contains(url) {
                stagedUrls.append(url)
            }
        }
        recalculateStagedSize()
    }

    public func removeStagedUrl(_ url: URL) {
        stagedUrls.removeAll { $0 == url }
        recalculateStagedSize()
    }

    public func clearStaged() {
        stagedUrls.removeAll()
        stagedSize = 0
    }

    private func recalculateStagedSize() {
        var total: Int64 = 0
        for url in stagedUrls {
            if let attrs = try? FileManager.default.attributesOfItem(atPath: url.path),
               let size = attrs[.size] as? NSNumber {
                total += size.int64Value
            }
        }
        stagedSize = total
    }

    public func generateLocalInvitation() {
        do {
            let identity = try KeychainIdentityManager.shared.getOrCreateTlsIdentity()
            if !listener.isListening {
                try listener.start(
                    port: 0,
                    tlsIdentity: identity,
                    onReady: { [weak self] port in
                        Task { @MainActor in
                            guard let self = self else { return }
                            self.listeningPort = port
                            if self.pairStartPending {
                                self.pairStartPending = false
                                self.startReadyToPair()
                                return
                            }
                            self.isListening = true
                            do {
                                let (invitation, uri) = try AppleInvitationManager.publish(
                                    listener: self.listener,
                                    authority: self.authority,
                                    deviceName: self.deviceName,
                                    platform: "macos"
                                )
                                self.currentInvitationUri = uri
                                self.receivePresenceId = invitation.presence
                                self.listener.updateAdvertisement(name: self.deviceName,
                                    presenceTokenHex: invitation.presence, isPairReady: false)
                                self.transferStatusText = "Ready to receive"
                            } catch {
                                self.transferStatusText = "Could not publish invitation: \(error.localizedDescription)"
                            }
                        }
                    },
                    onFailure: { [weak self] error in
                        Task { @MainActor in
                            self?.isListening = false
                            if self?.pairStartPending == true {
                                self?.pairStartPending = false
                                self?.failPairing(message: "Couldn’t reach this device — check the local network",
                                                  diagnostic: error.localizedDescription,
                                                  action: "Try again")
                            }
                            self?.transferStatusText = "Listener error: \(error.localizedDescription)"
                        }
                    },
                    onConnection: { [weak self] connection in
                        Task { @MainActor in
                            self?.handleIncomingConnection(connection)
                        }
                    }
                )
            } else {
                let (invitation, uri) = try AppleInvitationManager.publish(
                    listener: listener,
                    authority: authority,
                    deviceName: deviceName,
                    platform: "macos"
                )
                currentInvitationUri = uri
                receivePresenceId = invitation.presence
                listener.updateAdvertisement(name: deviceName,
                    presenceTokenHex: activePairWindow?.presenceId ?? invitation.presence,
                    isPairReady: activePairWindow != nil)
                isListening = true
                transferStatusText = "Ready to receive"
            }
        } catch {
            currentInvitationUri = ""
            transferStatusText = "Receiving setup unavailable: \(error.localizedDescription)"
        }
    }

    private func handleIncomingConnection(_ connection: NWConnection) {
        guard !isTransferActive && !pairSessionActive else {
            Task { await GlideTransferEngine.rejectBusyConnection(connection) }
            return
        }
        pairSessionActive = true
        lastTransferResult = nil
        transferProgress = 0.0

        Task {
            let channel = LanRecordChannel(connection: connection)
            defer {
                pairSessionActive = false
                isTransferActive = false
                updateDockBadge(text: nil)
                Task { await channel.close() }
            }
            do {
                let kind = try await channel.inspectSessionPreamble()
                if kind == .profile2Gld2 {
                    let openData = try await channel.readProfile2MessageData()
                    let open = try JSONDecoder().decode(Profile2SessionOpen.self, from: openData)
                    guard open.v == 1, open.type == "SESSION_OPEN" else {
                        throw ApplePairSessionError.invalidMessage
                    }
                    if open.purpose == Profile2Constants.purposePairOnly {
                        let saved = try await AppleProfile2PairingSession.respond(
                            channel: channel, open: open, window: activePairWindow,
                            isBusy: activePairWindow == nil,
                            localDeviceName: deviceName, platform: "macos",
                            trustStore: engine.trustStore,
                            approve: { [weak self] name in
                                guard let self else { return false }
                                return await self.requestPairApproval(name: name)
                            })
                        cancelPairWindowOnly()
                        refreshTrustedPeers()
                        pairingPeerName = saved.displayName
                        pairingMessage = "Paired with \(saved.displayName)"
                        pairingPhase = .success
                        return
                    }
                    guard open.purpose == Profile2Constants.purposeTrustedSend,
                          isListening else { throw ApplePairSessionError.invalidMessage }
                    isTransferActive = true
                    transferStatusText = "Receiving from paired device…"
                    updateDockBadge(text: "↓")
                    let count = try await engine.receiveTrustedInboundConnection(
                        channel: channel, open: open,
                        destinationDirectory: downloadDirectory,
                        localDeviceName: deviceName,
                        currentPresenceId: activePairWindow?.presenceId ?? receivePresenceId,
                        onConsent: { [weak self] peer, count, totalBytes in
                            guard let self else { return false }
                            return await self.requestOfferConsent(peer: peer, count: count,
                                                                  totalBytes: totalBytes)
                        },
                        onProgress: { [weak self] progress, bytesDone, totalBytes, filename in
                            Task { @MainActor in
                                guard let self else { return }
                                self.transferProgress = max(self.transferProgress, progress)
                                self.currentFileName = filename
                                self.transferredBytesText = "\(ByteCountFormatter.string(fromByteCount: bytesDone, countStyle: .file)) / \(ByteCountFormatter.string(fromByteCount: totalBytes, countStyle: .file))"
                            }
                        })
                    recordReceived(count: count)
                    return
                }
                guard kind == .profile1LanRecord, isListening else {
                    throw ApplePairSessionError.invalidMessage
                }
                isTransferActive = true
                transferStatusText = "Receiving from connected peer..."
                updateDockBadge(text: "↓")
                let count = try await engine.receiveInboundChannel(
                    channel: channel, authority: authority,
                    destinationDirectory: downloadDirectory,
                    localDeviceName: deviceName,
                    onConsent: { [weak self] peer, count, totalBytes in
                        guard let self else { return false }
                        return await self.requestOfferConsent(peer: peer, count: count,
                                                              totalBytes: totalBytes)
                    },
                    onProgress: { [weak self] progress, bytesDone, totalBytes, filename in
                        Task { @MainActor in
                            guard let self else { return }
                            self.transferProgress = max(self.transferProgress, progress)
                            self.currentFileName = filename
                            self.transferredBytesText = "\(ByteCountFormatter.string(fromByteCount: bytesDone, countStyle: .file)) / \(ByteCountFormatter.string(fromByteCount: totalBytes, countStyle: .file))"
                        }
                    })
                recordReceived(count: count)
                generateLocalInvitation()
            } catch {
                if pairingPhase == .targetReady || pairingPhase == .targetApproval {
                    failPairing(message: error.localizedDescription,
                                diagnostic: "Pairing did not complete.", action: "Try again")
                } else {
                    recordFailure(error, peerName: incomingOfferPeer)
                }
            }
        }
    }

    private func recordReceived(count: Int) {
        if count == 0 {
            transferStatusText = "Transfer declined"
            lastTransferResult = TransferFeedback(kind: .declined,
                peerName: incomingOfferPeer, message: "You declined this transfer.")
            return
        }
        transferStatusText = "Received \(count) file(s)!"
        lastTransferResult = TransferFeedback(kind: .complete,
            peerName: incomingOfferPeer, fileCount: count,
            totalBytes: incomingOfferTotalBytes,
            message: "\(count) file(s) verified and saved.")
        historyItems.insert(MacHistoryItem(
                    id: UUID().uuidString,
                    timestamp: Date(),
                    direction: "Received",
                    peerName: "Peer Device",
                    fileCount: count,
                    totalBytes: incomingOfferTotalBytes,
                    status: "Completed",
                    destinationUrl: downloadDirectory
        ), at: 0)
    }

    public func sendStagedFiles() {
        guard !stagedUrls.isEmpty else { return }

        if sendMethod == .pairedDevice {
            sendToPairedDevice()
            return
        }

        guard !invitationInput.isEmpty else {
            transferStatusText = "Please enter peer invitation URI"
            return
        }

        let invitation: LanInvitation
        do {
            invitation = try InvitationCodec.decode(invitationInput.trimmingCharacters(in: .whitespacesAndNewlines))
        } catch {
            transferStatusText = "Invalid invitation: \(error.localizedDescription)"
            return
        }

        isTransferActive = true
        lastTransferResult = nil
        transferProgress = 0.0
        transferStatusText = stagedUrls.count > 1 ? "Sending \(stagedUrls.count) files…" : "Connecting..."
        updateDockBadge(text: "↑")

        Task {
            do {
                let sent = try await engine.sendFiles(
                    fileUrls: stagedUrls,
                    to: invitation,
                    localDeviceName: deviceName
                ) { [weak self] progress, bytesDone, totalBytes, filename in
                    Task { @MainActor in
                        guard let self else { return }
                        self.transferProgress = max(self.transferProgress, progress)
                        self.currentFileName = filename
                        self.transferredBytesText = "\(ByteCountFormatter.string(fromByteCount: bytesDone, countStyle: .file)) / \(ByteCountFormatter.string(fromByteCount: totalBytes, countStyle: .file))"
                    }
                }

                transferStatusText = "Sent \(sent) file(s) successfully!"
                lastTransferResult = TransferFeedback(kind: .complete,
                    peerName: invitation.name, fileCount: sent,
                    totalBytes: stagedSize, message: "Files verified by the receiver.")
                historyItems.insert(MacHistoryItem(
                    id: UUID().uuidString,
                    timestamp: Date(),
                    direction: "Sent",
                    peerName: invitation.name,
                    fileCount: sent,
                    totalBytes: stagedSize,
                    status: "Completed",
                    destinationUrl: nil
                ), at: 0)

                clearStaged()
            } catch {
                // Preserve stagedUrls on failure
                recordFailure(error, peerName: invitation.name)
            }

            isTransferActive = false
            updateDockBadge(text: nil)
        }
    }

    public func sendToPairedDevice() {
        guard !isTransferActive, !stagedUrls.isEmpty, let peer = selectedTrustedPeer else { return }

        isTransferActive = true
        lastTransferResult = nil
        transferProgress = 0.0
        transferStatusText = "Finding \(peer.displayName)…"
        selectedSidebarTab = "activity"
        updateDockBadge(text: "↑")
        let previouslyDiscovered = availablePeers
        pairBrowser.start()

        Task {
            do {
                try await Task.sleep(nanoseconds: 1_000_000_000)
                if availablePeers.isEmpty && previouslyDiscovered.isEmpty {
                    try await Task.sleep(nanoseconds: 2_000_000_000)
                }
                let candidates = TrustedEndpointResolver.candidates(
                    for: peer, discovered: availablePeers + previouslyDiscovered,
                    manualAddress: selectedPeerEndpoint)
                guard !candidates.isEmpty else { throw TransferError.peerDisconnected }
                transferStatusText = stagedUrls.count > 1
                    ? "Sending \(stagedUrls.count) files to \(peer.displayName)…"
                    : "Connecting and verifying \(peer.displayName)…"
                let sent = try await engine.sendFilesToTrustedPeer(
                    fileUrls: stagedUrls,
                    peerFingerprintHex: peer.fingerprintHex,
                    candidates: candidates,
                    localDeviceName: deviceName
                ) { [weak self] progress, bytesDone, totalBytes, filename in
                    Task { @MainActor in
                        guard let self else { return }
                        self.transferProgress = max(self.transferProgress, progress)
                        self.currentFileName = filename
                        self.transferredBytesText = "\(ByteCountFormatter.string(fromByteCount: bytesDone, countStyle: .file)) / \(ByteCountFormatter.string(fromByteCount: totalBytes, countStyle: .file))"
                    }
                }

                transferStatusText = "Sent \(sent) file(s) to \(peer.displayName)!"
                lastTransferResult = TransferFeedback(kind: .complete,
                    peerName: peer.displayName, fileCount: sent,
                    totalBytes: stagedSize, message: "Files verified by the receiver.")
                historyItems.insert(MacHistoryItem(
                    id: UUID().uuidString,
                    timestamp: Date(),
                    direction: "Sent",
                    peerName: peer.displayName,
                    fileCount: sent,
                    totalBytes: stagedSize,
                    status: "Completed",
                    destinationUrl: nil
                ), at: 0)

                clearStaged()
            } catch {
                recordFailure(error, peerName: peer.displayName)
            }

            isTransferActive = false
            updateDockBadge(text: nil)
        }
    }

    public func receiveFromInvitation() {
        guard !invitationInput.isEmpty else { return }

        let invitation: LanInvitation
        do {
            invitation = try InvitationCodec.decode(invitationInput.trimmingCharacters(in: .whitespacesAndNewlines))
        } catch {
            transferStatusText = "Invalid invitation: \(error.localizedDescription)"
            return
        }

        isTransferActive = true
        lastTransferResult = nil
        transferProgress = 0.0
        transferStatusText = "Receiving from invitation..."
        updateDockBadge(text: "↓")

        Task {
            do {
                let received = try await engine.receiveFromInvitation(
                    invitation: invitation,
                    destinationDirectory: downloadDirectory,
                    onConsent: { [weak self] peer, count, totalBytes in
                        guard let self = self else { return false }
                        return await self.requestOfferConsent(peer: peer, count: count, totalBytes: totalBytes)
                    }
                ) { [weak self] progress, bytesDone, totalBytes, filename in
                    Task { @MainActor in
                        guard let self else { return }
                        self.transferProgress = max(self.transferProgress, progress)
                        self.currentFileName = filename
                        self.transferredBytesText = "\(ByteCountFormatter.string(fromByteCount: bytesDone, countStyle: .file)) / \(ByteCountFormatter.string(fromByteCount: totalBytes, countStyle: .file))"
                    }
                }

                recordReceived(count: received)
                guard received > 0 else {
                    isTransferActive = false
                    updateDockBadge(text: nil)
                    return
                }
            } catch {
                recordFailure(error, peerName: incomingOfferPeer)
            }

            isTransferActive = false
            updateDockBadge(text: nil)
        }
    }

    private func requestOfferConsent(peer: String, count: Int, totalBytes: Int64) async -> Bool {
        incomingOfferPeer = peer
        incomingOfferTotalBytes = totalBytes
        incomingOfferSummary = "\(count) file(s), \(ByteCountFormatter.string(fromByteCount: totalBytes, countStyle: .file))"
        isIncomingOfferVisible = true

        let accepted = await withCheckedContinuation { continuation in
            offerContinuation = continuation
        }
        if accepted {
            transferStatusText = count > 1 ? "Receiving \(count) files…" : "Receiving file…"
        }
        return accepted
    }

    public func resolveOffer(accept: Bool) {
        isIncomingOfferVisible = false
        if accept { selectedSidebarTab = "activity" }
        offerContinuation?.resume(returning: accept)
        offerContinuation = nil
    }

    public func resolveSas(accept: Bool) {
        isSasConfirmationVisible = false
        sasContinuation?.resume(returning: accept)
        sasContinuation = nil
    }

    public func toggleListener() {
        if isListening {
            authority.revokeActive()
            isListening = false
            currentInvitationUri = ""
            if activePairWindow == nil { listener.stop() }
            transferStatusText = "Listener stopped"
        } else {
            generateLocalInvitation()
        }
    }

    public func revealInFinder(url: URL) {
        #if os(macOS)
        NSWorkspace.shared.activateFileViewerSelecting([url])
        #endif
    }

    public func openDownloadsDirectory() {
        #if os(macOS)
        NSWorkspace.shared.open(downloadDirectory)
        #endif
    }

    private func updateDockBadge(text: String?) {
        #if os(macOS)
        NSApp.dockTile.badgeLabel = text
        #endif
    }
}
