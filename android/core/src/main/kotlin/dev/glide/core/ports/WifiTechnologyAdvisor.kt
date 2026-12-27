package dev.glide.core.ports

import kotlin.math.roundToInt

enum class WifiGeneration {
    Unknown,
    Legacy,
    Wifi4,
    Wifi5,
    Wifi6,
    Wifi6E,
    Wifi7
}

enum class LinkSuitability {
    RecommendedMaxSpeed,
    GoodForLongRange,
    Acceptable,
    NotRecommended
}

data class WifiCapabilityProfile(
    val maxGeneration: WifiGeneration,
    val supports5Ghz: Boolean,
    val supports6Ghz: Boolean,
    val supportsDualBand: Boolean
)

data class WifiLinkAssessment(
    val activeGeneration: WifiGeneration,
    val activeGenerationLabel: String,
    val adapterCapabilityLabel: String,
    val suitability: LinkSuitability,
    val suitabilityBadge: String,
    val suitabilityGuidance: String,
    val isPeerTierLimited: Boolean
) {
    fun formatCompactSummary(band: String? = null, rateMbps: Int = 0): String {
        val parts = mutableListOf<String>()
        if (activeGeneration != WifiGeneration.Unknown) {
            parts.add(activeGenerationLabel)
        }
        val cleanBand = band?.trim().orEmpty()
        if (cleanBand.isNotEmpty() && !cleanBand.equals("Auto", ignoreCase = true)) {
            parts.add(cleanBand)
        }
        if (rateMbps > 0) {
            parts.add("$rateMbps Mbps link")
        }
        return if (parts.isNotEmpty()) parts.joinToString(" · ") else adapterCapabilityLabel
    }
}

/**
 * Pure Kotlin JVM classifier (zero Android imports) matching `Glide.Core.Discovery.WifiTechnologyAdvisor`.
 * Maps IEEE 802.11 PHY standards, frequency bands, negotiated link rates, and RSSI into user-facing
 * Wi-Fi generation labels (Wi-Fi 4/5/6/6E/7), peer-tier mismatch explanations, and suitability guidance.
 */
object WifiTechnologyAdvisor {

    fun parseGeneration(radioType: String?, band: String? = null): WifiGeneration {
        val radio = radioType?.trim().orEmpty()
        val normalizedBand = band?.trim().orEmpty()

        if (radio.contains("802.11be", ignoreCase = true) ||
            radio.contains("EHT", ignoreCase = true) ||
            radio.contains("Wi-Fi 7", ignoreCase = true)
        ) {
            return WifiGeneration.Wifi7
        }

        if (radio.contains("802.11ax", ignoreCase = true) ||
            radio.contains("HE", ignoreCase = true) ||
            radio.contains("Wi-Fi 6", ignoreCase = true)
        ) {
            return if (normalizedBand.contains("6 GHz", ignoreCase = true) ||
                normalizedBand == "6" ||
                radio.contains("6E", ignoreCase = true)
            ) {
                WifiGeneration.Wifi6E
            } else {
                WifiGeneration.Wifi6
            }
        }

        if (radio.contains("802.11ac", ignoreCase = true) ||
            radio.contains("VHT", ignoreCase = true) ||
            radio.contains("Wi-Fi 5", ignoreCase = true)
        ) {
            return WifiGeneration.Wifi5
        }

        if (radio.contains("802.11n", ignoreCase = true) ||
            radio.equals("HT", ignoreCase = true) ||
            radio.contains("Wi-Fi 4", ignoreCase = true)
        ) {
            return WifiGeneration.Wifi4
        }

        if (radio.contains("802.11a", ignoreCase = true) ||
            radio.contains("802.11b", ignoreCase = true) ||
            radio.contains("802.11g", ignoreCase = true) ||
            radio.contains("OFDM", ignoreCase = true) ||
            radio.contains("ERP", ignoreCase = true) ||
            radio.contains("DSSS", ignoreCase = true)
        ) {
            return WifiGeneration.Legacy
        }

        return WifiGeneration.Unknown
    }

