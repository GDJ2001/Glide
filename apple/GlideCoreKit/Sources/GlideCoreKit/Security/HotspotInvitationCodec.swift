import Foundation

/// Hotspot Share QR/link invitation (`glide://hotspot/v1#...`) carrying Wi-Fi SSID/passphrase
/// alongside either a Profile 1 transfer `LanInvitation` (`glide://pair/v1#`) or a Profile 2
/// pair-only `LanPairV2Invitation` (`glide://pair/v2#`).
public struct HotspotInvitation: Equatable, Sendable, CustomStringConvertible {
    public let ssid: String
    public let passphrase: String
    public let transferPairing: LanInvitation?
    public let pairOnlyPairing: LanPairV2Invitation?
    public let hostRole: String
    public let security: String

    public var isPairOnly: Bool { pairOnlyPairing != nil }

    public var invitationId: String {
        pairOnlyPairing?.invitationId ?? transferPairing!.invitationId
    }

    public var peerDisplayName: String {
        pairOnlyPairing?.name ?? transferPairing!.name
    }

    public var expiresAt: String {
        pairOnlyPairing?.expiresAt ?? transferPairing!.expiresAt
    }

    public var spkiSha256: String {
        pairOnlyPairing?.spkiSha256 ?? transferPairing!.spkiSha256
    }

    public var targetEndpoints: [LanEndpoint] {
        pairOnlyPairing?.endpoints ?? transferPairing!.endpoints
    }

    public init(
        ssid: String,
        passphrase: String,
        pairing: LanInvitation,
        hostRole: String = HotspotInvitationCodec.roleReceiver,
        security: String = HotspotInvitationCodec.securityWpa2
    ) throws {
        guard hostRole == HotspotInvitationCodec.roleSender ||
              hostRole == HotspotInvitationCodec.roleReceiver else {
            throw InvitationError.invalidSchema
        }
        try Self.validateCommon(ssid: ssid, passphrase: passphrase, security: security)
        self.ssid = ssid
        self.passphrase = passphrase
        self.transferPairing = pairing
        self.pairOnlyPairing = nil
        self.hostRole = hostRole
        self.security = security
    }

    public static func forPairOnly(
        ssid: String,
        passphrase: String,
        pairOnlyPairing: LanPairV2Invitation,
        security: String = HotspotInvitationCodec.securityWpa2
    ) throws -> HotspotInvitation {
        try validateCommon(ssid: ssid, passphrase: passphrase, security: security)
        return HotspotInvitation(
            ssid: ssid,
            passphrase: passphrase,
            transferPairing: nil,
            pairOnlyPairing: pairOnlyPairing,
            hostRole: HotspotInvitationCodec.rolePairOnly,
            security: security
        )
    }

    private init(
        ssid: String,
        passphrase: String,
        transferPairing: LanInvitation?,
        pairOnlyPairing: LanPairV2Invitation?,
        hostRole: String,
        security: String
    ) {
        self.ssid = ssid
        self.passphrase = passphrase
        self.transferPairing = transferPairing
        self.pairOnlyPairing = pairOnlyPairing
        self.hostRole = hostRole
        self.security = security
    }

    private static func validateCommon(ssid: String, passphrase: String, security: String) throws {
        let trimmedSsid = ssid.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmedSsid.isEmpty,
              ssid.utf8.count <= 32,
              !ssid.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }) else {
            throw InvitationError.invalidSchema
        }
        guard security == HotspotInvitationCodec.securityWpa2 ||
              security == HotspotInvitationCodec.securityWpa3 ||
              security == HotspotInvitationCodec.securityOpen else {
            throw InvitationError.invalidSchema
        }
        if security == HotspotInvitationCodec.securityOpen {
            guard passphrase.isEmpty else { throw InvitationError.invalidSchema }
        } else {
            guard passphrase.count >= 8 && passphrase.count <= 63,
                  passphrase.utf8.allSatisfy({ $0 >= 32 && $0 <= 126 }) else {
                throw InvitationError.invalidSchema
            }
        }
    }

    public var description: String { "HotspotInvitation(credentials=redacted, pairing=redacted)" }
}

