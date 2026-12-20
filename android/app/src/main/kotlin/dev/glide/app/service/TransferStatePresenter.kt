package dev.glide.app.service

import dev.glide.app.ui.transfer.TransferUiState
import dev.glide.app.ui.transfer.toUiState
import dev.glide.app.util.BatchTransferRateTracker
import dev.glide.core.coordinator.SessionPhase
import dev.glide.core.coordinator.SessionState

/** Maps coordinator state to a bounded-rate UI stream without owning the session. */
internal class TransferStatePresenter(timeProvider: () -> Long) {
    private val rateTracker = BatchTransferRateTracker(timeProvider = timeProvider)
    private var lastPhase: SessionPhase? = null
    private var activeSessionId: String? = null
    private var sessionBaselineBytes: Long = -1L
    private var sessionHighestBytes: Long = 0L

    fun present(
        sessionState: SessionState,
        peerDisplayName: String,
        committedFileKey: String?,
        committedItemKeys: Map<String, String>,
        current: TransferUiState
    ): TransferUiState? {
        val sid = sessionState.sessionId.value
        if (activeSessionId != null && activeSessionId != sid) {
            reset()
        }
        activeSessionId = sid

        val base = sessionState.toUiState(
            peerDisplayName = peerDisplayName,
            committedFileKey = committedFileKey,
            committedItemKeys = committedItemKeys
        )
        val phaseChanged = sessionState.phase != lastPhase
        val wasActivelyTransferring = lastPhase == SessionPhase.TransferringItem

        // Suppress rapid intermediate Verifying card swaps during multi-file fallback transfers.
        val suppressIntermediateVerify =
            base is TransferUiState.Verifying &&
                current is TransferUiState.Transferring &&
                base.itemCount > 1 &&
                base.itemIndex < base.itemCount

        if (suppressIntermediateVerify) {
            return null
        }

        lastPhase = sessionState.phase

        val isActivelyTransferring = base is TransferUiState.Transferring &&
            (sessionState.phase == SessionPhase.TransferringItem || base.transferredBytes > 0L)

        if (!isActivelyTransferring) {
            rateTracker.pauseTiming()
            if (base is TransferUiState.Completed) {
                val durationMs = rateTracker.totalActiveElapsedMs
                val transferredForAvg = if (sessionBaselineBytes >= 0L) {
                    (sessionHighestBytes - sessionBaselineBytes).coerceAtLeast(0L)
                } else {
                    base.totalBytes
                }.let { if (it > 0L) it else base.totalBytes }
                val avgSpeed = if (durationMs > 0L && transferredForAvg > 0L) {
                    ((transferredForAvg.toDouble() / durationMs.toDouble()) * 1000.0).toLong()
                } else {
                    0L
                }
                return base.copy(
                    durationMs = durationMs,
                    averageSpeedBytesPerSec = avgSpeed
                )
            }
            return base
        }

        if (sessionBaselineBytes < 0L) {
            sessionBaselineBytes = base.transferredBytes
        }
        if (base.transferredBytes > sessionHighestBytes) {
            sessionHighestBytes = base.transferredBytes
        }

        if (!wasActivelyTransferring && phaseChanged && current !is TransferUiState.Transferring) {
            rateTracker.resetRateWindow(base.transferredBytes)
            rateTracker.resumeTiming()
        } else if (sessionState.phase == SessionPhase.TransferringItem) {
            rateTracker.resumeTiming()
        }

        val snapshot = rateTracker.updateProgress(
            cumulativeBatchBytes = base.transferredBytes,
            currentItemIndex = base.itemIndex,
            forceImmediate = phaseChanged && current !is TransferUiState.Transferring,
            totalBytes = base.totalBytes,
            emitOnItemBoundary = false
        )
        return if (snapshot.shouldEmitUiUpdate || current !is TransferUiState.Transferring) {
            base.copy(
                speedBytesPerSec = snapshot.speedBytesPerSec,
                isStalled = snapshot.isStalled,
                elapsedMs = snapshot.elapsedMs,
                estimatedRemainingMs = snapshot.estimatedRemainingMs
            )
        } else {
            null
        }
    }

    /**
     * Advances elapsed duration and evaluates 2s silent-stream stall detection on the 1 Hz active ticker.
     */
    fun tick(current: TransferUiState): TransferUiState? {
        if (current !is TransferUiState.Transferring) return null
        if (lastPhase != SessionPhase.TransferringItem && current.transferredBytes <= 0L) return null

        val snap = rateTracker.tick(current.transferredBytes, current.totalBytes)
        val elapsedSecChanged = (snap.elapsedMs / 1000L) != (current.elapsedMs / 1000L)
        if (snap.isStalled != current.isStalled ||
            snap.speedBytesPerSec != current.speedBytesPerSec ||
            snap.estimatedRemainingMs != current.estimatedRemainingMs ||
            elapsedSecChanged
        ) {
            return current.copy(
                speedBytesPerSec = snap.speedBytesPerSec,
                isStalled = snap.isStalled,
                elapsedMs = snap.elapsedMs,
                estimatedRemainingMs = snap.estimatedRemainingMs
            )
        }
        return null
    }

    fun reset() {
        lastPhase = null
        activeSessionId = null
        sessionBaselineBytes = -1L
        sessionHighestBytes = 0L
        rateTracker.reset()
    }
}
