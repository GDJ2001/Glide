package dev.glide.app.service

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.net.wifi.WifiManager
import android.os.Build
import android.os.IBinder
import android.os.PowerManager
import androidx.core.app.ServiceCompat
import androidx.core.app.NotificationCompat
import dev.glide.app.ui.transfer.TransferUiState
import dev.glide.core.domain.BatchId
import dev.glide.core.domain.PeerId
import dev.glide.core.domain.TransferFailure
import dev.glide.core.pairing.InvitationCodec
import dev.glide.core.pairing.LanInvitation
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch

import dagger.hilt.android.AndroidEntryPoint
import javax.inject.Inject

/**
 * Android Foreground Service holding active connected-device transfer execution lifetime (GLIDE-028).
 *
 * Requirements & Constraints:
 * - Manifest declaration: android:exported="false", android:foregroundServiceType="connectedDevice".
 * - Platform deadline: Posts an immediate foreground notification upon start to satisfy OS deadlines.
 * - Non-sticky: Returns START_NOT_STICKY; never automatically reconnects with stale state after process death.
 * - Terminal teardown: Automatically stops foreground and calls stopSelf() when the active session completes, fails, or cancels.
 */
@AndroidEntryPoint
class TransferService : Service() {

    @Inject
    lateinit var transferRuntime: TransferRuntime

    internal var runtimeOverride: TransferRuntime? = null

    private fun runtime(): TransferRuntime = runtimeOverride ?: transferRuntime

    private val serviceJob = SupervisorJob()
    val serviceScope = CoroutineScope(serviceJob + Dispatchers.Default)

    internal var customNotificationManager: dev.glide.app.notification.TransferNotificationManager? = null
    val transferNotificationManager: dev.glide.app.notification.TransferNotificationManager by lazy {
        customNotificationManager ?: dev.glide.app.notification.TransferNotificationManager(this)
    }

    private var notificationObserverJob: kotlinx.coroutines.Job? = null
    @Volatile private var foreground = false
    @Volatile private var hotspotKeepAliveOnly = false
    @Volatile private var idleReceiver = false
    @Volatile private var latestStartId = 0
    @Volatile private var notificationSettings = dev.glide.core.ports.GlideSettings()
    private var releaseHotspotHostLease: (() -> Unit)? = null
    private var releaseHotspotClientLease: (() -> Unit)? = null
    private val lockGuard = Any()
    private var wifiLock: WifiManager.WifiLock? = null
    private var wakeLock: PowerManager.WakeLock? = null

    private val startRequestLock = Any()
    private var lastStartRequestKey: String? = null

    override fun onCreate() {
        super.onCreate()
        isRunning = true
        createNotificationChannel()
        runtime().attachServiceScope(serviceScope, onTransferStarting = {
            if (foreground && !hotspotKeepAliveOnly) true else startForegroundWithNotification().also { started ->
                if (started) startNotificationUpdates()
            }
        }, onVerifiedCompletion = ::postCompletion, onTerminal = ::handleTerminalTeardown)
    }

