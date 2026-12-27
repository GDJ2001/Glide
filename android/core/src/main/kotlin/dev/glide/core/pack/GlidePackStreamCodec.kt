package dev.glide.core.pack

import dev.glide.core.domain.ItemId
import dev.glide.core.domain.Sha256Digest
import dev.glide.core.domain.TransferItem
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.security.MessageDigest
import java.util.UUID

class PackIntegrityException(message: String, cause: Throwable? = null) : IOException(message, cause)

data class PackWriteResult(
    val actualStreamBytes: Long,
    val packDigest: Sha256Digest,
    val itemDigests: Map<ItemId, Sha256Digest>
)

data class PackReadResult(
    val actualStreamBytes: Long,
    val packDigest: Sha256Digest,
    val verifiedCount: Int,
    val totalVerifiedBytes: Long
)

/**
 * Deterministic, zero-copy big-endian binary codec for `pack-v1` coalesced dataset streaming.
 *
 * Wire format:
 * - Pack Header (12 bytes):
 *   - 4B magic `"GLPK"` (0x47, 0x4C, 0x50, 0x4B)
 *   - 4B uint32 BE version (1)
 *   - 4B uint32 BE itemCount (1..1000)
 * - Repeated `itemCount` entries:
 *   - Entry Header (28 bytes):
 *     - 4B magic `"GPKE"` (0x47, 0x50, 0x4B, 0x45)
 *     - 16B canonical UUID (MSB BE, LSB BE)
 *     - 8B int64 BE declaredSizeBytes
 *   - Entry Payload: exact `declaredSizeBytes` raw bytes
 *   - Entry Trailer (40 bytes):
 *     - 8B int64 BE actualBytes (must equal declaredSizeBytes)
 *     - 32B raw SHA-256 of Entry Payload
 */
object GlidePackStreamCodec {
    val PACK_MAGIC: ByteArray = byteArrayOf(0x47, 0x4C, 0x50, 0x4B) // "GLPK"
    val ENTRY_MAGIC: ByteArray = byteArrayOf(0x47, 0x50, 0x4B, 0x45) // "GPKE"

    const val FORMAT_VERSION: Int = 1
    const val PACK_HEADER_BYTES: Int = 12
    const val ENTRY_HEADER_BYTES: Int = 28
    const val ENTRY_TRAILER_BYTES: Int = 40
    const val ENTRY_FRAMING_BYTES: Int = ENTRY_HEADER_BYTES + ENTRY_TRAILER_BYTES // 68
    const val COPY_BUFFER_BYTES: Int = 65_536

    fun expectedPackedBytes(items: List<TransferItem>): Long {
        var total = PACK_HEADER_BYTES.toLong()
        for (item in items) {
            require(item.sizeBytes >= 0L) { "Item size must be non-negative: ${item.sizeBytes}" }
            total = Math.addExact(total, ENTRY_FRAMING_BYTES.toLong())
            total = Math.addExact(total, item.sizeBytes)
        }
        return total
    }

