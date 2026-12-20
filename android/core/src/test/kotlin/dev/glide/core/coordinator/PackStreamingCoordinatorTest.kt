package dev.glide.core.coordinator

import dev.glide.core.domain.BatchId
import dev.glide.core.domain.BulkRef
import dev.glide.core.domain.CommittedFileHandle
import dev.glide.core.domain.DeviceRole
import dev.glide.core.domain.ItemId
import dev.glide.core.domain.PeerDevice
import dev.glide.core.domain.PeerId
import dev.glide.core.domain.SessionId
import dev.glide.core.domain.Sha256Digest
import dev.glide.core.domain.SourceHandle
import dev.glide.core.domain.StagingHandle
import dev.glide.core.domain.TransferBatch
import dev.glide.core.domain.TransferFailure
import dev.glide.core.domain.TransferItem
import dev.glide.core.pack.BoundedBytePipe
import dev.glide.core.ports.AdvertisingEvent
import dev.glide.core.ports.BulkProgress
import dev.glide.core.ports.ConnectionEvent
import dev.glide.core.ports.ControlMessage
import dev.glide.core.ports.DiscoveryEvent
import dev.glide.core.ports.IncomingStream
import dev.glide.core.ports.InputStreamProvider
import dev.glide.core.ports.ReceiveStore
import dev.glide.core.ports.SourceAccess
import dev.glide.core.ports.SourceMetadata
import dev.glide.core.ports.StreamExpectation
import dev.glide.core.ports.TransferTransport
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.emptyFlow
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.flow.receiveAsFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.InputStream
import java.io.OutputStream
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger

class PackStreamingCoordinatorTest {

    private class StreamingLoopbackTransport(
        val localPeerId: PeerId,
        private val corruptFirstPayloadByte: AtomicBoolean = AtomicBoolean(false)
    ) : TransferTransport {
        lateinit var remote: StreamingLoopbackTransport
        private val controlChannel = Channel<ControlMessage>(Channel.UNLIMITED)
        private val incomingStreamChannel = Channel<IncomingStream>(Channel.UNLIMITED)
        private val bulkProgressChannel = Channel<BulkProgress>(Channel.UNLIMITED)
        private val connectionEventsChannel = Channel<ConnectionEvent>(Channel.UNLIMITED)
        private val preparedStreams = ConcurrentHashMap<BulkRef, InputStream>()
        private val counter = AtomicInteger(0)
        val sentControlTypes = CopyOnWriteArrayList<String>()

        override suspend fun startDiscovery(serviceId: String): Flow<DiscoveryEvent> = emptyFlow()
        override suspend fun stopDiscovery() {}
        override suspend fun startAdvertising(serviceId: String, localDeviceName: String): Flow<AdvertisingEvent> = emptyFlow()
        override suspend fun stopAdvertising() {}
        override suspend fun initiateConnection(peerId: PeerId, localDeviceName: String) {}
        override suspend fun acceptConnection(peerId: PeerId) {}
        override suspend fun rejectConnection(peerId: PeerId) {}
        override fun observeConnectionEvents(): Flow<ConnectionEvent> = connectionEventsChannel.receiveAsFlow()

        override suspend fun sendControl(peerId: PeerId, payload: ByteArray) {
            val env = dev.glide.core.protocol.ProtocolCodec.decode(payload)
            sentControlTypes += env.type
            remote.controlChannel.send(ControlMessage(localPeerId, payload))
        }

        override fun observeControl(): Flow<ControlMessage> = controlChannel.receiveAsFlow()

        override suspend fun prepareStream(streamSource: InputStreamProvider): BulkRef {
            val ref = BulkRef("pack-bulk-${counter.incrementAndGet()}")
            preparedStreams[ref] = streamSource.openStream()
            return ref
        }

        override suspend fun markItemReady(bulkRef: BulkRef) {}
        override suspend fun registerExpectedStream(expectation: StreamExpectation) {}

        override suspend fun sendStream(peerId: PeerId, bulkRef: BulkRef): Flow<BulkProgress> = flow {
            val src = preparedStreams.remove(bulkRef)
                ?: throw IllegalStateException("Missing prepared stream $bulkRef")
            val pipe = BoundedBytePipe()
            remote.incomingStreamChannel.send(IncomingStream(localPeerId, bulkRef, pipe.inputStream))

            var sent = 0L
            val buf = ByteArray(16_384)
            var flipped = false
            try {
                while (true) {
                    val n = src.read(buf)
                    if (n < 0) break
                    if (corruptFirstPayloadByte.get() && !flipped && sent + n > 42) {
                        val idx = (42 - sent).toInt()
                        buf[idx] = (buf[idx].toInt() xor 0xFF).toByte()
                        flipped = true
                    }
                    pipe.outputStream.write(buf, 0, n)
                    sent += n
                    emit(BulkProgress(bulkRef, sent, false))
                }
                pipe.closeWriter(null)
                emit(BulkProgress(bulkRef, sent, true))
                remote.bulkProgressChannel.send(BulkProgress(bulkRef, sent, true))
            } catch (e: Throwable) {
                pipe.closeWriter(e)
                throw e
            }
        }

        override suspend fun sendStream(peerId: PeerId, bulkRef: BulkRef, streamSource: InputStreamProvider): Flow<BulkProgress> {
            preparedStreams.getOrPut(bulkRef) { streamSource.openStream() }
            return sendStream(peerId, bulkRef)
        }

        override fun observeIncomingStream(): Flow<IncomingStream> = incomingStreamChannel.receiveAsFlow()
        override fun observeBulkProgress(): Flow<BulkProgress> = bulkProgressChannel.receiveAsFlow()
        override suspend fun cancelPayload(bulkRef: BulkRef) {}
        override suspend fun disconnect(peerId: PeerId) {
            remote.connectionEventsChannel.send(ConnectionEvent.Disconnected(localPeerId))
        }
    }

