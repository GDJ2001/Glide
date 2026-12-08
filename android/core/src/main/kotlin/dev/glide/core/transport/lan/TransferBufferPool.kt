package dev.glide.core.transport.lan

import kotlinx.coroutines.channels.ReceiveChannel
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.sync.Semaphore
import java.io.Closeable
import java.util.concurrent.ConcurrentLinkedQueue
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Pooled chunk buffer with idempotent single-release semantics.
 *
 * Call [close] when done processing [data] in [0, length) to return the backing
 * array to its owning [TransferBufferPool] and release its memory budget permit.
 */
class OwnedTransferBuffer(
    val data: ByteArray,
    val length: Int,
    private val pool: TransferBufferPool? = null
) : Closeable {

    private val released = AtomicBoolean(false)

    init {
        require(length in 0..data.size) {
            "OwnedTransferBuffer length $length out of bounds [0..${data.size}]"
        }
    }

    val isReleased: Boolean get() = released.get()

    override fun close() {
        if (released.compareAndSet(false, true)) {
            pool?.returnBuffer(data)
        }
    }

    companion object {
        fun unpooled(data: ByteArray, length: Int = data.size): OwnedTransferBuffer =
            OwnedTransferBuffer(data = data, length = length, pool = null)
    }
}

/**
 * Pure-Kotlin bounded byte-array pool limiting simultaneous in-flight payload buffers.
 *
 * Matches Desktop `TransferBufferPool` semantics: bounds peak RAM usage across concurrent
 * producer/consumer pipeline stages via suspending/blocking permit acquisition while
 * reusing fixed-size chunk arrays lock-free via [ConcurrentLinkedQueue].
 */
class TransferBufferPool(
    val bufferSize: Int = DEFAULT_BUFFER_SIZE,
    maxPoolBytes: Int = DEFAULT_MAX_POOL_BYTES
) {
    val maxBuffers: Int = (maxPoolBytes / bufferSize).coerceAtLeast(1)

    private val semaphore = Semaphore(permits = maxBuffers)
    private val idleBuffers = ConcurrentLinkedQueue<ByteArray>()

    init {
        require(bufferSize > 0) { "bufferSize must be positive, got $bufferSize" }
        require(maxPoolBytes >= bufferSize) {
            "maxPoolBytes ($maxPoolBytes) must be at least bufferSize ($bufferSize)"
        }
    }

    /**
     * Rents a raw buffer of size [bufferSize], suspending until a pool permit is free.
     * Caller MUST either wrap it with [wrap] or return it via [recycleRaw].
     */
    suspend fun rentRaw(): ByteArray {
        if (!semaphore.tryAcquire()) {
            semaphore.acquire()
        }
        return try {
            idleBuffers.poll() ?: ByteArray(bufferSize)
        } catch (t: Throwable) {
            semaphore.release()
            throw t
        }
    }

    /**
     * Blocking variant of [rentRaw] for synchronous [java.io.InputStream] readers and tests.
     */
    fun rentRawBlocking(): ByteArray {
        if (!semaphore.tryAcquire()) {
            runBlocking { semaphore.acquire() }
        }
        return try {
            idleBuffers.poll() ?: ByteArray(bufferSize)
        } catch (t: Throwable) {
            semaphore.release()
            throw t
        }
    }

    /**
     * Wraps a previously rented [data] array (from [rentRaw] / [rentRawBlocking]) into an [OwnedTransferBuffer].
     */
    fun wrap(data: ByteArray, length: Int): OwnedTransferBuffer =
        OwnedTransferBuffer(data = data, length = length, pool = this)

    /**
     * Returns an unwrapped [data] array (from [rentRaw] / [rentRawBlocking]) back to the pool.
     */
    fun recycleRaw(data: ByteArray) {
        returnBuffer(data)
    }

    /**
     * Rents an [OwnedTransferBuffer] of valid length [length], suspending until a permit is free.
     */
    suspend fun rent(length: Int = bufferSize): OwnedTransferBuffer {
        require(length in 0..bufferSize) { "Requested length $length exceeds bufferSize $bufferSize" }
        val array = rentRaw()
        return OwnedTransferBuffer(data = array, length = length, pool = this)
    }

    /**
     * Blocking variant for [java.io.InputStream] readers and synchronous tests.
     */
    fun rentBlocking(length: Int = bufferSize): OwnedTransferBuffer {
        require(length in 0..bufferSize) { "Requested length $length exceeds bufferSize $bufferSize" }
        val array = rentRawBlocking()
        return OwnedTransferBuffer(data = array, length = length, pool = this)
    }

    val availablePermits: Int get() = semaphore.availablePermits

    internal fun returnBuffer(buffer: ByteArray) {
        if (buffer.size == bufferSize) {
            idleBuffers.offer(buffer)
        }
        semaphore.release()
    }

    companion object {
        const val DEFAULT_BUFFER_SIZE = 65_536 // 64 KiB (holds both 65,520 B LAN chunks and 64 KiB reads)
        const val DEFAULT_MAX_POOL_BYTES = 16 * 1024 * 1024 // 16 MiB (~256 chunk buffers)
        val SHARED: TransferBufferPool by lazy { TransferBufferPool() }
    }
}

/**
 * Implemented by [java.io.InputStream] adapters backed by [OwnedTransferBuffer] channels so
 * [dev.glide.core.stream.StreamHasher] can consume chunks directly without intermediate copies.
 */
interface OwnedBufferStream {
    fun receiveChannel(): ReceiveChannel<OwnedTransferBuffer>
}
