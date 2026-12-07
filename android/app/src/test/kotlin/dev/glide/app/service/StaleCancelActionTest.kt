package dev.glide.app.service

import dev.glide.app.ui.transfer.TransferUiState
import dev.glide.core.domain.DeviceRole
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.test.StandardTestDispatcher
import kotlinx.coroutines.test.resetMain
import kotlinx.coroutines.test.setMain
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

/**
 * Unit tests verifying that [TransferService] strictly rejects stale or mismatched
 * cancel intents and only cancels when the exact active session ID matches (GLIDE-029).
 */
@OptIn(ExperimentalCoroutinesApi::class)
class StaleCancelActionTest {

    private val testDispatcher = StandardTestDispatcher()
    private lateinit var service: TransferService
    private lateinit var runtime: TransferRuntime

    @Before
    fun setUp() {
        Dispatchers.setMain(testDispatcher)
        runtime = TransferRuntime.forTesting()
        service = TransferService().also { it.runtimeOverride = runtime }
    }

    @After
    fun tearDown() {
        runtime.resetForTesting()
        Dispatchers.resetMain()
    }

    @Test
    fun duplicateServiceStartKey_isIdempotentUntilReset() {
        assertTrue(service.claimStartRequestForTesting("nearby-sender:batch-1:peer-1"))
        assertFalse(service.claimStartRequestForTesting("nearby-sender:batch-1:peer-1"))

        assertTrue(service.claimStartRequestForTesting("nearby-sender:batch-1:peer-2"))
        assertFalse(service.claimStartRequestForTesting("nearby-sender:batch-1:peer-2"))

        service.resetStartRequestForTesting()
        assertTrue(service.claimStartRequestForTesting("nearby-sender:batch-1:peer-1"))
    }

    @Test
    fun policy_evaluatesStaleAndMatchingCancelActions() {
        val activeSession = "active-session-100"

        // 1. Exact match accepted
        assertTrue(TransferServicePolicy.shouldAcceptCancelAction(activeSession, activeSession))

        // 2. Mismatched session ID rejected as stale
        assertFalse(TransferServicePolicy.shouldAcceptCancelAction("old-stale-session-99", activeSession))

        // 3. Null or blank target session rejected
        assertFalse(TransferServicePolicy.shouldAcceptCancelAction(null, activeSession))
        assertFalse(TransferServicePolicy.shouldAcceptCancelAction("", activeSession))

        // 4. Null active session (already terminated) rejected
        assertFalse(TransferServicePolicy.shouldAcceptCancelAction(activeSession, null))
        assertFalse(TransferServicePolicy.shouldAcceptCancelAction(null, null))
    }

    @Test
    fun matchingSessionId_cancelsActiveSession() {
        val activeSessionId = "active-transfer-session-1"
        runtime.setTransferStateForTesting(
            TransferUiState.Transferring(
                sessionId = activeSessionId,
                role = DeviceRole.Sender,
                peerName = "Pixel 9 Pro",
                itemName = "test.txt",
                transferredBytes = 100L,
                totalBytes = 1000L,
                progressFraction = 0.1f
            )
        )

        val cancelled = service.handleCancelAction(activeSessionId)
        assertTrue(cancelled)

        val currentState = runtime.transferState.value
        assertTrue(currentState is TransferUiState.Cancelled)
        assertEquals(activeSessionId, currentState.sessionId)
    }

    @Test
    fun staleAcceptAndRejectActions_doNotAffectCurrentOffer() {
        val activeSessionId = "offer-session-1"
        runtime.setTransferStateForTesting(
            TransferUiState.AwaitingConsent(
                sessionId = activeSessionId,
                role = DeviceRole.Receiver,
                peerName = "Sender device",
                itemCount = 2,
                totalBytes = 2048L,
                firstItemName = "one.bin"
            )
        )

        assertFalse(service.handleAcceptAction("stale-offer-session"))
        assertFalse(service.handleRejectAction("stale-offer-session"))

        val current = runtime.transferState.value
        assertTrue(current is TransferUiState.AwaitingConsent)
        assertEquals(activeSessionId, current.sessionId)
    }

    @Test
    fun mismatchedSessionId_isRejectedAndActiveSessionContinues() {
        val activeSessionId = "active-transfer-session-1"
        val activeState = TransferUiState.Transferring(
            sessionId = activeSessionId,
            role = DeviceRole.Sender,
            peerName = "Pixel 9 Pro",
            itemName = "test.txt",
            transferredBytes = 100L,
            totalBytes = 1000L,
            progressFraction = 0.1f
        )
        runtime.setTransferStateForTesting(activeState)

        val cancelled = service.handleCancelAction("stale-session-999")
        assertFalse(cancelled)

        // Active transfer must NOT be cancelled!
        val currentState = runtime.transferState.value
        assertTrue(currentState is TransferUiState.Transferring)
        assertEquals(activeSessionId, currentState.sessionId)
        assertNotEquals("stale-session-999", currentState.sessionId)
    }

    @Test
    fun missingSessionId_isRejectedAndActiveSessionContinues() {
        val activeSessionId = "active-transfer-session-1"
        val activeState = TransferUiState.Transferring(
            sessionId = activeSessionId,
            role = DeviceRole.Sender,
            peerName = "Pixel 9 Pro",
            itemName = "test.txt",
            transferredBytes = 100L,
            totalBytes = 1000L,
            progressFraction = 0.1f
        )
        runtime.setTransferStateForTesting(activeState)

        val cancelled = service.handleCancelAction(null)
        assertFalse(cancelled)

        // Active transfer must NOT be cancelled!
        val currentState = runtime.transferState.value
        assertTrue(currentState is TransferUiState.Transferring)
        assertEquals(activeSessionId, currentState.sessionId)
    }

    @Test
    fun retainedResumeAttemptKeys_allowRepeatedResumeAttempts() {
        assertTrue(service.claimStartRequestForTesting("resume:batch-1:attempt-1"))
        assertFalse(service.claimStartRequestForTesting("resume:batch-1:attempt-1"))
        assertTrue(service.claimStartRequestForTesting("resume:batch-1:attempt-2"))
    }
}
