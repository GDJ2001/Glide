package dev.glide.app.lan

import android.annotation.SuppressLint
import android.content.Context
import android.os.Build
import dagger.hilt.android.qualifiers.ApplicationContext
import dev.glide.app.config.LanFeatureConfig
import dev.glide.app.permission.PermissionPolicy
import dev.glide.core.domain.PeerDevice
import dev.glide.core.domain.PeerId
import dev.glide.core.domain.TrustedPeerRecord
import dev.glide.core.identity.PersistentTrustManager
import dev.glide.core.pairing.HotspotInvitation
import dev.glide.core.pairing.HotspotInvitationCodec
import dev.glide.core.pairing.InvitationCodec
import dev.glide.core.pairing.LanEndpoint
import dev.glide.core.pairing.LanInvitation
import dev.glide.core.pairing.PairReadyWindowAuthority
import dev.glide.core.pairing.Profile2Constants
import dev.glide.core.ports.ConnectionEvent
import dev.glide.core.transport.lan.LanBootstrapMessage
import dev.glide.transport.lan.LanTransferTransport
import dev.glide.transport.lan.discovery.DiscoveredHotspotHost
import dev.glide.transport.lan.discovery.HotspotBleSignaler
import dev.glide.transport.lan.network.AndroidHotspotConnections
import dev.glide.transport.lan.network.LanAddressValidationResult
import dev.glide.transport.lan.network.LanAddressValidator
import dev.glide.transport.lan.network.LanNetworkScope
import dev.glide.transport.lan.network.LanNetworkState
import dev.glide.transport.lan.pairing.InvitationAuthority
import dev.glide.transport.lan.pairing.Profile2PairingClient
import dev.glide.transport.lan.tls.LanLeaseIdentity
import dev.glide.transport.lan.tls.LanListener
import dev.glide.transport.lan.tls.PinnedTlsConnector
import java.io.Closeable
import java.net.InetAddress
import javax.inject.Inject
import javax.inject.Singleton
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.filterIsInstance
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.flow.filter
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull

sealed interface LanReceiverRuntimeState {
    data object Idle : LanReceiverRuntimeState
    data object Starting : LanReceiverRuntimeState
    data object Available : LanReceiverRuntimeState

    data class Ready(
        val invitation: LanInvitation,
        val endpointsSummary: String
    ) : LanReceiverRuntimeState

    data class Connected(
        val peer: PeerDevice
    ) : LanReceiverRuntimeState

    data class Error(
        val message: String,
        val canRetry: Boolean = true
    ) : LanReceiverRuntimeState
}

sealed interface LanSenderHostState {
    data object Idle : LanSenderHostState
    data object Starting : LanSenderHostState

    data class Ready(
        val invitation: LanInvitation,
        val hotspotQr: String?,
        val hotspotSsid: String,
        val hotspotPassphrase: String,
        val isExternalHotspot: Boolean,
        val endpointsSummary: String
    ) : LanSenderHostState

    data class Connected(
        val peer: PeerDevice
    ) : LanSenderHostState

    data class Error(
        val message: String,
        val canRetry: Boolean = true
    ) : LanSenderHostState
}

data class PairReadyLanPeer(
    val displayName: String,
    val address: String,
    val port: Int,
    val presenceId: String,
    val deviceType: String = "unknown",
    val isBleHotspotHost: Boolean = false,
    val bleAddress: String? = null
)

sealed interface LanPairOnlyState {
    data object Idle : LanPairOnlyState

    data class TargetReady(
        val pin: String,
        val formattedPin: String,
        val secondsRemaining: Int,
        val qrInvitationUri: String,
        val endpointsSummary: String,
        val hotspotSsid: String? = null,
        val hotspotPassphrase: String? = null,
        val isOfflineHotspot: Boolean = false,
        val statusNotice: String? = null
    ) : LanPairOnlyState

    data class TargetApproval(
        val peerName: String,
        val fingerprintShort: String
    ) : LanPairOnlyState

    data class InitiatorApproval(
        val peerName: String,
        val fingerprintShort: String
    ) : LanPairOnlyState

    data class Verifying(val peerName: String) : LanPairOnlyState
    data class Success(val peerName: String) : LanPairOnlyState
    data class Failed(val message: String, val errorCode: String? = null) : LanPairOnlyState

    val isActivePairingSession: Boolean
        get() = when (this) {
            Idle, is Success, is Failed -> false
            is TargetReady, is TargetApproval, is InitiatorApproval, is Verifying -> true
        }
}

/**
 * Service-scoped production owner for Android LAN QR & Hotspot pairing.
 *
 * Socket/key/invitation creation deliberately lives outside Compose/ViewModels:
 * - a live [LanNetworkScope] must be available before minting;
 * - the SPKI pin comes from a fresh Android Keystore lease identity;
 * - the QR / BLE endpoint comes from the bound [LanListener] port + active network addresses;
 * - the exact [InvitationAuthority] used to mint the invitation is attached to the host transport,
 *   so BOOTSTRAP consumes that invitation atomically.
 */
