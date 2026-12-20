package dev.glide.app.service

import dev.glide.app.ui.transfer.TransferUiState
import dev.glide.core.coordinator.ItemPhase
import dev.glide.core.coordinator.ItemTransferState
import dev.glide.core.coordinator.SessionPhase
import dev.glide.core.coordinator.SessionState
import dev.glide.core.domain.BatchId
import dev.glide.core.domain.DeviceRole
import dev.glide.core.domain.ItemId
import dev.glide.core.domain.SessionId
import dev.glide.core.domain.TransferBatch
import dev.glide.core.domain.TransferItem
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.UUID

class TransferStatePresenterTest {

    @Test
    fun rapidTwoHundredSmallItems_neverSwapsToVerifyingCardAndThrottlesToFiveHz() {
        var virtualMs = 1_000L
        val presenter = TransferStatePresenter { virtualMs }

        val items = (0 until 200).map { idx ->
            TransferItem(
                id = ItemId(UUID.randomUUID().toString()),
                name = "small_$idx.txt",
                mimeType = "text/plain",
                sizeBytes = 100L
            )
        }
        val batch = TransferBatch(BatchId(UUID.randomUUID().toString()), items)
        val sessionId = SessionId(UUID.randomUUID().toString())
        val itemStates = items.associate { it.id to ItemTransferState(it) }.toMutableMap()

        var current: TransferUiState = TransferUiState.Idle
        var emittedUpdates = 0
        var sawIntermediateVerifying = false

        for (i in items.indices) {
            val item = items[i]
            virtualMs += 5L // 5 ms per tiny file -> 1,000 ms total across 200 files

            // Streaming phase
            itemStates[item.id] = ItemTransferState(item, phase = ItemPhase.Streaming, transferredBytes = 100L)
            val streamingState = SessionState(
                sessionId = sessionId,
                role = DeviceRole.Receiver,
                phase = SessionPhase.TransferringItem,
                batch = batch,
                currentItemIndex = i,
                itemStates = itemStates.toMap()
            )
            presenter.present(streamingState, "Laptop", null, emptyMap(), current)?.let {
                current = it
                emittedUpdates++
                if (it is TransferUiState.Verifying) sawIntermediateVerifying = true
            }

            // Intermediate VerifyingItem phase
            itemStates[item.id] = ItemTransferState(item, phase = ItemPhase.Verifying, transferredBytes = 100L)
            val verifyState = streamingState.copy(phase = SessionPhase.VerifyingItem, itemStates = itemStates.toMap())
            presenter.present(verifyState, "Laptop", null, emptyMap(), current)?.let {
                current = it
                emittedUpdates++
                if (i < items.lastIndex && it is TransferUiState.Verifying) {
                    sawIntermediateVerifying = true
                }
            }

            itemStates[item.id] = ItemTransferState(item, phase = ItemPhase.Verified, transferredBytes = 100L)
        }

        assertFalse("Intermediate small items must NOT swap to Verifying card", sawIntermediateVerifying)
        // 1000 ms total at 200 ms (5 Hz) + initial + final verifying = <= 8 emissions (vs 400 before!)
        assertTrue("Expected <= 8 UI emissions across 200 small items in 1s, got $emittedUpdates", emittedUpdates <= 8)
        assertEquals(TransferUiState.Verifying::class, current::class)
    }
}
