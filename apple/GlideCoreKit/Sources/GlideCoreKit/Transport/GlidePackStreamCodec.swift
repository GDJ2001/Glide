import Foundation
import CryptoKit

public enum PackIntegrityError: Error, Equatable, Sendable {
    case invalidPackHeader(String)
    case invalidEntryHeader(String)
    case invalidEntryTrailer(String)
    case unexpectedEndOfStream(String)
    case trailingBytes
    case digestMismatch(String)
    case sizeMismatch(String)
    case invalidInput(String)
}

public struct PackWriteResult: Equatable, Sendable {
    public let actualStreamBytes: Int64
    public let packDigestHex: String
    public let itemDigestsHex: [String: String]

    public init(
        actualStreamBytes: Int64,
        packDigestHex: String,
        itemDigestsHex: [String: String]
    ) {
        self.actualStreamBytes = actualStreamBytes
        self.packDigestHex = packDigestHex
        self.itemDigestsHex = itemDigestsHex
    }
}

public struct PackReadResult: Equatable, Sendable {
    public let actualStreamBytes: Int64
    public let packDigestHex: String
    public let verifiedCount: Int
    public let totalVerifiedBytes: Int64

    public init(
        actualStreamBytes: Int64,
        packDigestHex: String,
        verifiedCount: Int,
        totalVerifiedBytes: Int64
    ) {
        self.actualStreamBytes = actualStreamBytes
        self.packDigestHex = packDigestHex
        self.verifiedCount = verifiedCount
        self.totalVerifiedBytes = totalVerifiedBytes
    }
}

public protocol PackByteSink: Sendable {
    func write(_ data: Data) async throws
    func flush() async throws
}

public protocol PackByteSource: Sendable {
    func read(maxLength: Int) async throws -> Data
}

public actor MemoryPackByteSink: PackByteSink {
    private var storage = Data()

    public init() {}

    public func write(_ data: Data) async throws {
        if !data.isEmpty {
            storage.append(data)
        }
    }

    public func flush() async throws {}

    public func snapshot() -> Data {
        storage
    }
}

public actor MemoryPackByteSource: PackByteSource {
    private let bytes: [UInt8]
    private var offset = 0

    public init(data: Data) {
        self.bytes = [UInt8](data)
    }

    public func read(maxLength: Int) async throws -> Data {
        guard maxLength > 0, offset < bytes.count else {
            return Data()
        }
        let end = min(offset + maxLength, bytes.count)
        let slice = Data(bytes[offset..<end])
        offset = end
        return slice
    }
}

private final class BufferedPackReader {
    private let source: PackByteSource
    private var buffer = Data()
    private var offset = 0
    private var eofReached = false

    init(source: PackByteSource) {
        self.source = source
    }

    func readUpTo(maxLength: Int) async throws -> Data {
        guard maxLength > 0 else { return Data() }
        if offset >= buffer.count {
            if eofReached { return Data() }
            let chunk = try await source.read(maxLength: max(maxLength, GlidePackStreamCodec.copyBufferBytes))
            if chunk.isEmpty {
                eofReached = true
                return Data()
            }
            buffer = chunk
            offset = 0
        }
        let take = min(maxLength, buffer.count - offset)
        let startIdx = buffer.index(buffer.startIndex, offsetBy: offset)
        let endIdx = buffer.index(startIdx, offsetBy: take)
        let result = Data(buffer[startIdx..<endIdx])
        offset += take
        if offset >= buffer.count {
            buffer = Data()
            offset = 0
        }
        return result
    }

    func readExact(count: Int, context: String) async throws -> Data {
        guard count >= 0 else {
            throw PackIntegrityError.invalidInput("Negative read count for \(context)")
        }
        var out = Data()
        out.reserveCapacity(count)
        while out.count < count {
            let chunk = try await readUpTo(maxLength: count - out.count)
            if chunk.isEmpty {
                throw PackIntegrityError.unexpectedEndOfStream(
                    "Unexpected end of pack stream while reading \(context) (got \(out.count) of \(count) bytes)."
                )
            }
            out.append(chunk)
        }
        return out
    }
}

/// Deterministic, big-endian binary codec for `pack-v1` coalesced dataset streaming.
/// Matches Android `GlidePackStreamCodec` and Desktop `GlidePackStreamCodec` byte-for-byte.
public enum GlidePackStreamCodec {
    public static let packMagic: [UInt8] = [0x47, 0x4C, 0x50, 0x4B] // "GLPK"
    public static let entryMagic: [UInt8] = [0x47, 0x50, 0x4B, 0x45] // "GPKE"

