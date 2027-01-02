package dev.glide.app.ui.discovery

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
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
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.BluetoothDisabled
import androidx.compose.material.icons.filled.Check
import androidx.compose.material.icons.filled.Computer
import androidx.compose.material.icons.filled.Devices
import androidx.compose.material.icons.filled.PhoneAndroid
import androidx.compose.material.icons.filled.QrCode2
import androidx.compose.material.icons.filled.QrCodeScanner
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.SearchOff
import androidx.compose.material.icons.filled.Security
import androidx.compose.material.icons.filled.TabletAndroid
import androidx.compose.material.icons.filled.Warning
import androidx.compose.material.icons.filled.WifiOff
import androidx.compose.material.icons.filled.WifiTethering
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.role
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import dev.glide.app.ui.components.GlideCompactTopBar
import dev.glide.app.ui.components.GlideIconAction
import dev.glide.core.domain.PeerId
import dev.glide.designsystem.PrimaryButtonShape
import dev.glide.designsystem.brandCyanAccent
import dev.glide.designsystem.glideHoverHand
import dev.glide.designsystem.isolateBidi

@Composable
fun DiscoveryScreen(
    uiState: DiscoveryUiState,
    onBack: () -> Unit,
    onSelectPeer: (PeerId) -> Unit,
    onRetry: () -> Unit,
    onScanQrClicked: () -> Unit = {},
    modifier: Modifier = Modifier,
    lanPeers: List<DiscoveredPeer> = emptyList(),
    isHotspotActive: Boolean = false,
    onUseHotspot: (() -> Unit)? = null,
    onStartHotspotSend: (() -> Unit)? = null,
    onResolveBlocker: ((BlockedReason) -> Unit)? = null,
    pcHotspots: List<dev.glide.transport.lan.network.DiscoveredPcHotspot> = emptyList(),
    isJoiningPcHotspot: Boolean = false,
    pcBridgeStatus: String? = null,
    onJoinPcHotspot: ((String) -> Unit)? = null,
    nearbyHotspotReceivers: List<HotspotSenderNearby> = emptyList(),
    isConnectingHotspotReceiver: Boolean = false,
    hotspotReceiverNotice: String? = null,
    onSelectHotspotReceiver: ((HotspotSenderNearby) -> Unit)? = null
) {
    val haptics = dev.glide.designsystem.GlideTheme.haptics
    val context = LocalContext.current

    LazyColumn(
        modifier = modifier.fillMaxSize(),
        contentPadding = PaddingValues(horizontal = 20.dp, vertical = 16.dp),
        verticalArrangement = Arrangement.spacedBy(16.dp)
    ) {
        item {
            GlideCompactTopBar("Select recipient", onBack = onBack, backLabel = "Back to file selection") {
                GlideIconAction(Icons.Default.QrCodeScanner, "Scan QR code or paste invite", onScanQrClicked)
                if (onStartHotspotSend != null) {
                    GlideIconAction(Icons.Default.WifiTethering, "Send via Hotspot", onStartHotspotSend)
                } else {
                    ManualHotspotAction(host = false, onReady = onScanQrClicked)
                }
            }
        }

        // Header with subtle ambient wash (<= 8% opacity) and 2.4s low-amplitude tonal breathing indicator
        item {
            Box(
                modifier = Modifier
                    .fillMaxWidth()
                    .clip(MaterialTheme.shapes.medium)
                    .background(
                        Brush.radialGradient(
                            colors = listOf(
                                MaterialTheme.colorScheme.brandCyanAccent.copy(alpha = 0.08f),
                                Color.Transparent
                            )
                        )
                    )
                    .padding(vertical = 12.dp, horizontal = 4.dp)
            ) {
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Text(
                        text = when {
                            lanPeers.isNotEmpty() && isHotspotActive -> "Ready on hotspot & local network"
                            uiState is DiscoveryUiState.Searching -> "Searching for nearby devices..."
                            uiState is DiscoveryUiState.TimedOut -> "Search finished"
                            isHotspotActive -> "Hotspot sharing ready"
                            else -> "Discovery paused"
                        },
                        style = MaterialTheme.typography.titleMedium,
                        color = MaterialTheme.colorScheme.primary,
                        modifier = Modifier.weight(1f)
                    )

                    if (uiState is DiscoveryUiState.Searching || isHotspotActive) {
                        DiscoveryBreathingIndicator()
                    }
                }
            }
        }

        if (lanPeers.isNotEmpty()) {
            item {
                Text(
                    text = "Paired devices nearby",
                    style = MaterialTheme.typography.labelLarge,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }
            items(
                items = lanPeers,
                key = { it.uiKey }
            ) { peer ->
                DiscoveredPeerCard(
                    peer = peer,
                    hasActiveSelection = false,
                    onClick = {
                        if (!peer.isConnecting && peer.isAvailable && !peer.isBusy) {
                            haptics.performSelection()
                            onSelectPeer(peer.id)
                        }
                    }
                )
            }
        }

        if (nearbyHotspotReceivers.isNotEmpty() && onSelectHotspotReceiver != null) {
            item {
                Card(
                    shape = MaterialTheme.shapes.medium,
                    colors = CardDefaults.cardColors(
                        containerColor = MaterialTheme.colorScheme.primaryContainer.copy(alpha = 0.72f)
                    ),
                    modifier = Modifier.fillMaxWidth()
                ) {
                    Column(
                        modifier = Modifier.fillMaxWidth().padding(16.dp),
                        verticalArrangement = Arrangement.spacedBy(10.dp)
                    ) {
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(8.dp)
                        ) {
                            Icon(
                                imageVector = Icons.Default.WifiTethering,
                                contentDescription = null,
                                tint = MaterialTheme.colorScheme.onPrimaryContainer
                            )
                            Text(
                                text = "Nearby Hotspot Share devices",
                                style = MaterialTheme.typography.titleMedium,
                                color = MaterialTheme.colorScheme.onPrimaryContainer
                            )
                        }
                        hotspotReceiverNotice?.let { notice ->
                            Text(
                                text = notice,
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.error
                            )
                        }
                        nearbyHotspotReceivers.forEach { receiver ->
                            Surface(
                                shape = MaterialTheme.shapes.small,
                                color = MaterialTheme.colorScheme.surface,
                                modifier = Modifier.fillMaxWidth()
                            ) {
                                Row(
                                    modifier = Modifier
                                        .fillMaxWidth()
                                        .padding(horizontal = 14.dp, vertical = 12.dp),
                                    verticalAlignment = Alignment.CenterVertically,
                                    horizontalArrangement = Arrangement.SpaceBetween
                                ) {
                                    Column(
                                        modifier = Modifier.weight(1f),
                                        verticalArrangement = Arrangement.spacedBy(2.dp)
                                    ) {
                                        Text(
                                            text = receiver.senderName.isolateBidi(),
                                            style = MaterialTheme.typography.titleMedium,
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis
                                        )
                                        Text(
                                            text = "Fast connect · No password needed",
                                            style = MaterialTheme.typography.bodySmall,
                                            color = MaterialTheme.colorScheme.onSurfaceVariant
                                        )
                                    }
                                    Spacer(Modifier.width(8.dp))
                                    Button(
                                        onClick = { onSelectHotspotReceiver(receiver) },
                                        enabled = !isConnectingHotspotReceiver,
                                        shape = PrimaryButtonShape,
                                        modifier = Modifier.heightIn(min = 44.dp)
                                    ) {
                                        if (isConnectingHotspotReceiver) {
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
                }
            }
        }

        if (pcHotspots.isNotEmpty() && onJoinPcHotspot != null) {
            item {
                Card(
                    shape = MaterialTheme.shapes.medium,
                    colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant),
                    modifier = Modifier.fillMaxWidth()
                ) {
                    Column(
                        modifier = Modifier.fillMaxWidth().padding(14.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        Text(
                            text = "Nearby Hotspot Share Device",
                            style = MaterialTheme.typography.titleSmall,
                            color = MaterialTheme.colorScheme.onSurface
                        )
                        pcBridgeStatus?.let { msg ->
                            Text(
                                text = msg,
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant
                            )
                        }
                        pcHotspots.forEach { pc ->
                            Row(
                                modifier = Modifier.fillMaxWidth(),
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
                                            "Auto-connect",
                                            pc.bandLabel.takeIf { it.isNotBlank() },
                                            "${pc.signalPercent}%"
                                        ).joinToString(" · "),
                                        style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant
                                    )
                                }
                                Spacer(Modifier.width(8.dp))
                                Button(
                                    onClick = { onJoinPcHotspot(pc.ssid) },
                                    enabled = !isJoiningPcHotspot,
                                    shape = PrimaryButtonShape
                                ) {
                                    Text(if (isJoiningPcHotspot) "Joining…" else "Connect")
                                }
                            }
                        }
                    }
                }
            }
        }

        if (onStartHotspotSend != null) {
            item {
                Card(
                    shape = MaterialTheme.shapes.medium,
                    colors = CardDefaults.cardColors(
                        containerColor = MaterialTheme.colorScheme.secondaryContainer.copy(alpha = 0.65f)
                    ),
                    modifier = Modifier.fillMaxWidth()
                ) {
                    Column(
                        modifier = Modifier.fillMaxWidth().padding(16.dp),
                        verticalArrangement = Arrangement.spacedBy(10.dp)
                    ) {
                        Text(
                            text = if (isHotspotActive) "Hotspot Share active" else "No router? Send via Hotspot Share",
                            style = MaterialTheme.typography.titleMedium,
                            color = MaterialTheme.colorScheme.onSecondaryContainer
                        )
                        Text(
                            text = if (isHotspotActive) {
                                "Hotspot Share active — paired PCs or phones appear above, or share a direct Hotspot Share invite."
                            } else {
                                "Opens a direct high-speed Hotspot Share link so the receiver connects straight to you."
                            },
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSecondaryContainer
                        )
                        Button(
                            onClick = onStartHotspotSend,
                            shape = PrimaryButtonShape,
                            modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
                        ) {
                            Icon(Icons.Default.WifiTethering, contentDescription = null, modifier = Modifier.size(18.dp))
                            Spacer(Modifier.width(8.dp))
                            Text(if (isHotspotActive) "Show Hotspot Share invite & QR" else "Send via Hotspot Share")
                        }
                    }
                }
            }
        } else if (isHotspotActive && uiState !is DiscoveryUiState.Searching) {
            item {
                Card(
                    shape = MaterialTheme.shapes.medium,
                    colors = CardDefaults.cardColors(
                        containerColor = MaterialTheme.colorScheme.secondaryContainer.copy(alpha = 0.7f)
                    ),
                    modifier = Modifier.fillMaxWidth()
                ) {
                    Column(
                        modifier = Modifier.fillMaxWidth().padding(20.dp),
                        verticalArrangement = Arrangement.spacedBy(12.dp),
                        horizontalAlignment = Alignment.CenterHorizontally
                    ) {
                        Text("Hotspot active", style = MaterialTheme.typography.titleLarge)
                        Text(
                            "Connect the receiving phone to this hotspot, open Receive → Show QR on it, then scan its QR code.",
                            style = MaterialTheme.typography.bodyMedium,
                            color = MaterialTheme.colorScheme.onSecondaryContainer
                        )
                        Button(
                            onClick = onScanQrClicked,
                            shape = PrimaryButtonShape,
                            modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
                        ) {
                            Icon(Icons.Default.QrCodeScanner, contentDescription = null, modifier = Modifier.size(18.dp))
                            Spacer(Modifier.width(8.dp))
                            Text("Scan receiver QR")
                        }
                    }
                }
            }
        }
        when (uiState) {
            is DiscoveryUiState.Searching -> {
                if (uiState.peers.isNotEmpty()) {
                    items(
                        items = uiState.peers,
                        key = { it.id.value }
                    ) { peer ->
                        DiscoveredPeerCard(
                            peer = peer,
                            hasActiveSelection = uiState.selectedPeerId != null,
                            onClick = {
                                if (!peer.isConnecting && peer.isAvailable && !peer.isBusy && uiState.selectedPeerId == null) {
                                    haptics.performSelection()
                                    onSelectPeer(peer.id)
                                }
                            }
                        )
                    }
                } else if (uiState.secondsElapsed >= 6 && lanPeers.isEmpty()) {
                    val locationManager = context.getSystemService(android.location.LocationManager::class.java)
                    val locationDisabled = locationManager != null &&
                        !runCatching { androidx.core.location.LocationManagerCompat.isLocationEnabled(locationManager) }.getOrDefault(true)
                    if (locationDisabled) {
                        item {
                            LocationOffDiscoveryHintCard(
                                onOpenLocationSettings = {
                                    runCatching {
                                        context.startActivity(
                                            android.content.Intent(android.provider.Settings.ACTION_LOCATION_SOURCE_SETTINGS)
                                                .addFlags(android.content.Intent.FLAG_ACTIVITY_NEW_TASK)
                                        )
                                    }
                                }
                            )
                        }
                    }
                }
            }

            is DiscoveryUiState.TimedOut -> {
                if (uiState.peers.isEmpty() && lanPeers.isEmpty()) {
                    val locationManager = context.getSystemService(android.location.LocationManager::class.java)
                    val locationDisabled = locationManager != null &&
                        !runCatching { androidx.core.location.LocationManagerCompat.isLocationEnabled(locationManager) }.getOrDefault(true)
                    if (locationDisabled) {
                        item {
                            LocationOffDiscoveryHintCard(
                                onOpenLocationSettings = {
                                    runCatching {
                                        context.startActivity(
                                            android.content.Intent(android.provider.Settings.ACTION_LOCATION_SOURCE_SETTINGS)
                                                .addFlags(android.content.Intent.FLAG_ACTIVITY_NEW_TASK)
                                        )
                                    }
                                }
                            )
                        }
                    }
                }
                item {
                    Card(
                        shape = MaterialTheme.shapes.medium,
                        colors = CardDefaults.cardColors(
                            containerColor = MaterialTheme.colorScheme.surfaceVariant
                        ),
                        modifier = Modifier
                            .fillMaxWidth()
                            .semantics { contentDescription = "Discovery timed out. No devices found." }
                    ) {
                        Column(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(24.dp),
                            verticalArrangement = Arrangement.spacedBy(16.dp),
                            horizontalAlignment = Alignment.CenterHorizontally
                        ) {
                            Icon(
                                imageVector = Icons.Default.SearchOff,
                                contentDescription = null,
                                modifier = Modifier.size(48.dp),
                                tint = MaterialTheme.colorScheme.onSurfaceVariant
                            )
                            Text(
                                text = "No devices found",
                                style = MaterialTheme.typography.titleLarge,
                                color = MaterialTheme.colorScheme.onSurface
                            )
                            Text(
                                text = "Open Glide on the other device and choose Receive files.",
                                style = MaterialTheme.typography.bodyMedium,
                                color = MaterialTheme.colorScheme.onSurfaceVariant
                            )
                            Spacer(modifier = Modifier.height(8.dp))
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(12.dp)
                            ) {
                                OutlinedButton(
                                    onClick = onBack,
                                    shape = PrimaryButtonShape,
                                    modifier = Modifier
                                        .weight(1f)
                                        .heightIn(min = 48.dp)
                                        .semantics {
                                            role = Role.Button
                                            contentDescription = "Cancel discovery"
                                        }
                                ) {
                                    Text("Cancel")
                                }
                                Button(
                                    onClick = onRetry,
                                    shape = PrimaryButtonShape,
                                    colors = ButtonDefaults.buttonColors(
                                        containerColor = MaterialTheme.colorScheme.primary,
                                        contentColor = MaterialTheme.colorScheme.onPrimary
                                    ),
                                    modifier = Modifier
                                        .weight(1f)
                                        .heightIn(min = 48.dp)
                                        .semantics {
                                            role = Role.Button
                                            contentDescription = "Retry discovering nearby devices"
                                        }
                                ) {
                                    Icon(imageVector = Icons.Default.Refresh, contentDescription = null, modifier = Modifier.size(18.dp))
                                    Spacer(modifier = Modifier.width(8.dp))
                                    Text("Retry")
                                }
                            }
                        }
                    }
                }
            }

            is DiscoveryUiState.Blocked -> {
                if (!isHotspotActive) {
                    item {
                        DiscoveryBlockedCard(
                            reason = uiState.reason,
                            onRetry = onRetry,
                            onOpenSettings = {
                                onResolveBlocker?.invoke(uiState.reason) ?: openConnectivitySettings(context, uiState.reason)
                            }
                        )
                    }
                    if (uiState.reason is BlockedReason.WifiDisabled && onStartHotspotSend == null) {
                        item {
                            OutlinedButton(
                                onClick = { (onStartHotspotSend ?: onUseHotspot ?: onScanQrClicked).invoke() },
                                shape = PrimaryButtonShape,
                                modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
                            ) {
                                Text(if (onStartHotspotSend != null) "Send via Hotspot instead" else "Use Hotspot / Scan QR instead")
                            }
                        }
                    }
                }
            }
        }
    }
}

/**
 * Restrained 2.4s low-amplitude tonal breathing indicator for active discovery.
 * Strictly adheres to GLIDE_DESIGN_SYSTEM.md:
 * "Slow 2.4s low-amplitude tonal breathing only while active; no radar implying measured distance."
 */
@Composable
fun DiscoveryBreathingIndicator(modifier: Modifier = Modifier) {
    val alpha by dev.glide.app.ui.motion.rememberTonalBreathingAlpha(
        initialValue = 0.55f,
        targetValue = 1.0f,
        isActive = true
    )

    Surface(
        shape = CircleShape,
        color = MaterialTheme.colorScheme.primaryContainer.copy(alpha = alpha),
        modifier = modifier
            .semantics { contentDescription = "Discovery scanning active" }
    ) {
        Row(
            modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(6.dp)
        ) {
            Box(
                modifier = Modifier
                    .size(8.dp)
                    .clip(CircleShape)
                    .background(MaterialTheme.colorScheme.primary)
            )
            Text(
                text = "Scanning",
                style = MaterialTheme.typography.labelSmall,
                color = MaterialTheme.colorScheme.onPrimaryContainer
            )
        }
    }
}

/**
 * Accessible discovered peer card with stable keys, device icon, availability status,
 * and prominent selected styling:
 * "Selected peer uses primary container +2dp elevation +outline and selected semantics"
 */
@Composable
fun DiscoveredPeerCard(
    peer: DiscoveredPeer,
    hasActiveSelection: Boolean,
    onClick: () -> Unit,
    modifier: Modifier = Modifier
) {
    val isInteractive = peer.isAvailable && !peer.isBusy && (!hasActiveSelection || peer.isSelected)
    val containerColor = when {
        peer.isSelected -> MaterialTheme.colorScheme.primaryContainer
        peer.isBusy -> MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.6f)
        else -> MaterialTheme.colorScheme.surfaceVariant
    }

    val contentColor = when {
        peer.isSelected -> MaterialTheme.colorScheme.onPrimaryContainer
        peer.isBusy -> MaterialTheme.colorScheme.onSurfaceVariant.copy(alpha = 0.6f)
        else -> MaterialTheme.colorScheme.onSurface
    }

    val borderStroke = if (peer.isSelected) {
        BorderStroke(2.dp, MaterialTheme.colorScheme.primary)
    } else null

    val elevation = if (peer.isSelected) 2.dp else 0.dp

    Card(
        shape = MaterialTheme.shapes.medium,
        colors = CardDefaults.cardColors(
            containerColor = containerColor,
            contentColor = contentColor
        ),
        elevation = CardDefaults.cardElevation(defaultElevation = elevation),
        border = borderStroke,
        modifier = modifier
            .fillMaxWidth()
            .heightIn(min = 72.dp)
            .glideHoverHand()
            .clickable(
                enabled = isInteractive,
                onClick = onClick,
                onClickLabel = if (isInteractive) "Connect to ${peer.displayName.isolateBidi()}" else null,
                role = Role.Button
            )
            .semantics {
                role = Role.Button
                selected = peer.isSelected
                contentDescription = buildString {
                    append("Device: ")
                    append(peer.displayName.isolateBidi())
                    append(", type: ")
                    append(peer.deviceType.name)
                    append(", route: ")
                    append(peer.routeSubtitle)
                    append(", status: ")
                    when {
                        peer.isConnecting -> append("Connecting")
                        peer.isSelected -> append("Selected")
                        peer.isBusy -> append("Busy with another transfer")
                        peer.isAvailable -> append("Available for sharing")
                        else -> append("Unavailable")
                    }
                }
            }
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(horizontal = 16.dp, vertical = 14.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(16.dp)
        ) {
            // Device Type Icon Container
            Surface(
                shape = CircleShape,
                color = if (peer.isSelected) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.surface,
                modifier = Modifier.size(44.dp)
            ) {
                Box(contentAlignment = Alignment.Center) {
                    val icon = when (peer.deviceType) {
                        DeviceType.Phone -> Icons.Default.PhoneAndroid
                        DeviceType.Tablet -> Icons.Default.TabletAndroid
                        DeviceType.Computer -> Icons.Default.Computer
                        DeviceType.Unknown -> Icons.Default.Devices
                    }
                    val tint = if (peer.isSelected) MaterialTheme.colorScheme.onPrimary else MaterialTheme.colorScheme.primary
                    Icon(
                        imageVector = icon,
                        contentDescription = null,
                        tint = tint,
                        modifier = Modifier.size(24.dp)
                    )
                }
            }

            // Device Name & Status
            Column(
                modifier = Modifier.weight(1f),
                verticalArrangement = Arrangement.spacedBy(2.dp)
            ) {
                Text(
                    text = peer.displayName.isolateBidi(),
                    style = MaterialTheme.typography.titleMedium,
                    color = contentColor,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
                Text(
                    text = when {
                        peer.isConnecting -> "Connecting..."
                        peer.isSelected -> "Connecting..."
                        peer.isBusy -> "${peer.routeSubtitle} • Busy with another transfer"
                        peer.isAvailable -> "${peer.routeSubtitle} • Tap to connect"
                        else -> "${peer.routeSubtitle} • Unavailable"
                    },
                    style = MaterialTheme.typography.bodySmall,
                    color = if (peer.isSelected) MaterialTheme.colorScheme.onPrimaryContainer else MaterialTheme.colorScheme.onSurfaceVariant
                )
            }

            // Trailing Action / State Indicator
            when {
                peer.isConnecting -> {
                    CircularProgressIndicator(
                        modifier = Modifier.size(24.dp),
                        strokeWidth = 2.5.dp,
                        color = MaterialTheme.colorScheme.primary
                    )
                }
                peer.isSelected -> {
                    Icon(
                        imageVector = Icons.Default.Check,
                        contentDescription = "Selected",
                        tint = MaterialTheme.colorScheme.primary,
                        modifier = Modifier.size(24.dp)
                    )
                }
            }
        }
    }
}

/**
 * Action card displayed in the peer list providing quick access to offline QR scan or paste pairing (LAN-019).
 */
@Composable
fun DiscoveryBlockedCard(
    reason: BlockedReason,
    onRetry: () -> Unit,
    onOpenSettings: () -> Unit,
    modifier: Modifier = Modifier
) {
    val error = dev.glide.app.ui.failure.ActionableErrorMapper.fromBlockedReason(reason)
    val icon = when (reason) {
        is BlockedReason.BluetoothDisabled -> Icons.Default.BluetoothDisabled
        is BlockedReason.WifiDisabled, is BlockedReason.NoLocalNetwork -> Icons.Default.WifiOff
        is BlockedReason.PermissionsRequired, is BlockedReason.LanPermissionDenied -> Icons.Default.Security
        is BlockedReason.LocationDisabled, is BlockedReason.HotspotActiveOnReceiver,
        is BlockedReason.VpnActive, is BlockedReason.TransportError -> Icons.Default.Warning
    }

    Card(
        shape = MaterialTheme.shapes.medium,
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant),
        modifier = modifier
            .fillMaxWidth()
            .semantics { contentDescription = "${error.title}: ${error.userWording}" }
    ) {
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .padding(24.dp),
            verticalArrangement = Arrangement.spacedBy(16.dp),
            horizontalAlignment = Alignment.CenterHorizontally
        ) {
            Icon(
                imageVector = icon,
                contentDescription = null,
                modifier = Modifier.size(48.dp),
                tint = MaterialTheme.colorScheme.error
            )
            Text(
                text = error.title,
                style = MaterialTheme.typography.titleLarge,
                color = MaterialTheme.colorScheme.onSurface
            )
            Text(
                text = error.userWording,
                style = MaterialTheme.typography.bodyMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                textAlign = androidx.compose.ui.text.style.TextAlign.Center
            )
            if (error.troubleshootingHint != null) {
                Surface(
                    shape = MaterialTheme.shapes.small,
                    color = MaterialTheme.colorScheme.surface,
                    modifier = Modifier.fillMaxWidth()
                ) {
                    Text(
                        text = error.troubleshootingHint,
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        modifier = Modifier.padding(12.dp)
                    )
                }
            }
            Spacer(modifier = Modifier.height(8.dp))
            Column(
                modifier = Modifier.fillMaxWidth(),
                verticalArrangement = Arrangement.spacedBy(12.dp)
            ) {
                Button(
                    onClick = onOpenSettings,
                    shape = PrimaryButtonShape,
                    colors = ButtonDefaults.buttonColors(
                        containerColor = MaterialTheme.colorScheme.primary,
                        contentColor = MaterialTheme.colorScheme.onPrimary
                    ),
                    modifier = Modifier
                        .fillMaxWidth()
                        .heightIn(min = 48.dp)
                        .semantics {
                            role = Role.Button
                            contentDescription = error.primaryActionLabel
                        }
                ) {
                    Text(error.primaryActionLabel)
                }

                if (error.secondaryActionLabel != null) {
                    OutlinedButton(
                        onClick = onRetry,
                        shape = PrimaryButtonShape,
                        modifier = Modifier
                            .fillMaxWidth()
                            .heightIn(min = 48.dp)
                            .semantics {
                                role = Role.Button
                                contentDescription = error.secondaryActionLabel
                            }
                    ) {
                        Icon(imageVector = Icons.Default.Refresh, contentDescription = null, modifier = Modifier.size(18.dp))
                        Spacer(modifier = Modifier.width(8.dp))
                        Text(error.secondaryActionLabel)
                    }
                }
            }
        }
    }
}

@Composable
private fun LocationOffDiscoveryHintCard(
    onOpenLocationSettings: () -> Unit
) {
    Card(
        shape = MaterialTheme.shapes.medium,
        colors = CardDefaults.cardColors(
            containerColor = MaterialTheme.colorScheme.surfaceVariant
        ),
        modifier = Modifier.fillMaxWidth()
    ) {
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .padding(16.dp),
            verticalArrangement = Arrangement.spacedBy(10.dp)
        ) {
            Text(
                text = "Nearby phone not appearing?",
                style = MaterialTheme.typography.titleSmall,
                color = MaterialTheme.colorScheme.onSurface
            )
            Text(
                text = "Some Android devices require Location to be on for off-network discovery, or use Hotspot Share above.",
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant
            )
            OutlinedButton(
                onClick = onOpenLocationSettings,
                shape = PrimaryButtonShape,
                modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)
            ) {
                Text("Turn on Location")
            }
        }
    }
}
