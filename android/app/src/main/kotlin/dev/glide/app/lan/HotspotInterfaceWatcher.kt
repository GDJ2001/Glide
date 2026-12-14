package dev.glide.app.lan

import android.content.Context
import android.net.wifi.WifiManager
import dev.glide.transport.lan.network.AndroidHotspotConnections
import dev.glide.transport.lan.network.isLocalHotspotInterfaceName
import dev.glide.transport.lan.network.isSoftApInterfaceCandidate
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.net.Inet4Address
import java.net.NetworkInterface

internal object HotspotInterfaceWatcher {

    internal fun isExternalSoftApInterfaceName(
        rawName: String,
        isWifiStaEnabled: Boolean,
        wifiApEnabled: Boolean
    ): Boolean {
        val name = rawName.trim().lowercase()
        // Wi-Fi Direct interfaces (e.g. p2p-wlan0-0 on a P2P client, or p2p0 on a GO owned via
        // AndroidHotspotConnections.host) must never be mistaken for an external system SoftAP.
        if (name.startsWith("p2p")) return false
        return isSoftApInterfaceCandidate(name, isWifiStaEnabled) ||
            (wifiApEnabled && isLocalHotspotInterfaceName(name))
    }

    @Suppress("DEPRECATION")
    suspend fun hasActiveHotspotIpv4(context: Context? = null): Boolean = withContext(Dispatchers.IO) {
        if (AndroidHotspotConnections.host?.addresses?.isNotEmpty() == true) {
            return@withContext true
        }
        val wifi = context?.applicationContext?.getSystemService(Context.WIFI_SERVICE) as? WifiManager
        val wifiStaEnabled = runCatching { wifi?.isWifiEnabled }.getOrNull() ?: true
        val wifiApEnabled = isWifiApEnabled(wifi)
        val clientAddrs = AndroidHotspotConnections.clientAddresses

        runCatching {
            val interfaces = NetworkInterface.getNetworkInterfaces() ?: return@runCatching false
            interfaces.asSequence().any { ni ->
                if (!ni.isUp || ni.isLoopback) return@any false
                if (!isExternalSoftApInterfaceName(ni.name.orEmpty(), wifiStaEnabled, wifiApEnabled)) {
                    return@any false
                }
                ni.inetAddresses.asSequence().any { addr ->
                    val hostIp = addr.hostAddress
                    addr is Inet4Address &&
                        !addr.isLoopbackAddress &&
                        addr.isSiteLocalAddress &&
                        (hostIp == null || hostIp !in clientAddrs)
                }
            }
        }.getOrDefault(false)
    }

    private fun isWifiApEnabled(wifiManager: WifiManager?): Boolean {
        if (wifiManager == null) return false
        val byBool = runCatching {
            wifiManager.javaClass.getMethod("isWifiApEnabled").invoke(wifiManager) as? Boolean
        }.getOrNull()
        if (byBool == true) return true
        val state = runCatching {
            wifiManager.javaClass.getMethod("getWifiApState").invoke(wifiManager) as? Int
        }.getOrNull()
        return state == 13 // WifiManager.WIFI_AP_STATE_ENABLED
    }
}
