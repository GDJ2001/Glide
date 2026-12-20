import Foundation

/// Wire protocol constants for Glide LAN Profile 1.
public enum LanMessageTypes {
    public static let hello = "HELLO"
    public static let helloAck = "HELLO_ACK"
    public static let offerBegin = "OFFER_BEGIN"
    public static let offerPage = "OFFER_PAGE"
    public static let offerEnd = "OFFER_END"
    public static let offerDecision = "OFFER_DECISION"
    public static let itemStart = "ITEM_START"
    public static let itemReady = "ITEM_READY"
    public static let itemEnd = "ITEM_END"
    public static let itemResult = "ITEM_RESULT"
    public static let batchEnd = "BATCH_END"
    public static let batchResult = "BATCH_RESULT"
    public static let cancel = "CANCEL"
    public static let cancelAck = "CANCEL_ACK"
    public static let error = "ERROR"
    public static let ping = "PING"
    public static let pong = "PONG"
    public static let identityChallenge = "IDENTITY_CHALLENGE"
    public static let identityResponse = "IDENTITY_RESPONSE"
    public static let packStart = "PACK_START"
    public static let packReady = "PACK_READY"
    public static let packEnd = "PACK_END"
    public static let packResult = "PACK_RESULT"

    public static let all: Set<String> = [
        hello, helloAck,
        offerBegin, offerPage, offerEnd, offerDecision,
        itemStart, itemReady, itemEnd, itemResult,
        packStart, packReady, packEnd, packResult,
        batchEnd, batchResult,
        cancel, cancelAck,
        error, ping, pong, identityChallenge, identityResponse
    ]
}

public enum LanProtocolCapabilities {
    public static let streamV1 = "stream-v1"
    public static let sha256 = "sha256"
    public static let folderV1 = "folder-v1"
    public static let identityV1 = "identity-v1"
    public static let packV1 = "pack-v1"
}

public enum LanWireErrorCodes {
    public static let unsupportedProtocol = "UNSUPPORTED_PROTOCOL"
    public static let malformedMessage = "MALFORMED_MESSAGE"
    public static let protocolOrder = "PROTOCOL_ORDER"
    public static let authenticationFailed = "AUTHENTICATION_FAILED"
    public static let userRejected = "USER_REJECTED"
    public static let userCancelled = "USER_CANCELLED"
    public static let systemCancelled = "SYSTEM_CANCELLED"
    public static let sourceUnavailable = "SOURCE_UNAVAILABLE"
    public static let readFailure = "READ_FAILURE"
    public static let destinationUnavailable = "DESTINATION_UNAVAILABLE"
    public static let writeFailure = "WRITE_FAILURE"
    public static let insufficientStorage = "INSUFFICIENT_STORAGE"
    public static let transferInterrupted = "TRANSFER_INTERRUPTED"
    public static let timeout = "TIMEOUT"
    public static let peerLost = "PEER_LOST"
    public static let integrityMismatch = "INTEGRITY_MISMATCH"
    public static let limitExceeded = "LIMIT_EXCEEDED"
    public static let busy = "BUSY"

    public static let all: Set<String> = [
        unsupportedProtocol, malformedMessage, protocolOrder, authenticationFailed,
        userRejected, userCancelled, systemCancelled, sourceUnavailable, readFailure,
        destinationUnavailable, writeFailure, insufficientStorage, transferInterrupted,
        timeout, peerLost, integrityMismatch, limitExceeded, busy
    ]
}

public enum LanProtocolError: Error, Equatable, Sendable {
    case unsupportedProtocol(String)
    case malformedMessage(String)
    case protocolOrder(String)
    case limitExceeded(String)
    case invalidSessionId(String)
    case invalidMessageId(String)
    case invalidSeq(Int64)
}

/// Profile 1 control envelope structure.
public struct LanEnvelope: Equatable, Sendable {
    public let v: Int
    public let type: String
    public let sessionId: String
    public let messageId: String
    public let seq: Int64
    public let body: [String: AnySendable]
    public let extensions: [String: AnySendable]?