    public static let formatVersion: UInt32 = 1
    public static let packHeaderBytes = 12
    public static let entryHeaderBytes = 28
    public static let entryTrailerBytes = 40
    public static let entryFramingBytes = entryHeaderBytes + entryTrailerBytes // 68
    public static let copyBufferBytes = 65_520 // Matches GlideTransferEngine.streamChunkBytes and <= 65_536

    public static func expectedPackedBytes(for items: [PackPlanItem]) throws -> Int64 {
        var total = Int64(packHeaderBytes)
        for item in items {
            guard item.sizeBytes >= 0 else {
                throw PackIntegrityError.invalidInput("Item size must be non-negative: \(item.sizeBytes)")
            }
            let (withFraming, ov1) = total.addingReportingOverflow(Int64(entryFramingBytes))
            guard !ov1 else {
                throw PackIntegrityError.invalidInput("Packed byte count overflow")
            }
            let (withSize, ov2) = withFraming.addingReportingOverflow(item.sizeBytes)
            guard !ov2 else {
                throw PackIntegrityError.invalidInput("Packed byte count overflow")
            }
            total = withSize
        }
        return total
    }

    public static func buildPackHeader(itemCount: Int) throws -> Data {
        guard itemCount >= 1 && itemCount <= 1_000 else {
            throw PackIntegrityError.invalidInput("itemCount must be in 1..1000, got \(itemCount)")
        }
        var bytes = [UInt8]()
        bytes.reserveCapacity(packHeaderBytes)
        bytes.append(contentsOf: packMagic)
        appendUInt32BigEndian(formatVersion, to: &bytes)
        appendUInt32BigEndian(UInt32(itemCount), to: &bytes)
        return Data(bytes)
    }

    public static func buildEntryHeader(itemId: String, declaredSizeBytes: Int64) throws -> Data {
        guard declaredSizeBytes >= 0 else {
            throw PackIntegrityError.invalidInput("declaredSizeBytes must be non-negative: \(declaredSizeBytes)")
        }
        guard let uuid = UUID(uuidString: itemId) else {
            throw PackIntegrityError.invalidInput("Invalid UUID '\(itemId)'")
        }
        var bytes = [UInt8]()
        bytes.reserveCapacity(entryHeaderBytes)
        bytes.append(contentsOf: entryMagic)
        appendUuidBigEndian(uuid, to: &bytes)
        appendUInt64BigEndian(UInt64(bitPattern: declaredSizeBytes), to: &bytes)
        return Data(bytes)
    }

    public static func buildEntryTrailer(actualBytes: Int64, rawSha256: Data) throws -> Data {
        guard actualBytes >= 0 else {
            throw PackIntegrityError.invalidInput("actualBytes must be non-negative: \(actualBytes)")
        }
        let hashBytes = [UInt8](rawSha256)
        guard hashBytes.count == 32 else {
            throw PackIntegrityError.invalidInput("SHA-256 digest must be exactly 32 bytes, got \(hashBytes.count)")
        }
        var bytes = [UInt8]()
        bytes.reserveCapacity(entryTrailerBytes)
        appendUInt64BigEndian(UInt64(bitPattern: actualBytes), to: &bytes)
        bytes.append(contentsOf: hashBytes)
        return Data(bytes)
    }

    public static func validatePackHeader(_ header: Data, expectedItemCount: Int) throws {
        let bytes = [UInt8](header)
        guard bytes.count == packHeaderBytes else {
            throw PackIntegrityError.invalidPackHeader("Invalid pack header length: \(bytes.count)")
        }
        guard Array(bytes[0..<4]) == packMagic else {
            throw PackIntegrityError.invalidPackHeader("Invalid pack stream magic header.")
        }
        let version = readUInt32BigEndian(bytes, at: 4)
        guard version == formatVersion else {
            throw PackIntegrityError.invalidPackHeader("Unsupported pack format version: \(version)")
        }
        let declaredCount = readUInt32BigEndian(bytes, at: 8)
        guard expectedItemCount >= 0 && declaredCount == UInt32(expectedItemCount) else {
            throw PackIntegrityError.invalidPackHeader(
                "Pack header itemCount \(declaredCount) does not match expected \(expectedItemCount)."
            )
        }
    }

