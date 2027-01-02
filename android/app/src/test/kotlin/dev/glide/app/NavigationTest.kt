package dev.glide.app

import androidx.navigation3.runtime.NavBackStack
import androidx.navigation3.runtime.NavKey
import dev.glide.app.navigation.GlideRoute
import dev.glide.app.navigation.QrScanPurpose
import dev.glide.app.navigation.ensureHomeRoot
import dev.glide.app.navigation.navigateBackOrHome
import dev.glide.app.navigation.nextRouteForPreparedSend
import dev.glide.app.navigation.popToHome
import dev.glide.app.navigation.pushIncomingShareRoute
import dev.glide.app.navigation.restartQrScanAfterPairingFailure
import dev.glide.app.navigation.returnToFileSelectionAfterSend
import dev.glide.core.domain.BatchId
import kotlinx.serialization.json.Json
import kotlinx.serialization.modules.SerializersModule
import kotlinx.serialization.modules.polymorphic
import kotlinx.serialization.modules.subclass
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class NavigationTest {

    private val json = Json {
        serializersModule = SerializersModule {
            polymorphic(GlideRoute::class) {
                subclass(GlideRoute.Home::class)
                subclass(GlideRoute.Selection::class)
                subclass(GlideRoute.Discovery::class)
                subclass(GlideRoute.ReceiveReadiness::class)
                subclass(GlideRoute.Transfer::class)
                subclass(GlideRoute.History::class)
                subclass(GlideRoute.Settings::class)
                subclass(GlideRoute.PairDevice::class)
                subclass(GlideRoute.QrScanner::class)
            }
        }
    }

    @Test
    fun homeRoute_serializationRoundTrip() {
        val serialized = json.encodeToString(GlideRoute.serializer(), GlideRoute.Home)
        val deserialized = json.decodeFromString(GlideRoute.serializer(), serialized)
        assertEquals(GlideRoute.Home, deserialized)
    }

    @Test
    fun pairDeviceRoute_serializationRoundTrip() {
        val serialized = json.encodeToString(GlideRoute.serializer(), GlideRoute.PairDevice)
        val deserialized = json.decodeFromString(GlideRoute.serializer(), serialized)
        assertEquals(GlideRoute.PairDevice, deserialized)
    }

    @Test
    fun selectionRoute_serializationRoundTrip() {
        val serialized = json.encodeToString(GlideRoute.serializer(), GlideRoute.Selection())
        val deserialized = json.decodeFromString(GlideRoute.serializer(), serialized)
        assertEquals(GlideRoute.Selection(), deserialized)
    }

    @Test
    fun selectionRoute_withInitialUris_serializationRoundTrip() {
        val original = GlideRoute.Selection(listOf("content://media/external/images/media/1", "content://media/external/images/media/2"))
        val serialized = json.encodeToString(GlideRoute.serializer(), original)
        val deserialized = json.decodeFromString(GlideRoute.serializer(), serialized)
        assertEquals(original, deserialized)
        assertEquals(2, (deserialized as GlideRoute.Selection).initialUris.size)
    }

    @Test
    fun savedDeviceSend_keepsIdentityThroughSelectionAndReturnsWithoutQr() {
        val selection = GlideRoute.Selection(pairedPeerFingerprintHex = "a".repeat(64))
        val restored = json.decodeFromString(
            GlideRoute.serializer(),
            json.encodeToString(GlideRoute.serializer(), selection)
        )
        assertEquals(selection, restored)
        val transfer = GlideRoute.Transfer(
            sessionId = "trusted-send-1",
            batchId = "batch-1",
            pairedPeerFingerprintHex = selection.pairedPeerFingerprintHex
        )
        val backStack = NavBackStack<NavKey>(GlideRoute.Home)
        backStack.add(selection)
        backStack.add(transfer)
        assertTrue(returnToFileSelectionAfterSend(backStack, transfer))
        assertEquals(listOf(GlideRoute.Home, selection), backStack.toList())
    }

    @Test
    fun preparedSavedDeviceSend_startsTrustedReconnectAndSkipsQrDiscovery() {
        val batchId = BatchId("12345678-1234-4234-9234-123456789abc")
        val fingerprint = "a".repeat(64)
        val requests = mutableListOf<Pair<BatchId, String>>()
        val destination = nextRouteForPreparedSend(
            batchId, fingerprint, listOf("content://example/file")
        ) { selectedBatch, selectedFingerprint ->
            requests += selectedBatch to selectedFingerprint
        }
        assertEquals(listOf(batchId to fingerprint), requests)
        assertTrue(destination is GlideRoute.Transfer)
        assertEquals(fingerprint, (destination as GlideRoute.Transfer).pairedPeerFingerprintHex)
        assertEquals(batchId.value, destination.batchId)
    }

    @Test
    fun preparedQuickShare_usesDiscoveryWithoutStartingTrustedReconnect() {
        val destination = nextRouteForPreparedSend(
            BatchId("12345678-1234-4234-9234-123456789abd"), null, listOf("content://example/file")
        ) { _, _ -> error("Quick sharing must not start trusted reconnect") }
        assertEquals(
            GlideRoute.Discovery("12345678-1234-4234-9234-123456789abd", listOf("content://example/file")),
            destination
        )
    }

    @Test
    fun discoveryRoute_serializationRoundTrip() {
        val original = GlideRoute.Discovery(batchId = "batch-1", sourceHandles = listOf("handle-1", "handle-2"))
        val serialized = json.encodeToString(GlideRoute.serializer(), original)
        val deserialized = json.decodeFromString(GlideRoute.serializer(), serialized)
        assertEquals(original, deserialized)
    }

    @Test
    fun receiveReadinessRoute_serializationRoundTrip() {
        val original = GlideRoute.ReceiveReadiness
        val serialized = json.encodeToString(GlideRoute.serializer(), original)
        val deserialized = json.decodeFromString(GlideRoute.serializer(), serialized)
        assertEquals(original, deserialized)
    }

    @Test
    fun transferRoute_serializationRoundTrip() {
        val original = GlideRoute.Transfer(sessionId = "test-session-123")
        val serialized = json.encodeToString(GlideRoute.serializer(), original)
        val deserialized = json.decodeFromString(GlideRoute.serializer(), serialized)
        assertEquals(original, deserialized)
        assertEquals("test-session-123", (deserialized as GlideRoute.Transfer).sessionId)
    }

    @Test
    fun backStack_pushAndPopTransitions() {
        val backStack = NavBackStack<GlideRoute>(GlideRoute.Home)
        assertEquals(1, backStack.size)
        assertEquals(GlideRoute.Home, backStack.last())

        // Navigate to Transfer
        val transferRoute = GlideRoute.Transfer("tx-456")
        backStack.add(transferRoute)
        assertEquals(2, backStack.size)
        assertEquals(transferRoute, backStack.last())

        // Pop back to Home
        val popped = backStack.removeAt(backStack.lastIndex)
        assertEquals(transferRoute, popped)
        assertEquals(1, backStack.size)
        assertEquals(GlideRoute.Home, backStack.last())
    }

    @Test
    fun qrScannerRoute_preservesPurposeBatchAndFreshAttempt() {
        val original = GlideRoute.QrScanner(
            batchId = "batch-1",
            purpose = QrScanPurpose.SEND_TO_RECEIVER,
            scanAttemptId = "new-attempt"
        )
        val serialized = json.encodeToString(GlideRoute.serializer(), original)
        val deserialized = json.decodeFromString(GlideRoute.serializer(), serialized)
        assertEquals(original, deserialized)
    }

    @Test
    fun failedSenderQrPairing_opensFreshScannerAndKeepsSelectedBatch() {
        val previousScanner = GlideRoute.QrScanner(batchId = "batch-1")
        val failedTransfer = GlideRoute.Transfer(sessionId = "send-lan-failed", batchId = "batch-1")
        val backStack = NavBackStack<NavKey>(GlideRoute.Home)
        backStack.add(GlideRoute.Selection())
        backStack.add(previousScanner)
        backStack.add(failedTransfer)

        val restarted = restartQrScanAfterPairingFailure(backStack, failedTransfer, "new-attempt")

        assertEquals(3, backStack.size)
        assertEquals(restarted, backStack.last())
        assertEquals("batch-1", restarted?.batchId)
        assertEquals(QrScanPurpose.SEND_TO_RECEIVER, restarted?.purpose)
        assertEquals("new-attempt", restarted?.scanAttemptId)
    }

    @Test
    fun failedReceiverQrPairing_keepsReceivePurposeAndDiscardsOldScanner() {
        val previousScanner = GlideRoute.QrScanner(purpose = QrScanPurpose.RECEIVE_FROM_SENDER)
        val failedTransfer = GlideRoute.Transfer(sessionId = "receive-lan-failed")
        val backStack = NavBackStack<NavKey>(GlideRoute.Home)
        backStack.add(previousScanner)
        backStack.add(failedTransfer)

        val restarted = restartQrScanAfterPairingFailure(backStack, failedTransfer, "retry-receive")

        assertEquals(2, backStack.size)
        assertEquals(restarted, backStack.last())
        assertEquals(QrScanPurpose.RECEIVE_FROM_SENDER, restarted?.purpose)
        assertEquals("retry-receive", restarted?.scanAttemptId)
    }

    @Test
    fun completedSenderQrTransfer_returnsToExistingSelectionAndRemovesScanner() {
        val selection = GlideRoute.Selection(listOf("content://selected-file"))
        val transfer = GlideRoute.Transfer("send-lan-complete", "batch-1")
        val backStack = NavBackStack<NavKey>(GlideRoute.Home)
        backStack.add(selection)
        backStack.add(GlideRoute.Discovery(batchId = "batch-1"))
        backStack.add(GlideRoute.QrScanner(batchId = "batch-1"))
        backStack.add(transfer)

        assertTrue(returnToFileSelectionAfterSend(backStack, transfer))
        assertEquals(listOf(GlideRoute.Home, selection), backStack.toList())
    }

    @Test
    fun completedSenderWithoutSelection_opensFileSelectionWithPreviousSources() {
        val transfer = GlideRoute.Transfer("send-saved-device", "batch-2")
        val backStack = NavBackStack<NavKey>(GlideRoute.Home)
        backStack.add(transfer)

        assertTrue(returnToFileSelectionAfterSend(backStack, transfer, listOf("content://selected-file")))
        assertEquals(GlideRoute.Selection(listOf("content://selected-file")), backStack.last())
    }

    @Test
    fun shareSheetColdStart_backAlwaysReturnsToHome() {
        val selection = GlideRoute.Selection(listOf("content://media/external/file/1"))
        val backStack = NavBackStack<NavKey>(GlideRoute.Home, selection)

        assertTrue(navigateBackOrHome(backStack))
        assertEquals(listOf(GlideRoute.Home), backStack.toList())
    }

    @Test
    fun degenerateSelectionOnlyBackStack_failSafeAnchorsHomeAndReturnsToHome() {
        val selection = GlideRoute.Selection(listOf("content://media/external/file/1"))
        val backStack = NavBackStack<NavKey>(selection)

        assertTrue(navigateBackOrHome(backStack))
        assertEquals(listOf(GlideRoute.Home), backStack.toList())
    }

    @Test
    fun popToHome_clearsWorkflowAndGuaranteesHomeRoot() {
        val selection = GlideRoute.Selection(listOf("content://media/external/file/1"))
        val transfer = GlideRoute.Transfer("send-1", "batch-1")
        val backStack = NavBackStack<NavKey>(selection, transfer)

        popToHome(backStack)
        assertEquals(listOf(GlideRoute.Home), backStack.toList())
    }

    @Test
    fun pushIncomingShareRoute_replacesPriorSelectionAndKeepsHomeRoot() {
        val firstShare = GlideRoute.Selection(listOf("content://media/1"))
        val secondShare = GlideRoute.Selection(listOf("content://media/2"))
        val backStack = NavBackStack<NavKey>(GlideRoute.Home, firstShare, GlideRoute.Discovery(batchId = "b1"))

        pushIncomingShareRoute(backStack, secondShare)
        assertEquals(listOf(GlideRoute.Home, secondShare), backStack.toList())

        val empty = NavBackStack<NavKey>()
        ensureHomeRoot(empty)
        assertEquals(listOf(GlideRoute.Home), empty.toList())
    }
}
