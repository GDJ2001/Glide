package dev.glide.data.source

import dev.glide.core.domain.ProtocolLimits
import dev.glide.core.domain.SourceHandle
import dev.glide.core.ports.SourceAccess
import dev.glide.core.resume.ContentDigestTree
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.File
import java.io.InputStream
import java.net.URI
import java.security.MessageDigest
import java.util.LinkedHashMap
import kotlin.coroutines.coroutineContext

/**
 * Re-readable source authority used by HARD-022 before Android acts as a resume sender.
 *
 * A URI/handle alone is never treated as proof that the bytes are unchanged. Every resume attempt
 * re-validates current source permission/readability and hashes the complete current source with a
 * bounded chunk buffer. The retained journal may be used only when size, source identity, chunk
 * root and whole-file SHA-256 still match.
 */
class ResumeSourceVerifier(
    private val sourceAccess: SourceAccess,
    private val ioDispatcher: CoroutineDispatcher = Dispatchers.IO,
    private val computeDispatcher: CoroutineDispatcher = Dispatchers.Default,
    private val clock: () -> Long = System::currentTimeMillis
) {

    private data class SnapshotCacheKey(
        val handleValue: String,
        val sizeBytes: Long,
        val chunkSize: Int,
        val lastModifiedMs: Long
    )

    private data class CachedSnapshot(
        val snapshot: ResumeSourceSnapshot,
        val cachedAtMs: Long
    )

    private val cacheLock = Any()
    private val snapshotCache = object : LinkedHashMap<SnapshotCacheKey, CachedSnapshot>(
        SNAPSHOT_CACHE_MAX_ENTRIES,
        0.75f,
        true
    ) {
        override fun removeEldestEntry(
            eldest: MutableMap.MutableEntry<SnapshotCacheKey, CachedSnapshot>?
        ): Boolean = size > SNAPSHOT_CACHE_MAX_ENTRIES
    }

    /**
     * Preflight snapshot helper that can reuse a short-lived bounded cache entry when the source
     * URI, size, chunk size, and local timestamp match cleanly. Revalidation for reconnect resume
     * always bypasses the cache via [snapshot].
     */
    suspend fun snapshotCached(
        handle: SourceHandle,
        chunkSize: Int = DEFAULT_CHUNK_SIZE
    ): ResumeSourceSnapshot = snapshot(handle = handle, chunkSize = chunkSize, allowCache = true)

    suspend fun snapshot(
        handle: SourceHandle,
        chunkSize: Int = DEFAULT_CHUNK_SIZE
    ): ResumeSourceSnapshot = snapshot(handle = handle, chunkSize = chunkSize, allowCache = false)

    private suspend fun snapshot(
        handle: SourceHandle,
        chunkSize: Int,
        allowCache: Boolean
    ): ResumeSourceSnapshot = withContext(ioDispatcher) {
        require(chunkSize in MIN_CHUNK_SIZE..MAX_CHUNK_SIZE) {
            "Resume chunk size must be in $MIN_CHUNK_SIZE..$MAX_CHUNK_SIZE"
        }

        val before = sourceAccess.validateSource(handle)
        require(before.sizeBytes in 1..ProtocolLimits.MAX_ITEM_BYTES) {
            "Only non-empty bounded sources can use true resume"
        }

        val expectedChunks = (before.sizeBytes + chunkSize - 1L) / chunkSize
        require(expectedChunks <= MAX_CHUNK_COUNT) {
            "Resume chunk manifest exceeds the bounded chunk-count policy"
        }

        val lastMod = if (allowCache) resolveLocalLastModifiedMs(handle) else 0L
        val cacheKey = if (allowCache && lastMod > 0L) {
            SnapshotCacheKey(handle.value, before.sizeBytes, chunkSize, lastMod)
        } else {
            null
        }
        if (cacheKey != null) {
            val nowMs = clock()
            val cached = synchronized(cacheLock) { snapshotCache[cacheKey] }
            if (cached != null && nowMs - cached.cachedAtMs <= SNAPSHOT_CACHE_TTL_MS) {
                return@withContext cached.snapshot
            }
        }

        val chunkCountInt = expectedChunks.toInt()
        val chunkHashes: List<ByteArray>
        val wholeFileDigestBytes: ByteArray

        if (chunkCountInt < PARALLEL_HASH_MIN_CHUNKS) {
            val result = hashSequential(handle, before.sizeBytes, chunkSize, chunkCountInt)
            chunkHashes = result.first
            wholeFileDigestBytes = result.second
        } else {
            val result = hashParallelChunks(handle, before.sizeBytes, chunkSize, chunkCountInt)
            chunkHashes = result.first
            wholeFileDigestBytes = result.second
        }

        val after = sourceAccess.validateSource(handle)
        require(after.sizeBytes == before.sizeBytes) {
            "Source size changed during resume verification"
        }

        val digestTree = ContentDigestTree(chunkHashes)

        val computed = ResumeSourceSnapshot(
            sourceIdentity = sourceIdentity(handle),
            totalBytes = before.sizeBytes,
            chunkSize = chunkSize,
            chunkRootHashHex = digestTree.rootHashHex,
            chunkHashesHex = chunkHashes.map(::toHex),
            wholeFileSha256Hex = toHex(wholeFileDigestBytes)
        )

        if (cacheKey != null) {
            synchronized(cacheLock) {
                snapshotCache[cacheKey] = CachedSnapshot(computed, clock())
            }
        }

        computed
    }

    private suspend fun hashSequential(
        handle: SourceHandle,
        totalSizeBytes: Long,
        chunkSize: Int,
        expectedChunks: Int
    ): Pair<List<ByteArray>, ByteArray> {
        val chunkHashes = ArrayList<ByteArray>(expectedChunks)
        val wholeDigest = MessageDigest.getInstance("SHA-256")
        val chunkDigest = MessageDigest.getInstance("SHA-256")
        var totalRead = 0L

        sourceAccess.openSource(handle).use { input ->
            val buffer = ByteArray(chunkSize)
            while (totalRead < totalSizeBytes) {
                coroutineContext.ensureActive()
                val remaining = totalSizeBytes - totalRead
                val wanted = minOf(chunkSize.toLong(), remaining).toInt()
                val read = readExactlyOrEof(input, buffer, wanted)
                require(read == wanted) {
                    "Source ended before its declared size during resume verification"
                }

                chunkDigest.reset()
                chunkDigest.update(buffer, 0, read)
                wholeDigest.update(buffer, 0, read)
                chunkHashes.add(chunkDigest.digest())
                totalRead += read.toLong()
            }

            require(input.read() == -1) {
                "Source grew beyond its declared size during resume verification"
            }
        }

        return chunkHashes to wholeDigest.digest()
    }

    private data class IndexedChunkBlock(
        val index: Int,
        val buffer: ByteArray,
        val length: Int
    )

    private suspend fun hashParallelChunks(
        handle: SourceHandle,
        totalSizeBytes: Long,
        chunkSize: Int,
        expectedChunks: Int
    ): Pair<List<ByteArray>, ByteArray> {
        val workerCount = minOf(Runtime.getRuntime().availableProcessors().coerceAtLeast(2), 4)
        val poolSize = workerCount * 2 + 2
        val freeBuffers = Channel<ByteArray>(capacity = poolSize)
        repeat(poolSize) { freeBuffers.trySend(ByteArray(chunkSize)) }

        val workQueue = Channel<IndexedChunkBlock>(capacity = poolSize)
        val chunkResults = arrayOfNulls<ByteArray>(expectedChunks)
        val wholeDigest = MessageDigest.getInstance("SHA-256")

        coroutineScope {
            val workers = List(workerCount) {
                launch(computeDispatcher) {
                    val workerDigest = MessageDigest.getInstance("SHA-256")
                    for (block in workQueue) {
                        workerDigest.reset()
                        workerDigest.update(block.buffer, 0, block.length)
                        chunkResults[block.index] = workerDigest.digest()
                        freeBuffers.trySend(block.buffer)
                    }
                }
            }

            try {
                sourceAccess.openSource(handle).use { input ->
                    var totalRead = 0L
                    var chunkIndex = 0
                    while (totalRead < totalSizeBytes) {
                        ensureActive()
                        val remaining = totalSizeBytes - totalRead
                        val wanted = minOf(chunkSize.toLong(), remaining).toInt()
                        val buffer = freeBuffers.receive()
                        val read = readExactlyOrEof(input, buffer, wanted)
                        require(read == wanted) {
                            freeBuffers.trySend(buffer)
                            "Source ended before its declared size during resume verification"
                        }

                        wholeDigest.update(buffer, 0, read)
                        workQueue.send(IndexedChunkBlock(chunkIndex, buffer, read))
                        chunkIndex++
                        totalRead += read.toLong()
                    }

                    require(input.read() == -1) {
                        "Source grew beyond its declared size during resume verification"
                    }
                }
                workQueue.close()
                workers.forEach { it.join() }
            } catch (t: Throwable) {
                workQueue.close(t)
                workers.forEach { it.cancel() }
                if (t !is CancellationException) throw t
                throw t
            } finally {
                freeBuffers.close()
            }
        }

        val orderedHashes = ArrayList<ByteArray>(expectedChunks)
        for (i in 0 until expectedChunks) {
            orderedHashes.add(checkNotNull(chunkResults[i]) { "Missing parallel chunk hash at index $i" })
        }
        return orderedHashes to wholeDigest.digest()
    }

    suspend fun revalidate(
        handle: SourceHandle,
        expectedSourceIdentity: String,
        expectedTotalBytes: Long,
        expectedChunkSize: Int,
        expectedChunkRootHashHex: String,
        expectedWholeFileSha256Hex: String
    ): ResumeSourceRevalidationResult {
        val snapshot = try {
            snapshot(handle, expectedChunkSize)
        } catch (error: Throwable) {
            if (error is CancellationException) {
                throw error
            }
            return ResumeSourceRevalidationResult.Unavailable(
                error.message ?: "Source is unavailable"
            )
        }

        return if (
            snapshot.sourceIdentity == expectedSourceIdentity &&
            snapshot.totalBytes == expectedTotalBytes &&
            snapshot.chunkRootHashHex == expectedChunkRootHashHex &&
            snapshot.wholeFileSha256Hex == expectedWholeFileSha256Hex
        ) {
            ResumeSourceRevalidationResult.Unchanged(snapshot)
        } else {
            ResumeSourceRevalidationResult.Changed(snapshot)
        }
    }

    private fun resolveLocalLastModifiedMs(handle: SourceHandle): Long {
        if (!handle.value.startsWith("file://")) return 0L
        return try {
            val file = File(URI(handle.value))
            if (file.isFile) file.lastModified() else 0L
        } catch (_: Throwable) {
            0L
        }
    }

    private fun readExactlyOrEof(
        input: InputStream,
        buffer: ByteArray,
        wanted: Int
    ): Int {
        var offset = 0
        while (offset < wanted) {
            val read = input.read(buffer, offset, wanted - offset)
            if (read < 0) break
            if (read == 0) continue
            offset += read
        }
        return offset
    }

    private fun sourceIdentity(handle: SourceHandle): String {
        val digest = MessageDigest.getInstance("SHA-256")
        digest.update(SOURCE_IDENTITY_DOMAIN.toByteArray(Charsets.UTF_8))
        digest.update(byteArrayOf(0))
        digest.update(handle.value.toByteArray(Charsets.UTF_8))
        return toHex(digest.digest())
    }

    private fun toHex(value: ByteArray): String {
        val chars = CharArray(value.size * 2)
        for (i in value.indices) {
            val v = value[i].toInt() and 0xFF
            chars[i * 2] = HEX_CHARS[v ushr 4]
            chars[i * 2 + 1] = HEX_CHARS[v and 0x0F]
        }
        return String(chars)
    }

    companion object {
        const val MIN_CHUNK_SIZE = 64 * 1024
        const val DEFAULT_CHUNK_SIZE = 1024 * 1024
        const val MAX_CHUNK_SIZE = 16 * 1024 * 1024
        const val MAX_CHUNK_COUNT = 1_048_576L
        private const val SOURCE_IDENTITY_DOMAIN = "GLIDE-ANDROID-SOURCE-V1"
        private const val PARALLEL_HASH_MIN_CHUNKS = 4
        private const val SNAPSHOT_CACHE_MAX_ENTRIES = 16
        private const val SNAPSHOT_CACHE_TTL_MS = 60_000L
        private val HEX_CHARS = charArrayOf(
            '0', '1', '2', '3', '4', '5', '6', '7',
            '8', '9', 'a', 'b', 'c', 'd', 'e', 'f'
        )
    }
}

data class ResumeSourceSnapshot(
    val sourceIdentity: String,
    val totalBytes: Long,
    val chunkSize: Int,
    val chunkRootHashHex: String,
    val chunkHashesHex: List<String>,
    val wholeFileSha256Hex: String
) {
    fun digestTree(): ContentDigestTree =
        ContentDigestTree(chunkHashesHex.map(::hexToBytes))

    private fun hexToBytes(value: String): ByteArray {
        require(
            value.length == 64 &&
                value.all { it in '0'..'9' || it in 'a'..'f' }
        ) {
            "Chunk digest must be canonical lowercase SHA-256"
        }

        return ByteArray(value.length / 2) { index ->
            value.substring(index * 2, index * 2 + 2).toInt(16).toByte()
        }
    }
}

sealed interface ResumeSourceRevalidationResult {
    data class Unchanged(val snapshot: ResumeSourceSnapshot) : ResumeSourceRevalidationResult
    data class Changed(val current: ResumeSourceSnapshot) : ResumeSourceRevalidationResult
    data class Unavailable(val reason: String) : ResumeSourceRevalidationResult
}
