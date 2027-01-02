package dev.glide.app.util

/**
 * Snapshot of smoothed transfer throughput, active elapsed time, ETA, and stall status (LAN-024).
 */
data class RateSnapshot(
    val speedBytesPerSec: Long,
    val isStalled: Boolean,
    val shouldEmitUiUpdate: Boolean,
    val elapsedMs: Long = 0L,
    val estimatedRemainingMs: Long? = null
)

/**
 * Tracks batch-level transfer speed using an Exponential Moving Average (EMA) and
 * bounds UI update frequency to <= 5 Hz (200 ms interval) in compliance with GLIDE_PERFORMANCE_PLAN.
 *
 * Key guarantees:
 * - Monotonic batch rate: Cumulative bytes transferred across all items in a batch are tracked,
 *   preventing throughput and progress drops when transitioning across item boundaries.
 * - Exponential Moving Average (EMA): Smooths bursty network/socket reads with alpha = 0.25.
 * - Active-only elapsed timing & smoothed ETA: Pauses timing during consent/verification/pause spans
 *   and suppresses first-packet ETA flicker via a 500 ms / 2-sample warmup gate.
 * - Stall detection: Flags [isStalled] = true if elapsed time exceeds [stallTimeoutMs] (default 2,000 ms)
 *   without any bytes transferred during an active transfer.
 * - Rate-limited updates (<= 5 Hz): Suppresses redundant UI state updates within [minSampleIntervalMs] (200 ms)
 *   during continuous streaming, while supporting immediate emissions on phase or item boundaries.
 * - Virtual clock support: Accepts an injectable [timeProvider] for 100% deterministic testability.
 */
