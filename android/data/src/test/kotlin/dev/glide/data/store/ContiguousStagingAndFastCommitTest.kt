package dev.glide.data.store

import dev.glide.core.domain.ItemId
import dev.glide.core.domain.SessionId
import dev.glide.core.domain.Sha256Digest
import dev.glide.core.domain.SourceHandle
import dev.glide.core.ports.SourceAccess
import dev.glide.core.ports.SourceMetadata
import dev.glide.core.resume.ContentDigestTree
import dev.glide.data.db.ResumableSessionDao
import dev.glide.data.db.ResumableSessionEntity
import dev.glide.data.source.ResumeSourceVerifier
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.InputStream
import java.security.MessageDigest
import java.util.UUID

class ContiguousStagingAndFastCommitTest {

    @get:Rule
    val tempFolder = TemporaryFolder()

    private lateinit var resumeStagingDir: File
    private lateinit var receiveRootDir: File
    private lateinit var fakeResumeDao: CountingFakeResumableSessionDao
    private lateinit var resumableStore: ResumableStagingStore
    private lateinit var receiveStore: AndroidReceiveStore

    @Before
    fun setUp() {
        resumeStagingDir = tempFolder.newFolder("resume_staging")
        receiveRootDir = tempFolder.newFolder("receive_root")
        fakeResumeDao = CountingFakeResumableSessionDao()
        resumableStore = ResumableStagingStore(
            stagingBaseDir = resumeStagingDir,
            resumableSessionDao = fakeResumeDao
        )
        receiveStore = AndroidReceiveStore(
            rootDir = receiveRootDir,
            journalDao = FakeReceiveJournalDao(),
            fileCatalogDao = FakeReceivedFileDao()
        )
    }

    @Test
    fun contiguousStreamCheckpointsPeriodicallyAndPromotesWithSingleWrite(): Unit = runBlocking {
        val chunkSize = 1024 * 1024 // 1 MiB
        val totalSize = 3 * 1024 * 1024 + 512 // 3.5 MiB (4 chunks < 32 MiB interval)
        val payload = ByteArray(totalSize) { ((it * 13) and 0xFF).toByte() }

        val chunkDigests = mutableListOf<ByteArray>()
        val chunkHexes = mutableListOf<String>()
        var off = 0
        while (off < totalSize) {
            val len = minOf(chunkSize, totalSize - off)
            val d = MessageDigest.getInstance("SHA-256").apply { update(payload, off, len) }.digest()
            chunkDigests.add(d)
            chunkHexes.add(d.joinToString("") { "%02x".format(it) })
            off += len
        }
        val rootHex = ContentDigestTree(chunkDigests).rootHashHex
        val wholeHex = MessageDigest.getInstance("SHA-256").digest(payload).joinToString("") { "%02x".format(it) }
        val peerFp = "a".repeat(64)
        val sessionIdStr = UUID.randomUUID().toString()
        val itemIdStr = UUID.randomUUID().toString()

        resumableStore.initReceiverSession(
            originalSessionId = sessionIdStr,
            itemId = itemIdStr,
            itemName = "video.mp4",
            mimeType = "video/mp4",
            peerFingerprintHex = peerFp,
            totalBytes = totalSize.toLong(),
            chunkSize = chunkSize,
            chunkRootHashHex = rootHex
        )

        val stream = resumableStore.openContiguousReceiverStream(sessionIdStr, itemIdStr)
        assertNotNull(stream)

        // Write chunks 0, 1, 2 (3 MiB total, under 32 MiB checkpoint interval)
        var offset = 0
        for (i in 0L until 3L) {
            stream!!.outputStream.write(payload, offset, chunkSize)
            assertTrue(stream.recordVerifiedChunk(i, chunkSize, chunkHexes[i.toInt()]))
            offset += chunkSize
        }
        // Chunks < 32 MiB should stay batched without per-chunk Room compareAndAdvance DB writes
        assertEquals(0, fakeResumeDao.compareAndAdvanceCalls)

        // Write final partial chunk -> reaches totalBytes and persists checkpoint automatically
        val tailLen = totalSize - offset
        stream!!.outputStream.write(payload, offset, tailLen)
        assertTrue(stream.recordVerifiedChunk(3L, tailLen, chunkHexes[3]))
        stream.flushCheckpoint()
        stream.close()

        assertEquals(1, fakeResumeDao.compareAndAdvanceCalls)
        val entity = fakeResumeDao.get(sessionIdStr, itemIdStr)
        assertEquals(4L, entity?.verifiedChunks)
        assertEquals(totalSize.toLong(), entity?.contiguousByteOffset)

        val stagingHandle = receiveStore.prepareStaging(
            sessionId = SessionId(sessionIdStr),
            itemId = ItemId(itemIdStr),
            expectedBytes = totalSize.toLong(),
            displayName = "video.mp4",
            mimeType = "video/mp4"
        )
        val stagingFile = receiveStore.stagingFileFor(stagingHandle)
        assertTrue(resumableStore.promoteContiguousPayloadToStaging(sessionIdStr, itemIdStr, stagingFile))

        val expectedDigest = Sha256Digest(wholeHex)
        receiveStore.recordVerifiedStagingDigest(stagingHandle, expectedDigest)
        val committed = receiveStore.commitVerified(stagingHandle, expectedDigest)

        val finalFile = File(receiveStore.receivedDir, committed.value)
        assertTrue(finalFile.isFile)
        assertArrayEquals(payload, finalFile.readBytes())
        assertFalse(File(entity!!.stagingPath!!, ResumableStagingStore.PAYLOAD_PART_FILE_NAME).exists())
    }

