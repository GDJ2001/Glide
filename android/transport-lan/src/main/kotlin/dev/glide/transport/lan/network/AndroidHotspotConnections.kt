package dev.glide.transport.lan.network

import android.annotation.SuppressLint
import android.content.Context
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.wifi.SoftApConfiguration
import android.net.wifi.WifiConfiguration
import android.net.wifi.WifiManager
import android.net.wifi.WifiNetworkSpecifier
import android.net.wifi.p2p.WifiP2pConfig
import android.net.wifi.p2p.WifiP2pGroup
import android.net.wifi.p2p.WifiP2pInfo
import android.net.wifi.p2p.WifiP2pManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import dev.glide.core.pairing.GlideHotspotBridgeCodec
import dev.glide.core.pairing.HotspotInvitationCodec
import dev.glide.core.pairing.LanEndpoint
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.io.Closeable
import java.net.Inet4Address
import java.net.NetworkInterface
import java.util.UUID
import kotlin.coroutines.resume

/** Leases keep a group or requested Wi-Fi connection alive until Glide's transfer service is done. */
object AndroidHotspotConnections {
    class Host internal constructor(
        val ssid: String,
        val passphrase: String,
        val addresses: Set<String>,
        val security: String = HotspotInvitationCodec.SECURITY_WPA2,
        val isExternalSystemHotspot: Boolean = false,
        private val release: () -> Unit
    ) : Closeable {
        override fun close() = release()
        override fun toString(): String = "Hotspot host (credentials redacted)"
    }

    private class Client(
        val network: Network?,
        val release: () -> Unit,
        val localAddresses: Set<String> = emptySet(),
        val isPersistentBridge: Boolean = false,
        val ssid: String? = null,
        val gatewayAddress: String? = null
    )
    @Volatile var host: Host? = null
        private set
    @Volatile private var client: Client? = null
    val preferredNetwork: Network? get() = client?.network
    val clientAddresses: Set<String> get() = client?.localAddresses.orEmpty()
    val activeClientGatewayIp: String? get() = client?.gatewayAddress
    private val _activePersistentBridgeSsid = MutableStateFlow<String?>(null)
    val activePersistentBridgeSsid: StateFlow<String?> = _activePersistentBridgeSsid.asStateFlow()
    private val _activeHostedSsid = MutableStateFlow<String?>(null)
    val activeHostedSsid: StateFlow<String?> = _activeHostedSsid.asStateFlow()
    private var claimedHost: Host? = null
    private var claimedClient: Client? = null
    private var generation = 0L

    internal enum class HotspotHostStrategy {
        LOCAL_ONLY_THEN_P2P,
        P2P_THEN_LOCAL_ONLY,
        LOCAL_ONLY_ONLY
    }

    internal fun selectHotspotHostStrategy(
        sdkInt: Int,
        wifiEnabled: Boolean,
        staApConcurrencySupported: Boolean
    ): HotspotHostStrategy = when {
        !wifiEnabled -> HotspotHostStrategy.LOCAL_ONLY_ONLY
        sdkInt >= Build.VERSION_CODES.R && staApConcurrencySupported -> HotspotHostStrategy.LOCAL_ONLY_THEN_P2P
        else -> HotspotHostStrategy.P2P_THEN_LOCAL_ONLY
    }

    internal fun isDirectP2pSsid(ssid: String): Boolean = ssid.startsWith("DIRECT-")

    fun isStaApConcurrencySupported(context: Context): Boolean =
        Build.VERSION.SDK_INT >= Build.VERSION_CODES.R && runCatching {
            context.applicationContext.getSystemService(WifiManager::class.java)?.isStaApConcurrencySupported
        }.getOrNull() == true

    @Suppress("DEPRECATION")
    fun isWifiEnabled(context: Context): Boolean = runCatching {
        context.applicationContext.getSystemService(WifiManager::class.java)?.isWifiEnabled
    }.getOrNull() == true

    @Synchronized
    fun hasActiveHost(): Boolean {
        pruneStaleHostIfDown()
        return host != null || claimedHost != null
    }

    private fun syncActiveHostedSsidLocked() {
        _activeHostedSsid.value = (host ?: claimedHost)?.ssid?.takeIf { it.isNotBlank() }
    }

    @Synchronized
    fun setActiveHostForTesting(
        ssid: String,
        passphrase: String,
        addresses: Set<String>,
        security: String = "WPA2",
        isExternalSystemHotspot: Boolean = false,
        release: () -> Unit = {}
    ) {
        host = Host(
            ssid = ssid,
            passphrase = passphrase,
            addresses = addresses,
            security = security,
            isExternalSystemHotspot = isExternalSystemHotspot,
            release = release
        )
        claimedHost = null
        syncActiveHostedSsidLocked()
    }

    @Synchronized
    fun closeActiveHost() {
        generation++
        val active = host ?: claimedHost
        if (active != null) {
            runCatching { active.close() }
        }
        host = null
        claimedHost = null
        _activeHostedSsid.value = null
    }

    fun hasExternalSystemSoftAp(context: Context): Boolean {
        val active = synchronized(this) {
            pruneStaleHostIfDown()
            host ?: claimedHost
        }
        if (active != null) return false
        val wifiStaEnabled = isWifiEnabled(context)
        return externalSoftApAddresses(wifiStaEnabled).isNotEmpty()
    }

    fun listHotspotAddresses(context: Context? = null): List<Inet4Address> {
        val wifiStaEnabled = context?.let { isWifiEnabled(it) } ?: false
        val activeHostAddrs = synchronized(this) {
            pruneStaleHostIfDown()
            (host ?: claimedHost)?.addresses.orEmpty()
        }
        return runCatching {
            NetworkInterface.getNetworkInterfaces()?.asSequence().orEmpty()
                .filter { it.isUp && !it.isLoopback }
                .flatMap { ni ->
                    val name = ni.name.orEmpty()
                    val isSoftAp = isSoftApInterfaceCandidate(name, wifiStaEnabled)
                    ni.inetAddresses.asSequence()
                        .filterIsInstance<Inet4Address>()
                        .filter { addr ->
                            val hostIp = addr.hostAddress
                            !addr.isLoopbackAddress && !addr.isLinkLocalAddress &&
                                ((hostIp != null && hostIp in activeHostAddrs) ||
                                    (isSoftAp && addr.isSiteLocalAddress) ||
                                    isWellKnownHotspotSubnet(addr))
                        }
                }
                .distinctBy { it.hostAddress }
                .toList()
        }.getOrDefault(emptyList())
    }