class BatchTransferRateTracker(
    private val timeProvider: () -> Long = { System.currentTimeMillis() },
    val minSampleIntervalMs: Long = DEFAULT_MIN_SAMPLE_INTERVAL_MS,
    val stallTimeoutMs: Long = DEFAULT_STALL_TIMEOUT_MS,
    val emaAlpha: Double = DEFAULT_EMA_ALPHA
) {
    companion object {
        const val DEFAULT_MIN_SAMPLE_INTERVAL_MS = 200L // 5 Hz maximum UI update rate
        const val DEFAULT_STALL_TIMEOUT_MS = 2000L      // 2 seconds inactivity -> stalled
        const val DEFAULT_EMA_ALPHA = 0.25              // EMA weight on new sample
        const val ETA_WARMUP_MS = 500L
        const val MAX_ETA_MS = 356_400_000.0            // 99 hours
    }

    private var lastSampleTimeMs: Long = 0L
    private var lastBytes: Long = 0L
    private var lastActivityTimeMs: Long = 0L
    private var smoothedSpeed: Long = 0L
    private var isStalled: Boolean = false
    private var lastObservedItemIndex: Int = -1
    private var accumulatedElapsedMs: Long = 0L
    private var activeSegmentStartMs: Long = 0L
    private var validSpeedSamples: Int = 0
    private var smoothedEtaMs: Double? = null

    val totalActiveElapsedMs: Long
        get() = computeActiveElapsedMs(timeProvider())

    /**
     * Pauses active elapsed time accumulation during non-transferring phases (consent, pause, verify).
     */
    fun pauseTiming() {
        val now = timeProvider()
        if (activeSegmentStartMs > 0L) {
            accumulatedElapsedMs += (now - activeSegmentStartMs).coerceAtLeast(0L)
            activeSegmentStartMs = 0L
        }
    }

    /**
     * Resumes active elapsed time accumulation when entering [Transferring].
     */
    fun resumeTiming() {
        val now = timeProvider()
        if (activeSegmentStartMs == 0L) {
            activeSegmentStartMs = now
            lastSampleTimeMs = now
            lastActivityTimeMs = now
        }
    }

    /**
     * Resets the short-term speed window after a pause/verify break while preserving cumulative active elapsed time.
     */
    fun resetRateWindow(currentBytes: Long) {
        val now = timeProvider()
        lastBytes = currentBytes
        lastSampleTimeMs = now
        lastActivityTimeMs = now
        smoothedSpeed = 0L
        isStalled = false
        validSpeedSamples = 0
        smoothedEtaMs = null
    }

    /**
     * Updates progress with current [cumulativeBatchBytes] and returns a [RateSnapshot].
     *
     * @param cumulativeBatchBytes Total bytes transferred across the entire batch so far.
     * @param currentItemIndex Current ordinal or index of the item within the batch (to detect item boundaries).
     * @param forceImmediate If true (e.g. on phase/item transition or completion), forces [RateSnapshot.shouldEmitUiUpdate] = true.
     * @param totalBytes Optional total batch bytes for computing smoothed ETA remaining.
     * @param emitOnItemBoundary If false, item transitions respect [minSampleIntervalMs] (5 Hz) instead of forcing immediate recomposition.
     */
    fun updateProgress(
        cumulativeBatchBytes: Long,
        currentItemIndex: Int = 1,
        forceImmediate: Boolean = false,
        totalBytes: Long = 0L,
        emitOnItemBoundary: Boolean = true
    ): RateSnapshot {
        val now = timeProvider()

        // Detect item boundary transition
        val isItemBoundary = emitOnItemBoundary && lastObservedItemIndex != -1 && currentItemIndex != lastObservedItemIndex
        lastObservedItemIndex = currentItemIndex

        if (lastSampleTimeMs == 0L) {
            lastSampleTimeMs = now
            lastActivityTimeMs = now
            if (activeSegmentStartMs == 0L) {
                activeSegmentStartMs = now
            }
            lastBytes = cumulativeBatchBytes
            return RateSnapshot(
                speedBytesPerSec = 0L,
                isStalled = false,
                shouldEmitUiUpdate = true,
                elapsedMs = computeActiveElapsedMs(now),
                estimatedRemainingMs = null
            )
        }

        if (activeSegmentStartMs == 0L) {
            activeSegmentStartMs = now
        }

        val elapsedMs = now - lastSampleTimeMs
        val bytesDelta = (cumulativeBatchBytes - lastBytes).coerceAtLeast(0L)

        if (bytesDelta > 0L) {
            lastActivityTimeMs = now
            isStalled = false
        } else if (now - lastActivityTimeMs >= stallTimeoutMs) {
            isStalled = true
            smoothedSpeed = 0L
            smoothedEtaMs = null
            validSpeedSamples = 0
        }

        val shouldSample = elapsedMs >= minSampleIntervalMs || forceImmediate || isItemBoundary
        val activeElapsed = computeActiveElapsedMs(now)

        if (shouldSample && elapsedMs > 0L) {
            if (bytesDelta > 0L) {
                val dtSec = elapsedMs / 1000.0
                val instantRate = (bytesDelta / dtSec).toLong()
                smoothedSpeed = if (smoothedSpeed == 0L) {
                    instantRate
                } else {
                    ((smoothedSpeed * (1.0 - emaAlpha)) + (instantRate * emaAlpha)).toLong()
                }
                validSpeedSamples++
                lastBytes = cumulativeBatchBytes
                lastSampleTimeMs = now
            }
            val etaMs = computeEtaMs(cumulativeBatchBytes, totalBytes, activeElapsed, updateEma = true)
            return RateSnapshot(
                speedBytesPerSec = smoothedSpeed,
                isStalled = isStalled,
                shouldEmitUiUpdate = true,
                elapsedMs = activeElapsed,
                estimatedRemainingMs = etaMs
            )
        }

        val etaMs = if (forceImmediate || isItemBoundary) {
            computeEtaMs(cumulativeBatchBytes, totalBytes, activeElapsed, updateEma = false)
        } else {
            smoothedEtaMs?.toLong()
        }

        return RateSnapshot(
            speedBytesPerSec = smoothedSpeed,
            isStalled = isStalled,
            shouldEmitUiUpdate = forceImmediate || isItemBoundary,
            elapsedMs = activeElapsed,
            estimatedRemainingMs = etaMs
        )
    }

    /**
     * Evaluates elapsed time and silent-stream stall state on a periodic 1 Hz heartbeat when no byte updates arrived.
     */
    fun tick(cumulativeBatchBytes: Long, totalBytes: Long): RateSnapshot {
        val now = timeProvider()
        if (lastSampleTimeMs == 0L) {
            lastSampleTimeMs = now
            lastActivityTimeMs = now
            if (activeSegmentStartMs == 0L) {
                activeSegmentStartMs = now
            }
            lastBytes = cumulativeBatchBytes
        }

        val bytesDelta = (cumulativeBatchBytes - lastBytes).coerceAtLeast(0L)
        if (bytesDelta > 0L) {
            lastActivityTimeMs = now
            isStalled = false
        } else if (now - lastActivityTimeMs >= stallTimeoutMs) {
            isStalled = true
            smoothedSpeed = 0L
            smoothedEtaMs = null
            validSpeedSamples = 0
        }

        val activeElapsed = computeActiveElapsedMs(now)
        val etaMs = computeEtaMs(cumulativeBatchBytes, totalBytes, activeElapsed, updateEma = true)
        return RateSnapshot(
            speedBytesPerSec = smoothedSpeed,
            isStalled = isStalled,
            shouldEmitUiUpdate = true,
            elapsedMs = activeElapsed,
            estimatedRemainingMs = etaMs
        )
    }

    private fun computeActiveElapsedMs(nowMs: Long): Long {
        val segment = if (activeSegmentStartMs > 0L) (nowMs - activeSegmentStartMs).coerceAtLeast(0L) else 0L
        return accumulatedElapsedMs + segment
    }

    private fun computeEtaMs(
        cumulativeBatchBytes: Long,
        totalBytes: Long,
        activeElapsedMs: Long,
        updateEma: Boolean
    ): Long? {
        if (isStalled || totalBytes <= 0L || smoothedSpeed <= 0L) {
            if (isStalled || smoothedSpeed <= 0L) smoothedEtaMs = null
            return null
        }
        val remainingBytes = (totalBytes - cumulativeBatchBytes).coerceAtLeast(0L)
        if (remainingBytes <= 0L) {
            smoothedEtaMs = null
            return null
        }
        val warmupSatisfied = validSpeedSamples >= 2 || activeElapsedMs >= ETA_WARMUP_MS
        if (!warmupSatisfied) {
            return null
        }
        if (updateEma || smoothedEtaMs == null) {
            val rawEtaMs = ((remainingBytes.toDouble() / smoothedSpeed.toDouble()) * 1000.0)
                .coerceIn(1000.0, MAX_ETA_MS)
            smoothedEtaMs = when {
                smoothedEtaMs == null -> rawEtaMs
                rawEtaMs < smoothedEtaMs!! -> {
                    val blended = (smoothedEtaMs!! * 0.5) + (rawEtaMs * 0.5)
                    minOf(blended, rawEtaMs * 1.20)
                }
                else -> (smoothedEtaMs!! * 0.75) + (rawEtaMs * 0.25)
            }
        }
        return smoothedEtaMs?.toLong()?.coerceAtLeast(1000L)
    }

    /**
     * Resets tracker state on session start, retry, or teardown.
     */
    fun reset() {
        lastSampleTimeMs = 0L
        lastBytes = 0L
        lastActivityTimeMs = 0L
        smoothedSpeed = 0L
        isStalled = false
        lastObservedItemIndex = -1
        accumulatedElapsedMs = 0L
        activeSegmentStartMs = 0L
        validSpeedSamples = 0
        smoothedEtaMs = null
    }
}
