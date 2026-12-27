package dev.glide.transport.lan.network

import android.Manifest
import android.annotation.SuppressLint
import android.bluetooth.BluetoothManager
import android.content.Context
import android.content.pm.PackageManager
import android.net.wifi.ScanResult
import android.net.wifi.WifiManager
import android.os.Build
import androidx.core.content.ContextCompat
import dev.glide.core.pairing.GlideHotspotBridgeCodec
import dev.glide.transport.lan.discovery.HotspotBleSignaler
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

data class DiscoveredPcHotspot(
    val ssid: String,
    val hostDisplayName: String,
    val sessionNonce: String,
    val bandLabel: String,
    val signalPercent: Int,
    val rssiDbm: Int
)

sealed interface SuperGlideScanResult {
    data class Found(val links: List<DiscoveredPcHotspot>) : SuperGlideScanResult
    data object PermissionNeeded : SuperGlideScanResult
    data object RadiosOff : SuperGlideScanResult
    data object EmptyUseSystemPicker : SuperGlideScanResult
}

/**
 * Google Play zero-location compliant scanner for Glide Hotspot Share links (`GLIDE-BR1-<Nonce4>-<HostSlug>`).
 * - On Android 13-17 (API 33+): uses BLE `G1` beacons (`BLUETOOTH_SCAN` `neverForLocation`)
 *   and active-link inspection — never requires `ACCESS_FINE_LOCATION`!
 * - On Android 12 and below: also scans `WifiManager.scanResults`.
 */
object AndroidWifiBridgeScanner {

    @Suppress("DEPRECATION")
    @SuppressLint("MissingPermission")
    suspend fun scanNearbyPcHotspots(
        context: Context,
        triggerActiveScan: Boolean = true,
        bleBeacons: List<HotspotBleSignaler.DiscoveredSuperGlideBleBeacon> = emptyList()
    ): List<DiscoveredPcHotspot> = when (val res = scanDetailed(context, triggerActiveScan, bleBeacons)) {
        is SuperGlideScanResult.Found -> res.links
        else -> emptyList()
    }

    @Suppress("DEPRECATION")
    @SuppressLint("MissingPermission")
    suspend fun scanDetailed(
        context: Context,
        triggerActiveScan: Boolean = true,
        bleBeacons: List<HotspotBleSignaler.DiscoveredSuperGlideBleBeacon> = emptyList()
    ): SuperGlideScanResult = withContext(Dispatchers.IO) {
        val appContext = context.applicationContext
        val wifi = appContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
        val wifiOn = runCatching { wifi?.isWifiEnabled == true }.getOrDefault(false)
        val btAdapter = runCatching {
            (appContext.getSystemService(Context.BLUETOOTH_SERVICE) as? BluetoothManager)?.adapter
        }.getOrNull()
        val btOn = runCatching { btAdapter?.isEnabled == true }.getOrDefault(false)

        val merged = linkedMapOf<String, DiscoveredPcHotspot>()

        // 1. BLE Hotspot Share beacons (works on Android 12-17 with zero Location permission).
        for (beacon in bleBeacons) {
            val info = GlideHotspotBridgeCodec.tryParseBridgeSsid(beacon.ssid) ?: continue
            merged[info.ssid] = DiscoveredPcHotspot(
                ssid = info.ssid,
                hostDisplayName = info.hostDisplayName,
                sessionNonce = info.sessionNonce,
                bandLabel = "Hotspot Share",
                signalPercent = rssiToPercent(beacon.rssi),
                rssiDbm = beacon.rssi
            )
        }

        // 2. Currently associated Hotspot Share Wi-Fi SSID (works without scan permission).
        if (wifiOn && wifi != null) {
            val connectedSsid = runCatching { wifi.connectionInfo?.ssid?.trim('"') }.getOrNull()
            val connectedInfo = connectedSsid?.let { GlideHotspotBridgeCodec.tryParseBridgeSsid(it) }
            if (connectedInfo != null) {
                val freq = runCatching { wifi.connectionInfo?.frequency ?: 0 }.getOrDefault(0)
                val rssi = runCatching { wifi.connectionInfo?.rssi ?: -60 }.getOrDefault(-60)
                merged[connectedInfo.ssid] = DiscoveredPcHotspot(
                    ssid = connectedInfo.ssid,
                    hostDisplayName = connectedInfo.hostDisplayName,
                    sessionNonce = connectedInfo.sessionNonce,
                    bandLabel = frequencyToBandLabel(freq),
                    signalPercent = rssiToPercent(rssi),
                    rssiDbm = rssi
                )
            }
        }

        // 3. Legacy Wi-Fi scan results (only permitted without Location on API <= 32).
        if (Build.VERSION.SDK_INT <= Build.VERSION_CODES.S_V2 && wifiOn && wifi != null && hasLegacyWifiScanPermission(appContext)) {
            if (triggerActiveScan) {
                runCatching { wifi.startScan() }
            }
            val rawResults = runCatching { wifi.scanResults }.getOrNull().orEmpty()
            for (candidate in filterAndRank(rawResults)) {
                merged.putIfAbsent(candidate.ssid, candidate)
            }
        }

        if (merged.isNotEmpty()) {
            return@withContext SuperGlideScanResult.Found(
                merged.values.sortedWith { a, b -> compareCandidate(b, a) }
            )
        }

        if (!wifiOn && !btOn) {
            return@withContext SuperGlideScanResult.RadiosOff
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S && !hasNearbyOrBleScanPermission(appContext)) {
            return@withContext SuperGlideScanResult.PermissionNeeded
        }
        if (Build.VERSION.SDK_INT <= Build.VERSION_CODES.S_V2 && !hasLegacyWifiScanPermission(appContext)) {
            return@withContext SuperGlideScanResult.PermissionNeeded
        }
        SuperGlideScanResult.EmptyUseSystemPicker
    }

