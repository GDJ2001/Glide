package dev.glide.transport.lan.framing

import dev.glide.core.domain.BulkRef
import dev.glide.core.domain.PeerId
import dev.glide.core.ports.BulkProgress
import dev.glide.core.ports.IncomingStream
import dev.glide.core.ports.InputStreamProvider
import dev.glide.core.ports.StreamExpectation
import dev.glide.core.stream.HashingInputStream
import dev.glide.core.transport.lan.LanRecord
import dev.glide.core.transport.lan.OwnedBufferStream
import dev.glide.core.transport.lan.OwnedTransferBuffer
import dev.glide.core.transport.lan.TransferBufferPool
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.channels.ReceiveChannel
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import java.io.BufferedInputStream
import java.io.ByteArrayInputStream
import java.io.Closeable
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.util.Collections
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Bridges framed LAN Profile 1 DATA and STREAM_END records with [TransferTransport] stream contracts (LAN-012, Section 6).
 *
 * Enforces:
 * - Registered typed [StreamExpectation] before any incoming DATA or STREAM_END is accepted.
 * - Single counted/hashed source preparation and 3-stage multicore transmission.
 * - Actual EOF verification after sending offered byte count.
 * - Strict length matching between actual transmitted bytes and STREAM_END record.
 * - Bounded pooled channels (~4 MiB receive window) and clean cancellation reclamation.
 */
