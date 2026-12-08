package dev.glide.transport.lan.framing

import dev.glide.core.domain.BulkRef
import dev.glide.core.transport.lan.LanRecord
import dev.glide.core.transport.lan.LanRecordKind
import dev.glide.core.transport.lan.LanUuidCodec
import dev.glide.core.transport.lan.OwnedTransferBuffer
import dev.glide.core.transport.lan.TransferBufferPool
import java.io.BufferedInputStream
import java.io.EOFException
import java.io.IOException
import java.io.InputStream

/**
 * Thrown when incoming record framing or payload violates LAN Profile 1 constraints (LAN-012, Section 6).
 */
class LanFramingException(message: String, cause: Throwable? = null) : IOException(message, cause)

/**
 * Pooled record decoded by [BufferedLanRecordReader], avoiding per-chunk heap allocation and
 * per-frame UUID string conversion for bulk DATA frames.
 */
sealed interface PooledLanRecord {
    data class OwnedData(
        val bulkRef: BulkRef,
        val buffer: OwnedTransferBuffer
    ) : PooledLanRecord

    data class Other(val record: LanRecord) : PooledLanRecord
}

/**
 * High-throughput stateful reader for active LAN Profile 1 connections.
 *
 * Wraps the underlying TLS stream in a 256 KiB [BufferedInputStream] to coalesce JNI `SSL_read`
 * syscalls, reuses scratch header/UUID arrays, fast-matches consecutive DATA frame UUIDs without
 * string/regex allocation, and rents chunk buffers from [bufferPool].
 */
class BufferedLanRecordReader(
    rawInputStream: InputStream,
    private val bufferPool: TransferBufferPool = TransferBufferPool()
) {
    private val inputStream = BufferedInputStream(rawInputStream, READ_BUFFER_BYTES)
    private val header = ByteArray(LanRecordReader.HEADER_SIZE)
    private val uuidScratch = ByteArray(LanUuidCodec.UUID_BYTE_LENGTH)
    private val lastBulkRefBytes = ByteArray(LanUuidCodec.UUID_BYTE_LENGTH)
    private var lastBulkRef: BulkRef? = null

    @Throws(IOException::class)
    suspend fun readPooledRecord(): PooledLanRecord {
        LanRecordReader.readFully(inputStream, header)

        val kindByte = header[0]
        val kind = LanRecordKind.fromByte(kindByte)
            ?: throw LanFramingException("Unknown record kind: 0x%02x".format(kindByte.toInt() and 0xFF))

        val payloadLength = ((header[1].toInt() and 0xFF) shl 24) or
            ((header[2].toInt() and 0xFF) shl 16) or
            ((header[3].toInt() and 0xFF) shl 8) or
            (header[4].toInt() and 0xFF)

        if (payloadLength < 0) {
            throw LanFramingException("Invalid signed payload length: $payloadLength")
        }

        LanRecordReader.validateLength(kind, payloadLength)

        if (kind == LanRecordKind.DATA) {
            LanRecordReader.readFully(inputStream, uuidScratch)
            val bulkRef = resolveBulkRefFast()
            val chunkLength = payloadLength - LanUuidCodec.UUID_BYTE_LENGTH
            val ownedBuffer = bufferPool.rent(chunkLength)
            try {
                LanRecordReader.readFully(inputStream, ownedBuffer.data, 0, chunkLength)
            } catch (t: Throwable) {
                ownedBuffer.close()
                throw t
            }
            return PooledLanRecord.OwnedData(bulkRef = bulkRef, buffer = ownedBuffer)
        }

        val payload = ByteArray(payloadLength)
        LanRecordReader.readFully(inputStream, payload)

        val record = when (kind) {
            LanRecordKind.BOOTSTRAP -> LanRecord.Bootstrap(payload)
            LanRecordKind.BOOTSTRAP_RESULT -> LanRecord.BootstrapResult(payload)
            LanRecordKind.CONTROL -> LanRecord.Control(payload)
            LanRecordKind.DATA -> error("DATA was decoded before the control payload switch")
            LanRecordKind.STREAM_END -> {
                val bulkRef = LanUuidCodec.networkBytesToBulkRef(payload, 0)
                var actualBytes = 0L
                for (i in 0 until 8) {
                    actualBytes = (actualBytes shl 8) or (payload[LanUuidCodec.UUID_BYTE_LENGTH + i].toLong() and 0xFFL)
                }
                LanRecord.StreamEnd(bulkRef, actualBytes)
            }
        }
        return PooledLanRecord.Other(record)
    }

    private fun resolveBulkRefFast(): BulkRef {
        val cached = lastBulkRef
        if (cached != null && uuidScratch.contentEquals(lastBulkRefBytes)) {
            return cached
        }
        val decoded = LanUuidCodec.networkBytesToBulkRef(uuidScratch, 0)
        System.arraycopy(uuidScratch, 0, lastBulkRefBytes, 0, LanUuidCodec.UUID_BYTE_LENGTH)
        lastBulkRef = decoded
        return decoded
    }

    companion object {
        const val READ_BUFFER_BYTES = 256 * 1024
    }
}