    internal fun filterAndRank(results: List<ScanResult>): List<DiscoveredPcHotspot> {
        val bestBySsid = linkedMapOf<String, DiscoveredPcHotspot>()
        for (result in results) {
            val ssid = extractSsid(result) ?: continue
            val beacon = GlideHotspotBridgeCodec.tryParseBridgeSsid(ssid) ?: continue
            val candidate = DiscoveredPcHotspot(
                ssid = beacon.ssid,
                hostDisplayName = beacon.hostDisplayName,
                sessionNonce = beacon.sessionNonce,
                bandLabel = frequencyToBandLabel(result.frequency),
                signalPercent = rssiToPercent(result.level),
                rssiDbm = result.level
            )
            val existing = bestBySsid[beacon.ssid]
            if (existing == null || compareCandidate(candidate, existing) > 0) {
                bestBySsid[beacon.ssid] = candidate
            }
        }
        return bestBySsid.values.sortedWith { a, b -> compareCandidate(b, a) }
    }

    @Suppress("DEPRECATION")
    private fun extractSsid(result: ScanResult): String? {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            val raw = runCatching { result.wifiSsid?.toString() }.getOrNull()
            if (!raw.isNullOrBlank()) {
                return raw.trim('"').takeIf { it.isNotEmpty() && it != "<unknown ssid>" }
            }
        }
        return runCatching { result.SSID }.getOrNull()
            ?.trim('"')
            ?.takeIf { it.isNotEmpty() && it != "<unknown ssid>" }
    }

    private fun frequencyToBandLabel(freqMhz: Int): String = when {
        freqMhz >= 5925 -> "6 GHz"
        freqMhz >= 4900 -> "5 GHz"
        freqMhz > 0 -> "2.4 GHz"
        else -> ""
    }

    private fun bandRank(band: String): Int = when {
        band.startsWith("6") -> 3
        band.startsWith("5") -> 2
        band.startsWith("2.4") -> 1
        else -> 0
    }

    private fun compareCandidate(a: DiscoveredPcHotspot, b: DiscoveredPcHotspot): Int {
        val bandDiff = bandRank(a.bandLabel).compareTo(bandRank(b.bandLabel))
        if (bandDiff != 0) return bandDiff
        return a.rssiDbm.compareTo(b.rssiDbm)
    }

    private fun rssiToPercent(rssiDbm: Int): Int =
        ((rssiDbm + 100) * 2).coerceIn(0, 100)

    private fun hasLegacyWifiScanPermission(context: Context): Boolean =
        ContextCompat.checkSelfPermission(context, Manifest.permission.ACCESS_FINE_LOCATION) == PackageManager.PERMISSION_GRANTED

    private fun hasNearbyOrBleScanPermission(context: Context): Boolean {
        val bleGranted = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            ContextCompat.checkSelfPermission(context, Manifest.permission.BLUETOOTH_SCAN) == PackageManager.PERMISSION_GRANTED
        } else false
        val nearbyGranted = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            ContextCompat.checkSelfPermission(context, Manifest.permission.NEARBY_WIFI_DEVICES) == PackageManager.PERMISSION_GRANTED
        } else false
        return bleGranted || nearbyGranted
    }
}
