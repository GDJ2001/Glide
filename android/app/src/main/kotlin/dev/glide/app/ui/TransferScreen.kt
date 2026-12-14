package dev.glide.app.ui

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Close
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.FilledTonalIconButton
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButtonDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.role
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.unit.dp
import dev.glide.app.navigation.GlideRoute
import dev.glide.app.service.TrustRuntimeState
import dev.glide.app.ui.components.GlideCompactTopBar
import dev.glide.app.ui.pairing.PairingUiState
import dev.glide.app.ui.pairing.PairingVerificationCard
import dev.glide.app.ui.transfer.ExportUiStatus
import dev.glide.app.ui.transfer.OfferConsentCard
import dev.glide.app.ui.transfer.TransferProgressCard
import dev.glide.app.ui.transfer.TransferResultCard
import dev.glide.app.ui.transfer.TransferUiState
import dev.glide.app.ui.transfer.VerifiedItemUiState
import dev.glide.core.domain.DeviceRole
import dev.glide.core.domain.PeerId

@Composable
fun TransferScreen(
    route: GlideRoute.Transfer,
    onBack: () -> Unit,
    modifier: Modifier = Modifier,
    uiState: TransferUiState = TransferUiState.Idle,
    onAcceptConsent: () -> Unit = {},
    onRejectConsent: () -> Unit = {},
    onPauseTransfer: () -> Unit = {},
    onResumeTransfer: () -> Unit = {},
    onCancelTransfer: () -> Unit = {},
    onOpenFile: () -> Unit = {},
    openFileFeedback: String? = null,
    onExportFile: () -> Unit = {},
    exportStatus: ExportUiStatus = ExportUiStatus.Idle,
    pairingState: PairingUiState = PairingUiState.Idle,
    onConfirmMatch: (PeerId) -> Unit = {},
    onRejectMatch: (PeerId) -> Unit = {},
    onScanNewCode: () -> Unit = {},
    onSendViaHotspot: (() -> Unit)? = null,
    onRetryTransfer: () -> Unit = {},
    onShareFile: () -> Unit = {},
    onOpenItem: (VerifiedItemUiState) -> Unit = { onOpenFile() },
    onShareItem: (VerifiedItemUiState) -> Unit = { onShareFile() },
    onExportItem: (VerifiedItemUiState) -> Unit = { onExportFile() },
    onExportAll: () -> Unit = { onExportFile() },
    onShareAll: () -> Unit = { onShareFile() },
    onOpenFolder: ((String?) -> Unit)? = null,
    onSendMoreFiles: (() -> Unit)? = null,
    trustState: TrustRuntimeState = TrustRuntimeState(),
    onApproveTrust: () -> Unit = {},
    onRejectTrust: () -> Unit = {}
) {
    val scrollState = rememberScrollState()
    val isActivelyVerifying = pairingState !is PairingUiState.Idle && pairingState !is PairingUiState.Connected

    BackHandler {
        if (isActivelyVerifying) {
            if (pairingState is PairingUiState.Verifying) {
                onRejectMatch(pairingState.peerId)
            } else {
                onBack()
            }
        } else if (uiState is TransferUiState.AwaitingConsent) {
            if (uiState.role == DeviceRole.Receiver) {
                onRejectConsent()
            } else {
                onCancelTransfer()
            }
        } else {
            onBack()
        }
    }

    val windowSizeClass = dev.glide.designsystem.LocalWindowSizeClass.current
    val postureInfo = dev.glide.designsystem.LocalDevicePosture.current
    val verticalSpacing = if (windowSizeClass.isCompactHeight) 12.dp else 16.dp

    Box(
        modifier = modifier.fillMaxSize(),
        contentAlignment = Alignment.TopCenter
    ) {
        Column(
            modifier = Modifier
                .widthIn(max = dev.glide.designsystem.AdaptiveLayoutTokens.MaxDetailPaneWidth)
                .fillMaxSize()
                .verticalScroll(scrollState)
                .padding(
                    horizontal = windowSizeClass.pageHorizontalPadding,
                    vertical = if (windowSizeClass.isCompactHeight) 8.dp else 16.dp
                ),
            verticalArrangement = Arrangement.spacedBy(verticalSpacing)
        ) {
        GlideCompactTopBar(
            if (isActivelyVerifying) "Verify device" else "Transfer",
            onBack = onBack,
            backLabel = "Navigate back to home"
        )

        // 1. Connection & Pairing Verification Surface (Strictly isolated during verification)
        if (isActivelyVerifying) {
            PairingVerificationCard(
                state = pairingState,
                onConfirmMatch = onConfirmMatch,
                onRejectMatch = onRejectMatch,
                onScanNewCode = onScanNewCode,
                onSendViaHotspot = onSendViaHotspot
            )
        } else {
            // Main Transfer Phase State Presentation
            when (uiState) {
            is TransferUiState.Idle -> {
                val peerName = (pairingState as? PairingUiState.Connected)?.peer?.displayName
                Card(
                    shape = MaterialTheme.shapes.medium,
                    colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant),
                    modifier = Modifier
                        .fillMaxWidth()
                        .semantics { contentDescription = "Preparing transfer session" }
                ) {
                    Column(
                        modifier = Modifier
                            .fillMaxWidth()
                            .padding(24.dp),
                        verticalArrangement = Arrangement.spacedBy(16.dp),
                        horizontalAlignment = Alignment.CenterHorizontally
                    ) {
                        CircularProgressIndicator(color = MaterialTheme.colorScheme.primary)
                        Text(
                            text = if (peerName != null) {
                                "Connected to $peerName — preparing transfer…"
                            } else {
                                "Initializing transfer..."
                            },
                            style = MaterialTheme.typography.titleMedium,
                            color = MaterialTheme.colorScheme.onSurface
                        )
                    }
                }
            }

            is TransferUiState.Connecting -> {
                Card(
                    shape = MaterialTheme.shapes.medium,
                    colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant),
                    modifier = Modifier
                        .fillMaxWidth()
                        .semantics { contentDescription = "Connecting to ${uiState.peerName}" }
                ) {
                    Column(
                        modifier = Modifier
                            .fillMaxWidth()
                            .padding(24.dp),
                        verticalArrangement = Arrangement.spacedBy(16.dp),
                        horizontalAlignment = Alignment.CenterHorizontally
                    ) {
                        CircularProgressIndicator(color = MaterialTheme.colorScheme.primary)
                        Text(
                            text = "Connecting to ${uiState.peerName}...",
                            style = MaterialTheme.typography.titleMedium,
                            color = MaterialTheme.colorScheme.onSurface
                        )
                    }
                }

                Spacer(modifier = Modifier.weight(1f, fill = false))

                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.End
                ) {
                    FilledTonalIconButton(
                        onClick = onCancelTransfer,
                        colors = IconButtonDefaults.filledTonalIconButtonColors(
                            containerColor = MaterialTheme.colorScheme.errorContainer,
                            contentColor = MaterialTheme.colorScheme.onErrorContainer
                        ),
                        modifier = Modifier
                            .size(40.dp)
                            .semantics {
                                role = Role.Button
                                contentDescription = "Cancel transfer connection"
                            }
                    ) {
                        Icon(
                            imageVector = Icons.Default.Close,
                            contentDescription = "Cancel transfer connection"
                        )
                    }
                }
            }

            is TransferUiState.AwaitingConsent -> {
                OfferConsentCard(
                    state = uiState,
                    onAcceptConsent = onAcceptConsent,
                    onRejectConsent = onRejectConsent,
                    onCancelTransfer = onCancelTransfer
                )
            }

            is TransferUiState.Transferring, is TransferUiState.Verifying, is TransferUiState.Paused -> {
                TransferProgressCard(
                    state = uiState,
                    onCancelTransfer = onCancelTransfer,
                    onPauseTransfer = onPauseTransfer,
                    onResumeTransfer = onResumeTransfer
                )
            }

            is TransferUiState.Completed, is TransferUiState.Failed, is TransferUiState.Cancelled -> {
                TransferResultCard(
                    state = uiState,
                    onBack = onBack,
                    onOpenFile = onOpenFile,
                    openFileFeedback = openFileFeedback,
                    onExportFile = onExportFile,
                    exportStatus = exportStatus,
                    onRetryTransfer = onRetryTransfer,
                    onShareFile = onShareFile,
                    onOpenItem = onOpenItem,
                    onShareItem = onShareItem,
                    onExportItem = onExportItem,
                    onExportAll = onExportAll,
                    onShareAll = onShareAll,
                    onOpenFolder = onOpenFolder,
                    onSendMoreFiles = onSendMoreFiles
                )
            }
        }
    }

    val pendingTrust = trustState.pendingEnrollment
    if (!isActivelyVerifying && uiState is TransferUiState.Completed && pendingTrust != null) {
        val fingerprint = pendingTrust.fingerprintHex
        val shortFingerprint = if (fingerprint.length > 16) {
            "${fingerprint.take(8)}...${fingerprint.takeLast(8)}"
        } else {
            fingerprint
        }

        Card(
            shape = MaterialTheme.shapes.medium,
            colors = CardDefaults.cardColors(
                containerColor = MaterialTheme.colorScheme.secondaryContainer.copy(alpha = 0.72f)
            ),
            modifier = Modifier.fillMaxWidth()
        ) {
            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(16.dp),
                verticalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                Text(
                    text = "Trust this device?",
                    style = MaterialTheme.typography.titleMedium,
                    color = MaterialTheme.colorScheme.onSecondaryContainer
                )
                Text(
                    text = "${pendingTrust.displayName} has proven possession of its persistent identity key on this secure connection.",
                    style = MaterialTheme.typography.bodyMedium,
                    color = MaterialTheme.colorScheme.onSecondaryContainer
                )
                Text(
                    text = "Identity: SHA-256 $shortFingerprint",
                    style = MaterialTheme.typography.bodySmall,
                    fontFamily = FontFamily.Monospace,
                    color = MaterialTheme.colorScheme.onSecondaryContainer
                )
                Text(
                    text = "Trusting remembers this cryptographic identity for future authenticated sessions. It does not automatically accept future file offers.",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(12.dp, Alignment.End)
                ) {
                    OutlinedButton(onClick = onRejectTrust) {
                        Text("Not now")
                    }
                    Button(onClick = onApproveTrust) {
                        Text("Trust device")
                    }
                }
            }
        }
    }
}
}
}
