package dev.glide.app.ui

import android.text.format.DateUtils
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowForward
import androidx.compose.material.icons.automirrored.filled.Send
import androidx.compose.material.icons.filled.Computer
import androidx.compose.material.icons.filled.Devices
import androidx.compose.material.icons.filled.Download
import androidx.compose.material.icons.filled.History
import androidx.compose.material.icons.filled.PhoneAndroid
import androidx.compose.material.icons.filled.QrCodeScanner
import androidx.compose.material.icons.filled.TabletAndroid
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.role
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import dev.glide.app.R
import dev.glide.app.ui.components.GlideIconAction
import dev.glide.app.ui.history.formatHistoryPeerDisplayLabel
import dev.glide.core.domain.DeviceRole
import dev.glide.core.domain.TrustedPeerRecord
import dev.glide.designsystem.avoidHinge
import dev.glide.designsystem.brandCyanAccent
import dev.glide.designsystem.glideHoverHand

data class RecentActivity(
    val sessionId: String,
    val role: DeviceRole,
    val peerLabel: String,
    val startedAtMs: Long,
    val outcome: String?,
    val itemCount: Int,
    val totalBytes: Long
)

@Composable
fun HomeScreen(
    onNavigateToSend: () -> Unit,
    onNavigateToReceive: () -> Unit,
    onNavigateToHistory: () -> Unit = {},
    activeSessionId: String? = null,
    onNavigateToTransfer: (String) -> Unit = {},
    retainedEntries: List<dev.glide.app.ui.history.RetainedResumeEntryUi> = emptyList(),
    onResumeRetained: (String) -> Unit = {},
    onDiscardRetained: (String) -> Unit = {},
    pairedDevices: List<TrustedPeerRecord> = emptyList(),
    onlinePairedFingerprints: Set<String> = emptySet(),
    onPairDevice: () -> Unit = {},
    onScanQr: (() -> Unit)? = null,
    onSelectPairedDevice: (TrustedPeerRecord) -> Unit = {},
    recentActivities: List<RecentActivity> = emptyList(),
    onOpenRecentActivity: (String) -> Unit = {},
    modifier: Modifier = Modifier
) {
    val scrollState = rememberScrollState()
    val isDark = dev.glide.designsystem.LocalGlideDarkTheme.current
    val logoRes = if (isDark) R.drawable.ic_glide_logo_inverse else R.drawable.ic_glide_logo_color
    val windowSizeClass = dev.glide.designsystem.LocalWindowSizeClass.current
    val postureInfo = dev.glide.designsystem.LocalDevicePosture.current
    val verticalSpacing = if (windowSizeClass.isCompactHeight) 10.dp else 14.dp

    Box(
        modifier = modifier.fillMaxSize(),
        contentAlignment = Alignment.TopCenter
    ) {
        Column(
            modifier = Modifier
                .widthIn(max = dev.glide.designsystem.AdaptiveLayoutTokens.MaxContentWidth)
                .fillMaxSize()
                .verticalScroll(scrollState)
                .padding(
                    horizontal = windowSizeClass.pageHorizontalPadding,
                    vertical = if (windowSizeClass.isCompactHeight) 8.dp else 16.dp
                ),
            verticalArrangement = Arrangement.spacedBy(verticalSpacing)
        ) {
        // App identity; Settings is available in the persistent navigation bar.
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
                .padding(vertical = 8.dp, horizontal = 4.dp)
        ) {
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .semantics { contentDescription = "Glide" },
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Image(
                    painter = painterResource(id = logoRes),
                    contentDescription = "Glide",
                    modifier = Modifier
                        .height(40.dp)
                        .padding(vertical = 4.dp)
                )
                if (onScanQr != null) {
                    GlideIconAction(Icons.Default.QrCodeScanner, "Scan QR code", onScanQr)
                }
            }
        }

        // Tabletop posture fold avoidance: ensure hinge is not occluding action buttons
        if (postureInfo.isTabletop && postureInfo.hasActiveHinge) {
            Spacer(modifier = Modifier.avoidHinge(postureInfo.hinge, additionalPadding = 8.dp))
        }

        BoxWithConstraints(Modifier.fillMaxWidth()) {
            val useRow = shouldUseSideBySideHomeActions(maxWidth, LocalDensity.current.fontScale)
            if (useRow) {
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .height(IntrinsicSize.Min),
                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    HomeAction(
                        title = "Send files",
                        icon = Icons.AutoMirrored.Filled.Send,
                        onClick = onNavigateToSend,
                        modifier = Modifier
                            .weight(1f)
                            .fillMaxHeight(),
                        primary = true
                    )
                    HomeAction(
                        title = "Receive files",
                        icon = Icons.Default.Download,
                        onClick = onNavigateToReceive,
                        modifier = Modifier
                            .weight(1f)
                            .fillMaxHeight()
                    )
                }
            } else {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    HomeAction("Send files", Icons.AutoMirrored.Filled.Send, onNavigateToSend, Modifier.fillMaxWidth(), primary = true)
                    HomeAction("Receive files", Icons.Default.Download, onNavigateToReceive, Modifier.fillMaxWidth())
                }
            }
        }

        // Active Transfer Banner (if a transfer is currently active)
        if (activeSessionId != null) {
            Card(
                shape = MaterialTheme.shapes.medium,
                colors = CardDefaults.cardColors(
                    containerColor = MaterialTheme.colorScheme.primaryContainer
                ),
                modifier = Modifier
                    .fillMaxWidth()
            ) {
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(16.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.SpaceBetween
                ) {
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(12.dp),
                        modifier = Modifier.weight(1f)
                    ) {
                        CircularProgressIndicator(
                            modifier = Modifier.size(28.dp),
                            strokeWidth = 3.dp,
                            color = MaterialTheme.colorScheme.primary
                        )
                        Text(
                            text = "Transfer in progress",
                            style = MaterialTheme.typography.titleSmall,
                            color = MaterialTheme.colorScheme.onPrimaryContainer
                        )
                    }
                    GlideIconAction(
                        Icons.AutoMirrored.Filled.ArrowForward,
                        "Open active transfer",
                        { onNavigateToTransfer(activeSessionId) }
                    )
                }
            }
        }

        if (retainedEntries.isNotEmpty()) {
            dev.glide.app.ui.history.RetainedTransfersCard(
                entries = retainedEntries,
                enabled = activeSessionId == null,
                onResume = onResumeRetained,
                onDiscard = onDiscardRetained
            )
        }

        GlideBluetoothShare()

        Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text("Paired devices", Modifier.weight(1f), style = MaterialTheme.typography.titleMedium)
                GlideIconAction(Icons.Default.Devices, "Pair device", onPairDevice)
            }
            if (pairedDevices.isEmpty()) {
                Text("No paired devices yet.", style = MaterialTheme.typography.bodyMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant)
            } else {
                pairedDevices.forEach { peer ->
                    PairedDeviceCard(
                        peer = peer,
                        isOnline = peer.peerFingerprintHex in onlinePairedFingerprints,
                        onClick = { onSelectPairedDevice(peer) }
                    )
                }
            }
        }

        if (recentActivities.isNotEmpty()) {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Text("Recent activity", Modifier.weight(1f), style = MaterialTheme.typography.titleMedium)
                    GlideIconAction(Icons.Default.History, "Open transfer history", onNavigateToHistory)
                }
                recentActivities.take(3).forEach { activity ->
                    RecentActivityCard(activity, onClick = { onOpenRecentActivity(activity.sessionId) })
                }
            }
        }
        }
    }
}