    suspend fun writePackStream(
        items: List<TransferItem>,
        openSource: suspend (TransferItem) -> InputStream,
        output: OutputStream,
        onItemCompleted: suspend (itemIndex: Int, item: TransferItem, digest: Sha256Digest) -> Unit = { _, _, _ -> },
        onProgress: (itemIndex: Int, item: TransferItem, packPayloadBytesSoFar: Long) -> Unit = { _, _, _ -> }
    ): PackWriteResult {
        require(items.isNotEmpty()) { "Pack must contain at least 1 item" }
        val packHasher = MessageDigest.getInstance("SHA-256")
        val itemDigests = LinkedHashMap<ItemId, Sha256Digest>(items.size)
        val buffer = ByteArray(COPY_BUFFER_BYTES)
        var totalStreamBytes = 0L
        var totalPayloadBytes = 0L

        fun emit(bytes: ByteArray, offset: Int = 0, length: Int = bytes.size) {
            if (length <= 0) return
            output.write(bytes, offset, length)
            packHasher.update(bytes, offset, length)
            totalStreamBytes += length
        }

        val packHeader = ByteArray(PACK_HEADER_BYTES)
        System.arraycopy(PACK_MAGIC, 0, packHeader, 0, 4)
        writeIntBe(packHeader, 4, FORMAT_VERSION)
        writeIntBe(packHeader, 8, items.size)
        emit(packHeader)

        val entryHeader = ByteArray(ENTRY_HEADER_BYTES)
        val entryTrailer = ByteArray(ENTRY_TRAILER_BYTES)
        val itemHasher = MessageDigest.getInstance("SHA-256")

        for ((idx, item) in items.withIndex()) {
            val uuid = UUID.fromString(item.id.value)
            System.arraycopy(ENTRY_MAGIC, 0, entryHeader, 0, 4)
            writeLongBe(entryHeader, 4, uuid.mostSignificantBits)
            writeLongBe(entryHeader, 12, uuid.leastSignificantBits)
            writeLongBe(entryHeader, 20, item.sizeBytes)
            emit(entryHeader)

            itemHasher.reset()
            var itemBytes = 0L
            openSource(item).use { source ->
                while (true) {
                    val read = source.read(buffer, 0, buffer.size)
                    if (read < 0) break
                    if (read == 0) continue
                    itemBytes = Math.addExact(itemBytes, read.toLong())
                    if (itemBytes > item.sizeBytes) {
                        throw IOException("Source '${item.name}' grew beyond declared size ${item.sizeBytes} bytes")
                    }
                    itemHasher.update(buffer, 0, read)
                    emit(buffer, 0, read)
                    totalPayloadBytes += read.toLong()
                    onProgress(idx, item, totalPayloadBytes)
                }
            }
            if (itemBytes != item.sizeBytes) {
                throw EOFException("Source '${item.name}' ended early: expected ${item.sizeBytes} bytes, read $itemBytes")
            }

            val rawItemHash = itemHasher.digest()
            val itemDigest = Sha256Digest.fromByteArray(rawItemHash)
            val offeredDigest = item.digest
            if (offeredDigest != null && offeredDigest != itemDigest) {
                throw PackIntegrityException("Source '${item.name}' digest changed after offer")
            }

            writeLongBe(entryTrailer, 0, itemBytes)
            System.arraycopy(rawItemHash, 0, entryTrailer, 8, 32)
            emit(entryTrailer)

            itemDigests[item.id] = itemDigest
            onItemCompleted(idx, item, itemDigest)
            if (item.sizeBytes == 0L) {
                onProgress(idx, item, totalPayloadBytes)
            }
        }

        output.flush()
        return PackWriteResult(
            actualStreamBytes = totalStreamBytes,
            packDigest = Sha256Digest.fromByteArray(packHasher.digest()),
            itemDigests = itemDigests
        )
    }

    suspend fun demuxPackStream(
        input: InputStream,
        expectedItems: List<TransferItem>,
        openEntryStaging: suspend (TransferItem) -> OutputStream,
        onEntryVerified: suspend (itemIndex: Int, item: TransferItem, actualBytes: Long, digest: Sha256Digest) -> Unit,
        onEntryFailed: suspend (itemIndex: Int, item: TransferItem, error: Throwable) -> Unit = { _, _, _ -> },
        onProgress: (itemIndex: Int, item: TransferItem, packPayloadBytesSoFar: Long) -> Unit = { _, _, _ -> }
    ): PackReadResult {
        require(expectedItems.isNotEmpty()) { "Expected items list must be non-empty" }
        val packHasher = MessageDigest.getInstance("SHA-256")
        var totalStreamBytes = 0L
        var totalPayloadBytes = 0L

        fun readExact(target: ByteArray, length: Int, context: String) {
            var offset = 0
            while (offset < length) {
                val read = input.read(target, offset, length - offset)
                if (read < 0) {
                    throw EOFException("Unexpected end of pack stream while reading $context (got $offset of $length bytes)")
                }
                offset += read
            }
            packHasher.update(target, 0, length)
            totalStreamBytes += length.toLong()
        }

        val packHeader = ByteArray(PACK_HEADER_BYTES)
        readExact(packHeader, PACK_HEADER_BYTES, "pack header")
        if (!matchesMagic(packHeader, PACK_MAGIC)) {
            throw PackIntegrityException("Invalid pack stream magic header")
        }
        val version = readIntBe(packHeader, 4)
        if (version != FORMAT_VERSION) {
            throw PackIntegrityException("Unsupported pack format version: $version")
        }
        val declaredCount = readIntBe(packHeader, 8)
        if (declaredCount != expectedItems.size) {
            throw PackIntegrityException("Pack header itemCount $declaredCount does not match expected ${expectedItems.size}")
        }

        val entryHeader = ByteArray(ENTRY_HEADER_BYTES)
        val entryTrailer = ByteArray(ENTRY_TRAILER_BYTES)
        val buffer = ByteArray(COPY_BUFFER_BYTES)
        val itemHasher = MessageDigest.getInstance("SHA-256")

        for ((idx, item) in expectedItems.withIndex()) {
            readExact(entryHeader, ENTRY_HEADER_BYTES, "entry header #$idx")
            if (!matchesMagic(entryHeader, ENTRY_MAGIC)) {
                throw PackIntegrityException("Invalid entry magic header at index $idx")
            }
            val msb = readLongBe(entryHeader, 4)
            val lsb = readLongBe(entryHeader, 12)
            val entryUuid = UUID(msb, lsb).toString().lowercase()
            if (entryUuid != item.id.value.lowercase()) {
                throw PackIntegrityException("Entry UUID mismatch at index $idx: got $entryUuid, expected ${item.id.value}")
            }
            val declaredSize = readLongBe(entryHeader, 20)
            if (declaredSize != item.sizeBytes) {
                throw PackIntegrityException("Entry size mismatch for '${item.name}': got $declaredSize, expected ${item.sizeBytes}")
            }

            itemHasher.reset()
            var remaining = declaredSize
            var entryVerified = false
            try {
                openEntryStaging(item).use { stagingOut ->
                    while (remaining > 0L) {
                        val toRead = minOf(remaining, buffer.size.toLong()).toInt()
                        val read = input.read(buffer, 0, toRead)
                        if (read < 0) {
                            throw EOFException("Unexpected end of pack stream during payload for '${item.name}'")
                        }
                        if (read == 0) continue
                        stagingOut.write(buffer, 0, read)
                        itemHasher.update(buffer, 0, read)
                        packHasher.update(buffer, 0, read)
                        totalStreamBytes += read.toLong()
                        totalPayloadBytes += read.toLong()
                        remaining -= read.toLong()
                        onProgress(idx, item, totalPayloadBytes)
                    }
                    stagingOut.flush()
                }

                readExact(entryTrailer, ENTRY_TRAILER_BYTES, "entry trailer #$idx")
                val trailerBytes = readLongBe(entryTrailer, 0)
                if (trailerBytes != declaredSize) {
                    throw PackIntegrityException("Entry trailer byte count mismatch for '${item.name}': got $trailerBytes, expected $declaredSize")
                }
                val expectedRawHash = entryTrailer.copyOfRange(8, 40)
                val actualRawHash = itemHasher.digest()
                if (!expectedRawHash.contentEquals(actualRawHash)) {
                    throw PackIntegrityException("Entry SHA-256 mismatch for '${item.name}'")
                }
                val actualDigest = Sha256Digest.fromByteArray(actualRawHash)
                val offeredDigest = item.digest
                if (offeredDigest != null && offeredDigest != actualDigest) {
                    throw PackIntegrityException("Entry digest does not match offered digest for '${item.name}'")
                }

                entryVerified = true
                onEntryVerified(idx, item, declaredSize, actualDigest)
                if (declaredSize == 0L) {
                    onProgress(idx, item, totalPayloadBytes)
                }
            } catch (error: Throwable) {
                if (!entryVerified) {
                    onEntryFailed(idx, item, error)
                }
                throw error
            }
        }

        val trailingCheck = input.read()
        if (trailingCheck >= 0) {
            throw PackIntegrityException("Unexpected trailing bytes after final pack entry trailer")
        }

        return PackReadResult(
            actualStreamBytes = totalStreamBytes,
            packDigest = Sha256Digest.fromByteArray(packHasher.digest()),
            verifiedCount = expectedItems.size,
            totalVerifiedBytes = totalPayloadBytes
        )
    }