    private fun resolveDeviceNameAsync(raw: String?, block: suspend (String) -> Unit) {
        val trimmed = raw?.trim().orEmpty()
        serviceScope.launch {
            val resolved = if (
                trimmed.isEmpty() ||
                trimmed.equals("Glide Device", ignoreCase = true) ||
                trimmed == dev.glide.core.ports.GlideSettings.DEFAULT_DEVICE_NAME
            ) {
                runCatching {
                    dev.glide.app.di.DatabaseModule.provideSettingsStore(applicationContext).getSettings().deviceName
                }.getOrDefault(trimmed.ifEmpty { dev.glide.core.ports.GlideSettings.DEFAULT_DEVICE_NAME })
            } else {
                trimmed
            }
            block(resolved)
        }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        latestStartId = startId
        val action = intent?.action ?: ACTION_START
        val startRequestKey = startRequestKey(action, intent)
        if (startRequestKey != null && !claimStartRequest(startRequestKey)) {
            return START_NOT_STICKY
        }
        if (action in ACTIVE_FOREGROUND_ACTIONS) {
            idleReceiver = false
            hotspotKeepAliveOnly = false
        }

        when (action) {
            ACTION_START -> {
                startForegroundWithNotification()
                startNotificationUpdates()
                // Active transfer execution is already owned by the runtime attached in onCreate().
            }

            ACTION_START_NEARBY_SENDER -> {
                startForegroundWithNotification()
                startNotificationUpdates()
                val peerId = intent?.getStringExtra(EXTRA_PEER_ID)
                val peerName = intent?.getStringExtra(EXTRA_PEER_NAME) ?: "Nearby device"
                val rawLocalName = intent?.getStringExtra(EXTRA_LOCAL_DEVICE_NAME)
                val selectionId = intent?.getStringExtra(EXTRA_SELECTION_ID)?.let(::BatchId)
                if (peerId == null) {
                    handleTerminalTeardown()
                } else {
                    resolveDeviceNameAsync(rawLocalName) { localDeviceName ->
                        val started = runtime().dispatch(
                            TransferRuntimeCommand.StartNearbySenderPairing(
                                selectionId = selectionId,
                                peerId = PeerId(peerId),
                                peerDisplayName = peerName,
                                localDeviceName = localDeviceName
                            )
                        )
                        if (!started) handleTerminalTeardown()
                    }
                }
            }

            ACTION_START_NEARBY_RECEIVER -> {
                val pairing = runtime().pairingState.value
                val pairingInProgress = pairing is dev.glide.app.ui.pairing.PairingUiState.Connecting ||
                    pairing is dev.glide.app.ui.pairing.PairingUiState.Verifying
                if (foreground && !hotspotKeepAliveOnly && !runtime().isSessionActive.value && !pairingInProgress) {
                    foreground = false
                }
                if (isBusyWithForegroundTransferOrPairing()) {
                    return START_NOT_STICKY
                }
                idleReceiver = true
                val rawLocalName = intent?.getStringExtra(EXTRA_LOCAL_DEVICE_NAME)
                resolveDeviceNameAsync(rawLocalName) { localDeviceName ->
                    if (isBusyWithForegroundTransferOrPairing()) {
                        return@resolveDeviceNameAsync
                    }
                    if (!runtime().dispatch(
                            TransferRuntimeCommand.StartReceiveAvailability(localDeviceName)
                        ) && !isBusyWithForegroundTransferOrPairing()
                    ) {
                        handleTerminalTeardown()
                    }
                }
            }

            ACTION_START_LAN_SENDER -> {
                releaseHotspotClientLease?.invoke()
                releaseHotspotClientLease = dev.glide.transport.lan.network.AndroidHotspotConnections.claimClientLease()
                startForegroundWithNotification()
                startNotificationUpdates()
                val encodedInvitation = intent?.getStringExtra(EXTRA_LAN_INVITATION)
                val selectionId = intent?.getStringExtra(EXTRA_SELECTION_ID)?.let(::BatchId)
                val rawLocalName = intent?.getStringExtra(EXTRA_LOCAL_DEVICE_NAME)
                val invitation = encodedInvitation?.let {
                    runCatching { InvitationCodec.decode(it) }.getOrNull()
                }
                if (invitation == null) {
                    handleTerminalTeardown()
                } else {
                    resolveDeviceNameAsync(rawLocalName) { localDeviceName ->
                        val started = runtime().dispatch(
                            TransferRuntimeCommand.StartLanSenderPairing(
                                selectionId = selectionId,
                                invitation = invitation,
                                localDeviceName = localDeviceName
                            )
                        )
                        if (!started) handleTerminalTeardown()
                    }
                }
            }

            ACTION_START_LAN_SENDER_HOST -> {
                startForegroundWithNotification()
                startNotificationUpdates()
                val selectionId = intent?.getStringExtra(EXTRA_SELECTION_ID)?.let(::BatchId)
                val rawLocalName = intent?.getStringExtra(EXTRA_LOCAL_DEVICE_NAME)
                resolveDeviceNameAsync(rawLocalName) { localDeviceName ->
                    val started = runtime().dispatch(
                        TransferRuntimeCommand.StartLanSenderHost(
                            selectionId = selectionId,
                            localDeviceName = localDeviceName
                        )
                    )
                    if (!started) handleTerminalTeardown()
                }
            }

            ACTION_STOP_LAN_SENDER_HOST -> {
                if (!runtime().isSessionActive.value) {
                    runtime().dispatch(TransferRuntimeCommand.StopLanSenderHost)
                    handleTerminalTeardown()
                }
            }

            ACTION_START_TRUSTED_SENDER -> {
                startForegroundWithNotification()
                startNotificationUpdates()
                val selectionId = intent?.getStringExtra(EXTRA_SELECTION_ID)?.let(::BatchId)
                val fingerprint = intent?.getStringExtra(EXTRA_PEER_FINGERPRINT)
                val rawLocalName = intent?.getStringExtra(EXTRA_LOCAL_DEVICE_NAME)
                resolveDeviceNameAsync(rawLocalName) { localDeviceName ->
                    val started = selectionId != null && fingerprint != null &&
                        runtime().refreshPersistentTrustState() &&
                        runtime().dispatch(
                            TransferRuntimeCommand.StartTrustedSender(
                                selectionId = selectionId,
                                peerFingerprintHex = fingerprint,
                                localDeviceName = localDeviceName
                            )
                        )
                    if (!started) handleTerminalTeardown()
                }
            }

            ACTION_START_RETAINED_RESUME -> {
                startForegroundWithNotification()
                startNotificationUpdates()
                val original = intent?.getStringExtra(EXTRA_SESSION_ID)
                val rawLocalName = intent?.getStringExtra(EXTRA_LOCAL_DEVICE_NAME)
                resolveDeviceNameAsync(rawLocalName) { deviceName ->
                    val started = original != null && runtime().refreshPersistentTrustState() &&
                        runtime().startRetainedResume(original, deviceName)
                    if (!started) handleTerminalTeardown()
                }
            }

            ACTION_START_LAN_RECEIVER_PAIRING -> {
                releaseHotspotClientLease?.invoke()
                releaseHotspotClientLease = dev.glide.transport.lan.network.AndroidHotspotConnections.claimClientLease()
                startForegroundWithNotification()
                startNotificationUpdates()
                val encodedInvitation = intent?.getStringExtra(EXTRA_LAN_INVITATION)
                val rawLocalName = intent?.getStringExtra(EXTRA_LOCAL_DEVICE_NAME)
                val invitation = encodedInvitation?.let {
                    runCatching { InvitationCodec.decode(it) }.getOrNull()
                }
                if (invitation == null) {
                    handleTerminalTeardown()
                } else {
                    resolveDeviceNameAsync(rawLocalName) { localDeviceName ->
                        val started = runtime().dispatch(
                            TransferRuntimeCommand.StartLanReceiverPairing(
                                invitation = invitation,
                                localDeviceName = localDeviceName
                            )
                        )
                        if (!started) handleTerminalTeardown()
                    }
                }
            }

            ACTION_START_LAN_RECEIVER -> {
                if (isBusyWithForegroundTransferOrPairing()) {
                    return START_NOT_STICKY
                }
                val idleAutoStart = intent?.getBooleanExtra(EXTRA_IDLE_AUTO_START, false) == true
                idleReceiver = true
                val activeHost = dev.glide.transport.lan.network.AndroidHotspotConnections.host
                if (!dev.glide.transport.lan.network.AndroidHotspotConnections.isHostClaimed(activeHost)) {
                    releaseHotspotHostLease?.invoke()
                    releaseHotspotHostLease = dev.glide.transport.lan.network.AndroidHotspotConnections.claimHostLease()
                }
                val rawLocalName = intent?.getStringExtra(EXTRA_LOCAL_DEVICE_NAME)
                resolveDeviceNameAsync(rawLocalName) { localDeviceName ->
                    if (isBusyWithForegroundTransferOrPairing()) {
                        return@resolveDeviceNameAsync
                    }
                    if (!runtime().refreshPersistentTrustState() ||
                        !runtime().dispatch(
                            TransferRuntimeCommand.StartLanReceiver(
                                localDeviceName = localDeviceName,
                                idleAutoStart = idleAutoStart
                            )
                        )) {
                        if (!isBusyWithForegroundTransferOrPairing()) {
                            handleTerminalTeardown()
                        }
                    }
                }
            }

            ACTION_STOP_LAN_RECEIVER -> {
                if (!foreground && !runtime().isSessionActive.value) {
                    releaseHotspotHostLease?.invoke()
                    releaseHotspotHostLease = null
                    releaseHotspotClientLease?.invoke()
                    releaseHotspotClientLease = null
                    runtime().dispatch(TransferRuntimeCommand.StopLanReceiver)
                }
            }

            ACTION_HOLD_HOTSPOT_SHARE -> {
                val ssid = intent?.getStringExtra(EXTRA_HOTSPOT_SSID)
                    ?: dev.glide.transport.lan.network.AndroidHotspotConnections.activePersistentBridgeSsid.value
                val activeHost = dev.glide.transport.lan.network.AndroidHotspotConnections.host
                if (activeHost != null && !dev.glide.transport.lan.network.AndroidHotspotConnections.isHostClaimed(activeHost)) {
                    releaseHotspotHostLease?.invoke()
                    releaseHotspotHostLease = dev.glide.transport.lan.network.AndroidHotspotConnections.claimHostLease()
                }
                val startIdle = intent?.getBooleanExtra(EXTRA_START_IDLE_RECEIVER, true) ?: true
                startForegroundWithNotification(hotspotShareSsid = ssid)
                if (startIdle && !runtime().isSessionActive.value && !isBusyWithForegroundTransferOrPairing()) {
                    idleReceiver = true
                    resolveDeviceNameAsync(null) { localDeviceName ->
                        if (!isBusyWithForegroundTransferOrPairing()) {
                            runtime().refreshPersistentTrustState()
                            runtime().dispatch(
                                TransferRuntimeCommand.StartLanReceiver(
                                    localDeviceName = localDeviceName,
                                    idleAutoStart = true
                                )
                            )
                        }
                    }
                }
            }

            ACTION_RELEASE_HOTSPOT_SHARE -> {
                if (!runtime().isSessionActive.value && !isBusyWithForegroundTransferOrPairing()) {
                    releaseTransferPerformanceLocks()
                    releaseHotspotHostLease?.invoke()
                    releaseHotspotHostLease = null
                    dev.glide.transport.lan.network.AndroidHotspotConnections.closeActiveHost()
                    try {
                        ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
                        getSystemService(NotificationManager::class.java)?.cancel(NOTIFICATION_ID)
                    } catch (_: Throwable) {}
                    foreground = false
                    hotspotKeepAliveOnly = false
                    if (!idleReceiver || !foregroundUiActive) {
                        if (idleReceiver) {
                            runtime().dispatch(TransferRuntimeCommand.StopLanReceiver)
                            runtime().dispatch(TransferRuntimeCommand.StopReceiveAvailability)
                            idleReceiver = false
                        }
                        stopSelfResult(startId)
                    }
                }
            }

            ACTION_STOP_IDLE_LAN_RECEIVER -> {
                stopIdleSharing(startId)
            }

            ACTION_CANCEL -> {
                val targetSessionId = intent?.getStringExtra(EXTRA_SESSION_ID)
                handleCancelAction(targetSessionId)
            }

            ACTION_STOP -> {
                val cancellationStarted = runtime().stopActiveSession()
                if (!cancellationStarted) {
                    handleTerminalTeardown()
                }
            }

            ACTION_ACCEPT -> {
                val targetSessionId = intent?.getStringExtra(EXTRA_SESSION_ID)
                handleAcceptAction(targetSessionId)
            }

            ACTION_REJECT -> {
                val targetSessionId = intent?.getStringExtra(EXTRA_SESSION_ID)
                handleRejectAction(targetSessionId)
            }
        }

        return START_NOT_STICKY
    }

