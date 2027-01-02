import Foundation
import CryptoKit

public enum GlideBridgeHostPlatform: Equatable, Sendable {
    case desktop
    case phone
}

public struct GlideBridgeCredentials: Equatable, Sendable {
    public let ssid: String
    public let passphrase: String
    public let hostDisplayName: String
    public let sessionNonce: String
    public let security: String
    public let hostPlatform: GlideBridgeHostPlatform

    public init(
        ssid: String,
        passphrase: String,
        hostDisplayName: String,
        sessionNonce: String,
        security: String,
        hostPlatform: GlideBridgeHostPlatform = .desktop
    ) {
        self.ssid = ssid
        self.passphrase = passphrase
        self.hostDisplayName = hostDisplayName
        self.sessionNonce = sessionNonce
        self.security = security
        self.hostPlatform = hostPlatform
    }
}

public struct GlideBridgeBeaconInfo: Equatable, Sendable {
    public let ssid: String
    public let hostDisplayName: String
    public let sessionNonce: String
    public let hostPlatform: GlideBridgeHostPlatform

    public init(
        ssid: String,
        hostDisplayName: String,
        sessionNonce: String,
        hostPlatform: GlideBridgeHostPlatform = .desktop
    ) {
        self.ssid = ssid
        self.hostDisplayName = hostDisplayName
        self.sessionNonce = sessionNonce
        self.hostPlatform = hostPlatform
    }
}

public enum GlideHotspotBridgeError: Error, Equatable, Sendable {
    case invalidNonce(String)
    case invalidBridgeSsid(String)
}

/// Pure-Swift protocol codec for Glide Hotspot Share (`GLIDE-BR1-<Nonce4>-<HostSlug>` for PCs
/// and `DIRECT-GL-<Nonce4>-<HostSlug>` for Android Wi-Fi Direct Autonomous GO phones).
/// Matches Android `GlideHotspotBridgeCodec` and Desktop `GlideHotspotBridgeCodec` byte-for-byte.
public enum GlideHotspotBridgeCodec {
    public static let ssidPrefix = "GLIDE-BR1-"
    public static let phoneDirectSsidPrefix = "DIRECT-GL-"
    public static let maxSsidBytes = 32
    public static let nonceLength = 4
    public static let derivedPassphraseLength = 16
    public static let maxSlugLength = 17
    public static let securityWpa2 = "WPA2"

    private static let nonceAlphabet = Array("ABCDEFGHJKLMNPQRSTUVWXYZ23456789")
    private static let passphraseAlphabet = Array("ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789")
    private static let domainKeyBytes = Data("Glide.DirectBridge.V1.WPA2KeyDerivation".utf8)

    public static func sanitizeHostSlug(_ rawName: String?, fallback: String = "PC") -> String {
        let safeFallback = fallback.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
            ? "PC"
            : fallback.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let trimmed = rawName?.trimmingCharacters(in: .whitespacesAndNewlines),
              !trimmed.isEmpty else {
            return safeFallback
        }

        let decomposed = trimmed.decomposedStringWithCanonicalMapping
        var result = ""
        result.reserveCapacity(maxSlugLength)
        var previousHyphen = false

        for scalar in decomposed.unicodeScalars {
            if isAsciiLetterOrDigit(scalar) {
                result.unicodeScalars.append(scalar)
                previousHyphen = false
                if result.count >= maxSlugLength { break }
            } else if scalar == " " || scalar == "-" || scalar == "_" {
                if !result.isEmpty && !previousHyphen {
                    result.append("-")
                    previousHyphen = true
                    if result.count >= maxSlugLength { break }
                }
            }
        }

        let slug = result.trimmingCharacters(in: CharacterSet(charactersIn: "-"))
        return slug.isEmpty ? safeFallback : slug
    }

    public static func createSessionCredentials(
        hostDeviceName: String?,
        nonceOverride: String? = nil
    ) throws -> GlideBridgeCredentials {
        let nonce = try normalizeOrGenerateNonce(nonceOverride)
        let slug = sanitizeHostSlug(hostDeviceName, fallback: "PC")
        let ssid = "\(ssidPrefix)\(nonce)-\(slug)"
        let passphrase = try deriveBridgePassphrase(ssid)
        return GlideBridgeCredentials(
            ssid: ssid,
            passphrase: passphrase,
            hostDisplayName: slug,
            sessionNonce: nonce,
            security: securityWpa2,
            hostPlatform: .desktop
        )
    }

