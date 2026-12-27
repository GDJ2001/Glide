package dev.glide.transport.lan.network

import android.content.Context
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.wifi.WifiManager
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import java.io.Closeable
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.Collections

/**
 * Observable active network state for LAN transfer (LAN-009, Section 6, Section 11).
 */
sealed interface LanNetworkState {
    data object NoNetwork : LanNetworkState
    data class VpnActive(val reason: String) : LanNetworkState
    data class Available(
        val network: Network? = null,
        val localAddresses: List<InetAddress>,
        val subnets: List<SubnetPrefix>,
        val generation: Long
    ) : LanNetworkState
    data object Closed : LanNetworkState
}

/**
 * Manages the active network lifecycle, bound sockets, and VPN fail-closed policy (LAN-009, Section 11, Section 13).
 *
 * Sockets are strictly bound to the active [Network] via [Network.bindSocket] rather than
 * process-wide network rebinding.
 */
open class LanNetworkScope(
    val context: Context? = null,
    private val connectivityManager: ConnectivityManager? = context?.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager,
    private val coroutineScope: CoroutineScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
) : Closeable {

    private val _networkState = MutableStateFlow<LanNetworkState>(LanNetworkState.NoNetwork)
    val networkState: StateFlow<LanNetworkState> = _networkState.asStateFlow()

    private var currentGeneration: Long = 0L
    private val networkTracker = ManagedLocalNetworkTracker<Network>()
    private val activeSockets = Collections.synchronizedSet(mutableSetOf<Socket>())
    private val activeServerSockets = Collections.synchronizedSet(mutableSetOf<ServerSocket>())

    private var networkCallback: ConnectivityManager.NetworkCallback? = null
    private var isRegistered = false

    init {
        registerNetworkCallback()
    }

    fun updateNetworkStateForTesting(state: LanNetworkState) {
        _networkState.value = state
    }

    fun onNetworkLostForTesting(network: Network? = null) {
        synchronized(this) {
            val current = _networkState.value
            if (current is LanNetworkState.Available && (network == null || current.network == network)) {
                networkTracker.clear()
                invalidateAndCloseSockets("Network lost")
                _networkState.value = LanNetworkState.NoNetwork
            }
        }
    }

    fun onVpnActivatedForTesting(reason: String = "Active VPN detected") {
        synchronized(this) {
            networkTracker.clear()
            invalidateAndCloseSockets("Active VPN detected on network")
            _networkState.value = LanNetworkState.VpnActive("Active VPN detected; LAN sharing fails closed per security policy")
        }
    }

    fun onNetworkSwitchedForTesting(newSubnets: List<SubnetPrefix>, newAddresses: List<InetAddress>) {
        synchronized(this) {
            networkTracker.clear()
            invalidateAndCloseSockets("Active network changed")
            currentGeneration++
            _networkState.value = LanNetworkState.Available(
                network = null,
                localAddresses = newAddresses,
                subnets = newSubnets,
                generation = currentGeneration
            )
        }
    }

    private fun registerNetworkCallback() {
        val cm = connectivityManager ?: return
        val request = NetworkRequest.Builder()
            .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
            .addTransportType(NetworkCapabilities.TRANSPORT_ETHERNET)
            .removeCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
            .removeCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)
            .build()

        val callback = object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) {
                evaluateNetwork(network)
            }

            override fun onCapabilitiesChanged(network: Network, networkCapabilities: NetworkCapabilities) {
                evaluateNetwork(network, networkCapabilities)
            }

            override fun onLinkPropertiesChanged(network: Network, linkProperties: LinkProperties) {
                evaluateNetwork(network, linkProperties = linkProperties)
            }

            override fun onLost(network: Network) {
                synchronized(this@LanNetworkScope) {
                    val (localAddrs, localSubnets) = collectLocalInterfaceSubnets()
                    val preserveHotspot = AndroidHotspotConnections.hasActiveHost() || hasActiveSoftApOrP2pIpv4()
                    val current = _networkState.value
                    val removal = networkTracker.remove(
                        network = network,
                        extraAddresses = localAddrs,
                        extraSubnets = localSubnets,
                        previousPrimary = (current as? LanNetworkState.Available)?.network,
                        preserveHotspot = preserveHotspot
                    )
                    if (current is LanNetworkState.Available) {
                        if (!removal.shouldInvalidateSockets && removal.subnets.isNotEmpty()) {
                            // Keep active generation and listeners intact when an auxiliary network drops
                            // or when wlan0 drops while a direct Hotspot interface stays up.
                            _networkState.value = current.copy(
                                network = removal.remainingPrimary,
                                localAddresses = removal.localAddresses,
                                subnets = removal.subnets
                            )
                        } else {
                            invalidateAndCloseSockets("Network lost")
                            if (removal.subnets.isNotEmpty() && removal.remainingPrimary != null) {
                                currentGeneration++
                                _networkState.value = LanNetworkState.Available(
                                    network = removal.remainingPrimary,
                                    localAddresses = removal.localAddresses,
                                    subnets = removal.subnets,
                                    generation = currentGeneration
                                )
                            } else {
                                _networkState.value = LanNetworkState.NoNetwork
                                evaluateLocalInterfacesFallback()
                            }
                        }
                    }
                }
            }
        }

        try {
            findExistingManagedLocalNetwork(cm)?.let { active ->
                val capabilities = cm.getNetworkCapabilities(active)
                if (capabilities != null) {
                    evaluateNetwork(active, capabilities)
                }
            }
            if (_networkState.value is LanNetworkState.NoNetwork) {
                evaluateLocalInterfacesFallback()
            }
            cm.registerNetworkCallback(request, callback)
            networkCallback = callback
            isRegistered = true
        } catch (e: Exception) {
            evaluateLocalInterfacesFallback()
        }
    }

    @Suppress("DEPRECATION")
    private fun findExistingManagedLocalNetwork(cm: ConnectivityManager): Network? {
        AndroidHotspotConnections.preferredNetwork?.let { return it }
        cm.activeNetwork?.let { active ->
            val caps = cm.getNetworkCapabilities(active)
            if (caps != null &&
                (caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ||
                    caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) ||
                    caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN) ||
                    !caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN))
            ) {
                return active
            }
        }
        return runCatching {
            cm.allNetworks.firstOrNull { net ->
                val caps = cm.getNetworkCapabilities(net) ?: return@firstOrNull false
                caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ||
                    caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)
            }
        }.getOrNull()
    }

    @Suppress("DEPRECATION")
    private fun isWifiStaEnabled(): Boolean = runCatching {
        val wifi = context?.applicationContext?.getSystemService(Context.WIFI_SERVICE) as? WifiManager
        wifi?.isWifiEnabled
    }.getOrNull() ?: true

    private fun collectLocalInterfaceSubnets(): Pair<List<InetAddress>, List<SubnetPrefix>> {
        val addrs = mutableListOf<InetAddress>()
        val prefixes = mutableListOf<SubnetPrefix>()
        try {
            val interfaces = java.net.NetworkInterface.getNetworkInterfaces() ?: return emptyList<InetAddress>() to emptyList()
            for (ni in interfaces) {
                if (!ni.isUp || ni.isLoopback) continue
                val isEligibleLocalLink = isLocalHotspotInterfaceName(ni.name.orEmpty())
                for (ia in ni.interfaceAddresses) {
                    val addr = ia.address ?: continue
                    val hostIp = addr.hostAddress
                    if (!isEligibleLocalLink &&
                        (hostIp == null ||
                            (hostIp !in AndroidHotspotConnections.host?.addresses.orEmpty() &&
                                hostIp !in AndroidHotspotConnections.clientAddresses))
                    ) continue
                    if (addr.isLoopbackAddress || addr.isLinkLocalAddress) continue
                    val prefixLen = ia.networkPrefixLength.toInt().let {
                        if (it > 0) it else if (addr is java.net.Inet4Address) 24 else 64
                    }
                    addrs.add(addr)
                    prefixes.add(SubnetPrefix(addr, prefixLen))
                }
            }
        } catch (_: Exception) {}
        return addrs to prefixes
    }

    private fun hasActiveSoftApOrP2pIpv4(): Boolean = try {
        val hostAddrs = AndroidHotspotConnections.host?.addresses.orEmpty()
        val wifiStaEnabled = isWifiStaEnabled()
        val interfaces = java.net.NetworkInterface.getNetworkInterfaces()
        var found = false
        if (interfaces != null) {
            for (ni in interfaces) {
                if (!ni.isUp || ni.isLoopback) continue
                val isSoftApOrP2p = isSoftApInterfaceCandidate(ni.name.orEmpty(), wifiStaEnabled)
                for (ia in ni.interfaceAddresses) {
                    val addr = ia.address ?: continue
                    if (addr.isLoopbackAddress) continue
                    val hostIp = addr.hostAddress
                    if ((isSoftApOrP2p && (addr.isSiteLocalAddress || addr.isLinkLocalAddress)) ||
                        (hostIp != null && hostIp in hostAddrs)
                    ) {
                        found = true
                        break
                    }
                }
                if (found) break
            }
        }
        found
    } catch (_: Exception) {
        false
    }

    @Synchronized
    fun evaluateLocalInterfacesFallback() {
        if (_networkState.value is LanNetworkState.Closed) return
        val (localAddrs, localSubnets) = collectLocalInterfaceSubnets()
        if (localSubnets.isNotEmpty()) {
            currentGeneration++
            _networkState.value = LanNetworkState.Available(
                network = null,
                localAddresses = localAddrs,
                subnets = localSubnets,
                generation = currentGeneration
            )
        }
    }

    /**
     * Merges newly active local interfaces (such as a SoftAP/P2P Hotspot brought up while `wlan0`
     * remains connected on dual-radio Android 11+ devices) into the current [LanNetworkState.Available]
     * state WITHOUT incrementing [currentGeneration], dropping [network], or closing open sockets.
     */
    @Synchronized
    open fun refreshExtraLocalInterfaces(): LanNetworkState {
        val current = _networkState.value
        if (current is LanNetworkState.Closed) return current
        val (localAddrs, localSubnets) = collectLocalInterfaceSubnets()
        if (current is LanNetworkState.Available) {
            if (localSubnets.isEmpty()) return current
            val mergedAddrs = (current.localAddresses + localAddrs).distinct()
            val mergedSubnets = (current.subnets + localSubnets).distinct()
            if (mergedAddrs != current.localAddresses || mergedSubnets != current.subnets) {
                val updated = current.copy(
                    localAddresses = mergedAddrs,
                    subnets = mergedSubnets
                )
                _networkState.value = updated
                return updated
            }
            return current
        }
        if (localSubnets.isNotEmpty()) {
            currentGeneration++
            val available = LanNetworkState.Available(
                network = null,
                localAddresses = localAddrs,
                subnets = localSubnets,
                generation = currentGeneration
            )
            _networkState.value = available
            return available
        }
        return current
    }

    @Synchronized
    fun evaluateNetwork(
        network: Network,
        capabilities: NetworkCapabilities? = connectivityManager?.getNetworkCapabilities(network),
        linkProperties: LinkProperties? = connectivityManager?.getLinkProperties(network)
    ) {
        if (_networkState.value is LanNetworkState.Closed) return

        val preferred = AndroidHotspotConnections.preferredNetwork
        val isLocalHotspotBypass = (preferred != null && preferred == network) || hasActiveSoftApOrP2pIpv4()

        val defaultNetwork = connectivityManager?.activeNetwork
        val defaultCapabilities = defaultNetwork?.let { connectivityManager.getNetworkCapabilities(it) }
        val hasVpn = (defaultCapabilities?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) == true) ||
            (capabilities?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) == true) ||
            (capabilities != null && !capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN))
        if (hasVpn) {
            if (!isLocalHotspotBypass) {
                networkTracker.clear()
                invalidateAndCloseSockets("Active VPN detected on network")
                _networkState.value = LanNetworkState.VpnActive("Active VPN detected; LAN sharing fails closed per security policy")
                return
            }
            if (preferred == null || preferred != network) {
                // Keep manual system SoftAP/P2P isolated from cellular/VPN addresses.
                evaluateLocalInterfacesFallback()
                return
            }
        }

        if (capabilities == null || linkProperties == null) {
            if (AndroidHotspotConnections.preferredNetwork == null) evaluateLocalInterfacesFallback()
            return
        }

        val (extraAddrs, extraSubnets) = collectLocalInterfaceSubnets()

        // Track concurrent managed local networks (e.g. wlan0 + Android 17 p2p0 LOCAL_NETWORK)
        // alongside USB RNDIS / Hotspot local interfaces without ping-ponging generation.
        val linkAddrs = linkProperties.linkAddresses.map { it.address }
        val linkSubnets = linkProperties.linkAddresses.map {
            SubnetPrefix(it.address, it.prefixLength)
        }
        val previous = _networkState.value
        val eval = networkTracker.upsert(
            network = network,
            addresses = linkAddrs,
            subnets = linkSubnets,
            extraAddresses = extraAddrs,
            extraSubnets = extraSubnets,
            previousPrimary = (previous as? LanNetworkState.Available)?.network,
            previousSubnets = (previous as? LanNetworkState.Available)?.subnets.orEmpty(),
            preferred = preferred
        )

        if (eval.subnets.isEmpty()) {
            _networkState.value = LanNetworkState.NoNetwork
            return
        }

        if (!eval.isSameOrAdditive) {
            invalidateAndCloseSockets("Active network changed")
            currentGeneration++
        }

        _networkState.value = LanNetworkState.Available(
            network = eval.primary,
            localAddresses = eval.localAddresses,
            subnets = eval.subnets,
            generation = currentGeneration
        )
    }

    /**
     * Creates and connects a client socket bound to the active network interface.
     */
    fun createBoundSocket(
        targetAddress: String,
        targetPort: Int,
        timeoutMs: Int = 10_000,
        allowLoopbackForTesting: Boolean = false
    ): Socket {
        val state = _networkState.value
        if (state !is LanNetworkState.Available) {
            throw IllegalStateException("Cannot create socket: active local network is not available (current: $state)")
        }

        val validation = LanAddressValidator.validateAddress(
            rawAddress = targetAddress,
            activeSubnets = state.subnets,
            allowLoopbackForTesting = allowLoopbackForTesting
        )
        if (validation is LanAddressValidationResult.Rejected) {
            throw IllegalArgumentException("Target address rejected: ${validation.reason} (${validation.code})")
        }

        val socket = Socket()
        try {
            val inetAddress = InetAddress.getByName(targetAddress)
            val selectedNetwork = synchronized(this) {
                networkTracker.findNetworkForTarget(inetAddress, AndroidHotspotConnections.preferredNetwork)
            } ?: state.network
            val activeLink = selectedNetwork?.let { connectivityManager?.getLinkProperties(it) }
            if (selectedNetwork != null && (activeLink == null || activeLink.linkAddresses.any {
                    SubnetPrefix(it.address, it.prefixLength).matches(inetAddress)
                })) {
                selectedNetwork.bindSocket(socket)
            } else {
                val localInterface = state.subnets.firstOrNull { it.matches(inetAddress) }
                    ?: throw IllegalStateException("No local route to the selected peer")
                socket.bind(InetSocketAddress(localInterface.address, 0))
            }
            socket.tcpNoDelay = true
            socket.soTimeout = 30_000

            socket.connect(InetSocketAddress(inetAddress, targetPort), timeoutMs)

            activeSockets.add(socket)
            return socket
        } catch (e: Exception) {
            try { socket.close() } catch (_: Exception) {}
            throw e
        }
    }

    /**
     * Creates a listening server socket bound to the local network port.
     */
    fun createBoundServerSocket(
        port: Int = 0,
        backlog: Int = 50
    ): ServerSocket {
        val state = _networkState.value
        if (state !is LanNetworkState.Available) {
            throw IllegalStateException("Cannot create server socket: active local network is not available")
        }

        val serverSocket = ServerSocket()
        try {
            serverSocket.reuseAddress = true
            // Bind wildcard (0.0.0.0) so dual-radio devices (e.g. wlan0 + ap0/p2p0) accept inbound
            // connections on any active local interface; LanListener enforces on-link subnet checks.
            serverSocket.bind(InetSocketAddress(port), backlog)

            activeServerSockets.add(serverSocket)
            return serverSocket
        } catch (e: Exception) {
            try { serverSocket.close() } catch (_: Exception) {}
            throw e
        }
    }

    /**
     * Accepts an incoming client socket and binds it to the active network interface.
     */
    fun acceptBoundSocket(serverSocket: ServerSocket): Socket {
        val clientSocket = serverSocket.accept()
        val state = _networkState.value
        if (state !is LanNetworkState.Available) {
            try { clientSocket.close() } catch (_: Exception) {}
            throw IllegalStateException("Network not available while accepting client socket")
        }
        try {
            clientSocket.tcpNoDelay = true
            clientSocket.soTimeout = 30_000
            activeSockets.add(clientSocket)
            return clientSocket
        } catch (e: Exception) {
            try { clientSocket.close() } catch (_: Exception) {}
            throw e
        }
    }

    /**
     * Binds a pre-created socket to the active network interface and registers it for lifecycle management.
     */
    fun bindSocket(socket: Socket) {
        val state = _networkState.value
        if (state is LanNetworkState.Available) {
            try {
                state.network?.bindSocket(socket)
            } catch (_: Exception) {}
        }
        activeSockets.add(socket)
    }

    fun registerAcceptedSocket(socket: Socket) {
        // The listener already accepted on the correct local interface. A connected socket
        // cannot be rebound to a ConnectivityManager network.
        synchronized(activeSockets) {
            activeSockets.removeAll { it.isClosed }
            activeSockets.add(socket)
        }
    }

    /**
     * Registers a pre-created server socket for lifecycle tracking and cleanup on network loss.
     */
    fun registerServerSocket(serverSocket: ServerSocket) {
        activeServerSockets.add(serverSocket)
    }

    fun unregisterSocket(socket: Socket) {
        activeSockets.remove(socket)
    }

    fun unregisterServerSocket(serverSocket: ServerSocket) {
        activeServerSockets.remove(serverSocket)
    }

    @Synchronized
    private fun invalidateAndCloseSockets(reason: String) {
        val socketsToClose = synchronized(activeSockets) {
            val list = activeSockets.toList()
            activeSockets.clear()
            list
        }
        for (s in socketsToClose) {
            try { s.close() } catch (_: Exception) {}
        }

        val serverSocketsToClose = synchronized(activeServerSockets) {
            val list = activeServerSockets.toList()
            activeServerSockets.clear()
            list
        }
        for (ss in serverSocketsToClose) {
            try { ss.close() } catch (_: Exception) {}
        }
    }

    @Synchronized
    override fun close() {
        if (_networkState.value is LanNetworkState.Closed) return

        _networkState.value = LanNetworkState.Closed
        networkTracker.clear()
        invalidateAndCloseSockets("LanNetworkScope closed")

        if (isRegistered && networkCallback != null) {
            try {
                connectivityManager?.unregisterNetworkCallback(networkCallback!!)
            } catch (_: Exception) {}
            networkCallback = null
            isRegistered = false
        }

        coroutineScope.cancel()
    }
}

