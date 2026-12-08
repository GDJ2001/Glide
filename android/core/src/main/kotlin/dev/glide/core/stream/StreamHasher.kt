package dev.glide.core.stream

import dev.glide.core.domain.ProtocolLimits
import dev.glide.core.domain.Sha256Digest
import dev.glide.core.transport.lan.OwnedBufferStream
import dev.glide.core.transport.lan.OwnedTransferBuffer
import dev.glide.core.transport.lan.TransferBufferPool
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.channels.ClosedReceiveChannelException
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.launch
import java.io.EOFException
import java.io.InputStream
import java.io.OutputStream
import java.security.MessageDigest
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Result of computing a streaming SHA-256 digest over an input stream.
 */
data class HashingResult(
    val sizeBytes: Long,
    val digest: Sha256Digest
)

/**
 * Streaming utility for reading, counting, and hashing binary source streams with bounded buffers.
 * Enforces strict byte counts, early EOF detection, extra byte detection, and descriptor closure on cancellation.
 *
 * Streams at or above [PIPELINE_THRESHOLD_BYTES] (or backed by [OwnedBufferStream]) execute on a
 * bounded 3-stage multicore producer/consumer pipeline (IO reader -> Default hasher -> IO writer)
 * matching Desktop `DesktopTransferEngine`.
 */
object StreamHasher {

    const val BUFFER_SIZE_32_KIB: Int = 32 * 1024 // 32 KiB bounded buffer
    const val DEFAULT_BUFFER_SIZE: Int = 65_536 // 64 KiB bounded buffer (default)
    const val BUFFER_SIZE_256_KIB: Int = 256 * 1024 // 256 KiB bounded buffer (upper budget bound)
    internal const val PIPELINE_THRESHOLD_BYTES: Long = 512L * 1024L
    internal const val PIPELINE_QUEUE_CAPACITY: Int = 64

    private val HEX_CHARS = charArrayOf(
        '0', '1', '2', '3', '4', '5', '6', '7',
        '8', '9', 'a', 'b', 'c', 'd', 'e', 'f'
    )

    internal fun toHexFast(bytes: ByteArray): String {
        val out = CharArray(bytes.size * 2)
        for (i in bytes.indices) {
            val v = bytes[i].toInt() and 0xFF
            out[i * 2] = HEX_CHARS[v ushr 4]
            out[i * 2 + 1] = HEX_CHARS[v and 0x0F]
        }
        return String(out)
    }

    /**
     * Reads the entire [inputStream] in chunks of [bufferSize] bytes, computing its SHA-256 digest.
     * Always closes [inputStream] upon completion, cancellation, or error.
     */
    suspend fun hashStream(
        inputStream: InputStream,
        expectedBytes: Long? = null,
        bufferSize: Int = DEFAULT_BUFFER_SIZE,
        onProgress: ((bytesRead: Long) -> Unit)? = null
    ): HashingResult {
        return copyAndHash(
            inputStream = inputStream,
            outputStream = null,
            expectedBytes = expectedBytes,
            bufferSize = bufferSize,
            onProgress = onProgress
        )
    }

    /**
     * Streams one item through the 3-stage multicore pipeline (Reader -> Dual SHA-256 Hasher -> Writer),
     * computing both the whole-file SHA-256 and per-chunk [chunkSize] SHA-256 digests on a compute core
     * without duplicating chunk-sized byte arrays, invoking [onChunkPersisted] after Stage 3 writes
     * each completed chunk to [outputStream].
     */
    suspend fun copyAndHashPipelinedWithChunkDigests(
        inputStream: InputStream,
        outputStream: OutputStream?,
        expectedBytes: Long,
        chunkSize: Int,
        startChunkIndex: Long = 0L,
        bufferPool: TransferBufferPool = TransferBufferPool.SHARED,
        onChunkPersisted: suspend (chunkIndex: Long, chunkBytes: Int, chunkSha256Hex: String) -> Unit,
        onProgress: ((bytesRead: Long) -> Unit)? = null
    ): HashingResult {
        require(expectedBytes in 1..ProtocolLimits.MAX_ITEM_BYTES) {
            "Resumable expectedBytes must be in 1..${ProtocolLimits.MAX_ITEM_BYTES}, got: $expectedBytes"
        }
        require(chunkSize in 1..16 * 1024 * 1024) {
            "Resume chunk size must be in 1..16 MiB, got: $chunkSize"
        }
        require(startChunkIndex >= 0L) {
            "startChunkIndex cannot be negative"
        }

        return executeMulticorePipelineWithOptionalChunks(
            inputStream = inputStream,
            outputStream = outputStream,
            expectedBytes = expectedBytes,
            readBufferSize = DEFAULT_BUFFER_SIZE,
            bufferPool = bufferPool,
            chunkSize = chunkSize,
            startChunkIndex = startChunkIndex,
            onChunkPersisted = onChunkPersisted,
            onProgress = onProgress
        )
    }

