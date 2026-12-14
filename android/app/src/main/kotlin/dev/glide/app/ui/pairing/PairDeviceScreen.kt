package dev.glide.app.ui.pairing

import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material.icons.filled.Computer
import androidx.compose.material.icons.filled.Devices
import androidx.compose.material.icons.filled.PhoneAndroid
import androidx.compose.material.icons.filled.QrCode2
import androidx.compose.material.icons.filled.QrCodeScanner
import androidx.compose.material.icons.filled.Security
import androidx.compose.material.icons.filled.Warning
import androidx.compose.material.icons.filled.WifiTethering
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import dev.glide.app.lan.LanPairOnlyState
import dev.glide.app.lan.PairReadyLanPeer
import dev.glide.app.qr.QrEncoder
import dev.glide.app.ui.components.GlideCompactTopBar
import dev.glide.designsystem.AdaptiveLayoutTokens
import dev.glide.designsystem.PrimaryButtonShape
import dev.glide.designsystem.glideHoverHand

/**
 * Unified QR-less Device Pairing Screen (`spake2-pin-v1` + offline Hotspot + QR fallback).
 * Supports Android <-> Android and Android <-> PC/Linux pairing with 6-digit PINs over TLS 1.3.
 */
@Composable
fun PairDeviceScreen(
    pairOnlyState: LanPairOnlyState,
    pairReadyPeers: List<PairReadyLanPeer>,
    onStartDiscovery: () -> Unit,
    onStopDiscovery: () -> Unit,
    onStartReadyWindow: (useOfflineHotspot: Boolean) -> Unit,
    onStopReadyWindow: () -> Unit,
    onPairWithPin: (host: String, port: Int, expectedPresenceId: String?, pin: String) -> Unit,
    onApprovePairing: () -> Unit,
    onDeclinePairing: () -> Unit,
    onResetState: () -> Unit,
    onOpenQrScanner: () -> Unit,
    onPairingComplete: () -> Unit,
    onBack: () -> Unit,
    modifier: Modifier = Modifier,
    needsLocalNetworkPermission: Boolean = false,
    onRequestLocalNetworkPermission: () -> Unit = {}
) {
    LaunchedEffect(needsLocalNetworkPermission) {
        if (!needsLocalNetworkPermission) {
            onStartDiscovery()
        }
    }

    DisposableEffect(Unit) {
        if (!needsLocalNetworkPermission) {
            onStartDiscovery()
        }
        onDispose {
            onStopDiscovery()
            onStopReadyWindow()
        }
    }

    var selectedPeerKey by rememberSaveable { mutableStateOf<String?>(null) }
    var peerPinInput by rememberSaveable { mutableStateOf("") }
    var showManualIp by rememberSaveable { mutableStateOf(false) }
    var manualHost by rememberSaveable { mutableStateOf("") }
    var manualPort by rememberSaveable { mutableStateOf("45847") }
    var manualPin by rememberSaveable { mutableStateOf("") }
    var showQrFallback by rememberSaveable { mutableStateOf(false) }

    val scrollState = rememberScrollState()
    val windowSizeClass = dev.glide.designsystem.LocalWindowSizeClass.current

    Box(
        modifier = modifier.fillMaxSize(),
        contentAlignment = Alignment.TopCenter
    ) {
        Column(
            modifier = Modifier
                .widthIn(max = AdaptiveLayoutTokens.MaxDetailPaneWidth)
                .fillMaxSize()
                .verticalScroll(scrollState)
                .padding(
                    horizontal = windowSizeClass.pageHorizontalPadding,
                    vertical = if (windowSizeClass.isCompactHeight) 8.dp else 16.dp
                ),
            verticalArrangement = Arrangement.spacedBy(16.dp)
        ) {
            GlideCompactTopBar(
                title = "Pair a device",
                onBack = onBack,
                backLabel = "Back to Home"
            )

            // Active verification / approval / completion / failure card
            when (pairOnlyState) {
                is LanPairOnlyState.TargetApproval,
                is LanPairOnlyState.InitiatorApproval -> {
                    val peerName = when (pairOnlyState) {
                        is LanPairOnlyState.TargetApproval -> pairOnlyState.peerName
                        is LanPairOnlyState.InitiatorApproval -> pairOnlyState.peerName
                    }
                    val fingerprintShort = when (pairOnlyState) {
                        is LanPairOnlyState.TargetApproval -> pairOnlyState.fingerprintShort
                        is LanPairOnlyState.InitiatorApproval -> pairOnlyState.fingerprintShort
                    }
                    Card(
                        shape = MaterialTheme.shapes.large,
                        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.primaryContainer),
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Column(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(20.dp),
                            verticalArrangement = Arrangement.spacedBy(12.dp)
                        ) {
                            Row(
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(10.dp)
                            ) {
                                Icon(
                                    imageVector = Icons.Default.Security,
                                    contentDescription = null,
                                    tint = MaterialTheme.colorScheme.onPrimaryContainer
                                )
                                Text(
                                    text = "Pair with $peerName?",
                                    style = MaterialTheme.typography.titleMedium,
                                    fontWeight = FontWeight.Bold,
                                    color = MaterialTheme.colorScheme.onPrimaryContainer
                                )
                            }
                            Text(
                                text = "This device will be saved so you can send files quickly without pairing again. Confirm you approve both screens.",
                                style = MaterialTheme.typography.bodyMedium,
                                color = MaterialTheme.colorScheme.onPrimaryContainer
                            )
                            Surface(
                                shape = MaterialTheme.shapes.small,
                                color = MaterialTheme.colorScheme.surface.copy(alpha = 0.75f)
                            ) {
                                Text(
                                    text = "Identity key: $fingerprintShort",
                                    style = MaterialTheme.typography.labelMedium.copy(fontFamily = FontFamily.Monospace),
                                    color = MaterialTheme.colorScheme.onSurface,
                                    modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp)
                                )
                            }
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(10.dp)
                            ) {
                                OutlinedButton(
                                    onClick = onDeclinePairing,
                                    shape = PrimaryButtonShape,
                                    modifier = Modifier
                                        .weight(1f)
                                        .heightIn(min = 48.dp)
                                ) {
                                    Text("Decline")
                                }
                                Button(
                                    onClick = onApprovePairing,
                                    shape = PrimaryButtonShape,
                                    modifier = Modifier
                                        .weight(1f)
                                        .heightIn(min = 48.dp)
                                ) {
                                    Text("Pair")
                                }
                            }
                        }
                    }
                }

                is LanPairOnlyState.Verifying -> {
                    Card(
                        shape = MaterialTheme.shapes.medium,
                        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant),
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(20.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(16.dp)
                        ) {
                            CircularProgressIndicator(modifier = Modifier.size(28.dp), strokeWidth = 3.dp)
                            Text(
                                text = "Verifying with ${pairOnlyState.peerName}...",
                                style = MaterialTheme.typography.titleSmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant
                            )
                        }
                    }
                }

                is LanPairOnlyState.Success -> {
                    Card(
                        shape = MaterialTheme.shapes.large,
                        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.primaryContainer),
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Column(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(20.dp),
                            verticalArrangement = Arrangement.spacedBy(12.dp)
                        ) {
                            Row(
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(10.dp)
                            ) {
                                Icon(
                                    imageVector = Icons.Default.CheckCircle,
                                    contentDescription = null,
                                    tint = MaterialTheme.colorScheme.primary
                                )
                                Text(
                                    text = "Paired with ${pairOnlyState.peerName}",
                                    style = MaterialTheme.typography.titleMedium,
                                    fontWeight = FontWeight.Bold,
                                    color = MaterialTheme.colorScheme.onPrimaryContainer
                                )
                            }
                            Text(
                                text = "${pairOnlyState.peerName} is now saved on Home for instant zero-QR transfers.",
                                style = MaterialTheme.typography.bodyMedium,
                                color = MaterialTheme.colorScheme.onPrimaryContainer
                            )
                            Button(
                                onClick = {
                                    onResetState()
                                    onPairingComplete()
                                },
                                shape = PrimaryButtonShape,
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .heightIn(min = 48.dp)
                            ) {
                                Text("Done")
                            }
                        }
                    }
                }

                is LanPairOnlyState.Failed -> {
                    Card(
                        shape = MaterialTheme.shapes.medium,
                        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.errorContainer),
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Column(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(16.dp),
                            verticalArrangement = Arrangement.spacedBy(10.dp)
                        ) {
                            Row(
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(10.dp)
                            ) {
                                Icon(
                                    imageVector = Icons.Default.Warning,
                                    contentDescription = null,
                                    tint = MaterialTheme.colorScheme.onErrorContainer
                                )
                                Text(
                                    text = pairOnlyState.message,
                                    style = MaterialTheme.typography.bodyMedium,
                                    color = MaterialTheme.colorScheme.onErrorContainer,
                                    modifier = Modifier.weight(1f)
                                )
                            }
                            OutlinedButton(
                                onClick = onResetState,
                                shape = PrimaryButtonShape,
                                modifier = Modifier.fillMaxWidth()
                            ) {
                                Text("Dismiss")
                            }
                        }
                    }
                }

                LanPairOnlyState.Idle,
                is LanPairOnlyState.TargetReady -> Unit
            }

            // Section 1: Nearby devices ready to pair (shown unless finished or awaiting human approval)
            if (pairOnlyState !is LanPairOnlyState.Success &&
                pairOnlyState !is LanPairOnlyState.TargetApproval &&
                pairOnlyState !is LanPairOnlyState.InitiatorApproval
            ) {
                Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    Text(
                        text = "Nearby devices ready to pair",
                        style = MaterialTheme.typography.titleMedium,
                        color = MaterialTheme.colorScheme.onSurface
                    )

                    if (needsLocalNetworkPermission) {
                        Card(
                            shape = MaterialTheme.shapes.medium,
                            colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.secondaryContainer),
                            modifier = Modifier.fillMaxWidth()
                        ) {
                            Column(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .padding(16.dp),
                                verticalArrangement = Arrangement.spacedBy(10.dp)
                            ) {
                                Text(
                                    text = "Local network permission needed",
                                    style = MaterialTheme.typography.titleSmall,
                                    fontWeight = FontWeight.SemiBold,
                                    color = MaterialTheme.colorScheme.onSecondaryContainer
                                )
                                Text(
                                    text = "Allow local network access so Glide can find nearby phones and PCs over Wi-Fi or Hotspot.",
                                    style = MaterialTheme.typography.bodyMedium,
                                    color = MaterialTheme.colorScheme.onSecondaryContainer
                                )
                                Button(
                                    onClick = onRequestLocalNetworkPermission,
                                    shape = PrimaryButtonShape,
                                    modifier = Modifier
                                        .fillMaxWidth()
                                        .heightIn(min = 48.dp)
                                ) {
                                    Text("Allow local network")
                                }
                            }
                        }
                    } else if (pairReadyPeers.isEmpty()) {
                        Card(
                            shape = MaterialTheme.shapes.medium,
                            colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant),
                            modifier = Modifier.fillMaxWidth()
                        ) {
                            Text(
                                text = "Open Pair a device on your other phone or PC and choose Show 6-digit code.",
                                style = MaterialTheme.typography.bodyMedium,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                modifier = Modifier.padding(16.dp)
                            )
                        }
                    } else {
                        pairReadyPeers.forEach { peer ->
                            val peerKey = peer.presenceId.ifBlank { "${peer.address}:${peer.port}" }
                            val isSelected = selectedPeerKey == peerKey
                            val icon = when (peer.deviceType.lowercase()) {
                                "desktop" -> Icons.Default.Computer
                                "phone", "tablet" -> Icons.Default.PhoneAndroid
                                else -> Icons.Default.Devices
                            }

                            Card(
                                onClick = {
                                    if (isSelected) {
                                        selectedPeerKey = null
                                    } else {
                                        selectedPeerKey = peerKey
                                        peerPinInput = ""
                                    }
                                },
                                shape = MaterialTheme.shapes.medium,
                                colors = CardDefaults.cardColors(
                                    containerColor = if (isSelected) {
                                        MaterialTheme.colorScheme.secondaryContainer
                                    } else {
                                        MaterialTheme.colorScheme.surfaceVariant
                                    }
                                ),
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .glideHoverHand()
                            ) {
                                Column(
                                    modifier = Modifier
                                        .fillMaxWidth()
                                        .padding(16.dp),
                                    verticalArrangement = Arrangement.spacedBy(12.dp)
                                ) {
                                    Row(
                                        verticalAlignment = Alignment.CenterVertically,
                                        horizontalArrangement = Arrangement.spacedBy(12.dp)
                                    ) {
                                        Icon(
                                            imageVector = icon,
                                            contentDescription = null,
                                            tint = MaterialTheme.colorScheme.primary
                                        )
                                        Column(modifier = Modifier.weight(1f)) {
                                            Text(
                                                text = peer.displayName,
                                                style = MaterialTheme.typography.titleSmall,
                                                maxLines = 1,
                                                overflow = TextOverflow.Ellipsis
                                            )
                                            Text(
                                                text = "${peer.address}:${peer.port} · Ready to pair",
                                                style = MaterialTheme.typography.bodySmall,
                                                color = MaterialTheme.colorScheme.onSurfaceVariant
                                            )
                                        }
                                    }

                                    if (isSelected) {
                                        OutlinedTextField(
                                            value = peerPinInput,
                                            onValueChange = { raw ->
                                                peerPinInput = raw.filter { it in '0'..'9' }.take(6)
                                            },
                                            label = { Text("6-digit code shown on ${peer.displayName}") },
                                            singleLine = true,
                                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                            modifier = Modifier.fillMaxWidth()
                                        )
                                        Button(
                                            onClick = {
                                                onPairWithPin(peer.address, peer.port, peer.presenceId, peerPinInput)
                                            },
                                            enabled = peerPinInput.length == 6 && pairOnlyState !is LanPairOnlyState.Verifying,
                                            shape = PrimaryButtonShape,
                                            modifier = Modifier
                                                .fillMaxWidth()
                                                .heightIn(min = 48.dp)
                                        ) {
                                            Text("Pair")
                                        }
                                    }
                                }
                            }
                        }
                    }

                    TextButton(onClick = { showManualIp = !showManualIp }) {
                        Text(if (showManualIp) "Hide manual IP pairing" else "Enter IP address & code manually")
                    }

                    if (showManualIp) {
                        Card(
                            shape = MaterialTheme.shapes.medium,
                            colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant),
                            modifier = Modifier.fillMaxWidth()
                        ) {
                            Column(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .padding(16.dp),
                                verticalArrangement = Arrangement.spacedBy(10.dp)
                            ) {
                                OutlinedTextField(
                                    value = manualHost,
                                    onValueChange = { manualHost = it.trim() },
                                    label = { Text("Host IP (e.g. 192.168.43.1 or 192.168.1.50)") },
                                    singleLine = true,
                                    modifier = Modifier.fillMaxWidth()
                                )
                                OutlinedTextField(
                                    value = manualPort,
                                    onValueChange = { raw -> manualPort = raw.filter { it in '0'..'9' }.take(5) },
                                    label = { Text("Port") },
                                    singleLine = true,
                                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                    modifier = Modifier.fillMaxWidth()
                                )
                                OutlinedTextField(
                                    value = manualPin,
                                    onValueChange = { raw -> manualPin = raw.filter { it in '0'..'9' }.take(6) },
                                    label = { Text("6-digit code") },
                                    singleLine = true,
                                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                    modifier = Modifier.fillMaxWidth()
                                )
                                Button(
                                    onClick = {
                                        val parsedPort = manualPort.toIntOrNull()?.takeIf { it in 1..65535 } ?: 45847
                                        onPairWithPin(manualHost, parsedPort, null, manualPin)
                                    },
                                    enabled = manualHost.isNotBlank() &&
                                        manualPin.length == 6 &&
                                        pairOnlyState !is LanPairOnlyState.Verifying,
                                    shape = PrimaryButtonShape,
                                    modifier = Modifier
                                        .fillMaxWidth()
                                        .heightIn(min = 48.dp)
                                ) {
                                    Text("Pair")
                                }
                            }
                        }
                    }
                }

                HorizontalDivider()

                // Section 2: Make this phone discoverable
                Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    Text(
                        text = "Make this phone discoverable",
                        style = MaterialTheme.typography.titleMedium,
                        color = MaterialTheme.colorScheme.onSurface
                    )

                    if (pairOnlyState is LanPairOnlyState.TargetReady) {
                        Card(
                            shape = MaterialTheme.shapes.large,
                            colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.secondaryContainer),
                            modifier = Modifier.fillMaxWidth()
                        ) {
                            Column(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .padding(20.dp),
                                horizontalAlignment = Alignment.CenterHorizontally,
                                verticalArrangement = Arrangement.spacedBy(12.dp)
                            ) {
                                Text(
                                    text = "Enter this code on the other device",
                                    style = MaterialTheme.typography.titleSmall,
                                    color = MaterialTheme.colorScheme.onSecondaryContainer
                                )

                                Text(
                                    text = pairOnlyState.formattedPin,
                                    style = MaterialTheme.typography.displaySmall.copy(
                                        fontFamily = FontFamily.Monospace,
                                        fontWeight = FontWeight.Bold,
                                        letterSpacing = 4.sp
                                    ),
                                    color = MaterialTheme.colorScheme.onSecondaryContainer,
                                    textAlign = TextAlign.Center
                                )

                                Text(
                                    text = "${pairOnlyState.secondsRemaining}s remaining · ${pairOnlyState.endpointsSummary}",
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSecondaryContainer,
                                    textAlign = TextAlign.Center
                                )

                                if (!pairOnlyState.statusNotice.isNullOrBlank()) {
                                    Surface(
                                        shape = MaterialTheme.shapes.small,
                                        color = MaterialTheme.colorScheme.errorContainer,
                                        modifier = Modifier.fillMaxWidth()
                                    ) {
                                        Text(
                                            text = pairOnlyState.statusNotice,
                                            style = MaterialTheme.typography.bodySmall,
                                            color = MaterialTheme.colorScheme.onErrorContainer,
                                            textAlign = TextAlign.Center,
                                            modifier = Modifier.padding(10.dp)
                                        )
                                    }
                                }

                                if (!pairOnlyState.hotspotSsid.isNullOrBlank() &&
                                    !pairOnlyState.hotspotPassphrase.isNullOrBlank()
                                ) {
                                    Surface(
                                        shape = MaterialTheme.shapes.medium,
                                        color = MaterialTheme.colorScheme.surface.copy(alpha = 0.9f),
                                        modifier = Modifier.fillMaxWidth()
                                    ) {
                                        Column(
                                            modifier = Modifier.padding(12.dp),
                                            verticalArrangement = Arrangement.spacedBy(4.dp)
                                        ) {
                                            Row(
                                                verticalAlignment = Alignment.CenterVertically,
                                                horizontalArrangement = Arrangement.spacedBy(6.dp)
                                            ) {
                                                Icon(
                                                    imageVector = Icons.Default.WifiTethering,
                                                    contentDescription = null,
                                                    modifier = Modifier.size(18.dp),
                                                    tint = MaterialTheme.colorScheme.primary
                                                )
                                                Text(
                                                    text = "Offline Hotspot active",
                                                    style = MaterialTheme.typography.labelLarge
                                                )
                                            }
                                            Text(
                                                text = "Network: ${pairOnlyState.hotspotSsid}",
                                                style = MaterialTheme.typography.bodySmall.copy(fontFamily = FontFamily.Monospace)
                                            )
                                            Text(
                                                text = "Password: ${pairOnlyState.hotspotPassphrase}",
                                                style = MaterialTheme.typography.bodySmall.copy(fontFamily = FontFamily.Monospace)
                                            )
                                        }
                                    }
                                }

                                TextButton(onClick = { showQrFallback = !showQrFallback }) {
                                    Icon(
                                        imageVector = Icons.Default.QrCode2,
                                        contentDescription = null,
                                        modifier = Modifier.size(18.dp)
                                    )
                                    Spacer(modifier = Modifier.size(6.dp))
                                    Text(if (showQrFallback) "Hide QR code" else "Show QR code instead")
                                }

                                if (showQrFallback) {
                                    val qrBitmap = remember(pairOnlyState.qrInvitationUri) {
                                        runCatching { QrEncoder.encodeToBitmap(pairOnlyState.qrInvitationUri, 440) }.getOrNull()
                                    }
                                    if (qrBitmap != null) {
                                        Box(
                                            modifier = Modifier
                                                .background(Color.White, RoundedCornerShape(12.dp))
                                                .padding(12.dp)
                                        ) {
                                            Image(
                                                bitmap = qrBitmap.asImageBitmap(),
                                                contentDescription = "Pairing QR code",
                                                modifier = Modifier.size(200.dp)
                                            )
                                        }
                                    }
                                }

                                OutlinedButton(
                                    onClick = {
                                        showQrFallback = false
                                        onStopReadyWindow()
                                    },
                                    shape = PrimaryButtonShape,
                                    modifier = Modifier.fillMaxWidth()
                                ) {
                                    Text("Cancel")
                                }
                            }
                        }
                    } else {
                        Button(
                            onClick = { onStartReadyWindow(false) },
                            shape = PrimaryButtonShape,
                            modifier = Modifier
                                .fillMaxWidth()
                                .heightIn(min = 48.dp)
                        ) {
                            Text("Show 6-digit code")
                        }

                        OutlinedButton(
                            onClick = { onStartReadyWindow(true) },
                            shape = PrimaryButtonShape,
                            modifier = Modifier
                                .fillMaxWidth()
                                .heightIn(min = 48.dp)
                        ) {
                            Icon(
                                imageVector = Icons.Default.WifiTethering,
                                contentDescription = null,
                                modifier = Modifier.size(18.dp)
                            )
                            Spacer(modifier = Modifier.size(8.dp))
                            Text("Pair offline via Hotspot")
                        }
                    }
                }

                HorizontalDivider()

                // Secondary fallback: QR scanner
                OutlinedButton(
                    onClick = onOpenQrScanner,
                    shape = PrimaryButtonShape,
                    modifier = Modifier
                        .fillMaxWidth()
                        .heightIn(min = 48.dp)
                ) {
                    Icon(
                        imageVector = Icons.Default.QrCodeScanner,
                        contentDescription = null,
                        modifier = Modifier.size(18.dp)
                    )
                    Spacer(modifier = Modifier.size(8.dp))
                    Text("Scan QR code instead")
                }

                Spacer(modifier = Modifier.height(12.dp))
            }
        }
    }
}
