package dev.glide.app.ui.pairing

import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.ui.Modifier
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics

import android.content.Intent
import android.os.Build
import android.provider.Settings
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.size
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.LifecycleResumeEffect
import dev.glide.app.ui.components.GlideIconAction
import dev.glide.app.connectivity.ConnectionKind
import dev.glide.app.ui.discovery.BlockedReason
import dev.glide.app.ui.discovery.ConnectionSetupRecovery
import dev.glide.app.ui.discovery.rememberConnectionSetup
import dev.glide.core.pairing.HotspotInvitation
import dev.glide.transport.lan.network.AndroidHotspotConnections
import dev.glide.transport.lan.network.LanAddressValidationResult
import dev.glide.transport.lan.network.LanAddressValidator
import dev.glide.transport.lan.network.LanNetworkScope
import dev.glide.transport.lan.network.LanNetworkState
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.filterIsInstance
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.time.Instant

@Composable
internal fun HotspotJoinDialog(
    invitation: HotspotInvitation,
    onReady: () -> Unit,
    onDismiss: () -> Unit
) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    var copyNotice by remember(invitation) { mutableStateOf<String?>(null) }
    LaunchedEffect(copyNotice) {
        if (copyNotice != null) {
            delay(2_500L)
            copyNotice = null
        }
    }
    var joining by remember(invitation) { mutableStateOf(false) }
    var joinJob by remember(invitation) { mutableStateOf<kotlinx.coroutines.Job?>(null) }
    var manual by androidx.compose.runtime.saveable.rememberSaveable(invitation.invitationId) {
        mutableStateOf(false)
    }
    var attempted by androidx.compose.runtime.saveable.rememberSaveable(invitation.invitationId) {
        mutableStateOf(false)
    }
    var notice by remember(invitation) { mutableStateOf<String?>(null) }
    val setup = rememberConnectionSetup()
    val completeJoin: () -> Unit = {
        val expiresAt = invitation.expiresAt.toLongOrNull() ?: 0L
        if (expiresAt + 300L > Instant.now().epochSecond) {
            dev.glide.app.service.TransferService.startHotspotShareKeepAlive(
                context = context,
                ssid = invitation.ssid,
                startIdleReceiver = false
            )
            onReady()
        } else {
            AndroidHotspotConnections.cancelJoin()
            notice = "This hotspot code has expired. Scan a new code."
        }
    }
    val cancelInFlightAutoJoin: () -> Unit = {
        joinJob?.cancel()
        joinJob = null
        AndroidHotspotConnections.cancelJoin()
        joining = false
    }
    val tryJoin: () -> Unit = {
        if (!joining && joinJob?.isActive != true) {
            joining = true
            joinJob = scope.launch {
                try {
                    if (AndroidHotspotConnections.join(
                            context = context,
                            ssid = invitation.ssid,
                            password = invitation.passphrase,
                            expiresAtSeconds = invitation.expiresAt.toLong(),
                            security = invitation.security,
                            targetEndpoints = invitation.targetEndpoints,
                            persistentBridge = true
                        )) {
                        completeJoin()
                    } else {
                        notice = "Fast connect didn't complete. You can join manually using the Wi-Fi password below."
                        manual = true
                    }
                } finally {
                    joining = false
                    joinJob = null
                }
            }
        }
    }
    @Suppress("DEPRECATION")
    fun isConnectedToTargetSsid(expectedSsid: String): Boolean? {
        val wifi = context.applicationContext.getSystemService(android.net.wifi.WifiManager::class.java)
            ?: return null
        val raw = runCatching { wifi.connectionInfo?.ssid }.getOrNull()?.trim()?.trim('"')
        if (raw.isNullOrBlank() || raw.equals("<unknown ssid>", ignoreCase = true) || raw == "0x") {
            return null
        }
        return raw.equals(expectedSsid, ignoreCase = true)
    }

    suspend fun isOnHotspotSubnet(timeoutMs: Long): Boolean = withContext(Dispatchers.IO) {
        val ssidMatch = isConnectedToTargetSsid(invitation.ssid)
        if (ssidMatch == false) {
            return@withContext false
        }
        val primaryEndpoints = invitation.targetEndpoints.take(1)
        if (primaryEndpoints.isEmpty()) {
            return@withContext ssidMatch == true
        }
        LanNetworkScope(context.applicationContext).use { network ->
            network.refreshExtraLocalInterfaces()
            withTimeoutOrNull(timeoutMs) {
                network.networkState.filterIsInstance<LanNetworkState.Available>().first { state ->
                    primaryEndpoints.any { endpoint ->
                        LanAddressValidator.validateAddress(endpoint.address, state.subnets) ==
                            LanAddressValidationResult.Valid
                    }
                }
            } != null
        }
    }
    val checkManualConnection: () -> Unit = {
        if (!joining) {
            joining = true
            scope.launch {
                try {
                    if (isOnHotspotSubnet(2_500L)) completeJoin()
                    else notice = "Connect to the hotspot in Wi-Fi settings."
                } finally {
                    joining = false
                }
            }
        }
    }
    val wifiSettings = rememberLauncherForActivityResult(ActivityResultContracts.StartActivityForResult()) {
        checkManualConnection()
    }
    val openManualWifiSettings: () -> Unit = {
        cancelInFlightAutoJoin()
        manual = true
        runCatching { wifiSettings.launch(Intent(Settings.ACTION_WIFI_SETTINGS)) }
    }
    LifecycleResumeEffect(manual) {
        if (manual && !joining) {
            checkManualConnection()
        }
        onPauseOrDispose {}
    }
    androidx.compose.runtime.LaunchedEffect(invitation) {
        if (!attempted) {
            attempted = true
            joining = true
            val alreadyConnected = try {
                val activeBridgeSsid = AndroidHotspotConnections.activePersistentBridgeSsid.value
                (activeBridgeSsid != null && activeBridgeSsid.equals(invitation.ssid, ignoreCase = true)) ||
                    (isConnectedToTargetSsid(invitation.ssid) != false && isOnHotspotSubnet(400L))
            } finally {
                joining = false
            }
            if (alreadyConnected) {
                completeJoin()
            } else {
                setup.start(
                    kind = ConnectionKind.HotspotJoin,
                    onBlocked = { reason ->
                        if (reason is BlockedReason.WifiDisabled) {
                            notice = "Turn on Wi-Fi to connect automatically to \"${invitation.ssid}\"."
                        } else {
                            manual = true
                        }
                    },
                    onReady = tryJoin
                )
            }
        }
    }

    // Grab the radio with WifiNetworkSpecifier as soon as Wi-Fi is ON once any OS settings panel is closed.
    androidx.compose.runtime.LaunchedEffect(invitation, setup.blocker, setup.pending, manual) {
        if (setup.blocker is BlockedReason.WifiDisabled && setup.pending == null && !joining && !manual) {
            while (!AndroidHotspotConnections.isWifiEnabled(context)) {
                delay(200L)
            }
            delay(250L)
            if (!joining) {
                notice = null
                manual = false
                setup.cancel()
                tryJoin()
            }
        }
    }

    ConnectionSetupRecovery(
        setup = setup,
        kind = ConnectionKind.HotspotJoin,
        onCancel = {
            cancelInFlightAutoJoin()
            onDismiss()
        }
    )
    AlertDialog(
        onDismissRequest = {
            cancelInFlightAutoJoin()
            onDismiss()
        },
        title = {
            Text(
                if (manual) "Join with Wi-Fi password"
                else "Fast-connecting to ${invitation.peerDisplayName.ifBlank { "Hotspot Share" }}"
            )
        },
        text = {
            Column(
                modifier = Modifier.verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(10.dp)
            ) {
                if (manual) {
                    HotspotCredentials(invitation.ssid, invitation.passphrase) { copyNotice = it }
                    copyNotice?.let { message ->
                        Text(message, Modifier.semantics { liveRegion = LiveRegionMode.Polite })
                    }
                    notice?.let { Text(it, Modifier.semantics { liveRegion = LiveRegionMode.Polite }) }
                    Text("1. Copy the password above.\n2. Join \"${invitation.ssid}\" in Wi-Fi settings.\n3. Return to Glide to connect.")
                    GlideIconAction(Icons.Default.Settings, "Open Wi-Fi settings", openManualWifiSettings)
                } else {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(12.dp)
                    ) {
                        CircularProgressIndicator(
                            modifier = Modifier.size(22.dp),
                            strokeWidth = 2.5.dp
                        )
                        Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                            Text(
                                notice ?: if (joining) {
                                    "Fast-connecting to \"${invitation.ssid}\"…"
                                } else {
                                    "Preparing Wi-Fi connection…"
                                }
                            )
                        }
                    }
                    TextButton(onClick = openManualWifiSettings) {
                        Text("Connect with Wi-Fi password instead")
                    }
                }
            }
        },
        confirmButton = {
            if (manual) {
                Button(enabled = !joining, onClick = checkManualConnection) { Text("Continue") }
            }
        },
        dismissButton = {
            TextButton(onClick = {
                cancelInFlightAutoJoin()
                onDismiss()
            }) { Text("Cancel") }
        }
    )
}