    public static func validateEntryHeader(
        _ header: Data,
        expectedItem: PackPlanItem,
        entryIndex: Int
    ) throws {
        let bytes = [UInt8](header)
        guard bytes.count == entryHeaderBytes else {
            throw PackIntegrityError.invalidEntryHeader("Invalid entry header length at index \(entryIndex).")
        }
        guard Array(bytes[0..<4]) == entryMagic else {
            throw PackIntegrityError.invalidEntryHeader("Invalid entry magic header at index \(entryIndex).")
        }
        let entryUuid = readUuidBigEndian(bytes, at: 4).uuidString.lowercased()
        guard entryUuid == expectedItem.itemId.lowercased() else {
            throw PackIntegrityError.invalidEntryHeader(
                "Entry UUID mismatch at index \(entryIndex): got \(entryUuid), expected \(expectedItem.itemId)."
            )
        }
        let declaredSize = Int64(bitPattern: readUInt64BigEndian(bytes, at: 20))
        guard declaredSize == expectedItem.sizeBytes else {
            throw PackIntegrityError.sizeMismatch(
                "Entry size mismatch for '\(expectedItem.name)': got \(declaredSize), expected \(expectedItem.sizeBytes)."
            )
        }
    }

    public static func validateEntryTrailer(
        _ trailer: Data,
        expectedItem: PackPlanItem,
        actualRawSha256: Data
    ) throws -> String {
        let bytes = [UInt8](trailer)
        guard bytes.count == entryTrailerBytes else {
            throw PackIntegrityError.invalidEntryTrailer("Invalid entry trailer length for '\(expectedItem.name)'.")
        }
        let trailerBytes = Int64(bitPattern: readUInt64BigEndian(bytes, at: 0))
        guard trailerBytes == expectedItem.sizeBytes else {
            throw PackIntegrityError.sizeMismatch(
                "Entry trailer byte count mismatch for '\(expectedItem.name)': got \(trailerBytes), expected \(expectedItem.sizeBytes)."
            )
        }
        let expectedRaw = Array(bytes[8..<40])
        let actualRaw = [UInt8](actualRawSha256)
        guard actualRaw.count == 32, constantTimeEqual(expectedRaw, actualRaw) else {
            throw PackIntegrityError.digestMismatch("Entry SHA-256 mismatch for '\(expectedItem.name)'.")
        }
        let digestHex = toHexLower(actualRaw)
        if let offeredHex = expectedItem.expectedDigestHex,
           offeredHex.lowercased() != digestHex {
            throw PackIntegrityError.digestMismatch(
                "Entry digest does not match offered digest for '\(expectedItem.name)'."
            )
        }
        return digestHex
    }

    public static func writePackStream(
        items: [PackPlanItem],
        openSource: (PackPlanItem) async throws -> PackByteSource,
        sink: PackByteSink,
        onItemCompleted: ((Int, PackPlanItem, String) async throws -> Void)? = nil,
        onProgress: ((Int, PackPlanItem, Int64) -> Void)? = nil
    ) async throws -> PackWriteResult {
        guard !items.isEmpty else {
            throw PackIntegrityError.invalidInput("Pack must contain at least 1 item.")
        }

        var packHasher = SHA256()
        var itemDigests = [String: String]()
        itemDigests.reserveCapacity(items.count)
        var totalStreamBytes: Int64 = 0
        var totalPayloadBytes: Int64 = 0

        func emit(_ data: Data) async throws {
            guard !data.isEmpty else { return }
            try await sink.write(data)
            packHasher.update(data: data)
            let (next, overflow) = totalStreamBytes.addingReportingOverflow(Int64(data.count))
            guard !overflow else {
                throw PackIntegrityError.invalidInput("Stream byte count overflow")
            }
            totalStreamBytes = next
        }

        let packHeader = try buildPackHeader(itemCount: items.count)
        try await emit(packHeader)

        for (idx, item) in items.enumerated() {
            try Task.checkCancellation()

            let entryHeader = try buildEntryHeader(itemId: item.itemId, declaredSizeBytes: item.sizeBytes)
            try await emit(entryHeader)

            var itemHasher = SHA256()
            var itemBytes: Int64 = 0
            let source = try await openSource(item)

            while true {
                try Task.checkCancellation()
                let chunk = try await source.read(maxLength: copyBufferBytes)
                if chunk.isEmpty { break }
                let (nextItemBytes, overflow) = itemBytes.addingReportingOverflow(Int64(chunk.count))
                guard !overflow, nextItemBytes <= item.sizeBytes else {
                    throw PackIntegrityError.sizeMismatch(
                        "Source '\(item.name)' grew beyond declared size \(item.sizeBytes) bytes."
                    )
                }
                itemBytes = nextItemBytes
                itemHasher.update(data: chunk)
                try await emit(chunk)
                totalPayloadBytes += Int64(chunk.count)
                onProgress?(idx, item, totalPayloadBytes)
            }

            guard itemBytes == item.sizeBytes else {
                throw PackIntegrityError.unexpectedEndOfStream(
                    "Source '\(item.name)' ended early: expected \(item.sizeBytes) bytes, read \(itemBytes)."
                )
            }

            let rawItemHash = Data(itemHasher.finalize())
            let itemDigestHex = toHexLower([UInt8](rawItemHash))
            if let expectedDigest = item.expectedDigestHex,
               expectedDigest.lowercased() != itemDigestHex {
                throw PackIntegrityError.digestMismatch("Source '\(item.name)' digest changed after offer.")
            }

            let trailer = try buildEntryTrailer(actualBytes: itemBytes, rawSha256: rawItemHash)
            try await emit(trailer)

            itemDigests[item.itemId] = itemDigestHex
            if let onItemCompleted {
                try await onItemCompleted(idx, item, itemDigestHex)
            }
            if item.sizeBytes == 0 {
                onProgress?(idx, item, totalPayloadBytes)
            }
        }

        try await sink.flush()
        let packDigestHex = toHexLower(Array(packHasher.finalize()))
        return PackWriteResult(
            actualStreamBytes: totalStreamBytes,
            packDigestHex: packDigestHex,
            itemDigestsHex: itemDigests
        )
    }