    fun formatGenerationLabel(generation: WifiGeneration): String = when (generation) {
        WifiGeneration.Wifi7 -> "Wi-Fi 7 (802.11be)"
        WifiGeneration.Wifi6E -> "Wi-Fi 6E (6 GHz)"
        WifiGeneration.Wifi6 -> "Wi-Fi 6 (802.11ax)"
        WifiGeneration.Wifi5 -> "Wi-Fi 5 (802.11ac)"
        WifiGeneration.Wifi4 -> "Wi-Fi 4 (802.11n)"
        WifiGeneration.Legacy -> "Legacy Wi-Fi (802.11a/b/g)"
        WifiGeneration.Unknown -> "Wi-Fi"
    }

    fun formatShortGenerationLabel(generation: WifiGeneration): String = when (generation) {
        WifiGeneration.Wifi7 -> "Wi-Fi 7"
        WifiGeneration.Wifi6E -> "Wi-Fi 6E"
        WifiGeneration.Wifi6 -> "Wi-Fi 6"
        WifiGeneration.Wifi5 -> "Wi-Fi 5"
        WifiGeneration.Wifi4 -> "Wi-Fi 4"
        WifiGeneration.Legacy -> "Legacy"
        WifiGeneration.Unknown -> ""
    }

    fun formatCapabilityLabel(capability: WifiCapabilityProfile?): String {
        if (capability == null || capability.maxGeneration == WifiGeneration.Unknown) {
            return "Wi-Fi capability unavailable"
        }
        val bands = mutableListOf<String>()
        if (capability.supportsDualBand || !capability.supports5Ghz) {
            bands.add("2.4 GHz")
        }
        if (capability.supports5Ghz) {
            bands.add("5 GHz")
        }
        if (capability.supports6Ghz) {
            bands.add("6 GHz")
        }
        val gen = formatGenerationLabel(capability.maxGeneration)
        return if (bands.isNotEmpty()) "$gen · ${bands.joinToString(" / ")}" else gen
    }

    fun assess(
        band: String?,
        radioType: String?,
        rssiDbm: Int,
        rxRateMbps: Int,
        txRateMbps: Int,
        adapterCapability: WifiCapabilityProfile?,
        hasStrong5GhzAlternative: Boolean = false
    ): WifiLinkAssessment {
        val activeGen = parseGeneration(radioType, band)
        val activeLabel = formatGenerationLabel(activeGen)
        val capLabel = formatCapabilityLabel(adapterCapability)
        val isHighBand = isHighFrequencyBand(band)
        val effectiveRssi = if (rssiDbm < 0) rssiDbm else -60
        val linkRateMbps = maxOf(rxRateMbps, txRateMbps)

        val isPeerTierLimited = adapterCapability != null &&
            adapterCapability.maxGeneration.ordinal > WifiGeneration.Unknown.ordinal &&
            activeGen.ordinal > WifiGeneration.Unknown.ordinal &&
            activeGen.ordinal < adapterCapability.maxGeneration.ordinal

        val (suitability, badge, baseGuidance) = evaluateSuitability(
            activeGen = activeGen,
            isHighBand = isHighBand,
            rssiDbm = effectiveRssi,
            linkRateMbps = linkRateMbps,
            hasStrong5GhzAlternative = hasStrong5GhzAlternative
        )

        val guidance = if (isPeerTierLimited) {
            val maxShort = formatShortGenerationLabel(adapterCapability.maxGeneration)
            val activeShort = formatShortGenerationLabel(activeGen)
            val rateHint = if (linkRateMbps > 0) " ($linkRateMbps Mbps)" else ""
            val tierNote = "This device supports $maxShort, currently linked at $activeShort$rateHint — speed is limited by the connected device or router."
            if (baseGuidance.isBlank()) tierNote else "$tierNote $baseGuidance"
        } else {
            baseGuidance
        }

        return WifiLinkAssessment(
            activeGeneration = activeGen,
            activeGenerationLabel = activeLabel,
            adapterCapabilityLabel = capLabel,
            suitability = suitability,
            suitabilityBadge = badge,
            suitabilityGuidance = guidance,
            isPeerTierLimited = isPeerTierLimited
        )
    }