internal fun shouldUseSideBySideHomeActions(maxWidth: Dp, fontScale: Float): Boolean =
    maxWidth >= 220.dp && fontScale < 1.6f

@Composable
private fun HomeAction(
    title: String,
    icon: ImageVector,
    onClick: () -> Unit,
    modifier: Modifier,
    primary: Boolean = false
) {
    val scheme = MaterialTheme.colorScheme
    Card(
        onClick = onClick,
        modifier = modifier.glideHoverHand().semantics {
            role = Role.Button
            contentDescription = if (primary) "Send files to a nearby device" else "Receive files from a nearby device"
        },
        colors = CardDefaults.cardColors(
            containerColor = if (primary) scheme.primaryContainer else scheme.surfaceVariant,
            contentColor = if (primary) scheme.onPrimaryContainer else scheme.onSurfaceVariant
        )
    ) {
        Column(
            Modifier
                .fillMaxSize()
                .padding(horizontal = 10.dp, vertical = 12.dp),
            horizontalAlignment = Alignment.CenterHorizontally,
            verticalArrangement = Arrangement.spacedBy(4.dp, Alignment.CenterVertically)
        ) {
            Icon(icon, contentDescription = null)
            Text(
                text = title,
                style = MaterialTheme.typography.labelLarge,
                maxLines = 2,
                textAlign = TextAlign.Center,
                overflow = TextOverflow.Ellipsis
            )
        }
    }
}