    /**
     * Streams one item with the ordinary whole-file SHA-256 while also yielding exact fixed-size
     * chunks to a suspend callback. The callback must durably verify/store a chunk before returning.
     *
     * Memory is bounded to [bufferSize] plus one [chunkSize] accumulator (maximum 16 MiB).
     * The final chunk may be shorter only when it ends exactly at [expectedBytes].
     */
    suspend fun copyAndHashWithChunks(
        inputStream: InputStream,
        outputStream: OutputStream?,
        expectedBytes: Long,
        chunkSize: Int,
        startChunkIndex: Long = 0L,
        bufferSize: Int = DEFAULT_BUFFER_SIZE,
        onChunk: suspend (chunkIndex: Long, chunkData: ByteArray) -> Unit,
        onProgress: ((bytesRead: Long) -> Unit)? = null
    ): HashingResult {
        require(bufferSize > 0 && bufferSize <= 1_048_576) {
            "Buffer size must be between 1 byte and 1 MiB, got: $bufferSize"
        }
        require(expectedBytes in 1..ProtocolLimits.MAX_ITEM_BYTES) {
            "Resumable expectedBytes must be in 1..${ProtocolLimits.MAX_ITEM_BYTES}, got: $expectedBytes"
        }
        require(chunkSize in 1..16 * 1024 * 1024) {
            "Resume chunk size must be in 1..16 MiB, got: $chunkSize"
        }
        require(startChunkIndex >= 0L) {
            "startChunkIndex cannot be negative"
        }

        val digest = MessageDigest.getInstance("SHA-256")
        val readBuffer = ByteArray(bufferSize)
        val chunkBuffer = ByteArray(chunkSize)
        var chunkUsed = 0
        var chunkIndex = startChunkIndex
        var totalBytes = 0L

        suspend fun commitChunk() {
            if (chunkUsed == 0) {
                return
            }
            val exactChunk = if (chunkUsed == chunkBuffer.size) {
                chunkBuffer
            } else {
                chunkBuffer.copyOf(chunkUsed)
            }

            onChunk(chunkIndex, exactChunk)
            chunkIndex++
            chunkUsed = 0
        }

        try {
            while (totalBytes < expectedBytes) {
                currentCoroutineContext().ensureActive()

                val remaining = expectedBytes - totalBytes
                val read = inputStream.read(
                    readBuffer,
                    0,
                    minOf(readBuffer.size.toLong(), remaining).toInt()
                )
                if (read < 0) {
                    throw EOFException(
                        "Early EOF: expected $expectedBytes bytes, but stream ended after $totalBytes bytes"
                    )
                }
                if (read == 0) {
                    continue
                }

                digest.update(readBuffer, 0, read)
                outputStream?.write(readBuffer, 0, read)

                var sourceOffset = 0
                while (sourceOffset < read) {
                    val copyCount = minOf(read - sourceOffset, chunkSize - chunkUsed)
                    readBuffer.copyInto(
                        destination = chunkBuffer,
                        destinationOffset = chunkUsed,
                        startIndex = sourceOffset,
                        endIndex = sourceOffset + copyCount
                    )
                    sourceOffset += copyCount
                    chunkUsed += copyCount

                    if (chunkUsed == chunkSize) {
                        commitChunk()
                    }
                }

                totalBytes += read.toLong()
                onProgress?.invoke(totalBytes)
            }

            val extra = inputStream.read()
            if (extra != -1) {
                throw IllegalStateException(
                    "Stream exceeded expected size of $expectedBytes bytes (extra byte detected: $extra)"
                )
            }

            commitChunk()
            outputStream?.flush()

            return HashingResult(
                sizeBytes = totalBytes,
                digest = Sha256Digest.fromByteArray(digest.digest())
            )
        } finally {
            try {
                inputStream.close()
            } catch (_: Throwable) {
                // Suppress secondary exceptions on close.
            }
        }
    }

