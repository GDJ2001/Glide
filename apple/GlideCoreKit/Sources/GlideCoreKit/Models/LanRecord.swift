import Foundation

/// Record kinds defined for Glide LAN Transport Profile 1.
/// Wire framing: 5-byte header:
/// - byte 0: kind (UInt8)
/// - bytes 1..4: payloadLength (UInt32 big-endian)
public enum LanRecordKind: UInt8, Sendable, CaseIterable {
    case bootstrap = 0x01
    case bootstrapResult = 0x02
    case control = 0x10
    case data = 0x20
    case streamEnd = 0x21

    public var minPayloadSize: Int {
        switch self {
        case .bootstrap: return 1
        case .bootstrapResult: return 1
        case .control: return 1
        case .data: return 17 // 16-byte UUID + at least 1 byte data
        case .streamEnd: return 24 // 16-byte UUID + 8-byte actualBytes
        }
    }

    public var maxPayloadSize: Int {
        switch self {
        case .bootstrap: return 2048
        case .bootstrapResult: return 512
        case .control: return 16384 // 16 KiB maximum
        case .data: return 65536 // 64 KiB maximum
        case .streamEnd: return 24
        }
    }
}

/// Errors raised during LAN record framing, encoding, or decoding.
public enum LanRecordError: Error, Equatable, Sendable {
    case headerTooShort
    case unknownRecordKind(UInt8)
    case payloadOutOfBounds(kind: LanRecordKind, actual: Int, min: Int, max: Int)
    case payloadExceedsMaxCeiling(actual: Int, max: Int)
    case truncatedPayload(expected: Int, actual: Int)
    case trailingPayload(expected: Int, actual: Int)
    case invalidUuidLength
    case invalidStreamEndLength
}

/// Typed LAN Profile 1 on-wire records.
public enum LanRecord: Sendable, Equatable {
    case bootstrap(jsonBytes: Data)
    case bootstrapResult(jsonBytes: Data)
    case control(payload: Data)
    case data(bulkRef: UUID, chunk: Data)
    case streamEnd(bulkRef: UUID, actualBytes: UInt64)

    public var kind: LanRecordKind {
        switch self {
        case .bootstrap: return .bootstrap
        case .bootstrapResult: return .bootstrapResult
        case .control: return .control
        case .data: return .data
        case .streamEnd: return .streamEnd
        }
    }
}

/// Canonical codec for encoding and decoding LAN Profile 1 binary records.
public enum LanRecordCodec {
    public static let headerSize = 5
    public static let maxRecordPayloadSize = 65536

    /// Encodes a typed `LanRecord` into its on-wire 5-byte header + payload data frame.
    public static func encode(_ record: LanRecord) throws -> Data {
        if case .data(let bulkRef, let chunk) = record {
            // Fast path: write header + 16-byte UUID + payload into a single allocation.
            guard !chunk.isEmpty, chunk.count <= LanRecordKind.data.maxPayloadSize - 16 else {
                let (actual, overflow) = chunk.count.addingReportingOverflow(16)
                throw LanRecordError.payloadOutOfBounds(
                    kind: .data, actual: overflow ? Int.max : actual,
                    min: LanRecordKind.data.minPayloadSize, max: LanRecordKind.data.maxPayloadSize)
            }
            let payloadCount = 16 + chunk.count
            var frame = Data(count: headerSize + payloadCount)
            frame[0] = LanRecordKind.data.rawValue
            var beLength = UInt32(payloadCount).bigEndian
            withUnsafeBytes(of: &beLength) { lengthPtr in
                frame.replaceSubrange(1..<5, with: lengthPtr)
            }
            withUnsafeBytes(of: bulkRef.uuid) { uuidPtr in
                frame.replaceSubrange(5..<21, with: uuidPtr)
            }
            frame.replaceSubrange(21..<(21 + chunk.count), with: chunk)
            return frame
        }

        let payload: Data
        switch record {
        case .bootstrap(let jsonBytes):
            payload = jsonBytes
        case .bootstrapResult(let jsonBytes):
            payload = jsonBytes
        case .control(let data):
            payload = data
        case .data:
            fatalError("DATA record handled by single-allocation fast path")
        case .streamEnd(let bulkRef, let actualBytes):
            var data = Data(count: 24)
            withUnsafeBytes(of: bulkRef.uuid) { uuidPtr in
                data.replaceSubrange(0..<16, with: uuidPtr)
            }
            var beBytes = actualBytes.bigEndian
            withUnsafeBytes(of: &beBytes) { bytesPtr in
                data.replaceSubrange(16..<24, with: bytesPtr)
            }
            payload = data
        }

        let kind = record.kind
        if payload.count < kind.minPayloadSize || payload.count > kind.maxPayloadSize {
            throw LanRecordError.payloadOutOfBounds(
                kind: kind,
                actual: payload.count,
                min: kind.minPayloadSize,
                max: kind.maxPayloadSize
            )
        }

        var frame = Data(count: headerSize + payload.count)
        frame[0] = kind.rawValue
        var beLength = UInt32(payload.count).bigEndian
        withUnsafeBytes(of: &beLength) { lengthPtr in
            frame.replaceSubrange(1..<5, with: lengthPtr)
        }
        frame.replaceSubrange(headerSize..<(headerSize + payload.count), with: payload)
        return frame
    }