@Singleton
class ProductionLanController private constructor(
    private val appContext: Context?,
    private val bleSignaler: HotspotBleSignaler?,
    private val networkScopeFactory: () -> LanNetworkScope,
    private val identityFactory: () -> LanLeaseIdentity,
    private val permissionChecker: (String) -> Boolean,
    private val apiLevelProvider: () -> Int,
    private val transportFactory: (LanNetworkScope, CoroutineScope) -> LanTransferTransport,
    private val allowLoopbackEndpointsForTesting: Boolean,
    private val listenerFactory: (
        LanLeaseIdentity,
        LanNetworkScope,
        CoroutineScope
    ) -> LanListener
) {
    @Volatile private var trustedReceiveManager: PersistentTrustManager? = null

    fun configureTrustedReceive(manager: PersistentTrustManager?) {
        trustedReceiveManager = manager
    }

    @Inject
    constructor(
        @ApplicationContext context: Context
    ) : this(
        appContext = context.applicationContext,
        bleSignaler = HotspotBleSignaler(context.applicationContext),
        networkScopeFactory = { LanNetworkScope(context.applicationContext) },
        identityFactory = { LanLeaseIdentity.create(ttlMillis = RECEIVER_LEASE_TTL_MS, preferAndroidKeyStore = true) },
        permissionChecker = { permission ->
            PermissionPolicy.isPermissionSatisfied(context.applicationContext, permission)
        },
        apiLevelProvider = { Build.VERSION.SDK_INT },
        transportFactory = { networkScope, scope ->
            LanTransferTransport(
                networkScope = networkScope,
                coroutineScope = scope
            )
        },
        allowLoopbackEndpointsForTesting = false,
        listenerFactory = { identity, networkScope, scope ->
            LanListener(
                identity = identity,
                networkScope = networkScope,
                port = 0,
                coroutineScope = scope
            )
        }
    )

    private data class ReceiverResources(
        val networkScope: LanNetworkScope,
        val identity: LanLeaseIdentity,
        val listener: LanListener,
        val authority: InvitationAuthority,
        val transport: LanTransferTransport,
        val listenerScope: CoroutineScope,
        val transportScope: CoroutineScope,
        val connectionJob: Job,
        val networkJob: Job
    )

    private data class SenderHostResources(
        val networkScope: LanNetworkScope,
        val identity: LanLeaseIdentity,
        val listener: LanListener,
        val authority: InvitationAuthority,
        val transport: LanTransferTransport,
        val listenerScope: CoroutineScope,
        val transportScope: CoroutineScope,
        val connectionJob: Job,
        val networkJob: Job,
        val host: AndroidHotspotConnections.Host?
    )

    private data class SenderResources(
        val networkScope: LanNetworkScope,
        val transport: LanTransferTransport,
        val transportScope: CoroutineScope,
        val connectionJob: Job
    )

    private data class PairReadyResources(
        val generation: Long,
        val presenceId: String,
        val localDeviceName: String,
        val windowAuthority: PairReadyWindowAuthority,
        val endpointsSummary: String,
        val hotspotSsid: String?,
        val hotspotPassphrase: String?,
        val isOfflineHotspot: Boolean,
        val tickerJob: Job?,
        val reusedReceiver: ReceiverResources?,
        val standaloneNetworkScope: LanNetworkScope?,
        val standaloneIdentity: LanLeaseIdentity?,
        val standaloneListener: LanListener?,
        val standaloneTransport: LanTransferTransport?,
        val standaloneListenerScope: CoroutineScope?,
        val standaloneTransportScope: CoroutineScope?,
        val standaloneHost: AndroidHotspotConnections.Host?
    )

    private val lock = Any()
    private var receiverResources: ReceiverResources? = null
    private var senderHostResources: SenderHostResources? = null
    private var senderResources: SenderResources? = null
    private var pairReadyResources: PairReadyResources? = null
    private var pairSetupJob: Job? = null
    private var pairInitiatorJob: Job? = null
    private var pairGeneration: Long = 0
    @Volatile private var pendingPairApproval: CompletableDeferred<Boolean>? = null
    private var setupJob: Job? = null
    private var lifecycleGeneration: Long = 0

    private val _pairOnlyState =
        MutableStateFlow<LanPairOnlyState>(LanPairOnlyState.Idle)
    val pairOnlyState: StateFlow<LanPairOnlyState> = _pairOnlyState.asStateFlow()

    private val _receiverState =
        MutableStateFlow<LanReceiverRuntimeState>(LanReceiverRuntimeState.Idle)
    val receiverState: StateFlow<LanReceiverRuntimeState> = _receiverState.asStateFlow()

    private val _senderHostState =
        MutableStateFlow<LanSenderHostState>(LanSenderHostState.Idle)
    val senderHostState: StateFlow<LanSenderHostState> = _senderHostState.asStateFlow()

    private val emptyHotspotHosts = MutableStateFlow<List<DiscoveredHotspotHost>>(emptyList())
    val discoveredHotspotHosts: StateFlow<List<DiscoveredHotspotHost>>
        get() = bleSignaler?.discoveredHosts ?: emptyHotspotHosts.asStateFlow()

    fun startHotspotBleScan(): Boolean = bleSignaler?.startScanning() ?: false

    fun stopHotspotBleScan() {
        bleSignaler?.stopScanning()
    }

    suspend fun fetchHotspotInvitationViaBle(deviceAddress: String): String? =
        bleSignaler?.fetchInvitationUri(deviceAddress)

    suspend fun scanNearbyPcHotspots(triggerActiveScan: Boolean = true): List<dev.glide.transport.lan.network.DiscoveredPcHotspot> {
        val ctx = appContext ?: return emptyList()
        val signaler = bleSignaler
        val scanning = signaler?.startScanning() == true
        if (scanning && signaler != null && signaler.discoveredSuperGlideSsids.value.isEmpty()) {
            withTimeoutOrNull(2_000L) {
                signaler.discoveredSuperGlideSsids.first { it.isNotEmpty() }
            }
        }
        val bleBeacons = signaler?.discoveredSuperGlideSsids?.value.orEmpty()
        return dev.glide.transport.lan.network.AndroidWifiBridgeScanner.scanNearbyPcHotspots(
            ctx,
            triggerActiveScan,
            bleBeacons
        )
    }

    suspend fun scanSuperGlideDetailed(triggerActiveScan: Boolean = true): dev.glide.transport.lan.network.SuperGlideScanResult {
        val ctx = appContext ?: return dev.glide.transport.lan.network.SuperGlideScanResult.EmptyUseSystemPicker
        val signaler = bleSignaler
        val scanning = signaler?.startScanning() == true
        if (scanning && signaler != null && signaler.discoveredSuperGlideSsids.value.isEmpty()) {
            withTimeoutOrNull(2_000L) {
                signaler.discoveredSuperGlideSsids.first { it.isNotEmpty() }
            }
        }
        val bleBeacons = signaler?.discoveredSuperGlideSsids?.value.orEmpty()
        return dev.glide.transport.lan.network.AndroidWifiBridgeScanner.scanDetailed(
            ctx,
            triggerActiveScan,
            bleBeacons
        )
    }

    fun inspectLocalWifiLink(): dev.glide.transport.lan.network.AndroidActiveWifiSnapshot? {
        val ctx = appContext ?: return null
        return dev.glide.transport.lan.network.AndroidWifiLinkInspector.inspect(ctx)
    }

    suspend fun joinPcHotspot(ssid: String): Boolean {
        val ctx = appContext ?: return false
        val joined = dev.glide.transport.lan.network.AndroidHotspotConnections.joinPcDirectBridge(ctx, ssid)
        if (joined) {
            notifyHotspotInterfaceChanged()
        }
        return joined
    }

    fun disconnectPcHotspot() {
        dev.glide.transport.lan.network.AndroidHotspotConnections.cancelJoin()
        notifyHotspotInterfaceChanged()
    }

    fun notifyHotspotInterfaceChanged() {
        if (allowLoopbackEndpointsForTesting) return
        val scopes = synchronized(lock) {
            listOfNotNull(
                receiverResources?.networkScope,
                pairReadyResources?.standaloneNetworkScope,
                senderHostResources?.networkScope
            )
        }
        scopes.forEach { scope ->
            runCatching { scope.refreshExtraLocalInterfaces() }
        }
    }

    @SuppressLint("NewApi")
    fun startReceiver(
        ownerScope: CoroutineScope,
        deviceName: String,
        onConnected: (LanTransferTransport, PeerDevice) -> Unit
    ): Boolean {
        val readinessError = readinessError()
        if (readinessError != null) {
            _receiverState.value = LanReceiverRuntimeState.Error(readinessError)
            return false
        }

        val existing = synchronized(lock) { receiverResources }
        val existingAlive = existing != null &&
            existing.listener.isListening &&
            existing.listenerScope.isActive &&
            existing.transportScope.isActive &&
            existing.connectionJob.isActive
        if (existing != null && existingAlive && !existing.identity.isExpiringSoon(marginMs = REUSE_LEASE_MARGIN_MS)) {
            existing.transport.configureTrustedReceive(trustedReceiveManager, deviceName)
            if (!allowLoopbackEndpointsForTesting) {
                existing.networkScope.refreshExtraLocalInterfaces()
            }
            val available = existing.networkScope.networkState.value as? LanNetworkState.Available
            val isHotspotOnly = dev.glide.transport.lan.network.AndroidHotspotConnections.host != null ||
                available?.network == null
            if (trustedReceiveManager != null) {
                runCatching {
                    existing.transport.advertiseTrustedListener(
                        deviceName.trim().ifEmpty { "Glide Device" },
                        java.util.UUID.randomUUID().toString().replace("-", ""),
                        enableNsd = !isHotspotOnly
                    )
                }
            }
            val port = runCatching { existing.listener.localPort }.getOrDefault(-1)
            if (available != null && port > 0) {
                val endpoints = endpointsFor(addresses = available.localAddresses, port = port)
                if (endpoints.isNotEmpty()) {
                    val refreshedInvitation = existing.authority.mintInvitation(
                        endpoints = endpoints,
                        spkiSha256 = existing.identity.spkiSha256,
                        deviceName = deviceName.trim().ifEmpty { "Glide Device" },
                        platform = "android",
                        networkGeneration = available.generation
                    )
                    _receiverState.value = LanReceiverRuntimeState.Ready(
                        invitation = refreshedInvitation,
                        endpointsSummary = endpoints.joinToString(", ") { "${it.address}:${it.port}" }
                    )
                    return true
                }
            }
        }

        stopAll(
            preservePairSuccess = true,
            preserveHotspotHost = AndroidHotspotConnections.hasActiveHost()
        )
        val generation = synchronized(lock) { ++lifecycleGeneration }
        _receiverState.value = LanReceiverRuntimeState.Starting

        setupJob = ownerScope.launch {
            var networkScope: LanNetworkScope? = null
            var identity: LanLeaseIdentity? = null
            var listener: LanListener? = null
            var transport: LanTransferTransport? = null
            var listenerScope: CoroutineScope? = null
            var transportScope: CoroutineScope? = null

            try {
                networkScope = networkScopeFactory()
                if (!allowLoopbackEndpointsForTesting) {
                    networkScope.refreshExtraLocalInterfaces()
                }
                val available = if (AndroidHotspotConnections.hasActiveHost()) {
                    awaitHotspotAvailableNetwork(networkScope, allowLoopback = allowLoopbackEndpointsForTesting)
                } else {
                    awaitAvailableNetwork(networkScope)
                }
                    ?: throw IllegalStateException(
                        "No eligible local Wi-Fi/Ethernet network is available."
                    )

                val activeIdentity = identityFactory()
                identity = activeIdentity
                val activeListenerScope = childScope(ownerScope)
                listenerScope = activeListenerScope
                val activeTransportScope = childScope(ownerScope)
                transportScope = activeTransportScope

                val activeListener = listenerFactory(
                    activeIdentity,
                    networkScope,
                    activeListenerScope
                )
                listener = activeListener
                val activeTransport = transportFactory(
                    networkScope,
                    activeTransportScope
                )
                transport = activeTransport
                activeTransport.configureTrustedReceive(trustedReceiveManager, deviceName)

                val authority = InvitationAuthority()
                activeTransport.attachServerListener(activeListener, authority)

                val endpoints = endpointsFor(
                    addresses = available.localAddresses,
                    port = activeListener.localPort
                )
                if (endpoints.isEmpty()) {
                    throw IllegalStateException(
                        "The active local network has no usable on-link IP address."
                    )
                }

                val cleanReceiverName = deviceName.trim().ifEmpty { "Glide Device" }
                val invitation = authority.mintInvitation(
                    endpoints = endpoints,
                    spkiSha256 = activeIdentity.spkiSha256,
                    deviceName = cleanReceiverName,
                    platform = "android",
                    networkGeneration = available.generation
                )

                val appHotspot = AndroidHotspotConnections.host
                val hasExternalHotspot = appHotspot == null &&
                    appContext?.let { HotspotInterfaceWatcher.hasActiveHotspotIpv4(it) } == true
                if (appHotspot != null && !appHotspot.isExternalSystemHotspot && appHotspot.ssid.isNotBlank()) {
                    val hotspotUri = runCatching {
                        HotspotInvitationCodec.encode(
                            HotspotInvitation(
                                ssid = appHotspot.ssid,
                                passphrase = appHotspot.passphrase,
                                pairing = invitation,
                                hostRole = HotspotInvitationCodec.ROLE_RECEIVER,
                                security = appHotspot.security
                            )
                        )
                    }.getOrNull() ?: InvitationCodec.encode(invitation)
                    bleSignaler?.startHosting(
                        senderName = cleanReceiverName,
                        invitationUri = hotspotUri,
                        hostRoleOverride = HotspotInvitationCodec.ROLE_RECEIVER,
                        bridgeSsid = appHotspot.ssid
                    )
                } else if (hasExternalHotspot) {
                    bleSignaler?.startHosting(
                        senderName = cleanReceiverName,
                        invitationUri = InvitationCodec.encode(invitation),
                        hostRoleOverride = HotspotInvitationCodec.ROLE_RECEIVER
                    )
                }

                val isHotspotOnly = dev.glide.transport.lan.network.AndroidHotspotConnections.host != null ||
                    available.network == null
                if (trustedReceiveManager != null) {
                    // Always advertise on-link via subnet UDP presence beacon for Hotspot & Wi-Fi,
                    // plus best-effort NSD registration when a managed network is active.
                    runCatching {
                        activeTransport.advertiseTrustedListener(
                            deviceName = deviceName.trim().ifEmpty { "Glide Device" },
                            presenceId = java.util.UUID.randomUUID().toString().replace("-", ""),
                            enableNsd = !isHotspotOnly
                        )
                        if (!isHotspotOnly) {
                            withTimeoutOrNull(TRUSTED_ADVERTISE_WAIT_MS) {
                                activeTransport.trustedAdvertisingStatus
                                    ?.filter { status ->
                                        status == dev.glide.transport.lan.discovery.NsdDiscoveryAdapter.RegistrationStatus.Ready ||
                                            status == dev.glide.transport.lan.discovery.NsdDiscoveryAdapter.RegistrationStatus.Failed
                                    }
                                    ?.first()
                            }
                        }
                    }
                }

                lateinit var connectionJob: Job
                connectionJob = activeTransportScope.launch {
                    activeTransport.observeConnectionEvents().collect { event ->
                        if (!isCurrentGeneration(generation)) return@collect
                        when (event) {
                            is ConnectionEvent.Connected -> {
                                authority.revokeActiveInvitation()
                                _receiverState.value =
                                    LanReceiverRuntimeState.Connected(event.peer)
                                onConnected(activeTransport, event.peer)
                            }
                            is ConnectionEvent.Failed -> {
                                _receiverState.value =
                                    LanReceiverRuntimeState.Error(event.reason)
                            }
                            is ConnectionEvent.Rejected -> {
                                _receiverState.value =
                                    LanReceiverRuntimeState.Error(
                                        "LAN pairing was rejected."
                                    )
                            }
                            is ConnectionEvent.Disconnected -> {
                                // The listener remains bound for the next authenticated offer.
                                if (_receiverState.value is LanReceiverRuntimeState.Connected) {
                                    _receiverState.value = LanReceiverRuntimeState.Available
                                }
                            }
                            is ConnectionEvent.Initiated -> Unit
                        }
                    }
                }

                val networkJob = activeListenerScope.launch {
                    networkScope.networkState.collect { state ->
                        if (!isCurrentGeneration(generation)) return@collect
                        when (state) {
                            is LanNetworkState.Available -> {
                                if (!allowLoopbackEndpointsForTesting) {
                                    networkScope.refreshExtraLocalInterfaces()
                                }
                                val endpointsStillPresent = endpoints.any { ep ->
                                    state.localAddresses.any { addr ->
                                        addr.hostAddress?.substringBefore('%') == ep.address
                                    }
                                }
                                if (state.generation != available.generation || !endpointsStillPresent) {
                                    ownerScope.launch {
                                        stopAll()
                                        startReceiver(ownerScope, deviceName, onConnected)
                                    }
                                }
                            }
                            else -> {
                                // Switching between Wi-Fi STA and Phone Hotspot causes a ~1.2s interface
                                // handoff window; poll local interfaces briefly before declaring failure.
                                var recovered = false
                                repeat(7) {
                                    delay(300L)
                                    if (!isCurrentGeneration(generation)) return@collect
                                    if (networkScope.networkState.value is LanNetworkState.Available) {
                                        recovered = true
                                        return@repeat
                                    }
                                    networkScope.evaluateLocalInterfacesFallback()
                                    if (networkScope.networkState.value is LanNetworkState.Available) {
                                        recovered = true
                                        return@repeat
                                    }
                                }
                                if (!recovered && isCurrentGeneration(generation)) {
                                    activeTransport.stopTrustedAdvertising()
                                    _receiverState.value = LanReceiverRuntimeState.Error(
                                        "Local network unavailable. Reconnect Wi-Fi or turn on Hotspot and try again."
                                    )
                                }
                            }
                        }
                    }
                }

                activeListenerScope.launch {
                    activeTransport.trustedAdvertisingStatus?.collect { status ->
                        if (status == dev.glide.transport.lan.discovery.NsdDiscoveryAdapter.RegistrationStatus.Failed &&
                            isCurrentGeneration(generation)) {
                            activeTransport.stopNsdAdvertisingOnly()
                        }
                    }
                }

                // Rotate ephemeral LanLeaseIdentity before its 2-minute certificate validity window expires
                val rotationMarginMs = (activeIdentity.ttlMillis / 4).coerceAtMost(LEASE_RENEWAL_MARGIN_MS)
                val rotationDelayMs = (activeIdentity.ttlMillis - rotationMarginMs).coerceAtLeast(1_000L)
                activeListenerScope.launch {
                    delay(rotationDelayMs)
                    while (isCurrentGeneration(generation) &&
                        (shouldDeferLeaseRotation(_receiverState.value, activeIdentity) ||
                            synchronized(lock) { pairReadyResources != null })
                    ) {
                        delay(2_000L)
                    }
                    if (isCurrentGeneration(generation)) {
                        ownerScope.launch {
                            stopAll()
                            startReceiver(ownerScope, deviceName, onConnected)
                        }
                    }
                }

                val committed = synchronized(lock) {
                    if (!isCurrentGeneration(generation)) {
                        false
                    } else {
                        receiverResources = ReceiverResources(
                            networkScope = networkScope,
                            identity = activeIdentity,
                            listener = activeListener,
                            authority = authority,
                            transport = activeTransport,
                            listenerScope = activeListenerScope,
                            transportScope = activeTransportScope,
                            connectionJob = connectionJob,
                            networkJob = networkJob
                        )
                        true
                    }
                }
                if (!committed) {
                    connectionJob.cancel()
                    networkJob.cancel()
                    runCatching { activeTransport.close() }
                    runCatching { activeListener.close() }
                    runCatching { activeIdentity.close() }
                    runCatching { networkScope.close() }
                    activeListenerScope.cancel()
                    activeTransportScope.cancel()
                    return@launch
                }

                _receiverState.value = LanReceiverRuntimeState.Ready(
                    invitation = invitation,
                    endpointsSummary = endpoints.joinToString(", ") {
                        "${it.address}:${it.port}"
                    }
                )
            } catch (cancelled: CancellationException) {
                runCatching { transport?.close() }
                runCatching { listener?.close() }
                runCatching { identity?.close() }
                runCatching { networkScope?.close() }
                listenerScope?.cancel()
                transportScope?.cancel()
                return@launch
            } catch (error: Throwable) {
                runCatching { transport?.close() }
                runCatching { listener?.close() }
                runCatching { identity?.close() }
                runCatching { networkScope?.close() }
                listenerScope?.cancel()
                transportScope?.cancel()
                if (!isCurrentGeneration(generation)) return@launch
                _receiverState.value = LanReceiverRuntimeState.Error(
                    message = error.message ?: "Unable to start LAN receiver."
                )
            }
        }
        return true
    }

    @SuppressLint("NewApi")
    fun startSender(
        ownerScope: CoroutineScope,
        invitation: LanInvitation,
        localDeviceName: String,
        bootstrapRole: String = dev.glide.core.transport.lan.LanBootstrapMessage.ROLE_SENDER,
        onConnected: (LanTransferTransport, PeerDevice) -> Unit,
        onFailure: (String) -> Unit
    ): Boolean = startSender(
        ownerScope = ownerScope,
        invitation = invitation,
        localDeviceName = localDeviceName,
        bootstrapRole = bootstrapRole,
        onConnected = onConnected,
        onFailureTyped = { failure -> onFailure(failure.message) }
    )

    @JvmName("startSenderTyped")
    @SuppressLint("NewApi")
    fun startSender(
        ownerScope: CoroutineScope,
        invitation: LanInvitation,
        localDeviceName: String,
        bootstrapRole: String = dev.glide.core.transport.lan.LanBootstrapMessage.ROLE_SENDER,
        onConnected: (LanTransferTransport, PeerDevice) -> Unit,
        onFailureTyped: (dev.glide.transport.lan.LanConnectionFailure) -> Unit
    ): Boolean {
        val readinessError = readinessError()
        if (readinessError != null) {
            onFailureTyped(dev.glide.transport.lan.LanConnectionFailure.NetworkUnavailable(readinessError))
            return false
        }

        stopAll()
        val generation = synchronized(lock) { ++lifecycleGeneration }

        setupJob = ownerScope.launch {
            var networkScope: LanNetworkScope? = null
            var transport: LanTransferTransport? = null
            var transportScope: CoroutineScope? = null

            try {
                networkScope = networkScopeFactory()
                var availableState = awaitAvailableNetwork(networkScope)
                if (availableState == null) {
                    throw dev.glide.transport.lan.LanConnectionException(
                        dev.glide.transport.lan.LanConnectionFailure.NetworkUnavailable()
                    )
                }
                if (!allowLoopbackEndpointsForTesting) {
                    val refreshed = networkScope.refreshExtraLocalInterfaces() as? LanNetworkState.Available
                    if (refreshed != null) availableState = refreshed
                    if (invitation.endpoints.isNotEmpty() && invitation.endpoints.none { ep ->
                            LanAddressValidator.validateAddress(ep.address, availableState.subnets) ==
                                LanAddressValidationResult.Valid
                        }) {
                        val deadline = System.currentTimeMillis() + 2_500L
                        while (System.currentTimeMillis() < deadline) {
                            val next = networkScope.refreshExtraLocalInterfaces() as? LanNetworkState.Available
                            if (next != null) {
                                availableState = next
                                if (invitation.endpoints.any { ep ->
                                        LanAddressValidator.validateAddress(ep.address, next.subnets) ==
                                            LanAddressValidationResult.Valid
                                    }) {
                                    break
                                }
                            }
                            delay(200L)
                        }
                    }
                }

                val activeTransportScope = childScope(ownerScope)
                transportScope = activeTransportScope
                val activeTransport = transportFactory(networkScope, activeTransportScope)
                transport = activeTransport
                val peerId = PeerId("lan-${invitation.invitationId}")
                activeTransport.registerPendingInvitation(peerId, invitation, bootstrapRole)

                lateinit var connectionJob: Job
                connectionJob = activeTransportScope.launch {
                    activeTransport.observeConnectionEvents().collect { event ->
                        if (!isCurrentGeneration(generation)) return@collect
                        when (event) {
                            is ConnectionEvent.Connected ->
                                onConnected(activeTransport, event.peer)
                            is ConnectionEvent.Failed ->
                                onFailureTyped(dev.glide.transport.lan.LanConnectionFailure.Other(event.reason))
                            is ConnectionEvent.Rejected ->
                                onFailureTyped(dev.glide.transport.lan.LanConnectionFailure.Other("LAN pairing was rejected."))
                            is ConnectionEvent.Disconnected,
                            is ConnectionEvent.Initiated -> Unit
                        }
                    }
                }

                synchronized(lock) {
                    senderResources = SenderResources(
                        networkScope = networkScope,
                        transport = activeTransport,
                        transportScope = activeTransportScope,
                        connectionJob = connectionJob
                    )
                }

                activeTransport.initiateConnection(
                    peerId = peerId,
                    localDeviceName = localDeviceName.trim().ifEmpty { "Glide Device" }
                )
            } catch (cancelled: CancellationException) {
                runCatching { transport?.close() }
                runCatching { networkScope?.close() }
                transportScope?.cancel()
                return@launch
            } catch (error: Throwable) {
                runCatching { transport?.close() }
                runCatching { networkScope?.close() }
                transportScope?.cancel()
                if (!isCurrentGeneration(generation)) return@launch
                val failure = when (error) {
                    is dev.glide.transport.lan.LanConnectionException -> error.failure
                    is java.net.SocketTimeoutException -> dev.glide.transport.lan.LanConnectionFailure.Timeout()
                    is javax.net.ssl.SSLHandshakeException -> dev.glide.transport.lan.LanConnectionFailure.AuthenticationFailed()
                    else -> {
                        val msg = error.message ?: ""
                        if (msg.contains("OFF_LINK", ignoreCase = true) || msg.contains("off-link", ignoreCase = true)) {
                            dev.glide.transport.lan.LanConnectionFailure.OffLinkDestination()
                        } else {
                            dev.glide.transport.lan.LanConnectionFailure.Other(msg.ifBlank { "Unable to connect to LAN invitation." })
                        }
                    }
                }
                onFailureTyped(failure)
            }
        }
        return true
    }

    /** Resolve a current LAN endpoint for an enrolled identity without minting a QR invitation. */
    @SuppressLint("NewApi")
    fun startTrustedSender(
        ownerScope: CoroutineScope,
        trustedPeer: TrustedPeerRecord,
        trustManager: PersistentTrustManager,
        localDeviceName: String,
        onConnected: (LanTransferTransport, PeerDevice) -> Unit,
        onFailure: (dev.glide.transport.lan.LanConnectionFailure) -> Unit,
        resume: LanTransferTransport.TrustedResumeOpening? = null
    ): Boolean {
        val readinessError = readinessError()
        if (readinessError != null) {
            onFailure(dev.glide.transport.lan.LanConnectionFailure.NetworkUnavailable(readinessError))
            return false
        }

        stopAll(
            preservePairSuccess = true,
            preserveHotspotHost = AndroidHotspotConnections.hasActiveHost()
        )
        val generation = synchronized(lock) { ++lifecycleGeneration }
        setupJob = ownerScope.launch {
            var networkScope: LanNetworkScope? = null
            var transport: LanTransferTransport? = null
            var transportScope: CoroutineScope? = null
            try {
                networkScope = networkScopeFactory()
                check(awaitAvailableNetwork(networkScope) != null) {
                    "No eligible local network is available."
                }
                val activeScope = childScope(ownerScope)
                transportScope = activeScope
                val activeTransport = transportFactory(networkScope, activeScope)
                transport = activeTransport
                val discovery = activeTransport.nsdDiscoveryAdapter
                val availableState = networkScope.networkState.value as? LanNetworkState.Available
                discovery?.clearObservations()
                if (discovery != null && availableState?.network != null) {
                    discovery.startDiscovery()
                }
                activeTransport.subnetPresenceBeacon.clearObservations()
                val probeJob = activeScope.launch {
                    while (true) {
                        val gen = (networkScope.networkState.value as? LanNetworkState.Available)?.generation
                        if (gen != null) {
                            activeTransport.subnetPresenceBeacon.probeOnce(timeoutMs = 900L)
                        }
                        delay(300L)
                    }
                }
                val deadlineNs = System.nanoTime() + TRUSTED_DISCOVERY_TIMEOUT_MS * 1_000_000
                fun currentCandidates(): List<dev.glide.transport.lan.discovery.NsdDiscoveryAdapter.TrustedReconnectCandidate> {
                    val currentGeneration =
                        (networkScope.networkState.value as? LanNetworkState.Available)?.generation
                            ?: return emptyList()
                    val nowMs = System.currentTimeMillis()
                    val combined = (discovery?.getTrustedReconnectCandidates().orEmpty() +
                        activeTransport.subnetPresenceBeacon.getCandidatesSnapshot(currentGeneration))
                    return combined.filter {
                        it.networkGeneration == currentGeneration &&
                            nowMs - it.observedAtMs in 0..TRUSTED_CANDIDATE_MAX_AGE_MS
                    }.distinctBy { "${it.address}:${it.port}:${it.presenceId}" }
                }
                var found = currentCandidates()
                while (found.none { it.displayName.equals(trustedPeer.displayName, ignoreCase = true) } &&
                    System.nanoTime() < deadlineNs) {
                    delay(120)
                    found = currentCandidates()
                }
                probeJob.cancel()
                discovery?.stopDiscovery()

                // Names order candidates; exclude distinct enrolled peers so multi-peer retries never poke the wrong saved device.
                val otherEnrolledNames = runCatching { trustManager.trustedPeerSnapshot() }
                    .getOrDefault(emptyList())
                    .filter {
                        !it.peerFingerprintHex.equals(trustedPeer.peerFingerprintHex, ignoreCase = true) &&
                            !it.displayName.equals(trustedPeer.displayName, ignoreCase = true)
                    }
                    .map { it.displayName.trim().lowercase() }
                    .toSet()
                val candidates = found
                    .filter { candidate ->
                        candidate.displayName.equals(trustedPeer.displayName, ignoreCase = true) ||
                            candidate.displayName.trim().lowercase() !in otherEnrolledNames
                    }
                    .sortedWith(compareByDescending<dev.glide.transport.lan.discovery.NsdDiscoveryAdapter.TrustedReconnectCandidate> {
                        it.displayName.equals(trustedPeer.displayName, ignoreCase = true)
                    }.thenByDescending { it.observedAtMs })
                    .take(MAX_TRUSTED_CANDIDATES)
                if (candidates.isEmpty()) {
                    throw IllegalStateException("The paired device is not available on this network.")
                }

                val peerId = PeerId("lan-trusted-${java.util.UUID.randomUUID()}")
                val trustedCandidateEndpoints = candidates.map {
                    LanTransferTransport.TrustedCandidateEndpoint(
                        endpoint = LanEndpoint(it.address, it.port),
                        expectedPresenceId = it.presenceId.ifBlank { null },
                        isSavedEndpoint = false,
                        displayNameMatched = it.displayName.equals(trustedPeer.displayName, ignoreCase = true)
                    )
                }.distinctBy { it.endpoint }
                activeTransport.registerPendingTrustedPeer(
                    peerId,
                    LanTransferTransport.PendingTrustedPeer(
                        expectedFingerprintHex = trustedPeer.peerFingerprintHex,
                        expectedPublicKeyDerHex = trustedPeer.publicKeyDerHex,
                        displayName = trustedPeer.displayName,
                        endpoints = trustedCandidateEndpoints.map { it.endpoint },
                        localIdentityPublicKeyDer = trustManager.localPublicKeyDer(),
                        expectedPresenceId = trustedCandidateEndpoints.singleOrNull()?.expectedPresenceId,
                        resume = resume,
                        candidates = trustedCandidateEndpoints
                    )
                )
                val connectionJob = activeScope.launch {
                    activeTransport.observeConnectionEvents().collect { event ->
                        if (!isCurrentGeneration(generation)) return@collect
                        when (event) {
                            is ConnectionEvent.Connected -> onConnected(activeTransport, event.peer)
                            is ConnectionEvent.Failed -> onFailure(
                                dev.glide.transport.lan.LanConnectionFailure.Other(event.reason)
                            )
                            is ConnectionEvent.Rejected -> onFailure(
                                dev.glide.transport.lan.LanConnectionFailure.Other("Connection declined.")
                            )
                            else -> Unit
                        }
                    }
                }
                val committed = synchronized(lock) {
                    if (!isCurrentGeneration(generation)) {
                        false
                    } else {
                        senderResources = SenderResources(
                            networkScope = networkScope,
                            transport = activeTransport,
                            transportScope = activeScope,
                            connectionJob = connectionJob
                        )
                        true
                    }
                }
                if (!committed) {
                    connectionJob.cancel()
                    runCatching { activeTransport.close() }
                    runCatching { networkScope.close() }
                    activeScope.cancel()
                    return@launch
                }
                activeTransport.initiateConnection(peerId, localDeviceName)
            } catch (cancelled: CancellationException) {
                runCatching { transport?.close() }
                runCatching { networkScope?.close() }
                transportScope?.cancel()
            } catch (error: Throwable) {
                runCatching { transport?.close() }
                runCatching { networkScope?.close() }
                transportScope?.cancel()
                if (isCurrentGeneration(generation)) {
                    val failure = when (error) {
                        is dev.glide.transport.lan.LanConnectionException -> error.failure
                        is javax.net.ssl.SSLHandshakeException ->
                            dev.glide.transport.lan.LanConnectionFailure.AuthenticationFailed()
                        is java.net.SocketTimeoutException ->
                            dev.glide.transport.lan.LanConnectionFailure.Timeout()
                        else -> dev.glide.transport.lan.LanConnectionFailure.Other(
                            error.message ?: "Could not connect to the paired device."
                        )
                    }
                    onFailure(failure)
                }
            }
        }
        return true
    }

    /**
     * Connects to a sender-hosted invitation. The socket initiator is the local receiver;
     * transfer direction is therefore intentionally independent of connection direction.
     */
    @SuppressLint("NewApi")
    fun startReceiverViaInvitation(
        ownerScope: CoroutineScope,
        invitation: LanInvitation,
        localDeviceName: String,
        onConnected: (LanTransferTransport, PeerDevice) -> Unit,
        onFailure: (String) -> Unit
    ): Boolean = startSender(
        ownerScope = ownerScope,
        invitation = invitation,
        localDeviceName = localDeviceName,
        bootstrapRole = dev.glide.core.transport.lan.LanBootstrapMessage.ROLE_RECEIVER,
        onConnected = onConnected,
        onFailure = onFailure
    )

    @JvmName("startReceiverViaInvitationTyped")
    @SuppressLint("NewApi")
    fun startReceiverViaInvitation(
        ownerScope: CoroutineScope,
        invitation: LanInvitation,
        localDeviceName: String,
        onConnected: (LanTransferTransport, PeerDevice) -> Unit,
        onFailureTyped: (dev.glide.transport.lan.LanConnectionFailure) -> Unit
    ): Boolean = startSender(
        ownerScope = ownerScope,
        invitation = invitation,
        localDeviceName = localDeviceName,
        bootstrapRole = dev.glide.core.transport.lan.LanBootstrapMessage.ROLE_RECEIVER,
        onConnected = onConnected,
        onFailureTyped = onFailureTyped
    )

    @SuppressLint("NewApi")
    fun revokeReceiverInvitation(closeListener: Boolean = true) {
        val resources = synchronized(lock) { receiverResources } ?: return
        resources.authority.revokeActiveInvitation()
        if (closeListener) {
            runCatching { resources.listener.close() }
        }
        if (_receiverState.value is LanReceiverRuntimeState.Ready ||
            _receiverState.value is LanReceiverRuntimeState.Starting
        ) {
            _receiverState.value = if (closeListener) LanReceiverRuntimeState.Idle
                else LanReceiverRuntimeState.Available
        }
    }

    /**
     * SHAREit-style Sender Hotspot Host: opens a local 2.4 GHz WPA2 Hotspot (or reuses active SoftAP),
     * binds a wildcard TLS 1.3 listener, broadcasts availability over BLE + Hotspot QR, and accepts
     * the incoming Receiver connection (`ROLE_RECEIVER`) to begin sending.
     */
    @SuppressLint("NewApi")
    fun startSenderHotspotHost(
        ownerScope: CoroutineScope,
        localDeviceName: String,
        hostCreator: (suspend () -> AndroidHotspotConnections.Host?)? = null,
        onConnected: (LanTransferTransport, PeerDevice) -> Unit,
        onFailure: (String) -> Unit = {}
    ): Boolean {
        val readinessError = readinessError()
        if (readinessError != null) {
            _senderHostState.value = LanSenderHostState.Error(readinessError)
            onFailure(readinessError)
            return false
        }

        stopAll()
        val generation = synchronized(lock) { ++lifecycleGeneration }
        _senderHostState.value = LanSenderHostState.Starting

        setupJob = ownerScope.launch {
            var createdHost: AndroidHotspotConnections.Host? = null
            var networkScope: LanNetworkScope? = null
            var identity: LanLeaseIdentity? = null
            var listener: LanListener? = null
            var transport: LanTransferTransport? = null
            var listenerScope: CoroutineScope? = null
            var transportScope: CoroutineScope? = null

            try {
                val cleanDeviceName = localDeviceName.trim().ifEmpty { "Glide Device" }
                createdHost = hostCreator?.invoke()
                    ?: appContext?.let { AndroidHotspotConnections.createHost(it, cleanDeviceName) }
                if (createdHost == null && !allowLoopbackEndpointsForTesting) {
                    throw IllegalStateException(
                        "Could not start a Hotspot. Ensure Location is enabled or turn on Mobile Hotspot in Settings."
                    )
                }

                networkScope = networkScopeFactory()
                if (!allowLoopbackEndpointsForTesting) {
                    networkScope.refreshExtraLocalInterfaces()
                }
                val available = awaitHotspotAvailableNetwork(networkScope, allowLoopback = allowLoopbackEndpointsForTesting)
                    ?: throw IllegalStateException(
                        "Hotspot network interface did not become ready. Try again or toggle Hotspot in Settings."
                    )

                val activeIdentity = identityFactory()
                identity = activeIdentity
                val activeListenerScope = childScope(ownerScope)
                listenerScope = activeListenerScope
                val activeTransportScope = childScope(ownerScope)
                transportScope = activeTransportScope

                val activeListener = listenerFactory(
                    activeIdentity,
                    networkScope,
                    activeListenerScope
                )
                listener = activeListener
                val activeTransport = transportFactory(
                    networkScope,
                    activeTransportScope
                )
                transport = activeTransport
                activeTransport.configureTrustedReceive(trustedReceiveManager, cleanDeviceName)

                val authority = InvitationAuthority()
                activeTransport.attachServerListener(activeListener, authority)

                val endpoints = endpointsFor(
                    addresses = available.localAddresses,
                    port = activeListener.localPort,
                    hotspotOnly = !allowLoopbackEndpointsForTesting
                )
                if (endpoints.isEmpty()) {
                    throw IllegalStateException(
                        "The active Hotspot has no usable local IP address."
                    )
                }

                val cleanName = localDeviceName.trim().ifEmpty { "Glide Device" }
                val invitation = authority.mintInvitation(
                    endpoints = endpoints,
                    spkiSha256 = activeIdentity.spkiSha256,
                    deviceName = cleanName,
                    platform = "android",
                    ttlSeconds = SENDER_HOST_TTL_SECONDS,
                    networkGeneration = available.generation,
                    expectedRole = LanBootstrapMessage.ROLE_RECEIVER
                )

                val hotspotQr = if (createdHost != null && !createdHost.isExternalSystemHotspot && createdHost.ssid.isNotBlank()) {
                    runCatching {
                        HotspotInvitationCodec.encode(
                            HotspotInvitation(
                                ssid = createdHost.ssid,
                                passphrase = createdHost.passphrase,
                                pairing = invitation,
                                hostRole = HotspotInvitationCodec.ROLE_SENDER,
                                security = createdHost.security
                            )
                        )
                    }.getOrNull()
                } else null

                val advertiseUri = hotspotQr ?: InvitationCodec.encode(invitation)
                bleSignaler?.startHosting(
                    senderName = cleanName,
                    invitationUri = advertiseUri,
                    hostRoleOverride = HotspotInvitationCodec.ROLE_SENDER,
                    bridgeSsid = createdHost?.ssid
                )
                if (trustedReceiveManager != null) {
                    runCatching {
                        activeTransport.subnetPresenceBeacon.startAdvertising(
                            deviceName = cleanName,
                            localPort = activeListener.localPort,
                            presenceId = invitation.presence,
                            supportsTrustedReconnect = true,
                            isPairReady = false
                        )
                    }
                }

                val connectionJob = activeTransportScope.launch {
                    activeTransport.observeConnectionEvents().collect { event ->
                        if (!isCurrentGeneration(generation)) return@collect
                        when (event) {
                            is ConnectionEvent.Connected -> {
                                bleSignaler?.stopHosting()
                                activeTransport.subnetPresenceBeacon.stopAdvertising()
                                authority.revokeActiveInvitation()
                                _senderHostState.value = LanSenderHostState.Connected(event.peer)
                                onConnected(activeTransport, event.peer)
                            }
                            is ConnectionEvent.Failed -> {
                                activeTransport.subnetPresenceBeacon.stopAdvertising()
                                _senderHostState.value = LanSenderHostState.Error(event.reason)
                                onFailure(event.reason)
                            }
                            is ConnectionEvent.Rejected -> {
                                activeTransport.subnetPresenceBeacon.stopAdvertising()
                                _senderHostState.value = LanSenderHostState.Error("Receiver declined connection.")
                                onFailure("Receiver declined connection.")
                            }
                            is ConnectionEvent.Disconnected,
                            is ConnectionEvent.Initiated -> Unit
                        }
                    }
                }

                val networkJob = activeListenerScope.launch {
                    networkScope.networkState.collect { state ->
                        if (!isCurrentGeneration(generation)) return@collect
                        when (state) {
                            is LanNetworkState.Available -> {
                                val hotspotEpPresent = endpoints.any { ep ->
                                    state.localAddresses.any { addr ->
                                        addr.hostAddress?.substringBefore('%') == ep.address
                                    }
                                }
                                if (state.generation != available.generation || !hotspotEpPresent) {
                                    bleSignaler?.stopHosting()
                                    if (_senderHostState.value !is LanSenderHostState.Connected) {
                                        _senderHostState.value = LanSenderHostState.Error(
                                            "Hotspot interface disconnected before the receiver connected."
                                        )
                                    }
                                }
                            }
                            else -> {
                                var recovered = false
                                repeat(7) {
                                    delay(300L)
                                    if (!isCurrentGeneration(generation)) return@collect
                                    networkScope.refreshExtraLocalInterfaces()
                                    if (networkScope.networkState.value is LanNetworkState.Available) {
                                        recovered = true
                                        return@repeat
                                    }
                                }
                                if (!recovered && isCurrentGeneration(generation)) {
                                    bleSignaler?.stopHosting()
                                    _senderHostState.value = LanSenderHostState.Error(
                                        "Hotspot network became unavailable."
                                    )
                                }
                            }
                        }
                    }
                }

                val committed = synchronized(lock) {
                    if (!isCurrentGeneration(generation)) {
                        false
                    } else {
                        senderHostResources = SenderHostResources(
                            networkScope = networkScope,
                            identity = activeIdentity,
                            listener = activeListener,
                            authority = authority,
                            transport = activeTransport,
                            listenerScope = activeListenerScope,
                            transportScope = activeTransportScope,
                            connectionJob = connectionJob,
                            networkJob = networkJob,
                            host = createdHost
                        )
                        true
                    }
                }
                if (!committed) {
                    bleSignaler?.stopHosting()
                    connectionJob.cancel()
                    networkJob.cancel()
                    runCatching { activeTransport.close() }
                    runCatching { activeListener.close() }
                    runCatching { activeIdentity.close() }
                    runCatching { networkScope.close() }
                    runCatching { createdHost?.close() }
                    activeListenerScope.cancel()
                    activeTransportScope.cancel()
                    return@launch
                }

                _senderHostState.value = LanSenderHostState.Ready(
                    invitation = invitation,
                    hotspotQr = hotspotQr,
                    hotspotSsid = createdHost?.ssid.orEmpty(),
                    hotspotPassphrase = createdHost?.passphrase.orEmpty(),
                    isExternalHotspot = createdHost?.isExternalSystemHotspot == true,
                    endpointsSummary = endpoints.joinToString(", ") { "${it.address}:${it.port}" }
                )
            } catch (cancelled: CancellationException) {
                bleSignaler?.stopHosting()
                runCatching { transport?.close() }
                runCatching { listener?.close() }
                runCatching { identity?.close() }
                runCatching { networkScope?.close() }
                runCatching { createdHost?.close() }
                listenerScope?.cancel()
                transportScope?.cancel()
                return@launch
            } catch (error: Throwable) {
                bleSignaler?.stopHosting()
                runCatching { transport?.close() }
                runCatching { listener?.close() }
                runCatching { identity?.close() }
                runCatching { networkScope?.close() }
                runCatching { createdHost?.close() }
                listenerScope?.cancel()
                transportScope?.cancel()
                if (!isCurrentGeneration(generation)) return@launch
                val msg = error.message ?: "Unable to start Hotspot sender."
                _senderHostState.value = LanSenderHostState.Error(msg)
                onFailure(msg)
            }
        }
        return true
    }

    @SuppressLint("NewApi")
    fun stopSenderHotspotHost() {
        bleSignaler?.stopHosting()
        val hostRes: SenderHostResources?
        synchronized(lock) {
            if (senderHostResources != null) {
                lifecycleGeneration++
                setupJob?.cancel()
                setupJob = null
            }
            hostRes = senderHostResources
            senderHostResources = null
        }
        hostRes?.let {
            it.authority.revokeAll()
            it.connectionJob.cancel()
            it.networkJob.cancel()
            runCatching { it.transport.close() }
            runCatching { it.listener.close() }
            runCatching { it.identity.close() }
            runCatching { it.networkScope.close() }
            runCatching { it.host?.close() }
            it.listenerScope.cancel()
            it.transportScope.cancel()
        }
        AndroidHotspotConnections.closeActiveHost()
        _senderHostState.value = LanSenderHostState.Idle
    }

    @SuppressLint("NewApi")
    fun stopAll(
        preservePairSuccess: Boolean = false,
        preserveHotspotHost: Boolean = false
    ) {
        bleSignaler?.stopHosting()
        val keepSuccess = preservePairSuccess && _pairOnlyState.value is LanPairOnlyState.Success
        stopPairReadyWindowInternal(
            resetState = !keepSuccess,
            preserveHotspotHost = preserveHotspotHost
        )
        val receiver: ReceiverResources?
        val senderHost: SenderHostResources?
        val sender: SenderResources?
        synchronized(lock) {
            lifecycleGeneration++
            setupJob?.cancel()
            setupJob = null
            pairInitiatorJob?.cancel()
            pairInitiatorJob = null
            receiver = receiverResources
            senderHost = senderHostResources
            sender = senderResources
            receiverResources = null
            senderHostResources = null
            senderResources = null
        }

        receiver?.let {
            it.authority.revokeAll()
            it.connectionJob.cancel()
            it.networkJob.cancel()
            runCatching { it.transport.close() }
            runCatching { it.listener.close() }
            runCatching { it.identity.close() }
            runCatching { it.networkScope.close() }
            it.listenerScope.cancel()
            it.transportScope.cancel()
        }

        senderHost?.let {
            it.authority.revokeAll()
            it.connectionJob.cancel()
            it.networkJob.cancel()
            runCatching { it.transport.close() }
            runCatching { it.listener.close() }
            runCatching { it.identity.close() }
            runCatching { it.networkScope.close() }
            runCatching { it.host?.close() }
            it.listenerScope.cancel()
            it.transportScope.cancel()
        }

        sender?.let {
            it.connectionJob.cancel()
            runCatching { it.transport.close() }
            runCatching { it.networkScope.close() }
            it.transportScope.cancel()
        }

        _receiverState.value = LanReceiverRuntimeState.Idle
        _senderHostState.value = LanSenderHostState.Idle
    }

    /**
     * Starts a 120-second Ready-to-pair window supporting both QR-less 6-digit PIN (`spake2-pin-v1`)
     * and optional QR fallback (`qr-token-v2`). Reuses an active idle trusted receiver listener
     * when on Wi-Fi, or spins a scoped offline Hotspot/listener when [useOfflineHotspot] is true.
     */
    @SuppressLint("NewApi")
    fun startPairReadyWindow(
        ownerScope: CoroutineScope,
        localDeviceName: String,
        trustManager: PersistentTrustManager,
        useOfflineHotspot: Boolean = false,
        onPaired: (TrustedPeerRecord) -> Unit = {}
    ): Boolean {
        val readinessError = readinessError()
        if (readinessError != null) {
            _pairOnlyState.value = LanPairOnlyState.Failed(readinessError)
            return false
        }

        val cleanName = localDeviceName.trim().ifEmpty { "Glide Device" }
        val existingReceiver = synchronized(lock) { receiverResources }
        val existingPort = existingReceiver?.let { runCatching { it.listener.localPort }.getOrDefault(-1) } ?: -1
        val existingAvailable = existingReceiver?.networkScope?.networkState?.value as? LanNetworkState.Available
        val canReuseReceiver = !useOfflineHotspot &&
            existingReceiver != null &&
            existingReceiver.listener.isListening &&
            existingReceiver.listenerScope.isActive &&
            existingReceiver.transportScope.isActive &&
            existingReceiver.connectionJob.isActive &&
            !existingReceiver.identity.isExpiringSoon(marginMs = REUSE_LEASE_MARGIN_MS) &&
            existingPort in 1..65535 &&
            existingAvailable != null

        stopPairReadyWindowInternal(resetState = false)
        if (useOfflineHotspot) {
            stopAll()
        }

        val gen = synchronized(lock) { ++pairGeneration }
        _pairOnlyState.value = LanPairOnlyState.Verifying("Starting pairing...")

        pairSetupJob = ownerScope.launch {
            var standaloneHost: AndroidHotspotConnections.Host? = null
            var standaloneScope: LanNetworkScope? = null
            var standaloneIdentity: LanLeaseIdentity? = null
            var standaloneListener: LanListener? = null
            var standaloneTransport: LanTransferTransport? = null
            var standaloneListenerScope: CoroutineScope? = null
            var standaloneTransportScope: CoroutineScope? = null

            try {
                val activeReceiver = if (canReuseReceiver) existingReceiver else null
                val networkScope: LanNetworkScope
                val identity: LanLeaseIdentity
                val listener: LanListener
                val transport: LanTransferTransport
                val available: LanNetworkState.Available

                if (activeReceiver != null) {
                    networkScope = activeReceiver.networkScope
                    identity = activeReceiver.identity
                    listener = activeReceiver.listener
                    transport = activeReceiver.transport
                    available = existingAvailable!!
                } else {
                    if (useOfflineHotspot) {
                        standaloneHost = appContext?.let { AndroidHotspotConnections.createHost(it, cleanName) }
                        if (standaloneHost == null && !allowLoopbackEndpointsForTesting) {
                            throw IllegalStateException(
                                "Could not start offline Hotspot. Turn on Location or enable Mobile Hotspot in Settings."
                            )
                        }
                    }

                    networkScope = networkScopeFactory()
                    standaloneScope = networkScope
                    if (useOfflineHotspot) {
                        if (!allowLoopbackEndpointsForTesting) {
                            networkScope.refreshExtraLocalInterfaces()
                        }
                        available = awaitHotspotAvailableNetwork(
                            networkScope,
                            allowLoopback = allowLoopbackEndpointsForTesting
                        ) ?: throw IllegalStateException(
                            "Hotspot interface did not become ready. Try again or enable Mobile Hotspot in Settings."
                        )
                    } else {
                        if (!allowLoopbackEndpointsForTesting) {
                            networkScope.refreshExtraLocalInterfaces()
                        }
                        available = awaitAvailableNetwork(networkScope) ?: throw IllegalStateException(
                            "Connect to Wi-Fi or choose Pair offline via Hotspot."
                        )
                    }

                    identity = identityFactory()
                    standaloneIdentity = identity
                    val lScope = childScope(ownerScope)
                    standaloneListenerScope = lScope
                    val tScope = childScope(ownerScope)
                    standaloneTransportScope = tScope
                    listener = listenerFactory(identity, networkScope, lScope)
                    standaloneListener = listener
                    transport = transportFactory(networkScope, tScope)
                    standaloneTransport = transport
                    transport.attachServerListener(listener, InvitationAuthority())
                }

                val endpoints = endpointsFor(
                    addresses = available.localAddresses,
                    port = listener.localPort,
                    hotspotOnly = useOfflineHotspot && !allowLoopbackEndpointsForTesting
                )
                if (endpoints.isEmpty()) {
                    throw IllegalStateException("No local network address is available for pairing.")
                }

                val presenceId = java.util.UUID.randomUUID().toString().replace("-", "")
                val authority = PairReadyWindowAuthority(
                    presenceId = presenceId,
                    deviceName = cleanName,
                    platform = "android",
                    endpoints = endpoints,
                    serverSpkiSha256Hex = identity.spkiSha256
                )

                val hotspotSsid = standaloneHost?.ssid?.takeIf { it.isNotBlank() }
                val hotspotPass = standaloneHost?.passphrase?.takeIf { it.isNotBlank() }
                val hotspotSec = standaloneHost?.security ?: HotspotInvitationCodec.SECURITY_WPA2
                val effectiveQrUri = if (!hotspotSsid.isNullOrBlank() &&
                    (hotspotPass != null || hotspotSec == HotspotInvitationCodec.SECURITY_OPEN)
                ) {
                    runCatching {
                        HotspotInvitationCodec.encode(
                            HotspotInvitation.forPairOnly(
                                ssid = hotspotSsid,
                                passphrase = hotspotPass.orEmpty(),
                                pairOnlyPairing = authority.qrInvitation,
                                security = hotspotSec
                            )
                        )
                    }.getOrDefault(authority.qrInvitationUri)
                } else {
                    authority.qrInvitationUri
                }
                val epSummary = endpoints.joinToString(", ") { "${it.address}:${it.port}" }

                fun publishTargetReady(notice: String? = null) {
                    if (synchronized(lock) { pairGeneration != gen }) return
                    _pairOnlyState.value = LanPairOnlyState.TargetReady(
                        pin = String(authority.copyPinBytes() ?: ByteArray(0), java.nio.charset.StandardCharsets.US_ASCII)
                            .ifEmpty { authority.formattedPinDisplay.replace(" ", "") },
                        formattedPin = authority.formattedPinDisplay,
                        secondsRemaining = authority.remainingSeconds(),
                        qrInvitationUri = effectiveQrUri,
                        endpointsSummary = epSummary,
                        hotspotSsid = hotspotSsid,
                        hotspotPassphrase = hotspotPass,
                        isOfflineHotspot = useOfflineHotspot,
                        statusNotice = notice
                    )
                }

                transport.configureTrustedReceive(trustManager, cleanName)
                transport.configurePairOnlyResponder(
                    LanTransferTransport.PairOnlyResponderHandler(
                        activeWindowProvider = { authority },
                        isBusyProvider = { false },
                        onVerifying = {
                            if (synchronized(lock) { pairGeneration == gen }) {
                                _pairOnlyState.value = LanPairOnlyState.Verifying("Device")
                            }
                        },
                        approvePeer = { verified ->
                            val deferred = CompletableDeferred<Boolean>()
                            pendingPairApproval = deferred
                            if (synchronized(lock) { pairGeneration == gen }) {
                                _pairOnlyState.value = LanPairOnlyState.TargetApproval(
                                    peerName = verified.displayName,
                                    fingerprintShort = formatShortFingerprint(verified.fingerprintHex)
                                )
                            } else {
                                deferred.complete(false)
                            }
                            try {
                                deferred.await()
                            } finally {
                                if (pendingPairApproval === deferred) {
                                    pendingPairApproval = null
                                }
                            }
                        },
                        onCompleted = { outcome ->
                            if (synchronized(lock) { pairGeneration != gen }) return@PairOnlyResponderHandler
                            val enrolledPeer = outcome.peer
                            if (outcome.succeeded && enrolledPeer != null) {
                                val wasOfflineHotspot = synchronized(lock) { pairReadyResources?.isOfflineHotspot == true }
                                val liveSsid = AndroidHotspotConnections.host?.ssid
                                val keepHotspot = wasOfflineHotspot && !liveSsid.isNullOrBlank()
                                _pairOnlyState.value = LanPairOnlyState.Success(enrolledPeer.displayName)
                                onPaired(enrolledPeer)
                                ownerScope.launch {
                                    stopPairReadyWindowInternal(
                                        resetState = false,
                                        preserveHotspotHost = keepHotspot
                                    )
                                    if (keepHotspot) {
                                        appContext?.let { ctx ->
                                            dev.glide.app.service.TransferService.startHotspotShareKeepAlive(
                                                context = ctx,
                                                ssid = liveSsid!!,
                                                startIdleReceiver = true
                                            )
                                        }
                                    }
                                }
                            } else if (outcome.errorCode == Profile2Constants.ERROR_AUTH_FAILED &&
                                authority.isActive()
                            ) {
                                publishTargetReady(notice = outcome.userMessage)
                            } else {
                                _pairOnlyState.value = LanPairOnlyState.Failed(
                                    message = outcome.userMessage,
                                    errorCode = outcome.errorCode
                                )
                                ownerScope.launch {
                                    stopPairReadyWindowInternal(resetState = false)
                                }
                            }
                        }
                    )
                )

                val hasExternalHotspot = !useOfflineHotspot &&
                    appContext?.let { HotspotInterfaceWatcher.hasActiveHotspotIpv4(it) } == true
                val isHotspotNet = useOfflineHotspot ||
                    hasExternalHotspot ||
                    AndroidHotspotConnections.host != null ||
                    available.network == null
                if ((useOfflineHotspot && !hotspotSsid.isNullOrBlank()) || hasExternalHotspot) {
                    bleSignaler?.startHosting(
                        senderName = cleanName,
                        invitationUri = effectiveQrUri,
                        hostRoleOverride = HotspotInvitationCodec.ROLE_PAIR_ONLY,
                        bridgeSsid = hotspotSsid
                    )
                }
                transport.advertiseTrustedListener(
                    deviceName = cleanName,
                    presenceId = presenceId,
                    enableNsd = !isHotspotNet,
                    isPairReady = true
                )

                val tickerJob = ownerScope.launch {
                    while (authority.isActive() && synchronized(lock) { pairGeneration == gen }) {
                        val cur = _pairOnlyState.value
                        if (cur is LanPairOnlyState.TargetReady) {
                            _pairOnlyState.value = cur.copy(secondsRemaining = authority.remainingSeconds())
                        }
                        delay(1_000L)
                    }
                    if (!authority.isActive() && synchronized(lock) { pairGeneration == gen }) {
                        val cur = _pairOnlyState.value
                        if (cur is LanPairOnlyState.TargetReady) {
                            _pairOnlyState.value = LanPairOnlyState.Failed(
                                message = "Code expired — get a new code",
                                errorCode = Profile2Constants.ERROR_EXPIRED
                            )
                            stopPairReadyWindowInternal(resetState = false)
                        }
                    }
                }

                synchronized(lock) {
                    if (pairGeneration != gen) {
                        tickerJob.cancel()
                        authority.close()
                        runCatching { transport.configurePairOnlyResponder(null) }
                        if (activeReceiver == null) {
                            runCatching { transport.close() }
                            runCatching { listener.close() }
                            runCatching { identity.close() }
                            runCatching { networkScope.close() }
                            runCatching { standaloneHost?.close() }
                            standaloneListenerScope?.cancel()
                            standaloneTransportScope?.cancel()
                        }
                        return@launch
                    }
                    pairReadyResources = PairReadyResources(
                        generation = gen,
                        presenceId = presenceId,
                        localDeviceName = cleanName,
                        windowAuthority = authority,
                        endpointsSummary = epSummary,
                        hotspotSsid = hotspotSsid,
                        hotspotPassphrase = hotspotPass,
                        isOfflineHotspot = useOfflineHotspot,
                        tickerJob = tickerJob,
                        reusedReceiver = activeReceiver,
                        standaloneNetworkScope = if (activeReceiver == null) networkScope else null,
                        standaloneIdentity = standaloneIdentity,
                        standaloneListener = standaloneListener,
                        standaloneTransport = standaloneTransport,
                        standaloneListenerScope = standaloneListenerScope,
                        standaloneTransportScope = standaloneTransportScope,
                        standaloneHost = standaloneHost
                    )
                }

                publishTargetReady()
            } catch (cancelled: CancellationException) {
                runCatching { standaloneTransport?.close() }
                runCatching { standaloneListener?.close() }
                runCatching { standaloneIdentity?.close() }
                runCatching { standaloneScope?.close() }
                runCatching { standaloneHost?.close() }
                standaloneListenerScope?.cancel()
                standaloneTransportScope?.cancel()
            } catch (error: Throwable) {
                runCatching { standaloneTransport?.close() }
                runCatching { standaloneListener?.close() }
                runCatching { standaloneIdentity?.close() }
                runCatching { standaloneScope?.close() }
                runCatching { standaloneHost?.close() }
                standaloneListenerScope?.cancel()
                standaloneTransportScope?.cancel()
                if (synchronized(lock) { pairGeneration == gen }) {
                    _pairOnlyState.value = LanPairOnlyState.Failed(
                        error.message ?: "Could not start pairing window."
                    )
                }
            }
        }
        return true
    }

    @SuppressLint("NewApi")
    fun stopPairReadyWindow() {
        stopPairReadyWindowInternal(resetState = true)
    }

    @SuppressLint("NewApi")
    fun stopHostedHotspotShare() {
        bleSignaler?.stopHosting()
        stopPairReadyWindowInternal(resetState = false, preserveHotspotHost = false)
        AndroidHotspotConnections.closeActiveHost()
        notifyHotspotInterfaceChanged()
    }

    internal fun setPairOnlyStateForTesting(state: LanPairOnlyState) {
        _pairOnlyState.value = state
    }

    @SuppressLint("NewApi")
    private fun stopPairReadyWindowInternal(
        resetState: Boolean,
        preserveHotspotHost: Boolean = false
    ) {
        pendingPairApproval?.complete(false)
        pendingPairApproval = null
        val resources: PairReadyResources?
        synchronized(lock) {
            pairGeneration++
            pairSetupJob?.cancel()
            pairSetupJob = null
            resources = pairReadyResources
            pairReadyResources = null
        }
        resources?.let { res ->
            res.tickerJob?.cancel()
            runCatching { res.windowAuthority.close() }
            if (res.reusedReceiver != null) {
                runCatching { res.reusedReceiver.transport.configurePairOnlyResponder(null) }
                val isHotspotOnly = AndroidHotspotConnections.host != null ||
                    (res.reusedReceiver.networkScope.networkState.value as? LanNetworkState.Available)?.network == null
                runCatching {
                    res.reusedReceiver.transport.advertiseTrustedListener(
                        deviceName = res.localDeviceName,
                        presenceId = res.presenceId,
                        enableNsd = !isHotspotOnly,
                        isPairReady = false
                    )
                }
            } else {
                runCatching { res.standaloneTransport?.configurePairOnlyResponder(null) }
                runCatching { res.standaloneTransport?.stopTrustedAdvertising() }
                runCatching { res.standaloneTransport?.close() }
                runCatching { res.standaloneListener?.close() }
                runCatching { res.standaloneIdentity?.close() }
                runCatching { res.standaloneNetworkScope?.close() }
                if (!preserveHotspotHost) {
                    runCatching { res.standaloneHost?.close() }
                }
                res.standaloneListenerScope?.cancel()
                res.standaloneTransportScope?.cancel()
                if (res.isOfflineHotspot) {
                    bleSignaler?.stopHosting()
                    if (!preserveHotspotHost) {
                        AndroidHotspotConnections.closeActiveHost()
                    }
                }
            }
        }
        if (resetState) {
            _pairOnlyState.value = LanPairOnlyState.Idle
        }
    }

    fun approvePairOnly() {
        pendingPairApproval?.complete(true)
    }

    fun declinePairOnly() {
        pendingPairApproval?.complete(false)
    }

    fun resetPairOnlyState() {
        val isRunning = synchronized(lock) {
            pairReadyResources != null || pairSetupJob?.isActive == true || pairInitiatorJob?.isActive == true
        }
        if (!isRunning) {
            _pairOnlyState.value = LanPairOnlyState.Idle
        }
    }

    @SuppressLint("NewApi")
    fun pairWithPeerByPin(
        ownerScope: CoroutineScope,
        host: String,
        port: Int,
        expectedPresenceId: String?,
        sixDigitPin: String,
        localDeviceName: String,
        trustManager: PersistentTrustManager,
        onSuccess: (TrustedPeerRecord) -> Unit = {}
    ): Boolean {
        val readinessError = readinessError()
        if (readinessError != null) {
            _pairOnlyState.value = LanPairOnlyState.Failed(readinessError)
            return false
        }
        stopPairReadyWindowInternal(resetState = false)
        pairInitiatorJob?.cancel()
        val gen = synchronized(lock) { ++pairGeneration }
        val cleanName = localDeviceName.trim().ifEmpty { "Glide Device" }
        _pairOnlyState.value = LanPairOnlyState.Verifying(host)

        pairInitiatorJob = ownerScope.launch {
            var scope: LanNetworkScope? = null
            try {
                scope = networkScopeFactory()
                if (!allowLoopbackEndpointsForTesting) {
                    scope.refreshExtraLocalInterfaces()
                }
                val available = awaitAvailableNetwork(scope)
                if (available == null) {
                    if (synchronized(lock) { pairGeneration == gen }) {
                        _pairOnlyState.value = LanPairOnlyState.Failed(
                            "Couldn’t reach this device — connect to the same Wi-Fi or Hotspot."
                        )
                    }
                    return@launch
                }

                val client = Profile2PairingClient(
                    connector = PinnedTlsConnector(
                        networkScope = scope,
                        allowLoopbackForTesting = allowLoopbackEndpointsForTesting
                    )
                )
                val outcome = client.runPairOnlyWithPinAsync(
                    host = host.trim(),
                    port = port,
                    expectedPresenceId = expectedPresenceId,
                    sixDigitPin = sixDigitPin,
                    localDeviceName = cleanName,
                    trustManager = trustManager,
                    approvePeer = { verified ->
                        val deferred = CompletableDeferred<Boolean>()
                        pendingPairApproval = deferred
                        if (synchronized(lock) { pairGeneration == gen }) {
                            _pairOnlyState.value = LanPairOnlyState.InitiatorApproval(
                                peerName = verified.displayName,
                                fingerprintShort = formatShortFingerprint(verified.fingerprintHex)
                            )
                        } else {
                            deferred.complete(false)
                        }
                        try {
                            deferred.await()
                        } finally {
                            if (pendingPairApproval === deferred) {
                                pendingPairApproval = null
                            }
                        }
                    },
                    onVerifying = {
                        if (synchronized(lock) { pairGeneration == gen }) {
                            _pairOnlyState.value = LanPairOnlyState.Verifying(host)
                        }
                    }
                )
                if (synchronized(lock) { pairGeneration == gen }) {
                    val enrolledPeer = outcome.peer
                    if (outcome.succeeded && enrolledPeer != null) {
                        onSuccess(enrolledPeer)
                        _pairOnlyState.value = LanPairOnlyState.Success(enrolledPeer.displayName)
                    } else {
                        _pairOnlyState.value = LanPairOnlyState.Failed(
                            message = outcome.userMessage,
                            errorCode = outcome.errorCode
                        )
                    }
                }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (_: Exception) {
                if (synchronized(lock) { pairGeneration == gen }) {
                    _pairOnlyState.value = LanPairOnlyState.Failed(
                        "Couldn’t reach this device — check the local network"
                    )
                }
            } finally {
                runCatching { scope?.close() }
            }
        }
        return true
    }

    @SuppressLint("NewApi")
    suspend fun probePairReadyPeers(timeoutMs: Long = 1_100L): List<PairReadyLanPeer> {
        val candidates = mutableListOf<dev.glide.transport.lan.discovery.NsdDiscoveryAdapter.TrustedReconnectCandidate>()
        candidates.addAll(probeTrustedReconnectCandidates(timeoutMs))
        val existingReceiver = synchronized(lock) { receiverResources }
        val existingPairReady = synchronized(lock) { pairReadyResources }
        existingReceiver?.transport?.nsdDiscoveryAdapter?.getTrustedReconnectCandidates()?.let {
            candidates.addAll(it)
        }
        val localPorts = setOfNotNull(
            existingReceiver?.listener?.let { runCatching { it.localPort }.getOrNull() },
            existingPairReady?.standaloneListener?.let { runCatching { it.localPort }.getOrNull() }
        ).filter { it > 0 }.toSet()
        val localAddresses = buildSet {
            (existingReceiver?.networkScope?.networkState?.value as? LanNetworkState.Available)?.localAddresses?.forEach {
                it.hostAddress?.substringBefore('%')?.let(this::add)
            }
            (existingPairReady?.standaloneNetworkScope?.networkState?.value as? LanNetworkState.Available)?.localAddresses?.forEach {
                it.hostAddress?.substringBefore('%')?.let(this::add)
            }
        }
        return deduplicatePairReadyCandidates(
            candidates = candidates,
            localAddresses = localAddresses,
            localPorts = localPorts
        )
    }

    private fun formatShortFingerprint(hex: String): String {
        val clean = hex.trim().uppercase().take(12)
        return clean.chunked(4).joinToString("-")
    }

    private fun isCurrentGeneration(generation: Long): Boolean =
        synchronized(lock) { lifecycleGeneration == generation }

    private suspend fun awaitAvailableNetwork(
        networkScope: LanNetworkScope
    ): LanNetworkState.Available? {
        val current = networkScope.networkState.value
        if (current is LanNetworkState.Available) {
            if (current.network == null && networkScope.context != null) {
                val upgraded = withTimeoutOrNull(MANAGED_NETWORK_GRACE_MS) {
                    networkScope.networkState
                        .filterIsInstance<LanNetworkState.Available>()
                        .first { it.network != null }
                }
                if (upgraded != null) return upgraded
            }
            return networkScope.networkState.value as? LanNetworkState.Available ?: current
        }

        val awaited = withTimeoutOrNull(NETWORK_READY_TIMEOUT_MS) {
            networkScope.networkState
                .filterIsInstance<LanNetworkState.Available>()
                .first()
        }
        if (awaited != null) return awaited
        networkScope.evaluateLocalInterfacesFallback()
        return networkScope.networkState.value as? LanNetworkState.Available
    }

    /**
     * Probes active on-link interfaces (Hotspot SoftAP, Wi-Fi STA, or USB/LAN) for paired Glide
     * listeners without starting a transfer session. Used by the recipient picker UI.
     */
    @SuppressLint("NewApi")
    suspend fun probeTrustedReconnectCandidates(
        timeoutMs: Long = 1_100L
    ): List<dev.glide.transport.lan.discovery.NsdDiscoveryAdapter.TrustedReconnectCandidate> {
        if (readinessError() != null) return emptyList()
        val existing = synchronized(lock) {
            receiverResources?.transport?.subnetPresenceBeacon
                ?: pairReadyResources?.standaloneTransport?.subnetPresenceBeacon
        }
        val existingScope = synchronized(lock) {
            receiverResources?.networkScope
                ?: pairReadyResources?.standaloneNetworkScope
        }
        if (existing != null && existingScope?.networkState?.value is LanNetworkState.Available) {
            if (!allowLoopbackEndpointsForTesting) {
                existingScope.refreshExtraLocalInterfaces()
            }
            return existing.probeOnce(timeoutMs = timeoutMs)
        }
        val scope = networkScopeFactory()
        return try {
            if (!allowLoopbackEndpointsForTesting) {
                scope.refreshExtraLocalInterfaces()
            }
            awaitAvailableNetwork(scope) ?: return emptyList()
            val beacon = dev.glide.transport.lan.discovery.LanSubnetPresenceBeacon(
                networkScope = scope,
                allowLoopbackForTesting = allowLoopbackEndpointsForTesting
            )
            beacon.use { it.probeOnce(timeoutMs = timeoutMs) }
        } catch (_: Exception) {
            emptyList()
        } finally {
            runCatching { scope.close() }
        }
    }

    private suspend fun awaitHotspotAvailableNetwork(
        networkScope: LanNetworkScope,
        allowLoopback: Boolean
    ): LanNetworkState.Available? {
        if (allowLoopback) {
            (networkScope.networkState.value as? LanNetworkState.Available)?.let { return it }
        }
        val deadline = System.currentTimeMillis() + NETWORK_READY_TIMEOUT_MS
        while (System.currentTimeMillis() < deadline) {
            val state = networkScope.refreshExtraLocalInterfaces()
            if (state is LanNetworkState.Available) {
                val eps = endpointsFor(state.localAddresses, port = 1, hotspotOnly = !allowLoopback)
                if (eps.isNotEmpty()) return state
            }
            delay(200L)
        }
        return networkScope.networkState.value as? LanNetworkState.Available
    }

    private fun endpointsFor(
        addresses: List<InetAddress>,
        port: Int,
        hotspotOnly: Boolean = AndroidHotspotConnections.hasActiveHost()
    ): List<LanEndpoint> {
        val allowedHotspotIps = if (hotspotOnly) {
            val activeAddrs = AndroidHotspotConnections.host?.addresses.orEmpty()
            val discoveredAddrs = appContext?.let {
                AndroidHotspotConnections.listHotspotAddresses(it).mapNotNull { ip -> ip.hostAddress }
            }.orEmpty()
            (activeAddrs + discoveredAddrs).toSet()
        } else emptySet()

        return addresses
            .asSequence()
            .filter { address ->
                if (allowedHotspotIps.isNotEmpty()) {
                    address.hostAddress?.substringBefore('%')?.let(allowedHotspotIps::contains) == true
                } else {
                    AndroidHotspotConnections.host?.let {
                        address.hostAddress?.let(it.addresses::contains) == true
                    } ?: true
                }
            }
            .filterNot {
                it.isAnyLocalAddress ||
                    it.isLinkLocalAddress ||
                    (!allowLoopbackEndpointsForTesting && it.isLoopbackAddress)
            }
            .sortedWith(
                compareByDescending<InetAddress> { allowLoopbackEndpointsForTesting && it.isLoopbackAddress }
                    .thenByDescending { it is java.net.Inet4Address }
                    .thenBy { endpointInterfacePriority(it) }
            )
            .mapNotNull { address ->
                val numeric = address.hostAddress
                    ?.substringBefore('%')
                    ?.takeIf(LanEndpoint::isValidAddress)
                numeric?.let { LanEndpoint(it, port) }
            }
            .distinct()
            .take(LanInvitation.MAX_ENDPOINTS)
            .toList()
    }

    private fun endpointInterfacePriority(address: InetAddress): Int {
        val iface = runCatching {
            java.net.NetworkInterface.getByInetAddress(address)?.name?.lowercase().orEmpty()
        }.getOrDefault("")
        return when {
            iface.startsWith("swlan") || iface.startsWith("ap") || iface.startsWith("softap") || iface.startsWith("sap") || iface.startsWith("p2p") -> 0
            dev.glide.transport.lan.network.isSoftApInterfaceCandidate(iface, isWifiStaEnabled = true) -> 0
            iface.startsWith("wlan") || iface.startsWith("wifi") -> 1
            iface.startsWith("eth") -> 2
            else -> 3
        }
    }

    private fun readinessError(): String? {
        if (!LanFeatureConfig.isLanTransportEnabled) {
            return "LAN transfer is disabled in this build."
        }
        if (apiLevelProvider() < Build.VERSION_CODES.O) {
            return "LAN transfer requires Android 8.0 or newer."
        }
        val missing = PermissionPolicy.lanTransferPermissions(apiLevelProvider())
            .filterNot(permissionChecker)
        if (missing.isNotEmpty()) {
            return "Local network permission is required for LAN transfer."
        }
        return null
    }

    private fun childScope(parent: CoroutineScope): CoroutineScope {
        val parentJob = parent.coroutineContext[Job]
        return CoroutineScope(
            parent.coroutineContext + SupervisorJob(parentJob)
        )
    }

    companion object {
        private const val NETWORK_READY_TIMEOUT_MS = 5_000L
        private const val MANAGED_NETWORK_GRACE_MS = 250L
        private const val TRUSTED_ADVERTISE_WAIT_MS = 1_500L
        private const val TRUSTED_DISCOVERY_TIMEOUT_MS = 6_000L
        private const val TRUSTED_CANDIDATE_MAX_AGE_MS = 10_000L
        private const val MAX_TRUSTED_CANDIDATES = 8
        private const val LEASE_RENEWAL_MARGIN_MS = 30_000L
        internal const val RECEIVER_LEASE_TTL_MS = 10 * 60_000L
        internal const val SENDER_HOST_TTL_SECONDS = 300
        internal const val REUSE_LEASE_MARGIN_MS = 150_000L

        internal fun deduplicatePairReadyCandidates(
            candidates: List<dev.glide.transport.lan.discovery.NsdDiscoveryAdapter.TrustedReconnectCandidate>,
            localAddresses: Set<String> = emptySet(),
            localPorts: Set<Int> = emptySet(),
            nowMs: Long = System.currentTimeMillis(),
            maxAgeMs: Long = 15_000L
        ): List<PairReadyLanPeer> {
            val deduped = linkedMapOf<String, PairReadyLanPeer>()
            for (c in candidates.sortedByDescending { it.observedAtMs }) {
                if (!c.isPairReady) continue
                if (c.observedAtMs > 0L && nowMs - c.observedAtMs > maxAgeMs) continue
                if (c.port in localPorts && c.address in localAddresses) continue
                val peerKey = if (c.address.isNotBlank() && c.displayName.isNotBlank()) {
                    "${c.address.lowercase()}:${c.displayName.trim().lowercase()}"
                } else {
                    c.presenceId.ifBlank { "${c.address}:${c.port}" }
                }
                if (!deduped.containsKey(peerKey)) {
                    deduped[peerKey] = PairReadyLanPeer(
                        displayName = c.displayName,
                        address = c.address,
                        port = c.port,
                        presenceId = c.presenceId,
                        deviceType = c.deviceType
                    )
                }
            }
            return deduped.values.toList()
        }

        internal fun shouldDeferLeaseRotation(
            state: LanReceiverRuntimeState,
            identity: LanLeaseIdentity,
            nowEpochMs: Long = System.currentTimeMillis()
        ): Boolean {
            if (state is LanReceiverRuntimeState.Connected) return true
            if (state !is LanReceiverRuntimeState.Ready) return false
            val invExpiresMs = state.invitation.expiresAt.toLongOrNull()?.times(1_000L) ?: 0L
            val certHardStopMs = identity.createdAtEpochMs + identity.ttlMillis - 5_000L
            return nowEpochMs < invExpiresMs && nowEpochMs < certHardStopMs
        }

        @SuppressLint("NewApi")
        internal fun forTesting(
            networkScopeFactory: () -> LanNetworkScope,
            identityFactory: () -> LanLeaseIdentity =
                { LanLeaseIdentity.create(preferAndroidKeyStore = false) },
            permissionChecker: (String) -> Boolean = { true },
            apiLevelProvider: () -> Int = { Build.VERSION_CODES.Q },
            transportFactory: (LanNetworkScope, CoroutineScope) -> LanTransferTransport =
                { networkScope, scope ->
                    LanTransferTransport(
                        networkScope = networkScope,
                        allowLoopbackForTesting = true,
                        coroutineScope = scope
                    )
                },
            listenerFactory: (
                LanLeaseIdentity,
                LanNetworkScope,
                CoroutineScope
            ) -> LanListener = { identity, networkScope, scope ->
                LanListener(
                    identity = identity,
                    networkScope = networkScope,
                    bindAddress = InetAddress.getByName("127.0.0.1"),
                    port = 0,
                    allowLoopbackForTesting = true,
                    coroutineScope = scope
                )
            }
        ): ProductionLanController = ProductionLanController(
            appContext = null,
            bleSignaler = null,
            networkScopeFactory = networkScopeFactory,
            identityFactory = identityFactory,
            permissionChecker = permissionChecker,
            apiLevelProvider = apiLevelProvider,
            transportFactory = transportFactory,
            allowLoopbackEndpointsForTesting = true,
            listenerFactory = listenerFactory
        )
    }
}