    public init(
        v: Int = 1,
        type: String,
        sessionId: String,
        messageId: String = UUID().uuidString.lowercased(),
        seq: Int64,
        body: [String: AnySendable],
        extensions: [String: AnySendable]? = nil
    ) throws {
        guard v == 1 else {
            throw LanProtocolError.unsupportedProtocol("Unsupported protocol version \(v), expected 1")
        }
        guard LanMessageTypes.all.contains(type) else {
            throw LanProtocolError.unsupportedProtocol("Unknown message type: \(type)")
        }
        guard Self.isValidUuidV4(sessionId) else {
            throw LanProtocolError.invalidSessionId("Invalid sessionId: \(sessionId)")
        }
        guard Self.isValidUuidV4(messageId) else {
            throw LanProtocolError.invalidMessageId("Invalid messageId: \(messageId)")
        }
        guard seq >= 1 else {
            throw LanProtocolError.invalidSeq(seq)
        }

        self.v = v
        self.type = type
        self.sessionId = sessionId.lowercased()
        self.messageId = messageId.lowercased()
        self.seq = seq
        self.body = body
        self.extensions = extensions
    }

    public static func isValidUuidV4(_ value: String) -> Bool {
        guard value.count == 36,
              UUID(uuidString: value)?.uuidString.lowercased() == value.lowercased() else { return false }
        let chars = Array(value.lowercased())
        return chars[14] == "4" && "89ab".contains(chars[19])
    }
}

#if canImport(CoreFoundation)
import CoreFoundation
#endif

/// Type-safe wrapper for arbitrary JSON values in Swift.
public enum AnySendable: Equatable, Sendable {
    case string(String)
    case int(Int64)
    case double(Double)
    case bool(Bool)
    case array([AnySendable])
    case object([String: AnySendable])
    case null

    public var stringValue: String? {
        switch self {
        case .string(let s): return s
        case .int(let i): return String(i)
        default: return nil
        }
    }

    public var intValue: Int64? {
        switch self {
        case .int(let i): return i
        case .string(let s): return Int64(s)
        case .double(let d): return Int64(d)
        default: return nil
        }
    }

    public var boolValue: Bool? {
        switch self {
        case .bool(let b): return b
        case .int(let i): return i != 0
        case .string(let s):
            if s.lowercased() == "true" { return true }
            if s.lowercased() == "false" { return false }
            return nil
        default: return nil
        }
    }

    public var arrayValue: [AnySendable]? {
        if case .array(let a) = self { return a }
        return nil
    }

    public var objectValue: [String: AnySendable]? {
        if case .object(let o) = self { return o }
        return nil
    }

    public static func fromAny(_ any: Any) -> AnySendable? {
        if any is NSNull { return .null }
        if let already = any as? AnySendable { return already }
        if let s = any as? String { return .string(s) }
        #if canImport(Foundation)
        if let num = any as? NSNumber {
            if CFGetTypeID(num as CFTypeRef) == CFBooleanGetTypeID() {
                return .bool(num.boolValue)
            } else {
                let doubleVal = num.doubleValue
                if doubleVal.rounded() == doubleVal && !doubleVal.isInfinite && !doubleVal.isNaN && doubleVal >= Double(Int64.min) && doubleVal <= Double(Int64.max) {
                    return .int(num.int64Value)
                }
                return .double(doubleVal)
            }
        }
        #endif
        if let b = any as? Bool { return .bool(b) }
        if let i = any as? Int64 { return .int(i) }
        if let i = any as? Int { return .int(Int64(i)) }
        if let d = any as? Double { return .double(d) }
        if let arr = any as? [Any] {
            return .array(arr.compactMap { fromAny($0) })
        }
        if let dict = any as? [String: Any] {
            var res = [String: AnySendable]()
            for (k, v) in dict {
                if let val = fromAny(v) { res[k] = val }
            }
            return .object(res)
        }
        return nil
    }