    @Synchronized
    fun claimCurrentLease(): () -> Unit {
        pruneStaleHostIfDown()
        val ownedHost = host
        val ownedClient = client
        if (ownedHost != null) claimedHost = ownedHost
        if (ownedClient != null) claimedClient = ownedClient
        return {
            synchronized(this) {
                if (ownedHost != null && (host === ownedHost || claimedHost === ownedHost)) {
                    runCatching { ownedHost.close() }
                    if (host === ownedHost) host = null
                    if (claimedHost === ownedHost) claimedHost = null
                    syncActiveHostedSsidLocked()
                }
                if (ownedClient != null && !ownedClient.isPersistentBridge && (client === ownedClient || claimedClient === ownedClient)) {
                    runCatching { ownedClient.release() }
                    if (client === ownedClient) client = null
                    if (claimedClient === ownedClient) claimedClient = null
                }
            }
        }
    }

    @Synchronized
    fun hasPersistentBridgeClient(): Boolean =
        client?.isPersistentBridge == true || claimedClient?.isPersistentBridge == true

    @Synchronized
    internal fun setPersistentBridgeClientForTesting(
        ssid: String,
        release: () -> Unit,
        gatewayAddress: String? = null
    ) {
        releaseAllClientsLocked()
        client = Client(
            network = null,
            release = release,
            isPersistentBridge = true,
            ssid = ssid,
            gatewayAddress = gatewayAddress
        )
        _activePersistentBridgeSsid.value = ssid
    }

    /**
     * Prioritizes or prepends the active Hotspot Share DHCP gateway IPv4 address when a QR code
     * was minted on a multi-NIC host or while the host's virtual hotspot adapter was still dormant.
     */
    fun enrichEndpointsWithActiveGateway(endpoints: List<LanEndpoint>): List<LanEndpoint> {
        val gateway = activeClientGatewayIp?.takeIf { it.isNotBlank() } ?: return endpoints
        val defaultPort = endpoints.firstOrNull { it.port > 0 }?.port ?: return endpoints
        val result = ArrayList<LanEndpoint>(4)
        val existingGateway = endpoints.firstOrNull { it.address.equals(gateway, ignoreCase = true) }
        result.add(existingGateway ?: LanEndpoint(gateway, defaultPort))
        for (ep in endpoints) {
            if (result.size >= 4) break
            if (!ep.address.equals(gateway, ignoreCase = true)) {
                result.add(ep)
            }
        }
        return result
    }

    @Synchronized
    fun claimHostLease(): () -> Unit {
        pruneStaleHostIfDown()
        val ownedHost = host ?: return {}
        claimedHost = ownedHost
        return {
            synchronized(this) {
                if (host === ownedHost || claimedHost === ownedHost) {
                    runCatching { ownedHost.close() }
                    if (host === ownedHost) host = null
                    if (claimedHost === ownedHost) claimedHost = null
                    syncActiveHostedSsidLocked()
                }
            }
        }
    }

    @Synchronized
    fun claimClientLease(): () -> Unit {
        val ownedClient = client ?: return {}
        if (ownedClient.isPersistentBridge) return {}
        claimedClient = ownedClient
        return {
            synchronized(this) {
                if (client === ownedClient || claimedClient === ownedClient) {
                    runCatching { ownedClient.release() }
                    if (client === ownedClient) client = null
                    if (claimedClient === ownedClient) claimedClient = null
                }
            }
        }
    }

    @Synchronized
    fun isHostClaimed(targetHost: Host?): Boolean = targetHost != null && claimedHost === targetHost

    @Synchronized
    fun releaseClaimedClient() {
        val ownedClient = client ?: claimedClient ?: return
        if (ownedClient.isPersistentBridge) return
        runCatching { ownedClient.release() }
        client = null
        claimedClient = null
    }

    private fun releaseAllClientsLocked() {
        val ownedClient = client ?: claimedClient
        if (ownedClient != null) {
            runCatching { ownedClient.release() }
        }
        client = null
        claimedClient = null
        _activePersistentBridgeSsid.value = null
    }

    @Synchronized
    fun cancelJoin() {
        generation++
        releaseAllClientsLocked()
    }

    @Synchronized
    fun closeUnclaimed() {
        generation++
        if (host !== claimedHost) {
            runCatching { host?.close() }
            host = null
            syncActiveHostedSsidLocked()
        }
        if (client !== claimedClient && client?.isPersistentBridge != true) {
            runCatching { client?.release?.invoke() }
            client = null
        }
    }

    @Synchronized
    private fun pruneStaleHostIfDown() {
        val activeHost = host ?: claimedHost ?: return
        val activeAddrs = localAddresses()
        if (activeAddrs.none { it in activeHost.addresses }) {
            runCatching { activeHost.close() }
            if (host === activeHost) host = null
            if (claimedHost === activeHost) claimedHost = null
            syncActiveHostedSsidLocked()
        }
    }

    @Synchronized
    private fun beginSetup(forHost: Boolean): Long? {
        pruneStaleHostIfDown()
        // Starting a new client join or hotspot host supersedes any prior client lease.
        releaseAllClientsLocked()
        if (forHost && claimedHost != null) {
            // Explicit host request while a previous host was claimed closes the old host first.
            runCatching { claimedHost?.close() }
            if (host === claimedHost) host = null
            claimedHost = null
            syncActiveHostedSsidLocked()
        }
        closeUnclaimed()
        return generation
    }

