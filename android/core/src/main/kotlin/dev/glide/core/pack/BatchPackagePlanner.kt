package dev.glide.core.pack

import dev.glide.core.domain.TransferItem

sealed interface TransferExecutionUnit {
    val startItemIndex: Int
    val itemCount: Int

    data class SingleItem(
        val itemIndex: Int,
        val item: TransferItem
    ) : TransferExecutionUnit {
        override val startItemIndex: Int get() = itemIndex
        override val itemCount: Int get() = 1
    }

    data class CoalescedPack(
        override val startItemIndex: Int,
        val items: List<TransferItem>,
        val packedStreamBytes: Long
    ) : TransferExecutionUnit {
        override val itemCount: Int get() = items.size
    }
}

/**
 * Pure-JVM deterministic planner that partitions accepted multi-file batches into
 * coalesced `pack-v1` streams (or standalone single items for legacy fallback and
 * giant resumable files).
 */
object BatchPackagePlanner {
    const val MAX_PACK_STREAM_BYTES: Long = 34_359_738_368L // 32 GiB
    const val STANDALONE_RESUME_ITEM_THRESHOLD_BYTES: Long = 1_048_576L // 1 MiB (matches resume-v1 Merkle chunk size)

    fun plan(
        items: List<TransferItem>,
        packV1Negotiated: Boolean,
        resumeV1Negotiated: Boolean
    ): List<TransferExecutionUnit> {
        if (items.isEmpty()) return emptyList()
        if (!packV1Negotiated || items.size < 2) {
            return items.mapIndexed { idx, item ->
                TransferExecutionUnit.SingleItem(itemIndex = idx, item = item)
            }
        }

        val units = mutableListOf<TransferExecutionUnit>()
        var runStart = 0
        val currentRun = mutableListOf<TransferItem>()
        var currentPayloadBytes = 0L

        fun flushRun() {
            if (currentRun.isEmpty()) return
            if (currentRun.size >= 2) {
                val packedBytes = GlidePackStreamCodec.expectedPackedBytes(currentRun)
                units += TransferExecutionUnit.CoalescedPack(
                    startItemIndex = runStart,
                    items = currentRun.toList(),
                    packedStreamBytes = packedBytes
                )
            } else {
                units += TransferExecutionUnit.SingleItem(
                    itemIndex = runStart,
                    item = currentRun[0]
                )
            }
            currentRun.clear()
            currentPayloadBytes = 0L
        }

        for ((index, item) in items.withIndex()) {
            val forceStandalone = resumeV1Negotiated && item.sizeBytes >= STANDALONE_RESUME_ITEM_THRESHOLD_BYTES
            if (forceStandalone) {
                flushRun()
                units += TransferExecutionUnit.SingleItem(itemIndex = index, item = item)
                runStart = index + 1
                continue
            }

            if (currentRun.isNotEmpty()) {
                val candidateSize = currentRun.size + 1
                val candidatePayload = Math.addExact(currentPayloadBytes, item.sizeBytes)
                val candidatePackedBytes = Math.addExact(
                    GlidePackStreamCodec.PACK_HEADER_BYTES.toLong(),
                    Math.addExact(
                        candidateSize.toLong() * GlidePackStreamCodec.ENTRY_FRAMING_BYTES.toLong(),
                        candidatePayload
                    )
                )
                if (candidatePackedBytes > MAX_PACK_STREAM_BYTES) {
                    flushRun()
                    runStart = index
                }
            } else {
                runStart = index
            }

            currentRun += item
            currentPayloadBytes = Math.addExact(currentPayloadBytes, item.sizeBytes)
        }

        flushRun()
        return units
    }
}