    override fun onTaskRemoved(rootIntent: Intent?) {
        super.onTaskRemoved(rootIntent)
        runtime().dispatch(TransferRuntimeCommand.StopDiscovery)
        if (!runtime().isSessionActive.value && !isBusyWithForegroundTransferOrPairing()) {
            dev.glide.transport.lan.network.AndroidHotspotConnections.closeActiveHost()
            dev.glide.transport.lan.network.AndroidHotspotConnections.cancelJoin()
        }
        if (!foreground && !runtime().isSessionActive.value) {
            dev.glide.transport.lan.network.AndroidHotspotConnections.closeUnclaimed()
            stopIdleSharing()
        }
    }

    private fun stopIdleSharing(stopStartId: Int? = null) {
        if (!idleReceiver || foreground || runtime().isSessionActive.value || isBusyWithForegroundTransferOrPairing()) return
        runtime().dispatch(TransferRuntimeCommand.StopLanReceiver)
        runtime().dispatch(TransferRuntimeCommand.StopReceiveAvailability)
        handleTerminalTeardown(stopStartId = stopStartId, allowIdleKeepAlive = false)
    }

    /**
     * Processes an accept action request with exact-session validation.
     */
    internal fun handleAcceptAction(targetSessionId: String?): Boolean {
        val activeSessionId = runtime().getActiveSessionId()
        val shouldAccept = TransferServicePolicy.shouldAcceptSessionAction(targetSessionId, activeSessionId)
        if (shouldAccept) {
            runtime().dispatch(TransferRuntimeCommand.AcceptOffer(targetSessionId!!))
        }
        return shouldAccept
    }