    private class MemorySourceAccess(private val data: Map<SourceHandle, Pair<SourceMetadata, ByteArray>>) : SourceAccess {
        override suspend fun validateSource(handle: SourceHandle): SourceMetadata = data.getValue(handle).first
        override suspend fun openSource(handle: SourceHandle): InputStream = ByteArrayInputStream(data.getValue(handle).second)
    }

    private class MemoryReceiveStore : ReceiveStore {
        val stagedBytes = ConcurrentHashMap<String, ByteArrayOutputStream>()
        val committed = ConcurrentHashMap<String, ByteArray>()
        val discarded = CopyOnWriteArrayList<String>()

        override suspend fun hasAvailableSpace(requiredBytes: Long): Boolean = true

        override suspend fun prepareStaging(
            sessionId: SessionId,
            itemId: ItemId,
            expectedBytes: Long,
            displayName: String,
            mimeType: String,
            relativePath: String?
        ): StagingHandle {
            val handle = StagingHandle("stg-${itemId.value}")
            stagedBytes[handle.value] = ByteArrayOutputStream()
            return handle
        }

        override suspend fun openStagingOutput(handle: StagingHandle): OutputStream =
            stagedBytes.getValue(handle.value)

        override suspend fun commitVerified(handle: StagingHandle, digest: Sha256Digest): CommittedFileHandle {
            val bytes = stagedBytes.remove(handle.value)?.toByteArray() ?: ByteArray(0)
            committed[handle.value] = bytes
            return CommittedFileHandle("uri://${handle.value}")
        }

        override suspend fun discardStaging(handle: StagingHandle) {
            if (stagedBytes.remove(handle.value) != null) {
                discarded += handle.value
            }
        }
    }

    private fun createPair(corruptPayload: Boolean = false): Pair<StreamingLoopbackTransport, StreamingLoopbackTransport> {
        val s = StreamingLoopbackTransport(PeerId("sender-1"), AtomicBoolean(corruptPayload))
        val r = StreamingLoopbackTransport(PeerId("receiver-1"))
        s.remote = r
        r.remote = s
        return s to r
    }