    public func toNative() -> Any {
        switch self {
        case .string(let s): return s
        case .int(let i): return i
        case .double(let d): return d
        case .bool(let b): return b
        case .array(let arr): return arr.map { $0.toNative() }
        case .object(let obj): return obj.mapValues { $0.toNative() }
        case .null: return NSNull()
        }
    }
}

/// Canonical codec for Profile 1 control envelopes.
public enum LanProtocolCodec {
    public static let maxControlBytes = 16_384
    public static let maxExtensionsBytes = 1_024
    public static let maxItemBytes: Int64 = 68_719_476_736 // 64 GiB
    public static let maxBatchBytes: Int64 = 274_877_906_944 // 256 GiB
    private static let allowedEnvelopeKeys: Set<String> = [
        "v", "type", "sessionId", "messageId", "seq", "body", "extensions"
    ]

    public static func isCanonicalSha256Hex(_ value: String) -> Bool {
        guard value.utf8.count == 64 else { return false }
        return value.utf8.allSatisfy { ($0 >= 48 && $0 <= 57) || ($0 >= 97 && $0 <= 102) }
    }

    private static func requireUuidV4(_ body: [String: AnySendable], _ key: String, context: String) throws {
        guard case .string(let value)? = body[key], LanEnvelope.isValidUuidV4(value) else {
            throw LanProtocolError.malformedMessage("\(context) requires valid UUIDv4 '\(key)'")
        }
    }

    private static func requireStrictString(_ body: [String: AnySendable], _ key: String, context: String) throws -> String {
        guard case .string(let value)? = body[key] else {
            throw LanProtocolError.malformedMessage("\(context) requires string '\(key)'")
        }
        return value
    }

    private static func requireStrictInt(_ body: [String: AnySendable], _ key: String, context: String) throws -> Int64 {
        guard case .int(let value)? = body[key] else {
            throw LanProtocolError.malformedMessage("\(context) requires integer '\(key)'")
        }
        return value
    }

    private static func requireByteCount(
        _ body: [String: AnySendable],
        _ key: String,
        max: Int64,
        context: String
    ) throws -> Int64 {
        guard let raw = body[key] else {
            throw LanProtocolError.malformedMessage("\(context) requires '\(key)'")
        }
        let parsed: Int64
        switch raw {
        case .string(let s):
            guard !s.isEmpty,
                  s.utf8.allSatisfy({ $0 >= 48 && $0 <= 57 }),
                  let v = Int64(s) else {
                throw LanProtocolError.malformedMessage("\(context) '\(key)' must be a decimal byte count")
            }
            parsed = v
        case .int(let i):
            parsed = i
        default:
            throw LanProtocolError.malformedMessage("\(context) '\(key)' must be a byte count")
        }
        guard parsed >= 0 && parsed <= max else {
            throw LanProtocolError.limitExceeded("\(context) '\(key)' out of bounds: \(parsed)")
        }
        return parsed
    }