    /**
     * Reads [inputStream] and writes all bytes to [outputStream] (if non-null) while computing SHA-256.
     * Always closes [inputStream] upon completion, cancellation, or error.
     */
    suspend fun copyAndHash(
        inputStream: InputStream,
        outputStream: OutputStream?,
        expectedBytes: Long? = null,
        bufferSize: Int = DEFAULT_BUFFER_SIZE,
        onProgress: ((bytesRead: Long) -> Unit)? = null
    ): HashingResult {
        require(bufferSize > 0 && bufferSize <= 1_048_576) {
            "Buffer size must be between 1 byte and 1 MiB, got: $bufferSize"
        }
        if (expectedBytes != null) {
            require(expectedBytes in 0..ProtocolLimits.MAX_ITEM_BYTES) {
                "expectedBytes must be in 0..${ProtocolLimits.MAX_ITEM_BYTES}, got: $expectedBytes"
            }
        }

        val useMulticorePipeline = inputStream is OwnedBufferStream ||
            expectedBytes == null ||
            expectedBytes >= PIPELINE_THRESHOLD_BYTES

        if (useMulticorePipeline) {
            return executeMulticorePipelineWithOptionalChunks(
                inputStream = inputStream,
                outputStream = outputStream,
                expectedBytes = expectedBytes,
                readBufferSize = bufferSize,
                bufferPool = TransferBufferPool.SHARED,
                chunkSize = 0,
                startChunkIndex = 0L,
                onChunkPersisted = null,
                onProgress = onProgress
            )
        }

        val digest = MessageDigest.getInstance("SHA-256")
        val buffer = ByteArray(bufferSize)
        var totalBytes = 0L

        try {
            while (true) {
                currentCoroutineContext().ensureActive()

                val remaining = expectedBytes!! - totalBytes
                if (remaining == 0L) {
                    val extraCheck = inputStream.read()
                    if (extraCheck != -1) {
                        throw IllegalStateException(
                            "Stream exceeded expected size of $expectedBytes bytes (extra byte detected: $extraCheck)"
                        )
                    }
                    break
                }
                val bytesToRead = minOf(buffer.size.toLong(), remaining).toInt()

                val read = inputStream.read(buffer, 0, bytesToRead)
                if (read == -1) {
                    if (totalBytes != expectedBytes) {
                        throw EOFException(
                            "Early EOF: expected $expectedBytes bytes, but stream ended after $totalBytes bytes"
                        )
                    }
                    break
                }

                digest.update(buffer, 0, read)
                outputStream?.write(buffer, 0, read)
                totalBytes += read

                onProgress?.invoke(totalBytes)
            }

            outputStream?.flush()
            val finalDigest = Sha256Digest.fromByteArray(digest.digest())
            return HashingResult(sizeBytes = totalBytes, digest = finalDigest)
        } finally {
            try {
                inputStream.close()
            } catch (_: Throwable) {
                // Suppress secondary exceptions on close
            }
        }
    }

    private data class CompletedChunkDigest(
        val chunkIndex: Long,
        val chunkBytes: Int,
        val digestHex: String
    )

    private class HashToWritePacket(
        val buffer: OwnedTransferBuffer,
        val completedChunks: List<CompletedChunkDigest>
    )

