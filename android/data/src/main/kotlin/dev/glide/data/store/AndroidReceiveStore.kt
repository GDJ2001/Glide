package dev.glide.data.store

import dev.glide.core.domain.CommittedFileHandle
import dev.glide.core.domain.ItemId
import dev.glide.core.domain.ProtocolLimits
import dev.glide.core.domain.SessionId
import dev.glide.core.domain.Sha256Digest
import dev.glide.core.domain.StagingHandle
import dev.glide.core.domain.TransferFailure
import dev.glide.core.ports.ReceiveStore
import dev.glide.core.ports.ReceiveStoreException
import dev.glide.data.db.JournalPhases
import dev.glide.data.db.ReceiveJournalDao
import dev.glide.data.db.ReceiveJournalEntity
import dev.glide.data.db.ReceivedFileDao
import dev.glide.data.db.ReceivedFileEntity
import dev.glide.data.source.StreamHasher
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.OutputStream
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap

/**
 * Production implementation of [ReceiveStore] port from :transfer-core.
 * Quarantines incoming unverified streams in app-private staging storage under noBackupFilesDir/receiving.
 * Enforces preaccept space checks (required + max(256MiB, 5%)), incremental/file SHA-256 verification,
 * atomic filesystem rename to noBackupFilesDir/received, durable Room journal transitions,
 * received-file cataloging, and crash recovery reconciliation.
 */