    @Test
    fun packV1_fiveHundredSmallFiles_transfersAsSinglePackWithSingleVerifyPhase() = runBlocking {
        withTimeout(20_000L) {
            val (sTx, rTx) = createPair()
            val sources = mutableMapOf<SourceHandle, Pair<SourceMetadata, ByteArray>>()
            val sourceMap = mutableMapOf<ItemId, SourceHandle>()
            val items = mutableListOf<TransferItem>()
            for (i in 0 until 500) {
                val id = ItemId(UUID.randomUUID().toString())
                val bytes = if (i % 15 == 0) ByteArray(0) else "file-$i-data".toByteArray()
                val handle = SourceHandle("content://mem/$i")
                val rel = if (i % 4 == 0) "sub/file_$i.txt" else null
                sources[handle] = SourceMetadata("file_$i.txt", "text/plain", bytes.size.toLong(), rel) to bytes
                sourceMap[id] = handle
                items += TransferItem(id, "file_$i.txt", "text/plain", bytes.size.toLong(), relativePath = rel)
            }
            val batch = TransferBatch(BatchId(UUID.randomUUID().toString()), items)
            val receiveStore = MemoryReceiveStore()
            val sessionId = SessionId(UUID.randomUUID().toString())

            val sender = TransferCoordinator(
                sessionId = sessionId,
                role = DeviceRole.Sender,
                peerId = rTx.localPeerId,
                localDisplayName = "Sender",
                transport = sTx,
                sourceAccess = MemorySourceAccess(sources),
                receiveStore = MemoryReceiveStore(),
                scope = this,
                senderBatch = batch,
                sourceMap = sourceMap,
                ioDispatcher = Dispatchers.IO,
                enablePackStreaming = true
            )
            val receiver = TransferCoordinator(
                sessionId = sessionId,
                role = DeviceRole.Receiver,
                peerId = sTx.localPeerId,
                localDisplayName = "Receiver",
                transport = rTx,
                sourceAccess = MemorySourceAccess(emptyMap()),
                receiveStore = receiveStore,
                scope = this,
                ioDispatcher = Dispatchers.IO,
                enablePackStreaming = true
            )

            val receiverVerifyTransitions = AtomicInteger(0)
            val observerJob = launch {
                var prev: SessionPhase? = null
                receiver.state.collect { st ->
                    if (st.phase == SessionPhase.VerifyingItem && prev != SessionPhase.VerifyingItem) {
                        receiverVerifyTransitions.incrementAndGet()
                    }
                    prev = st.phase
                }
            }

            receiver.start()
            sender.start()
            while (receiver.state.value.phase != SessionPhase.AwaitingConsent) delay(10)
            receiver.acceptOffer()
            while (!sender.state.value.isTerminal || !receiver.state.value.isTerminal) delay(10)
            observerJob.cancel()

            assertEquals(SessionPhase.Completed, sender.state.value.phase)
            assertEquals(SessionPhase.Completed, receiver.state.value.phase)
            assertEquals(500, receiveStore.committed.size)
            assertEquals(1, sTx.sentControlTypes.count { it == "PACK_START" })
            assertEquals(0, sTx.sentControlTypes.count { it == "ITEM_START" })
            assertTrue("Expected <= 1 VerifyingItem phase transition for single pack", receiverVerifyTransitions.get() <= 1)

            sender.stop()
            receiver.stop()
        }
    }