    fun assessCandidate(
        band: String?,
        radioType: String?,
        signalPercent: Int,
        hasStrong5GhzAlternative: Boolean,
        adapterCapability: WifiCapabilityProfile? = null
    ): WifiLinkAssessment = assess(
        band = band,
        radioType = radioType,
        rssiDbm = estimateRssiFromSignal(signalPercent),
        rxRateMbps = 0,
        txRateMbps = 0,
        adapterCapability = adapterCapability,
        hasStrong5GhzAlternative = hasStrong5GhzAlternative
    )

    fun isHighFrequencyBand(band: String?): Boolean {
        if (band.isNullOrBlank()) return false
        return band.contains("5") || band.contains("6")
    }

    fun estimateRssiFromSignal(signalPercent: Int): Int =
        ((0.5 * signalPercent.coerceIn(0, 100)) - 100.0).roundToInt()

    private fun evaluateSuitability(
        activeGen: WifiGeneration,
        isHighBand: Boolean,
        rssiDbm: Int,
        linkRateMbps: Int,
        hasStrong5GhzAlternative: Boolean
    ): Triple<LinkSuitability, String, String> {
        if (activeGen == WifiGeneration.Legacy) {
            return Triple(
                LinkSuitability.NotRecommended,
                "Not recommended · Legacy link",
                "Legacy 802.11a/b/g Wi-Fi is very slow for large transfers. Switch to a Wi-Fi 5/6 5 GHz link."
            )
        }
        if (rssiDbm < -82) {
            return Triple(
                LinkSuitability.NotRecommended,
                "Not recommended · Weak signal",
                "Signal is very weak. Move the devices closer together or use 2.4 GHz for better range through walls."
            )
        }
        if (isHighBand && activeGen != WifiGeneration.Wifi4) {
            if (rssiDbm >= -72) {
                val hint = if (linkRateMbps in 1..149) {
                    "5 GHz band is ideal for short range, though the negotiated link rate is low — move closer or check for interference."
                } else {
                    "Best choice for fast, stable transfers when devices are in the same room."
                }
                return Triple(
                    LinkSuitability.RecommendedMaxSpeed,
                    "Recommended · Short-range max speed",
                    hint
                )
            }
            if (rssiDbm >= -78) {
                return Triple(
                    LinkSuitability.Acceptable,
                    "Acceptable · Moderate 5 GHz signal",
                    "Speeds are good nearby; move closer if you notice fluctuations, or switch to 2.4 GHz through multiple walls."
                )
            }
            return Triple(
                LinkSuitability.NotRecommended,
                "Not recommended · Weak 5 GHz signal",
                "5 GHz signal is dropping sharply at this distance. Move closer or switch to 2.4 GHz for long-range stability."
            )
        }
        if (hasStrong5GhzAlternative) {
            return Triple(
                LinkSuitability.NotRecommended,
                "Not recommended · Use 5 GHz instead",
                "A strong 5 GHz network is available and is significantly faster and less congested than 2.4 GHz."
            )
        }
        if (rssiDbm >= -78) {
            return Triple(
                LinkSuitability.GoodForLongRange,
                "Good for long range / through walls",
                "2.4 GHz reaches farther through walls, though peak transfer speeds are lower than 5 GHz."
            )
        }
        return Triple(
            LinkSuitability.NotRecommended,
            "Not recommended · Weak 2.4 GHz signal",
            "Signal is too weak for reliable speed. Bring devices closer together."
        )
    }
}