private val EXCLUDED_INTERFACE_PREFIXES = listOf(
    "rmnet", "ccmni", "tun", "ppp", "clat", "dummy", "lo"
)

private val LOCAL_HOTSPOT_INTERFACE_PREFIXES = listOf(
    "ap", "softap", "sap", "swlan", "wlan", "p2p", "wifi", "eth", "rndis", "usb", "ncm"
)

private val SOFT_AP_EXPLICIT_PREFIXES = listOf(
    "ap", "softap", "sap", "swlan", "p2p"
)

fun isSoftApInterfaceCandidate(rawName: String, isWifiStaEnabled: Boolean): Boolean {
    val name = rawName.trim().lowercase()
    if (name.isEmpty()) return false
    if (EXCLUDED_INTERFACE_PREFIXES.any { name.startsWith(it) }) return false
    if (SOFT_AP_EXPLICIT_PREFIXES.any { name.startsWith(it) }) return true
    if (name.startsWith("wlan_ap")) return true
    if (name.startsWith("wlan")) {
        val index = name.removePrefix("wlan").toIntOrNull()
        if (index != null && index >= 2) return true
    }
    return !isWifiStaEnabled && (name.startsWith("wlan") || name.startsWith("wifi"))
}

fun isLocalHotspotInterfaceName(rawName: String): Boolean {
    val name = rawName.trim().lowercase()
    if (name.isEmpty()) return false
    if (EXCLUDED_INTERFACE_PREFIXES.any { name.startsWith(it) }) return false
    return LOCAL_HOTSPOT_INTERFACE_PREFIXES.any { name.startsWith(it) }
}