class AndroidReceiveStore(
    private val rootDir: File,
    private val journalDao: ReceiveJournalDao,
    private val fileCatalogDao: ReceivedFileDao,
    private val freeSpaceProvider: (File) -> Long = { it.usableSpace },
    private val clock: () -> Long = System::currentTimeMillis,
    private val ioDispatcher: CoroutineDispatcher = Dispatchers.IO
) : ReceiveStore {

    val stagingDir: File = File(rootDir, "receiving")
    val receivedDir: File = File(rootDir, "received")
    private val verifiedStagingDigests = ConcurrentHashMap<StagingHandle, Sha256Digest>()

    init {
        if (!stagingDir.exists()) stagingDir.mkdirs()
        if (!receivedDir.exists()) receivedDir.mkdirs()
    }

    override suspend fun hasAvailableSpace(requiredBytes: Long): Boolean = withContext(ioDispatcher) {
        if (requiredBytes < 0) return@withContext false
        try {
            // Checked arithmetic to prevent 64-bit integer overflow:
            // Margin = max(256 MiB, 5% of requiredBytes)
            val margin = maxOf(256L * 1024L * 1024L, (requiredBytes * 0.05).toLong())
            val totalBudget = Math.addExact(requiredBytes, margin)
            val available = freeSpaceProvider(rootDir)
            available >= totalBudget
        } catch (_: ArithmeticException) {
            false
        }
    }

    override suspend fun prepareStaging(
        sessionId: SessionId,
        itemId: ItemId,
        expectedBytes: Long,
        displayName: String,
        mimeType: String,
        relativePath: String?
    ): StagingHandle = withContext(ioDispatcher) {
        if (!hasAvailableSpace(expectedBytes)) {
            val available = freeSpaceProvider(rootDir)
            throw ReceiveStoreException(
                TransferFailure.InsufficientStorage(
                    requiredBytes = expectedBytes,
                    availableBytes = available
                )
            )
        }

        if (expectedBytes < 0 || expectedBytes > ProtocolLimits.MAX_ITEM_BYTES) {
            throw ReceiveStoreException(
                TransferFailure.LimitExceeded(
                    "Item expected bytes ($expectedBytes) exceeds allowed limits"
                )
            )
        }

        val stagingFileName = "${itemId.value}.part"
        val stagingFile = File(stagingDir, stagingFileName)
        val finalKey = UUID.randomUUID().toString()

        // Clean any leftover unverified partial file for this item
        if (stagingFile.exists()) {
            stagingFile.delete()
        }
        stagingFile.createNewFile()

        val sanitizedRelativePath = relativePath?.let { raw ->
            dev.glide.core.folder.SafeRelativePath.parse(raw).getOrNull()?.normalizedPath
        }

        val entry = ReceiveJournalEntity(
            itemId = itemId.value,
            sessionId = sessionId.value,
            stagingKey = stagingFileName,
            finalKey = finalKey,
            displayName = displayName,
            mimeType = mimeType,
            expectedBytes = expectedBytes,
            verifiedDigest = null,
            phase = JournalPhases.PREPARED,
            updatedAtMs = clock(),
            relativePath = sanitizedRelativePath
        )
        journalDao.insertOrUpdate(entry)

        StagingHandle("staging-${itemId.value}")
    }

    /**
     * Prepares staging for finalizing a verified resumable item. When the full item is already held
     * in resumable_staging chunks on disk, returns `(handle, consumeChunksInPlace = true)` when a
     * full duplicate copy would exceed available space, provided at least [RESUME_ASSEMBLY_HEADROOM_BYTES]
     * remains free for chunk-by-chunk consolidation.
     */
    suspend fun prepareResumeAssemblyStaging(
        sessionId: SessionId,
        itemId: ItemId,
        expectedBytes: Long,
        displayName: String,
        mimeType: String,
        relativePath: String? = null
    ): Pair<StagingHandle, Boolean> = withContext(ioDispatcher) {
        if (expectedBytes < 0 || expectedBytes > ProtocolLimits.MAX_ITEM_BYTES) {
            throw ReceiveStoreException(
                TransferFailure.LimitExceeded(
                    "Item expected bytes ($expectedBytes) exceeds allowed limits"
                )
            )
        }

        val fullCopyFits = hasAvailableSpace(expectedBytes)
        if (!fullCopyFits) {
            val available = freeSpaceProvider(rootDir)
            if (available < RESUME_ASSEMBLY_HEADROOM_BYTES) {
                throw ReceiveStoreException(
                    TransferFailure.InsufficientStorage(
                        requiredBytes = RESUME_ASSEMBLY_HEADROOM_BYTES,
                        availableBytes = available
                    )
                )
            }
        }

        val stagingFileName = "${itemId.value}.part"
        val stagingFile = File(stagingDir, stagingFileName)
        val finalKey = UUID.randomUUID().toString()
        if (stagingFile.exists()) {
            stagingFile.delete()
        }
        stagingFile.createNewFile()

        val sanitizedRelativePath = relativePath?.let { raw ->
            dev.glide.core.folder.SafeRelativePath.parse(raw).getOrNull()?.normalizedPath
        }

        val entry = ReceiveJournalEntity(
            itemId = itemId.value,
            sessionId = sessionId.value,
            stagingKey = stagingFileName,
            finalKey = finalKey,
            displayName = displayName,
            mimeType = mimeType,
            expectedBytes = expectedBytes,
            verifiedDigest = null,
            phase = JournalPhases.PREPARED,
            updatedAtMs = clock(),
            relativePath = sanitizedRelativePath
        )
        journalDao.insertOrUpdate(entry)

        StagingHandle("staging-${itemId.value}") to !fullCopyFits
    }

    suspend fun stagingFileFor(handle: StagingHandle): File = withContext(ioDispatcher) {
        val itemId = extractItemId(handle)
        val entry = journalDao.getByItemId(itemId)
            ?: throw ReceiveStoreException(
                TransferFailure.DestinationUnavailable("Staging journal entry missing for handle $handle")
            )
        val stagingFile = File(stagingDir, entry.stagingKey)
        if (!stagingFile.exists()) {
            throw ReceiveStoreException(
                TransferFailure.DestinationUnavailable("Staging file does not exist: ${entry.stagingKey}")
            )
        }
        journalDao.updatePhase(itemId, JournalPhases.WRITING, clock())
        stagingFile
    }

    /**
     * Commits a private staging file whose contents were already cryptographically verified during
     * chunk-by-chunk + whole-file assembly in [ResumableStagingStore.assembleVerifiedReceiverToStaging],
     * avoiding a redundant multi-gigabyte disk pass.
     */
    suspend fun commitPreVerifiedStaging(
        handle: StagingHandle,
        verifiedDigest: Sha256Digest
    ): CommittedFileHandle = withContext(ioDispatcher) {
        val itemId = extractItemId(handle)
        val entry = journalDao.getByItemId(itemId)
            ?: throw ReceiveStoreException(
                TransferFailure.DestinationUnavailable("Staging journal entry missing for handle $handle")
            )

        val stagingFile = File(stagingDir, entry.stagingKey)
        val finalFile = File(receivedDir, entry.finalKey)

        val existingCatalog = fileCatalogDao.getByFileKey(entry.finalKey)
        if (finalFile.exists() && existingCatalog != null && existingCatalog.digest == verifiedDigest.value) {
            journalDao.delete(itemId)
            return@withContext CommittedFileHandle(entry.finalKey)
        }

        if (!stagingFile.exists()) {
            throw ReceiveStoreException(
                TransferFailure.DestinationUnavailable("Staging file missing for commit: ${entry.stagingKey}")
            )
        }

        if (stagingFile.length() != entry.expectedBytes) {
            stagingFile.delete()
            journalDao.delete(itemId)
            throw ReceiveStoreException(
                TransferFailure.IntegrityMismatch(
                    expected = verifiedDigest,
                    actual = Sha256Digest("0".repeat(64))
                )
            )
        }

        journalDao.updateVerifiedDigest(
            itemId = itemId,
            phase = JournalPhases.COMMITTING,
            digest = verifiedDigest.value,
            updatedAtMs = clock()
        )

        val renamed = stagingFile.renameTo(finalFile)
        if (!renamed) {
            throw ReceiveStoreException(
                TransferFailure.WriteFailure("Atomic file rename failed from ${stagingFile.name} to ${finalFile.name}")
            )
        }

        val catalogRecord = ReceivedFileEntity(
            fileKey = entry.finalKey,
            originatingItemId = itemId,
            displayName = entry.displayName,
            mime = entry.mimeType,
            length = entry.expectedBytes,
            digest = verifiedDigest.value,
            receivedAtMs = clock(),
            relativePath = entry.relativePath
        )
        fileCatalogDao.insertOrUpdate(catalogRecord)
        journalDao.delete(itemId)

        CommittedFileHandle(entry.finalKey)
    }

    companion object {
        internal const val RESUME_ASSEMBLY_HEADROOM_BYTES = 64L * 1024L * 1024L
        internal const val STAGING_IO_BUFFER_BYTES = 1024 * 1024 // 1 MiB staging stream buffer
    }

    override suspend fun openStagingOutput(handle: StagingHandle): OutputStream = withContext(ioDispatcher) {
        val itemId = extractItemId(handle)
        val entry = journalDao.getByItemId(itemId)
            ?: throw ReceiveStoreException(
                TransferFailure.DestinationUnavailable("Staging journal entry missing for handle $handle")
            )

        val stagingFile = File(stagingDir, entry.stagingKey)
        if (!stagingFile.exists()) {
            throw ReceiveStoreException(
                TransferFailure.DestinationUnavailable("Staging file does not exist: ${entry.stagingKey}")
            )
        }

        journalDao.updatePhase(itemId, JournalPhases.WRITING, clock())
        BufferedOutputStream(FileOutputStream(stagingFile), STAGING_IO_BUFFER_BYTES)
    }

    override fun recordVerifiedStagingDigest(handle: StagingHandle, digest: Sha256Digest) {
        verifiedStagingDigests[handle] = digest
    }

    override suspend fun commitVerified(
        handle: StagingHandle,
        digest: Sha256Digest
    ): CommittedFileHandle = withContext(ioDispatcher) {
        val preVerified = verifiedStagingDigests.remove(handle)
        if (preVerified == digest) {
            val itemId = extractItemId(handle)
            val entry = journalDao.getByItemId(itemId)
            val stagingFile = entry?.let { File(stagingDir, it.stagingKey) }
            if (entry != null && stagingFile != null && stagingFile.exists() && stagingFile.length() == entry.expectedBytes) {
                return@withContext commitPreVerifiedStaging(handle, digest)
            }
        }
        val itemId = extractItemId(handle)
        val entry = journalDao.getByItemId(itemId)
            ?: throw ReceiveStoreException(
                TransferFailure.DestinationUnavailable("Staging journal entry missing for handle $handle")
            )

        val stagingFile = File(stagingDir, entry.stagingKey)
        val finalFile = File(receivedDir, entry.finalKey)

        // Idempotency check: if final file already exists and is cataloged, return it
        val existingCatalog = fileCatalogDao.getByFileKey(entry.finalKey)
        if (finalFile.exists() && existingCatalog != null && existingCatalog.digest == digest.value) {
            journalDao.delete(itemId)
            return@withContext CommittedFileHandle(entry.finalKey)
        }

        if (!stagingFile.exists()) {
            throw ReceiveStoreException(
                TransferFailure.DestinationUnavailable("Staging file missing for commit: ${entry.stagingKey}")
            )
        }

        // Verify file length matches expected
        if (stagingFile.length() != entry.expectedBytes) {
            stagingFile.delete()
            journalDao.delete(itemId)
            throw ReceiveStoreException(
                TransferFailure.IntegrityMismatch(
                    expected = digest,
                    actual = Sha256Digest("0".repeat(64))
                )
            )
        }

        // Verify SHA-256 digest directly from on-disk staged bytes
        val hashResult = StreamHasher.hashStream(
            inputStream = BufferedInputStream(FileInputStream(stagingFile), STAGING_IO_BUFFER_BYTES),
            expectedBytes = entry.expectedBytes
        )

        if (hashResult.digest != digest) {
            // Digest mismatch! Unverified file is NEVER visible; delete immediately.
            stagingFile.delete()
            journalDao.delete(itemId)
            throw ReceiveStoreException(
                TransferFailure.IntegrityMismatch(
                    expected = digest,
                    actual = hashResult.digest
                )
            )
        }

        // Phase 1: Persist journal COMMITTING with verified digest
        journalDao.updateVerifiedDigest(
            itemId = itemId,
            phase = JournalPhases.COMMITTING,
            digest = digest.value,
            updatedAtMs = clock()
        )

        // Phase 2: Atomic rename within the same filesystem volume
        val renamed = stagingFile.renameTo(finalFile)
        if (!renamed) {
            throw ReceiveStoreException(
                TransferFailure.WriteFailure("Atomic file rename failed from ${stagingFile.name} to ${finalFile.name}")
            )
        }

        // Phase 3: Transactionally record verified file catalog
        val catalogRecord = ReceivedFileEntity(
            fileKey = entry.finalKey,
            originatingItemId = itemId,
            displayName = entry.displayName,
            mime = entry.mimeType,
            length = hashResult.sizeBytes,
            digest = digest.value,
            receivedAtMs = clock(),
            relativePath = entry.relativePath
        )
        fileCatalogDao.insertOrUpdate(catalogRecord)

        // Phase 4: Clean up journal entry
        journalDao.delete(itemId)

        CommittedFileHandle(entry.finalKey)
    }

    override suspend fun findVerifiedCommit(
        itemId: ItemId,
        sizeBytes: Long,
        digest: Sha256Digest
    ): CommittedFileHandle? = withContext(ioDispatcher) {
        val record = fileCatalogDao.getByOriginatingItemId(itemId.value) ?: return@withContext null
        if (record.length != sizeBytes || record.digest != digest.value) return@withContext null
        val file = File(receivedDir, record.fileKey)
        if (file.canonicalFile.parentFile != receivedDir.canonicalFile || !file.isFile ||
            file.length() != sizeBytes) return@withContext null
        val verified = FileInputStream(file).use { StreamHasher.hashStream(it, sizeBytes) }
        if (verified.digest == digest) CommittedFileHandle(record.fileKey) else null
    }

    override suspend fun discardStaging(handle: StagingHandle) = withContext(ioDispatcher) {
        verifiedStagingDigests.remove(handle)
        val itemId = extractItemId(handle)
        val entry = journalDao.getByItemId(itemId)
        if (entry != null) {
            val stagingFile = File(stagingDir, entry.stagingKey)
            if (stagingFile.exists()) {
                stagingFile.delete()
            }
            journalDao.delete(itemId)
        } else {
            val defaultFile = File(stagingDir, "$itemId.part")
            if (defaultFile.exists()) {
                defaultFile.delete()
            }
        }
    }

    /**
     * Reconciles interrupted sessions, commits boundary-verified files, cleans unverified artifacts,
     * detects missing catalog files, and purges stale partial files.
     *
     * @param activeStagingKeys Staging filenames currently owned by an active in-memory session to prevent deletion.
     */
    suspend fun reconcileDetailed(
        activeStagingKeys: Set<String> = emptySet()
    ): ReceiveStoreReconciliationResult = withContext(ioDispatcher) {
        var reconciledCommits = 0
        var purgedPartials = 0
        var missingFilesMarkedDeleted = 0
        val pendingEntries = journalDao.getPendingEntries()

        for (entry in pendingEntries) {
            val finalFile = File(receivedDir, entry.finalKey)
            val stagingFile = File(stagingDir, entry.stagingKey)

            if (entry.phase == JournalPhases.COMMITTING && entry.verifiedDigest != null) {
                // Post-rename or pre-rename crash recovery:
                if (finalFile.exists()) {
                    // Post-rename crash: finalFile is in receivedDir.
                    // Verify that length matches and on-disk SHA-256 matches verifiedDigest
                    val isValid = try {
                        if (finalFile.length() == entry.expectedBytes) {
                            val hash = StreamHasher.hashStream(FileInputStream(finalFile), entry.expectedBytes)
                            hash.digest.value == entry.verifiedDigest
                        } else false
                    } catch (_: Exception) {
                        false
                    }

                    if (isValid) {
                        val sanitizedRelativePath = entry.relativePath?.let { raw ->
                            dev.glide.core.folder.SafeRelativePath.parse(raw).getOrNull()?.normalizedPath
                        }
                        fileCatalogDao.insertOrUpdate(
                            ReceivedFileEntity(
                                fileKey = entry.finalKey,
                                originatingItemId = entry.itemId,
                                displayName = entry.displayName,
                                mime = entry.mimeType,
                                length = entry.expectedBytes,
                                digest = entry.verifiedDigest,
                                receivedAtMs = entry.updatedAtMs,
                                relativePath = sanitizedRelativePath
                            )
                        )
                        journalDao.delete(entry.itemId)
                        reconciledCommits++
                    } else {
                        // Corrupted file on disk; delete and clean journal
                        if (finalFile.exists()) finalFile.delete()
                        journalDao.delete(entry.itemId)
                        purgedPartials++
                    }
                } else if (stagingFile.exists()) {
                    // Pre-rename crash: hash was verified, but rename didn't execute or complete
                    val isValid = try {
                        if (stagingFile.length() == entry.expectedBytes) {
                            val hash = StreamHasher.hashStream(FileInputStream(stagingFile), entry.expectedBytes)
                            hash.digest.value == entry.verifiedDigest
                        } else false
                    } catch (_: Exception) {
                        false
                    }

                    if (isValid) {
                        // Atomically complete the rename to finalKey
                        val renamed = stagingFile.renameTo(finalFile)
                        if (renamed) {
                            val sanitizedRelativePath = entry.relativePath?.let { raw ->
                                dev.glide.core.folder.SafeRelativePath.parse(raw).getOrNull()?.normalizedPath
                            }
                            fileCatalogDao.insertOrUpdate(
                                ReceivedFileEntity(
                                    fileKey = entry.finalKey,
                                    originatingItemId = entry.itemId,
                                    displayName = entry.displayName,
                                    mime = entry.mimeType,
                                    length = entry.expectedBytes,
                                    digest = entry.verifiedDigest,
                                    receivedAtMs = entry.updatedAtMs,
                                    relativePath = sanitizedRelativePath
                                )
                            )
                            journalDao.delete(entry.itemId)
                            reconciledCommits++
                        } else {
                            stagingFile.delete()
                            journalDao.delete(entry.itemId)
                            purgedPartials++
                        }
                    } else {
                        // Corrupted or incomplete staging file; purge
                        stagingFile.delete()
                        journalDao.delete(entry.itemId)
                        purgedPartials++
                    }
                } else {
                    // Neither final nor staging exists; clear orphan journal entry
                    journalDao.delete(entry.itemId)
                    purgedPartials++
                }
            } else {
                // Interrupted during PREPARED or WRITING, or unverified:
                if (entry.stagingKey in activeStagingKeys) {
                    // Active process ownership: do not delete files belonging to an active transfer!
                } else {
                    if (stagingFile.exists()) {
                        stagingFile.delete()
                    }
                    journalDao.delete(entry.itemId)
                    purgedPartials++
                }
            }
        }

        // Database missing file check ("DB missing file"):
        // "A durable record cannot claim a missing file."
        // Verify that all active catalog files actually exist on the filesystem.
        val activeFiles = fileCatalogDao.getActiveFiles()
        for (fileRecord in activeFiles) {
            val diskFile = File(receivedDir, fileRecord.fileKey)
            if (!diskFile.exists()) {
                fileCatalogDao.markDeleted(fileRecord.fileKey, clock())
                missingFilesMarkedDeleted++
            }
        }

        // Remove unreferenced .part files older than 24 hours (excluding active process staging keys)
        val cutoffMs = clock() - (24L * 60L * 60L * 1000L)
        val activeOrJournalKeys = pendingEntries.map { it.stagingKey }.toSet() + activeStagingKeys
        stagingDir.listFiles()?.forEach { file ->
            if (file.name.endsWith(".part") && file.name !in activeOrJournalKeys && file.lastModified() < cutoffMs) {
                if (file.delete()) {
                    purgedPartials++
                }
            }
        }

        ReceiveStoreReconciliationResult(
            reconciledCommits = reconciledCommits,
            purgedPartials = purgedPartials,
            missingFilesMarkedDeleted = missingFilesMarkedDeleted
        )
    }

    /**
     * Backward-compatible overload returning total reconciled actions (commits + purged partials).
     */
    suspend fun reconcile(): Int = reconcileDetailed().let { it.reconciledCommits + it.purgedPartials }

    private fun extractItemId(handle: StagingHandle): String {
        return handle.value.removePrefix("staging-")
    }
}

/**
 * Result data class for [AndroidReceiveStore.reconcileDetailed].
 */
data class ReceiveStoreReconciliationResult(
    val reconciledCommits: Int,
    val purgedPartials: Int,
    val missingFilesMarkedDeleted: Int
) {
    val totalCount: Int get() = reconciledCommits + purgedPartials + missingFilesMarkedDeleted
}