@Composable
private fun PairedDeviceCard(
    peer: TrustedPeerRecord,
    isOnline: Boolean = false,
    onClick: () -> Unit
) {
    val whenText = if (peer.lastSeenAtMs > 0) {
        DateUtils.getRelativeTimeSpanString(
            peer.lastSeenAtMs,
            System.currentTimeMillis(),
            DateUtils.MINUTE_IN_MILLIS,
            DateUtils.FORMAT_ABBREV_RELATIVE
        ).toString()
    } else {
        "Saved"
    }

    Card(
        onClick = onClick,
        shape = MaterialTheme.shapes.medium,
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant),
        modifier = Modifier
            .fillMaxWidth()
            .glideHoverHand()
            .semantics {
                role = Role.Button
                contentDescription = "Paired device ${peer.displayName}. Tap to send files."
            }
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(16.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            val deviceIcon = when (dev.glide.app.ui.discovery.DeviceType.fromDeviceName(peer.displayName)) {
                dev.glide.app.ui.discovery.DeviceType.Phone -> Icons.Default.PhoneAndroid
                dev.glide.app.ui.discovery.DeviceType.Tablet -> Icons.Default.TabletAndroid
                dev.glide.app.ui.discovery.DeviceType.Computer -> Icons.Default.Computer
                dev.glide.app.ui.discovery.DeviceType.Unknown -> Icons.Default.Devices
            }
            Icon(
                imageVector = deviceIcon,
                contentDescription = null,
                tint = MaterialTheme.colorScheme.primary,
                modifier = Modifier.size(24.dp)
            )
            Column(
                modifier = Modifier.weight(1f),
                verticalArrangement = Arrangement.spacedBy(2.dp)
            ) {
                Text(
                    text = peer.displayName,
                    style = MaterialTheme.typography.titleSmall,
                    color = MaterialTheme.colorScheme.onSurface,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
                if (isOnline) {
                    Text(
                        text = "Online · Tap to send files",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.primary,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                } else {
                    Text(
                        text = if (peer.lastSeenAtMs > 0) "Offline · Last seen $whenText" else "Offline · Tap to connect",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        maxLines = 2,
                        overflow = TextOverflow.Ellipsis
                    )
                }
            }
            Text(
                text = if (isOnline) "Send" else "Connect",
                style = MaterialTheme.typography.labelLarge,
                color = MaterialTheme.colorScheme.primary
            )
        }
    }
}

@Composable
private fun RecentActivityCard(
    activity: RecentActivity,
    onClick: () -> Unit
) {
    val isSent = activity.role == DeviceRole.Sender
    val completed = activity.outcome.equals("completed", ignoreCase = true) ||
        activity.outcome.equals("success", ignoreCase = true)
    val cancelled = activity.outcome.equals("cancelled", ignoreCase = true)
    val statusLabel = when {
        completed -> "Completed"
        cancelled -> "Cancelled"
        activity.outcome.isNullOrBlank() -> "Interrupted"
        else -> "Failed"
    }
    val statusColor = when {
        completed -> MaterialTheme.colorScheme.primary
        cancelled -> MaterialTheme.colorScheme.onSurfaceVariant
        else -> MaterialTheme.colorScheme.error
    }
    val whenText = DateUtils.getRelativeTimeSpanString(
        activity.startedAtMs,
        System.currentTimeMillis(),
        DateUtils.MINUTE_IN_MILLIS,
        DateUtils.FORMAT_ABBREV_RELATIVE
    ).toString()

    val displayPeer = formatHistoryPeerDisplayLabel(activity.peerLabel)
    Card(
        onClick = onClick,
        shape = MaterialTheme.shapes.medium,
        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant),
        modifier = Modifier
            .fillMaxWidth()
            .semantics {
                role = Role.Button
                contentDescription = "$statusLabel ${if (isSent) "sent to" else "received from"} $displayPeer. Open transfer details."
            }
    ) {
        Row(
            modifier = Modifier.fillMaxWidth().padding(16.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            Icon(
                imageVector = if (isSent) Icons.AutoMirrored.Filled.Send else Icons.Default.Download,
                contentDescription = null,
                tint = MaterialTheme.colorScheme.primary,
                modifier = Modifier.size(22.dp)
            )
            Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                Text(
                    text = if (isSent) "Sent to $displayPeer" else "Received from $displayPeer",
                    style = MaterialTheme.typography.titleSmall,
                    color = MaterialTheme.colorScheme.onSurface,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
                Text(
                    text = "${activity.itemCount} ${if (activity.itemCount == 1) "item" else "items"} • ${formatTransferSize(activity.totalBytes)} • $whenText",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
            }
            Text(
                text = statusLabel,
                style = MaterialTheme.typography.labelMedium,
                color = statusColor
            )
        }
    }
}

private fun formatTransferSize(bytes: Long): String = when {
    bytes < 1024L -> "$bytes B"
    bytes < 1024L * 1024L -> "%.1f KB".format(bytes / 1024.0)
    bytes < 1024L * 1024L * 1024L -> "%.1f MB".format(bytes / (1024.0 * 1024.0))
    else -> "%.1f GB".format(bytes / (1024.0 * 1024.0 * 1024.0))
}