    public static func demuxPackStream(
        source: PackByteSource,
        expectedItems: [PackPlanItem],
        openEntryStaging: (PackPlanItem) async throws -> Void,
        writeEntryChunk: (PackPlanItem, Data) async throws -> Void,
        onEntryVerified: (Int, PackPlanItem, Int64, String) async throws -> Void,
        onEntryFailed: ((Int, PackPlanItem, Error) async -> Void)? = nil,
        onProgress: ((Int, PackPlanItem, Int64) -> Void)? = nil
    ) async throws -> PackReadResult {
        guard !expectedItems.isEmpty else {
            throw PackIntegrityError.invalidInput("Expected items list must be non-empty.")
        }

        let reader = BufferedPackReader(source: source)
        var packHasher = SHA256()
        var totalStreamBytes: Int64 = 0
        var totalPayloadBytes: Int64 = 0

        func readExactAndHash(count: Int, context: String) async throws -> Data {
            let chunk = try await reader.readExact(count: count, context: context)
            packHasher.update(data: chunk)
            totalStreamBytes += Int64(chunk.count)
            return chunk
        }

        let packHeader = try await readExactAndHash(count: packHeaderBytes, context: "pack header")
        try validatePackHeader(packHeader, expectedItemCount: expectedItems.count)

        for (idx, item) in expectedItems.enumerated() {
            try Task.checkCancellation()

            let entryHeader = try await readExactAndHash(count: entryHeaderBytes, context: "entry header #\(idx)")
            try validateEntryHeader(entryHeader, expectedItem: item, entryIndex: idx)

            var itemHasher = SHA256()
            var remaining = item.sizeBytes
            var entryVerified = false
            do {
                try await openEntryStaging(item)
                while remaining > 0 {
                    try Task.checkCancellation()
                    let toRead = Int(min(remaining, Int64(copyBufferBytes)))
                    let chunk = try await reader.readUpTo(maxLength: toRead)
                    if chunk.isEmpty {
                        throw PackIntegrityError.unexpectedEndOfStream(
                            "Unexpected end of pack stream during payload for '\(item.name)'."
                        )
                    }
                    try await writeEntryChunk(item, chunk)
                    itemHasher.update(data: chunk)
                    packHasher.update(data: chunk)
                    let count64 = Int64(chunk.count)
                    totalStreamBytes += count64
                    totalPayloadBytes += count64
                    remaining -= count64
                    onProgress?(idx, item, totalPayloadBytes)
                }

                let entryTrailer = try await readExactAndHash(count: entryTrailerBytes, context: "entry trailer #\(idx)")
                let actualRawHash = Data(itemHasher.finalize())
                let actualDigestHex = try validateEntryTrailer(
                    entryTrailer,
                    expectedItem: item,
                    actualRawSha256: actualRawHash
                )

                entryVerified = true
                try await onEntryVerified(idx, item, item.sizeBytes, actualDigestHex)
                if item.sizeBytes == 0 {
                    onProgress?(idx, item, totalPayloadBytes)
                }
            } catch {
                if !entryVerified, let onEntryFailed {
                    await onEntryFailed(idx, item, error)
                }
                throw error
            }
        }

        let trailing = try await reader.readUpTo(maxLength: 1)
        if !trailing.isEmpty {
            throw PackIntegrityError.trailingBytes
        }

        let packDigestHex = toHexLower(Array(packHasher.finalize()))
        return PackReadResult(
            actualStreamBytes: totalStreamBytes,
            packDigestHex: packDigestHex,
            verifiedCount: expectedItems.count,
            totalVerifiedBytes: totalPayloadBytes
        )
    }