    @Test
    fun packV1_corruptedStream_failsClosedAndDiscardsUnverifiedStaging() = runBlocking {
        withTimeout(15_000L) {
            val (sTx, rTx) = createPair(corruptPayload = true)
            val sources = mutableMapOf<SourceHandle, Pair<SourceMetadata, ByteArray>>()
            val sourceMap = mutableMapOf<ItemId, SourceHandle>()
            val items = mutableListOf<TransferItem>()
            for (i in 0 until 3) {
                val id = ItemId(UUID.randomUUID().toString())
                val bytes = "integrity-check-payload-$i".toByteArray()
                val handle = SourceHandle("content://mem/$i")
                sources[handle] = SourceMetadata("f$i.bin", "application/octet-stream", bytes.size.toLong()) to bytes
                sourceMap[id] = handle
                items += TransferItem(id, "f$i.bin", "application/octet-stream", bytes.size.toLong())
            }
            val receiveStore = MemoryReceiveStore()
            val sessionId = SessionId(UUID.randomUUID().toString())
            val sender = TransferCoordinator(
                sessionId = sessionId, role = DeviceRole.Sender, peerId = rTx.localPeerId,
                localDisplayName = "S", transport = sTx, sourceAccess = MemorySourceAccess(sources),
                receiveStore = MemoryReceiveStore(), scope = this,
                senderBatch = TransferBatch(BatchId(UUID.randomUUID().toString()), items),
                sourceMap = sourceMap, ioDispatcher = Dispatchers.IO, enablePackStreaming = true
            )
            val receiver = TransferCoordinator(
                sessionId = sessionId, role = DeviceRole.Receiver, peerId = sTx.localPeerId,
                localDisplayName = "R", transport = rTx, sourceAccess = MemorySourceAccess(emptyMap()),
                receiveStore = receiveStore, scope = this, ioDispatcher = Dispatchers.IO, enablePackStreaming = true
            )

            receiver.start()
            sender.start()
            while (receiver.state.value.phase != SessionPhase.AwaitingConsent) delay(10)
            receiver.acceptOffer()
            while (!sender.state.value.isTerminal || !receiver.state.value.isTerminal) delay(10)

            assertEquals(SessionPhase.Failed, receiver.state.value.phase)
            assertTrue(receiver.state.value.failure is TransferFailure.IntegrityMismatch)
            assertEquals(SessionPhase.Failed, sender.state.value.phase)
            assertEquals(0, receiveStore.committed.size)
            assertTrue(receiveStore.stagedBytes.isEmpty())

            sender.stop()
            receiver.stop()
        }
    }

    @Test
    fun packV1_fallbackToItemByItem_whenPeerDisablesPackStreaming() = runBlocking {
        withTimeout(15_000L) {
            val (sTx, rTx) = createPair()
            val sources = mutableMapOf<SourceHandle, Pair<SourceMetadata, ByteArray>>()
            val sourceMap = mutableMapOf<ItemId, SourceHandle>()
            val items = mutableListOf<TransferItem>()
            for (i in 0 until 3) {
                val id = ItemId(UUID.randomUUID().toString())
                val bytes = "legacy-$i".toByteArray()
                val handle = SourceHandle("content://mem/$i")
                sources[handle] = SourceMetadata("l$i.txt", "text/plain", bytes.size.toLong()) to bytes
                sourceMap[id] = handle
                items += TransferItem(id, "l$i.txt", "text/plain", bytes.size.toLong())
            }
            val receiveStore = MemoryReceiveStore()
            val sessionId = SessionId(UUID.randomUUID().toString())
            val sender = TransferCoordinator(
                sessionId = sessionId, role = DeviceRole.Sender, peerId = rTx.localPeerId,
                localDisplayName = "S", transport = sTx, sourceAccess = MemorySourceAccess(sources),
                receiveStore = MemoryReceiveStore(), scope = this,
                senderBatch = TransferBatch(BatchId(UUID.randomUUID().toString()), items),
                sourceMap = sourceMap, ioDispatcher = Dispatchers.IO, enablePackStreaming = true
            )
            val receiver = TransferCoordinator(
                sessionId = sessionId, role = DeviceRole.Receiver, peerId = sTx.localPeerId,
                localDisplayName = "R", transport = rTx, sourceAccess = MemorySourceAccess(emptyMap()),
                receiveStore = receiveStore, scope = this, ioDispatcher = Dispatchers.IO, enablePackStreaming = false
            )

            receiver.start()
            sender.start()
            while (receiver.state.value.phase != SessionPhase.AwaitingConsent) delay(10)
            receiver.acceptOffer()
            while (!sender.state.value.isTerminal || !receiver.state.value.isTerminal) delay(10)

            assertEquals(SessionPhase.Completed, sender.state.value.phase)
            assertEquals(SessionPhase.Completed, receiver.state.value.phase)
            assertEquals(3, receiveStore.committed.size)
            assertEquals(0, sTx.sentControlTypes.count { it == "PACK_START" })
            assertEquals(3, sTx.sentControlTypes.count { it == "ITEM_START" })

            sender.stop()
            receiver.stop()
        }
    }
}
