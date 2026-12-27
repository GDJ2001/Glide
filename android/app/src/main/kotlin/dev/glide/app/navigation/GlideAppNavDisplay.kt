package dev.glide.app.navigation

import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.setValue
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.ui.Modifier
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.compose.LifecycleResumeEffect
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch
import androidx.navigation3.runtime.entryProvider
import androidx.navigation3.runtime.rememberNavBackStack
import androidx.navigation3.ui.NavDisplay
import dev.glide.app.ui.HomeScreen
import dev.glide.app.ui.TransferScreen
import dev.glide.app.ui.selection.SelectionScreen
import dev.glide.app.ui.transfer.VerifiedItemUiState
import dev.glide.app.service.TransferRuntime
import dev.glide.app.connectivity.ConnectionKind
import dev.glide.app.ui.discovery.ConnectionSetupRecovery
import dev.glide.app.ui.discovery.rememberConnectionSetup
import androidx.compose.animation.EnterTransition
import androidx.compose.animation.ExitTransition
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.slideInHorizontally
import androidx.compose.animation.slideOutHorizontally
import androidx.compose.animation.togetherWith
import dev.glide.designsystem.GlideMotion
import dev.glide.designsystem.LocalReducedMotion
import dev.glide.designsystem.rememberWindowSizeClass
import dev.glide.app.navigation.adaptive.GlideAdaptiveScaffold

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun GlideAppNavDisplay(
    modifier: Modifier = Modifier,
    transferRuntime: TransferRuntime? = null,
    persistentTrustManager: dev.glide.core.identity.PersistentTrustManager? = null,
    initialRoute: GlideRoute = GlideRoute.Home,
    incomingRoute: GlideRoute? = null,
    incomingRouteNonce: Long = 0L,
    initialUiState: dev.glide.app.ui.transfer.TransferUiState? = null,
    initialAutoSaveStatus: dev.glide.app.ui.transfer.ExportUiStatus? = null,
    initialPairingState: dev.glide.app.ui.pairing.PairingUiState? = null,
    initialDiscoveryState: dev.glide.app.ui.discovery.DiscoveryUiState? = null,
    initialReceiveState: dev.glide.app.ui.discovery.ReceiveReadinessUiState? = null,
    customHistoryStore: dev.glide.core.ports.HistoryStore? = null,
    customSettingsStore: dev.glide.core.ports.SettingsStore? = null,
    customFileManager: dev.glide.core.ports.PrivateFileManager? = null,
    customTrustedPeerDao: dev.glide.data.db.TrustedPeerDao? = null,
    initialHistoryState: dev.glide.app.ui.history.HistoryUiState? = null,
    initialSettingsState: dev.glide.app.ui.settings.SettingsUiState? = null
) {
    val backStack = rememberNavBackStack(initialRoute)
    val isReducedMotion = LocalReducedMotion.current
    val windowSizeClass = rememberWindowSizeClass()
    val currentRoute = backStack.filterIsInstance<GlideRoute>().lastOrNull() ?: initialRoute

    // Route an incoming offer or 6-digit Nearby SAS verification once, regardless of screen.
    if (transferRuntime != null) {
        val incomingState by transferRuntime.transferState.collectAsStateWithLifecycle()
        val globalPairingState by transferRuntime.pairingState.collectAsStateWithLifecycle()
        var lastIncomingRoute by androidx.compose.runtime.remember { androidx.compose.runtime.mutableStateOf<String?>(null) }
        var lastVerifyingKey by androidx.compose.runtime.remember { androidx.compose.runtime.mutableStateOf<String?>(null) }
        androidx.compose.runtime.LaunchedEffect(incomingState) {
            if (incomingState is dev.glide.app.ui.transfer.TransferUiState.AwaitingConsent &&
                incomingState.role == dev.glide.core.domain.DeviceRole.Receiver &&
                incomingState.sessionId != lastIncomingRoute) {
                lastIncomingRoute = incomingState.sessionId
                if (backStack.lastOrNull() !is GlideRoute.Transfer) {
                    backStack.add(GlideRoute.Transfer(incomingState.sessionId))
                }
            }
        }
        androidx.compose.runtime.LaunchedEffect(globalPairingState) {
            val verifying = globalPairingState as? dev.glide.app.ui.pairing.PairingUiState.Verifying
            if (verifying == null) {
                lastVerifyingKey = null
            } else {
                val verifyKey = "${verifying.peerId.value}:${verifying.authDigits}"
                if (verifyKey != lastVerifyingKey) {
                    lastVerifyingKey = verifyKey
                    if (backStack.lastOrNull() !is GlideRoute.Transfer) {
                        backStack.add(
                            GlideRoute.Transfer(
                                sessionId = "nearby-verify-${verifying.peerId.value}"
                            )
                        )
                    }
                }
            }
        }
    }

    androidx.compose.runtime.LaunchedEffect(incomingRoute, incomingRouteNonce) {
        if (incomingRoute != null && incomingRoute != backStack.last()) {
            backStack.add(incomingRoute)
        }
    }

    GlideAdaptiveScaffold(
        windowSizeClass = windowSizeClass,
        currentRoute = currentRoute,
        onNavigateTopLevel = { targetRoute ->
            // Clear to the initial route then navigate to target (tab-style)
            while (backStack.size > 1) {
                backStack.removeAt(backStack.lastIndex)
            }
            if (targetRoute !is GlideRoute.Home) {
                backStack.add(targetRoute)
            }
        },
        modifier = modifier
    ) { _ ->
        NavDisplay(
            backStack = backStack,
            modifier = Modifier,
            onBack = {
                if (backStack.size > 1) {
                    backStack.removeAt(backStack.lastIndex)
                }
            },
            transitionSpec = {
                if (isReducedMotion) {
                    EnterTransition.None togetherWith ExitTransition.None
                } else {
                    (slideInHorizontally(
                        initialOffsetX = { (it * 0.15f).toInt() },
                        animationSpec = tween(GlideMotion.NavigationDurationMs, easing = GlideMotion.EnterEasing)
                    ) + fadeIn(
                        animationSpec = tween(GlideMotion.NavigationDurationMs, easing = GlideMotion.EnterEasing)
                    )) togetherWith (slideOutHorizontally(
                        targetOffsetX = { (-it * 0.15f).toInt() },
                        animationSpec = tween(GlideMotion.NavigationDurationMs, easing = GlideMotion.ExitEasing)
                    ) + fadeOut(
                        animationSpec = tween(GlideMotion.NavigationDurationMs, easing = GlideMotion.ExitEasing)
                    ))
                }
            },
            popTransitionSpec = {
                if (isReducedMotion) {
                    EnterTransition.None togetherWith ExitTransition.None
                } else {
                    (slideInHorizontally(
                        initialOffsetX = { (-it * 0.15f).toInt() },
                        animationSpec = tween(GlideMotion.NavigationDurationMs, easing = GlideMotion.EnterEasing)
                    ) + fadeIn(
                        animationSpec = tween(GlideMotion.NavigationDurationMs, easing = GlideMotion.EnterEasing)
                    )) togetherWith (slideOutHorizontally(
                        targetOffsetX = { (it * 0.15f).toInt() },
                        animationSpec = tween(GlideMotion.NavigationDurationMs, easing = GlideMotion.ExitEasing)
                    ) + fadeOut(
                        animationSpec = tween(GlideMotion.NavigationDurationMs, easing = GlideMotion.ExitEasing)
                    ))
                }
            },

        entryProvider = entryProvider {
            entry<GlideRoute.Home> {
                val context = androidx.compose.ui.platform.LocalContext.current
                androidx.compose.runtime.LaunchedEffect(transferRuntime) {
                    transferRuntime?.refreshPersistentTrustState()
                }
                val pairedDevicesFlow = androidx.compose.runtime.remember(transferRuntime, customTrustedPeerDao, context) {
                    if (transferRuntime != null) {
                        transferRuntime.trustState.map { it.trustedPeers }
                    } else {
                        val dao = customTrustedPeerDao ?: dev.glide.app.di.DatabaseModule.provideGlideDatabase(context).trustedPeerDao()
                        dao.observeAllPeers().map { peers ->
                            peers.map { peer ->
                                dev.glide.core.domain.TrustedPeerRecord(
                                    peerFingerprintHex = peer.peerFingerprint.lowercase(),
                                    publicKeyDerHex = peer.publicKeyDer.lowercase(),
                                    displayName = peer.displayName,
                                    pairedAtMs = peer.pairedAtMs,
                                    lastSeenAtMs = peer.lastSeenAtMs
                                )
                            }
                        }
                    }
                }
                val pairedDevices by pairedDevicesFlow.collectAsStateWithLifecycle(initialValue = emptyList())
                val historyStore = androidx.compose.runtime.remember(customHistoryStore, context) {
                    customHistoryStore ?: run {
                        val database = dev.glide.app.di.DatabaseModule.provideGlideDatabase(context)
                        dev.glide.data.store.RoomHistoryStore(
                            sessionDao = database.sessionDao(),
                            itemDao = database.itemDao(),
                            receivedFileDao = database.receivedFileDao()
                        )
                    }
                }
                val recentSessions by historyStore.observeSessions(limit = 5)
                    .collectAsStateWithLifecycle(initialValue = emptyList())
                val homeSettingsStore = androidx.compose.runtime.remember(customSettingsStore, context) {
                    customSettingsStore ?: dev.glide.app.di.DatabaseModule.provideSettingsStore(context)
                }
                val homeSettings by homeSettingsStore.settingsFlow
                    .collectAsStateWithLifecycle(initialValue = dev.glide.core.ports.GlideSettings())
                val isSessionActive = if (transferRuntime != null) {
                    val active by transferRuntime.isSessionActive.collectAsStateWithLifecycle()
                    active
                } else {
                    false
                }
                val currentActiveSessionId = if (transferRuntime != null) {
                    val sid by transferRuntime.activeSessionId.collectAsStateWithLifecycle()
                    sid
                } else {
                    null
                }
                val activeSessionId = currentActiveSessionId.takeIf { isSessionActive }
                var retainedEntries by androidx.compose.runtime.remember {
                    androidx.compose.runtime.mutableStateOf<List<dev.glide.app.ui.history.RetainedResumeEntryUi>>(emptyList())
                }
                val homeScope = androidx.compose.runtime.rememberCoroutineScope()
                val onlineLanPeers = if (transferRuntime != null) {
                    val peersFlow by transferRuntime.onlineLanPeers.collectAsStateWithLifecycle()
                    peersFlow
                } else {
                    emptyList()
                }
                val onlinePairedFingerprints = androidx.compose.runtime.remember(onlineLanPeers, transferRuntime) {
                    if (transferRuntime == null) emptySet()
                    else onlineLanPeers.mapNotNull { transferRuntime.resolveTrustedLanPeerFingerprint(it.id) }.toSet()
                }
                androidx.compose.runtime.DisposableEffect(pairedDevices.isNotEmpty(), transferRuntime) {
                    if (transferRuntime != null && pairedDevices.isNotEmpty()) {
                        transferRuntime.dispatch(dev.glide.app.service.TransferRuntimeCommand.StartLanPeerDiscovery)
                    }
                    onDispose {
                        transferRuntime?.dispatch(dev.glide.app.service.TransferRuntimeCommand.StopLanPeerDiscovery)
                    }
                }
                if (transferRuntime != null) {
                    val homeTrust by transferRuntime.trustState.collectAsStateWithLifecycle()
                    val retainedVersion by transferRuntime.retainedTransfersVersion.collectAsStateWithLifecycle()
                    val currentTransferState by transferRuntime.transferState.collectAsStateWithLifecycle()
                    val pausedSessionId =
                        (currentTransferState as? dev.glide.app.ui.transfer.TransferUiState.Paused)?.resumableSessionId
                    androidx.compose.runtime.LaunchedEffect(isSessionActive, homeTrust.trustedPeers, retainedVersion, pausedSessionId) {
                        retainedEntries = if (isSessionActive) {
                            emptyList()
                        } else {
                            transferRuntime.listRetainedTransfers()
                                .filter { pausedSessionId == null || it.sessionId != pausedSessionId }
                                .map { dev.glide.app.ui.history.RetainedResumeEntryUi(it.sessionId, it.label) }
                        }
                    }
                }
                HomeScreen(
                    onNavigateToSend = {
                        backStack.add(GlideRoute.Selection())
                    },
                    onNavigateToReceive = {
                        backStack.add(GlideRoute.ReceiveReadiness)
                    },
                    onNavigateToHistory = {
                        backStack.add(GlideRoute.History())
                    },
                    activeSessionId = activeSessionId,
                    onNavigateToTransfer = { sid ->
                        backStack.add(GlideRoute.Transfer(sid))
                    },
                    retainedEntries = retainedEntries,
                    onResumeRetained = { originalSessionId ->
                        dev.glide.app.service.TransferService.startRetainedResume(
                            context,
                            originalSessionId,
                            homeSettings.deviceName
                        )
                        backStack.add(GlideRoute.Transfer(resumingBatch = true))
                    },
                    onDiscardRetained = { originalSessionId ->
                        if (transferRuntime != null) {
                            homeScope.launch {
                                transferRuntime.discardRetainedTransfer(originalSessionId)
                                retainedEntries = transferRuntime.listRetainedTransfers().map {
                                    dev.glide.app.ui.history.RetainedResumeEntryUi(it.sessionId, it.label)
                                }
                            }
                        }
                    },
                    pairedDevices = pairedDevices,
                    onlinePairedFingerprints = onlinePairedFingerprints,
                    onPairDevice = {
                        backStack.add(GlideRoute.PairDevice)
                    },
                    onScanQr = {
                        backStack.add(GlideRoute.QrScanner(purpose = QrScanPurpose.UNIVERSAL))
                    },
                    onSelectPairedDevice = { peer ->
                        backStack.add(
                            GlideRoute.Selection(
                                pairedPeerFingerprintHex = peer.peerFingerprintHex
                            )
                        )
                    },
                    recentActivities = recentSessions
                        .filter { it.outcome != null }
                        .map { session ->
                        dev.glide.app.ui.RecentActivity(
                            sessionId = session.sessionId.value,
                            role = session.role,
                            peerLabel = session.peerLabel,
                            startedAtMs = session.startedAtMs,
                            outcome = session.outcome,
                            itemCount = session.itemCount,
                            totalBytes = session.totalBytes
                        )
                    },
                    onOpenRecentActivity = { sessionId ->
                        backStack.add(GlideRoute.History(initialSessionId = sessionId))
                    }
                )
            }
            entry<GlideRoute.Selection> { route ->
                val context = androidx.compose.ui.platform.LocalContext.current
                val setup = rememberConnectionSetup()
                val selectionSettingsStore = androidx.compose.runtime.remember(customSettingsStore, context) {
                    customSettingsStore ?: dev.glide.app.di.DatabaseModule.provideSettingsStore(context)
                }
                val selectionSettings by selectionSettingsStore.settingsFlow
                    .collectAsStateWithLifecycle(initialValue = dev.glide.core.ports.GlideSettings())
                val sendBatch: (dev.glide.core.domain.BatchId) -> Unit = { batchId ->
                    val pendingInvite = route.pendingLanInvitation?.let { encoded ->
                        runCatching { dev.glide.core.pairing.InvitationCodec.decode(encoded) }.getOrNull()
                    }
                    if (pendingInvite != null && transferRuntime != null) {
                        transferRuntime.prepareForNewTransfer(
                            dev.glide.app.ui.pairing.PairingUiState.Connecting(
                                peerId = dev.glide.core.domain.PeerId("lan-${pendingInvite.invitationId}"),
                                peerName = pendingInvite.name,
                                deviceType = dev.glide.app.ui.discovery.DeviceType.fromDeviceName(pendingInvite.name)
                            )
                        )
                        dev.glide.app.service.TransferService.startLanSenderPairing(
                            context = context,
                            invitation = pendingInvite,
                            selectionId = batchId,
                            localDeviceName = selectionSettings.deviceName
                        )
                        backStack.add(
                            GlideRoute.Transfer(
                                sessionId = "send-lan-${pendingInvite.invitationId}",
                                batchId = batchId.value
                            )
                        )
                    } else {
                        val sourceHandles = dev.glide.app.ui.selection.SelectedTransferStore
                            .getSourceMap(batchId).values.map { it.value }
                        backStack.add(nextRouteForPreparedSend(
                            batchId = batchId,
                            pairedPeerFingerprintHex = route.pairedPeerFingerprintHex,
                            sourceHandles = sourceHandles,
                            startTrustedSender = { selectedBatch, fingerprint ->
                                val peerName = transferRuntime?.trustState?.value?.trustedPeers
                                    ?.firstOrNull { it.peerFingerprintHex == fingerprint }
                                    ?.displayName
                                    ?: "Saved device"
                                transferRuntime?.prepareForNewTransfer(
                                    dev.glide.app.ui.pairing.PairingUiState.Connecting(
                                        peerId = dev.glide.core.domain.PeerId("saved-${fingerprint.take(16)}"),
                                        peerName = peerName,
                                        deviceType = dev.glide.app.ui.discovery.DeviceType.fromDeviceName(peerName)
                                    )
                                )
                                dev.glide.app.service.TransferService.startTrustedSender(
                                    context = context,
                                    selectionId = selectedBatch,
                                    peerFingerprintHex = fingerprint,
                                    localDeviceName = selectionSettings.deviceName
                                )
                            }
                        ))
                    }
                }
                val proceedWithBatch: (dev.glide.core.domain.BatchId) -> Unit = { batchId ->
                    if (route.pendingLanInvitation != null || route.pairedPeerFingerprintHex != null) {
                        setup.start(ConnectionKind.Lan) { sendBatch(batchId) }
                    } else {
                        sendBatch(batchId)
                    }
                }
                ConnectionSetupRecovery(setup)
                SelectionScreen(
                    initialUris = route.initialUris.map { android.net.Uri.parse(it) },
                    onBack = {
                        if (backStack.size > 1) {
                            backStack.removeAt(backStack.lastIndex)
                        }
                    },
                    onProceedToSend = { handle ->
                        val activeBatchId = dev.glide.app.ui.selection.SelectedTransferStore.getActive()?.batch?.id
                        if (activeBatchId != null) {
                            proceedWithBatch(activeBatchId)
                        } else if (route.pairedPeerFingerprintHex == null) {
                            backStack.add(GlideRoute.Discovery(sourceHandles = listOf(handle.value)))
                        }
                    },
                    onProceedToSendBatch = { batch ->
                        proceedWithBatch(batch.id)
                    }
                )
            }
            entry<GlideRoute.Discovery> { route ->
                val viewModel = if (transferRuntime != null) {
                    val runtimeFactory = androidx.compose.runtime.remember(transferRuntime) {
                        object : androidx.lifecycle.ViewModelProvider.Factory {
                            @Suppress("UNCHECKED_CAST")
                            override fun <T : androidx.lifecycle.ViewModel> create(modelClass: Class<T>): T {
                                return dev.glide.app.ui.discovery.DiscoveryViewModel(transferRuntime) as T
                            }
                        }
                    }
                    androidx.lifecycle.viewmodel.compose.viewModel<dev.glide.app.ui.discovery.DiscoveryViewModel>(
                        factory = runtimeFactory
                    )
                } else {
                    androidx.lifecycle.viewmodel.compose.viewModel<dev.glide.app.ui.discovery.DiscoveryViewModel>()
                }

                val context = androidx.compose.ui.platform.LocalContext.current
                val setup = rememberConnectionSetup()
                val discoveryIsVisible = currentRoute == route
                androidx.compose.runtime.DisposableEffect(viewModel, discoveryIsVisible, transferRuntime) {
                    if (discoveryIsVisible && initialDiscoveryState == null) {
                        transferRuntime?.dispatch(dev.glide.app.service.TransferRuntimeCommand.StartLanPeerDiscovery)
                    }
                    onDispose {
                        val pairingNow = transferRuntime?.pairingState?.value
                        val connectingNearby = pairingNow is dev.glide.app.ui.pairing.PairingUiState.Connecting ||
                            pairingNow is dev.glide.app.ui.pairing.PairingUiState.Verifying
                        if (!connectingNearby) {
                            viewModel.stopDiscovery()
                        }
                        transferRuntime?.dispatch(dev.glide.app.service.TransferRuntimeCommand.StopLanPeerDiscovery)
                    }
                }
                val startDiscoveryAtPointOfUse: () -> Unit = {
                    setup.start(ConnectionKind.Nearby, viewModel::setBlocked) { viewModel.startDiscovery() }
                }
                val discoveryScope = androidx.compose.runtime.rememberCoroutineScope()
                var isDiscoveryHotspotActive by androidx.compose.runtime.remember {
                    androidx.compose.runtime.mutableStateOf(false)
                }
                var hasStartedSetup by androidx.compose.runtime.saveable.rememberSaveable {
                    androidx.compose.runtime.mutableStateOf(false)
                }
                val uiState by viewModel.uiState.collectAsStateWithLifecycle()
                LifecycleResumeEffect(transferRuntime, discoveryIsVisible) {
                    if (discoveryIsVisible && initialDiscoveryState == null && transferRuntime != null) {
                        discoveryScope.launch {
                            transferRuntime.dispatch(dev.glide.app.service.TransferRuntimeCommand.StartLanPeerDiscovery)
                            val hotspotOn = dev.glide.app.connectivity.isPhoneHotspotActive(context)
                            isDiscoveryHotspotActive = hotspotOn
                            if (!hotspotOn) {
                                val pairingNow = transferRuntime.pairingState.value
                                val pairingBusy = transferRuntime.isSessionActive.value ||
                                    pairingNow is dev.glide.app.ui.pairing.PairingUiState.Connecting ||
                                    pairingNow is dev.glide.app.ui.pairing.PairingUiState.Verifying
                                if (!pairingBusy &&
                                    uiState !is dev.glide.app.ui.discovery.DiscoveryUiState.Searching &&
                                    setup.pending == null
                                ) {
                                    val missingPerms = dev.glide.app.connectivity.requiredPermissions(ConnectionKind.Nearby)
                                        .any {
                                            androidx.core.content.ContextCompat.checkSelfPermission(
                                                context,
                                                it
                                            ) != android.content.pm.PackageManager.PERMISSION_GRANTED
                                        }
                                    if (!missingPerms) {
                                        val blocker = dev.glide.app.connectivity.connectionBlocker(context, ConnectionKind.Nearby)
                                        if (blocker == null) {
                                            viewModel.startDiscovery()
                                        } else {
                                            viewModel.setBlocked(blocker)
                                        }
                                    }
                                }
                            }
                        }
                    }
                    onPauseOrDispose {}
                }
                androidx.compose.runtime.LaunchedEffect(initialDiscoveryState, transferRuntime, currentRoute == route) {
                    if (initialDiscoveryState != null) {
                        viewModel.setUiStateForTesting(initialDiscoveryState)
                    } else if (transferRuntime != null && currentRoute == route) {
                        transferRuntime.dispatch(dev.glide.app.service.TransferRuntimeCommand.StartLanPeerDiscovery)
                        val hotspotOn = dev.glide.app.connectivity.isPhoneHotspotActive(context)
                        isDiscoveryHotspotActive = hotspotOn
                        if (!hasStartedSetup && !hotspotOn) {
                            hasStartedSetup = true
                            val missingPerms = dev.glide.app.connectivity.requiredPermissions(ConnectionKind.Nearby)
                                .filterNot {
                                    androidx.core.content.ContextCompat.checkSelfPermission(
                                        context,
                                        it
                                    ) == android.content.pm.PackageManager.PERMISSION_GRANTED
                                }
                            if (missingPerms.isNotEmpty()) {
                                startDiscoveryAtPointOfUse()
                            } else {
                                val blocker = dev.glide.app.connectivity.connectionBlocker(context, ConnectionKind.Nearby)
                                if (blocker == null) {
                                    viewModel.startDiscovery()
                                } else {
                                    viewModel.setBlocked(blocker)
                                }
                            }
                        }
                    }
                }

                val discoverySettingsStore = androidx.compose.runtime.remember(customSettingsStore, context) {
                    customSettingsStore ?: dev.glide.app.di.DatabaseModule.provideSettingsStore(context)
                }
                val discoverySettings by discoverySettingsStore.settingsFlow
                    .collectAsStateWithLifecycle(initialValue = dev.glide.core.ports.GlideSettings())
                val senderQrViewModel = androidx.lifecycle.viewmodel.compose.viewModel<dev.glide.app.ui.pairing.QrPairingViewModel>()
                var showSenderHotspotSheet by androidx.compose.runtime.saveable.rememberSaveable {
                    androidx.compose.runtime.mutableStateOf(false)
                }
                val startSenderHotspot: () -> Unit = {
                    val resolvedBatchId = route.batchId
                        ?: dev.glide.app.ui.selection.SelectedTransferStore.getActive()?.batch?.id?.value
                    if (resolvedBatchId != null && transferRuntime != null) {
                        setup.start(ConnectionKind.Hotspot, onBlocked = { reason -> viewModel.setBlocked(reason) }) {
                            viewModel.stopDiscovery()
                            transferRuntime.dispatch(dev.glide.app.service.TransferRuntimeCommand.StopLanPeerDiscovery)
                            senderQrViewModel.showLiveReceiverStarting()
                            showSenderHotspotSheet = true
                            dev.glide.app.service.TransferService.startLanSenderHotspot(
                                context = context,
                                selectionId = dev.glide.core.domain.BatchId(resolvedBatchId),
                                localDeviceName = discoverySettings.deviceName
                            )
                        }
                    }
                }
                ConnectionSetupRecovery(setup, kind = ConnectionKind.Hotspot)
                val senderHotspotState = if (transferRuntime != null) {
                    val s by transferRuntime.lanSenderHostState.collectAsStateWithLifecycle()
                    s
                } else {
                    dev.glide.app.lan.LanSenderHostState.Idle
                }
                val senderQrState by senderQrViewModel.receiverState.collectAsStateWithLifecycle()
                androidx.compose.runtime.LaunchedEffect(senderHotspotState) {
                    when (val state = senderHotspotState) {
                        dev.glide.app.lan.LanSenderHostState.Idle -> Unit
                        dev.glide.app.lan.LanSenderHostState.Starting -> {
                            if (showSenderHotspotSheet) senderQrViewModel.showLiveReceiverStarting()
                        }
                        is dev.glide.app.lan.LanSenderHostState.Ready -> {
                            if (showSenderHotspotSheet) {
                                senderQrViewModel.showLiveReceiverInvitation(
                                    invitation = state.invitation,
                                    hotspotQr = state.hotspotQr,
                                    onRevoke = {
                                        dev.glide.app.service.TransferService.stopLanSenderHotspot(context)
                                    }
                                )
                            }
                        }
                        is dev.glide.app.lan.LanSenderHostState.Connected -> {
                            senderQrViewModel.clearLiveReceiverPresentation()
                            showSenderHotspotSheet = false
                            if (backStack.lastOrNull() !is GlideRoute.Transfer) {
                                transferRuntime?.prepareForNewTransfer(
                                    dev.glide.app.ui.pairing.PairingUiState.Connected(state.peer)
                                )
                                val resolvedBatchId = route.batchId
                                    ?: dev.glide.app.ui.selection.SelectedTransferStore.getActive()?.batch?.id?.value
                                backStack.add(
                                    GlideRoute.Transfer(
                                        sessionId = "send-hotspot-${state.peer.id.value}",
                                        batchId = resolvedBatchId
                                    )
                                )
                            }
                        }
                        is dev.glide.app.lan.LanSenderHostState.Error -> {
                            if (showSenderHotspotSheet) {
                                senderQrViewModel.showLiveReceiverError(state.message, state.canRetry)
                            }
                        }
                    }
                }
                val lanPeers = if (transferRuntime != null) {
                    val discovered by transferRuntime.onlineLanPeers.collectAsStateWithLifecycle()
                    discovered
                } else {
                    emptyList()
                }
                val discoveryPcHotspots = if (transferRuntime != null) {
                    val list by transferRuntime.discoveredPcHotspots.collectAsStateWithLifecycle()
                    list
                } else {
                    emptyList()
                }
                val discoveryJoiningPcHotspot = if (transferRuntime != null) {
                    val flag by transferRuntime.isJoiningPcHotspot.collectAsStateWithLifecycle()
                    flag
                } else false
                val discoveryPcBridgeStatus = if (transferRuntime != null) {
                    val msg by transferRuntime.pcBridgeStatus.collectAsStateWithLifecycle()
                    msg
                } else null
                androidx.compose.runtime.LaunchedEffect(transferRuntime, currentRoute == route) {
                    if (transferRuntime != null && currentRoute == route && initialDiscoveryState == null) {
                        transferRuntime.scanNearbyPcHotspots()
                    }
                }
                dev.glide.app.ui.discovery.DiscoveryScreen(
                    uiState = uiState,
                    lanPeers = lanPeers,
                    isHotspotActive = isDiscoveryHotspotActive,
                    pcHotspots = discoveryPcHotspots,
                    isJoiningPcHotspot = discoveryJoiningPcHotspot,
                    pcBridgeStatus = discoveryPcBridgeStatus,
                    onJoinPcHotspot = if (transferRuntime != null) { ssid ->
                        transferRuntime.joinPcHotspot(ssid)
                    } else null,
                    onStartHotspotSend = if (transferRuntime != null) startSenderHotspot else null,
                    onUseHotspot = {
                        if (transferRuntime != null) {
                            startSenderHotspot()
                        } else {
                            viewModel.stopDiscovery()
                            transferRuntime?.dispatch(dev.glide.app.service.TransferRuntimeCommand.StopLanPeerDiscovery)
                            backStack.add(GlideRoute.QrScanner(batchId = route.batchId))
                        }
                    },
                    onBack = {
                        viewModel.stopDiscovery()
                        transferRuntime?.dispatch(dev.glide.app.service.TransferRuntimeCommand.StopLanPeerDiscovery)
                        if (showSenderHotspotSheet) {
                            senderQrViewModel.clearLiveReceiverPresentation()
                            showSenderHotspotSheet = false
                            dev.glide.app.service.TransferService.stopLanSenderHotspot(context)
                        }
                        if (backStack.size > 1) {
                            backStack.removeAt(backStack.lastIndex)
                        }
                    },
                    onSelectPeer = { peerId ->
                        val trustedFingerprint = transferRuntime?.resolveTrustedLanPeerFingerprint(peerId)
                        if (trustedFingerprint != null) {
                            val resolvedBatchId = route.batchId
                                ?: dev.glide.app.ui.selection.SelectedTransferStore.getActive()?.batch?.id?.value
                            if (resolvedBatchId != null) {
                                val peerName = transferRuntime.trustState.value.trustedPeers
                                    .firstOrNull { it.peerFingerprintHex == trustedFingerprint }
                                    ?.displayName
                                    ?: "Saved device"
                                viewModel.stopDiscovery()
                                transferRuntime.dispatch(dev.glide.app.service.TransferRuntimeCommand.StopLanPeerDiscovery)
                                transferRuntime.prepareForNewTransfer(
                                    dev.glide.app.ui.pairing.PairingUiState.Connecting(
                                        peerId = dev.glide.core.domain.PeerId("saved-${trustedFingerprint.take(16)}"),
                                        peerName = peerName,
                                        deviceType = dev.glide.app.ui.discovery.DeviceType.fromDeviceName(peerName)
                                    )
                                )
                                dev.glide.app.service.TransferService.startTrustedSender(
                                    context = context,
                                    selectionId = dev.glide.core.domain.BatchId(resolvedBatchId),
                                    peerFingerprintHex = trustedFingerprint,
                                    localDeviceName = discoverySettings.deviceName
                                )
                                backStack.add(
                                    GlideRoute.Transfer(
                                        sessionId = "send-trusted-${trustedFingerprint.take(12)}",
                                        batchId = resolvedBatchId,
                                        pairedPeerFingerprintHex = trustedFingerprint
                                    )
                                )
                            }
                        } else {
                            val peer = (uiState as? dev.glide.app.ui.discovery.DiscoveryUiState.Searching)
                                ?.peers
                                ?.firstOrNull { it.id == peerId }
                            if (peer != null) {
                                viewModel.selectPeer(peerId) { selectedId ->
                                    transferRuntime?.pauseNearbyDiscoveryForConnection()
                                    transferRuntime?.dispatch(dev.glide.app.service.TransferRuntimeCommand.StopLanPeerDiscovery)
                                    transferRuntime?.prepareForNewTransfer(
                                        dev.glide.app.ui.pairing.PairingUiState.Connecting(
                                            peerId = selectedId,
                                            peerName = peer.displayName,
                                            deviceType = peer.deviceType
                                        )
                                    )
                                    dev.glide.app.service.TransferService.startNearbySenderPairing(
                                        context = context,
                                        peerId = selectedId,
                                        peerName = peer.displayName,
                                        selectionId = route.batchId?.let { dev.glide.core.domain.BatchId(it) },
                                        localDeviceName = discoverySettings.deviceName
                                    )
                                    backStack.add(
                                        GlideRoute.Transfer(
                                            sessionId = "nearby-send-${selectedId.value}",
                                            batchId = route.batchId
                                        )
                                    )
                                }
                            }
                        }
                    },
                    onRetry = startDiscoveryAtPointOfUse,
                    onResolveBlocker = { reason ->
                        val kind = if (reason is dev.glide.app.ui.discovery.BlockedReason.LocationDisabled) {
                            ConnectionKind.Hotspot
                        } else {
                            ConnectionKind.Nearby
                        }
                        setup.openSettings(kind, reason, viewModel::setBlocked) {
                            if (kind == ConnectionKind.Hotspot) startSenderHotspot()
                            else viewModel.startDiscovery()
                        }
                    },
                    onScanQrClicked = {
                        viewModel.stopDiscovery()
                        transferRuntime?.dispatch(dev.glide.app.service.TransferRuntimeCommand.StopLanPeerDiscovery)
                        backStack.add(GlideRoute.QrScanner(batchId = route.batchId))
                    }
                )
                if (showSenderHotspotSheet) {
                    dev.glide.app.ui.pairing.QrInvitationSheet(
                        uiState = senderQrState,
                        onRefresh = startSenderHotspot,
                        onDismiss = {
                            senderQrViewModel.clearLiveReceiverPresentation()
                            showSenderHotspotSheet = false
                            dev.glide.app.service.TransferService.stopLanSenderHotspot(context)
                            startDiscoveryAtPointOfUse()
                        },
                        sheetTitle = "Send via Hotspot",
                        subtitleBanner = "Open Receive files on the other phone and tap Connect, or scan this QR code."
                    )
                }
            }
            entry<GlideRoute.ReceiveReadiness> {
                val context = androidx.compose.ui.platform.LocalContext.current
                val receiveSettingsStore = androidx.compose.runtime.remember(customSettingsStore, context) {
                    customSettingsStore ?: dev.glide.app.di.DatabaseModule.provideSettingsStore(context)
                }
                val receiveSettings by receiveSettingsStore.settingsFlow
                    .collectAsStateWithLifecycle(initialValue = dev.glide.core.ports.GlideSettings())
                val viewModel = if (transferRuntime != null) {
                    val runtimeFactory = androidx.compose.runtime.remember(transferRuntime) {
                        object : androidx.lifecycle.ViewModelProvider.Factory {
                            @Suppress("UNCHECKED_CAST")
                            override fun <T : androidx.lifecycle.ViewModel> create(modelClass: Class<T>): T {
                                return dev.glide.app.ui.discovery.ReceiveReadinessViewModel(transferRuntime) as T
                            }
                        }
                    }
                    androidx.lifecycle.viewmodel.compose.viewModel<dev.glide.app.ui.discovery.ReceiveReadinessViewModel>(
                        factory = runtimeFactory
                    )
                } else {
                    androidx.lifecycle.viewmodel.compose.viewModel<dev.glide.app.ui.discovery.ReceiveReadinessViewModel>()
                }
                val qrViewModel = androidx.lifecycle.viewmodel.compose.viewModel<dev.glide.app.ui.pairing.QrPairingViewModel>()
                var showQrSheet by androidx.compose.runtime.saveable.rememberSaveable { androidx.compose.runtime.mutableStateOf(false) }

                val setup = rememberConnectionSetup()
                val startAdvertising: () -> Unit = {
                    val localName = receiveSettings.deviceName
                    if (transferRuntime != null) {
                        dev.glide.app.service.TransferService.startNearbyReceiver(context, localName)
                    } else {
                        viewModel.startAdvertising(localName)
                    }
                }
                val startAdvertisingAtPointOfUse: () -> Unit = {
                    setup.start(ConnectionKind.Nearby, viewModel::setBlocked, startAdvertising)
                }
                val startLanReceiverAtPointOfUse: () -> Unit = startLanReceiver@ {
                    if (setup.pending != null) return@startLanReceiver
                    viewModel.stopAdvertising()
                    val localName = receiveSettings.deviceName
                    if (transferRuntime == null || initialReceiveState != null) {
                        qrViewModel.startReceiving(
                            deviceName = localName,
                            endpoints = listOf(dev.glide.core.pairing.LanEndpoint("192.168.1.42", 8443)),
                            spkiSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
                        )
                        showQrSheet = true
                    } else {
                        if (dev.glide.transport.lan.network.AndroidHotspotConnections.host != null) showQrSheet = true
                        setup.start(ConnectionKind.Lan) {
                            qrViewModel.showLiveReceiverStarting()
                            showQrSheet = true
                            dev.glide.app.service.TransferService.startLanReceiver(context, receiveSettings.deviceName)
                        }
                    }
                }
                ConnectionSetupRecovery(setup, kind = ConnectionKind.Lan) {
                    dev.glide.transport.lan.network.AndroidHotspotConnections.closeUnclaimed()
                    showQrSheet = false
                }

                val hotspotScope = androidx.compose.runtime.rememberCoroutineScope()
                var hotspotStatus by androidx.compose.runtime.remember { androidx.compose.runtime.mutableStateOf<String?>(null) }
                var startingHotspot by androidx.compose.runtime.remember { androidx.compose.runtime.mutableStateOf(false) }
                var showManualHotspotFallback by androidx.compose.runtime.saveable.rememberSaveable {
                    androidx.compose.runtime.mutableStateOf(false)
                }
                val startHotspot: () -> Unit = {
                    if (!startingHotspot && transferRuntime != null) {
                        startingHotspot = true
                        hotspotStatus = "Starting hotspot…"
                        hotspotScope.launch {
                            try {
                                val host = dev.glide.transport.lan.network.AndroidHotspotConnections.createHost(context)
                                if (host == null) {
                                    hotspotStatus = "Glide couldn’t start a hotspot automatically. Use Android hotspot settings below."
                                    showManualHotspotFallback = true
                                } else {
                                    hotspotStatus = null
                                    showManualHotspotFallback = false
                                    transferRuntime.dispatch(dev.glide.app.service.TransferRuntimeCommand.StopLanReceiver)
                                    startLanReceiverAtPointOfUse()
                                }
                            } catch (error: Exception) {
                                if (error is kotlinx.coroutines.CancellationException) throw error
                                hotspotStatus = "Glide couldn’t start a hotspot automatically. Use Android hotspot settings below."
                                showManualHotspotFallback = true
                            } finally {
                                startingHotspot = false
                            }
                        }
                    }
                }
                val uiState by viewModel.uiState.collectAsStateWithLifecycle()
                val qrState by qrViewModel.receiverState.collectAsStateWithLifecycle()
                val lanReceiverState = if (transferRuntime != null) {
                    val runtimeLanState by transferRuntime.lanReceiverState.collectAsStateWithLifecycle()
                    runtimeLanState
                } else {
                    dev.glide.app.lan.LanReceiverRuntimeState.Idle
                }

                var isReceiveHotspotActive by androidx.compose.runtime.remember {
                    androidx.compose.runtime.mutableStateOf(false)
                }
                var hasStartedReceiveSetup by androidx.compose.runtime.saveable.rememberSaveable {
                    androidx.compose.runtime.mutableStateOf(false)
                }
                val nearbyPermsLauncher = androidx.activity.compose.rememberLauncherForActivityResult(
                    androidx.activity.result.contract.ActivityResultContracts.RequestMultiplePermissions()
                ) {
                    transferRuntime?.startHotspotBleScan()
                    hotspotScope.launch {
                        val blocker = dev.glide.app.connectivity.connectionBlocker(context, ConnectionKind.Nearby)
                        if (blocker == null) {
                            startAdvertising()
                        } else {
                            viewModel.setBlocked(blocker)
                        }
                    }
                }
                androidx.compose.runtime.LaunchedEffect(initialReceiveState, transferRuntime) {
                    if (initialReceiveState != null) {
                        viewModel.setUiStateForTesting(initialReceiveState)
                    } else if (transferRuntime != null && !showQrSheet && !hasStartedReceiveSetup) {
                        hasStartedReceiveSetup = true
                        val hotspotOn = dev.glide.app.connectivity.isPhoneHotspotActive(context)
                        isReceiveHotspotActive = hotspotOn
                        if (hotspotOn) {
                            viewModel.setBlocked(dev.glide.app.ui.discovery.BlockedReason.WifiDisabled)
                            if (dev.glide.transport.lan.network.AndroidHotspotConnections.host != null) {
                                startLanReceiverAtPointOfUse()
                            } else {
                                dev.glide.app.service.TransferService.startLanReceiver(
                                    context = context,
                                    localDeviceName = receiveSettings.deviceName,
                                    idleAutoStart = true
                                )
                            }
                        } else {
                            val missingPerms = dev.glide.app.connectivity.requiredPermissions(ConnectionKind.Nearby)
                                .filterNot {
                                    androidx.core.content.ContextCompat.checkSelfPermission(
                                        context,
                                        it
                                    ) == android.content.pm.PackageManager.PERMISSION_GRANTED
                                }
                            if (missingPerms.isNotEmpty()) {
                                nearbyPermsLauncher.launch(missingPerms.toTypedArray())
                            } else {
                                // Never auto-open ACTION_WIFI panel on entry (prevents home-router hijack
                                // before the user chooses a Sender's Hotspot over BLE or QR).
                                val blocker = dev.glide.app.connectivity.connectionBlocker(context, ConnectionKind.Nearby)
                                if (blocker == null) {
                                    startAdvertising()
                                } else {
                                    viewModel.setBlocked(blocker)
                                }
                            }
                        }
                    }
                }
                val receiveIsVisible = currentRoute is GlideRoute.ReceiveReadiness
                var pendingBleHotspot by androidx.compose.runtime.remember {
                    androidx.compose.runtime.mutableStateOf<dev.glide.core.pairing.HotspotInvitation?>(null)
                }
                androidx.compose.runtime.DisposableEffect(transferRuntime, receiveIsVisible, showQrSheet, pendingBleHotspot == null) {
                    if (initialReceiveState == null && transferRuntime != null && receiveIsVisible && !showQrSheet && pendingBleHotspot == null) {
                        transferRuntime.startHotspotBleScan()
                    }
                    onDispose {
                        transferRuntime?.stopHotspotBleScan()
                    }
                }
                var isFetchingBleSender by androidx.compose.runtime.remember {
                    androidx.compose.runtime.mutableStateOf(false)
                }
                var bleJoinNotice by androidx.compose.runtime.remember {
                    androidx.compose.runtime.mutableStateOf<String?>(null)
                }
                val discoveredBleHosts = if (transferRuntime != null) {
                    val list by transferRuntime.discoveredHotspotHosts.collectAsStateWithLifecycle()
                    list.map {
                        dev.glide.app.ui.discovery.HotspotSenderNearby(
                            address = it.deviceAddress,
                            senderName = it.senderName,
                            hasCredentials = it.hasHotspotCredentials
                        )
                    }
                } else {
                    emptyList()
                }
                LifecycleResumeEffect(transferRuntime, showQrSheet, receiveIsVisible, pendingBleHotspot == null) {
                    if (initialReceiveState == null && transferRuntime != null && receiveIsVisible && !showQrSheet && pendingBleHotspot == null) {
                        transferRuntime.startHotspotBleScan()
                        hotspotScope.launch {
                            val pairing = transferRuntime.pairingState.value
                            val busy = transferRuntime.isSessionActive.value ||
                                pairing is dev.glide.app.ui.pairing.PairingUiState.Connecting ||
                                pairing is dev.glide.app.ui.pairing.PairingUiState.Verifying ||
                                pairing is dev.glide.app.ui.pairing.PairingUiState.Connected
                            if (busy) return@launch
                            val hotspotOn = dev.glide.app.connectivity.isPhoneHotspotActive(context)
                            isReceiveHotspotActive = hotspotOn
                            if (hotspotOn) {
                                viewModel.setBlocked(dev.glide.app.ui.discovery.BlockedReason.WifiDisabled)
                                val currentLan = transferRuntime.lanReceiverState.value
                                if (currentLan !is dev.glide.app.lan.LanReceiverRuntimeState.Ready &&
                                    currentLan !is dev.glide.app.lan.LanReceiverRuntimeState.Starting &&
                                    currentLan !is dev.glide.app.lan.LanReceiverRuntimeState.Connected
                                ) {
                                    dev.glide.app.service.TransferService.startLanReceiver(
                                        context = context,
                                        localDeviceName = receiveSettings.deviceName,
                                        idleAutoStart = true
                                    )
                                }
                            } else if (uiState is dev.glide.app.ui.discovery.ReceiveReadinessUiState.Blocked) {
                                val blocker = dev.glide.app.connectivity.connectionBlocker(context, ConnectionKind.Nearby)
                                if (blocker == null) {
                                    startAdvertising()
                                }
                            }
                        }
                    }
                    onPauseOrDispose {}
                }
                androidx.compose.runtime.LaunchedEffect(lanReceiverState) {
                    when (val state = lanReceiverState) {
                        dev.glide.app.lan.LanReceiverRuntimeState.Idle -> Unit
                        dev.glide.app.lan.LanReceiverRuntimeState.Available -> Unit
                        dev.glide.app.lan.LanReceiverRuntimeState.Starting -> {
                            if (showQrSheet) qrViewModel.showLiveReceiverStarting()
                        }
                        is dev.glide.app.lan.LanReceiverRuntimeState.Ready -> {
                            if (showQrSheet) {
                                qrViewModel.showLiveReceiverInvitation(
                                    invitation = state.invitation,
                                    hotspotQr = dev.glide.transport.lan.network.AndroidHotspotConnections.host?.let { host ->
                                        runCatching {
                                            dev.glide.core.pairing.HotspotInvitationCodec.encode(
                                                dev.glide.core.pairing.HotspotInvitation(host.ssid, host.passphrase, state.invitation)
                                            )
                                        }.getOrNull()
                                    },
                                    onRevoke = {
                                        transferRuntime?.dispatch(
                                            dev.glide.app.service.TransferRuntimeCommand.RevokeLanReceiverInvitation
                                        )
                                    }
                                )
                            }
                        }
                        is dev.glide.app.lan.LanReceiverRuntimeState.Error -> {
                            if (showQrSheet) {
                                qrViewModel.showLiveReceiverError(
                                    message = state.message,
                                    canRetry = state.canRetry
                                )
                            }
                        }
                        is dev.glide.app.lan.LanReceiverRuntimeState.Connected -> {
                            qrViewModel.clearLiveReceiverPresentation()
                            showQrSheet = false
                            // The global offer observer opens Transfer when consent is needed.
                        }
                    }
                }

                val receivePcHotspots = if (transferRuntime != null) {
                    val list by transferRuntime.discoveredPcHotspots.collectAsStateWithLifecycle()
                    list
                } else {
                    emptyList()
                }
                val receiveJoiningPcHotspot = if (transferRuntime != null) {
                    val flag by transferRuntime.isJoiningPcHotspot.collectAsStateWithLifecycle()
                    flag
                } else false
                val receivePcBridgeStatus = if (transferRuntime != null) {
                    val msg by transferRuntime.pcBridgeStatus.collectAsStateWithLifecycle()
                    msg
                } else null
                androidx.compose.runtime.LaunchedEffect(transferRuntime, receiveIsVisible) {
                    if (transferRuntime != null && receiveIsVisible && initialReceiveState == null) {
                        transferRuntime.scanNearbyPcHotspots()
                    }
                }

                dev.glide.app.ui.discovery.ReceiveReadinessScreen(
                    uiState = uiState,
                    pcHotspots = receivePcHotspots,
                    isJoiningPcHotspot = receiveJoiningPcHotspot,
                    pcBridgeStatus = receivePcBridgeStatus,
                    onJoinPcHotspot = if (transferRuntime != null) { ssid ->
                        transferRuntime.joinPcHotspot(ssid) {
                            dev.glide.app.service.TransferService.startLanReceiver(
                                context = context,
                                localDeviceName = receiveSettings.deviceName,
                                idleAutoStart = true
                            )
                        }
                    } else null,
                    onStopReceiving = {
                        viewModel.stopAdvertising()
                        if (transferRuntime != null) {
                            dev.glide.app.service.TransferService.stopService(context)
                        }
                        qrViewModel.stopReceiving()
                        showQrSheet = false
                        if (backStack.size > 1) {
                            backStack.removeAt(backStack.lastIndex)
                        }
                    },
                    onRestartReceiving = startAdvertisingAtPointOfUse,
                    onResolveBlocker = { reason ->
                        setup.openSettings(ConnectionKind.Nearby, reason, viewModel::setBlocked, startAdvertising)
                    },
                    onShowQrCode = startLanReceiverAtPointOfUse,
                    onStartHotspot = if (transferRuntime == null) null else {
                        {
                            if (!startingHotspot) {
                                setup.start(ConnectionKind.Hotspot, onBlocked = {
                                    showManualHotspotFallback = true
                                }, onReady = startHotspot)
                            }
                        }
                    },
                    hotspotStatus = hotspotStatus,
                    showManualHotspotFallback = showManualHotspotFallback,
                    onDismissManualHotspotFallback = { showManualHotspotFallback = false },
                    isHotspotActive = isReceiveHotspotActive,
                    onUseHotspotInstead = {
                        if (!startingHotspot) {
                            showManualHotspotFallback = true
                        }
                    },
                    nearbyHotspotSenders = discoveredBleHosts,
                    isConnectingHotspotSender = isFetchingBleSender,
                    hotspotJoinNotice = bleJoinNotice,
                    onSelectHotspotSender = if (transferRuntime == null) null else {
                        { selected ->
                            if (!isFetchingBleSender) {
                                isFetchingBleSender = true
                                bleJoinNotice = null
                                hotspotScope.launch {
                                    try {
                                        val rawUri = transferRuntime.fetchHotspotInvitationViaBle(selected.address)
                                        if (rawUri == null) {
                                            bleJoinNotice = "Could not connect to ${selected.senderName}. Keep both phones close or scan their QR code."
                                        } else if (rawUri.startsWith(dev.glide.core.pairing.HotspotInvitationCodec.PREFIX)) {
                                            val decoded = runCatching {
                                                dev.glide.core.pairing.HotspotInvitationCodec.decode(
                                                    rawUri,
                                                    clockSkewGraceSeconds = 300L
                                                )
                                            }.getOrNull()
                                            if (decoded != null) {
                                                viewModel.stopAdvertising()
                                                pendingBleHotspot = decoded
                                            } else {
                                                bleJoinNotice = "This hotspot invite expired. Ask the sender to refresh."
                                            }
                                        } else {
                                            val lanInvite = runCatching {
                                                dev.glide.core.pairing.InvitationCodec.decode(rawUri)
                                            }.getOrNull()
                                            if (lanInvite != null) {
                                                transferRuntime.stopHotspotBleScan()
                                                viewModel.stopAdvertising()
                                                transferRuntime.prepareForNewTransfer(
                                                    dev.glide.app.ui.pairing.PairingUiState.Connecting(
                                                        peerId = dev.glide.core.domain.PeerId("lan-${lanInvite.invitationId}"),
                                                        peerName = lanInvite.name,
                                                        deviceType = dev.glide.app.ui.discovery.DeviceType.fromDeviceName(lanInvite.name)
                                                    )
                                                )
                                                dev.glide.app.service.TransferService.startLanReceiverPairing(
                                                    context = context,
                                                    invitation = lanInvite,
                                                    localDeviceName = receiveSettings.deviceName
                                                )
                                                backStack.add(
                                                    GlideRoute.Transfer(sessionId = "receive-lan-${lanInvite.invitationId}")
                                                )
                                            } else {
                                                bleJoinNotice = "Unrecognized hotspot invitation from ${selected.senderName}."
                                            }
                                        }
                                    } finally {
                                        isFetchingBleSender = false
                                    }
                                }
                            }
                        }
                    },
                    onScanPcQr = {
                        viewModel.stopAdvertising()
                        backStack.add(
                            GlideRoute.QrScanner(
                                purpose = QrScanPurpose.RECEIVE_FROM_SENDER
                            )
                        )
                    }
                )

                pendingBleHotspot?.let { bleHotspot ->
                    dev.glide.app.ui.pairing.HotspotJoinDialog(
                        invitation = bleHotspot,
                        onReady = {
                            transferRuntime?.stopHotspotBleScan()
                            viewModel.stopAdvertising()
                            val transferInvite = bleHotspot.transferPairing
                            if (transferInvite != null) {
                                val enriched = transferInvite.copy(
                                    endpoints = dev.glide.transport.lan.network.AndroidHotspotConnections
                                        .enrichEndpointsWithActiveGateway(transferInvite.endpoints)
                                )
                                transferRuntime?.prepareForNewTransfer(
                                    dev.glide.app.ui.pairing.PairingUiState.Connecting(
                                        peerId = dev.glide.core.domain.PeerId("lan-${enriched.invitationId}"),
                                        peerName = enriched.name,
                                        deviceType = dev.glide.app.ui.discovery.DeviceType.fromDeviceName(enriched.name)
                                    )
                                )
                                dev.glide.app.service.TransferService.startLanReceiverPairing(
                                    context = context,
                                    invitation = enriched,
                                    localDeviceName = receiveSettings.deviceName
                                )
                                backStack.add(
                                    GlideRoute.Transfer(sessionId = "receive-lan-${enriched.invitationId}")
                                )
                            } else {
                                dev.glide.app.service.TransferService.startHotspotShareKeepAlive(
                                    context = context,
                                    ssid = bleHotspot.ssid,
                                    startIdleReceiver = true
                                )
                            }
                            pendingBleHotspot = null
                        },
                        onDismiss = {
                            pendingBleHotspot = null
                            dev.glide.transport.lan.network.AndroidHotspotConnections.closeUnclaimed()
                            transferRuntime?.startHotspotBleScan()
                        }
                    )
                }

                if (showQrSheet) {
                    dev.glide.app.ui.pairing.QrInvitationSheet(
                        uiState = qrState,
                        onRefresh = startLanReceiverAtPointOfUse,
                        onDismiss = {
                            qrViewModel.stopReceiving()
                            showQrSheet = false
                            if (dev.glide.transport.lan.network.AndroidHotspotConnections.host != null) {
                                dev.glide.app.service.TransferService.stopLanReceiver(context)
                            }
                            dev.glide.transport.lan.network.AndroidHotspotConnections.closeUnclaimed()
                            startAdvertising()
                        }
                    )
                }
            }
            entry<GlideRoute.Transfer> { route ->
                val viewModel = if (transferRuntime != null) {
                    val runtimeFactory = androidx.compose.runtime.remember(transferRuntime) {
                        object : androidx.lifecycle.ViewModelProvider.Factory {
                            @Suppress("UNCHECKED_CAST")
                            override fun <T : androidx.lifecycle.ViewModel> create(modelClass: Class<T>): T {
                                return dev.glide.app.ui.transfer.TransferViewModel(transferRuntime) as T
                            }
                        }
                    }
                    androidx.lifecycle.viewmodel.compose.viewModel<dev.glide.app.ui.transfer.TransferViewModel>(
                        factory = runtimeFactory
                    )
                } else {
                    androidx.lifecycle.viewmodel.compose.viewModel<dev.glide.app.ui.transfer.TransferViewModel>()
                }
                androidx.compose.runtime.LaunchedEffect(initialUiState) {
                    if (initialUiState != null &&
                        viewModel.uiState.value is dev.glide.app.ui.transfer.TransferUiState.Idle
                    ) {
                        viewModel.setUiStateForTesting(initialUiState)
                    }
                }
                androidx.compose.runtime.LaunchedEffect(initialAutoSaveStatus) {
                    if (initialAutoSaveStatus != null &&
                        viewModel.exportStatus.value is dev.glide.app.ui.transfer.ExportUiStatus.Idle
                    ) {
                        transferRuntime?.setAutoSaveStatusForTesting(initialAutoSaveStatus)
                    }
                }
                androidx.compose.runtime.LaunchedEffect(initialPairingState) {
                    if (initialPairingState != null) {
                        viewModel.setPairingStateForTesting(initialPairingState)
                    }
                }
                val uiState by viewModel.uiState.collectAsStateWithLifecycle()
                val pairingState by viewModel.pairingState.collectAsStateWithLifecycle()
                val trustState by viewModel.trustState.collectAsStateWithLifecycle()
                val openFileFeedback by viewModel.openFileFeedback.collectAsStateWithLifecycle()
                val exportStatus by viewModel.exportStatus.collectAsStateWithLifecycle()
                val context = androidx.compose.ui.platform.LocalContext.current
                val transferSettingsStore = androidx.compose.runtime.remember(customSettingsStore, context) {
                    customSettingsStore ?: dev.glide.app.di.DatabaseModule.provideSettingsStore(context)
                }
                val transferSettings by transferSettingsStore.settingsFlow
                    .collectAsStateWithLifecycle(initialValue = dev.glide.core.ports.GlideSettings())

                TransferScreen(
                    route = route,
                    uiState = uiState,
                    pairingState = pairingState,
                    trustState = trustState,
                    openFileFeedback = openFileFeedback,
                    exportStatus = exportStatus,
                    onAcceptConsent = { viewModel.acceptConsent() },
                    onRejectConsent = { viewModel.rejectConsent() },
                    onPauseTransfer = { viewModel.pauseTransfer() },
                    onResumeTransfer = {
                        val paused = uiState as? dev.glide.app.ui.transfer.TransferUiState.Paused
                        if (paused != null) {
                            dev.glide.app.service.TransferService.startRetainedResume(
                                context,
                                paused.resumableSessionId,
                                transferSettings.deviceName
                            )
                        } else {
                            viewModel.resumeTransfer()
                        }
                    },
                    onCancelTransfer = { viewModel.cancelTransfer() },
                    onConfirmMatch = { peerId -> viewModel.confirmPairing(peerId) },
                    onRejectMatch = { peerId -> viewModel.rejectPairing(peerId) },
                    onScanNewCode = {
                        if (route.pairedPeerFingerprintHex != null) {
                            if (backStack.size > 1) backStack.removeAt(backStack.lastIndex)
                        } else {
                            restartQrScanAfterPairingFailure(backStack, route)
                        }
                    },
                    onSendViaHotspot = if (route.pairedPeerFingerprintHex != null && route.batchId != null) {
                        {
                            backStack.removeAt(backStack.lastIndex)
                            backStack.add(GlideRoute.Discovery(batchId = route.batchId))
                        }
                    } else null,
                    onApproveTrust = { viewModel.approvePendingTrust() },
                    onRejectTrust = { viewModel.rejectPendingTrust() },
                    onOpenFile = { viewModel.openReceivedFile(context) },
                    onExportFile = { viewModel.exportReceivedFile(context) },
                    onShareFile = { viewModel.shareAllVerifiedItems(context) },
                    onOpenItem = { item -> viewModel.openVerifiedItem(context, item) },
                    onShareItem = { item -> viewModel.shareVerifiedItem(context, item) },
                    onExportItem = { item -> viewModel.exportVerifiedItem(context, item) },
                    onExportAll = { viewModel.exportAllVerifiedItems(context) },
                    onShareAll = { viewModel.shareAllVerifiedItems(context) },
                    onOpenFolder = { rel -> viewModel.openInFileManager(context, rel) },
                    onSendMoreFiles = {
                        route.batchId?.let { dev.glide.app.ui.selection.SelectedTransferStore.clear(dev.glide.core.domain.BatchId(it)) }
                        dev.glide.app.ui.selection.SelectedTransferStore.clear()
                        val pairedFp = route.pairedPeerFingerprintHex
                        while (backStack.size > 1) {
                            backStack.removeAt(backStack.lastIndex)
                        }
                        backStack.add(GlideRoute.Selection(pairedPeerFingerprintHex = pairedFp))
                    },
                    onRetryTransfer = {
                        val remainingUris = viewModel.getUnfinishedSourceUris()
                        if (remainingUris.isNotEmpty()) {
                            backStack.add(
                                GlideRoute.Selection(
                                    initialUris = remainingUris,
                                    pairedPeerFingerprintHex = route.pairedPeerFingerprintHex
                                )
                            )
                        } else {
                            if (backStack.size > 1) {
                                backStack.removeAt(backStack.lastIndex)
                            }
                        }
                    },
                    onBack = {
                        val currentTransfer = uiState
                        if (currentTransfer is dev.glide.app.ui.transfer.TransferUiState.Completed ||
                            currentTransfer is dev.glide.app.ui.transfer.TransferUiState.Cancelled
                        ) {
                            route.batchId?.let { dev.glide.app.ui.selection.SelectedTransferStore.clear(dev.glide.core.domain.BatchId(it)) }
                            if (currentTransfer is dev.glide.app.ui.transfer.TransferUiState.Completed &&
                                currentTransfer.role == dev.glide.core.domain.DeviceRole.Sender
                            ) {
                                dev.glide.app.ui.selection.SelectedTransferStore.clear()
                            }
                            while (backStack.size > 1) {
                                backStack.removeAt(backStack.lastIndex)
                            }
                        } else if (backStack.size > 1) {
                            backStack.removeAt(backStack.lastIndex)
                        }
                    }
                )
            }
            entry<GlideRoute.History> { route ->
                val context = androidx.compose.ui.platform.LocalContext.current
                val historyStore = androidx.compose.runtime.remember(customHistoryStore, context) {
                    customHistoryStore ?: run {
                        val database = dev.glide.app.di.DatabaseModule.provideGlideDatabase(context)
                        dev.glide.data.store.RoomHistoryStore(
                            sessionDao = database.sessionDao(),
                            itemDao = database.itemDao(),
                            receivedFileDao = database.receivedFileDao()
                        )
                    }
                }
                val factory = androidx.compose.runtime.remember(historyStore) {
                    dev.glide.app.ui.history.HistoryViewModel.provideFactory(historyStore)
                }
                val viewModel: dev.glide.app.ui.history.HistoryViewModel = androidx.lifecycle.viewmodel.compose.viewModel(factory = factory)
                androidx.compose.runtime.LaunchedEffect(initialHistoryState) {
                    if (initialHistoryState != null) {
                        viewModel.setUiStateForTesting(initialHistoryState)
                    }
                }

                val historySettingsStore = androidx.compose.runtime.remember(customSettingsStore, context) {
                    customSettingsStore ?: dev.glide.app.di.DatabaseModule.provideSettingsStore(context)
                }
                val historySettings by historySettingsStore.settingsFlow
                    .collectAsStateWithLifecycle(initialValue = dev.glide.core.ports.GlideSettings())
                dev.glide.app.ui.history.HistoryScreen(
                    viewModel = viewModel,
                    initialSessionId = route.initialSessionId,
                    resumePanel = {
                        if (transferRuntime != null)
                            dev.glide.app.ui.history.RetainedTransfersPanel(transferRuntime) { original ->
                                dev.glide.app.service.TransferService.startRetainedResume(
                                    context,
                                    original,
                                    historySettings.deviceName
                                )
                                backStack.add(GlideRoute.Transfer(resumingBatch = true))
                            }
                    },
                    onBack = {
                        if (backStack.size > 1) {
                            backStack.removeAt(backStack.lastIndex)
                        }
                    }
                )
            }
            entry<GlideRoute.Settings> {
                val context = androidx.compose.ui.platform.LocalContext.current
                val settingsStore = androidx.compose.runtime.remember(customSettingsStore, context) {
                    customSettingsStore ?: dev.glide.app.di.DatabaseModule.provideSettingsStore(context)
                }
                val fileManager = androidx.compose.runtime.remember(customFileManager, context) {
                    customFileManager ?: run {
                        val db = dev.glide.app.di.DatabaseModule.provideGlideDatabase(context)
                        dev.glide.app.di.DatabaseModule.providePrivateFileManager(
                            context = context,
                            receivedFileDao = db.receivedFileDao(),
                            receiveJournalDao = db.receiveJournalDao(),
                            sessionDao = db.sessionDao()
                        )
                    }
                }
                val trustedPeerDao = androidx.compose.runtime.remember(
                    customTrustedPeerDao,
                    context,
                    transferRuntime
                ) {
                    customTrustedPeerDao ?: if (transferRuntime == null) {
                        val db = dev.glide.app.di.DatabaseModule.provideGlideDatabase(context)
                        db.trustedPeerDao()
                    } else {
                        null
                    }
                }
                val (appVersionName, appBuildNumber) = androidx.compose.runtime.remember(context) {
                    try {
                        val pInfo = if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.TIRAMISU) {
                            context.packageManager.getPackageInfo(
                                context.packageName,
                                android.content.pm.PackageManager.PackageInfoFlags.of(0)
                            )
                        } else {
                            @Suppress("DEPRECATION")
                            context.packageManager.getPackageInfo(context.packageName, 0)
                        }
                        val vName = pInfo.versionName ?: "1.1.0"
                        val vCode = androidx.core.content.pm.PackageInfoCompat.getLongVersionCode(pInfo).toString()
                        vName to vCode
                    } catch (e: Exception) {
                        "1.1.0" to "13"
                    }
                }
                val factory = androidx.compose.runtime.remember(
                    settingsStore,
                    fileManager,
                    trustedPeerDao,
                    transferRuntime,
                    appVersionName,
                    appBuildNumber,
                    context
                ) {
                    dev.glide.app.ui.settings.SettingsViewModel.provideFactory(
                        settingsStore = settingsStore,
                        fileManager = fileManager,
                        trustedPeerDao = trustedPeerDao,
                        transferRuntime = transferRuntime,
                        appVersionName = appVersionName,
                        appBuildNumber = appBuildNumber,
                        diagnosticsProvider = { dev.glide.app.connectivity.readNearbyDiagnostics(context) }
                    )
                }
                val viewModel: dev.glide.app.ui.settings.SettingsViewModel = androidx.lifecycle.viewmodel.compose.viewModel(factory = factory)
                androidx.compose.runtime.LaunchedEffect(initialSettingsState) {
                    if (initialSettingsState != null) {
                        viewModel.setUiStateForTesting(initialSettingsState)
                    }
                }

                dev.glide.app.ui.settings.SettingsScreen(
                    viewModel = viewModel,
                    onPairDevice = {
                        backStack.add(GlideRoute.PairDevice)
                    },
                    onBack = {
                        if (backStack.size > 1) {
                            backStack.removeAt(backStack.lastIndex)
                        }
                    }
                )
            }
            entry<GlideRoute.PairDevice> {
                val context = androidx.compose.ui.platform.LocalContext.current
                val setup = rememberConnectionSetup()
                val pairSettingsStore = androidx.compose.runtime.remember(customSettingsStore, context) {
                    customSettingsStore ?: dev.glide.app.di.DatabaseModule.provideSettingsStore(context)
                }
                val pairSettings by pairSettingsStore.settingsFlow
                    .collectAsStateWithLifecycle(initialValue = dev.glide.core.ports.GlideSettings())
                var hasLocalNetworkPermission by androidx.compose.runtime.remember(context) {
                    androidx.compose.runtime.mutableStateOf(
                        dev.glide.app.connectivity.requiredPermissions(
                            dev.glide.app.connectivity.ConnectionKind.Lan
                        ).all { perm ->
                            dev.glide.app.permission.PermissionPolicy.isPermissionSatisfied(context, perm)
                        }
                    )
                }
                androidx.compose.runtime.LaunchedEffect(setup.pending, setup.blocker) {
                    hasLocalNetworkPermission = dev.glide.app.connectivity.requiredPermissions(
                        dev.glide.app.connectivity.ConnectionKind.Lan
                    ).all { perm ->
                        dev.glide.app.permission.PermissionPolicy.isPermissionSatisfied(context, perm)
                    }
                }
                val pairOnlyState = if (transferRuntime != null) {
                    val s by transferRuntime.pairOnlyState.collectAsStateWithLifecycle()
                    s
                } else {
                    dev.glide.app.lan.LanPairOnlyState.Idle
                }
                val pairReadyPeers = if (transferRuntime != null) {
                    val p by transferRuntime.pairReadyPeers.collectAsStateWithLifecycle()
                    p
                } else {
                    emptyList()
                }
                val pairPcHotspots = if (transferRuntime != null) {
                    val list by transferRuntime.discoveredPcHotspots.collectAsStateWithLifecycle()
                    list
                } else {
                    emptyList()
                }
                val pairActivePcBridgeSsid = if (transferRuntime != null) {
                    val s by transferRuntime.activePcBridgeSsid.collectAsStateWithLifecycle()
                    s
                } else null
                val pairPcBridgeStatus = if (transferRuntime != null) {
                    val s by transferRuntime.pcBridgeStatus.collectAsStateWithLifecycle()
                    s
                } else null
                val pairJoiningPcHotspot = if (transferRuntime != null) {
                    val flag by transferRuntime.isJoiningPcHotspot.collectAsStateWithLifecycle()
                    flag
                } else false
                var isPersonalHotspotActive by androidx.compose.runtime.remember {
                    androidx.compose.runtime.mutableStateOf(false)
                }
                androidx.compose.runtime.LaunchedEffect(context) {
                    isPersonalHotspotActive = dev.glide.app.connectivity.isPhoneHotspotActive(context)
                }
                val pairWifiSnapshot = if (transferRuntime != null) {
                    val snap by transferRuntime.localWifiSnapshot.collectAsStateWithLifecycle()
                    snap
                } else null
                androidx.compose.runtime.LaunchedEffect(transferRuntime) {
                    transferRuntime?.refreshLocalWifiSnapshot()
                }
                ConnectionSetupRecovery(setup)
                dev.glide.app.ui.pairing.PairDeviceScreen(
                    pairOnlyState = pairOnlyState,
                    pairReadyPeers = pairReadyPeers,
                    needsLocalNetworkPermission = !hasLocalNetworkPermission,
                    pcHotspots = pairPcHotspots,
                    activePcBridgeSsid = pairActivePcBridgeSsid,
                    pcBridgeStatus = pairPcBridgeStatus,
                    isJoiningPcHotspot = pairJoiningPcHotspot,
                    isPersonalHotspotActive = isPersonalHotspotActive,
                    wifiSnapshot = pairWifiSnapshot,
                    onScanPcHotspots = {
                        setup.start(dev.glide.app.connectivity.ConnectionKind.Hotspot) {
                            hasLocalNetworkPermission = true
                            transferRuntime?.scanNearbyPcHotspots()
                        }
                    },
                    onJoinPcHotspot = { ssid -> transferRuntime?.joinPcHotspot(ssid) },
                    onDisconnectPcHotspot = { transferRuntime?.disconnectPcHotspot() },
                    onOpenWifiSettings = {
                        runCatching {
                            context.startActivity(
                                android.content.Intent(android.provider.Settings.ACTION_WIFI_SETTINGS)
                                    .addFlags(android.content.Intent.FLAG_ACTIVITY_NEW_TASK)
                            )
                        }
                    },
                    onRequestLocalNetworkPermission = {
                        setup.start(dev.glide.app.connectivity.ConnectionKind.Lan) {
                            hasLocalNetworkPermission = true
                            transferRuntime?.startPairOnlyDiscovery()
                        }
                    },
                    onStartDiscovery = {
                        if (hasLocalNetworkPermission) {
                            transferRuntime?.startPairOnlyDiscovery()
                        }
                    },
                    onStopDiscovery = { transferRuntime?.stopPairOnlyDiscovery() },
                    onStartReadyWindow = { useOfflineHotspot ->
                        val kind = if (useOfflineHotspot) {
                            dev.glide.app.connectivity.ConnectionKind.Hotspot
                        } else {
                            dev.glide.app.connectivity.ConnectionKind.Lan
                        }
                        setup.start(kind) {
                            hasLocalNetworkPermission = true
                            transferRuntime?.startPairOnlyDiscovery()
                            transferRuntime?.startPairReadyWindow(
                                localDeviceName = pairSettings.deviceName,
                                useOfflineHotspot = useOfflineHotspot
                            )
                        }
                    },
                    onStopReadyWindow = { transferRuntime?.stopPairReadyWindow() },
                    onPairWithPin = { host, port, presenceId, pin ->
                        setup.start(dev.glide.app.connectivity.ConnectionKind.Lan) {
                            hasLocalNetworkPermission = true
                            transferRuntime?.pairWithPeerByPin(
                                host = host,
                                port = port,
                                expectedPresenceId = presenceId,
                                sixDigitPin = pin,
                                localDeviceName = pairSettings.deviceName
                            )
                        }
                    },
                    onApprovePairing = { transferRuntime?.approvePairOnly() },
                    onDeclinePairing = { transferRuntime?.declinePairOnly() },
                    onResetState = { transferRuntime?.resetPairOnlyState() },
                    onOpenQrScanner = {
                        backStack.add(GlideRoute.QrScanner(purpose = QrScanPurpose.UNIVERSAL))
                    },
                    onPairingComplete = {
                        while (backStack.size > 1) {
                            backStack.removeAt(backStack.lastIndex)
                        }
                    },
                    onBack = {
                        if (backStack.size > 1) {
                            backStack.removeAt(backStack.lastIndex)
                        }
                    }
                )
            }
            entry<GlideRoute.QrScanner> { route ->
                val viewModel = androidx.lifecycle.viewmodel.compose.viewModel<dev.glide.app.ui.pairing.QrPairingViewModel>()
                val scannerState by viewModel.scannerState.collectAsStateWithLifecycle()
                val context = androidx.compose.ui.platform.LocalContext.current
                val qrSettingsStore = androidx.compose.runtime.remember(customSettingsStore, context) {
                    customSettingsStore ?: dev.glide.app.di.DatabaseModule.provideSettingsStore(context)
                }
                val qrSettings by qrSettingsStore.settingsFlow
                    .collectAsStateWithLifecycle(initialValue = dev.glide.core.ports.GlideSettings())
                val pairOnlyViewModel = if (persistentTrustManager != null) {
                    val factory = androidx.compose.runtime.remember(context, persistentTrustManager, qrSettingsStore) {
                        dev.glide.app.ui.pairing.PairOnlyViewModel.factory(context, persistentTrustManager, qrSettingsStore)
                    }
                    androidx.lifecycle.viewmodel.compose.viewModel<dev.glide.app.ui.pairing.PairOnlyViewModel>(factory = factory)
                } else null
                val pairOnlyState = pairOnlyViewModel?.state?.collectAsStateWithLifecycle()?.value
                    ?: dev.glide.app.ui.pairing.PairOnlyUiState.Idle
                val setup = rememberConnectionSetup()
                ConnectionSetupRecovery(setup) {
                    dev.glide.transport.lan.network.AndroidHotspotConnections.closeUnclaimed()
                    viewModel.retryScan()
                }
                val startLanSender: (dev.glide.core.pairing.LanInvitation) -> Unit = { invitation ->
                    if (transferRuntime != null) {
                        transferRuntime.prepareForNewTransfer(
                            dev.glide.app.ui.pairing.PairingUiState.Connecting(
                                peerId = dev.glide.core.domain.PeerId("lan-${invitation.invitationId}"),
                                peerName = invitation.name,
                                deviceType = dev.glide.app.ui.discovery.DeviceType.fromDeviceName(invitation.name)
                            )
                        )
                        dev.glide.app.service.TransferService.startLanSenderPairing(
                            context = context,
                            invitation = invitation,
                            selectionId = route.batchId?.let { dev.glide.core.domain.BatchId(it) },
                            localDeviceName = qrSettings.deviceName
                        )
                        backStack.add(
                            GlideRoute.Transfer(
                                sessionId = "send-lan-${invitation.invitationId}",
                                batchId = route.batchId
                            )
                        )
                    } else {
                        viewModel.onConnectionBlocked("Glide could not start pairing. Return home and try again.")
                    }
                }
                val startLanReceiver: (dev.glide.core.pairing.LanInvitation) -> Unit = { invitation ->
                    if (transferRuntime != null) {
                        transferRuntime.prepareForNewTransfer(
                            dev.glide.app.ui.pairing.PairingUiState.Connecting(
                                peerId = dev.glide.core.domain.PeerId("lan-${invitation.invitationId}"),
                                peerName = invitation.name,
                                deviceType = dev.glide.app.ui.discovery.DeviceType.fromDeviceName(invitation.name)
                            )
                        )
                        dev.glide.app.service.TransferService.startLanReceiverPairing(
                            context = context,
                            invitation = invitation,
                            localDeviceName = qrSettings.deviceName
                        )
                        backStack.add(
                            GlideRoute.Transfer(
                                sessionId = "receive-lan-${invitation.invitationId}"
                            )
                        )
                    } else {
                        viewModel.onConnectionBlocked("Glide could not start receiving. Return home and try again.")
                    }
                }
                androidx.compose.runtime.LaunchedEffect(viewModel, route.scanAttemptId, route.purpose) {
                    viewModel.startScanning(pairOnly = route.purpose == QrScanPurpose.PAIR_ONLY)
                }

                androidx.compose.runtime.LaunchedEffect(viewModel, route.batchId, route.purpose, pairOnlyViewModel) {
                    viewModel.events.collect { event ->
                        when (event) {
                            is dev.glide.app.ui.pairing.QrPairingEvent.PairOnlyConfirmed -> {
                                if (pairOnlyViewModel == null) {
                                    viewModel.onScanBlocked("Pairing is unavailable. Restart Glide and try again.")
                                } else {
                                    setup.start(ConnectionKind.Lan) { pairOnlyViewModel.start(event.invitation) }
                                }
                            }
                            is dev.glide.app.ui.pairing.QrPairingEvent.ConnectConfirmed -> {
                                val resolvedBatchId = route.batchId
                                    ?: dev.glide.app.ui.selection.SelectedTransferStore.getActive()?.batch?.id?.value
                                if (route.purpose == QrScanPurpose.UNIVERSAL && resolvedBatchId == null) {
                                    backStack.add(
                                        GlideRoute.Selection(
                                            pendingLanInvitation = dev.glide.core.pairing.InvitationCodec.encode(event.invitation)
                                        )
                                    )
                                } else {
                                    setup.start(ConnectionKind.Lan) {
                                        if (route.purpose == QrScanPurpose.RECEIVE_FROM_SENDER) {
                                            startLanReceiver(event.invitation)
                                        } else {
                                            startLanSender(event.invitation)
                                        }
                                    }
                                }
                            }
                            else -> {}
                        }
                    }
                }

                var hotspotInvitationUri by androidx.compose.runtime.saveable.rememberSaveable {
                    androidx.compose.runtime.mutableStateOf<String?>(null)
                }
                val hotspotInvitation = androidx.compose.runtime.remember(hotspotInvitationUri) {
                    hotspotInvitationUri?.let {
                        runCatching {
                            dev.glide.core.pairing.HotspotInvitationCodec.decode(
                                it,
                                clockSkewGraceSeconds = 300L
                            )
                        }.getOrNull()
                    }
                }
                val handleInvitationText: (String) -> Unit = { rawText ->
                    val value = rawText.trim()
                    if (value.startsWith(dev.glide.core.pairing.HotspotInvitationCodec.PREFIX)) {
                        if (hotspotInvitation == null) {
                            val decoded = runCatching {
                                dev.glide.core.pairing.HotspotInvitationCodec.decode(
                                    value,
                                    clockSkewGraceSeconds = 300L
                                )
                            }.getOrNull()
                            if (decoded == null) {
                                viewModel.onScanBlocked("This Hotspot Share code is invalid or has expired.")
                            } else {
                                hotspotInvitationUri = value
                            }
                        }
                    } else viewModel.onQrCodeScanned(rawText)
                }
                hotspotInvitation?.let { hotspot ->
                    dev.glide.app.ui.pairing.HotspotJoinDialog(
                        invitation = hotspot,
                        onReady = {
                            hotspotInvitationUri = null
                            viewModel.stopScanning()
                            val resolvedBatchId = route.batchId
                                ?: dev.glide.app.ui.selection.SelectedTransferStore.getActive()?.batch?.id?.value
                            val pairOnlyV2 = hotspot.pairOnlyPairing
                            if (hotspot.isPairOnly && pairOnlyV2 != null) {
                                val enrichedV2 = pairOnlyV2.copy(
                                    endpoints = dev.glide.transport.lan.network.AndroidHotspotConnections
                                        .enrichEndpointsWithActiveGateway(pairOnlyV2.endpoints)
                                )
                                if (pairOnlyViewModel == null) {
                                    viewModel.onScanBlocked("Pairing is unavailable. Restart Glide and try again.")
                                } else {
                                    pairOnlyViewModel.start(enrichedV2)
                                }
                            } else {
                                val rawTransfer = hotspot.pairing
                                val enrichedTransfer = rawTransfer.copy(
                                    endpoints = dev.glide.transport.lan.network.AndroidHotspotConnections
                                        .enrichEndpointsWithActiveGateway(rawTransfer.endpoints)
                                )
                                if (hotspot.hostRole == dev.glide.core.pairing.HotspotInvitationCodec.ROLE_SENDER) {
                                    startLanReceiver(enrichedTransfer)
                                } else if (resolvedBatchId != null) {
                                    startLanSender(enrichedTransfer)
                                } else {
                                    backStack.add(
                                        GlideRoute.Selection(
                                            pendingLanInvitation = dev.glide.core.pairing.InvitationCodec.encode(enrichedTransfer)
                                        )
                                    )
                                }
                            }
                        },
                        onDismiss = {
                            hotspotInvitationUri = null
                            dev.glide.transport.lan.network.AndroidHotspotConnections.closeUnclaimed()
                            viewModel.retryScan()
                        }
                    )
                }

                dev.glide.app.ui.pairing.QrScannerScreen(
                    uiState = scannerState,
                    onCameraUnavailable = viewModel::onCameraUnavailable,
                    onQrScanned = handleInvitationText,
                    onInvitationPasted = { rawText ->
                        if (rawText.trim().startsWith(dev.glide.core.pairing.HotspotInvitationCodec.PREFIX)) {
                            handleInvitationText(rawText)
                        } else viewModel.onInvitationPasted(rawText)
                    },
                    onConfirmConnection = {
                        viewModel.confirmConnection()
                    },
                    onCancelConfirmation = {
                        dev.glide.transport.lan.network.AndroidHotspotConnections.closeUnclaimed()
                        viewModel.cancelConfirmation()
                    },
                    onRetryScan = {
                        dev.glide.transport.lan.network.AndroidHotspotConnections.closeUnclaimed()
                        viewModel.retryScan()
                    },
                    onClose = {
                        dev.glide.transport.lan.network.AndroidHotspotConnections.closeUnclaimed()
                        viewModel.stopScanning()
                        if (backStack.size > 1) {
                            backStack.removeAt(backStack.lastIndex)
                        }
                    },
                    scanPurposeLabel = when (route.purpose) {
                        QrScanPurpose.RECEIVE_FROM_SENDER -> "Scan sender QR to receive"
                        QrScanPurpose.PAIR_ONLY -> "Scan pair-only QR"
                        QrScanPurpose.UNIVERSAL -> "Scan Glide QR code"
                        else -> "Scan receiving device QR"
                    }
                )
                when (val state = pairOnlyState) {
                    is dev.glide.app.ui.pairing.PairOnlyUiState.Approval ->
                        androidx.compose.material3.AlertDialog(
                            onDismissRequest = { pairOnlyViewModel?.decline() },
                            title = { androidx.compose.material3.Text("Pair with ${state.peerName}?") },
                            text = { androidx.compose.material3.Text("Save this verified device for future sends?") },
                            confirmButton = { androidx.compose.material3.Button(onClick = { pairOnlyViewModel?.approve() }) { androidx.compose.material3.Text("Approve") } },
                            dismissButton = { androidx.compose.material3.TextButton(onClick = { pairOnlyViewModel?.decline() }) { androidx.compose.material3.Text("Decline") } }
                        )
                    is dev.glide.app.ui.pairing.PairOnlyUiState.Complete -> {
                        androidx.compose.runtime.LaunchedEffect(state.peerFingerprintHex) {
                            transferRuntime?.refreshPersistentTrustState()
                            val activeSsid = dev.glide.transport.lan.network.AndroidHotspotConnections
                                .activePersistentBridgeSsid.value
                            val resolvedBatchId = route.batchId
                                ?: dev.glide.app.ui.selection.SelectedTransferStore.getActive()?.batch?.id?.value
                            if (resolvedBatchId != null && !state.peerFingerprintHex.isNullOrBlank() && transferRuntime != null) {
                                pairOnlyViewModel?.dismiss()
                                transferRuntime.prepareForNewTransfer(
                                    dev.glide.app.ui.pairing.PairingUiState.Connecting(
                                        peerId = dev.glide.core.domain.PeerId("saved-${state.peerFingerprintHex.take(16)}"),
                                        peerName = state.peerName,
                                        deviceType = dev.glide.app.ui.discovery.DeviceType.fromDeviceName(state.peerName)
                                    )
                                )
                                dev.glide.app.service.TransferService.startTrustedSender(
                                    context = context,
                                    selectionId = dev.glide.core.domain.BatchId(resolvedBatchId),
                                    peerFingerprintHex = state.peerFingerprintHex,
                                    localDeviceName = qrSettings.deviceName
                                )
                                if (backStack.size > 1) backStack.removeAt(backStack.lastIndex)
                                backStack.add(
                                    GlideRoute.Transfer(
                                        sessionId = "send-trusted-${state.peerFingerprintHex.take(12)}",
                                        batchId = resolvedBatchId,
                                        pairedPeerFingerprintHex = state.peerFingerprintHex
                                    )
                                )
                            } else if (!activeSsid.isNullOrBlank()) {
                                dev.glide.app.service.TransferService.startHotspotShareKeepAlive(
                                    context = context,
                                    ssid = activeSsid,
                                    startIdleReceiver = true
                                )
                            }
                        }
                        androidx.compose.material3.AlertDialog(
                            onDismissRequest = { pairOnlyViewModel?.dismiss() },
                            title = { androidx.compose.material3.Text("Connected & paired with ${state.peerName}") },
                            text = {
                                androidx.compose.material3.Text(
                                    if (!dev.glide.transport.lan.network.AndroidHotspotConnections.activePersistentBridgeSsid.value.isNullOrBlank()) {
                                        "Hotspot Share is connected — you can now send and receive files directly at full speed."
                                    } else {
                                        "${state.peerName} is saved for instant sending and receiving."
                                    }
                                )
                            },
                            confirmButton = { androidx.compose.material3.Button(onClick = {
                                pairOnlyViewModel?.dismiss()
                                if (backStack.size > 1) backStack.removeAt(backStack.lastIndex)
                            }) { androidx.compose.material3.Text("Done") } }
                        )
                    }
                    is dev.glide.app.ui.pairing.PairOnlyUiState.Failure ->
                        androidx.compose.material3.AlertDialog(
                            onDismissRequest = { pairOnlyViewModel?.dismiss(); viewModel.retryScan() },
                            title = { androidx.compose.material3.Text("Pairing failed") },
                            text = { androidx.compose.material3.Text(state.message) },
                            confirmButton = { androidx.compose.material3.Button(onClick = {
                                pairOnlyViewModel?.dismiss()
                                viewModel.retryScan()
                            }) { androidx.compose.material3.Text("Try again") } }
                        )
                    else -> Unit
                }
            }
        }
    )
    } // end GlideAdaptiveScaffold content
}
