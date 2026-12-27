package dev.glide.app.ui.pairing

import android.content.Context
import android.os.Build
import androidx.lifecycle.ViewModel
import androidx.lifecycle.ViewModelProvider
import androidx.lifecycle.viewModelScope
import dev.glide.core.identity.PersistentTrustManager
import dev.glide.core.identity.VerifiedPeerIdentity
import dev.glide.core.pairing.LanPairV2Invitation
import dev.glide.transport.lan.network.AndroidHotspotConnections
import dev.glide.transport.lan.network.LanNetworkScope
import dev.glide.transport.lan.network.LanNetworkState
import dev.glide.transport.lan.pairing.Profile2PairingClient
import dev.glide.transport.lan.tls.PinnedTlsConnector
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.filterIsInstance
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull

sealed interface PairOnlyUiState {
    data object Idle : PairOnlyUiState
    data object Verifying : PairOnlyUiState
    data class Approval(val peerName: String) : PairOnlyUiState
    data class Complete(val peerName: String, val peerFingerprintHex: String? = null) : PairOnlyUiState
    data class Failure(val message: String) : PairOnlyUiState
}

/** Pair-only QR/link work belongs to this screen; it never invokes a transfer session directly. */
class PairOnlyViewModel(
    private val appContext: Context,
    private val trustManager: PersistentTrustManager,
    private val settingsStore: dev.glide.core.ports.SettingsStore? = null
) : ViewModel() {
    private val _state = MutableStateFlow<PairOnlyUiState>(PairOnlyUiState.Idle)
    val state: StateFlow<PairOnlyUiState> = _state.asStateFlow()
    private var approval: CompletableDeferred<Boolean>? = null
    private var job: Job? = null

    fun start(invitation: LanPairV2Invitation) {
        if (job?.isActive == true) return
        if (Build.VERSION.SDK_INT in 1 until Build.VERSION_CODES.O) {
            _state.value = PairOnlyUiState.Failure("Couldn’t reach this device — check the local network")
            return
        }
        _state.value = PairOnlyUiState.Verifying
        job = viewModelScope.launch {
            val network = LanNetworkScope(appContext.applicationContext)
            try {
                network.refreshExtraLocalInterfaces()
                withTimeoutOrNull(3_000L) {
                    network.networkState.filterIsInstance<LanNetworkState.Available>().first()
                }
                network.refreshExtraLocalInterfaces()
                trustManager.initialize()
                val persistedName = runCatching { settingsStore?.getSettings()?.deviceName?.trim() }.getOrNull()
                val localDeviceName = persistedName?.takeIf { it.isNotEmpty() }
                    ?: Build.MODEL?.take(64)?.ifBlank { "Android device" }
                    ?: "Android device"
                val effectiveEndpoints = AndroidHotspotConnections.enrichEndpointsWithActiveGateway(invitation.endpoints)
                val effectiveInvitation = if (effectiveEndpoints == invitation.endpoints) {
                    invitation
                } else {
                    invitation.copy(endpoints = effectiveEndpoints)
                }
                val client = Profile2PairingClient(PinnedTlsConnector(network))
                val outcome = client.runPairOnlyWithQrAsync(
                    invitation = effectiveInvitation,
                    localDeviceName = localDeviceName,
                    trustManager = trustManager,
                    approvePeer = { peer: VerifiedPeerIdentity ->
                        val decision = CompletableDeferred<Boolean>()
                        approval = decision
                        _state.value = PairOnlyUiState.Approval(peer.displayName.take(64))
                        try { decision.await() } finally { approval = null }
                    },
                    onVerifying = { _state.value = PairOnlyUiState.Verifying }
                )
                _state.value = if (outcome.succeeded)
                    PairOnlyUiState.Complete(
                        peerName = outcome.peer?.displayName ?: invitation.name,
                        peerFingerprintHex = outcome.peer?.peerFingerprintHex
                    )
                else PairOnlyUiState.Failure(outcome.userMessage)
            } catch (_: Exception) {
                _state.value = PairOnlyUiState.Failure("Couldn’t reach this device — check the local network")
            } finally {
                network.close()
            }
        }
    }

    fun approve() { approval?.complete(true) }
    fun decline() { approval?.complete(false) }
    fun dismiss() { _state.value = PairOnlyUiState.Idle }

    override fun onCleared() {
        approval?.complete(false)
        job?.cancel()
    }

    companion object {
        fun factory(
            context: Context,
            trustManager: PersistentTrustManager,
            settingsStore: dev.glide.core.ports.SettingsStore? = null
        ): ViewModelProvider.Factory =
            object : ViewModelProvider.Factory {
                @Suppress("UNCHECKED_CAST")
                override fun <T : ViewModel> create(modelClass: Class<T>): T =
                    PairOnlyViewModel(context.applicationContext, trustManager, settingsStore) as T
            }
    }
}
