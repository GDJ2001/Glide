package dev.glide.app.ui.pairing

import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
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
import androidx.compose.material3.SegmentedButton
import androidx.compose.material3.SegmentedButtonDefaults
import androidx.compose.material3.SingleChoiceSegmentedButtonRow
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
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
import dev.glide.core.pairing.GlideHotspotBridgeCodec
import dev.glide.designsystem.AdaptiveLayoutTokens
import dev.glide.designsystem.PrimaryButtonShape
import dev.glide.designsystem.glideHoverHand
import dev.glide.transport.lan.discovery.DiscoveredHotspotHost
import dev.glide.transport.lan.network.AndroidActiveWifiSnapshot
import dev.glide.transport.lan.network.DiscoveredPcHotspot

private const val MODE_ROUTER_LAN = 0
private const val MODE_SUPER_GLIDE = 1

/**
 * Decoupled Device Pairing Screen separating:
 * - Tab 0 (`Wi-Fi & Ethernet`): shared Wi-Fi router or Ethernet LAN pairing only.
 * - Tab 1 (`Hotspot Share`): direct high-speed wireless device link with zero router needed,
 *   BLE zero-location discovery, Wi-Fi tier & suitability card, and inline 6-digit code entry.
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
    onRequestLocalNetworkPermission: () -> Unit = {},
    pcHotspots: List<DiscoveredPcHotspot> = emptyList(),
    activePcBridgeSsid: String? = null,
    activeHostedHotspotSsid: String? = null,
    pcBridgeStatus: String? = null,
    isJoiningPcHotspot: Boolean = false,
    onScanPcHotspots: () -> Unit = {},
    onJoinPcHotspot: (String) -> Unit = {},
    onDisconnectPcHotspot: () -> Unit = {},
    onStopHostedHotspot: () -> Unit = {},
    nearbyBleHotspots: List<DiscoveredHotspotHost> = emptyList(),
    isConnectingBleHotspot: Boolean = false,
    bleHotspotNotice: String? = null,
    onSelectBleHotspot: ((DiscoveredHotspotHost) -> Unit)? = null,
    isPersonalHotspotActive: Boolean = false,
    wifiSnapshot: AndroidActiveWifiSnapshot? = null,
    onOpenWifiSettings: () -> Unit = {}
) {
    var selectedMode by rememberSaveable {
        mutableIntStateOf(if (isPersonalHotspotActive || !activePcBridgeSsid.isNullOrBlank()) MODE_SUPER_GLIDE else MODE_ROUTER_LAN)
    }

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

            // Independent top-level switcher: Wi-Fi & Ethernet vs. Hotspot Share
            SingleChoiceSegmentedButtonRow(modifier = Modifier.fillMaxWidth()) {
                SegmentedButton(
                    selected = selectedMode == MODE_ROUTER_LAN,
                    onClick = { selectedMode = MODE_ROUTER_LAN },
                    shape = SegmentedButtonDefaults.itemShape(index = 0, count = 2),
                    icon = {},
                    contentPadding = PaddingValues(horizontal = 8.dp, vertical = 0.dp)
                ) {
                    Text(
                        text = "Wi-Fi & Ethernet",
                        maxLines = 1,
                        softWrap = false,
                        overflow = TextOverflow.Ellipsis,
                        style = MaterialTheme.typography.labelLarge
                    )
                }
                SegmentedButton(
                    selected = selectedMode == MODE_SUPER_GLIDE,
                    onClick = { selectedMode = MODE_SUPER_GLIDE },
                    shape = SegmentedButtonDefaults.itemShape(index = 1, count = 2),
                    icon = {},
                    contentPadding = PaddingValues(horizontal = 8.dp, vertical = 0.dp)
                ) {
                    Text(
                        text = "Hotspot Share",
                        maxLines = 1,
                        softWrap = false,
                        overflow = TextOverflow.Ellipsis,
                        style = MaterialTheme.typography.labelLarge
                    )
                }
            }

            // Shared active pairing state banners (approval/verifying/success/failed)
            PairingOutcomeBanner(
                pairOnlyState = pairOnlyState,
                onApprovePairing = onApprovePairing,
                onDeclinePairing = onDeclinePairing,
                onResetState = onResetState,
                onPairingComplete = onPairingComplete
            )

            if (selectedMode == MODE_ROUTER_LAN) {
                RouterLanPairSection(
                    pairOnlyState = pairOnlyState,
                    pairReadyPeers = pairReadyPeers,
                    needsLocalNetworkPermission = needsLocalNetworkPermission,
                    onRequestLocalNetworkPermission = onRequestLocalNetworkPermission,
                    onStartReadyWindow = { onStartReadyWindow(false) },
                    onStopReadyWindow = onStopReadyWindow,
                    onPairWithPin = onPairWithPin,
                    onOpenQrScanner = onOpenQrScanner
                )
            } else {
                SuperGlideSection(
                    pairOnlyState = pairOnlyState,
                    pairReadyPeers = pairReadyPeers,
                    pcHotspots = pcHotspots,
                    activePcBridgeSsid = activePcBridgeSsid,
                    activeHostedHotspotSsid = activeHostedHotspotSsid,
                    pcBridgeStatus = pcBridgeStatus,
                    isJoiningPcHotspot = isJoiningPcHotspot,
                    isPersonalHotspotActive = isPersonalHotspotActive,
                    wifiSnapshot = wifiSnapshot,
                    onScanPcHotspots = onScanPcHotspots,
                    onJoinPcHotspot = onJoinPcHotspot,
                    onDisconnectPcHotspot = onDisconnectPcHotspot,
                    onStopHostedHotspot = onStopHostedHotspot,
                    nearbyBleHotspots = nearbyBleHotspots,
                    isConnectingBleHotspot = isConnectingBleHotspot,
                    bleHotspotNotice = bleHotspotNotice,
                    onSelectBleHotspot = onSelectBleHotspot,
                    onStartHostCode = { onStartReadyWindow(true) },
                    onStartExistingLinkCode = { onStartReadyWindow(false) },
                    onStopReadyWindow = onStopReadyWindow,
                    onPairWithPin = onPairWithPin,
                    onOpenQrScanner = onOpenQrScanner,
                    onOpenWifiSettings = onOpenWifiSettings
                )
            }

            Spacer(modifier = Modifier.height(12.dp))
        }
    }
}

@Composable
private fun RouterLanPairSection(
    pairOnlyState: LanPairOnlyState,
    pairReadyPeers: List<PairReadyLanPeer>,
    needsLocalNetworkPermission: Boolean,
    onRequestLocalNetworkPermission: () -> Unit,
    onStartReadyWindow: () -> Unit,
    onStopReadyWindow: () -> Unit,
    onPairWithPin: (host: String, port: Int, expectedPresenceId: String?, pin: String) -> Unit,
    onOpenQrScanner: () -> Unit
) {
    var showManualIp by rememberSaveable { mutableStateOf(false) }
    var manualHost by rememberSaveable { mutableStateOf("") }
    var manualPort by rememberSaveable { mutableStateOf("45847") }
    var manualPin by rememberSaveable { mutableStateOf("") }
    var showQrFallback by rememberSaveable { mutableStateOf(false) }

    Column(verticalArrangement = Arrangement.spacedBy(14.dp)) {
        Card(
            shape = MaterialTheme.shapes.medium,
            colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant),
            modifier = Modifier.fillMaxWidth()
        ) {
            Text(
                text = "For phones and PCs connected to the same Wi-Fi router or Ethernet network only. No router nearby? Switch to Hotspot Share above.",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(14.dp)
            )
        }

        if (pairOnlyState !is LanPairOnlyState.Success &&
            pairOnlyState !is LanPairOnlyState.TargetApproval &&
            pairOnlyState !is LanPairOnlyState.InitiatorApproval
        ) {
            Text(
                text = "Devices on this Wi-Fi or Ethernet network",
                style = MaterialTheme.typography.titleMedium,
                color = MaterialTheme.colorScheme.onSurface
            )

            if (needsLocalNetworkPermission) {
                PermissionCard(
                    title = "Local network permission needed",
                    body = "Allow local network access so Glide can find nearby phones and PCs on your Wi-Fi router.",
                    onAllow = onRequestLocalNetworkPermission
                )
            } else if (pairReadyPeers.isEmpty()) {
                EmptyInfoCard("Open Pair a device on your other phone or PC and choose Show 6-digit code.")
            } else {
                pairReadyPeers.forEach { peer ->
                    InlinePinPeerCard(
                        peer = peer,
                        isVerifying = pairOnlyState is LanPairOnlyState.Verifying,
                        onPair = { pin -> onPairWithPin(peer.address, peer.port, peer.presenceId, pin) }
                    )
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
                        modifier = Modifier.fillMaxWidth().padding(16.dp),
                        verticalArrangement = Arrangement.spacedBy(10.dp)
                    ) {
                        OutlinedTextField(
                            value = manualHost,
                            onValueChange = { manualHost = it.trim() },
                            label = { Text("Host IP (e.g. 192.168.1.50)") },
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
                            enabled = manualHost.isNotBlank() && manualPin.length == 6 && pairOnlyState !is LanPairOnlyState.Verifying,
                            shape = PrimaryButtonShape,
                            modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
                        ) { Text("Pair") }
                    }
                }
            }

            HorizontalDivider()

            if (pairOnlyState is LanPairOnlyState.TargetReady && pairOnlyState.hotspotSsid.isNullOrBlank()) {
                OwnCodeCard(
                    pairOnlyState = pairOnlyState,
                    showQrFallback = showQrFallback,
                    onToggleQr = { showQrFallback = !showQrFallback },
                    onStop = {
                        showQrFallback = false
                        onStopReadyWindow()
                    },
                    isSuperGlide = false
                )
            } else {
                Button(
                    onClick = onStartReadyWindow,
                    shape = PrimaryButtonShape,
                    modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
                ) { Text("Show 6-digit code") }
            }

            OutlinedButton(
                onClick = onOpenQrScanner,
                shape = PrimaryButtonShape,
                modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
            ) {
                Icon(Icons.Default.QrCodeScanner, contentDescription = null, modifier = Modifier.size(18.dp))
                Spacer(Modifier.size(8.dp))
                Text("Scan QR code instead")
            }
        }
    }
}

@Composable
private fun SuperGlideSection(
    pairOnlyState: LanPairOnlyState,
    pairReadyPeers: List<PairReadyLanPeer>,
    pcHotspots: List<DiscoveredPcHotspot>,
    activePcBridgeSsid: String?,
    activeHostedHotspotSsid: String? = null,
    pcBridgeStatus: String?,
    isJoiningPcHotspot: Boolean,
    isPersonalHotspotActive: Boolean,
    wifiSnapshot: AndroidActiveWifiSnapshot?,
    onScanPcHotspots: () -> Unit,
    onJoinPcHotspot: (String) -> Unit,
    onDisconnectPcHotspot: () -> Unit,
    onStopHostedHotspot: () -> Unit = {},
    nearbyBleHotspots: List<DiscoveredHotspotHost>,
    isConnectingBleHotspot: Boolean,
    bleHotspotNotice: String?,
    onSelectBleHotspot: ((DiscoveredHotspotHost) -> Unit)?,
    onStartHostCode: () -> Unit,
    onStartExistingLinkCode: () -> Unit,
    onStopReadyWindow: () -> Unit,
    onPairWithPin: (host: String, port: Int, expectedPresenceId: String?, pin: String) -> Unit,
    onOpenQrScanner: () -> Unit,
    onOpenWifiSettings: () -> Unit
) {
    var showQrFallback by rememberSaveable { mutableStateOf(true) }

    Column(verticalArrangement = Arrangement.spacedBy(14.dp)) {
        // Wi-Fi capability & suitability card
        Card(
            shape = MaterialTheme.shapes.medium,
            colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant),
            modifier = Modifier.fillMaxWidth()
        ) {
            Column(
                modifier = Modifier.fillMaxWidth().padding(14.dp),
                verticalArrangement = Arrangement.spacedBy(4.dp)
            ) {
                Text(
                    text = "Hotspot Share — Direct High-Speed Link",
                    style = MaterialTheme.typography.titleSmall,
                    fontWeight = FontWeight.SemiBold,
                    color = MaterialTheme.colorScheme.onSurface
                )
                Text(
                    text = wifiSnapshot?.assessment?.adapterCapabilityLabel
                        ?.takeUnless { it == "Wi-Fi capability unavailable" }
                        ?: "Turn on Wi-Fi to inspect device capability and link speed.",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
                if (wifiSnapshot != null && wifiSnapshot.frequencyMhz > 0) {
                    val rate = maxOf(wifiSnapshot.rxRateMbps, wifiSnapshot.txRateMbps)
                    Text(
                        text = wifiSnapshot.assessment.formatCompactSummary(wifiSnapshot.band, rate),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurface
                    )
                    Text(
                        text = wifiSnapshot.assessment.suitabilityBadge,
                        style = MaterialTheme.typography.labelMedium,
                        color = MaterialTheme.colorScheme.primary
                    )
                    Text(
                        text = wifiSnapshot.assessment.suitabilityGuidance,
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
            }
        }

        if (isPersonalHotspotActive && pairOnlyState is LanPairOnlyState.Idle && activeHostedHotspotSsid.isNullOrBlank()) {
            Card(
                shape = MaterialTheme.shapes.medium,
                colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.secondaryContainer),
                modifier = Modifier.fillMaxWidth()
            ) {
                Column(
                    modifier = Modifier.fillMaxWidth().padding(14.dp),
                    verticalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    Text(
                        text = "Hotspot Share active on this phone",
                        style = MaterialTheme.typography.titleSmall,
                        color = MaterialTheme.colorScheme.onSecondaryContainer
                    )
                    Text(
                        text = "Connect your PC to this phone's wireless link, then tap Show my 6-digit code below.",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSecondaryContainer
                    )
                    Button(
                        onClick = onStartExistingLinkCode,
                        shape = PrimaryButtonShape,
                        modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
                    ) { Text("Show my 6-digit code") }
                }
            }
        }

        if (!activeHostedHotspotSsid.isNullOrBlank() && pairOnlyState !is LanPairOnlyState.TargetReady) {
            Card(
                shape = MaterialTheme.shapes.medium,
                colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.secondaryContainer),
                modifier = Modifier.fillMaxWidth()
            ) {
                Row(
                    modifier = Modifier.fillMaxWidth().padding(14.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.SpaceBetween
                ) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text(
                            text = "Hotspot Share active on this phone",
                            style = MaterialTheme.typography.titleSmall,
                            color = MaterialTheme.colorScheme.onSecondaryContainer
                        )
                        Text(
                            text = "Ready for transfers on $activeHostedHotspotSsid",
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSecondaryContainer
                        )
                    }
                    OutlinedButton(onClick = onStopHostedHotspot) {
                        Text("Stop")
                    }
                }
            }
        }

        if (pairOnlyState is LanPairOnlyState.TargetReady) {
            OwnCodeCard(
                pairOnlyState = pairOnlyState,
                showQrFallback = showQrFallback,
                onToggleQr = { showQrFallback = !showQrFallback },
                onStop = {
                    showQrFallback = false
                    onStopReadyWindow()
                },
                isSuperGlide = true
            )
        } else {
            Button(
                onClick = onStartHostCode,
                shape = PrimaryButtonShape,
                modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
            ) {
                Icon(Icons.Default.WifiTethering, contentDescription = null, modifier = Modifier.size(18.dp))
                Spacer(Modifier.size(8.dp))
                Text("Start Hotspot Share on this phone")
            }
        }

        if (!activePcBridgeSsid.isNullOrBlank()) {
            Card(
                shape = MaterialTheme.shapes.medium,
                colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.secondaryContainer),
                modifier = Modifier.fillMaxWidth()
            ) {
                Row(
                    modifier = Modifier.fillMaxWidth().padding(14.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.SpaceBetween
                ) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text(
                            text = "Connected via Hotspot Share",
                            style = MaterialTheme.typography.titleSmall,
                            color = MaterialTheme.colorScheme.onSecondaryContainer
                        )
                        Text(
                            text = pcBridgeStatus ?: activePcBridgeSsid,
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSecondaryContainer
                        )
                    }
                    OutlinedButton(onClick = onDisconnectPcHotspot) {
                        Text("Disconnect")
                    }
                }
            }
        }

        if (pairReadyPeers.isNotEmpty()) {
            Text(
                text = "Devices on Hotspot Share",
                style = MaterialTheme.typography.titleMedium,
                color = MaterialTheme.colorScheme.onSurface
            )
            pairReadyPeers.forEach { peer ->
                InlinePinPeerCard(
                    peer = peer,
                    isVerifying = pairOnlyState is LanPairOnlyState.Verifying,
                    onPair = { pin -> onPairWithPin(peer.address, peer.port, peer.presenceId, pin) }
                )
            }
        }

        val bleSlugs = remember(nearbyBleHotspots) {
            nearbyBleHotspots.map { GlideHotspotBridgeCodec.sanitizeHostSlug(it.senderName, fallback = "Phone").lowercase() }.toSet()
        }
        val otherPcHotspots = pcHotspots.filterNot { pc ->
            (!activePcBridgeSsid.isNullOrBlank() && pc.ssid.equals(activePcBridgeSsid, ignoreCase = true)) ||
                bleSlugs.any { slug ->
                    val pcSlug = pc.hostDisplayName.lowercase()
                    slug == pcSlug || (slug.length >= 4 && pcSlug.startsWith(slug)) || (pcSlug.length >= 4 && slug.startsWith(pcSlug))
                }
        }
        val hasNearbyHotspotDevices = (nearbyBleHotspots.isNotEmpty() && onSelectBleHotspot != null) || otherPcHotspots.isNotEmpty()
        if (hasNearbyHotspotDevices) {
            Text(
                text = "Nearby Hotspot Share devices",
                style = MaterialTheme.typography.titleMedium,
                color = MaterialTheme.colorScheme.onSurface
            )
            nearbyBleHotspots.forEach { ble ->
                if (onSelectBleHotspot != null) {
                    Card(
                        shape = MaterialTheme.shapes.medium,
                        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant),
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth().padding(14.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.SpaceBetween
                        ) {
                            Column(modifier = Modifier.weight(1f)) {
                                Text(
                                    text = ble.senderName,
                                    style = MaterialTheme.typography.titleSmall,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                                Text(
                                    text = "Hotspot Share · Instant fast connect · No password",
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant
                                )
                            }
                            Spacer(Modifier.width(8.dp))
                            Button(
                                onClick = { onSelectBleHotspot(ble) },
                                enabled = !isConnectingBleHotspot && !isJoiningPcHotspot,
                                shape = PrimaryButtonShape
                            ) {
                                if (isConnectingBleHotspot) {
                                    CircularProgressIndicator(
                                        modifier = Modifier.size(16.dp),
                                        strokeWidth = 2.dp
                                    )
                                } else {
                                    Text("Fast connect")
                                }
                            }
                        }
                    }
                }
            }
            otherPcHotspots.forEach { pc ->
                Card(
                    shape = MaterialTheme.shapes.medium,
                    colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant),
                    modifier = Modifier.fillMaxWidth()
                ) {
                    Row(
                        modifier = Modifier.fillMaxWidth().padding(14.dp),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.SpaceBetween
                    ) {
                        Column(modifier = Modifier.weight(1f)) {
                            Text(
                                text = pc.hostDisplayName,
                                style = MaterialTheme.typography.titleSmall,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                            Text(
                                text = listOfNotNull(
                                    "Hotspot Share · Fast connect",
                                    pc.bandLabel.takeIf { it.isNotBlank() && !it.equals("Hotspot Share", ignoreCase = true) },
                                    "${pc.signalPercent}%"
                                ).joinToString(" · "),
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant
                            )
                        }
                        Spacer(Modifier.width(8.dp))
                        Button(
                            onClick = { onJoinPcHotspot(pc.ssid) },
                            enabled = !isJoiningPcHotspot && !isConnectingBleHotspot,
                            shape = PrimaryButtonShape
                        ) {
                            Text(if (isJoiningPcHotspot) "Joining…" else "Fast connect")
                        }
                    }
                }
            }
        }

        bleHotspotNotice?.let { notice ->
            Text(
                text = notice,
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.error
            )
        }

        if (activePcBridgeSsid.isNullOrBlank()) {
            pcBridgeStatus?.let { notice ->
                Text(
                    text = notice,
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }
        }

        OutlinedButton(
            onClick = onScanPcHotspots,
            enabled = !isJoiningPcHotspot && !isConnectingBleHotspot,
            shape = PrimaryButtonShape,
            modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
        ) {
            Icon(Icons.Default.WifiTethering, contentDescription = null, modifier = Modifier.size(18.dp))
            Spacer(Modifier.size(8.dp))
            Text("Find & fast-connect Hotspot Share")
        }

        OutlinedButton(
            onClick = onOpenWifiSettings,
            shape = PrimaryButtonShape,
            modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
        ) {
            Text("Open Wi-Fi settings")
        }

        OutlinedButton(
            onClick = onOpenQrScanner,
            shape = PrimaryButtonShape,
            modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
        ) {
            Icon(Icons.Default.QrCodeScanner, contentDescription = null, modifier = Modifier.size(18.dp))
            Spacer(Modifier.size(8.dp))
            Text("Scan Hotspot Share or pairing QR")
        }
    }
}

@Composable
private fun InlinePinPeerCard(
    peer: PairReadyLanPeer,
    isVerifying: Boolean,
    onPair: (String) -> Unit
) {
    var pinInput by rememberSaveable(peer.presenceId, peer.address, peer.port) { mutableStateOf("") }
    val icon = when (peer.deviceType.lowercase()) {
        "desktop" -> Icons.Default.Computer
        "phone", "tablet" -> Icons.Default.PhoneAndroid
        else -> Icons.Default.Devices
    }

    Card(
        shape = MaterialTheme.shapes.medium,
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant),
        modifier = Modifier.fillMaxWidth().glideHoverHand()
    ) {
        Column(
            modifier = Modifier.fillMaxWidth().padding(14.dp),
            verticalArrangement = Arrangement.spacedBy(10.dp)
        ) {
            Row(
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(12.dp)
            ) {
                Icon(imageVector = icon, contentDescription = null, tint = MaterialTheme.colorScheme.primary)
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
            Row(
                modifier = Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                OutlinedTextField(
                    value = pinInput,
                    onValueChange = { raw -> pinInput = raw.filter { it in '0'..'9' }.take(6) },
                    label = { Text("6-digit code") },
                    singleLine = true,
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                    modifier = Modifier.weight(1f)
                )
                Button(
                    onClick = { onPair(pinInput) },
                    enabled = pinInput.length == 6 && !isVerifying,
                    shape = PrimaryButtonShape,
                    modifier = Modifier.heightIn(min = 52.dp)
                ) {
                    Text("Pair")
                }
            }
        }
    }
}

@Composable
private fun OwnCodeCard(
    pairOnlyState: LanPairOnlyState.TargetReady,
    showQrFallback: Boolean,
    onToggleQr: () -> Unit,
    onStop: () -> Unit,
    isSuperGlide: Boolean
) {
    Card(
        shape = MaterialTheme.shapes.large,
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.secondaryContainer),
        modifier = Modifier.fillMaxWidth()
    ) {
        Column(
            modifier = Modifier.fillMaxWidth().padding(20.dp),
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
            if (!pairOnlyState.hotspotSsid.isNullOrBlank() && !pairOnlyState.hotspotPassphrase.isNullOrBlank()) {
                var showManualWifiPassword by rememberSaveable(pairOnlyState.hotspotSsid) {
                    mutableStateOf(false)
                }
                Text(
                    text = "Fast connect ready — join from your other device's Hotspot Share screen (no password needed).",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSecondaryContainer,
                    textAlign = TextAlign.Center
                )
                TextButton(onClick = { showManualWifiPassword = !showManualWifiPassword }) {
                    Text(
                        if (showManualWifiPassword) "Hide Wi-Fi password"
                        else "Need Wi-Fi password? Show manual details"
                    )
                }
                if (showManualWifiPassword) {
                    Surface(
                        shape = MaterialTheme.shapes.medium,
                        color = MaterialTheme.colorScheme.surface.copy(alpha = 0.9f),
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Column(
                            modifier = Modifier.padding(12.dp),
                            verticalArrangement = Arrangement.spacedBy(4.dp)
                        ) {
                            Text(
                                text = if (isSuperGlide) "Hotspot Share manual Wi-Fi details" else "Direct link details",
                                style = MaterialTheme.typography.labelLarge
                            )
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
            }
            TextButton(onClick = onToggleQr) {
                Icon(Icons.Default.QrCode2, contentDescription = null, modifier = Modifier.size(18.dp))
                Spacer(Modifier.size(6.dp))
                Text(if (showQrFallback) "Hide QR code" else "Show QR code instead")
            }
            if (showQrFallback) {
                val qrBitmap = remember(pairOnlyState.qrInvitationUri) {
                    runCatching { QrEncoder.encodeToBitmap(pairOnlyState.qrInvitationUri, 440) }.getOrNull()
                }
                if (qrBitmap != null) {
                    Box(
                        modifier = Modifier.background(Color.White, RoundedCornerShape(12.dp)).padding(12.dp)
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
                onClick = onStop,
                shape = PrimaryButtonShape,
                modifier = Modifier.fillMaxWidth()
            ) { Text("Cancel") }
        }
    }
}

@Composable
private fun PairingOutcomeBanner(
    pairOnlyState: LanPairOnlyState,
    onApprovePairing: () -> Unit,
    onDeclinePairing: () -> Unit,
    onResetState: () -> Unit,
    onPairingComplete: () -> Unit
) {
    when (pairOnlyState) {
        is LanPairOnlyState.TargetApproval,
        is LanPairOnlyState.InitiatorApproval -> {
            val peerName = if (pairOnlyState is LanPairOnlyState.TargetApproval) pairOnlyState.peerName
            else (pairOnlyState as LanPairOnlyState.InitiatorApproval).peerName
            val fingerprintShort = if (pairOnlyState is LanPairOnlyState.TargetApproval) pairOnlyState.fingerprintShort
            else (pairOnlyState as LanPairOnlyState.InitiatorApproval).fingerprintShort
            Card(
                shape = MaterialTheme.shapes.large,
                colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.primaryContainer),
                modifier = Modifier.fillMaxWidth()
            ) {
                Column(
                    modifier = Modifier.fillMaxWidth().padding(20.dp),
                    verticalArrangement = Arrangement.spacedBy(12.dp)
                ) {
                    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                        Icon(Icons.Default.Security, contentDescription = null, tint = MaterialTheme.colorScheme.onPrimaryContainer)
                        Text(
                            text = "Pair with $peerName?",
                            style = MaterialTheme.typography.titleMedium,
                            fontWeight = FontWeight.Bold,
                            color = MaterialTheme.colorScheme.onPrimaryContainer
                        )
                    }
                    Text(
                        text = "This device will be saved so you can send files quickly without pairing again.",
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onPrimaryContainer
                    )
                    Surface(shape = MaterialTheme.shapes.small, color = MaterialTheme.colorScheme.surface.copy(alpha = 0.75f)) {
                        Text(
                            text = "Identity key: $fingerprintShort",
                            style = MaterialTheme.typography.labelMedium.copy(fontFamily = FontFamily.Monospace),
                            color = MaterialTheme.colorScheme.onSurface,
                            modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp)
                        )
                    }
                    Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                        OutlinedButton(onClick = onDeclinePairing, shape = PrimaryButtonShape, modifier = Modifier.weight(1f).heightIn(min = 48.dp)) {
                            Text("Decline")
                        }
                        Button(onClick = onApprovePairing, shape = PrimaryButtonShape, modifier = Modifier.weight(1f).heightIn(min = 48.dp)) {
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
                    modifier = Modifier.fillMaxWidth().padding(20.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(16.dp)
                ) {
                    CircularProgressIndicator(modifier = Modifier.size(28.dp), strokeWidth = 3.dp)
                    Text("Verifying with ${pairOnlyState.peerName}...", style = MaterialTheme.typography.titleSmall)
                }
            }
        }
        is LanPairOnlyState.Success -> {
            Card(
                shape = MaterialTheme.shapes.large,
                colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.primaryContainer),
                modifier = Modifier.fillMaxWidth()
            ) {
                Column(modifier = Modifier.fillMaxWidth().padding(20.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                        Icon(Icons.Default.CheckCircle, contentDescription = null, tint = MaterialTheme.colorScheme.primary)
                        Text(
                            text = "Paired with ${pairOnlyState.peerName}",
                            style = MaterialTheme.typography.titleMedium,
                            fontWeight = FontWeight.Bold,
                            color = MaterialTheme.colorScheme.onPrimaryContainer
                        )
                    }
                    Text(
                        text = "${pairOnlyState.peerName} is now saved on Home for instant one-tap sending.",
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onPrimaryContainer
                    )
                    Button(
                        onClick = { onResetState(); onPairingComplete() },
                        shape = PrimaryButtonShape,
                        modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
                    ) { Text("Done") }
                }
            }
        }
        is LanPairOnlyState.Failed -> {
            Card(
                shape = MaterialTheme.shapes.medium,
                colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.errorContainer),
                modifier = Modifier.fillMaxWidth()
            ) {
                Column(modifier = Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                        Icon(Icons.Default.Warning, contentDescription = null, tint = MaterialTheme.colorScheme.onErrorContainer)
                        Text(pairOnlyState.message, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onErrorContainer, modifier = Modifier.weight(1f))
                    }
                    OutlinedButton(onClick = onResetState, shape = PrimaryButtonShape, modifier = Modifier.fillMaxWidth()) {
                        Text("Dismiss")
                    }
                }
            }
        }
        LanPairOnlyState.Idle, is LanPairOnlyState.TargetReady -> Unit
    }
}

@Composable
private fun PermissionCard(title: String, body: String, onAllow: () -> Unit) {
    Card(
        shape = MaterialTheme.shapes.medium,
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.secondaryContainer),
        modifier = Modifier.fillMaxWidth()
    ) {
        Column(modifier = Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
            Text(title, style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold, color = MaterialTheme.colorScheme.onSecondaryContainer)
            Text(body, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSecondaryContainer)
            Button(onClick = onAllow, shape = PrimaryButtonShape, modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)) {
                Text("Allow local network")
            }
        }
    }
}

@Composable
private fun EmptyInfoCard(text: String) {
    Card(
        shape = MaterialTheme.shapes.medium,
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant),
        modifier = Modifier.fillMaxWidth()
    ) {
        Text(text = text, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.padding(16.dp))
    }
}