    private suspend fun executeMulticorePipelineWithOptionalChunks(
        inputStream: InputStream,
        outputStream: OutputStream?,
        expectedBytes: Long?,
        readBufferSize: Int,
        bufferPool: TransferBufferPool,
        chunkSize: Int,
        startChunkIndex: Long,
        onChunkPersisted: (suspend (chunkIndex: Long, chunkBytes: Int, chunkSha256Hex: String) -> Unit)?,
        onProgress: ((bytesRead: Long) -> Unit)?
    ): HashingResult {
        val cancellationCloseHandle = currentCoroutineContext()[Job]?.invokeOnCompletion { cause ->
            if (cause != null) {
                try {
                    inputStream.close()
                } catch (_: Throwable) {
                }
            }
        }

        val readToHash = Channel<OwnedTransferBuffer>(
            capacity = PIPELINE_QUEUE_CAPACITY,
            onUndeliveredElement = { it.close() }
        )
        val hashToWrite = Channel<HashToWritePacket>(
            capacity = PIPELINE_QUEUE_CAPACITY,
            onUndeliveredElement = { it.buffer.close() }
        )

        val useSharedPool = readBufferSize <= bufferPool.bufferSize
        val ownedStream = inputStream as? OwnedBufferStream
        var finalTotalBytes = 0L
        var finalWholeDigest: Sha256Digest? = null

        try {
            coroutineScope {
                // Stage 1 (Dispatchers.IO): Read raw bytes / receive pooled chunks & enforce exact bounds
                val readerJob = launch(Dispatchers.IO, start = CoroutineStart.UNDISPATCHED) {
                    var readTotal = 0L
                    try {
                        if (ownedStream != null) {
                            val srcChannel = ownedStream.receiveChannel()
                            while (true) {
                                val buffer = try {
                                    srcChannel.receive()
                                } catch (_: ClosedReceiveChannelException) {
                                    break
                                }
                                if (buffer.length == 0) {
                                    buffer.close()
                                    continue
                                }
                                if (expectedBytes != null && readTotal + buffer.length > expectedBytes) {
                                    buffer.close()
                                    throw IllegalStateException(
                                        "Stream exceeded expected size of $expectedBytes bytes"
                                    )
                                }
                                readTotal += buffer.length
                                if (readTotal > ProtocolLimits.MAX_ITEM_BYTES) {
                                    buffer.close()
                                    throw IllegalStateException(
                                        "Stream exceeded maximum allowed item size of ${ProtocolLimits.MAX_ITEM_BYTES} bytes"
                                    )
                                }
                                readToHash.send(buffer)
                            }
                            if (expectedBytes != null && readTotal < expectedBytes) {
                                throw EOFException(
                                    "Early EOF: expected $expectedBytes bytes, but stream ended after $readTotal bytes"
                                )
                            }
                        } else {
                            while (true) {
                                ensureActive()
                                val bytesToRead = if (expectedBytes != null) {
                                    val remaining = expectedBytes - readTotal
                                    if (remaining == 0L) {
                                        val extraCheck = inputStream.read()
                                        if (extraCheck != -1) {
                                            throw IllegalStateException(
                                                "Stream exceeded expected size of $expectedBytes bytes (extra byte detected: $extraCheck)"
                                            )
                                        }
                                        break
                                    }
                                    minOf(readBufferSize.toLong(), remaining).toInt()
                                } else {
                                    readBufferSize
                                }

                                val raw = if (useSharedPool) {
                                    bufferPool.rentRaw()
                                } else {
                                    ByteArray(bytesToRead)
                                }

                                val count = try {
                                    inputStream.read(raw, 0, bytesToRead)
                                } catch (t: Throwable) {
                                    if (useSharedPool) bufferPool.recycleRaw(raw)
                                    throw t
                                }

                                if (count < 0) {
                                    if (useSharedPool) bufferPool.recycleRaw(raw)
                                    if (expectedBytes != null && readTotal != expectedBytes) {
                                        throw EOFException(
                                            "Early EOF: expected $expectedBytes bytes, but stream ended after $readTotal bytes"
                                        )
                                    }
                                    break
                                }
                                if (count == 0) {
                                    if (useSharedPool) bufferPool.recycleRaw(raw)
                                    continue
                                }

                                readTotal += count
                                if (readTotal > ProtocolLimits.MAX_ITEM_BYTES) {
                                    if (useSharedPool) bufferPool.recycleRaw(raw)
                                    throw IllegalStateException(
                                        "Stream exceeded maximum allowed item size of ${ProtocolLimits.MAX_ITEM_BYTES} bytes"
                                    )
                                }

                                val owned = if (useSharedPool) {
                                    bufferPool.wrap(raw, count)
                                } else {
                                    OwnedTransferBuffer.unpooled(raw, count)
                                }
                                readToHash.send(owned)
                            }
                        }
                        readToHash.close()
                    } catch (t: Throwable) {
                        readToHash.close(t)
                        if (t !is CancellationException) throw t
                    }
                }

                // Stage 2 (Dispatchers.Default): Whole-file SHA-256 + optional resumable chunk SHA-256
                val hasherJob = launch(Dispatchers.Default) {
                    val wholeDigest = MessageDigest.getInstance("SHA-256")
                    val computeChunks = chunkSize > 0 && onChunkPersisted != null
                    val chunkDigest = if (computeChunks) MessageDigest.getInstance("SHA-256") else null
                    var chunkIndex = startChunkIndex
                    var chunkUsed = 0
                    var hashedTotal = 0L

                    try {
                        for (buffer in readToHash) {
                            try {
                                val data = buffer.data
                                val len = buffer.length
                                wholeDigest.update(data, 0, len)
                                hashedTotal += len

                                val completed = if (computeChunks && chunkDigest != null) {
                                    var list: MutableList<CompletedChunkDigest>? = null
                                    var offset = 0
                                    while (offset < len) {
                                        val take = minOf(len - offset, chunkSize - chunkUsed)
                                        chunkDigest.update(data, offset, take)
                                        chunkUsed += take
                                        offset += take
                                        if (chunkUsed == chunkSize) {
                                            val hex = toHexFast(chunkDigest.digest())
                                            if (list == null) list = ArrayList(2)
                                            list.add(CompletedChunkDigest(chunkIndex, chunkSize, hex))
                                            chunkIndex++
                                            chunkUsed = 0
                                        }
                                    }
                                    // If this packet hits the exact end of expectedBytes cleanly, finalize trailing partial chunk
                                    if (expectedBytes != null && hashedTotal == expectedBytes && chunkUsed > 0) {
                                        val hex = toHexFast(chunkDigest.digest())
                                        if (list == null) list = ArrayList(2)
                                        list.add(CompletedChunkDigest(chunkIndex, chunkUsed, hex))
                                        chunkIndex++
                                        chunkUsed = 0
                                    }
                                    list ?: emptyList()
                                } else {
                                    emptyList()
                                }

                                hashToWrite.send(HashToWritePacket(buffer, completed))
                            } catch (t: Throwable) {
                                buffer.close()
                                throw t
                            }
                        }

                        if (computeChunks && chunkDigest != null && chunkUsed > 0) {
                            val tailHex = toHexFast(chunkDigest.digest())
                            val tailPacket = HashToWritePacket(
                                buffer = OwnedTransferBuffer.unpooled(ByteArray(0), 0),
                                completedChunks = listOf(CompletedChunkDigest(chunkIndex, chunkUsed, tailHex))
                            )
                            hashToWrite.send(tailPacket)
                        }

                        finalTotalBytes = hashedTotal
                        finalWholeDigest = Sha256Digest.fromByteArray(wholeDigest.digest())
                        hashToWrite.close()
                    } catch (t: Throwable) {
                        hashToWrite.close(t)
                        if (t !is CancellationException) throw t
                    }
                }

                // Stage 3 (Dispatchers.IO): Sequential staging write + chunk commit + buffer return
                var writtenBytes = 0L
                try {
                    for (packet in hashToWrite) {
                        try {
                            val buf = packet.buffer
                            if (buf.length > 0) {
                                outputStream?.write(buf.data, 0, buf.length)
                                writtenBytes += buf.length
                            }
                            if (onChunkPersisted != null && packet.completedChunks.isNotEmpty()) {
                                for (chunk in packet.completedChunks) {
                                    onChunkPersisted.invoke(chunk.chunkIndex, chunk.chunkBytes, chunk.digestHex)
                                }
                            }
                            if (buf.length > 0) {
                                onProgress?.invoke(writtenBytes)
                            }
                        } finally {
                            packet.buffer.close()
                        }
                    }
                    outputStream?.flush()
                } catch (t: Throwable) {
                    readerJob.cancel(CancellationException("Write stage failed", t))
                    hasherJob.cancel(CancellationException("Write stage failed", t))
                    throw t
                }
            }
        } finally {
            cancellationCloseHandle?.dispose()
            readToHash.cancel()
            hashToWrite.cancel()
            try {
                inputStream.close()
            } catch (_: Throwable) {
            }
        }

        val verifiedDigest = finalWholeDigest
            ?: throw IllegalStateException("Pipeline terminated without finalizing whole-file digest")
        return HashingResult(sizeBytes = finalTotalBytes, digest = verifiedDigest)
    }
}