    public static func validatePackEnvelope(_ envelope: LanEnvelope) throws {
        let body = envelope.body
        switch envelope.type {
        case LanMessageTypes.packStart:
            try requireUuidV4(body, "batchId", context: "PACK_START")
            try requireUuidV4(body, "packId", context: "PACK_START")
            let bulkRef = try requireStrictString(body, "bulkRef", context: "PACK_START")
            let trimmedBulkRef = bulkRef.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !trimmedBulkRef.isEmpty, bulkRef.count <= 64 else {
                throw LanProtocolError.malformedMessage("PACK_START 'bulkRef' must be 1..64 characters")
            }
            let startItemIndex = try requireStrictInt(body, "startItemIndex", context: "PACK_START")
            guard startItemIndex >= 0 && startItemIndex <= 999 else {
                throw LanProtocolError.limitExceeded("PACK_START 'startItemIndex' must be in 0..999, got \(startItemIndex)")
            }
            let itemCount = try requireStrictInt(body, "itemCount", context: "PACK_START")
            guard itemCount >= 1 && itemCount <= 1000 && (startItemIndex + itemCount) <= 1000 else {
                throw LanProtocolError.limitExceeded("PACK_START 'itemCount' (\(itemCount)) out of range for startItemIndex \(startItemIndex)")
            }
            let packedStreamBytes = try requireByteCount(body, "packedStreamBytes", max: maxItemBytes, context: "PACK_START")
            guard packedStreamBytes >= 12 else {
                throw LanProtocolError.malformedMessage("PACK_START 'packedStreamBytes' must be >= 12")
            }

        case LanMessageTypes.packReady:
            try requireUuidV4(body, "batchId", context: "PACK_READY")
            try requireUuidV4(body, "packId", context: "PACK_READY")

        case LanMessageTypes.packEnd:
            try requireUuidV4(body, "batchId", context: "PACK_END")
            try requireUuidV4(body, "packId", context: "PACK_END")
            let actualStreamBytes = try requireByteCount(body, "actualStreamBytes", max: maxItemBytes, context: "PACK_END")
            guard actualStreamBytes >= 12 else {
                throw LanProtocolError.malformedMessage("PACK_END 'actualStreamBytes' must be >= 12")
            }
            let sha256 = try requireStrictString(body, "sha256", context: "PACK_END")
            guard isCanonicalSha256Hex(sha256) else {
                throw LanProtocolError.malformedMessage("PACK_END 'sha256' must be 64 lowercase hex characters")
            }

        case LanMessageTypes.packResult:
            try requireUuidV4(body, "batchId", context: "PACK_RESULT")
            try requireUuidV4(body, "packId", context: "PACK_RESULT")
            let status = try requireStrictString(body, "status", context: "PACK_RESULT")
            if status == "verified" {
                let verifiedCount = try requireStrictInt(body, "verifiedCount", context: "PACK_RESULT")
                guard verifiedCount >= 1 && verifiedCount <= 1000 else {
                    throw LanProtocolError.limitExceeded("PACK_RESULT 'verifiedCount' must be in 1..1000, got \(verifiedCount)")
                }
                _ = try requireByteCount(body, "totalVerifiedBytes", max: maxBatchBytes, context: "PACK_RESULT")
                let sha256 = try requireStrictString(body, "sha256", context: "PACK_RESULT")
                guard isCanonicalSha256Hex(sha256) else {
                    throw LanProtocolError.malformedMessage("PACK_RESULT verified 'sha256' must be 64 lowercase hex characters")
                }
                guard body["code"] == nil else {
                    throw LanProtocolError.malformedMessage("PACK_RESULT verified must not contain 'code'")
                }
            } else if status == "failed" {
                let code = try requireStrictString(body, "code", context: "PACK_RESULT")
                guard LanWireErrorCodes.all.contains(code) else {
                    throw LanProtocolError.malformedMessage("PACK_RESULT failed 'code' must be a valid catalog code, got '\(code)'")
                }
                if body["verifiedCount"] != nil {
                    let verifiedCount = try requireStrictInt(body, "verifiedCount", context: "PACK_RESULT")
                    guard verifiedCount >= 0 && verifiedCount <= 1000 else {
                        throw LanProtocolError.limitExceeded("PACK_RESULT failed 'verifiedCount' must be in 0..1000, got \(verifiedCount)")
                    }
                }
                if body["totalVerifiedBytes"] != nil {
                    _ = try requireByteCount(body, "totalVerifiedBytes", max: maxBatchBytes, context: "PACK_RESULT")
                }
                guard body["sha256"] == nil else {
                    throw LanProtocolError.malformedMessage("PACK_RESULT failed must not contain 'sha256'")
                }
            } else {
                throw LanProtocolError.malformedMessage("PACK_RESULT status must be 'verified' or 'failed', got '\(status)'")
            }

        default:
            break
        }
    }