    /**
     * Processes a reject action request with exact-session validation.
     */
    internal fun handleRejectAction(targetSessionId: String?, reason: String = "USER_REJECTED"): Boolean {
        val activeSessionId = runtime().getActiveSessionId()
        val shouldReject = TransferServicePolicy.shouldAcceptSessionAction(targetSessionId, activeSessionId)
        if (shouldReject) {
            runtime().dispatch(TransferRuntimeCommand.RejectOffer(targetSessionId!!, reason))
        }
        return shouldReject
    }

    /**
     * Processes a cancel action request with exact-session validation.
     * Rejects stale, null, or mismatched session IDs to safeguard active transfers.
     */
    internal fun handleCancelAction(targetSessionId: String?): Boolean {
        val activeSessionId = runtime().getActiveSessionId()
        val shouldCancel = TransferServicePolicy.shouldAcceptCancelAction(targetSessionId, activeSessionId)
        if (shouldCancel) {
            runtime().dispatch(TransferRuntimeCommand.Cancel(targetSessionId!!))
        }
        return shouldCancel
    }

    private fun startNotificationUpdates() {
        val settingsStore = dev.glide.app.di.DatabaseModule.provideSettingsStore(applicationContext)
        notificationObserverJob?.cancel()
        notificationObserverJob = serviceScope.launch {
            kotlinx.coroutines.flow.combine(
                runtime().transferState,
                settingsStore.settingsFlow
            ) { state, settings -> state to settings }.collect { (state, settings) ->
                notificationSettings = settings
                when (state) {
                    is TransferUiState.Connecting, is TransferUiState.AwaitingConsent,
                    is TransferUiState.Transferring, is TransferUiState.Verifying ->
                        transferNotificationManager.dispatchUpdate(state, settings, serviceScope)
                    else -> Unit
                }
            }
        }
    }