    private fun matchesMagic(data: ByteArray, magic: ByteArray): Boolean =
        data.size >= magic.size &&
            data[0] == magic[0] &&
            data[1] == magic[1] &&
            data[2] == magic[2] &&
            data[3] == magic[3]

    private fun writeIntBe(target: ByteArray, offset: Int, value: Int) {
        target[offset] = (value ushr 24).toByte()
        target[offset + 1] = (value ushr 16).toByte()
        target[offset + 2] = (value ushr 8).toByte()
        target[offset + 3] = value.toByte()
    }

    private fun readIntBe(source: ByteArray, offset: Int): Int =
        ((source[offset].toInt() and 0xFF) shl 24) or
            ((source[offset + 1].toInt() and 0xFF) shl 16) or
            ((source[offset + 2].toInt() and 0xFF) shl 8) or
            (source[offset + 3].toInt() and 0xFF)

    private fun writeLongBe(target: ByteArray, offset: Int, value: Long) {
        target[offset] = (value ushr 56).toByte()
        target[offset + 1] = (value ushr 48).toByte()
        target[offset + 2] = (value ushr 40).toByte()
        target[offset + 3] = (value ushr 32).toByte()
        target[offset + 4] = (value ushr 24).toByte()
        target[offset + 5] = (value ushr 16).toByte()
        target[offset + 6] = (value ushr 8).toByte()
        target[offset + 7] = value.toByte()
    }

    private fun readLongBe(source: ByteArray, offset: Int): Long =
        ((source[offset].toLong() and 0xFF) shl 56) or
            ((source[offset + 1].toLong() and 0xFF) shl 48) or
            ((source[offset + 2].toLong() and 0xFF) shl 40) or
            ((source[offset + 3].toLong() and 0xFF) shl 32) or
            ((source[offset + 4].toLong() and 0xFF) shl 24) or
            ((source[offset + 5].toLong() and 0xFF) shl 16) or
            ((source[offset + 6].toLong() and 0xFF) shl 8) or
            (source[offset + 7].toLong() and 0xFF)
}