    public static func createPhoneDirectSessionCredentials(
        hostDeviceName: String?,
        nonceOverride: String? = nil
    ) throws -> GlideBridgeCredentials {
        let nonce = try normalizeOrGenerateNonce(nonceOverride)
        let slug = sanitizeHostSlug(hostDeviceName, fallback: "Phone")
        let ssid = "\(phoneDirectSsidPrefix)\(nonce)-\(slug)"
        let passphrase = try deriveBridgePassphrase(ssid)
        return GlideBridgeCredentials(
            ssid: ssid,
            passphrase: passphrase,
            hostDisplayName: slug,
            sessionNonce: nonce,
            security: securityWpa2,
            hostPlatform: .phone
        )
    }

    public static func tryParseBridgeSsid(_ ssid: String?) -> GlideBridgeBeaconInfo? {
        guard let ssid = ssid, !ssid.isEmpty else { return nil }
        guard ssid.utf8.count <= maxSsidBytes else { return nil }
        if ssid.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }) {
            return nil
        }

        let prefixCount: Int
        let platform: GlideBridgeHostPlatform
        if ssid.hasPrefix(ssidPrefix) {
            prefixCount = ssidPrefix.count
            platform = .desktop
        } else if ssid.hasPrefix(phoneDirectSsidPrefix) {
            prefixCount = phoneDirectSsidPrefix.count
            platform = .phone
        } else {
            return nil
        }

        let minLength = prefixCount + nonceLength + 2
        guard ssid.count >= minLength else { return nil }

        let nonceStart = ssid.index(ssid.startIndex, offsetBy: prefixCount)
        let nonceEnd = ssid.index(nonceStart, offsetBy: nonceLength)
        let nonce = String(ssid[nonceStart..<nonceEnd])
        guard nonce.unicodeScalars.allSatisfy(isAsciiLetterOrDigit) else { return nil }

        guard ssid[nonceEnd] == "-" else { return nil }

        let slugStart = ssid.index(after: nonceEnd)
        let slug = String(ssid[slugStart..<ssid.endIndex])
        guard slug.count >= 1 && slug.count <= maxSlugLength else { return nil }
        guard slug.unicodeScalars.allSatisfy({ isAsciiLetterOrDigit($0) || $0 == "-" }) else { return nil }

        return GlideBridgeBeaconInfo(ssid: ssid, hostDisplayName: slug, sessionNonce: nonce, hostPlatform: platform)
    }

    public static func tryGetSessionTag(_ ssid: String?) -> String? {
        tryParseBridgeSsid(ssid)?.sessionNonce
    }

    public static func deriveBridgePassphrase(_ bridgeSsid: String) throws -> String {
        guard tryParseBridgeSsid(bridgeSsid) != nil else {
            throw GlideHotspotBridgeError.invalidBridgeSsid(bridgeSsid)
        }

        let key = SymmetricKey(data: domainKeyBytes)
        let mac = HMAC<SHA256>.authenticationCode(for: Data(bridgeSsid.utf8), using: key)
        let digestBytes = Array(mac)

        var chars = [Character]()
        chars.reserveCapacity(derivedPassphraseLength)
        for i in 0..<derivedPassphraseLength {
            let unsignedByte = Int(digestBytes[i])
            chars.append(passphraseAlphabet[unsignedByte % passphraseAlphabet.count])
        }
        return String(chars)
    }

    private static func normalizeOrGenerateNonce(_ nonceOverride: String?) throws -> String {
        guard let nonceOverride = nonceOverride else {
            var chars = [Character]()
            chars.reserveCapacity(nonceLength)
            for _ in 0..<nonceLength {
                let index = Int.random(in: 0..<nonceAlphabet.count)
                chars.append(nonceAlphabet[index])
            }
            return String(chars)
        }

        let trimmed = nonceOverride.trimmingCharacters(in: .whitespacesAndNewlines).uppercased()
        guard trimmed.count == nonceLength && trimmed.unicodeScalars.allSatisfy(isAsciiLetterOrDigit) else {
            throw GlideHotspotBridgeError.invalidNonce(nonceOverride)
        }
        return trimmed
    }

    private static func isAsciiLetterOrDigit(_ scalar: UnicodeScalar) -> Bool {
        let v = scalar.value
        return (v >= 0x41 && v <= 0x5A) || (v >= 0x61 && v <= 0x7A) || (v >= 0x30 && v <= 0x39)
    }
}