    // MARK: - Big-Endian Encoding Helpers

    private static func appendUInt32BigEndian(_ value: UInt32, to bytes: inout [UInt8]) {
        bytes.append(UInt8((value >> 24) & 0xFF))
        bytes.append(UInt8((value >> 16) & 0xFF))
        bytes.append(UInt8((value >> 8) & 0xFF))
        bytes.append(UInt8(value & 0xFF))
    }

    private static func appendUInt64BigEndian(_ value: UInt64, to bytes: inout [UInt8]) {
        bytes.append(UInt8((value >> 56) & 0xFF))
        bytes.append(UInt8((value >> 48) & 0xFF))
        bytes.append(UInt8((value >> 40) & 0xFF))
        bytes.append(UInt8((value >> 32) & 0xFF))
        bytes.append(UInt8((value >> 24) & 0xFF))
        bytes.append(UInt8((value >> 16) & 0xFF))
        bytes.append(UInt8((value >> 8) & 0xFF))
        bytes.append(UInt8(value & 0xFF))
    }

    private static func appendUuidBigEndian(_ uuid: UUID, to bytes: inout [UInt8]) {
        let u = uuid.uuid
        bytes.append(contentsOf: [
            u.0, u.1, u.2, u.3,
            u.4, u.5, u.6, u.7,
            u.8, u.9, u.10, u.11,
            u.12, u.13, u.14, u.15
        ])
    }

    private static func readUInt32BigEndian(_ bytes: [UInt8], at offset: Int) -> UInt32 {
        (UInt32(bytes[offset]) << 24) |
        (UInt32(bytes[offset + 1]) << 16) |
        (UInt32(bytes[offset + 2]) << 8) |
        UInt32(bytes[offset + 3])
    }

    private static func readUInt64BigEndian(_ bytes: [UInt8], at offset: Int) -> UInt64 {
        (UInt64(bytes[offset]) << 56) |
        (UInt64(bytes[offset + 1]) << 48) |
        (UInt64(bytes[offset + 2]) << 40) |
        (UInt64(bytes[offset + 3]) << 32) |
        (UInt64(bytes[offset + 4]) << 24) |
        (UInt64(bytes[offset + 5]) << 16) |
        (UInt64(bytes[offset + 6]) << 8) |
        UInt64(bytes[offset + 7])
    }

    private static func readUuidBigEndian(_ bytes: [UInt8], at offset: Int) -> UUID {
        let tuple: uuid_t = (
            bytes[offset], bytes[offset + 1], bytes[offset + 2], bytes[offset + 3],
            bytes[offset + 4], bytes[offset + 5], bytes[offset + 6], bytes[offset + 7],
            bytes[offset + 8], bytes[offset + 9], bytes[offset + 10], bytes[offset + 11],
            bytes[offset + 12], bytes[offset + 13], bytes[offset + 14], bytes[offset + 15]
        )
        return UUID(uuid: tuple)
    }

    private static func constantTimeEqual(_ a: [UInt8], _ b: [UInt8]) -> Bool {
        guard a.count == b.count else { return false }
        var diff: UInt8 = 0
        for i in 0..<a.count {
            diff |= a[i] ^ b[i]
        }
        return diff == 0
    }

    private static func toHexLower(_ bytes: [UInt8]) -> String {
        let hexChars: [Character] = Array("0123456789abcdef")
        var result = String()
        result.reserveCapacity(bytes.count * 2)
        for byte in bytes {
            result.append(hexChars[Int(byte >> 4)])
            result.append(hexChars[Int(byte & 0x0F)])
        }
        return result
    }
}