/**
 * Reads and validates framed records from an [InputStream] according to LAN Profile 1 (LAN-012, Section 6).
 *
 * Framing: kind:u8 | payloadLength:u32 big-endian | payload
 * Validates kind and length bounds before allocating/reading body.
 */
object LanRecordReader {

    const val HEADER_SIZE = 5

    @Throws(IOException::class)
    fun readRecord(inputStream: InputStream): LanRecord {
        val header = ByteArray(HEADER_SIZE)
        readFully(inputStream, header)

        val kindByte = header[0]
        val kind = LanRecordKind.fromByte(kindByte)
            ?: throw LanFramingException("Unknown record kind: 0x%02x".format(kindByte.toInt() and 0xFF))

        val payloadLength = ((header[1].toInt() and 0xFF) shl 24) or
            ((header[2].toInt() and 0xFF) shl 16) or
            ((header[3].toInt() and 0xFF) shl 8) or
            (header[4].toInt() and 0xFF)

        if (payloadLength < 0) {
            throw LanFramingException("Invalid signed payload length: $payloadLength")
        }

        validateLength(kind, payloadLength)

        if (kind == LanRecordKind.DATA) {
            val uuid = ByteArray(LanUuidCodec.UUID_BYTE_LENGTH)
            readFully(inputStream, uuid)
            val chunk = ByteArray(payloadLength - uuid.size)
            readFully(inputStream, chunk)
            return LanRecord.Data(LanUuidCodec.networkBytesToBulkRef(uuid, 0), chunk)
        }

        val payload = ByteArray(payloadLength)
        readFully(inputStream, payload)

        return when (kind) {
            LanRecordKind.BOOTSTRAP -> LanRecord.Bootstrap(payload)
            LanRecordKind.BOOTSTRAP_RESULT -> LanRecord.BootstrapResult(payload)
            LanRecordKind.CONTROL -> LanRecord.Control(payload)
            LanRecordKind.DATA -> error("DATA was decoded before the control payload switch")
            LanRecordKind.STREAM_END -> {
                val bulkRef = LanUuidCodec.networkBytesToBulkRef(payload, 0)
                var actualBytes: Long = 0L
                for (i in 0 until 8) {
                    actualBytes = (actualBytes shl 8) or (payload[LanUuidCodec.UUID_BYTE_LENGTH + i].toLong() and 0xFFL)
                }
                LanRecord.StreamEnd(bulkRef, actualBytes)
            }
        }
    }

    internal fun validateLength(kind: LanRecordKind, length: Int) {
        if (length < kind.minPayloadSize || length > kind.maxPayloadSize) {
            throw LanFramingException("$kind length $length out of bounds [${kind.minPayloadSize}..${kind.maxPayloadSize}]")
        }
    }

    @Throws(IOException::class)
    fun readFully(inputStream: InputStream, buffer: ByteArray, offset: Int = 0, length: Int = buffer.size - offset) {
        var totalRead = 0
        while (totalRead < length) {
            val count = inputStream.read(buffer, offset + totalRead, length - totalRead)
            if (count < 0) {
                throw EOFException("Unexpected EOF after $totalRead bytes, expected $length")
            }
            totalRead += count
        }
    }
}