    private fun startForegroundWithNotification(hotspotShareSsid: String? = null): Boolean {
        val isKeepAliveOnly = !hotspotShareSsid.isNullOrBlank() && !runtime().isSessionActive.value
        val notification = if (isKeepAliveOnly) {
            buildHotspotShareNotification(hotspotShareSsid!!)
        } else {
            buildInitialNotification()
        }
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                ServiceCompat.startForeground(
                    this,
                    NOTIFICATION_ID,
                    notification,
                    ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE
                )
            } else {
                startForeground(NOTIFICATION_ID, notification)
            }
            foreground = true
            hotspotKeepAliveOnly = isKeepAliveOnly
            acquireTransferPerformanceLocks()
            return true
        } catch (e: SecurityException) {
            // API 34+ throws SecurityException if prerequisite connected device permissions are denied
            failForegroundService(TransferFailure.PermissionDenied(
                "Nearby device permission is required to maintain background transfer."
            ))
        } catch (e: IllegalStateException) {
            // API 31+ ForegroundServiceStartNotAllowedException is a subclass of IllegalStateException
            failForegroundService(TransferFailure.SystemCancelled(
                "Open Glide to continue receiving."
            ))
        } catch (e: Exception) {
            failForegroundService(TransferFailure.SystemCancelled(
                "Could not keep receiving in the background. Open Glide and try again."
            ))
        }
        return false
    }

    private fun failForegroundService(failure: TransferFailure) {
        serviceScope.launch {
            try {
                runtime().reportForegroundServiceFailure(failure)
            } finally {
                handleTerminalTeardown()
            }
        }
    }

    private fun buildInitialNotification(): Notification {
        val currentUiState = runtime().transferState.value
        val initialSettings = dev.glide.core.ports.GlideSettings()
        return if (runtime().isSessionActive.value) {
            transferNotificationManager.buildNotification(this, currentUiState, initialSettings)
        } else {
            buildStartingNotification()
        }
    }

    private fun buildStartingNotification(): Notification =
        NotificationCompat.Builder(this, NOTIFICATION_CHANNEL_ID)
            .setSmallIcon(dev.glide.app.R.drawable.ic_notification)
            .setContentTitle("Glide transfer")
            .setContentText("Connecting")
            .setVisibility(NotificationCompat.VISIBILITY_PRIVATE)
            .setPublicVersion(transferNotificationManager.buildPublicNotification(this))
            .setOngoing(true)
            .build()

    private fun buildHotspotShareNotification(ssid: String): Notification {
        val stopIntent = Intent(this, TransferService::class.java).apply {
            action = ACTION_RELEASE_HOTSPOT_SHARE
        }
        val stopPendingIntent = PendingIntent.getService(
            this,
            0,
            stopIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        return NotificationCompat.Builder(this, NOTIFICATION_CHANNEL_ID)
            .setSmallIcon(dev.glide.app.R.drawable.ic_notification)
            .setContentTitle("Hotspot Share active")
            .setContentText("Connected to $ssid — ready to send or receive")
            .setVisibility(NotificationCompat.VISIBILITY_PRIVATE)
            .setPublicVersion(transferNotificationManager.buildPublicNotification(this))
            .setOngoing(true)
            .addAction(0, "Stop", stopPendingIntent)
            .build()
    }

    private fun postCompletion(state: TransferUiState.Completed) {
        val appCtx = applicationContext
        val manager = appCtx.getSystemService(NotificationManager::class.java) ?: return
        if (!manager.areNotificationsEnabled()) return
        val fallbackSettings = notificationSettings
        val notifMgr = transferNotificationManager
        completionNotificationScope.launch {
            val settings = runCatching {
                dev.glide.app.di.DatabaseModule.provideSettingsStore(appCtx).settingsFlow.first()
            }.getOrDefault(fallbackSettings)
            val content = notifMgr.resolveNotificationContent(state, settings)
            val intent = Intent(appCtx, dev.glide.app.MainActivity::class.java).apply {
                flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
                data = android.net.Uri.fromParts("glide-history", state.sessionId, null)
                putExtra(EXTRA_OPEN_HISTORY_SESSION_ID, state.sessionId)
            }
            val open = PendingIntent.getActivity(
                appCtx,
                state.sessionId.hashCode(),
                intent,
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )
            val notification = NotificationCompat.Builder(appCtx, COMPLETION_NOTIFICATION_CHANNEL_ID)
                .setSmallIcon(dev.glide.app.R.drawable.ic_notification)
                .setContentTitle("Transfer complete")
                .setContentText(
                    if (settings.notificationDetails && content.text.isNotBlank()) {
                        "${content.text} · Transfer has been completed successfully"
                    } else "Transfer has been completed successfully"
                )
                .setVisibility(NotificationCompat.VISIBILITY_PRIVATE)
                .setPublicVersion(notifMgr.buildPublicCompletionNotification(appCtx))
                .setAutoCancel(true)
                .setOnlyAlertOnce(true)
                .setContentIntent(open)
                .build()
            runCatching { manager.notify(state.sessionId, 2000, notification) }
        }
    }

    private fun createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val activeChannel = NotificationChannel(
                NOTIFICATION_CHANNEL_ID,
                "Active File Transfers",
                NotificationManager.IMPORTANCE_LOW
            ).apply {
                description = "Shows active nearby file transfer status and progress"
                setShowBadge(false)
            }
            val completionChannel = NotificationChannel(
                COMPLETION_NOTIFICATION_CHANNEL_ID,
                "Transfer Completions",
                NotificationManager.IMPORTANCE_DEFAULT
            ).apply {
                description = "Shows dismissible completion records after a transfer finishes"
                setShowBadge(true)
            }
            val manager = getSystemService(NotificationManager::class.java)
            manager?.createNotificationChannel(activeChannel)
            manager?.createNotificationChannel(completionChannel)
        }
    }

    private fun handleTerminalTeardown(stopStartId: Int? = null, allowIdleKeepAlive: Boolean = true) {
        releaseTransferPerformanceLocks()
        releaseHotspotHostLease?.invoke()
        releaseHotspotHostLease = null
        val deferredClientLease = releaseHotspotClientLease
        releaseHotspotClientLease = null
        runtime().dispatch(TransferRuntimeCommand.StopLanSenderHost)
        val keepPersistentBridge = allowIdleKeepAlive &&
            dev.glide.transport.lan.network.AndroidHotspotConnections.hasPersistentBridgeClient()
        // The receiver's final BATCH_RESULT is written just before this teardown. Dropping the
        // hotspot Wi-Fi link in the same instant can discard that in-flight receipt and leave the
        // sender waiting. Give the socket a short grace window to flush before releasing the link,
        // unless a new transfer or pairing has started in the meantime.
        if (deferredClientLease != null || !keepPersistentBridge) {
            releaseHotspotClientAfterGrace(deferredClientLease, releaseClaimed = !keepPersistentBridge)
        }
        dev.glide.transport.lan.network.AndroidHotspotConnections.closeActiveHost()
        notificationObserverJob?.cancel()
        notificationObserverJob = null
        try {
            transferNotificationManager.reset()
        } catch (_: Throwable) {}
        foreground = false
        hotspotKeepAliveOnly = false
        val keepPausedListener = runtime().transferState.value is TransferUiState.Paused &&
            runtime().trustState.value.trustedPeers.isNotEmpty()
        val keepIdleListener = allowIdleKeepAlive &&
            (keepPersistentBridge ||
                ((keepPausedListener || foregroundUiActive) &&
                    runtime().trustState.value.trustedPeers.isNotEmpty())) &&
            !isBusyWithForegroundTransferOrPairing()
        try {
            if (keepPersistentBridge) {
                val bridgeSsid = dev.glide.transport.lan.network.AndroidHotspotConnections
                    .activePersistentBridgeSsid.value ?: "Hotspot Share"
                startForegroundWithNotification(hotspotShareSsid = bridgeSsid)
            } else {
                ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
                getSystemService(NotificationManager::class.java)?.cancel(NOTIFICATION_ID)
            }
            if (keepIdleListener) {
                idleReceiver = true
                resolveDeviceNameAsync(null) { localDeviceName ->
                    if (!isBusyWithForegroundTransferOrPairing()) {
                        runtime().dispatch(
                            TransferRuntimeCommand.StartLanReceiver(
                                localDeviceName = localDeviceName,
                                idleAutoStart = true
                            )
                        )
                    }
                }
                return
            }
            if (keepPersistentBridge) return
            idleReceiver = false
            stopSelfResult(stopStartId ?: latestStartId)
        } catch (_: Throwable) {
            // Handled when running in unit test environment without attached Service context
        }
    }

    /**
     * Releases the hotspot Wi-Fi client link a short moment after a terminal teardown so the
     * receiver's final receipt can leave the socket first. Skipped when a new transfer or pairing
     * has taken over the link meanwhile. Runs on a process-level scope so it still fires when this
     * service stops itself right after teardown.
     */
    private fun releaseHotspotClientAfterGrace(lease: (() -> Unit)?, releaseClaimed: Boolean) {
        val rt = runtime()
        hotspotReleaseScope.launch {
            kotlinx.coroutines.delay(HOTSPOT_CLIENT_RELEASE_GRACE_MS)
            val pairing = rt.pairingState.value
            val busy = rt.isSessionActive.value ||
                pairing is dev.glide.app.ui.pairing.PairingUiState.Connecting ||
                pairing is dev.glide.app.ui.pairing.PairingUiState.Verifying ||
                pairing is dev.glide.app.ui.pairing.PairingUiState.Connected
            if (busy) return@launch
            if (lease != null) {
                runCatching { lease.invoke() }
            } else if (releaseClaimed) {
                dev.glide.transport.lan.network.AndroidHotspotConnections.releaseClaimedClient()
            }
        }
    }

    private fun isBusyWithForegroundTransferOrPairing(): Boolean {
        val pairing = runtime().pairingState.value
        return TransferServicePolicy.isBusyWithForegroundTransferOrPairing(
            foreground = foreground,
            hotspotKeepAliveOnly = hotspotKeepAliveOnly,
            sessionActive = runtime().isSessionActive.value,
            pairingBusy = pairing is dev.glide.app.ui.pairing.PairingUiState.Connecting ||
                pairing is dev.glide.app.ui.pairing.PairingUiState.Verifying ||
                pairing is dev.glide.app.ui.pairing.PairingUiState.Connected
        )
    }

    override fun onDestroy() {
        super.onDestroy()
        releaseTransferPerformanceLocks()
        releaseHotspotHostLease?.invoke()
        releaseHotspotHostLease = null
        releaseHotspotClientLease?.invoke()
        releaseHotspotClientLease = null
        dev.glide.transport.lan.network.AndroidHotspotConnections.closeActiveHost()
        dev.glide.transport.lan.network.AndroidHotspotConnections.cancelJoin()
        isRunning = false
        notificationObserverJob?.cancel()
        notificationObserverJob = null
        synchronized(startRequestLock) {
            lastStartRequestKey = null
        }
        val cleanupJob = runtime().detachServiceScope()
        if (cleanupJob == null) {
            serviceScope.cancel()
        } else {
            cleanupJob.invokeOnCompletion {
                serviceScope.cancel()
            }
        }
        transferNotificationManager.reset()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    private fun startRequestKey(action: String, intent: Intent?): String? {
        return when (action) {
            ACTION_START -> "generic:${intent?.getStringExtra(EXTRA_SESSION_ID).orEmpty()}"
            ACTION_START_NEARBY_SENDER -> {
                val selection = intent?.getStringExtra(EXTRA_SELECTION_ID).orEmpty()
                val peer = intent?.getStringExtra(EXTRA_PEER_ID).orEmpty()
                "nearby-sender:$selection:$peer"
            }
            ACTION_START_NEARBY_RECEIVER -> null
            ACTION_START_LAN_SENDER -> {
                val selection = intent?.getStringExtra(EXTRA_SELECTION_ID).orEmpty()
                val encoded = intent?.getStringExtra(EXTRA_LAN_INVITATION)
                val invitationId = encoded?.let {
                    runCatching { InvitationCodec.decode(it).invitationId }.getOrNull()
                }.orEmpty()
                "lan-sender:$selection:$invitationId"
            }
            ACTION_START_TRUSTED_SENDER ->
                "trusted-sender:${intent?.getStringExtra(EXTRA_ATTEMPT_ID).orEmpty()}"
            ACTION_START_RETAINED_RESUME ->
                "resume:${intent?.getStringExtra(EXTRA_SESSION_ID).orEmpty()}:${intent?.getStringExtra(EXTRA_ATTEMPT_ID).orEmpty()}"
            ACTION_START_LAN_RECEIVER -> null
            ACTION_START_LAN_RECEIVER_PAIRING -> {
                val encoded = intent?.getStringExtra(EXTRA_LAN_INVITATION)
                val invitationId = encoded?.let {
                    runCatching { InvitationCodec.decode(it).invitationId }.getOrNull()
                }.orEmpty()
                "lan-receiver:$invitationId"
            }
            else -> null
        }
    }

    private fun claimStartRequest(key: String): Boolean {
        synchronized(startRequestLock) {
            if (lastStartRequestKey == key) return false
            lastStartRequestKey = key
            return true
        }
    }

    internal fun claimStartRequestForTesting(key: String): Boolean = claimStartRequest(key)

    internal fun resetStartRequestForTesting() {
        synchronized(startRequestLock) {
            lastStartRequestKey = null
        }
    }

    @Suppress("DEPRECATION")
    private fun acquireTransferPerformanceLocks() {
        synchronized(lockGuard) {
            runCatching {
                if (wifiLock == null) {
                    val wifiManager = applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
                    val mode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                        WifiManager.WIFI_MODE_FULL_LOW_LATENCY
                    } else {
                        WifiManager.WIFI_MODE_FULL_HIGH_PERF
                    }
                    wifiLock = wifiManager?.createWifiLock(mode, "Glide:TransferWifiLock")?.apply {
                        setReferenceCounted(false)
                    }
                }
                wifiLock?.let { if (!it.isHeld) it.acquire() }
            }
            runCatching {
                if (wakeLock == null) {
                    val powerManager = applicationContext.getSystemService(Context.POWER_SERVICE) as? PowerManager
                    wakeLock = powerManager?.newWakeLock(
                        PowerManager.PARTIAL_WAKE_LOCK,
                        "Glide:TransferWakeLock"
                    )?.apply {
                        setReferenceCounted(false)
                    }
                }
                wakeLock?.acquire(TRANSFER_WAKE_LOCK_TIMEOUT_MS)
            }
        }
    }

    private fun releaseTransferPerformanceLocks() {
        synchronized(lockGuard) {
            runCatching {
                wifiLock?.let { if (it.isHeld) it.release() }
            }
            wifiLock = null
            runCatching {
                wakeLock?.let { if (it.isHeld) it.release() }
            }
            wakeLock = null
        }
    }

    companion object {
        private const val TRANSFER_WAKE_LOCK_TIMEOUT_MS = 2L * 60L * 60L * 1000L // 2h safety ceiling
        private const val HOTSPOT_CLIENT_RELEASE_GRACE_MS = 2_000L
        private val hotspotReleaseScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        private const val ACTION_START_RETAINED_RESUME = "dev.glide.app.action.START_RETAINED_RESUME"

        fun startRetainedResume(context: Context, sessionId: String, deviceName: String) {
            val intent = Intent(context, TransferService::class.java).apply {
                action = ACTION_START_RETAINED_RESUME
                putExtra(EXTRA_SESSION_ID, sessionId)
                putExtra(EXTRA_LOCAL_DEVICE_NAME, deviceName)
                putExtra(EXTRA_ATTEMPT_ID, java.util.UUID.randomUUID().toString())
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) context.startForegroundService(intent)
            else context.startService(intent)
        }
        @Volatile private var isRunning = false
        @Volatile private var foregroundUiActive = false

        fun setForegroundUiActive(active: Boolean) {
            foregroundUiActive = active
        }
        const val ACTION_START = "dev.glide.app.action.START_TRANSFER"
        const val ACTION_START_NEARBY_SENDER =
            "dev.glide.app.action.START_NEARBY_SENDER"
        const val ACTION_START_NEARBY_RECEIVER =
            "dev.glide.app.action.START_NEARBY_RECEIVER"
        const val ACTION_START_LAN_SENDER =
            "dev.glide.app.action.START_LAN_SENDER"
        const val ACTION_START_LAN_SENDER_HOST =
            "dev.glide.app.action.START_LAN_SENDER_HOST"
        const val ACTION_STOP_LAN_SENDER_HOST =
            "dev.glide.app.action.STOP_LAN_SENDER_HOST"
        const val ACTION_START_TRUSTED_SENDER =
            "dev.glide.app.action.START_TRUSTED_SENDER"
        const val ACTION_START_LAN_RECEIVER =
            "dev.glide.app.action.START_LAN_RECEIVER"
        const val ACTION_START_LAN_RECEIVER_PAIRING =
            "dev.glide.app.action.START_LAN_RECEIVER_PAIRING"
        const val ACTION_STOP_LAN_RECEIVER =
            "dev.glide.app.action.STOP_LAN_RECEIVER"
        const val ACTION_STOP_IDLE_LAN_RECEIVER =
            "dev.glide.app.action.STOP_IDLE_LAN_RECEIVER"
        const val ACTION_STOP = "dev.glide.app.action.STOP_TRANSFER"
        const val ACTION_CANCEL = "dev.glide.app.action.CANCEL_TRANSFER"
        const val ACTION_ACCEPT = "dev.glide.app.action.ACCEPT_OFFER"
        const val ACTION_REJECT = "dev.glide.app.action.REJECT_OFFER"
        const val ACTION_HOLD_HOTSPOT_SHARE = "dev.glide.app.action.HOLD_HOTSPOT_SHARE"
        const val ACTION_RELEASE_HOTSPOT_SHARE = "dev.glide.app.action.RELEASE_HOTSPOT_SHARE"

        private val ACTIVE_FOREGROUND_ACTIONS = setOf(
            ACTION_START,
            ACTION_START_NEARBY_SENDER,
            ACTION_START_LAN_SENDER,
            ACTION_START_LAN_SENDER_HOST,
            ACTION_START_TRUSTED_SENDER,
            ACTION_START_RETAINED_RESUME,
            ACTION_START_LAN_RECEIVER_PAIRING
        )

        const val EXTRA_SESSION_ID = "dev.glide.app.extra.SESSION_ID"
        const val EXTRA_OPEN_HISTORY_SESSION_ID = "dev.glide.app.extra.OPEN_HISTORY_SESSION_ID"
        const val EXTRA_PEER_ID = "dev.glide.app.extra.PEER_ID"
        const val EXTRA_PEER_NAME = "dev.glide.app.extra.PEER_NAME"
        const val EXTRA_SELECTION_ID = "dev.glide.app.extra.SELECTION_ID"
        const val EXTRA_LOCAL_DEVICE_NAME = "dev.glide.app.extra.LOCAL_DEVICE_NAME"
        const val EXTRA_LAN_INVITATION = "dev.glide.app.extra.LAN_INVITATION"
        const val EXTRA_PEER_FINGERPRINT = "dev.glide.app.extra.PEER_FINGERPRINT"
        const val EXTRA_ATTEMPT_ID = "dev.glide.app.extra.ATTEMPT_ID"
        const val EXTRA_IS_LAN = "dev.glide.app.extra.IS_LAN"
        const val EXTRA_HOTSPOT_SSID = "dev.glide.app.extra.HOTSPOT_SSID"
        private const val EXTRA_START_IDLE_RECEIVER = "dev.glide.app.extra.START_IDLE_RECEIVER"
        private const val EXTRA_IDLE_AUTO_START = "dev.glide.app.extra.IDLE_AUTO_START"

        const val NOTIFICATION_CHANNEL_ID = "glide_transfer_channel"
        const val COMPLETION_NOTIFICATION_CHANNEL_ID = "glide_transfer_complete"
        const val NOTIFICATION_ID = 1001
        private val completionNotificationScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)

        fun startService(
            context: Context,
            sessionId: String,
            peerName: String = "Nearby device",
            isLan: Boolean = false
        ) {
            val intent = Intent(context, TransferService::class.java).apply {
                action = ACTION_START
                putExtra(EXTRA_SESSION_ID, sessionId)
                putExtra(EXTRA_PEER_NAME, peerName)
                putExtra(EXTRA_IS_LAN, isLan)
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                context.startForegroundService(intent)
            } else {
                context.startService(intent)
            }
        }

        fun startNearbySenderPairing(
            context: Context,
            peerId: PeerId,
            peerName: String,
            selectionId: BatchId? = null,
            localDeviceName: String = "Glide Device"
        ) {
            val intent = Intent(context, TransferService::class.java).apply {
                action = ACTION_START_NEARBY_SENDER
                putExtra(EXTRA_PEER_ID, peerId.value)
                putExtra(EXTRA_PEER_NAME, peerName)
                putExtra(EXTRA_LOCAL_DEVICE_NAME, localDeviceName)
                selectionId?.let { putExtra(EXTRA_SELECTION_ID, it.value) }
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                context.startForegroundService(intent)
            } else {
                context.startService(intent)
            }
        }

        fun startNearbyReceiver(
            context: Context,
            localDeviceName: String = "Glide Device"
        ) {
            val intent = Intent(context, TransferService::class.java).apply {
                action = ACTION_START_NEARBY_RECEIVER
                putExtra(EXTRA_LOCAL_DEVICE_NAME, localDeviceName)
            }
            context.startService(intent)
        }

        fun startLanSenderPairing(
            context: Context,
            invitation: LanInvitation,
            selectionId: BatchId? = null,
            localDeviceName: String = "Glide Device"
        ) {
            val intent = Intent(context, TransferService::class.java).apply {
                action = ACTION_START_LAN_SENDER
                putExtra(EXTRA_LAN_INVITATION, InvitationCodec.encode(invitation))
                putExtra(EXTRA_LOCAL_DEVICE_NAME, localDeviceName)
                selectionId?.let { putExtra(EXTRA_SELECTION_ID, it.value) }
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                context.startForegroundService(intent)
            } else {
                context.startService(intent)
            }
        }

        fun startLanSenderHotspot(
            context: Context,
            selectionId: BatchId? = null,
            localDeviceName: String = "Glide Device"
        ) {
            val intent = Intent(context, TransferService::class.java).apply {
                action = ACTION_START_LAN_SENDER_HOST
                putExtra(EXTRA_LOCAL_DEVICE_NAME, localDeviceName)
                selectionId?.let { putExtra(EXTRA_SELECTION_ID, it.value) }
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                context.startForegroundService(intent)
            } else {
                context.startService(intent)
            }
        }

        fun stopLanSenderHotspot(context: Context) {
            if (!isRunning) return
            val intent = Intent(context, TransferService::class.java).apply {
                action = ACTION_STOP_LAN_SENDER_HOST
            }
            context.startService(intent)
        }

        fun startTrustedSender(
            context: Context,
            selectionId: BatchId,
            peerFingerprintHex: String,
            localDeviceName: String = "Glide Device"
        ) {
            val intent = Intent(context, TransferService::class.java).apply {
                action = ACTION_START_TRUSTED_SENDER
                putExtra(EXTRA_SELECTION_ID, selectionId.value)
                putExtra(EXTRA_PEER_FINGERPRINT, peerFingerprintHex)
                putExtra(EXTRA_LOCAL_DEVICE_NAME, localDeviceName)
                putExtra(EXTRA_ATTEMPT_ID, java.util.UUID.randomUUID().toString())
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                context.startForegroundService(intent)
            } else {
                context.startService(intent)
            }
        }

        fun startLanReceiver(
            context: Context,
            localDeviceName: String = "Glide Device",
            idleAutoStart: Boolean = false
        ) {
            val intent = Intent(context, TransferService::class.java).apply {
                action = ACTION_START_LAN_RECEIVER
                putExtra(EXTRA_LOCAL_DEVICE_NAME, localDeviceName)
                if (idleAutoStart) putExtra(EXTRA_IDLE_AUTO_START, true)
            }
            context.startService(intent)
        }

        fun startLanReceiverPairing(
            context: Context,
            invitation: LanInvitation,
            localDeviceName: String = "Glide Device"
        ) {
            val intent = Intent(context, TransferService::class.java).apply {
                action = ACTION_START_LAN_RECEIVER_PAIRING
                putExtra(EXTRA_LAN_INVITATION, InvitationCodec.encode(invitation))
                putExtra(EXTRA_LOCAL_DEVICE_NAME, localDeviceName)
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                context.startForegroundService(intent)
            } else {
                context.startService(intent)
            }
        }

        fun stopLanReceiver(context: Context) {
            val intent = Intent(context, TransferService::class.java).apply {
                action = ACTION_STOP_LAN_RECEIVER
            }
            context.startService(intent)
        }

        fun stopIdleLanReceiver(context: Context) {
            val intent = Intent(context, TransferService::class.java).apply {
                action = ACTION_STOP_IDLE_LAN_RECEIVER
            }
            // Stop only the existing idle listener.
            if (isRunning) context.startService(intent)
        }

        fun stopService(context: Context) {
            val intent = Intent(context, TransferService::class.java).apply {
                action = ACTION_STOP
            }
            context.startService(intent)
        }

        fun cancelTransfer(context: Context, sessionId: String) {
            val intent = Intent(context, TransferService::class.java).apply {
                action = ACTION_CANCEL
                putExtra(EXTRA_SESSION_ID, sessionId)
            }
            context.startService(intent)
        }

        fun startHotspotShareKeepAlive(
            context: Context,
            ssid: String,
            startIdleReceiver: Boolean = true
        ) {
            val intent = Intent(context, TransferService::class.java).apply {
                action = ACTION_HOLD_HOTSPOT_SHARE
                putExtra(EXTRA_HOTSPOT_SSID, ssid)
                putExtra(EXTRA_START_IDLE_RECEIVER, startIdleReceiver)
            }
            runCatching {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                    context.startForegroundService(intent)
                } else {
                    context.startService(intent)
                }
            }
        }

        fun stopHotspotShareKeepAlive(context: Context) {
            if (!isRunning) return
            val intent = Intent(context, TransferService::class.java).apply {
                action = ACTION_RELEASE_HOTSPOT_SHARE
            }
            runCatching { context.startService(intent) }
        }
    }
}