/**
 * Tracks concurrent managed local networks (for example `wlan0` and Android 17 `p2p0`
 * `LOCAL_NETWORK` entries) so additive callbacks merge subnets without socket invalidation or
 * generation ping-pong.
 */
internal class ManagedLocalNetworkTracker<N> {
    data class Evaluation<N>(
        val primary: N,
        val localAddresses: List<InetAddress>,
        val subnets: List<SubnetPrefix>,
        val isSameOrAdditive: Boolean
    )

    data class Removal<N>(
        val remainingPrimary: N?,
        val localAddresses: List<InetAddress>,
        val subnets: List<SubnetPrefix>,
        val shouldInvalidateSockets: Boolean
    )

    private val networks = LinkedHashMap<N, Pair<List<InetAddress>, List<SubnetPrefix>>>()

    fun upsert(
        network: N,
        addresses: List<InetAddress>,
        subnets: List<SubnetPrefix>,
        extraAddresses: List<InetAddress>,
        extraSubnets: List<SubnetPrefix>,
        previousPrimary: N?,
        previousSubnets: List<SubnetPrefix>,
        preferred: N?
    ): Evaluation<N> {
        networks[network] = addresses to subnets
        val effectiveEntries = if (preferred != null && networks.containsKey(preferred)) {
            listOf(networks.getValue(preferred))
        } else {
            networks.values.toList()
        }
        val mergedAddresses = (effectiveEntries.flatMap { it.first } + extraAddresses).distinct()
        val mergedSubnets = (effectiveEntries.flatMap { it.second } + extraSubnets).distinct()
        val primary = preferred?.takeIf { networks.containsKey(it) }
            ?: previousPrimary?.takeIf { networks.containsKey(it) }
            ?: network
        val isSameOrAdditive = (previousPrimary != null && networks.containsKey(previousPrimary)) ||
            (previousPrimary == null && previousSubnets.isNotEmpty() &&
                mergedSubnets.any { s -> previousSubnets.any { prev -> prev == s } })
        return Evaluation(
            primary = primary,
            localAddresses = mergedAddresses,
            subnets = mergedSubnets,
            isSameOrAdditive = isSameOrAdditive
        )
    }

