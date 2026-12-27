package dev.glide.transport.lan.network

import android.annotation.SuppressLint
import android.content.Context
import android.net.wifi.ScanResult
import android.net.wifi.WifiManager
import android.os.Build
import dev.glide.core.ports.WifiCapabilityProfile
import dev.glide.core.ports.WifiGeneration
import dev.glide.core.ports.WifiLinkAssessment
import dev.glide.core.ports.WifiTechnologyAdvisor

data class AndroidActiveWifiSnapshot(
    val ssid: String?,
    val band: String,
    val frequencyMhz: Int,
    val rssiDbm: Int,
    val rxRateMbps: Int,
    val txRateMbps: Int,
    val radioType: String,
    val capability: WifiCapabilityProfile,
    val assessment: WifiLinkAssessment
)

/**
 * Queries active Android Wi-Fi generation (`WIFI_STANDARD_11BE/11AX/11AC/11N`), band,
 * RSSI, link speeds, and device max capability tier using platform APIs.
 * Never throws or blocks if permissions or Wi-Fi hardware are unavailable.
 */
object AndroidWifiLinkInspector {

    @Suppress("DEPRECATION")
    @SuppressLint("MissingPermission")
    fun inspect(context: Context): AndroidActiveWifiSnapshot? {
        val appContext = context.applicationContext
        val wifi = runCatching {
            appContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
        }.getOrNull() ?: return null

        val cap = readCapabilityProfile(wifi)
        if (!runCatching { wifi.isWifiEnabled }.getOrDefault(false)) {
            val assessment = WifiTechnologyAdvisor.assess(
                band = null,
                radioType = null,
                rssiDbm = 0,
                rxRateMbps = 0,
                txRateMbps = 0,
                adapterCapability = cap
            )
            return AndroidActiveWifiSnapshot(
                ssid = null,
                band = "",
                frequencyMhz = 0,
                rssiDbm = 0,
                rxRateMbps = 0,
                txRateMbps = 0,
                radioType = "",
                capability = cap,
                assessment = assessment
            )
        }

        val info = runCatching { wifi.connectionInfo }.getOrNull()
        val freqMhz = info?.frequency ?: 0
        val band = frequencyToBand(freqMhz)
        val rssi = info?.rssi?.takeIf { it in -120..-1 } ?: 0
        val txMbps = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            runCatching { info?.txLinkSpeedMbps ?: 0 }.getOrDefault(0).coerceAtLeast(0)
        } else {
            runCatching { info?.linkSpeed ?: 0 }.getOrDefault(0).coerceAtLeast(0)
        }
        val rxMbps = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            runCatching { info?.rxLinkSpeedMbps ?: 0 }.getOrDefault(0).coerceAtLeast(0)
        } else {
            txMbps
        }
        val rawStandard = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            runCatching { info?.wifiStandard ?: ScanResult.WIFI_STANDARD_UNKNOWN }.getOrDefault(ScanResult.WIFI_STANDARD_UNKNOWN)
        } else {
            ScanResult.WIFI_STANDARD_UNKNOWN
        }
        val radioType = mapWifiStandardToRadio(rawStandard)
        val rawSsid = runCatching { info?.ssid?.trim('"') }.getOrNull()
            ?.takeIf { it.isNotBlank() && it != "<unknown ssid>" }

        val assessment = WifiTechnologyAdvisor.assess(
            band = band.takeIf { it.isNotBlank() },
            radioType = radioType.takeIf { it.isNotBlank() },
            rssiDbm = rssi,
            rxRateMbps = rxMbps,
            txRateMbps = txMbps,
            adapterCapability = cap
        )

        return AndroidActiveWifiSnapshot(
            ssid = rawSsid,
            band = band,
            frequencyMhz = freqMhz,
            rssiDbm = rssi,
            rxRateMbps = rxMbps,
            txRateMbps = txMbps,
            radioType = radioType,
            capability = cap,
            assessment = assessment
        )
    }

    fun readCapabilityProfile(wifi: WifiManager): WifiCapabilityProfile {
        val supports5 = runCatching { wifi.is5GHzBandSupported }.getOrDefault(false)
        val supports6 = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            runCatching { wifi.is6GHzBandSupported }.getOrDefault(false)
        } else {
            false
        }
        val maxGen = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            when {
                Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
                    runCatching { wifi.isWifiStandardSupported(ScanResult.WIFI_STANDARD_11BE) }.getOrDefault(false) ->
                    WifiGeneration.Wifi7
                supports6 &&
                    runCatching { wifi.isWifiStandardSupported(ScanResult.WIFI_STANDARD_11AX) }.getOrDefault(false) ->
                    WifiGeneration.Wifi6E
                runCatching { wifi.isWifiStandardSupported(ScanResult.WIFI_STANDARD_11AX) }.getOrDefault(false) ->
                    WifiGeneration.Wifi6
                runCatching { wifi.isWifiStandardSupported(ScanResult.WIFI_STANDARD_11AC) }.getOrDefault(false) ->
                    WifiGeneration.Wifi5
                runCatching { wifi.isWifiStandardSupported(ScanResult.WIFI_STANDARD_11N) }.getOrDefault(false) ->
                    WifiGeneration.Wifi4
                else -> WifiGeneration.Unknown
            }
        } else if (supports5) {
            WifiGeneration.Wifi5
        } else {
            WifiGeneration.Wifi4
        }

        return WifiCapabilityProfile(
            maxGeneration = maxGen,
            supports5Ghz = supports5,
            supports6Ghz = supports6,
            supportsDualBand = supports5
        )
    }

    private fun mapWifiStandardToRadio(standard: Int): String = when {
        Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && standard == ScanResult.WIFI_STANDARD_11BE -> "802.11be"
        Build.VERSION.SDK_INT >= Build.VERSION_CODES.R && standard == ScanResult.WIFI_STANDARD_11AX -> "802.11ax"
        Build.VERSION.SDK_INT >= Build.VERSION_CODES.R && standard == ScanResult.WIFI_STANDARD_11AC -> "802.11ac"
        Build.VERSION.SDK_INT >= Build.VERSION_CODES.R && standard == ScanResult.WIFI_STANDARD_11N -> "802.11n"
        Build.VERSION.SDK_INT >= Build.VERSION_CODES.R && standard == ScanResult.WIFI_STANDARD_LEGACY -> "802.11g"
        else -> ""
    }

    private fun frequencyToBand(freqMhz: Int): String = when {
        freqMhz >= 5925 -> "6 GHz"
        freqMhz >= 4900 -> "5 GHz"
        freqMhz > 0 -> "2.4 GHz"
        else -> ""
    }
}
