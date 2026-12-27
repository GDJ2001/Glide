import Foundation

public enum WifiGeneration: Int, Comparable, Equatable, Sendable {
    case unknown = 0
    case legacy = 1
    case wifi4 = 2
    case wifi5 = 3
    case wifi6 = 4
    case wifi6E = 5
    case wifi7 = 6

    public static func < (lhs: WifiGeneration, rhs: WifiGeneration) -> Bool {
        lhs.rawValue < rhs.rawValue
    }
}

public enum LinkSuitability: Equatable, Sendable {
    case recommendedMaxSpeed
    case goodForLongRange
    case acceptable
    case notRecommended
}

public struct WifiCapabilityProfile: Equatable, Sendable {
    public let maxGeneration: WifiGeneration
    public let supports5Ghz: Bool
    public let supports6Ghz: Bool
    public let supportsDualBand: Bool

    public init(
        maxGeneration: WifiGeneration,
        supports5Ghz: Bool,
        supports6Ghz: Bool,
        supportsDualBand: Bool
    ) {
        self.maxGeneration = maxGeneration
        self.supports5Ghz = supports5Ghz
        self.supports6Ghz = supports6Ghz
        self.supportsDualBand = supportsDualBand
    }
}

public struct WifiLinkAssessment: Equatable, Sendable {
    public let activeGeneration: WifiGeneration
    public let activeGenerationLabel: String
    public let adapterCapabilityLabel: String
    public let suitability: LinkSuitability
    public let suitabilityBadge: String
    public let suitabilityGuidance: String
    public let isPeerTierLimited: Bool

    public init(
        activeGeneration: WifiGeneration,
        activeGenerationLabel: String,
        adapterCapabilityLabel: String,
        suitability: LinkSuitability,
        suitabilityBadge: String,
        suitabilityGuidance: String,
        isPeerTierLimited: Bool
    ) {
        self.activeGeneration = activeGeneration
        self.activeGenerationLabel = activeGenerationLabel
        self.adapterCapabilityLabel = adapterCapabilityLabel
        self.suitability = suitability
        self.suitabilityBadge = suitabilityBadge
        self.suitabilityGuidance = suitabilityGuidance
        self.isPeerTierLimited = isPeerTierLimited
    }

    public func formatCompactSummary(band: String? = nil, rateMbps: Int = 0) -> String {
        var parts: [String] = []
        if activeGeneration != .unknown {
            parts.append(activeGenerationLabel)
        }
        if let trimmed = band?.trimmingCharacters(in: .whitespacesAndNewlines),
           !trimmed.isEmpty,
           trimmed.caseInsensitiveCompare("Auto") != .orderedSame {
            parts.append(trimmed)
        }
        if rateMbps > 0 {
            parts.append("\(rateMbps) Mbps link")
        }
        return parts.isEmpty ? adapterCapabilityLabel : parts.joined(separator: " · ")
    }
}

/// Pure-Swift classifier mapping IEEE 802.11 PHY standards, frequency bands, negotiated link
/// rates, and RSSI into user-facing Wi-Fi generation labels (Wi-Fi 4/5/6/6E/7), peer-tier
/// mismatch explanations, and suitability guidance for Hotspot Share and router links.
public enum WifiTechnologyAdvisor {
    public static func parseGeneration(radioType: String?, band: String? = nil) -> WifiGeneration {
        let radio = radioType?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        let normalizedBand = band?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        let lowerRadio = radio.lowercased()
        let lowerBand = normalizedBand.lowercased()

        if lowerRadio.contains("802.11be") || lowerRadio.contains("eht") || lowerRadio.contains("wi-fi 7") {
            return .wifi7
        }
        if lowerRadio.contains("802.11ax") || lowerRadio.contains("he") || lowerRadio.contains("wi-fi 6") {
            if lowerBand.contains("6 ghz") || normalizedBand == "6" || lowerRadio.contains("6e") {
                return .wifi6E
            }
            return .wifi6
        }
        if lowerRadio.contains("802.11ac") || lowerRadio.contains("vht") || lowerRadio.contains("wi-fi 5") {
            return .wifi5
        }
        if lowerRadio.contains("802.11n") || lowerRadio == "ht" || lowerRadio.contains("wi-fi 4") {
            return .wifi4
        }
        if lowerRadio.contains("802.11a") || lowerRadio.contains("802.11b") || lowerRadio.contains("802.11g") ||
            lowerRadio.contains("ofdm") || lowerRadio.contains("erp") || lowerRadio.contains("dsss") {
            return .legacy
        }
        return .unknown
    }