    public static func encode(_ envelope: LanEnvelope) throws -> Data {
        var dict: [String: Any] = [
            "v": envelope.v,
            "type": envelope.type,
            "sessionId": envelope.sessionId,
            "messageId": envelope.messageId,
            "seq": envelope.seq,
            "body": envelope.body.mapValues { $0.toNative() }
        ]
        if let ext = envelope.extensions {
            let extDict = ext.mapValues { $0.toNative() }
            let extData = try JSONSerialization.data(withJSONObject: extDict, options: [.sortedKeys])
            guard extData.count <= maxExtensionsBytes else {
                throw LanProtocolError.limitExceeded("Extensions exceed \(maxExtensionsBytes) bytes")
            }
            dict["extensions"] = extDict
        }

        let jsonData = try JSONSerialization.data(withJSONObject: dict, options: [.sortedKeys])
        guard jsonData.count <= maxControlBytes else {
            throw LanProtocolError.limitExceeded("Control payload exceeds \(maxControlBytes) bytes")
        }
        return jsonData
    }

    public static func decode(_ data: Data) throws -> LanEnvelope {
        guard !data.isEmpty, data.count <= maxControlBytes else {
            throw LanProtocolError.limitExceeded("Payload empty or exceeds \(maxControlBytes) bytes")
        }

        // Prohibit UTF-8 BOM
        let bytes = [UInt8](data)
        if bytes.count >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF {
            throw LanProtocolError.malformedMessage("UTF-8 BOM is prohibited")
        }

        let json = try JSONSerialization.jsonObject(with: data, options: [])
        guard let dict = json as? [String: Any] else {
            throw LanProtocolError.malformedMessage("Root must be a JSON object")
        }

        for key in dict.keys {
            guard allowedEnvelopeKeys.contains(key) else {
                throw LanProtocolError.malformedMessage("Unknown envelope key: \(key)")
            }
        }

        guard let vNum = dict["v"] as? NSNumber else {
            throw LanProtocolError.malformedMessage("Missing or invalid field 'v'")
        }
        let v = vNum.intValue

        guard let type = dict["type"] as? String else {
            throw LanProtocolError.malformedMessage("Missing or invalid field 'type'")
        }

        guard let sessionId = dict["sessionId"] as? String else {
            throw LanProtocolError.malformedMessage("Missing or invalid field 'sessionId'")
        }

        guard let messageId = dict["messageId"] as? String else {
            throw LanProtocolError.malformedMessage("Missing or invalid field 'messageId'")
        }

        guard let seqNum = dict["seq"] as? NSNumber else {
            throw LanProtocolError.malformedMessage("Missing or invalid field 'seq'")
        }
        let seq = seqNum.int64Value

        guard let bodyDict = dict["body"] as? [String: Any] else {
            throw LanProtocolError.malformedMessage("Missing or invalid field 'body'")
        }

        var sendableBody = [String: AnySendable]()
        for (k, v) in bodyDict {
            guard let sendable = AnySendable.fromAny(v) else {
                throw LanProtocolError.malformedMessage("Invalid body value for key \(k)")
            }
            sendableBody[k] = sendable
        }

        var sendableExt: [String: AnySendable]? = nil
        if let extDict = dict["extensions"] as? [String: Any] {
            var parsedExt = [String: AnySendable]()
            for (k, v) in extDict {
                guard let sendable = AnySendable.fromAny(v) else {
                    throw LanProtocolError.malformedMessage("Invalid extension value for key \(k)")
                }
                parsedExt[k] = sendable
            }
            sendableExt = parsedExt
        }

        let envelope = try LanEnvelope(
            v: v,
            type: type,
            sessionId: sessionId,
            messageId: messageId,
            seq: seq,
            body: sendableBody,
            extensions: sendableExt
        )
        try validatePackEnvelope(envelope)
        return envelope
    }
}