class LanStreamBridge(
    private val bufferPool: TransferBufferPool = TransferBufferPool.SHARED
) : Closeable {

    private val preparedSources = Collections.synchronizedMap(mutableMapOf<BulkRef, InputStreamProvider>())
    private val expectedStreams = Collections.synchronizedMap(mutableMapOf<BulkRef, StreamExpectation>())
    private val activePipes = Collections.synchronizedMap(mutableMapOf<BulkRef, InboundStreamState>())

    private class InboundStreamState(
        val peerId: PeerId,
        val inputStream: ChannelBackedInputStream,
        val expectation: StreamExpectation,
        var receivedBytes: Long = 0L,
        var lastProgressBytes: Long = 0L,
        var lastProgressNanos: Long = System.nanoTime()
    )

    /**
     * Bounded pooled channel [InputStream] implementing [OwnedBufferStream] so [StreamHasher]
     * can consume incoming pooled chunks zero-copy across a 4 MiB (64-slot) read-ahead window
     * while preserving standard [InputStream] semantics for generic callers.
     */
    internal class ChannelBackedInputStream(
        capacity: Int = RECEIVE_CHANNEL_CAPACITY
    ) : InputStream(), OwnedBufferStream {

        private val channel = Channel<OwnedTransferBuffer>(
            capacity = capacity,
            onUndeliveredElement = { it.close() }
        )
        private val closed = AtomicBoolean(false)
        @Volatile private var streamError: Throwable? = null
        private var currentBuffer: OwnedTransferBuffer? = null
        private var currentOffset: Int = 0

        override fun receiveChannel(): ReceiveChannel<OwnedTransferBuffer> = channel

        suspend fun enqueue(buffer: OwnedTransferBuffer) {
            if (closed.get()) {
                buffer.close()
                throw IOException("Inbound stream is closed")
            }
            streamError?.let {
                buffer.close()
                throw IOException(it.message ?: "Inbound stream failed", it)
            }
            try {
                channel.send(buffer)
            } catch (t: Throwable) {
                buffer.close()
                throw IOException(t.message ?: "Inbound stream closed", t)
            }
        }

        fun enqueueBlocking(buffer: OwnedTransferBuffer) {
            if (closed.get()) {
                buffer.close()
                throw IOException("Inbound stream is closed")
            }
            streamError?.let {
                buffer.close()
                throw IOException(it.message ?: "Inbound stream failed", it)
            }
            val fast = channel.trySend(buffer)
            if (fast.isSuccess) return
            if (fast.isClosed) {
                buffer.close()
                val err = streamError ?: fast.exceptionOrNull()
                throw IOException(err?.message ?: "Inbound stream closed", err)
            }
            runBlocking { enqueue(buffer) }
        }

        fun completeEof() {
            channel.close()
        }

        fun fail(cause: Throwable) {
            streamError = cause
            closed.set(true)
            channel.close(cause)
            drainChannel()
        }

        private fun nextChunk(): Boolean {
            currentBuffer?.close()
            currentBuffer = null
            currentOffset = 0

            val immediate = channel.tryReceive()
            if (immediate.isSuccess) {
                currentBuffer = immediate.getOrNull()
                return currentBuffer != null
            }
            if (immediate.isClosed) {
                val err = immediate.exceptionOrNull() ?: streamError
                if (err != null) {
                    throw (err as? IOException) ?: IOException(err.message ?: "Stream error", err)
                }
                return false
            }

            val result = runBlocking { channel.receiveCatching() }
            if (result.isSuccess) {
                currentBuffer = result.getOrNull()
                return currentBuffer != null
            }
            val err = result.exceptionOrNull() ?: streamError
            if (err != null) {
                throw (err as? IOException) ?: IOException(err.message ?: "Stream error", err)
            }
            return false
        }

        override fun read(): Int {
            while (true) {
                val active = currentBuffer
                if (active != null && currentOffset < active.length) {
                    val value = active.data[currentOffset].toInt() and 0xFF
                    currentOffset++
                    if (currentOffset >= active.length) {
                        active.close()
                        currentBuffer = null
                        currentOffset = 0
                    }
                    return value
                }
                if (!nextChunk()) return -1
            }
        }

        override fun read(b: ByteArray, off: Int, len: Int): Int {
            if (len == 0) return 0
            while (true) {
                val active = currentBuffer
                if (active != null && currentOffset < active.length) {
                    val available = active.length - currentOffset
                    val toCopy = minOf(len, available)
                    System.arraycopy(active.data, currentOffset, b, off, toCopy)
                    currentOffset += toCopy
                    if (currentOffset >= active.length) {
                        active.close()
                        currentBuffer = null
                        currentOffset = 0
                    }
                    return toCopy
                }
                if (!nextChunk()) return -1
            }
        }

        override fun close() {
            if (closed.compareAndSet(false, true)) {
                currentBuffer?.close()
                currentBuffer = null
                channel.close()
                drainChannel()
            }
        }

        private fun drainChannel() {
            while (true) {
                val next = channel.tryReceive().getOrNull() ?: break
                next.close()
            }
        }
    }

    fun prepareStream(streamSource: InputStreamProvider): BulkRef {
        val bulkRef = BulkRef(UUID.randomUUID().toString())
        preparedSources[bulkRef] = streamSource
        return bulkRef
    }

    fun registerExpectedStream(expectation: StreamExpectation) {
        expectedStreams[expectation.bulkRef] = expectation
    }

    fun sendStream(
        peerId: PeerId,
        bulkRef: BulkRef,
        writer: LanRecordWriter
    ): Flow<BulkProgress> = flow {
        val provider = preparedSources[bulkRef]
            ?: throw IllegalStateException("Stream not prepared for bulkRef: ${bulkRef.value}")

        val openedStream = provider.openStream()
        val hashingStream = openedStream as? HashingInputStream
        val detached = hashingStream?.tryDetachForPipelinedRead()

        val cancellationCloseHook = currentCoroutineContext()[Job]?.invokeOnCompletion { cause ->
            if (cause != null) {
                try { openedStream.close() } catch (_: Throwable) {}
            }
        }

        try {
            emit(BulkProgress(bulkRef = bulkRef, bytesTransferred = 0L, isComplete = false))

            val transferredBytes = if (detached != null) {
                sendPipelinedWithHasher(
                    rawSource = detached.first,
                    expectedBytes = detached.second,
                    hashingStream = hashingStream,
                    bulkRef = bulkRef,
                    writer = writer,
                    onProgress = { transferred ->
                        emit(BulkProgress(bulkRef = bulkRef, bytesTransferred = transferred, isComplete = false))
                    }
                )
            } else {
                val expectedBytes = hashingStream?.expectedBytes
                sendDecoupledTwoStage(
                    sourceStream = openedStream,
                    expectedBytes = expectedBytes,
                    bulkRef = bulkRef,
                    writer = writer,
                    onProgress = { transferred ->
                        emit(BulkProgress(bulkRef = bulkRef, bytesTransferred = transferred, isComplete = false))
                    }
                )
            }

            if (detached == null && hashingStream != null) {
                hashingStream.proveEof()
            } else if (detached == null) {
                val extraCheck = openedStream.read()
                if (extraCheck != -1) {
                    throw IllegalStateException("Source yielded extra byte after expected EOF for $bulkRef")
                }
            }

            writer.writeStreamEnd(bulkRef = bulkRef, actualBytes = transferredBytes)
            emit(BulkProgress(bulkRef = bulkRef, bytesTransferred = transferredBytes, isComplete = true))
        } finally {
            cancellationCloseHook?.dispose()
            try { openedStream.close() } catch (_: Exception) {}
            preparedSources.remove(bulkRef)
        }
    }

    private suspend fun sendPipelinedWithHasher(
        rawSource: InputStream,
        expectedBytes: Long?,
        hashingStream: HashingInputStream,
        bulkRef: BulkRef,
        writer: LanRecordWriter,
        onProgress: suspend (Long) -> Unit
    ): Long {
        val readBufSize = when {
            expectedBytes == null || expectedBytes >= SEND_READ_BUFFER_BYTES -> SEND_READ_BUFFER_BYTES
            expectedBytes >= 64 * 1024 -> expectedBytes.toInt()
            else -> 16 * 1024
        }
        val bufferedSource = if (rawSource is BufferedInputStream) {
            rawSource
        } else {
            BufferedInputStream(rawSource, readBufSize)
        }

        val readToHash = Channel<OwnedTransferBuffer>(
            capacity = SEND_STAGE_CHANNEL_CAPACITY,
            onUndeliveredElement = { it.close() }
        )
        val hashToWrite = Channel<OwnedTransferBuffer>(
            capacity = SEND_STAGE_CHANNEL_CAPACITY,
            onUndeliveredElement = { it.close() }
        )

        var totalWritten = 0L
        var lastReportedBytes = 0L
        var lastReportedNanos = System.nanoTime()

        try {
            coroutineScope {
                // Stage 1 (Dispatchers.IO): Buffered sequential disk/URI read + EOF verification
                val readerJob = launch(Dispatchers.IO) {
                    var totalRead = 0L
                    try {
                        while (true) {
                            ensureActive()
                            val raw = bufferPool.rentRaw()
                            val maxRead = if (expectedBytes != null) {
                                val remaining = expectedBytes - totalRead
                                if (remaining <= 0L) {
                                    bufferPool.recycleRaw(raw)
                                    val extra = bufferedSource.read()
                                    if (extra != -1) {
                                        throw IllegalStateException(
                                            "Source yielded extra byte after expected EOF for $bulkRef"
                                        )
                                    }
                                    break
                                }
                                minOf(MAX_CHUNK_PAYLOAD_SIZE.toLong(), remaining).toInt()
                            } else {
                                MAX_CHUNK_PAYLOAD_SIZE
                            }

                            val count = try {
                                bufferedSource.read(raw, 0, maxRead)
                            } catch (t: Throwable) {
                                bufferPool.recycleRaw(raw)
                                throw t
                            }

                            if (count < 0) {
                                bufferPool.recycleRaw(raw)
                                if (expectedBytes != null && totalRead < expectedBytes) {
                                    throw EOFException(
                                        "Early EOF: expected $expectedBytes bytes, read $totalRead"
                                    )
                                }
                                break
                            }
                            if (count == 0) {
                                bufferPool.recycleRaw(raw)
                                continue
                            }

                            totalRead += count
                            readToHash.send(bufferPool.wrap(raw, count))
                        }
                        readToHash.close()
                    } catch (t: Throwable) {
                        readToHash.close(t)
                        if (t !is CancellationException) throw t
                    }
                }

                // Stage 2 (Dispatchers.Default): Dedicated CPU core SHA-256 digest computation
                val hasherJob = launch(Dispatchers.Default) {
                    var totalHashed = 0L
                    try {
                        for (buffer in readToHash) {
                            try {
                                hashingStream.updatePipelinedDigest(buffer.data, 0, buffer.length)
                                totalHashed += buffer.length
                                hashToWrite.send(buffer)
                            } catch (t: Throwable) {
                                buffer.close()
                                throw t
                            }
                        }
                        hashingStream.completePipelinedEof(totalHashed)
                        hashToWrite.close()
                    } catch (t: Throwable) {
                        hashToWrite.close(t)
                        if (t !is CancellationException) throw t
                    }
                }

                // Stage 3 (collector coroutine): Coalesced 1 MiB TLS frame writer
                try {
                    for (buffer in hashToWrite) {
                        try {
                            writer.writeData(
                                bulkRef = bulkRef,
                                chunk = buffer.data,
                                offset = 0,
                                length = buffer.length
                            )
                            totalWritten += buffer.length
                        } finally {
                            buffer.close()
                        }

                        val now = System.nanoTime()
                        if (shouldEmitProgress(totalWritten, lastReportedBytes, now, lastReportedNanos)) {
                            lastReportedBytes = totalWritten
                            lastReportedNanos = now
                            onProgress(totalWritten)
                        }
                    }
                } catch (t: Throwable) {
                    readerJob.cancel(CancellationException("Write stage failed", t))
                    hasherJob.cancel(CancellationException("Write stage failed", t))
                    throw t
                }
            }
        } finally {
            readToHash.cancel()
            hashToWrite.cancel()
            try { bufferedSource.close() } catch (_: Throwable) {}
        }
        return totalWritten
    }

    private suspend fun sendDecoupledTwoStage(
        sourceStream: InputStream,
        expectedBytes: Long?,
        bulkRef: BulkRef,
        writer: LanRecordWriter,
        onProgress: suspend (Long) -> Unit
    ): Long {
        val readToWrite = Channel<OwnedTransferBuffer>(
            capacity = SEND_STAGE_CHANNEL_CAPACITY,
            onUndeliveredElement = { it.close() }
        )

        var totalWritten = 0L
        var lastReportedBytes = 0L
        var lastReportedNanos = System.nanoTime()

        try {
            coroutineScope {
                val readerJob = launch(Dispatchers.IO) {
                    var totalRead = 0L
                    try {
                        while (true) {
                            ensureActive()
                            val raw = bufferPool.rentRaw()
                            val maxRead = if (expectedBytes != null) {
                                val remaining = expectedBytes - totalRead
                                if (remaining <= 0L) {
                                    bufferPool.recycleRaw(raw)
                                    val extra = sourceStream.read()
                                    if (extra != -1) {
                                        throw IllegalStateException(
                                            "Source yielded extra byte after expected EOF for $bulkRef"
                                        )
                                    }
                                    break
                                }
                                minOf(MAX_CHUNK_PAYLOAD_SIZE.toLong(), remaining).toInt()
                            } else {
                                MAX_CHUNK_PAYLOAD_SIZE
                            }

                            val count = try {
                                sourceStream.read(raw, 0, maxRead)
                            } catch (t: Throwable) {
                                bufferPool.recycleRaw(raw)
                                throw t
                            }

                            if (count < 0) {
                                bufferPool.recycleRaw(raw)
                                break
                            }
                            if (count == 0) {
                                bufferPool.recycleRaw(raw)
                                continue
                            }

                            totalRead += count
                            readToWrite.send(bufferPool.wrap(raw, count))
                        }
                        readToWrite.close()
                    } catch (t: Throwable) {
                        readToWrite.close(t)
                        if (t !is CancellationException) throw t
                    }
                }

                try {
                    for (buffer in readToWrite) {
                        try {
                            writer.writeData(
                                bulkRef = bulkRef,
                                chunk = buffer.data,
                                offset = 0,
                                length = buffer.length
                            )
                            totalWritten += buffer.length
                        } finally {
                            buffer.close()
                        }

                        val now = System.nanoTime()
                        if (shouldEmitProgress(totalWritten, lastReportedBytes, now, lastReportedNanos)) {
                            lastReportedBytes = totalWritten
                            lastReportedNanos = now
                            onProgress(totalWritten)
                        }
                    }
                } catch (t: Throwable) {
                    readerJob.cancel(CancellationException("Write stage failed", t))
                    throw t
                }
            }
        } finally {
            readToWrite.cancel()
        }
        return totalWritten
    }

    @Throws(IOException::class)
    suspend fun handleIncomingData(
        peerId: PeerId,
        bulkRef: BulkRef,
        buffer: OwnedTransferBuffer,
        onIncomingStream: (IncomingStream) -> Unit,
        onBulkProgress: (BulkProgress) -> Unit
    ) {
        val expectation = expectedStreams[bulkRef]
        if (expectation == null) {
            buffer.close()
            throw LanFramingException("Received DATA for unregistered bulkRef: ${bulkRef.value}")
        }

        var streamState = activePipes[bulkRef]
        if (streamState == null) {
            val stream = ChannelBackedInputStream(RECEIVE_CHANNEL_CAPACITY)
            streamState = InboundStreamState(peerId, stream, expectation)
            activePipes[bulkRef] = streamState
            onIncomingStream(IncomingStream(peerId = peerId, bulkRef = bulkRef, stream = stream))
        }

        val chunkLen = buffer.length
        if (streamState.receivedBytes + chunkLen > expectation.sizeBytes) {
            buffer.close()
            val error = LanFramingException(
                "Received bytes ${streamState.receivedBytes + chunkLen} exceeds expected ${expectation.sizeBytes}"
            )
            streamState.inputStream.fail(error)
            throw error
        }

        streamState.inputStream.enqueue(buffer)
        streamState.receivedBytes += chunkLen

        val now = System.nanoTime()
        if (shouldEmitProgress(
                totalBytes = streamState.receivedBytes,
                lastBytes = streamState.lastProgressBytes,
                nowNanos = now,
                lastNanos = streamState.lastProgressNanos,
                firstReport = streamState.lastProgressBytes == 0L
            )
        ) {
            streamState.lastProgressBytes = streamState.receivedBytes
            streamState.lastProgressNanos = now
            onBulkProgress(
                BulkProgress(
                    bulkRef = bulkRef,
                    bytesTransferred = streamState.receivedBytes,
                    isComplete = false
                )
            )
        }
    }

    @Throws(IOException::class)
    fun handleIncomingData(
        peerId: PeerId,
        record: LanRecord.Data,
        onIncomingStream: (IncomingStream) -> Unit,
        onBulkProgress: (BulkProgress) -> Unit
    ) {
        val expectation = expectedStreams[record.bulkRef]
            ?: throw LanFramingException("Received DATA for unregistered bulkRef: ${record.bulkRef.value}")

        var streamState = activePipes[record.bulkRef]
        if (streamState == null) {
            val stream = ChannelBackedInputStream(RECEIVE_CHANNEL_CAPACITY)
            streamState = InboundStreamState(peerId, stream, expectation)
            activePipes[record.bulkRef] = streamState
            onIncomingStream(IncomingStream(peerId = peerId, bulkRef = record.bulkRef, stream = stream))
        }

        val chunkLen = record.chunk.size
        if (streamState.receivedBytes + chunkLen > expectation.sizeBytes) {
            val error = LanFramingException(
                "Received bytes ${streamState.receivedBytes + chunkLen} exceeds expected ${expectation.sizeBytes}"
            )
            streamState.inputStream.fail(error)
            throw error
        }

        streamState.inputStream.enqueueBlocking(OwnedTransferBuffer.unpooled(record.chunk, chunkLen))
        streamState.receivedBytes += chunkLen

        val now = System.nanoTime()
        if (shouldEmitProgress(
                totalBytes = streamState.receivedBytes,
                lastBytes = streamState.lastProgressBytes,
                nowNanos = now,
                lastNanos = streamState.lastProgressNanos,
                firstReport = streamState.lastProgressBytes == 0L
            )
        ) {
            streamState.lastProgressBytes = streamState.receivedBytes
            streamState.lastProgressNanos = now
            onBulkProgress(
                BulkProgress(
                    bulkRef = record.bulkRef,
                    bytesTransferred = streamState.receivedBytes,
                    isComplete = false
                )
            )
        }
    }

    @Throws(IOException::class)
    fun handleIncomingStreamEnd(
        peerId: PeerId,
        record: LanRecord.StreamEnd,
        onIncomingStream: (IncomingStream) -> Unit,
        onBulkProgress: (BulkProgress) -> Unit
    ) {
        val expectation = expectedStreams.remove(record.bulkRef)
            ?: throw LanFramingException("Received STREAM_END for unregistered bulkRef: ${record.bulkRef.value}")

        if (record.actualBytes != expectation.sizeBytes) {
            activePipes.remove(record.bulkRef)?.inputStream?.fail(
                LanFramingException("STREAM_END byte count mismatch: expected ${expectation.sizeBytes}, got ${record.actualBytes}")
            )
            throw LanFramingException("STREAM_END byte count mismatch: expected ${expectation.sizeBytes}, got ${record.actualBytes}")
        }

        val streamState = activePipes.remove(record.bulkRef)
        if (streamState == null) {
            // Zero-byte file: emit empty InputStream
            onIncomingStream(IncomingStream(peerId = peerId, bulkRef = record.bulkRef, stream = ByteArrayInputStream(ByteArray(0))))
        } else {
            if (streamState.receivedBytes != record.actualBytes) {
                val err = LanFramingException(
                    "STREAM_END bytes mismatch: received ${streamState.receivedBytes}, declared ${record.actualBytes}"
                )
                streamState.inputStream.fail(err)
                throw err
            }
            streamState.inputStream.completeEof()
        }

        onBulkProgress(
            BulkProgress(
                bulkRef = record.bulkRef,
                bytesTransferred = record.actualBytes,
                isComplete = true
            )
        )
    }

    fun cancelPayload(bulkRef: BulkRef) {
        preparedSources.remove(bulkRef)
        expectedStreams.remove(bulkRef)
        val pipe = activePipes.remove(bulkRef)
        pipe?.inputStream?.close()
    }

    fun hasActiveInboundStreams(peerId: PeerId): Boolean =
        synchronized(activePipes) {
            activePipes.values.any { it.peerId == peerId }
        }

    fun failActiveInboundStreams(peerId: PeerId, cause: Throwable) {
        val toFail = mutableListOf<InboundStreamState>()
        synchronized(activePipes) {
            val iterator = activePipes.entries.iterator()
            while (iterator.hasNext()) {
                val entry = iterator.next()
                if (entry.value.peerId == peerId) {
                    toFail += entry.value
                    iterator.remove()
                }
            }
        }
        for (pipe in toFail) {
            pipe.inputStream.fail(cause)
        }
    }

    override fun close() {
        preparedSources.clear()
        expectedStreams.clear()
        val pipes = activePipes.values.toList()
        activePipes.clear()
        for (pipe in pipes) {
            pipe.inputStream.close()
        }
    }

    private fun shouldEmitProgress(
        totalBytes: Long,
        lastBytes: Long,
        nowNanos: Long,
        lastNanos: Long,
        firstReport: Boolean = false
    ): Boolean {
        if (firstReport) return true
        return (totalBytes - lastBytes) >= PROGRESS_BYTE_INTERVAL ||
            (nowNanos - lastNanos) >= PROGRESS_NANOS_INTERVAL
    }

    companion object {
        const val MAX_CHUNK_PAYLOAD_SIZE = 65520 // 64 KiB minus 16-byte UUID
        const val PIPE_BUFFER_SIZE = 64 * 1024 // Single slot chunk buffer ceiling
        const val RECEIVE_CHANNEL_CAPACITY = 64 // 64 x 64 KiB = ~4 MiB in-flight receive window
        private const val SEND_STAGE_CHANNEL_CAPACITY = 64 // 64 x 64 KiB = ~4 MiB per stage
        private const val SEND_READ_BUFFER_BYTES = 1024 * 1024 // 1 MiB sequential read buffer
        private const val PROGRESS_BYTE_INTERVAL = 4L * 1024L * 1024L // 4 MiB progress sample ceiling
        private const val PROGRESS_NANOS_INTERVAL = 100_000_000L // 100 ms progress sample ceiling
    }
}