    public static func formatGenerationLabel(_ generation: WifiGeneration) -> String {
        switch generation {
        case .wifi7: return "Wi-Fi 7 (802.11be)"
        case .wifi6E: return "Wi-Fi 6E (6 GHz)"
        case .wifi6: return "Wi-Fi 6 (802.11ax)"
        case .wifi5: return "Wi-Fi 5 (802.11ac)"
        case .wifi4: return "Wi-Fi 4 (802.11n)"
        case .legacy: return "Legacy Wi-Fi (802.11a/b/g)"
        case .unknown: return "Wi-Fi"
        }
    }

    public static func formatShortGenerationLabel(_ generation: WifiGeneration) -> String {
        switch generation {
        case .wifi7: return "Wi-Fi 7"
        case .wifi6E: return "Wi-Fi 6E"
        case .wifi6: return "Wi-Fi 6"
        case .wifi5: return "Wi-Fi 5"
        case .wifi4: return "Wi-Fi 4"
        case .legacy: return "Legacy"
        case .unknown: return ""
        }
    }

    public static func formatCapabilityLabel(_ capability: WifiCapabilityProfile?) -> String {
        guard let capability, capability.maxGeneration != .unknown else {
            return "Wi-Fi capability unavailable"
        }
        var bands: [String] = []
        if capability.supportsDualBand || !capability.supports5Ghz {
            bands.append("2.4 GHz")
        }
        if capability.supports5Ghz {
            bands.append("5 GHz")
        }
        if capability.supports6Ghz {
            bands.append("6 GHz")
        }
        let gen = formatGenerationLabel(capability.maxGeneration)
        return bands.isEmpty ? gen : "\(gen) · \(bands.joined(separator: " / "))"
    }

    public static func assess(
        band: String?,
        radioType: String?,
        rssiDbm: Int,
        rxRateMbps: Int,
        txRateMbps: Int,
        adapterCapability: WifiCapabilityProfile?,
        hasStrong5GhzAlternative: Bool = false
    ) -> WifiLinkAssessment {
        let activeGen = parseGeneration(radioType: radioType, band: band)
        let activeLabel = formatGenerationLabel(activeGen)
        let capLabel = formatCapabilityLabel(adapterCapability)
        let isHighBand = isHighFrequencyBand(band)
        let effectiveRssi = rssiDbm < 0 ? rssiDbm : -60
        let linkRateMbps = max(rxRateMbps, txRateMbps)

        let isPeerTierLimited: Bool
        if let adapterCapability,
           adapterCapability.maxGeneration > .unknown,
           activeGen > .unknown,
           activeGen < adapterCapability.maxGeneration {
            isPeerTierLimited = true
        } else {
            isPeerTierLimited = false
        }

        let evaluated = evaluateSuitability(
            activeGen: activeGen,
            isHighBand: isHighBand,
            rssiDbm: effectiveRssi,
            linkRateMbps: linkRateMbps,
            hasStrong5GhzAlternative: hasStrong5GhzAlternative
        )

        var guidance = evaluated.guidance
        if isPeerTierLimited, let adapterCapability {
            let maxShort = formatShortGenerationLabel(adapterCapability.maxGeneration)
            let activeShort = formatShortGenerationLabel(activeGen)
            let rateHint = linkRateMbps > 0 ? " (\(linkRateMbps) Mbps)" : ""
            let tierNote = "This device supports \(maxShort), currently linked at \(activeShort)\(rateHint) — speed is limited by the connected device or router."
            guidance = guidance.isEmpty ? tierNote : "\(tierNote) \(guidance)"
        }

        return WifiLinkAssessment(
            activeGeneration: activeGen,
            activeGenerationLabel: activeLabel,
            adapterCapabilityLabel: capLabel,
            suitability: evaluated.suitability,
            suitabilityBadge: evaluated.badge,
            suitabilityGuidance: guidance,
            isPeerTierLimited: isPeerTierLimited
        )
    }

