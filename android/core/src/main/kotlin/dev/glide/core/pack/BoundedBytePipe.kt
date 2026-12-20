package dev.glide.core.pack

import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.util.concurrent.locks.ReentrantLock
import kotlin.concurrent.withLock

/**
 * Pure-JVM lock/condition bounded circular byte pipe connecting a suspendable sender
 * producer coroutine with a pull-based [InputStream] consumer (LAN or Nearby Connections).
 *
 * Avoids `PipedInputStream`'s 1-second polling delay and "Write end dead" thread-ownership errors.
 */
class BoundedBytePipe(capacity: Int = DEFAULT_CAPACITY_BYTES) {
    init {
        require(capacity >= 1024) { "capacity must be >= 1024 bytes, got $capacity" }
    }

    companion object {
        const val DEFAULT_CAPACITY_BYTES = 262_144
    }

    private val buffer = ByteArray(capacity)
    private var readPos = 0
    private var writePos = 0
    private var available = 0
    private var writerClosed = false
    private var readerClosed = false
    private var writerError: Throwable? = null

    private val lock = ReentrantLock()
    private val notEmpty = lock.newCondition()
    private val notFull = lock.newCondition()

    val inputStream: InputStream = object : InputStream() {
        override fun read(): Int {
            val single = ByteArray(1)
            val n = read(single, 0, 1)
            return if (n <= 0) -1 else (single[0].toInt() and 0xFF)
        }

        override fun read(b: ByteArray, off: Int, len: Int): Int {
            if (off < 0 || len < 0 || len > b.size - off) {
                throw IndexOutOfBoundsException("Invalid read bounds off=$off len=$len size=${b.size}")
            }
            if (len == 0) return 0
            lock.withLock {
                while (available == 0) {
                    val err = writerError
                    if (writerClosed) {
                        if (err != null) {
                            throw IOException("Pipe writer failed: ${err.message}", err)
                        }
                        return -1
                    }
                    if (readerClosed) {
                        return -1
                    }
                    try {
                        notEmpty.await()
                    } catch (e: InterruptedException) {
                        Thread.currentThread().interrupt()
                        throw IOException("Interrupted reading from pipe", e)
                    }
                }
                val toRead = minOf(len, available)
                val firstPart = minOf(toRead, buffer.size - readPos)
                System.arraycopy(buffer, readPos, b, off, firstPart)
                val secondPart = toRead - firstPart
                if (secondPart > 0) {
                    System.arraycopy(buffer, 0, b, off + firstPart, secondPart)
                }
                readPos = (readPos + toRead) % buffer.size
                available -= toRead
                notFull.signalAll()
                return toRead
            }
        }

        override fun close() {
            closeReader()
        }
    }

    val outputStream: OutputStream = object : OutputStream() {
        override fun write(b: Int) {
            val single = byteArrayOf(b.toByte())
            write(single, 0, 1)
        }

        override fun write(b: ByteArray, off: Int, len: Int) {
            if (off < 0 || len < 0 || len > b.size - off) {
                throw IndexOutOfBoundsException("Invalid write bounds off=$off len=$len size=${b.size}")
            }
            if (len == 0) return
            var offset = off
            var remaining = len
            lock.withLock {
                while (remaining > 0) {
                    while (available == buffer.size && !readerClosed && !writerClosed) {
                        try {
                            notFull.await()
                        } catch (e: InterruptedException) {
                            Thread.currentThread().interrupt()
                            throw IOException("Interrupted writing to pipe", e)
                        }
                    }
                    if (readerClosed) {
                        throw IOException("Pipe reader closed")
                    }
                    if (writerClosed) {
                        throw IOException("Pipe writer closed")
                    }
                    val space = buffer.size - available
                    val toWrite = minOf(remaining, space)
                    val firstPart = minOf(toWrite, buffer.size - writePos)
                    System.arraycopy(b, offset, buffer, writePos, firstPart)
                    val secondPart = toWrite - firstPart
                    if (secondPart > 0) {
                        System.arraycopy(b, offset + firstPart, buffer, 0, secondPart)
                    }
                    writePos = (writePos + toWrite) % buffer.size
                    available += toWrite
                    offset += toWrite
                    remaining -= toWrite
                    notEmpty.signalAll()
                }
            }
        }

        override fun close() {
            closeWriter(null)
        }
    }

    fun closeWriter(error: Throwable? = null) {
        lock.withLock {
            if (!writerClosed) {
                writerClosed = true
                if (error != null && writerError == null) {
                    writerError = error
                }
                notEmpty.signalAll()
                notFull.signalAll()
            } else if (error != null && writerError == null) {
                writerError = error
                notEmpty.signalAll()
            }
        }
    }

    fun closeReader() {
        lock.withLock {
            if (!readerClosed) {
                readerClosed = true
                notEmpty.signalAll()
                notFull.signalAll()
            }
        }
    }
}
