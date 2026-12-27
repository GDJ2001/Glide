package dev.glide.core.ports

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class WifiTechnologyAdvisorTest {

    @Test
    fun parseGeneration_mapsAllStandardPhyStrings() {
        assertEquals(WifiGeneration.Wifi7, WifiTechnologyAdvisor.parseGeneration("802.11be", "5 GHz"))
        assertEquals(WifiGeneration.Wifi6E, WifiTechnologyAdvisor.parseGeneration("802.11ax", "6 GHz"))
        assertEquals(WifiGeneration.Wifi6, WifiTechnologyAdvisor.parseGeneration("802.11ax", "5 GHz"))
        assertEquals(WifiGeneration.Wifi5, WifiTechnologyAdvisor.parseGeneration("802.11ac", "5 GHz"))
        assertEquals(WifiGeneration.Wifi4, WifiTechnologyAdvisor.parseGeneration("802.11n", "2.4 GHz"))
        assertEquals(WifiGeneration.Legacy, WifiTechnologyAdvisor.parseGeneration("802.11g", "2.4 GHz"))
        assertEquals(WifiGeneration.Unknown, WifiTechnologyAdvisor.parseGeneration("", "5 GHz"))
    }

    @Test
    fun assess_explainsPeerTierMismatchWhenWifi6DeviceLinksAtWifi5() {
        val cap = WifiCapabilityProfile(
            maxGeneration = WifiGeneration.Wifi6,
            supports5Ghz = true,
            supports6Ghz = false,
            supportsDualBand = true
        )
        val result = WifiTechnologyAdvisor.assess(
            band = "5 GHz",
            radioType = "802.11ac",
            rssiDbm = -62,
            rxRateMbps = 866,
            txRateMbps = 866,
            adapterCapability = cap
        )

        assertEquals(WifiGeneration.Wifi5, result.activeGeneration)
        assertTrue(result.isPeerTierLimited)
        assertEquals(LinkSuitability.RecommendedMaxSpeed, result.suitability)
        assertEquals("Recommended · Short-range max speed", result.suitabilityBadge)
        assertTrue(result.suitabilityGuidance.contains("Wi-Fi 6"))
        assertTrue(result.suitabilityGuidance.contains("Wi-Fi 5"))
    }

    @Test
    fun assessCandidate_flags24GhzNotRecommendedWhenStrong5GhzAvailable() {
        val withAlt = WifiTechnologyAdvisor.assessCandidate(
            band = "2.4 GHz",
            radioType = "802.11ax",
            signalPercent = 86,
            hasStrong5GhzAlternative = true
        )
        assertEquals(LinkSuitability.NotRecommended, withAlt.suitability)
        assertTrue(withAlt.suitabilityBadge.contains("Use 5 GHz instead"))

        val alone = WifiTechnologyAdvisor.assessCandidate(
            band = "2.4 GHz",
            radioType = "802.11n",
            signalPercent = 68,
            hasStrong5GhzAlternative = false
        )
        assertEquals(LinkSuitability.GoodForLongRange, alone.suitability)
    }
}