public enum HotspotInvitationCodec {
    public static let prefix = "glide://hotspot/v1#"
    public static let roleSender = "sender"
    public static let roleReceiver = "receiver"
    public static let rolePairOnly = "pair"
    public static let securityWpa2 = "wpa2"
    public static let securityWpa3 = "wpa3"
    public static let securityOpen = "open"
    public static let maxJsonBytes = 2048

    private static let requiredKeys: Set<String> = ["v", "ssid", "psk", "pair"]
    private static let allowedKeys: Set<String> = ["v", "ssid", "psk", "pair", "role", "sec"]

    private struct WirePayload: Codable {
        let v: Int
        let ssid: String
        let psk: String
        let pair: String
        let role: String?
        let sec: String?
    }

    public static func encode(_ invitation: HotspotInvitation) throws -> String {
        let pairUri: String
        if invitation.isPairOnly, let v2 = invitation.pairOnlyPairing {
            pairUri = try InvitationCodec.encodePairV2(v2)
        } else if let v1 = invitation.transferPairing {
            pairUri = try InvitationCodec.encode(v1)
        } else {
            throw InvitationError.invalidSchema
        }

        let wire = WirePayload(
            v: 1,
            ssid: invitation.ssid,
            psk: invitation.passphrase,
            pair: pairUri,
            role: invitation.hostRole == roleReceiver ? nil : invitation.hostRole,
            sec: invitation.security == securityWpa2 ? nil : invitation.security
        )

        let encoder = JSONEncoder()
        encoder.outputFormatting = [.sortedKeys]
        let jsonData = try encoder.encode(wire)
        guard jsonData.count <= maxJsonBytes else {
            throw InvitationError.jsonExceedsMaxBytes(actual: jsonData.count, max: maxJsonBytes)
        }
        return prefix + InvitationCodec.toUnpaddedBase64Url(jsonData)
    }

    public static func decode(
        _ uriString: String,
        currentEpochSeconds: Int64? = nil,
        clockSkewGraceSeconds: Int64 = 0
    ) throws -> HotspotInvitation {
        let maxUriChars = prefix.count + (maxJsonBytes * 4 + 2) / 3
        guard uriString.hasPrefix(prefix) else {
            throw InvitationError.invalidUriPrefix
        }
        guard uriString.count <= maxUriChars else {
            throw InvitationError.uriExceedsMaxCharacters(actual: uriString.count, max: maxUriChars)
        }

        let token = String(uriString.dropFirst(prefix.count))
        guard let jsonData = InvitationCodec.fromUnpaddedBase64Url(token) else {
            throw InvitationError.invalidBase64Url
        }
        guard jsonData.count <= maxJsonBytes else {
            throw InvitationError.jsonExceedsMaxBytes(actual: jsonData.count, max: maxJsonBytes)
        }

        try StrictJsonObjectKeys.validate(jsonData, allowedKeys: allowedKeys, requiredKeys: requiredKeys)
        let wire = try JSONDecoder().decode(WirePayload.self, from: jsonData)
        guard wire.v == 1 else {
            throw InvitationError.unsupportedVersion(String(wire.v))
        }

        let now = currentEpochSeconds ?? Int64(Date().timeIntervalSince1970)
        let adjustedNow = now - clockSkewGraceSeconds
        let sec = wire.sec ?? (wire.psk.isEmpty ? securityOpen : securityWpa2)

        if wire.pair.hasPrefix(InvitationCodec.uriPrefixV2) {
            if let role = wire.role, role != rolePairOnly {
                throw InvitationError.invalidSchema
            }
            let pairV2 = try InvitationCodec.decodePairV2(wire.pair, currentEpochSeconds: adjustedNow)
            return try HotspotInvitation.forPairOnly(
                ssid: wire.ssid,
                passphrase: wire.psk,
                pairOnlyPairing: pairV2,
                security: sec
            )
        }

        let pairV1 = try InvitationCodec.decode(wire.pair, currentEpochSeconds: adjustedNow)
        let role = wire.role ?? roleReceiver
        return try HotspotInvitation(
            ssid: wire.ssid,
            passphrase: wire.psk,
            pairing: pairV1,
            hostRole: role,
            security: sec
        )
    }
}