    public static func assessCandidate(
        band: String?,
        radioType: String?,
        signalPercent: Int,
        hasStrong5GhzAlternative: Bool,
        adapterCapability: WifiCapabilityProfile? = nil
    ) -> WifiLinkAssessment {
        let rssi = estimateRssiFromSignal(signalPercent)
        return assess(
            band: band,
            radioType: radioType,
            rssiDbm: rssi,
            rxRateMbps: 0,
            txRateMbps: 0,
            adapterCapability: adapterCapability,
            hasStrong5GhzAlternative: hasStrong5GhzAlternative
        )
    }

    public static func isHighFrequencyBand(_ band: String?) -> Bool {
        guard let band, !band.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            return false
        }
        return band.contains("5") || band.contains("6")
    }

    public static func estimateRssiFromSignal(_ signalPercent: Int) -> Int {
        let clamped = min(max(signalPercent, 0), 100)
        return Int((0.5 * Double(clamped) - 100.0).rounded())
    }

    private static func evaluateSuitability(
        activeGen: WifiGeneration,
        isHighBand: Bool,
        rssiDbm: Int,
        linkRateMbps: Int,
        hasStrong5GhzAlternative: Bool
    ) -> (suitability: LinkSuitability, badge: String, guidance: String) {
        if activeGen == .legacy {
            return (
                .notRecommended,
                "Not recommended · Legacy link",
                "Legacy 802.11a/b/g Wi-Fi is very slow for large transfers. Switch to a Wi-Fi 5/6 5 GHz link."
            )
        }
        if rssiDbm < -82 {
            return (
                .notRecommended,
                "Not recommended · Weak signal",
                "Signal is very weak. Move the devices closer together or use 2.4 GHz for better range through walls."
            )
        }
        if isHighBand && activeGen != .wifi4 {
            if rssiDbm >= -72 {
                let guidance = (linkRateMbps > 0 && linkRateMbps < 150)
                    ? "5 GHz band is ideal for short range, though the negotiated link rate is low — move closer or check for interference."
                    : "Best choice for fast, stable transfers when devices are in the same room."
                return (.recommendedMaxSpeed, "Recommended · Short-range max speed", guidance)
            }
            if rssiDbm >= -78 {
                return (
                    .acceptable,
                    "Acceptable · Moderate 5 GHz signal",
                    "Speeds are good nearby; move closer if you notice fluctuations, or switch to 2.4 GHz through multiple walls."
                )
            }
            return (
                .notRecommended,
                "Not recommended · Weak 5 GHz signal",
                "5 GHz signal is dropping sharply at this distance. Move closer or switch to 2.4 GHz for long-range stability."
            )
        }
        if hasStrong5GhzAlternative {
            return (
                .notRecommended,
                "Not recommended · Use 5 GHz instead",
                "A strong 5 GHz network is available and is significantly faster and less congested than 2.4 GHz."
            )
        }
        if rssiDbm >= -78 {
            return (
                .goodForLongRange,
                "Good for long range / through walls",
                "2.4 GHz reaches farther through walls, though peak transfer speeds are lower than 5 GHz."
            )
        }
        return (
            .notRecommended,
            "Not recommended · Weak 2.4 GHz signal",
            "Signal is too weak for reliable speed. Bring devices closer together."
        )
    }
}