    fun remove(
        network: N,
        extraAddresses: List<InetAddress>,
        extraSubnets: List<SubnetPrefix>,
        previousPrimary: N?,
        preserveHotspot: Boolean
    ): Removal<N> {
        networks.remove(network)
        val mergedAddresses = (networks.values.flatMap { it.first } + extraAddresses).distinct()
        val mergedSubnets = (networks.values.flatMap { it.second } + extraSubnets).distinct()
        val remainingPrimary = previousPrimary?.takeIf { it != network && networks.containsKey(it) }
            ?: networks.keys.firstOrNull()
        val droppedPrimary = previousPrimary == network
        val shouldInvalidate = if (droppedPrimary) {
            !(preserveHotspot && mergedSubnets.isNotEmpty())
        } else {
            networks.isEmpty() && !(preserveHotspot && mergedSubnets.isNotEmpty())
        }
        return Removal(
            remainingPrimary = remainingPrimary,
            localAddresses = mergedAddresses,
            subnets = mergedSubnets,
            shouldInvalidateSockets = shouldInvalidate
        )
    }

    fun findNetworkForTarget(target: InetAddress, preferred: N?): N? {
        if (preferred != null) {
            val preferredSubnets = networks[preferred]?.second
            if (preferredSubnets != null && preferredSubnets.any { it.matches(target) }) {
                return preferred
            }
        }
        return networks.entries.firstOrNull { (_, pair) ->
            pair.second.any { it.matches(target) }
        }?.key
    }

    fun clear() {
        networks.clear()
    }
}