    @SuppressLint("MissingPermission")
    suspend fun createHost(context: Context, hostDeviceName: String? = null): Host? {
        val attempt = beginSetup(forHost = true) ?: return null
        val appContext = context.applicationContext
        var reservation: Host? = null
        var published = false
        try {
            withContext(Dispatchers.IO) {
                val wifiEnabled = isWifiEnabled(appContext)
                reservation = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    val order = p2pBandOrder()
                    when (
                        selectHotspotHostStrategy(
                            sdkInt = Build.VERSION.SDK_INT,
                            wifiEnabled = wifiEnabled,
                            staApConcurrencySupported = isStaApConcurrencySupported(appContext)
                        )
                    ) {
                        HotspotHostStrategy.LOCAL_ONLY_THEN_P2P ->
                            createLocalOnlyHost(appContext)
                                ?: order.firstNotNullOfOrNull { createP2pHost(appContext, it, hostDeviceName) }
                                ?: attachExternalSystemSoftAp(appContext)
                        HotspotHostStrategy.P2P_THEN_LOCAL_ONLY ->
                            order.firstNotNullOfOrNull { createP2pHost(appContext, it, hostDeviceName) }
                                ?: createLocalOnlyHost(appContext)
                                ?: attachExternalSystemSoftAp(appContext)
                        HotspotHostStrategy.LOCAL_ONLY_ONLY ->
                            createLocalOnlyHost(appContext)
                                ?: attachExternalSystemSoftAp(appContext)
                    }
                } else {
                    createLegacyAwareHost(appContext, wasWifiEnabled = wifiEnabled)
                }
            }
            return synchronized(this) {
                if (generation != attempt) return@synchronized null
                host = reservation
                published = true
                syncActiveHostedSsidLocked()
                reservation
            }
        } finally {
            if (!published) reservation?.close()
        }
    }

    @Suppress("DEPRECATION")
    @SuppressLint("MissingPermission")
    private suspend fun createLegacyAwareHost(context: Context, wasWifiEnabled: Boolean): Host? {
        val wifi = context.getSystemService(WifiManager::class.java)
        val restoreWifi = {
            if (wifi != null) {
                runCatching {
                    if (wifi.isWifiEnabled != wasWifiEnabled) {
                        wifi.setWifiEnabled(wasWifiEnabled)
                    }
                }
            }
            Unit
        }
        createLocalOnlyHost(context)?.let { return it }
        attachExternalSystemSoftAp(context)?.let { return it }

        if (wasWifiEnabled && wifi != null) {
            // Single-radio Android 8/9: disable STA Wi-Fi momentarily so LocalOnlyHotspot can start.
            runCatching { wifi.setWifiEnabled(false) }
            waitForWifiState(wifi, expectedEnabled = false, timeoutMs = 2_500L)
            createLocalOnlyHost(context)?.let { lohs ->
                return Host(
                    ssid = lohs.ssid,
                    passphrase = lohs.passphrase,
                    addresses = lohs.addresses,
                    security = lohs.security,
                    isExternalSystemHotspot = lohs.isExternalSystemHotspot
                ) {
                    runCatching { lohs.close() }
                    restoreWifi()
                }
            }
            runCatching { wifi.setWifiEnabled(true) }
            waitForWifiState(wifi, expectedEnabled = true, timeoutMs = 3_500L)
        } else if (!wasWifiEnabled && wifi != null) {
            // Last resort on API 26-28: enable Wi-Fi STA so legacy Wi-Fi Direct GO can advertise.
            runCatching { wifi.setWifiEnabled(true) }
            waitForWifiState(wifi, expectedEnabled = true, timeoutMs = 3_500L)
        }

        val p2p = createLegacyP2pHost(context)
        if (p2p != null) {
            return Host(
                ssid = p2p.ssid,
                passphrase = p2p.passphrase,
                addresses = p2p.addresses,
                security = p2p.security,
                isExternalSystemHotspot = p2p.isExternalSystemHotspot
            ) {
                runCatching { p2p.close() }
                restoreWifi()
            }
        }
        restoreWifi()
        return null
    }

    private fun attachExternalSystemSoftAp(context: Context): Host? {
        val addrs = externalSoftApAddresses(isWifiEnabled(context))
        if (addrs.isEmpty()) return null
        return Host(
            ssid = "",
            passphrase = "",
            addresses = addrs,
            security = HotspotInvitationCodec.SECURITY_OPEN,
            isExternalSystemHotspot = true,
            release = {}
        )
    }

    @Suppress("DEPRECATION")
    private suspend fun waitForWifiState(
        wifi: WifiManager,
        expectedEnabled: Boolean,
        timeoutMs: Long
    ): Boolean {
        val deadline = System.currentTimeMillis() + timeoutMs
        while (System.currentTimeMillis() < deadline) {
            val enabled = runCatching { wifi.isWifiEnabled }.getOrNull() == expectedEnabled
            if (enabled) return true
            delay(150L)
        }
        return runCatching { wifi.isWifiEnabled }.getOrNull() == expectedEnabled
    }

    @androidx.annotation.RequiresApi(Build.VERSION_CODES.Q)
    internal fun p2pBandOrder(): List<Int> =
        listOf(
            WifiP2pConfig.GROUP_OWNER_BAND_AUTO,
            WifiP2pConfig.GROUP_OWNER_BAND_2GHZ,
            WifiP2pConfig.GROUP_OWNER_BAND_5GHZ
        )

    @SuppressLint("MissingPermission")
    @androidx.annotation.RequiresApi(Build.VERSION_CODES.Q)
    private suspend fun createP2pHost(
        context: Context,
        operatingBand: Int,
        hostDeviceName: String? = null
    ): Host? {
        val manager = context.getSystemService(WifiP2pManager::class.java) ?: return null
        val channel = runCatching { manager.initialize(context, Looper.getMainLooper(), null) }.getOrNull()
            ?: return null
        var created = false
        var retained = false
        try {
            val existing = withTimeoutOrNull(1500) { GroupReply(requestGroup(manager, channel)) } ?: return null
            if (existing.group != null) {
                val removed = withTimeoutOrNull(2_000L) {
                    suspendCancellableCoroutine { continuation ->
                        try {
                            manager.removeGroup(channel, object : WifiP2pManager.ActionListener {
                                override fun onSuccess() {
                                    if (continuation.isActive) continuation.resume(true)
                                }
                                override fun onFailure(reason: Int) {
                                    if (continuation.isActive) continuation.resume(false)
                                }
                            })
                        } catch (_: Exception) {
                            if (continuation.isActive) continuation.resume(false)
                        }
                    }
                } == true
                if (!removed) return null
                delay(300L)
            }
            val creds = GlideHotspotBridgeCodec.createPhoneDirectSessionCredentials(
                hostDeviceName?.takeIf { it.isNotBlank() } ?: Build.MODEL
            )
            val config = WifiP2pConfig.Builder()
                .setNetworkName(creds.ssid)
                .setPassphrase(creds.passphrase)
                .enablePersistentMode(false)
                .setGroupOperatingBand(operatingBand)
                .build()
            created = withTimeoutOrNull(5000) {
                suspendCancellableCoroutine { continuation ->
                    try {
                        manager.createGroup(channel, config, object : WifiP2pManager.ActionListener {
                            override fun onSuccess() {
                                continuation.resume(true) { _, _, _ ->
                                    runCatching { manager.removeGroup(channel, null) }
                                }
                            }
                            override fun onFailure(reason: Int) {
                                if (continuation.isActive) continuation.resume(false)
                            }
                        })
                    } catch (_: Exception) {
                        if (continuation.isActive) continuation.resume(false)
                    }
                }
            } == true
            if (!created) return null
            return withTimeoutOrNull(3500) {
                while (true) {
                    val group = requestGroup(manager, channel)
                    if (group?.isGroupOwner == true) {
                        val addresses = localAddresses(group.`interface`)
                        val name = group.networkName
                        val password = group.passphrase
                        if (addresses.isNotEmpty() && validCredentials(name, password)) {
                            retained = true
                            return@withTimeoutOrNull Host(name, password, addresses) {
                                removeP2pGroupAndCloseChannel(manager, channel)
                            }
                        }
                    }
                    delay(250)
                }
                @Suppress("UNREACHABLE_CODE")
                null
            }
        } finally {
            if (!retained) {
                if (created) removeP2pGroupAndCloseChannel(manager, channel)
                else runCatching { channel.close() }
            }
        }
    }

    @Suppress("DEPRECATION")
    @SuppressLint("MissingPermission")
    private suspend fun createLegacyP2pHost(context: Context): Host? {
        val manager = context.getSystemService(WifiP2pManager::class.java) ?: return null
        val channel = runCatching { manager.initialize(context, Looper.getMainLooper(), null) }.getOrNull()
            ?: return null
        var created = false
        var retained = false
        try {
            val existing = withTimeoutOrNull(1500) { GroupReply(requestGroup(manager, channel)) } ?: return null
            if (existing.group != null) return null
            created = withTimeoutOrNull(5000) {
                suspendCancellableCoroutine { continuation ->
                    try {
                        manager.createGroup(channel, object : WifiP2pManager.ActionListener {
                            override fun onSuccess() {
                                continuation.resume(true) { _, _, _ ->
                                    runCatching { manager.removeGroup(channel, null) }
                                }
                            }
                            override fun onFailure(reason: Int) {
                                if (continuation.isActive) continuation.resume(false)
                            }
                        })
                    } catch (_: Exception) {
                        if (continuation.isActive) continuation.resume(false)
                    }
                }
            } == true
            if (!created) return null
            return withTimeoutOrNull(4500) {
                while (true) {
                    val group = requestGroup(manager, channel)
                    if (group?.isGroupOwner == true) {
                        val addresses = localAddresses(group.`interface`)
                        val name = group.networkName
                        val password = group.passphrase
                        if (addresses.isNotEmpty() && validCredentials(name, password)) {
                            retained = true
                            return@withTimeoutOrNull Host(name, password, addresses) {
                                removeP2pGroupAndCloseChannel(manager, channel)
                            }
                        }
                    }
                    delay(250)
                }
                @Suppress("UNREACHABLE_CODE")
                null
            }
        } finally {
            if (!retained) {
                if (created) removeP2pGroupAndCloseChannel(manager, channel)
                else runCatching { channel.close() }
            }
        }
    }

    @SuppressLint("MissingPermission")
    private fun removeP2pGroupAndCloseChannel(
        manager: WifiP2pManager,
        channel: WifiP2pManager.Channel
    ) {
        val dispatched = runCatching {
            manager.removeGroup(channel, object : WifiP2pManager.ActionListener {
                override fun onSuccess() {
                    runCatching { channel.close() }
                }

                override fun onFailure(reason: Int) {
                    runCatching { channel.close() }
                }
            })
        }.isSuccess
        if (!dispatched) {
            runCatching { channel.close() }
        }
    }

    @Suppress("DEPRECATION")
    @SuppressLint("MissingPermission")
    suspend fun cleanupOrphanedGlideHotspotState(context: Context) = withContext(Dispatchers.IO) {
        if (hasActiveHost() || hasPersistentBridgeClient()) return@withContext
        val appContext = context.applicationContext
        if (!isWifiEnabled(appContext)) return@withContext

        runCatching {
            val manager = appContext.getSystemService(WifiP2pManager::class.java) ?: return@runCatching
            val channel = manager.initialize(appContext, Looper.getMainLooper(), null) ?: return@runCatching
            val existing = withTimeoutOrNull(1_500L) { requestGroup(manager, channel) }
            if (existing != null && GlideHotspotBridgeCodec.isEphemeralHotspotSsid(existing.networkName)) {
                removeP2pGroupAndCloseChannel(manager, channel)
            } else {
                runCatching { channel.close() }
            }
        }

        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) {
            runCatching {
                val wifi = appContext.getSystemService(WifiManager::class.java) ?: return@runCatching
                val currentSsid = wifi.connectionInfo?.ssid?.removeSurrounding("\"")
                var removedAny = false
                wifi.configuredNetworks?.forEach { cfg ->
                    val ssid = cfg.SSID?.removeSurrounding("\"")
                    if (GlideHotspotBridgeCodec.isEphemeralHotspotSsid(ssid) &&
                        !ssid.equals(currentSsid, ignoreCase = true)
                    ) {
                        if (wifi.removeNetwork(cfg.networkId)) {
                            removedAny = true
                        }
                    }
                }
                if (removedAny) {
                    wifi.saveConfiguration()
                }
            }
        }
    }

    private data class GroupReply(val group: WifiP2pGroup?)

    @SuppressLint("MissingPermission")
    private suspend fun requestGroup(manager: WifiP2pManager, channel: WifiP2pManager.Channel): WifiP2pGroup? =
        suspendCancellableCoroutine { continuation ->
            try {
                manager.requestGroupInfo(channel) { if (continuation.isActive) continuation.resume(it) }
            } catch (_: Exception) {
                if (continuation.isActive) continuation.resume(null)
            }
        }

    @SuppressLint("MissingPermission")
    private suspend fun requestConnectionInfo(manager: WifiP2pManager, channel: WifiP2pManager.Channel): WifiP2pInfo? =
        suspendCancellableCoroutine { continuation ->
            try {
                manager.requestConnectionInfo(channel) { if (continuation.isActive) continuation.resume(it) }
            } catch (_: Exception) {
                if (continuation.isActive) continuation.resume(null)
            }
        }

    @Suppress("DEPRECATION")
    @SuppressLint("MissingPermission")
    private suspend fun createLocalOnlyHost(context: Context): Host? {
        val wifi = context.getSystemService(WifiManager::class.java) ?: return null
        val before = localAddresses()
        var createdHost: Host? = null
        val reservation = withTimeoutOrNull(5000) {
            suspendCancellableCoroutine<WifiManager.LocalOnlyHotspotReservation?> { continuation ->
                try {
                    wifi.startLocalOnlyHotspot(object : WifiManager.LocalOnlyHotspotCallback() {
                        override fun onStarted(value: WifiManager.LocalOnlyHotspotReservation) {
                            continuation.resume(value) { _, lease, _ -> lease.close() }
                        }
                        override fun onStopped() {
                            synchronized(this@AndroidHotspotConnections) {
                                val target = createdHost
                                if (target != null) {
                                    if (host === target) host = null
                                    if (claimedHost === target) claimedHost = null
                                    syncActiveHostedSsidLocked()
                                }
                            }
                        }
                        override fun onFailed(reason: Int) {
                            if (continuation.isActive) continuation.resume(null)
                        }
                    }, Handler(Looper.getMainLooper()))
                } catch (_: Exception) {
                    if (continuation.isActive) continuation.resume(null)
                }
            }
        } ?: return null
        var retained = false
        try {
            val name: String?
            val password: String?
            val security: String
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                val config = reservation.softApConfiguration
                name = config.ssid?.removeSurrounding("\"")
                val secType = config.securityType
                if (secType == SoftApConfiguration.SECURITY_TYPE_OPEN) {
                    password = ""
                    security = HotspotInvitationCodec.SECURITY_OPEN
                } else if (secType == SoftApConfiguration.SECURITY_TYPE_WPA3_SAE) {
                    password = config.passphrase
                    security = HotspotInvitationCodec.SECURITY_WPA3
                } else {
                    password = config.passphrase
                    security = HotspotInvitationCodec.SECURITY_WPA2
                }
            } else {
                name = reservation.wifiConfiguration?.SSID?.removeSurrounding("\"")
                val rawPass = reservation.wifiConfiguration?.preSharedKey?.removeSurrounding("\"")
                if (rawPass.isNullOrEmpty()) {
                    password = ""
                    security = HotspotInvitationCodec.SECURITY_OPEN
                } else {
                    password = rawPass
                    security = HotspotInvitationCodec.SECURITY_WPA2
                }
            }
            val ssid = name ?: return null
            val passphrase = password ?: return null
            if (!validCredentials(ssid, passphrase, security)) return null
            return withTimeoutOrNull(7000) {
                while (true) {
                    val addresses = (localAddresses() - before).ifEmpty { localSoftApAddresses(wifi) }
                    if (addresses.isNotEmpty()) {
                        retained = true
                        return@withTimeoutOrNull Host(ssid, passphrase, addresses, security, false, reservation::close).also {
                            createdHost = it
                        }
                    }
                    delay(250)
                }
                @Suppress("UNREACHABLE_CODE")
                null
            }
        } finally {
            if (!retained) reservation.close()
        }
    }

    internal fun computeJoinTimeoutMs(nowEpochSeconds: Long, expiresAtSeconds: Long): Long =
        ((expiresAtSeconds - nowEpochSeconds) * 1_000L).coerceIn(15_000L, 90_000L)

    /**
     * Associates with a Glide PC Hotspot (`GLIDE-BR1-<Nonce4>-<HostSlug>`) using its
     * deterministic Layer-2 WPA2 passphrase. Transport authentication (TLS 1.3 SPKI pin +
     * 6-digit pairing or enrolled identity) remains enforced at Layer 4/7.
     */
    suspend fun joinPcDirectBridge(context: Context, ssid: String): Boolean {
        val beacon = GlideHotspotBridgeCodec.tryParseBridgeSsid(ssid) ?: return false
        val passphrase = runCatching { GlideHotspotBridgeCodec.deriveBridgePassphrase(beacon.ssid) }
            .getOrNull() ?: return false
        val expiresAt = java.time.Instant.now().epochSecond + 600L
        return join(
            context = context,
            ssid = beacon.ssid,
            password = passphrase,
            expiresAtSeconds = expiresAt,
            security = HotspotInvitationCodec.SECURITY_WPA2,
            targetEndpoints = emptyList(),
            persistentBridge = true
        )
    }

    @SuppressLint("MissingPermission")
    suspend fun join(
        context: Context,
        ssid: String,
        password: String,
        expiresAtSeconds: Long,
        security: String = if (password.isEmpty()) HotspotInvitationCodec.SECURITY_OPEN else HotspotInvitationCodec.SECURITY_WPA2,
        targetEndpoints: List<LanEndpoint> = emptyList(),
        persistentBridge: Boolean = false
    ): Boolean {
        val appContext = context.applicationContext
        closeActiveHost()
        val cm = appContext.getSystemService(ConnectivityManager::class.java) ?: return false
        val wifi = appContext.getSystemService(WifiManager::class.java)
        val attempt = beginSetup(forHost = false) ?: return false

        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) {
            return joinLegacyWifi(appContext, wifi, cm, ssid, password, security, targetEndpoints, expiresAtSeconds, attempt)
        }

        if (wifi != null && !isWifiEnabled(appContext)) {
            waitForWifiState(wifi, expectedEnabled = true, timeoutMs = 1_500L)
            if (!isWifiEnabled(appContext)) return false
        }

        val request = try {
            val specifierBuilder = WifiNetworkSpecifier.Builder().setSsid(ssid)
            when (security) {
                HotspotInvitationCodec.SECURITY_OPEN -> Unit
                HotspotInvitationCodec.SECURITY_WPA3 -> specifierBuilder.setWpa3Passphrase(password)
                else -> if (password.isNotEmpty()) specifierBuilder.setWpa2Passphrase(password)
            }
            val specifier = specifierBuilder.build()
            NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
                .removeCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
                .setNetworkSpecifier(specifier).build()
        } catch (_: IllegalArgumentException) {
            return false
        }

        val joinTimeoutMs = computeJoinTimeoutMs(java.time.Instant.now().epochSecond, expiresAtSeconds)
        val joined = withTimeoutOrNull(joinTimeoutMs + 2_000L) {
            suspendCancellableCoroutine<Client?> { continuation ->
                lateinit var callback: ConnectivityManager.NetworkCallback
                val release = { runCatching { cm.unregisterNetworkCallback(callback) }; Unit }
                fun completeIfMatched(network: Network, lp: LinkProperties? = cm.getLinkProperties(network)) {
                    if (continuation.isActive &&
                        matchesTargetSubnet(cm, network, lp, targetEndpoints, exactSsidGuaranteed = true)
                    ) {
                        val gateway = extractIpv4Gateway(lp)
                        continuation.resume(
                            Client(
                                network = network,
                                release = release,
                                isPersistentBridge = persistentBridge,
                                ssid = ssid,
                                gatewayAddress = gateway
                            )
                        ) { _, value, _ -> value.release() }
                    }
                }
                callback = object : ConnectivityManager.NetworkCallback() {
                    override fun onAvailable(network: Network) {
                        completeIfMatched(network)
                    }
                    override fun onLinkPropertiesChanged(network: Network, linkProperties: LinkProperties) {
                        completeIfMatched(network, linkProperties)
                    }
                    override fun onUnavailable() {
                        release()
                        if (continuation.isActive) continuation.resume(null)
                    }
                    override fun onLost(network: Network) {
                        synchronized(this@AndroidHotspotConnections) {
                            if (client?.network != null && client?.network == network) {
                                val lostPersistent = client?.isPersistentBridge == true
                                release()
                                client = null
                                claimedClient = null
                                if (lostPersistent) {
                                    _activePersistentBridgeSsid.value = null
                                }
                            }
                        }
                    }
                }
                continuation.invokeOnCancellation { release() }
                try {
                    cm.requestNetwork(request, callback, joinTimeoutMs.toInt())
                } catch (_: Exception) {
                    release()
                    if (continuation.isActive) continuation.resume(null)
                }
            }
        }
        if (publishJoinedClient(cm, attempt, joined, expiresAtSeconds)) {
            return true
        }
        if (synchronized(this) { generation != attempt }) return false

        // Fallback to direct Wi-Fi P2P group join only if WifiNetworkSpecifier failed on a DIRECT-* GO.
        if (isDirectP2pSsid(ssid) && password.isNotEmpty()) {
            return joinP2pGroup(appContext, cm, ssid, password, targetEndpoints, expiresAtSeconds, attempt, persistentBridge)
        }
        return false
    }

    @SuppressLint("MissingPermission")
    @androidx.annotation.RequiresApi(Build.VERSION_CODES.Q)
    private suspend fun joinP2pGroup(
        context: Context,
        cm: ConnectivityManager,
        ssid: String,
        password: String,
        targetEndpoints: List<LanEndpoint>,
        expiresAtSeconds: Long,
        attempt: Long,
        persistentBridge: Boolean = false
    ): Boolean {
        val manager = context.getSystemService(WifiP2pManager::class.java) ?: return false
        val channel = runCatching { manager.initialize(context, Looper.getMainLooper(), null) }.getOrNull()
            ?: return false
        var retained = false
        try {
            val existing = withTimeoutOrNull(1_500L) { requestGroup(manager, channel) }
            if (existing != null) {
                withTimeoutOrNull(1_500L) {
                    suspendCancellableCoroutine<Boolean> { continuation ->
                        try {
                            manager.removeGroup(channel, object : WifiP2pManager.ActionListener {
                                override fun onSuccess() {
                                    if (continuation.isActive) continuation.resume(true)
                                }
                                override fun onFailure(reason: Int) {
                                    if (continuation.isActive) continuation.resume(false)
                                }
                            })
                        } catch (_: Exception) {
                            if (continuation.isActive) continuation.resume(false)
                        }
                    }
                }
                delay(300L)
            }
            if (synchronized(this@AndroidHotspotConnections) { generation != attempt }) return false

            runCatching { manager.discoverPeers(channel, null) }

            val config = WifiP2pConfig.Builder()
                .setNetworkName(ssid)
                .setPassphrase(password)
                .enablePersistentMode(false)
                .build()
            val connected = withTimeoutOrNull(5_000L) {
                suspendCancellableCoroutine<Boolean> { continuation ->
                    try {
                        manager.connect(channel, config, object : WifiP2pManager.ActionListener {
                            override fun onSuccess() {
                                if (continuation.isActive) continuation.resume(true)
                            }
                            override fun onFailure(reason: Int) {
                                if (continuation.isActive) continuation.resume(false)
                            }
                        })
                    } catch (_: Exception) {
                        if (continuation.isActive) continuation.resume(false)
                    }
                }
            } == true
            if (!connected) return false

            val matched = withTimeoutOrNull(8_000L) {
                while (true) {
                    if (synchronized(this@AndroidHotspotConnections) { generation != attempt }) {
                        return@withTimeoutOrNull null
                    }
                    val info = withTimeoutOrNull(1_500L) { requestConnectionInfo(manager, channel) }
                    val group = withTimeoutOrNull(1_500L) { requestGroup(manager, channel) }
                    val ifaceAddrs = group?.`interface`?.let { localAddresses(it) }.orEmpty()
                    val p2pAddrs = (ifaceAddrs + localP2pAddresses()).distinct().toSet()
                    val isClientFormed = (info?.groupFormed == true && !info.isGroupOwner) ||
                        (group != null && !group.isGroupOwner)
                    if (isClientFormed && p2pAddrs.isNotEmpty()) {
                        val prefixes = p2pAddrs.mapNotNull { ip ->
                            runCatching { SubnetPrefix(java.net.InetAddress.getByName(ip), 24) }.getOrNull()
                        }
                        val matches = targetEndpoints.isEmpty() || targetEndpoints.any { ep ->
                            LanAddressValidator.validateAddress(ep.address, prefixes) == LanAddressValidationResult.Valid
                        }
                        if (matches) {
                            val goGateway = info?.groupOwnerAddress?.hostAddress ?: "192.168.49.1"
                            return@withTimeoutOrNull Client(
                                network = null,
                                release = {
                                    removeP2pGroupAndCloseChannel(manager, channel)
                                },
                                localAddresses = p2pAddrs,
                                isPersistentBridge = persistentBridge,
                                ssid = ssid,
                                gatewayAddress = goGateway
                            )
                        }
                    }
                    delay(250L)
                }
                @Suppress("UNREACHABLE_CODE")
                null
            }
            if (matched != null && publishJoinedClient(cm, attempt, matched, expiresAtSeconds)) {
                retained = true
                return true
            }
            return false
        } finally {
            if (!retained) {
                runCatching { manager.cancelConnect(channel, null) }
                removeP2pGroupAndCloseChannel(manager, channel)
            }
        }
    }

    @Suppress("DEPRECATION")
    @SuppressLint("MissingPermission")
    private suspend fun joinLegacyWifi(
        context: Context,
        wifi: WifiManager?,
        cm: ConnectivityManager,
        ssid: String,
        password: String,
        security: String,
        targetEndpoints: List<LanEndpoint>,
        expiresAtSeconds: Long,
        attempt: Long
    ): Boolean = withContext(Dispatchers.IO) {
        if (wifi == null) return@withContext false
        if (!runCatching { wifi.isWifiEnabled }.getOrDefault(false)) {
            runCatching { wifi.setWifiEnabled(true) }
            if (!waitForWifiState(wifi, expectedEnabled = true, timeoutMs = 5_000L)) {
                return@withContext false
            }
        }
        val quotedSsid = "\"${ssid.replace("\"", "\\\"")}\""
        val existingNetId = runCatching {
            wifi.configuredNetworks?.firstOrNull { it.SSID == quotedSsid }?.networkId
        }.getOrNull() ?: -1

        val config = WifiConfiguration().apply {
            SSID = quotedSsid
            if (security == HotspotInvitationCodec.SECURITY_OPEN || password.isEmpty()) {
                allowedKeyManagement.set(WifiConfiguration.KeyMgmt.NONE)
            } else {
                preSharedKey = "\"${password.replace("\"", "\\\"")}\""
                allowedKeyManagement.set(WifiConfiguration.KeyMgmt.WPA_PSK)
            }
        }
        val netId = if (existingNetId != -1) {
            runCatching { wifi.updateNetwork(config).takeIf { it != -1 } ?: existingNetId }.getOrDefault(existingNetId)
        } else {
            runCatching { wifi.addNetwork(config) }.getOrDefault(-1)
        }
        if (netId == -1) return@withContext false
        val createdNew = existingNetId == -1
        val shouldRemoveOnExit = createdNew || GlideHotspotBridgeCodec.isEphemeralHotspotSsid(ssid)

        runCatching { wifi.disconnect() }
        // disableOthers = true explicitly prevents Android 8/9 from hopping back to saved home Wi-Fi.
        if (!runCatching { wifi.enableNetwork(netId, true) }.getOrDefault(false)) {
            if (shouldRemoveOnExit) {
                runCatching { wifi.removeNetwork(netId) }
                runCatching { wifi.saveConfiguration() }
            }
            return@withContext false
        }
        runCatching { wifi.reconnect() }

        val request = NetworkRequest.Builder()
            .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
            .build()
        val joined = withTimeoutOrNull(20_000L) {
            suspendCancellableCoroutine<Client?> { continuation ->
                lateinit var callback: ConnectivityManager.NetworkCallback
                val cleanup: () -> Unit = {
                    runCatching { cm.unregisterNetworkCallback(callback) }
                    if (shouldRemoveOnExit) {
                        runCatching { wifi.removeNetwork(netId) }
                        runCatching { wifi.saveConfiguration() }
                    } else {
                        runCatching { wifi.disableNetwork(netId) }
                    }
                    runCatching { wifi.reconnect() }
                }
                fun tryAccept(network: Network, lp: LinkProperties? = cm.getLinkProperties(network)) {
                    if (!continuation.isActive) return
                    val infoOk = targetEndpoints.isNotEmpty() ||
                        runCatching { wifi.connectionInfo?.ssid == quotedSsid }.getOrDefault(false)
                    if (infoOk && matchesTargetSubnet(cm, network, lp, targetEndpoints)) {
                        continuation.resume(Client(network, cleanup)) { _, value, _ -> value.release() }
                    }
                }
                callback = object : ConnectivityManager.NetworkCallback() {
                    override fun onAvailable(network: Network) = tryAccept(network)
                    override fun onLinkPropertiesChanged(network: Network, linkProperties: LinkProperties) =
                        tryAccept(network, linkProperties)
                    override fun onLost(network: Network) {
                        synchronized(this@AndroidHotspotConnections) {
                            if (client?.network == network) {
                                val lostPersistent = client?.isPersistentBridge == true
                                cleanup()
                                client = null
                                claimedClient = null
                                if (lostPersistent) {
                                    _activePersistentBridgeSsid.value = null
                                }
                            }
                        }
                    }
                }
                continuation.invokeOnCancellation { cleanup() }
                try {
                    cm.registerNetworkCallback(request, callback)
                } catch (_: Exception) {
                    cleanup()
                    if (continuation.isActive) continuation.resume(null)
                }
            }
        }
        publishJoinedClient(cm, attempt, joined, expiresAtSeconds)
    }

    private fun publishJoinedClient(
        cm: ConnectivityManager,
        attempt: Long,
        joined: Client?,
        expiresAtSeconds: Long
    ): Boolean {
        val remainingMs = maxOf(
            (expiresAtSeconds - java.time.Instant.now().epochSecond) * 1_000L,
            180_000L
        ).coerceAtMost(600_000L)
        return synchronized(this) {
            val isAlive = if (joined?.network != null) {
                runCatching { cm.getNetworkCapabilities(joined.network) }.getOrNull() != null
            } else {
                joined?.localAddresses?.isNotEmpty() == true
            }
            if (generation == attempt && joined != null && isAlive) {
                client = joined
                if (joined.isPersistentBridge) {
                    _activePersistentBridgeSsid.value = joined.ssid
                } else {
                    Handler(Looper.getMainLooper()).postDelayed({
                        synchronized(this) {
                            if (client === joined && claimedClient !== joined) {
                                joined.release()
                                client = null
                            }
                        }
                    }, remainingMs)
                }
                true
            } else {
                joined?.release?.invoke()
                false
            }
        }
    }

    private fun localP2pAddresses(): Set<String> = runCatching {
        NetworkInterface.getNetworkInterfaces()?.asSequence().orEmpty()
            .filter { it.isUp && !it.isLoopback && it.name.orEmpty().lowercase().startsWith("p2p") }
            .flatMap { it.inetAddresses.asSequence() }
            .filterIsInstance<Inet4Address>()
            .filter { it.isSiteLocalAddress }
            .mapNotNull { it.hostAddress }
            .toSet()
    }.getOrDefault(emptySet())

    private fun extractIpv4Gateway(lp: LinkProperties?): String? {
        if (lp == null) return null
        val prefixes = lp.linkAddresses.mapNotNull { la ->
            val v4 = la.address as? Inet4Address ?: return@mapNotNull null
            if (v4.isLoopbackAddress || v4.isLinkLocalAddress) return@mapNotNull null
            val plen = if (la.prefixLength in 1..32) la.prefixLength else 24
            SubnetPrefix(v4, plen)
        }
        for (route in lp.routes) {
            val gw = route.gateway as? Inet4Address ?: continue
            if (gw.isLoopbackAddress || gw.isAnyLocalAddress || gw.isLinkLocalAddress) continue
            if (prefixes.isEmpty() || prefixes.any { it.matches(gw) }) {
                return gw.hostAddress
            }
        }
        return null
    }

    private fun matchesTargetSubnet(
        cm: ConnectivityManager,
        network: Network,
        linkProperties: LinkProperties?,
        targetEndpoints: List<LanEndpoint>,
        exactSsidGuaranteed: Boolean = false
    ): Boolean {
        val caps = runCatching { cm.getNetworkCapabilities(network) }.getOrNull() ?: return false
        if (!caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) return false
        val lp = linkProperties ?: runCatching { cm.getLinkProperties(network) }.getOrNull() ?: return false
        val prefixes = lp.linkAddresses.mapNotNull { la ->
            val v4 = la.address as? Inet4Address ?: return@mapNotNull null
            if (v4.isLoopbackAddress || v4.isLinkLocalAddress) return@mapNotNull null
            val plen = if (la.prefixLength in 1..32) la.prefixLength else 24
            SubnetPrefix(v4, plen)
        }
        if (prefixes.isEmpty()) return false
        if (targetEndpoints.isEmpty()) return true
        val directMatch = targetEndpoints.any { ep ->
            LanAddressValidator.validateAddress(
                rawAddress = ep.address,
                activeSubnets = prefixes
            ) == LanAddressValidationResult.Valid
        }
        if (directMatch) return true
        // When WifiNetworkSpecifier already matched the exact target SSID + passphrase, accept once
        // DHCP assigns an IPv4 lease and gateway even if the host minted its QR before its virtual adapter came Up.
        return exactSsidGuaranteed && extractIpv4Gateway(lp) != null
    }

    private fun externalSoftApAddresses(wifiStaEnabled: Boolean): Set<String> = runCatching {
        NetworkInterface.getNetworkInterfaces()?.asSequence().orEmpty()
            .filter { ni ->
                val name = ni.name.orEmpty().lowercase()
                ni.isUp && !ni.isLoopback &&
                    !name.startsWith("p2p") &&
                    isSoftApInterfaceCandidate(name, wifiStaEnabled)
            }
            .flatMap { it.inetAddresses.asSequence() }
            .filterIsInstance<Inet4Address>()
            .filter { it.isSiteLocalAddress }
            .mapNotNull { it.hostAddress }
            .toSet()
    }.getOrDefault(emptySet())

    private fun isWellKnownHotspotSubnet(addr: Inet4Address): Boolean {
        val raw = addr.address
        val b0 = raw[0].toInt() and 0xFF
        val b1 = raw[1].toInt() and 0xFF
        val b2 = raw[2].toInt() and 0xFF
        return (b0 == 192 && b1 == 168 && (b2 == 43 || b2 == 49))
    }

    private fun localAddresses(interfaceName: String? = null): Set<String> = runCatching {
        NetworkInterface.getNetworkInterfaces()?.asSequence().orEmpty()
            .filter { it.isUp && !it.isLoopback && (interfaceName == null || it.name == interfaceName) }
            .flatMap { it.inetAddresses.asSequence() }
            .filterIsInstance<Inet4Address>().filter { it.isSiteLocalAddress }
            .mapNotNull { it.hostAddress }.toSet()
    }.getOrDefault(emptySet())

    @Suppress("DEPRECATION")
    private fun localSoftApAddresses(wifiManager: WifiManager?): Set<String> = runCatching {
        val wifiStaEnabled = runCatching { wifiManager?.isWifiEnabled }.getOrNull() ?: false
        NetworkInterface.getNetworkInterfaces()?.asSequence().orEmpty()
            .filter { it.isUp && !it.isLoopback && isSoftApInterfaceCandidate(it.name.orEmpty(), wifiStaEnabled) }
            .flatMap { it.inetAddresses.asSequence() }
            .filterIsInstance<Inet4Address>().filter { it.isSiteLocalAddress }
            .mapNotNull { it.hostAddress }.toSet()
    }.getOrDefault(emptySet())

    private fun validCredentials(
        ssid: String?,
        password: String?,
        security: String = HotspotInvitationCodec.SECURITY_WPA2
    ): Boolean {
        if (ssid.isNullOrBlank() || ssid.encodeToByteArray().size > 32) return false
        if (security == HotspotInvitationCodec.SECURITY_OPEN) return password.isNullOrEmpty()
        return password != null && password.length in 8..63 && password.all { it in ' '..'~' }
    }
}