    /// Decodes a validated record payload directly without reconstructing the 5-byte header frame.
    public static func decode(kind: LanRecordKind, payload: Data) throws -> LanRecord {
        let length = payload.count
        guard length <= maxRecordPayloadSize else {
            throw LanRecordError.payloadExceedsMaxCeiling(actual: length, max: maxRecordPayloadSize)
        }
        guard length >= kind.minPayloadSize && length <= kind.maxPayloadSize else {
            throw LanRecordError.payloadOutOfBounds(
                kind: kind,
                actual: length,
                min: kind.minPayloadSize,
                max: kind.maxPayloadSize
            )
        }

        let start = payload.startIndex
        switch kind {
        case .bootstrap:
            return .bootstrap(jsonBytes: Data(payload))
        case .bootstrapResult:
            return .bootstrapResult(jsonBytes: Data(payload))
        case .control:
            return .control(payload: Data(payload))
        case .data:
            guard length >= 17 else { throw LanRecordError.invalidUuidLength }
            let uuidEnd = payload.index(start, offsetBy: 16)
            let uuid = readUuid(from: payload, range: start..<uuidEnd)
            let chunk = Data(payload[uuidEnd..<payload.endIndex])
            return .data(bulkRef: uuid, chunk: chunk)
        case .streamEnd:
            guard length == 24 else { throw LanRecordError.invalidStreamEndLength }
            let uuidEnd = payload.index(start, offsetBy: 16)
            let uuid = readUuid(from: payload, range: start..<uuidEnd)
            let actualBytes = payload[uuidEnd..<payload.endIndex].reduce(UInt64(0)) {
                ($0 << 8) | UInt64($1)
            }
            return .streamEnd(bulkRef: uuid, actualBytes: actualBytes)
        }
    }

    /// Decodes an on-wire frame into a typed `LanRecord`.
    public static func decode(_ frame: Data) throws -> LanRecord {
        guard frame.count >= headerSize else {
            throw LanRecordError.headerTooShort
        }

        let start = frame.startIndex
        let kindByte = frame[start]
        guard let kind = LanRecordKind(rawValue: kindByte) else {
            throw LanRecordError.unknownRecordKind(kindByte)
        }

        let headerEnd = frame.index(start, offsetBy: headerSize)
        let payloadLength = frame[frame.index(after: start)..<headerEnd].reduce(UInt32(0)) {
            ($0 << 8) | UInt32($1)
        }

        let length = Int(payloadLength)
        guard length <= maxRecordPayloadSize else {
            throw LanRecordError.payloadExceedsMaxCeiling(actual: length, max: maxRecordPayloadSize)
        }

        guard length >= kind.minPayloadSize && length <= kind.maxPayloadSize else {
            throw LanRecordError.payloadOutOfBounds(
                kind: kind,
                actual: length,
                min: kind.minPayloadSize,
                max: kind.maxPayloadSize
            )
        }

        guard frame.count >= headerSize + length else {
            throw LanRecordError.truncatedPayload(expected: headerSize + length, actual: frame.count)
        }
        guard frame.count == headerSize + length else {
            throw LanRecordError.trailingPayload(expected: headerSize + length, actual: frame.count)
        }

        let payload = frame[headerEnd..<frame.endIndex]
        return try decode(kind: kind, payload: payload)
    }

    private static func readUuid(from data: Data, range: Range<Data.Index>) -> UUID {
        let s = range.lowerBound
        return UUID(uuid: (
            data[s], data[data.index(s, offsetBy: 1)], data[data.index(s, offsetBy: 2)], data[data.index(s, offsetBy: 3)],
            data[data.index(s, offsetBy: 4)], data[data.index(s, offsetBy: 5)], data[data.index(s, offsetBy: 6)], data[data.index(s, offsetBy: 7)],
            data[data.index(s, offsetBy: 8)], data[data.index(s, offsetBy: 9)], data[data.index(s, offsetBy: 10)], data[data.index(s, offsetBy: 11)],
            data[data.index(s, offsetBy: 12)], data[data.index(s, offsetBy: 13)], data[data.index(s, offsetBy: 14)], data[data.index(s, offsetBy: 15)]
        ))
    }
}