    @Test
    fun reconcileTruncatesUncheckpointedTailInContiguousPayload(): Unit = runTest {
        val chunkSize = 1024 * 1024
        val totalSize = 3 * 1024 * 1024
        val payload = ByteArray(totalSize) { (it and 0xFF).toByte() }
        val chunkDigests = (0 until 3).map { i ->
            MessageDigest.getInstance("SHA-256").apply {
                update(payload, i * chunkSize, chunkSize)
            }.digest()
        }
        val chunkHexes = chunkDigests.map { it.joinToString("") { b -> "%02x".format(b) } }
        val peerFp = "b".repeat(64)

        val localDao = CountingFakeResumableSessionDao()
        val localStore = ResumableStagingStore(resumeStagingDir, localDao)
        val itemDir = localStore.initReceiverSession(
            originalSessionId = "orig-rec",
            itemId = "item-rec",
            itemName = "archive.tar",
            peerFingerprintHex = peerFp,
            totalBytes = totalSize.toLong(),
            chunkSize = chunkSize,
            chunkRootHashHex = ContentDigestTree(chunkDigests).rootHashHex
        )

        // Simulate 1 verified chunk in DB plus 512 KiB uncheckpointed dirty tail in payload.part
        val payloadFile = File(itemDir, ResumableStagingStore.PAYLOAD_PART_FILE_NAME)
        FileOutputStream(payloadFile).use { out ->
            out.write(payload, 0, chunkSize + 512 * 1024)
        }
        assertEquals(
            1,
            localDao.compareAndAdvance(
                originalSessionId = "orig-rec",
                itemId = "item-rec",
                expectedVerifiedChunks = 0L,
                expectedContiguousByteOffset = 0L,
                newVerifiedChunks = 1L,
                newContiguousByteOffset = chunkSize.toLong(),
                newVerifiedChunkHashesHex = chunkHexes[0],
                updatedAtMs = System.currentTimeMillis()
            )
        )

        val reconciled = localStore.reconcileReceiverForResume(
            originalSessionId = "orig-rec",
            itemId = "item-rec",
            authenticatedPeerFingerprintHex = peerFp,
            peerStillTrusted = true,
            requirePositiveRemainder = false
        )
        assertTrue(reconciled is ResumeReceiverRevalidationResult.Ready)
        val ready = reconciled as ResumeReceiverRevalidationResult.Ready
        assertEquals(1L, ready.verifiedChunks)
        assertEquals(chunkSize.toLong(), ready.contiguousByteOffset)
        assertEquals(chunkSize.toLong(), payloadFile.length())
    }