/**
 * An [InputStream] wrapper that calculates SHA-256 and counts bytes on-the-fly as bytes are consumed.
 * Enforces expected byte counts, early EOF detection, extra-byte detection, idempotent single close,
 * and caches the final SHA-256 digest once actual EOF is verified.
 *
 * Also supports zero-copy pipelined detachment ([tryDetachForPipelinedRead]) so
 * [dev.glide.transport.lan.framing.LanStreamBridge] can run Disk Read (IO), SHA-256 Hash (Default),
 * and TLS Coalesced Write (IO) concurrently on independent cores.
 */
class HashingInputStream(
    private val delegate: InputStream,
    val expectedBytes: Long? = null,
    private var onProgress: ((bytesRead: Long) -> Unit)? = null
) : InputStream() {
    private val digest: MessageDigest = MessageDigest.getInstance("SHA-256")
    @Volatile private var totalRead: Long = 0L
    private val isClosed = AtomicBoolean(false)
    @Volatile private var isEofReached: Boolean = false
    @Volatile private var cachedDigest: Sha256Digest? = null
    private val pipelinedDetached = AtomicBoolean(false)

    val bytesRead: Long get() = totalRead
    val isEof: Boolean get() = isEofReached

    fun setProgressCallback(callback: ((bytesRead: Long) -> Unit)?) {
        this.onProgress = callback
    }

    /**
     * Detaches the underlying raw [delegate] stream for an external 3-stage multicore pipeline.
     * Returns null if already read synchronously, closed, or already detached.
     */
    fun tryDetachForPipelinedRead(): Pair<InputStream, Long?>? {
        if (isClosed.get() || totalRead != 0L || isEofReached) return null
        if (!pipelinedDetached.compareAndSet(false, true)) return null
        return delegate to expectedBytes
    }

    fun updatePipelinedDigest(buffer: ByteArray, offset: Int, length: Int) {
        if (length <= 0) return
        digest.update(buffer, offset, length)
        val newTotal = totalRead + length
        totalRead = newTotal
        onProgress?.invoke(newTotal)
    }

    fun completePipelinedEof(actualBytes: Long) {
        if (expectedBytes != null) {
            if (actualBytes < expectedBytes) {
                throw EOFException("Early EOF: expected $expectedBytes bytes, but stream ended after $actualBytes bytes")
            }
            if (actualBytes > expectedBytes) {
                throw IllegalStateException("Stream exceeded expected size of $expectedBytes bytes (got $actualBytes)")
            }
        }
        totalRead = actualBytes
        cachedDigest = Sha256Digest.fromByteArray(digest.digest())
        isEofReached = true
    }

    val sha256Digest: Sha256Digest
        get() {
            cachedDigest?.let { return it }
            proveEof()
            check(isEofReached) {
                "Digest only available after actual EOF reached (read $totalRead of expected $expectedBytes bytes)"
            }
            val d = Sha256Digest.fromByteArray(digest.digest())
            cachedDigest = d
            return d
        }

    fun proveEof(): Boolean {
        if (isEofReached) return true
        if (expectedBytes != null && totalRead == expectedBytes) {
            val extra = delegate.read()
            if (extra == -1) {
                isEofReached = true
                return true
            } else {
                throw IllegalStateException("Stream exceeded expected size of $expectedBytes bytes (extra byte detected: $extra)")
            }
        }
        return isEofReached
    }

    override fun read(): Int {
        checkNotClosed()
        if (expectedBytes != null && totalRead >= expectedBytes) {
            val extra = delegate.read()
            if (extra != -1) {
                throw IllegalStateException("Stream exceeded expected size of $expectedBytes bytes (extra byte detected: $extra)")
            }
            isEofReached = true
            return -1
        }

        val b = delegate.read()
        if (b != -1) {
            digest.update(b.toByte())
            totalRead++
            onProgress?.invoke(totalRead)
            if (expectedBytes != null && totalRead == expectedBytes) {
                proveEof()
            }
        } else {
            if (expectedBytes != null && totalRead < expectedBytes) {
                throw EOFException("Early EOF: expected $expectedBytes bytes, but stream ended after $totalRead bytes")
            }
            isEofReached = true
        }
        return b
    }

    override fun read(b: ByteArray, off: Int, len: Int): Int {
        checkNotClosed()
        if (len == 0) return 0
        if (expectedBytes != null && totalRead >= expectedBytes) {
            val extra = delegate.read()
            if (extra != -1) {
                throw IllegalStateException("Stream exceeded expected size of $expectedBytes bytes (extra byte detected: $extra)")
            }
            isEofReached = true
            return -1
        }

        val maxToRead = if (expectedBytes != null) {
            val remaining = expectedBytes - totalRead
            minOf(len.toLong(), remaining).toInt()
        } else {
            len
        }

        val count = delegate.read(b, off, maxToRead)
        if (count > 0) {
            digest.update(b, off, count)
            totalRead += count
            onProgress?.invoke(totalRead)
            if (expectedBytes != null && totalRead == expectedBytes) {
                proveEof()
            }
        } else if (count == -1) {
            if (expectedBytes != null && totalRead < expectedBytes) {
                throw EOFException("Early EOF: expected $expectedBytes bytes, but stream ended after $totalRead bytes")
            }
            isEofReached = true
        }
        return count
    }

    override fun available(): Int {
        checkNotClosed()
        return delegate.available()
    }

    override fun close() {
        if (isClosed.compareAndSet(false, true)) {
            delegate.close()
        }
    }

    private fun checkNotClosed() {
        check(!isClosed.get()) { "Stream is closed" }
    }
}