    @Test
    fun resumeSourceVerifierParallelChunkHashingMatchesSequentialExactly(): Unit = runBlocking {
        val totalSize = 5 * 1024 * 1024 + 42 // >= 4 chunks triggers parallel workers
        val payload = ByteArray(totalSize) { ((it * 7 + 11) and 0xFF).toByte() }
        val file = File(tempFolder.root, "large_source.bin")
        file.writeBytes(payload)

        val sourceAccess = object : SourceAccess {
            override suspend fun validateSource(handle: SourceHandle) = SourceMetadata(
                name = "large_source.bin",
                mimeType = "application/octet-stream",
                sizeBytes = file.length()
            )

            override suspend fun openSource(handle: SourceHandle): InputStream = FileInputStream(file)
        }

        val verifier = ResumeSourceVerifier(sourceAccess)
        val parallelSnapshot = verifier.snapshot(
            SourceHandle(file.toURI().toString()),
            chunkSize = ResumeSourceVerifier.DEFAULT_CHUNK_SIZE
        )

        val chunkSize = ResumeSourceVerifier.DEFAULT_CHUNK_SIZE
        val expectedHashes = mutableListOf<ByteArray>()
        var offset = 0
        while (offset < totalSize) {
            val len = minOf(chunkSize, totalSize - offset)
            expectedHashes.add(
                MessageDigest.getInstance("SHA-256").apply { update(payload, offset, len) }.digest()
            )
            offset += len
        }
        val expectedWholeHex = MessageDigest.getInstance("SHA-256").digest(payload)
            .joinToString("") { "%02x".format(it) }

        assertEquals(expectedWholeHex, parallelSnapshot.wholeFileSha256Hex)
        assertEquals(ContentDigestTree(expectedHashes).rootHashHex, parallelSnapshot.chunkRootHashHex)
        assertEquals(expectedHashes.size, parallelSnapshot.chunkHashesHex.size)
        for (i in expectedHashes.indices) {
            assertEquals(
                expectedHashes[i].joinToString("") { "%02x".format(it) },
                parallelSnapshot.chunkHashesHex[i]
            )
        }
    }

    private class CountingFakeResumableSessionDao : ResumableSessionDao {
        private val sessions = mutableMapOf<Pair<String, String>, ResumableSessionEntity>()
        var compareAndAdvanceCalls = 0
            private set

        override suspend fun insertIfAbsent(session: ResumableSessionEntity): Long {
            val key = session.originalSessionId to session.itemId
            if (sessions.containsKey(key)) return -1L
            sessions[key] = session
            return 1L
        }

        override suspend fun get(originalSessionId: String, itemId: String): ResumableSessionEntity? =
            sessions[originalSessionId to itemId]

        override suspend fun getAllResumableSessions(): List<ResumableSessionEntity> =
            sessions.values.sortedByDescending { it.updatedAtMs }

        override suspend fun compareAndAdvance(
            originalSessionId: String,
            itemId: String,
            expectedVerifiedChunks: Long,
            expectedContiguousByteOffset: Long,
            newVerifiedChunks: Long,
            newContiguousByteOffset: Long,
            newVerifiedChunkHashesHex: String,
            updatedAtMs: Long
        ): Int {
            compareAndAdvanceCalls++
            val key = originalSessionId to itemId
            val existing = sessions[key] ?: return 0
            if (existing.verifiedChunks != expectedVerifiedChunks ||
                existing.contiguousByteOffset != expectedContiguousByteOffset
            ) {
                return 0
            }
            sessions[key] = existing.copy(
                verifiedChunks = newVerifiedChunks,
                contiguousByteOffset = newContiguousByteOffset,
                verifiedChunkHashesHex = newVerifiedChunkHashesHex,
                updatedAtMs = updatedAtMs
            )
            return 1
        }

        override suspend fun rewindProgress(
            originalSessionId: String,
            itemId: String,
            verifiedChunks: Long,
            contiguousByteOffset: Long,
            verifiedChunkHashesHex: String,
            updatedAtMs: Long
        ): Int {
            val key = originalSessionId to itemId
            val existing = sessions[key] ?: return 0
            if (existing.verifiedChunks < verifiedChunks ||
                existing.contiguousByteOffset < contiguousByteOffset
            ) {
                return 0
            }
            sessions[key] = existing.copy(
                verifiedChunks = verifiedChunks,
                contiguousByteOffset = contiguousByteOffset,
                verifiedChunkHashesHex = verifiedChunkHashesHex,
                updatedAtMs = updatedAtMs
            )
            return 1
        }

        override suspend fun delete(originalSessionId: String, itemId: String) {
            sessions.remove(originalSessionId to itemId)
        }

        override suspend fun getExpiredSessions(currentMs: Long): List<ResumableSessionEntity> =
            sessions.values.filter { it.expiresAtMs <= currentMs }

        override suspend fun deleteExpired(currentMs: Long): Int {
            val keys = sessions.filterValues { it.expiresAtMs <= currentMs }.keys.toList()
            keys.forEach { sessions.remove(it) }
            return keys.size
        }

        override suspend fun getSessionCount(): Int = sessions.size
    }
}
