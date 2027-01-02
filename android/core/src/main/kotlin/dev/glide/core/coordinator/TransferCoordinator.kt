package dev.glide.core.coordinator

import dev.glide.core.domain.BatchId
import dev.glide.core.domain.BulkRef
import dev.glide.core.domain.CommittedFileHandle
import dev.glide.core.domain.DeviceRole
import dev.glide.core.domain.ItemId
import dev.glide.core.domain.MessageId
import dev.glide.core.domain.PeerId
import dev.glide.core.domain.SessionId
import dev.glide.core.domain.Sha256Digest
import dev.glide.core.domain.SourceHandle
import dev.glide.core.domain.StagingHandle
import dev.glide.core.domain.TransferBatch
import dev.glide.core.domain.TransferFailure
import dev.glide.core.domain.TransferItem
import dev.glide.core.identity.PersistentTrustManager
import dev.glide.core.identity.VerifiedPeerIdentity
import dev.glide.core.pack.BatchPackagePlanner
import dev.glide.core.pack.BoundedBytePipe
import dev.glide.core.pack.GlidePackStreamCodec
import dev.glide.core.pack.PackIntegrityException
import dev.glide.core.pack.PackWriteResult
import dev.glide.core.pack.TransferExecutionUnit
import dev.glide.core.ports.AuthenticatedChannelContextProvider
import dev.glide.core.ports.ConnectionEvent
import dev.glide.core.ports.HistoryStore
import dev.glide.core.ports.ItemRecord
import dev.glide.core.ports.ReceiveStore
import dev.glide.core.ports.ReceiverResumeStream
import dev.glide.core.ports.SessionRecord
import dev.glide.core.ports.InputStreamProvider
import dev.glide.core.ports.StreamExpectation
import dev.glide.core.ports.SourceAccess
import dev.glide.core.ports.TransferTransport
import dev.glide.core.protocol.Envelope
import dev.glide.core.protocol.BatchEndBody
import dev.glide.core.protocol.BatchResultBody
import dev.glide.core.protocol.IdentityResumeTranscript
import dev.glide.core.protocol.OfferDecisionBody
import dev.glide.core.protocol.IdentityChallengeDto
import dev.glide.core.protocol.IdentityResponseDto
import dev.glide.core.protocol.MessageTypes
import dev.glide.core.protocol.NegotiationConstants
import dev.glide.core.protocol.PackEndBody
import dev.glide.core.protocol.PackReadyBody
import dev.glide.core.protocol.PackResultBody
import dev.glide.core.protocol.PackStartBody
import dev.glide.core.protocol.ProtocolCodec
import dev.glide.core.protocol.ResumeAcceptDto
import dev.glide.core.protocol.ResumeOfferMetadata
import dev.glide.core.protocol.ResumeRejectCodes
import dev.glide.core.protocol.ResumeRejectDto
import dev.glide.core.protocol.ResumeRequestDto
import dev.glide.core.protocol.ResumeResultDto
import dev.glide.core.protocol.ResumeStreamReadyDto
import dev.glide.core.protocol.ResumeStreamStartDto
import dev.glide.core.protocol.WireErrorCodes
import dev.glide.core.resume.ResumeAuthorityLookup
import dev.glide.core.resume.ResumeBatchManifest
import dev.glide.core.resume.ResumeBatchReconnect
import dev.glide.core.resume.ResumeReconnectPlan
import dev.glide.core.resume.ResumeReconnectState
import dev.glide.core.resume.ResumeRequestAuthority
import dev.glide.core.resume.ResumeSenderReadySource
import dev.glide.core.resume.ResumeSourcePreflight
import dev.glide.core.resume.ResumeStreamSupport
import dev.glide.core.security.ProtocolRateLimiter
import dev.glide.core.security.ProtocolSequencer
import dev.glide.core.security.RateLimitResult
import dev.glide.core.security.SequencerResult
import dev.glide.core.stream.HashingInputStream
import dev.glide.core.stream.StreamHasher
import dev.glide.core.stream.StreamProgressSampler
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.util.Collections
import java.util.concurrent.ConcurrentHashMap
import java.util.UUID

/**
 * Default sender wait for the receiver's final BATCH_RESULT before settling as DeliveryUnconfirmed.
 * Generous enough for a receiver to finish committing a very large batch, short enough that a
 * receipt lost to a vanished peer never leaves the sender hanging.
 */
const val DEFAULT_SENDER_RECEIPT_TIMEOUT_MS: Long = 20_000L

/**
 * Coordinates deterministic transfer protocol execution between [TransferReducer], [TransferTransport],
 * [SourceAccess], and [ReceiveStore] for one-file (and sequential multi-file) transfers (GLIDE-015).
 *
 * Runs all state transitions sequentially using a Mutex, handles all transport and stream callbacks,
 * executes reducer effects, records history in [HistoryStore], and exposes immutable [SessionState] for the UI.
 */
class TransferCoordinator(
    sessionId: SessionId? = null,
    val role: DeviceRole,
    val peerId: PeerId,
    val localDisplayName: String = "Glide Device",
    val transport: TransferTransport,
    val sourceAccess: SourceAccess,
    val receiveStore: ReceiveStore,
    val scope: CoroutineScope,
    val senderBatch: TransferBatch? = null,
    val sourceMap: Map<ItemId, SourceHandle> = emptyMap(),
    val historyStore: HistoryStore? = null,
    val clock: () -> Long = System::currentTimeMillis,
    val ioDispatcher: CoroutineDispatcher = Dispatchers.IO,
    val rateLimiter: ProtocolRateLimiter? = ProtocolRateLimiter(clock = clock),
    val sequencer: ProtocolSequencer = ProtocolSequencer(clock = clock),
    val persistentTrustManager: PersistentTrustManager? = null,
    val expectedPeerFingerprintHex: String? = null,
    val onVerifiedPeerIdentity: ((VerifiedPeerIdentity) -> Unit)? = null,
    val resumeSourcePreflight:
        (suspend (SourceHandle) -> ResumeSourcePreflight)? = null,
    val persistSenderResumeAuthority:
        (suspend (
            SessionId,
            dev.glide.core.domain.TransferItem,
            SourceHandle,
            String,
            ResumeSourcePreflight
        ) -> Unit)? = null,
    val persistReceiverResumeAuthority:
        (suspend (
            SessionId,
            dev.glide.core.domain.TransferItem,
            String
        ) -> Unit)? = null,
    val recordReceiverResumeChunk:
        (suspend (
            SessionId,
            ItemId,
            Long,
            ByteArray
        ) -> Boolean)? = null,
    val purgeResumeItemAuthority:
        (suspend (
            SessionId,
            ItemId
        ) -> Unit)? = null,
    resumeReconnectPlan:
        ResumeReconnectPlan? = null,
    val loadReceiverResumeAuthority:
        (suspend (
            SessionId,
            ItemId,
            String
        ) -> ResumeAuthorityLookup<
            ResumeRequestAuthority
                .ReceiverJournal
        >)? = null,
    val loadSenderResumeAuthority:
        (suspend (
            SessionId,
            ItemId,
            String
        ) -> ResumeAuthorityLookup<
            ResumeSenderReadySource
        >)? = null,
    val finalizeReceiverResumeItem:
        (suspend (
            SessionId,
            SessionId,
            ItemId,
            String
        ) -> CommittedFileHandle)? = null,
    val enableTrueResumeCapability: Boolean = false,
    private val persistAcceptedResumeBatch: (suspend (ResumeBatchManifest, DeviceRole) -> Unit)? = null,
    private val recordResumeBatchCommit: (suspend (SessionId, ItemId, Long, dev.glide.core.domain.Sha256Digest) -> Unit)? = null,
    private val resumeBatch: ResumeBatchReconnect? = null,
    private val purgeAcceptedResumeBatch: (suspend (SessionId) -> Unit)? = null,
    private val recoverResumeCommitReceipts: (suspend (ResumeBatchManifest, Int) -> Int)? = null,
    val peerDisplayName: String? = null,
    val openReceiverResumeStream:
        (suspend (
            SessionId,
            ItemId
        ) -> ReceiverResumeStream?)? = null,
    val promoteReceiverResumeToStaging:
        (suspend (
            SessionId,
            ItemId,
            StagingHandle
        ) -> Boolean)? = null,
    val enablePackStreaming: Boolean = true,
    /**
     * Maximum time a sender waits in [SessionPhase.AwaitingReceipt] for the receiver's final
     * BATCH_RESULT before settling as DeliveryUnconfirmed. Covers a receipt that was lost
     * because the peer left the link (e.g. Wi-Fi / hotspot dropped) without closing the socket.
     */
    val receiptTimeoutMs: Long = DEFAULT_SENDER_RECEIPT_TIMEOUT_MS
) {
    private var resumeReconnectPlan = resumeReconnectPlan
    private var resumeBatchStarted = false
    private var resumeBatchIndex = 0
    private var resumeReceiverVerifiedCount = resumeBatch?.receiverVerifiedCount ?: 0
    private var emptyResumeRequestId: String? = null
    private var approvedResumeSourceHashes: List<String> = emptyList()
    private var lastResumeProgressNanos = 0L
    @Volatile
    var originalResumableSessionId: String? = resumeBatch?.manifest?.sessionId?.value
        private set
    private class ResumeJournalException(
        message: String
    ) : IllegalStateException(message)

    @Volatile
    private var boundSessionId: SessionId? = sessionId

    val sessionId: SessionId
        get() = boundSessionId ?: _state.value.sessionId

    init {
        resumeReconnectPlan?.let { plan ->
            require(
                expectedPeerFingerprintHex ==
                    plan.expectedPeerFingerprintHex
            ) {
                "Resume reconnect requires the exact expected enrolled peer fingerprint"
            }
            require(
                when (plan) {
                    is ResumeReconnectPlan.Sender ->
                        role == DeviceRole.Sender
                    is ResumeReconnectPlan.Receiver ->
                        role == DeviceRole.Receiver
                }
            ) {
                "Resume reconnect plan role does not match coordinator role"
            }
        }

        if (role == DeviceRole.Sender) {
            requireNotNull(sessionId) { "Sender must specify an explicit non-null sessionId" }
            if (senderBatch != null) {
                val missing = senderBatch.items.filterNot { sourceMap.containsKey(it.id) }
                require(missing.isEmpty()) {
                    "sourceMap is missing handles for items: ${missing.map { it.name }}"
                }
            }
        }
    }

    private val mutex = Mutex()
    private val _state = MutableStateFlow(
        SessionState(
            sessionId = sessionId ?: SessionId(UUID.randomUUID().toString()),
            role = role
        )
    )
    val state: StateFlow<SessionState> = _state.asStateFlow()

    @Volatile
    var authenticatedPeerFingerprintHex: String? = null
        private set

    @Volatile
    private var remoteDisplayName: String = "Glide Device"

    private val trustedSessionHandshake: TrustedSessionHandshake? by lazy {
        persistentTrustManager?.let { manager ->
            TrustedSessionHandshake(
                role = role,
                sessionId = { this@TransferCoordinator.sessionId },
                trustManager = manager,
                expectedPeerFingerprintHex =
                    expectedPeerFingerprintHex,
                channelContext = {
                    (transport as?
                        AuthenticatedChannelContextProvider)
                        ?.authenticatedChannelContext(
                            peerId
                        )
                },
                negotiatedCapabilities = {
                    _state.value
                        .negotiated
                        ?.capabilities
                        ?: emptySet()
                },
                remoteDisplayName = {
                    remoteDisplayName
                },
                onVerifiedPeerIdentity =
                    onVerifiedPeerIdentity
            )
        }
    }

    private var identityTimeoutJob: Job? = null
    private var resumeTimeoutJob: Job? = null
    private var pendingResumeRequest:
        Envelope? = null
    private var pendingReceiverResumeJournal:
        ResumeRequestAuthority
            .ReceiverJournal? = null
    private var pendingSenderResumeStreamStart:
        ResumeStreamStartDto? = null
    private var pendingReceiverResumeStreamStart:
        ResumeStreamStartDto? = null
    private var pendingResumeStreamBulkRef:
        BulkRef? = null

    private val _resumeReconnectState =
        MutableStateFlow<
            ResumeReconnectState
        >(ResumeReconnectState.Idle)
    val resumeReconnectState:
        StateFlow<ResumeReconnectState> =
        _resumeReconnectState
            .asStateFlow()

    private val stagingHandles: MutableMap<ItemId, StagingHandle> = Collections.synchronizedMap(mutableMapOf())
    private var currentStagingHandle: StagingHandle? = null

    private val _committedFiles: MutableList<CommittedFileHandle> = Collections.synchronizedList(mutableListOf())
    val committedFiles: List<CommittedFileHandle> get() = _committedFiles.toList()
    private val _committedItemFiles = ConcurrentHashMap<ItemId, CommittedFileHandle>()
    val committedItemFiles: Map<ItemId, CommittedFileHandle> get() = _committedItemFiles.toMap()
    var lastCommittedFileHandle: CommittedFileHandle? = null
        private set

    private var sessionHistoryRecorded = false

    private fun resolvedPeerLabel(): String {
        val negotiated = remoteDisplayName.trim()
        if (negotiated.isNotEmpty() && !negotiated.equals("Glide Device", ignoreCase = true)) {
            return negotiated
        }
        val explicit = peerDisplayName?.trim()
        if (!explicit.isNullOrEmpty() && !explicit.equals("Glide Device", ignoreCase = true)) {
            return explicit
        }
        if (negotiated.isNotEmpty() && peerId.value.startsWith("lan-")) {
            return negotiated
        }
        return peerId.value
    }

    private suspend fun recordInitialHistory(batch: TransferBatch) {
        val shouldRecord = mutex.withLock {
            if (sessionHistoryRecorded) {
                false
            } else {
                sessionHistoryRecorded = true
                true
            }
        }
        if (!shouldRecord) return
        val store = historyStore ?: return
        store.recordSession(
            SessionRecord(
                sessionId = sessionId,
                batchId = batch.id,
                role = role,
                peerLabel = resolvedPeerLabel(),
                startedAtMs = clock()
            )
        )
        batch.items.forEachIndexed { index, item ->
            store.recordItem(
                ItemRecord(
                    itemId = item.id,
                    sessionId = sessionId,
                    ordinal = index,
                    displayName = item.name,
                    mimeType = item.mimeType,
                    offeredBytes = item.sizeBytes,
                    relativePath = item.relativePath
                )
            )
        }
    }

    private suspend fun ensureSessionRecorded(outcome: String, failureCode: String? = null) {
        val shouldRecord = mutex.withLock {
            if (sessionHistoryRecorded) {
                false
            } else {
                sessionHistoryRecorded = true
                true
            }
        }
        if (!shouldRecord) return
        val store = historyStore ?: return
        val batch = _state.value.batch ?: senderBatch
        val batchId = batch?.id ?: BatchId(sessionId.value)
        store.recordSession(
            SessionRecord(
                sessionId = sessionId,
                batchId = batchId,
                role = role,
                peerLabel = resolvedPeerLabel(),
                startedAtMs = clock(),
                endedAtMs = clock(),
                outcome = outcome,
                failureCode = failureCode
            )
        )
    }

    private val activeJobs: MutableList<Job> = Collections.synchronizedList(mutableListOf<Job>())
    private val terminalCleanupLock = Any()
    private var terminalCleanupBarrier: CompletableDeferred<Unit>? = null
    @Volatile
    private var resumeBatchFinalizing: Boolean = false

    private fun launchTracked(
        context: kotlin.coroutines.CoroutineContext = kotlin.coroutines.EmptyCoroutineContext,
        block: suspend CoroutineScope.() -> Unit
    ): Job {
        val job = scope.launch(context, block = block)
        activeJobs += job
        job.invokeOnCompletion { activeJobs.remove(job) }
        return job
    }

    /**
     * Starts background observation of transport events (control, bulk, stream, connection)
     * and initiates protocol negotiation if this device is the Sender.
     */
    fun start() {
        launchTracked { observeControlMessages() }
        launchTracked { observeBulkProgress() }
        launchTracked { observeConnectionEvents() }
        launchTracked { observeSenderReceiptWatchdog() }
        if (resumeBatch != null) {
            launchTracked {
                _resumeReconnectState.collect { resume ->
                    val code = when (resume) {
                        is ResumeReconnectState.Failed -> resume.code
                        is ResumeReconnectState.Rejected -> resume.code
                        else -> return@collect
                    }
                    if (!_state.value.isTerminal) {
                        val failure = if (code == ResumeRejectCodes.FILE_CHANGED)
                            TransferFailure.SourceUnavailable("The original file changed or is unavailable")
                        else TransferFailure.TransferInterrupted("The approved transfer could not be resumed")
                        dispatch(ReducerEvent.TransportFailure(failure, clock()))
                    }
                }
            }
        }

        if (role == DeviceRole.Receiver) {
            launchTracked { observeIncomingStreams() }
        }

        if (role == DeviceRole.Sender) {
            launchTracked {
                dispatch(
                    ReducerEvent.StartNegotiation(
                        ephemeralPeerId = UUID.randomUUID().toString(),
                        displayName = localDisplayName,
                        timestampMs = clock(),
                        optionalCapabilities =
                            localOptionalCapabilities()
                    )
                )
            }
        }
    }

    /**
     * Receiver consent acceptance: verifies batch space reservation before dispatching positive offer decision (LAN-022).
     */
     fun acceptOffer() {
        launchTracked {
            if (resumeBatch != null) {
                respondToResumeConsent(true)
                return@launchTracked
            }
            var manifestDigest: dev.glide.core.domain.Sha256Digest? = null
            val batch =
                _state.value.batch
            if (batch != null) {
                val hasSpace =
                    withContext(
                        ioDispatcher
                    ) {
                        receiveStore
                            .hasAvailableSpace(
                                batch.totalBytes
                            )
                    }
                if (!hasSpace) {
                    dispatch(
                        ReducerEvent
                            .SubmitOfferDecision(
                                accepted = false,
                                rejectionCode =
                                    "INSUFFICIENT_STORAGE",
                                timestampMs =
                                    clock()
                            )
                    )
                    return@launchTracked
                }

                if (isTrueResumeNegotiated()) {
                    val persist =
                        persistReceiverResumeAuthority
                    if (persist == null ||
                        recordReceiverResumeChunk ==
                            null
                    ) {
                        dispatch(
                            ReducerEvent.TransportFailure(
                                TransferFailure
                                    .UnsupportedProtocol(
                                        "resume-v1 was negotiated without receiver journal authority"
                                    ),
                                clock()
                            )
                        )
                        return@launchTracked
                    }

                    val peerFingerprint =
                        authenticatedPeerFingerprintHex
                    if (peerFingerprint == null) {
                        dispatch(
                            ReducerEvent.TransportFailure(
                                TransferFailure
                                    .AuthenticationMismatch(
                                        "resume-v1 requires a mutually authenticated persistent peer"
                                    ),
                                clock()
                            )
                        )
                        return@launchTracked
                    }

                    try {
                        for (item in
                            batch.items
                        ) {
                            if (itemHasResumeMetadata(
                                    item
                                )
                            ) {
                                persist(
                                    sessionId,
                                    item,
                                    peerFingerprint
                                )
                            }
                        }
                        manifestDigest = saveAcceptedResumeBatch(batch)
                    } catch (error: Exception) {
                        if (error is kotlinx.coroutines.CancellationException) throw error
                        dispatch(
                            ReducerEvent.TransportFailure(
                                TransferFailure
                                    .WriteFailure(
                                        "Failed to initialize durable resume journal: " +
                                            (
                                                error.message
                                                    ?: error
                                                        .javaClass
                                                        .simpleName
                                                )
                                    ),
                                clock()
                            )
                        )
                        return@launchTracked
                    }
                }
            }

            dispatch(
                ReducerEvent.SubmitOfferDecision(
                    accepted = true,
                    timestampMs = clock(),
                    resumeManifestDigest = manifestDigest
                )
            )
        }
    }

    /**
     * Receiver consent rejection: dispatches rejection offer decision.
     */
    fun rejectOffer(reason: String = "USER_REJECTED") {
        launchTracked {
            if (resumeBatch != null) {
                respondToResumeConsent(false)
                return@launchTracked
            }
            dispatch(
                ReducerEvent.SubmitOfferDecision(
                    accepted = false,
                    rejectionCode = reason,
                    timestampMs = clock()
                )
            )
        }
    }

    /**
     * User cancellation: terminates ongoing transfer and cleans up unverified artifacts.
     */
    fun cancel(reason: String = "USER_CANCELLED") {
        launchTracked {
            dispatch(
                ReducerEvent.RequestCancel(
                    code = reason,
                    timestampMs = clock()
                )
            )
        }
    }

    /**
     * Requests user cancellation and suspends until all terminal storage/transport effects finish.
     * Used by service lifecycle teardown so the foreground owner is not destroyed before cleanup.
     */
    suspend fun cancelAndAwaitCleanup(reason: String = "USER_CANCELLED") {
        if (!_state.value.isTerminal) {
            dispatch(
                ReducerEvent.RequestCancel(
                    code = reason,
                    timestampMs = clock()
                )
            )
        }
        awaitTerminalCleanup()
        resumeBatch?.let { purgeAcceptedResumeBatch?.invoke(it.manifest.sessionId) }
    }

    /**
     * Converts service/process-local ownership loss into an Interrupted terminal outcome and waits
     * for best-effort partial-file and transport cleanup. Sudden process death may prevent this from
     * finishing; startup reconciliation remains the durable recovery authority in that case.
     */
    suspend fun interruptAndAwaitCleanup(reason: String = "SERVICE_STOPPED") {
        if (!_state.value.isTerminal) {
            dispatch(
                ReducerEvent.TransportFailure(
                    TransferFailure.TransferInterrupted(reason),
                    clock()
                )
            )
        }
        awaitTerminalCleanup()
    }

    suspend fun awaitTerminalCleanup() {
        val barrier = synchronized(terminalCleanupLock) { terminalCleanupBarrier }
        barrier?.await()
    }

    private data class PreparedSource(
        val itemId: ItemId,
        val stream: HashingInputStream
    )

    private val preparedSources = mutableMapOf<BulkRef, PreparedSource>()
    private val preparedSourcesLock = Any()

    private class ActiveSenderPack(
        val packId: String,
        val unit: TransferExecutionUnit.CoalescedPack,
        val bulkRef: BulkRef,
        val pipe: BoundedBytePipe,
        val hashingStream: HashingInputStream,
        val writeResultDeferred: CompletableDeferred<PackWriteResult> = CompletableDeferred(),
        @Volatile var writerJob: Job? = null,
        @Volatile var sendJob: Job? = null,
        @Volatile var transportSuccess: Boolean = false,
        @Volatile var streamEof: Boolean = false,
        @Volatile var packEndSent: Boolean = false,
        @Volatile var writeResult: PackWriteResult? = null
    )

    private class ActiveReceiverPack(
        val packId: String,
        val bulkRef: BulkRef,
        val startItemIndex: Int,
        val items: List<TransferItem>,
        val packedStreamBytes: Long,
        val packEndDeferred: CompletableDeferred<PackEndBody> = CompletableDeferred(),
        @Volatile var job: Job? = null,
        val pendingStagings: MutableMap<ItemId, StagingHandle> =
            Collections.synchronizedMap(mutableMapOf())
    )

    private data class PendingPackCommit(
        val itemIndex: Int,
        val item: TransferItem,
        val actualBytes: Long,
        val digest: Sha256Digest,
        val staging: StagingHandle
    )

    @Volatile
    private var senderUnits: List<TransferExecutionUnit> = emptyList()
    @Volatile
    private var senderUnitIndex: Int = 0
    @Volatile
    private var activeSenderPack: ActiveSenderPack? = null
    @Volatile
    private var activeReceiverPack: ActiveReceiverPack? = null
    private val packStateLock = Any()
    private val packLockstepSingleItem = java.util.concurrent.atomic.AtomicBoolean(false)

    private suspend fun prepareSourceItem(item: dev.glide.core.domain.TransferItem): BulkRef? {
        val handle = sourceMap[item.id] ?: return null
        return withContext(ioDispatcher) {
            try {
                val rawStream = sourceAccess.openSource(handle)
                val hashingStream = HashingInputStream(rawStream, expectedBytes = item.sizeBytes)
                val bulkRef = transport.prepareStream { hashingStream }
                if (bulkRef != null) {
                    synchronized(preparedSourcesLock) {
                        preparedSources[bulkRef] = PreparedSource(item.id, hashingStream)
                    }
                } else {
                    try { hashingStream.close() } catch (_: Exception) {}
                }
                bulkRef
            } catch (e: Exception) {
                null
            }
        }
    }

    private fun closePreparedSources() {
        val toClose = synchronized(preparedSourcesLock) {
            val list = preparedSources.values.map { it.stream }
            preparedSources.clear()
            list
        }
        toClose.forEach { s ->
            try { s.close() } catch (_: Exception) {}
        }
        val senderPack: ActiveSenderPack?
        val receiverPack: ActiveReceiverPack?
        synchronized(packStateLock) {
            senderPack = activeSenderPack
            activeSenderPack = null
            receiverPack = activeReceiverPack
            activeReceiverPack = null
        }
        senderPack?.let { pack ->
            pack.writerJob?.cancel()
            pack.sendJob?.cancel()
            pack.pipe.closeReader()
            pack.pipe.closeWriter(null)
            try { pack.hashingStream.close() } catch (_: Exception) {}
        }
        receiverPack?.let { pack ->
            pack.job?.cancel()
            pack.packEndDeferred.cancel()
        }
    }

    /**
     * Cleanly stops all background jobs and releases coordinator resources.
     */
    fun stop() {
        identityTimeoutJob?.cancel()
        identityTimeoutJob = null
        resumeTimeoutJob?.cancel()
        resumeTimeoutJob = null
        val jobsToCancel = synchronized(activeJobs) {
            activeJobs.toList().also { activeJobs.clear() }
        }
        jobsToCancel.forEach { it.cancel() }
        closePreparedSources()
    }

    suspend fun dispatch(event: ReducerEvent) {
        val effectsToRun: List<ReducerEffect>
        var terminalBarrierForThisDispatch: CompletableDeferred<Unit>? = null
        mutex.withLock {
            val current = _state.value
            val result = TransferReducer.reduce(current, event)
            if (!current.isTerminal && result.state.isTerminal) {
                terminalBarrierForThisDispatch = CompletableDeferred()
                synchronized(terminalCleanupLock) {
                    terminalCleanupBarrier = terminalBarrierForThisDispatch
                }
            }
            _state.value = result.state
            effectsToRun = result.effects
        }

        try {
            executeEffects(effectsToRun)

            if (_state.value.isTerminal) {
                closePreparedSources()
            }
        } finally {
            terminalBarrierForThisDispatch?.complete(Unit)
        }

        maybeSubmitSenderOffer()
    }

    private fun localOptionalCapabilities(): List<String> {
        val optional =
            (
                trustedSessionHandshake
                    ?.localOptionalCapabilities()
                    ?: NegotiationConstants
                        .OPTIONAL_CAPABILITIES
                        .toList()
                ).toMutableSet()

        val resumeRuntimeAvailable =
            when (
                val plan =
                    resumeReconnectPlan
            ) {
                is ResumeReconnectPlan.Sender ->
                    role ==
                        DeviceRole.Sender &&
                        loadSenderResumeAuthority !=
                            null
                is ResumeReconnectPlan.Receiver ->
                    role ==
                        DeviceRole.Receiver &&
                        loadReceiverResumeAuthority !=
                            null &&
                        recordReceiverResumeChunk !=
                            null &&
                        finalizeReceiverResumeItem !=
                            null
                null ->
                    when (role) {
                        DeviceRole.Sender ->
                            resumeSourcePreflight !=
                                null &&
                                persistSenderResumeAuthority !=
                                null
                        DeviceRole.Receiver ->
                            persistReceiverResumeAuthority !=
                                null &&
                                recordReceiverResumeChunk !=
                                null
                    }
            }

        if (enableTrueResumeCapability &&
            resumeRuntimeAvailable &&
            NegotiationConstants
                .CAPABILITY_PERSISTENT_IDENTITY_V1 in
                optional
        ) {
            optional +=
                NegotiationConstants
                    .CAPABILITY_TRUE_RESUME_V1
        }

        if (!enablePackStreaming) {
            optional -= NegotiationConstants.CAPABILITY_PACK_V1
        }

        return optional.sorted()
    }

    private fun isPackV1Negotiated(): Boolean =
        enablePackStreaming &&
            NegotiationConstants.CAPABILITY_PACK_V1 in
            (_state.value.negotiated?.capabilities ?: emptySet())

    private fun isTrueResumeNegotiated(): Boolean =
        NegotiationConstants
            .CAPABILITY_TRUE_RESUME_V1 in
            (
                _state.value.negotiated
                    ?.capabilities
                    ?: emptySet()
                )

    private fun itemHasResumeMetadata(
        item:
            dev.glide.core.domain.TransferItem
    ): Boolean =
        item.resumeChunkSize != null &&
            item.resumeChunkRootHashHex !=
                null

    private fun identityReadyForOffers(): Boolean {
        if (expectedPeerFingerprintHex != null &&
            trustedSessionHandshake == null
        ) {
            return false
        }

        return trustedSessionHandshake
            ?.isReadyForOffers()
            ?: true
    }

    private suspend fun maybeSubmitSenderOffer() {
        if (resumeReconnectPlan != null || resumeBatch != null) {
            return
        }
        val batch =
            senderBatch ?: return
        if (_state.value.role !=
                DeviceRole.Sender ||
            _state.value.phase !=
                SessionPhase.Offering ||
            _state.value.batch != null ||
            !identityReadyForOffers()
        ) {
            return
        }

        val negotiatedCapabilities =
            _state.value.negotiated
                ?.capabilities
                ?: emptySet()
        val offerBatch =
            if (NegotiationConstants
                    .CAPABILITY_TRUE_RESUME_V1 in
                negotiatedCapabilities
            ) {
                try {
                    prepareResumeCapableSenderBatch(
                        batch
                    )
                } catch (error: Exception) {
                    dispatch(
                        ReducerEvent.TransportFailure(
                            TransferFailure
                                .SourceUnavailable(
                                    "Resume source preflight failed: " +
                                        (
                                            error.message
                                                ?: error
                                                    .javaClass
                                                    .simpleName
                                            )
                                ),
                            clock()
                        )
                    )
                    return
                }
            } else {
                batch
            }

        recordInitialHistory(
            offerBatch
        )
        dispatch(
            ReducerEvent.SubmitOffer(
                offerBatch,
                clock()
            )
        )
    }

    private suspend fun prepareResumeCapableSenderBatch(
        batch: TransferBatch
    ): TransferBatch {
        if (!enableTrueResumeCapability) {
            throw IllegalStateException(
                "resume-v1 was negotiated while the local runtime gate is disabled"
            )
        }

        val preflight =
            resumeSourcePreflight
                ?: throw IllegalStateException(
                    "resume-v1 source preflight authority is unavailable"
                )
        val persist =
            persistSenderResumeAuthority
                ?: throw IllegalStateException(
                    "resume-v1 durable sender journal authority is unavailable"
                )
        val peerFingerprint =
            authenticatedPeerFingerprintHex
                ?: throw IllegalStateException(
                    "resume-v1 requires a mutually authenticated persistent peer"
                )

        val enriched =
            mutableListOf<
                dev.glide.core.domain.TransferItem
            >()

        for (item in batch.items) {
            val handle =
                sourceMap[item.id]
                    ?: throw IllegalStateException(
                        "Source handle missing for resumable item ${item.id.value}"
                    )
            if (item.sizeBytes == 0L) {
                check(sourceAccess.validateSource(handle).sizeBytes == 0L) {
                    "Empty source changed before resumable offer"
                }
                val digest = java.security.MessageDigest.getInstance("SHA-256").digest()
                enriched += item.copy(digest = dev.glide.core.domain.Sha256Digest.fromByteArray(digest))
                continue
            }
            val snapshot =
                preflight(handle)
            if (snapshot.totalBytes !=
                item.sizeBytes
            ) {
                throw IllegalStateException(
                    "Source size changed before resumable offer for ${item.name}"
                )
            }

            val resumableItem =
                item.copy(
                    digest = dev.glide.core.domain.Sha256Digest(snapshot.wholeFileSha256Hex),
                    resumeChunkSize =
                        snapshot.chunkSize,
                    resumeChunkRootHashHex =
                        snapshot
                            .chunkRootHashHex
                )

            persist(
                sessionId,
                resumableItem,
                handle,
                peerFingerprint,
                snapshot
            )
            enriched +=
                resumableItem
        }

        return batch.copy(
            items = enriched
        )
    }

    private suspend fun saveAcceptedResumeBatch(
        batch: TransferBatch,
        expectedDigest: dev.glide.core.domain.Sha256Digest? = null
    ): dev.glide.core.domain.Sha256Digest? {
        if (!isTrueResumeNegotiated()) return null
        val manager = checkNotNull(persistentTrustManager)
        val peerFingerprint = checkNotNull(authenticatedPeerFingerprintHex)
        if (manager.trustedPeerByFingerprint(peerFingerprint) == null) {
            throw TrustedSessionAuthenticationException("Resume peer is no longer trusted")
        }
        val local = dev.glide.core.domain.Sha256Digest(manager.localFingerprintHex())
        val peer = dev.glide.core.domain.Sha256Digest(peerFingerprint)
        val sender = if (role == DeviceRole.Sender) local else peer
        val receiver = if (role == DeviceRole.Receiver) local else peer
        val manifest = ResumeBatchManifest.fromAcceptedOffer(sessionId, sender, receiver, batch)
        val digest = manifest?.digest()
        if (expectedDigest != null && digest != expectedDigest) {
            throw TrustedSessionAuthenticationException("Accepted resume manifest differs from the authenticated offer")
        }
        val persist = persistAcceptedResumeBatch ?: return null
        if (manifest != null) {
            persist(manifest, role)
            originalResumableSessionId = manifest.sessionId.value
        }
        return digest
    }

    private fun scheduleIdentityTimeoutIfNeeded() {
        val negotiated =
            _state.value.negotiated
                ?.capabilities
                ?: emptySet()
        if (NegotiationConstants
                .CAPABILITY_PERSISTENT_IDENTITY_V1 !in
            negotiated
        ) {
            return
        }

        identityTimeoutJob?.cancel()
        identityTimeoutJob =
            scope.launch {
                kotlinx.coroutines.delay(
                    30_000L
                )
                val handshake =
                    trustedSessionHandshake
                if (!_state.value.isTerminal &&
                    handshake != null &&
                    !handshake.isComplete
                ) {
                    dispatch(
                        ReducerEvent.TransportFailure(
                            TransferFailure.AuthenticationMismatch(
                                "Persistent identity authentication timed out."
                            ),
                            clock()
                        )
                    )
                }
            }
    }

    private fun cancelIdentityTimeoutIfComplete() {
        val handshake =
            trustedSessionHandshake
        if (handshake?.isComplete == true) {
            authenticatedPeerFingerprintHex =
                handshake
                    .authenticatedPeerFingerprintHex
            identityTimeoutJob?.cancel()
            identityTimeoutJob = null
        }
    }

    private fun requireIdentityReadyForOffer() {
        if (!identityReadyForOffers()) {
            throw TrustedSessionAuthenticationException(
                "File offer arrived before persistent identity authentication completed."
            )
        }
    }

    private suspend fun sendHandshakeControl(
        type: String,
        body: JsonObject
    ): Envelope = sendSessionControl(type, body, null)

    private suspend fun sendSessionControl(
        type: String,
        body: JsonObject,
        extensions: JsonObject?,
        onPrepared: (Envelope) -> Unit = {}
    ): Envelope {
        val envelope =
            mutex.withLock {
                val current =
                    _state.value
                val next =
                    Envelope(
                        v =
                            ProtocolCodec
                                .PROTOCOL_MAJOR_VERSION,
                        type = type,
                        sessionId =
                            current.sessionId,
                        messageId =
                            MessageId(
                                UUID.randomUUID()
                                    .toString()
                            ),
                        seq =
                            current.nextOutboundSeq,
                        body = body,
                        extensions = extensions
                    )

                _state.value =
                    current.copy(
                        nextOutboundSeq =
                            current.nextOutboundSeq + 1,
                        lastActivityMonotonicMs =
                            clock()
                    )
                next
            }

        onPrepared(envelope)
        try {
            transport.sendControl(
                peerId,
                ProtocolCodec.encode(
                    envelope
                )
            )
        } catch (error: Exception) {
            throw TrustedSessionAuthenticationException(
                "Failed to send persistent identity control message: " +
                    (error.message
                        ?: error::class.java.simpleName),
                error
            )
        }

        return envelope
    }

    private suspend fun beginTrustedSessionAfterNegotiation() {
        val handshake =
            trustedSessionHandshake

        if (handshake == null) {
            if (expectedPeerFingerprintHex != null) {
                throw TrustedSessionAuthenticationException(
                    "A trusted peer was required but no authenticated identity authority is available."
                )
            }
            return
        }

        handshake.onNegotiated(
            ::sendHandshakeControl
        )
        scheduleIdentityTimeoutIfNeeded()
        cancelIdentityTimeoutIfComplete()
    }

    private suspend fun handleIdentityChallenge(
        envelope: Envelope
    ) {
        val handshake =
            trustedSessionHandshake
                ?: throw TrustedSessionAuthenticationException(
                    "identity-v1 was received without a local persistent identity authority."
                )

        val challenge =
            ProtocolCodec
                .decodeBody<IdentityChallengeDto>(
                    envelope
                )

        handshake.onChallenge(
            envelope = envelope,
            challenge = challenge,
            sendControl =
                ::sendHandshakeControl
        )

        cancelIdentityTimeoutIfComplete()
        if (role == DeviceRole.Sender &&
            handshake.isComplete
        ) {
            if (resumeBatch != null) onResumeBatchAuthenticated() else maybeSubmitSenderOffer()
        }
    }

    private suspend fun handleIdentityResponse(
        envelope: Envelope
    ) {
        val handshake =
            trustedSessionHandshake
                ?: throw TrustedSessionAuthenticationException(
                    "identity-v1 was received without a local persistent identity authority."
                )

        val response =
            ProtocolCodec
                .decodeBody<IdentityResponseDto>(
                    envelope
                )

        handshake.onResponse(
            response
        )
        cancelIdentityTimeoutIfComplete()
        if (handshake.isComplete) {
            if (resumeBatch != null) onResumeBatchAuthenticated() else maybeStartReceiverResumeRequest()
        }
    }

    private suspend fun onResumeBatchAuthenticated() {
        val resume = checkNotNull(resumeBatch)
        if (resumeBatchStarted) return
        resumeBatchStarted = true
        if (!isTrueResumeNegotiated()) {
            dispatch(ReducerEvent.TransportFailure(
                TransferFailure.UnsupportedProtocol("The paired device cannot resume this batch"), clock()
            ))
            return
        }
        val manager = checkNotNull(persistentTrustManager)
        val peer = checkNotNull(authenticatedPeerFingerprintHex)
        val localExpected = if (role == DeviceRole.Sender) resume.manifest.senderFingerprint else resume.manifest.receiverFingerprint
        val peerExpected = if (role == DeviceRole.Sender) resume.manifest.receiverFingerprint else resume.manifest.senderFingerprint
        check(manager.localFingerprintHex() == localExpected.value && peer == peerExpected.value &&
            manager.trustedPeerByFingerprint(peer) != null) { "The approved batch belongs to another identity" }
        if (role == DeviceRole.Receiver) {
            resumeReceiverVerifiedCount = recoverResumeCommitReceipts?.invoke(resume.manifest, resumeReceiverVerifiedCount)
                ?: resumeReceiverVerifiedCount
            check(resumeReceiverVerifiedCount in resume.receiverVerifiedCount..resume.manifest.items.size)
        }
        val batch = resume.manifest.asTransferBatch()
        val offer = if (role == DeviceRole.Receiver && resumeReceiverVerifiedCount in 1 until batch.items.size)
            batch.copy(items = batch.items.drop(resumeReceiverVerifiedCount)) else batch
        _state.value = _state.value.copy(batch = offer, phase = SessionPhase.AwaitingConsent,
            itemStates = offer.items.associate { it.id to ItemTransferState(it) })
        if (role == DeviceRole.Receiver)
            decideResumeBatch(true)
    }

    private suspend fun decideResumeBatch(approved: Boolean) {
        val resume = checkNotNull(resumeBatch)
        mutex.withLock {
            if (role != DeviceRole.Receiver || !resumeBatchStarted || _state.value.phase != SessionPhase.AwaitingConsent) return
            _state.value = _state.value.copy(phase = SessionPhase.PreparingItem)
        }
        val peer = checkNotNull(authenticatedPeerFingerprintHex)
        val manager = checkNotNull(persistentTrustManager)
        check(manager.trustedPeerByFingerprint(peer) != null) { "The paired device was revoked" }
        val remaining = resume.manifest.items.drop(resumeReceiverVerifiedCount).sumOf { it.sizeBytes }
        val hasSpace = !approved || remaining == 0L || receiveStore.hasAvailableSpace(remaining)
        val accepted = approved && hasSpace
        val options = if (accepted) buildJsonObject {
            put("resumeManifestDigest", resume.manifest.digest().value)
            put("resumeVerifiedCount", resumeReceiverVerifiedCount)
        } else null
        val rejection = if (accepted) null else if (hasSpace) "USER_REJECTED" else "INSUFFICIENT_STORAGE"
        if (_state.value.isTerminal) return
        if (accepted) setResumePosition(resumeReceiverVerifiedCount)
        sendSessionControl(MessageTypes.OFFER_DECISION, ProtocolCodec.encodeBody(
            OfferDecisionBody(resume.manifest.batchId, accepted, rejection)), options)
        if (accepted) startCurrentResumeItem()
        else dispatch(ReducerEvent.TransportFailure(TransferFailure.UserRejected(rejection!!), clock()))
    }

    private suspend fun respondToResumeConsent(approved: Boolean) {
        try {
            decideResumeBatch(approved)
        } catch (error: kotlinx.coroutines.CancellationException) {
            throw error
        } catch (_: Exception) {
            dispatch(ReducerEvent.TransportFailure(TransferFailure.TransferInterrupted("Could not continue the retained transfer"), clock()))
        }
    }

    private suspend fun handleResumeBatchDecision(envelope: Envelope) {
        val resume = checkNotNull(resumeBatch)
        check(role == DeviceRole.Sender && resumeBatchStarted && _state.value.phase == SessionPhase.AwaitingConsent)
        val decision = ProtocolCodec.decodeBody<OfferDecisionBody>(envelope)
        check(decision.batchId == resume.manifest.batchId) { "Resume consent is for a different batch" }
        if (!decision.accepted) {
            dispatch(ReducerEvent.TransportFailure(TransferFailure.UserRejected(decision.code ?: "USER_REJECTED"), clock()))
            return
        }
        check(ResumeOfferMetadata.decodeAcceptance(envelope.extensions) == resume.manifest.digest())
        val count = (envelope.extensions?.get("resumeVerifiedCount") as? JsonPrimitive)
            ?.takeIf { !it.isString }?.content?.toIntOrNull()
        check(count in 0..resume.manifest.items.size) { "Invalid verified prefix in resume consent" }
        setResumePosition(checkNotNull(count))
        startCurrentResumeItem()
    }

    private fun isResumableBatchActive(): Boolean =
        originalResumableSessionId != null && !_state.value.isTerminal

    private fun Throwable.isOutOfSpaceError(): Boolean {
        var cur: Throwable? = this
        while (cur != null) {
            val msg = cur.message
            if (msg != null && (msg.contains("ENOSPC", ignoreCase = true) ||
                    msg.contains("No space left on device", ignoreCase = true))
            ) {
                return true
            }
            cur = cur.cause
        }
        return false
    }

    private suspend fun setResumePosition(index: Int) {
        val resume = checkNotNull(resumeBatch)
        val peer = checkNotNull(authenticatedPeerFingerprintHex)
        resumeBatchIndex = index
        val item = resume.manifest.items.getOrNull(index)
        resumeReconnectPlan = item?.let {
            if (role == DeviceRole.Sender) ResumeReconnectPlan.Sender(resume.manifest.sessionId, it.id, peer)
            else ResumeReconnectPlan.Receiver(resume.manifest.sessionId, it.id, peer)
        }
        pendingResumeRequest = null
        pendingReceiverResumeJournal = null
        emptyResumeRequestId = null
        approvedResumeSourceHashes = emptyList()
        lastResumeProgressNanos = 0L
        _resumeReconnectState.value = ResumeReconnectState.Idle
        val batch = resume.manifest.asTransferBatch()
        mutex.withLock {
            if (_state.value.isTerminal) return
            _state.value = _state.value.copy(
                batch = batch,
                phase = if (item == null) SessionPhase.AwaitingReceipt else SessionPhase.TransferringItem,
                currentItemIndex = index.coerceAtMost(batch.items.lastIndex),
                itemStates = batch.items.mapIndexed { position, offered ->
                    offered.id to ItemTransferState(
                        offered,
                        phase = if (position < index) ItemPhase.Verified else ItemPhase.Queued,
                        transferredBytes = if (position < index) offered.sizeBytes else 0,
                        actualDigest = if (position < index) offered.digest else null
                    )
                }.toMap()
            )
        }
    }

    private fun ResumeBatchManifest.asTransferBatch(): TransferBatch = TransferBatch(batchId, items.map {
        TransferItem(it.id, it.name, dev.glide.core.resume.resumeMimeTypeForName(it.name), it.sizeBytes,
            digest = it.digest, relativePath = it.relativePath)
    })

    private suspend fun startCurrentResumeItem() {
        val resume = checkNotNull(resumeBatch)
        if (_state.value.isTerminal) return
        if (resumeBatchIndex == resume.manifest.items.size) {
            if (role == DeviceRole.Sender)
                sendHandshakeControl(MessageTypes.BATCH_END, ProtocolCodec.encodeBody(BatchEndBody(resume.manifest.batchId)))
        } else if (role == DeviceRole.Receiver) {
            maybeStartReceiverResumeRequest()
            val failure = _resumeReconnectState.value as? ResumeReconnectState.Rejected
            if (failure != null)
                dispatch(ReducerEvent.TransportFailure(TransferFailure.TransferInterrupted("The retained file cannot be resumed"), clock()))
        }
    }

    private suspend fun advanceResumeBatchItem(startReceiver: Boolean = true) {
        val resume = checkNotNull(resumeBatch)
        val item = resume.manifest.items[resumeBatchIndex]
        historyStore?.updateItemOutcome(item.id, "Verified", item.sizeBytes, item.digest)
        setResumePosition(resumeBatchIndex + 1)
        if (role == DeviceRole.Sender || startReceiver) startCurrentResumeItem()
    }

    private suspend fun reportResumedBytes(itemId: ItemId, bytes: Long, force: Boolean = false) {
        if (resumeBatch == null) return
        val time = System.nanoTime()
        mutex.withLock {
            val current = _state.value
            if (current.isTerminal || current.currentItemState?.item?.id != itemId ||
                (!force && time - lastResumeProgressNanos < 200_000_000L)) return
            val item = current.itemStates.getValue(itemId)
            if (bytes !in item.transferredBytes..item.item.sizeBytes) return
            lastResumeProgressNanos = time
            _state.value = current.copy(itemStates = current.itemStates +
                (itemId to item.copy(transferredBytes = bytes, phase = ItemPhase.Streaming)))
        }
    }

    private suspend fun finishResumeBatch(envelope: Envelope, sender: Boolean) {
        val manifest = checkNotNull(resumeBatch).manifest
        val total = manifest.items.sumOf { it.sizeBytes }
        check((role == DeviceRole.Sender) == sender && resumeBatchIndex == manifest.items.size &&
            _state.value.phase == SessionPhase.AwaitingReceipt)
        if (sender) {
            val result = ProtocolCodec.decodeBody<BatchResultBody>(envelope)
            check(result.batchId == manifest.batchId && result.status == "completed" &&
                result.verifiedCount == manifest.items.size && result.totalVerifiedBytes.toLong() == total)
        } else {
            check(ProtocolCodec.decodeBody<BatchEndBody>(envelope).batchId == manifest.batchId)
        }
        resumeBatchFinalizing = true
        try {
            purgeAcceptedResumeBatch?.invoke(manifest.sessionId)
        } catch (error: kotlinx.coroutines.CancellationException) {
            throw error
        } catch (_: Exception) {
        }
        try {
            if (sessionHistoryRecorded) {
                historyStore?.updateSessionOutcome(sessionId, SessionPhase.Completed.name, clock(), null)
            }
            if (manifest.sessionId != sessionId || !sessionHistoryRecorded) {
                historyStore?.updateSessionOutcome(manifest.sessionId, SessionPhase.Completed.name, clock(), null)
            }
        } catch (error: kotlinx.coroutines.CancellationException) {
            throw error
        } catch (_: Exception) {
            // History persistence must not fail a verified resumed batch completion.
        }
        var terminalBarrier: CompletableDeferred<Unit>? = null
        var batchResultEnvelope: Envelope? = null
        var transitionedToTerminal = false
        mutex.withLock {
            val current = _state.value
            if (!current.isTerminal) {
                transitionedToTerminal = true
                terminalBarrier = CompletableDeferred<Unit>().also { barrier ->
                    synchronized(terminalCleanupLock) {
                        terminalCleanupBarrier = barrier
                    }
                }
                if (!sender) {
                    val resultEnvelope = Envelope(
                        v = ProtocolCodec.PROTOCOL_MAJOR_VERSION,
                        type = MessageTypes.BATCH_RESULT,
                        sessionId = current.sessionId,
                        messageId = MessageId(UUID.randomUUID().toString()),
                        seq = current.nextOutboundSeq,
                        body = ProtocolCodec.encodeBody(
                            BatchResultBody(manifest.batchId, "completed", manifest.items.size, total.toString())
                        ),
                        extensions = null
                    )
                    batchResultEnvelope = resultEnvelope
                    _state.value = current.copy(
                        phase = SessionPhase.Completed,
                        nextOutboundSeq = current.nextOutboundSeq + 1,
                        lastActivityMonotonicMs = clock()
                    )
                } else {
                    _state.value = current.copy(
                        phase = SessionPhase.Completed,
                        lastActivityMonotonicMs = clock()
                    )
                }
            }
        }
        if (!transitionedToTerminal) return
        try {
            if (!sender) {
                try {
                    transport.sendControl(peerId, ProtocolCodec.encode(checkNotNull(batchResultEnvelope)))
                } catch (error: kotlinx.coroutines.CancellationException) {
                    throw error
                } catch (_: Exception) {
                    // Local items are already verified and committed; peer socket may already be closing.
                }
            }
            closePreparedSources()
            kotlinx.coroutines.delay(100)
            try {
                transport.disconnect(peerId)
            } catch (error: kotlinx.coroutines.CancellationException) {
                throw error
            } catch (_: Exception) {
            }
        } finally {
            terminalBarrier?.complete(Unit)
        }
    }

    private suspend fun sendEmptyResumeRequest() {
        val manifest = checkNotNull(resumeBatch).manifest
        val item = manifest.items[resumeBatchIndex]
        val request = ResumeRequestAuthority.createRequest(sessionId, checkNotNull(activeResumeChannelContext()),
            checkNotNull(_state.value.negotiated).capabilities, checkNotNull(persistentTrustManager),
            checkNotNull(authenticatedPeerFingerprintHex), ResumeRequestAuthority.ReceiverJournal(
                manifest.sessionId, item.id, 0, 0, 1, 0, "0".repeat(64)))
        sendSessionControl(MessageTypes.RESUME_REQUEST, ProtocolCodec.encodeBody(request), null) {
            emptyResumeRequestId = it.messageId.value
        }
    }

    private suspend fun handleEmptyResumeRequest(envelope: Envelope) {
        val manifest = checkNotNull(resumeBatch).manifest
        val item = manifest.items[resumeBatchIndex]
        check(role == DeviceRole.Sender && item.sizeBytes == 0L && emptyResumeRequestId == null)
        val request = ProtocolCodec.decodeBody<ResumeRequestDto>(envelope)
        ResumeRequestAuthority.verifyRequest(sessionId, checkNotNull(activeResumeChannelContext()),
            checkNotNull(_state.value.negotiated).capabilities, checkNotNull(persistentTrustManager),
            checkNotNull(authenticatedPeerFingerprintHex), request, ResumeRequestAuthority.SenderSourceAuthority(
                manifest.sessionId, item.id, 1, 0, "0".repeat(64)))
        emptyResumeRequestId = envelope.messageId.value
        sendHandshakeControl(MessageTypes.RESUME_ACCEPT, ProtocolCodec.encodeBody(
            ResumeAcceptDto(IdentityResumeTranscript.RESUME_PROFILE, envelope.messageId.value,
                manifest.sessionId.value, item.id.value, 0, "0")))
    }

    private suspend fun completeEmptyResumeReceiver(envelope: Envelope) {
        val manifest = checkNotNull(resumeBatch).manifest
        val item = manifest.items[resumeBatchIndex]
        val accept = ProtocolCodec.decodeBody<ResumeAcceptDto>(envelope)
        check(role == DeviceRole.Receiver && item.sizeBytes == 0L &&
            accept.requestMessageId == emptyResumeRequestId && accept.originalSessionId == manifest.sessionId.value &&
            accept.itemId == item.id.value && accept.startChunkIndex == 0L && accept.startByteOffset == "0")
        check(persistentTrustManager?.trustedPeerByFingerprint(checkNotNull(authenticatedPeerFingerprintHex)) != null)
        val staging = receiveStore.prepareStaging(sessionId, item.id, 0, item.name, relativePath = item.relativePath)
        try {
            receiveStore.openStagingOutput(staging).close()
            val committed = receiveStore.commitVerified(staging, item.digest)
            _committedFiles.add(committed)
            _committedItemFiles[item.id] = committed
            lastCommittedFileHandle = committed
            recordResumeBatchCommit?.invoke(manifest.sessionId, item.id, 0, item.digest)
            advanceResumeBatchItem(startReceiver = false)
            sendHandshakeControl(MessageTypes.RESUME_RESULT, ProtocolCodec.encodeBody(
                ResumeResultDto(IdentityResumeTranscript.RESUME_PROFILE, accept.requestMessageId,
                    manifest.sessionId.value, item.id.value, "verified", "0", item.digest.value)))
            startCurrentResumeItem()
        } finally {
            receiveStore.discardStaging(staging)
        }
    }

    private suspend fun verifyEmptyResumeResult(envelope: Envelope) {
        val manifest = checkNotNull(resumeBatch).manifest
        val item = manifest.items[resumeBatchIndex]
        val result = ProtocolCodec.decodeBody<ResumeResultDto>(envelope)
        check(role == DeviceRole.Sender && item.sizeBytes == 0L &&
            result.requestMessageId == emptyResumeRequestId && result.originalSessionId == manifest.sessionId.value &&
            result.itemId == item.id.value && result.status == "verified" && result.sizeBytes == "0" &&
            result.sha256 == item.digest.value)
        advanceResumeBatchItem()
    }

    private suspend fun maybeStartReceiverResumeRequest() {
        val plan =
            resumeReconnectPlan
                as? ResumeReconnectPlan
                    .Receiver
                ?: return
        if (resumeBatch?.manifest?.items?.getOrNull(resumeBatchIndex)?.sizeBytes == 0L) {
            sendEmptyResumeRequest()
            return
        }
        if (_resumeReconnectState.value !is
            ResumeReconnectState.Idle
        ) {
            return
        }

        if (!enableTrueResumeCapability ||
            !isTrueResumeNegotiated()
        ) {
            _resumeReconnectState.value =
                ResumeReconnectState.Rejected(
                    ResumeRejectCodes
                        .CAPABILITY_MISMATCH
                )
            return
        }

        val manager =
            persistentTrustManager
                ?: run {
                    _resumeReconnectState.value =
                        ResumeReconnectState
                            .Rejected(
                                ResumeRejectCodes
                                    .UNAUTHORIZED
                            )
                    return
                }
        val peerFingerprint =
            authenticatedPeerFingerprintHex
                ?: run {
                    _resumeReconnectState.value =
                        ResumeReconnectState
                            .Rejected(
                                ResumeRejectCodes
                                    .UNAUTHORIZED
                            )
                    return
                }
        if (peerFingerprint !=
            plan.expectedPeerFingerprintHex
        ) {
            _resumeReconnectState.value =
                ResumeReconnectState.Rejected(
                    ResumeRejectCodes
                        .UNAUTHORIZED
                )
            return
        }

        val loader =
            loadReceiverResumeAuthority
                ?: run {
                    _resumeReconnectState.value =
                        ResumeReconnectState
                            .Rejected(
                                ResumeRejectCodes
                                    .JOURNAL_MISMATCH
                            )
                    return
                }

        val lookup =
            loader(
                plan.originalSessionId,
                plan.itemId,
                peerFingerprint
            )
        val journal =
            when (lookup) {
                is ResumeAuthorityLookup.Ready ->
                    lookup.value
                is ResumeAuthorityLookup.Rejected -> {
                    _resumeReconnectState.value =
                        ResumeReconnectState
                            .Rejected(
                                lookup.code
                            )
                    return
                }
            }

        if (journal.originalSessionId !=
                plan.originalSessionId ||
            journal.itemId !=
                plan.itemId
        ) {
            _resumeReconnectState.value =
                ResumeReconnectState.Rejected(
                    ResumeRejectCodes
                        .JOURNAL_MISMATCH
                )
            return
        }

        val context =
            activeResumeChannelContext()
                ?: run {
                    _resumeReconnectState.value =
                        ResumeReconnectState
                            .Rejected(
                                ResumeRejectCodes
                                    .UNAUTHORIZED
                            )
                    return
                }

        val request =
            try {
                ResumeRequestAuthority
                    .createRequest(
                        activeSessionId =
                            sessionId,
                        channelContext =
                            context,
                        negotiatedCapabilities =
                            _state.value
                                .negotiated
                                ?.capabilities
                                ?: emptySet(),
                        trustManager =
                            manager,
                        responderFingerprintHex =
                            peerFingerprint,
                        journal =
                            journal
                    )
            } catch (
                rejected:
                    ResumeRequestAuthority
                        .Rejected
            ) {
                _resumeReconnectState.value =
                    ResumeReconnectState
                        .Rejected(
                            rejected.code
                        )
                return
            }

        sendSessionControl(MessageTypes.RESUME_REQUEST, ProtocolCodec.encodeBody(request), null) { envelope ->
            pendingResumeRequest = envelope
            pendingReceiverResumeJournal = journal
            _resumeReconnectState.value = ResumeReconnectState.AwaitingResponse(
                requestMessageId = envelope.messageId.value,
                originalSessionId = journal.originalSessionId,
                itemId = journal.itemId,
                requestedChunkIndex = journal.verifiedChunkCount,
                requestedByteOffset = journal.contiguousByteOffset
            )
        }

        resumeTimeoutJob?.cancel()
        resumeTimeoutJob =
            scope.launch {
                kotlinx.coroutines.delay(
                    (30_000L + journal.totalSizeBytes / 8192L).coerceAtMost(20 * 60_000L)
                )
                if (_resumeReconnectState
                        .value is
                    ResumeReconnectState
                        .AwaitingResponse
                ) {
                    _resumeReconnectState.value =
                        ResumeReconnectState
                            .Failed("TIMEOUT")
                    dispatch(
                        ReducerEvent
                            .TransportFailure(
                                TransferFailure
                                    .Timeout(
                                        "resume-v1"
                                    ),
                                clock()
                            )
                    )
                }
            }
    }

    private suspend fun handleResumeRequest(
        envelope: Envelope
    ) {
        if (resumeBatch?.manifest?.items?.getOrNull(resumeBatchIndex)?.sizeBytes == 0L) {
            handleEmptyResumeRequest(envelope)
            return
        }
        val plan =
            resumeReconnectPlan
                as? ResumeReconnectPlan
                    .Sender
        val request =
            ProtocolCodec
                .decodeBody<
                    ResumeRequestDto
                >(envelope)

        if (!enableTrueResumeCapability ||
            !isTrueResumeNegotiated() ||
            plan == null
        ) {
            sendResumeReject(
                envelope,
                request,
                ResumeRejectCodes
                    .CAPABILITY_MISMATCH
            )
            return
        }

        if (!identityReadyForOffers()) {
            sendResumeReject(
                envelope,
                request,
                ResumeRejectCodes
                    .UNAUTHORIZED
            )
            return
        }

        val manager =
            persistentTrustManager
        val requesterFingerprint =
            authenticatedPeerFingerprintHex
        if (manager == null ||
            requesterFingerprint == null ||
            requesterFingerprint !=
                plan.expectedPeerFingerprintHex
        ) {
            sendResumeReject(
                envelope,
                request,
                ResumeRejectCodes
                    .UNAUTHORIZED
            )
            return
        }

        if (request.originalSessionId !=
                plan.originalSessionId
                    .value ||
            request.itemId !=
                plan.itemId.value
        ) {
            sendResumeReject(
                envelope,
                request,
                ResumeRejectCodes
                    .JOURNAL_MISMATCH
            )
            return
        }

        val loader =
            loadSenderResumeAuthority
        if (loader == null) {
            sendResumeReject(
                envelope,
                request,
                ResumeRejectCodes
                    .JOURNAL_MISMATCH
            )
            return
        }

        val lookup =
            loader(
                plan.originalSessionId,
                plan.itemId,
                requesterFingerprint
            )
        val ready =
            when (lookup) {
                is ResumeAuthorityLookup.Ready ->
                    lookup.value
                is ResumeAuthorityLookup.Rejected -> {
                    sendResumeReject(
                        envelope,
                        request,
                        lookup.code
                    )
                    return
                }
            }

        val context =
            activeResumeChannelContext()
        if (context == null) {
            sendResumeReject(
                envelope,
                request,
                ResumeRejectCodes
                    .UNAUTHORIZED
            )
            return
        }

        if (resumeBatch != null) {
            val item = resumeBatch.manifest.items[resumeBatchIndex]
            if (ready.wholeFileSha256Hex != item.digest.value || ready.authority.totalSizeBytes != item.sizeBytes ||
                ready.authority.chunkSize != item.chunkSize || ready.authority.chunkRootHashHex != item.rootHash?.value) {
                sendResumeReject(envelope, request, ResumeRejectCodes.FILE_CHANGED)
                return
            }
        }

        val verified =
            try {
                ResumeRequestAuthority
                    .verifyRequest(
                        activeSessionId =
                            sessionId,
                        channelContext =
                            context,
                        negotiatedCapabilities =
                            _state.value
                                .negotiated
                                ?.capabilities
                                ?: emptySet(),
                        trustManager =
                            manager,
                        authenticatedRequesterFingerprintHex =
                            requesterFingerprint,
                        request =
                            request,
                        sourceAuthority =
                            ready.authority
                    )
            } catch (
                rejected:
                    ResumeRequestAuthority
                        .Rejected
            ) {
                sendResumeReject(
                    envelope,
                    request,
                    rejected.code
                )
                return
            }

        val accept =
            ResumeRequestAuthority
                .createAccept(
                    requestMessageId =
                        envelope
                            .messageId
                            .value,
                    verified =
                        verified
                )
        approvedResumeSourceHashes = ready.verifiedSourceChunks
        sendHandshakeControl(
            MessageTypes.RESUME_ACCEPT,
            ProtocolCodec.encodeBody(
                accept
            )
        )
        val acceptedState =
            ResumeReconnectState
                .SenderAccepted(
                    requestMessageId =
                        envelope.messageId.value,
                    originalSessionId =
                        verified
                            .originalSessionId,
                    itemId =
                        verified.itemId,
                    startChunkIndex =
                        verified
                            .startChunkIndex,
                    startByteOffset =
                        verified
                            .startByteOffset,
                    chunkSize =
                        ready.authority
                            .chunkSize,
                    totalSizeBytes =
                        ready.authority
                            .totalSizeBytes,
                    chunkRootHashHex =
                        ready.authority
                            .chunkRootHashHex,
                    sourceHandle =
                        ready.sourceHandle,
                    wholeFileSha256Hex =
                        ready
                            .wholeFileSha256Hex
                )
        _resumeReconnectState.value =
            acceptedState
        if (acceptedState.startByteOffset <
            acceptedState.totalSizeBytes
        ) {
            prepareAndAnnounceResumeStream(
                acceptedState
            )
        }
    }

    private suspend fun handleResumeAccept(
        envelope: Envelope
    ) {
        if (resumeBatch != null && emptyResumeRequestId != null) {
            completeEmptyResumeReceiver(envelope)
            return
        }
        val plan =
            resumeReconnectPlan
                as? ResumeReconnectPlan
                    .Receiver
                ?: return
        val pending =
            pendingResumeRequest
                ?: throw ResumeJournalException(
                    "RESUME_ACCEPT arrived without an active resume request"
                )
        val journal =
            pendingReceiverResumeJournal
                ?: throw ResumeJournalException(
                    "Receiver resume journal snapshot is unavailable"
                )
        val accept =
            ProtocolCodec
                .decodeBody<
                    ResumeAcceptDto
                >(envelope)

        val startOffset =
            try {
                dev.glide.core.protocol
                    .DecimalByteCount
                    .parse(
                        accept
                            .startByteOffset
                    )
            } catch (
                error:
                    IllegalArgumentException
            ) {
                throw ResumeJournalException(
                    error.message
                        ?: "Invalid resume accept offset"
                )
            }

        if (accept.requestMessageId !=
                pending.messageId.value ||
            accept.originalSessionId !=
                plan.originalSessionId
                    .value ||
            accept.itemId !=
                plan.itemId.value ||
            accept.startChunkIndex !=
                journal
                    .verifiedChunkCount ||
            startOffset !=
                journal
                    .contiguousByteOffset
        ) {
            _resumeReconnectState.value =
                ResumeReconnectState
                    .Failed(
                        ResumeRejectCodes
                            .JOURNAL_MISMATCH
                    )
            throw ResumeJournalException(
                "RESUME_ACCEPT did not match the exact requested verified prefix"
            )
        }

        resumeTimeoutJob?.cancel()
        resumeTimeoutJob = null
        pendingResumeRequest = null
        pendingReceiverResumeJournal =
            null
        _resumeReconnectState.value =
            ResumeReconnectState
                .ReceiverAccepted(
                    requestMessageId =
                        pending.messageId.value,
                    originalSessionId =
                        journal
                            .originalSessionId,
                    itemId =
                        journal.itemId,
                    startChunkIndex =
                        journal
                            .verifiedChunkCount,
                    startByteOffset =
                        journal
                            .contiguousByteOffset,
                    chunkSize =
                        journal.chunkSize,
                    totalSizeBytes =
                        journal.totalSizeBytes,
                    chunkRootHashHex =
                        journal.chunkRootHashHex
                )
    }

    private suspend fun handleResumeReject(
        envelope: Envelope
    ) {
        val plan =
            resumeReconnectPlan
                as? ResumeReconnectPlan
                    .Receiver
                ?: return
        val pending =
            pendingResumeRequest
                ?: throw ResumeJournalException(
                    "RESUME_REJECT arrived without an active resume request"
                )
        val reject =
            ProtocolCodec
                .decodeBody<
                    ResumeRejectDto
                >(envelope)

        if (reject.requestMessageId !=
                pending.messageId.value ||
            reject.originalSessionId !=
                plan.originalSessionId
                    .value ||
            reject.itemId !=
                plan.itemId.value
        ) {
            _resumeReconnectState.value =
                ResumeReconnectState
                    .Failed(
                        ResumeRejectCodes
                            .JOURNAL_MISMATCH
                    )
            throw ResumeJournalException(
                "RESUME_REJECT did not correlate to the active request"
            )
        }

        resumeTimeoutJob?.cancel()
        resumeTimeoutJob = null
        pendingResumeRequest = null
        pendingReceiverResumeJournal =
            null
        _resumeReconnectState.value =
            ResumeReconnectState
                .Rejected(
                    reject.code
                )
    }

    private suspend fun sendResumeReject(
        requestEnvelope: Envelope,
        request: ResumeRequestDto,
        code: String
    ) {
        val reject =
            ResumeRequestAuthority
                .createReject(
                    requestMessageId =
                        requestEnvelope
                            .messageId
                            .value,
                    originalSessionId =
                        request
                            .originalSessionId,
                    itemId =
                        request.itemId,
                    code = code
                )
        sendHandshakeControl(
            MessageTypes.RESUME_REJECT,
            ProtocolCodec.encodeBody(
                reject
            )
        )
        _resumeReconnectState.value =
            ResumeReconnectState
                .Rejected(code)
    }

    private fun activeResumeChannelContext():
        dev.glide.core.ports
            .AuthenticatedChannelContext? =
        (transport as?
            AuthenticatedChannelContextProvider)
            ?.authenticatedChannelContext(
                peerId
            )
            ?.takeIf {
                it.sessionId ==
                    sessionId
            }

    private suspend fun prepareAndAnnounceResumeStream(
        accepted:
            ResumeReconnectState
                .SenderAccepted
    ) {
        val remaining =
            accepted.totalSizeBytes -
                accepted.startByteOffset
        if (remaining <= 0L) {
            return
        }

        val prepared =
            try {
                withContext(
                    ioDispatcher
                ) {
                    ResumeStreamSupport
                        .openRemainingSource(
                            sourceAccess =
                                sourceAccess,
                            handle =
                                accepted
                                    .sourceHandle,
                            expectedTotalBytes =
                                accepted
                                    .totalSizeBytes,
                            startByteOffset =
                                accepted
                                    .startByteOffset,
                            verifiedChunkSize = accepted.chunkSize,
                            verifiedChunkDigests = approvedResumeSourceHashes
                        )
                }
            } catch (
                error: Exception
            ) {
                _resumeReconnectState.value =
                    ResumeReconnectState
                        .Failed(
                            WireErrorCodes
                                .SOURCE_UNAVAILABLE
                        )
                dispatch(
                    ReducerEvent
                        .TransportFailure(
                            TransferFailure
                                .SourceUnavailable(
                                    "Resume source could not be reopened at the accepted offset"
                                ),
                            clock()
                        )
                )
                return
            }

        val bulkRef =
            try {
                transport.prepareStream(
                    InputStreamProvider {
                        prepared.stream
                    }
                )
            } catch (
                _: Exception
            ) {
                null
            }

        if (bulkRef == null) {
            try {
                prepared.stream.close()
            } catch (_: Exception) {
            }
            _resumeReconnectState.value =
                ResumeReconnectState
                    .Failed(
                        WireErrorCodes
                            .TRANSFER_INTERRUPTED
                    )
            dispatch(
                ReducerEvent
                    .TransportFailure(
                        TransferFailure
                            .TransferInterrupted(
                                "Transport could not prepare resumed payload"
                            ),
                        clock()
                    )
            )
            return
        }

        synchronized(
            preparedSourcesLock
        ) {
            preparedSources[bulkRef] =
                PreparedSource(
                    accepted.itemId,
                    prepared.stream
                )
        }

        val start =
            ResumeStreamStartDto(
                profile =
                    dev.glide.core.protocol
                        .IdentityResumeTranscript
                        .RESUME_PROFILE,
                requestMessageId =
                    accepted
                        .requestMessageId,
                originalSessionId =
                    accepted
                        .originalSessionId
                        .value,
                itemId =
                    accepted.itemId.value,
                bulkRef =
                    bulkRef.value,
                startChunkIndex =
                    accepted
                        .startChunkIndex,
                startByteOffset =
                    dev.glide.core.protocol
                        .DecimalByteCount
                        .serialize(
                            accepted
                                .startByteOffset
                        ),
                remainingBytes =
                    dev.glide.core.protocol
                        .DecimalByteCount
                        .serialize(
                            remaining
                        ),
                chunkSize =
                    accepted.chunkSize,
                totalSizeBytes =
                    dev.glide.core.protocol
                        .DecimalByteCount
                        .serialize(
                            accepted
                                .totalSizeBytes
                        ),
                chunkRootHashHex =
                    accepted
                        .chunkRootHashHex,
                wholeFileSha256Hex =
                    accepted
                        .wholeFileSha256Hex
            )

        pendingSenderResumeStreamStart =
            start
        pendingResumeStreamBulkRef =
            bulkRef
        sendHandshakeControl(
            MessageTypes.RESUME_STREAM_START,
            ProtocolCodec.encodeBody(
                start
            )
        )
    }

    private suspend fun handleResumeStreamStart(
        envelope: Envelope
    ) {
        val plan =
            resumeReconnectPlan
                as? ResumeReconnectPlan
                    .Receiver
                ?: throw ResumeJournalException(
                    "RESUME_STREAM_START arrived outside receiver reconnect mode"
                )
        val accepted =
            _resumeReconnectState.value
                as? ResumeReconnectState
                    .ReceiverAccepted
                ?: throw ResumeJournalException(
                    "RESUME_STREAM_START arrived before RESUME_ACCEPT"
                )
        val start =
            ProtocolCodec
                .decodeBody<
                    ResumeStreamStartDto
                >(envelope)
        val startOffset =
            dev.glide.core.protocol
                .DecimalByteCount
                .parse(
                    start
                        .startByteOffset
                )
        val remaining =
            dev.glide.core.protocol
                .DecimalByteCount
                .parse(
                    start
                        .remainingBytes
                )
        val total =
            dev.glide.core.protocol
                .DecimalByteCount
                .parse(
                    start
                        .totalSizeBytes
                )

        if (start.requestMessageId !=
                accepted.requestMessageId ||
            start.originalSessionId !=
                plan.originalSessionId
                    .value ||
            start.itemId !=
                plan.itemId.value ||
            start.startChunkIndex !=
                accepted.startChunkIndex ||
            startOffset !=
                accepted.startByteOffset ||
            start.chunkSize !=
                accepted.chunkSize ||
            total !=
                accepted.totalSizeBytes ||
            start.chunkRootHashHex !=
                accepted.chunkRootHashHex ||
            remaining !=
                accepted.totalSizeBytes -
                    accepted.startByteOffset ||
            (resumeBatch != null && start.wholeFileSha256Hex != resumeBatch.manifest.items[resumeBatchIndex].digest.value)
        ) {
            throw ResumeJournalException(
                "RESUME_STREAM_START does not match the accepted prefix/source authority"
            )
        }

        val bulkRef =
            BulkRef(
                start.bulkRef
            )
        transport.registerExpectedStream(
            StreamExpectation(
                sessionId =
                    sessionId,
                itemId =
                    accepted.itemId,
                bulkRef =
                    bulkRef,
                sizeBytes =
                    remaining
            )
        )

        pendingReceiverResumeStreamStart =
            start
        pendingResumeStreamBulkRef =
            bulkRef

        val ready =
            ResumeStreamReadyDto(
                profile =
                    dev.glide.core.protocol
                        .IdentityResumeTranscript
                        .RESUME_PROFILE,
                requestMessageId =
                    accepted
                        .requestMessageId,
                originalSessionId =
                    accepted
                        .originalSessionId
                        .value,
                itemId =
                    accepted.itemId.value,
                bulkRef =
                    bulkRef.value
            )
        sendHandshakeControl(
            MessageTypes.RESUME_STREAM_READY,
            ProtocolCodec.encodeBody(
                ready
            )
        )
    }

    private suspend fun handleResumeStreamReady(
        envelope: Envelope
    ) {
        resumeReconnectPlan
            as? ResumeReconnectPlan
                .Sender
            ?: throw ResumeJournalException(
                "RESUME_STREAM_READY arrived outside sender reconnect mode"
            )
        val accepted =
            _resumeReconnectState.value
                as? ResumeReconnectState
                    .SenderAccepted
                ?: throw ResumeJournalException(
                    "RESUME_STREAM_READY arrived before resume acceptance"
                )
        val start =
            pendingSenderResumeStreamStart
                ?: throw ResumeJournalException(
                    "Sender has no pending resume stream"
                )
        val bulkRef =
            pendingResumeStreamBulkRef
                ?: throw ResumeJournalException(
                    "Sender has no prepared resume bulk reference"
                )
        val ready =
            ProtocolCodec
                .decodeBody<
                    ResumeStreamReadyDto
                >(envelope)

        if (ready.requestMessageId !=
                accepted.requestMessageId ||
            ready.originalSessionId !=
                accepted
                    .originalSessionId
                    .value ||
            ready.itemId !=
                accepted.itemId.value ||
            ready.bulkRef !=
                start.bulkRef ||
            ready.bulkRef !=
                bulkRef.value
        ) {
            throw ResumeJournalException(
                "RESUME_STREAM_READY did not correlate to the prepared stream"
            )
        }

        transport.markItemReady(
            bulkRef
        )
        startSendingResumeRemainder(
            accepted,
            bulkRef
        )
    }

    private fun startSendingResumeRemainder(
        accepted:
            ResumeReconnectState
                .SenderAccepted,
        bulkRef: BulkRef
    ) {
        launchTracked(
            ioDispatcher
        ) {
            val prepared =
                synchronized(
                    preparedSourcesLock
                ) {
                    preparedSources
                        .remove(
                            bulkRef
                        )
                }
            if (prepared == null) {
                _resumeReconnectState.value =
                    ResumeReconnectState
                        .Failed(
                            WireErrorCodes
                                .TRANSFER_INTERRUPTED
                        )
                return@launchTracked
            }

            val stream =
                prepared.stream
            try {
                reportResumedBytes(accepted.itemId, accepted.startByteOffset, force = true)
                transport
                    .sendStream(
                        peerId,
                        bulkRef
                    )
                    .collect { progress ->
                        // The transport owns authenticated DATA/STREAM_END framing.
                        reportResumedBytes(accepted.itemId, accepted.startByteOffset + progress.bytesTransferred)
                    }

                stream.proveEof()
                val expectedRemaining =
                    accepted.totalSizeBytes -
                        accepted.startByteOffset
                if (stream.bytesRead !=
                    expectedRemaining
                ) {
                    throw java.io.EOFException(
                        "Resumed payload byte count differed from accepted remaining size"
                    )
                }
                if (resumeBatch != null) {
                    mutex.withLock {
                        val current = _state.value
                        val curItem = current.currentItemState
                        if (!current.isTerminal && curItem != null && curItem.item.id == accepted.itemId) {
                            _state.value = current.copy(
                                phase = SessionPhase.VerifyingItem,
                                itemStates = current.itemStates + (
                                    accepted.itemId to curItem.copy(
                                        transferredBytes = accepted.totalSizeBytes,
                                        phase = ItemPhase.Verifying
                                    )
                                )
                            )
                        }
                    }
                }
            } catch (error: kotlinx.coroutines.CancellationException) {
                throw error
            } catch (
                error: Exception
            ) {
                val isSourceReadFailure =
                    error is java.io.FileNotFoundException ||
                        error.message == "Resumed payload byte count differed from accepted remaining size"
                val code =
                    if (isSourceReadFailure) WireErrorCodes.READ_FAILURE
                    else WireErrorCodes.TRANSFER_INTERRUPTED
                _resumeReconnectState.value =
                    ResumeReconnectState.Failed(code)
                if (!_state.value.isTerminal) {
                    val failure =
                        if (isSourceReadFailure) {
                            TransferFailure.ReadFailure(
                                "Resumed source stream failed: " + (error.message ?: "unknown")
                            )
                        } else {
                            TransferFailure.TransferInterrupted(
                                "Resumed transfer interrupted: " + (error.message ?: "connection closed")
                            )
                        }
                    dispatch(
                        ReducerEvent.TransportFailure(
                            failure,
                            clock()
                        )
                    )
                }
            } finally {
                try {
                    stream.close()
                } catch (_: Exception) {
                }
            }
        }
    }

    private suspend fun handleResumeResult(
        envelope: Envelope
    ) {
        if (resumeBatch != null && emptyResumeRequestId != null) {
            verifyEmptyResumeResult(envelope)
            return
        }
        val plan =
            resumeReconnectPlan
                as? ResumeReconnectPlan
                    .Sender
                ?: throw ResumeJournalException(
                    "RESUME_RESULT arrived outside sender reconnect mode"
                )
        val accepted =
            _resumeReconnectState.value
                as? ResumeReconnectState
                    .SenderAccepted
                ?: throw ResumeJournalException(
                    "RESUME_RESULT arrived before resume acceptance"
                )
        val result =
            ProtocolCodec
                .decodeBody<
                    ResumeResultDto
                >(envelope)

        if (result.requestMessageId !=
                accepted.requestMessageId ||
            result.originalSessionId !=
                plan.originalSessionId
                    .value ||
            result.itemId !=
                plan.itemId.value
        ) {
            throw ResumeJournalException(
                "RESUME_RESULT did not correlate to the active resumed item"
            )
        }

        if (result.status ==
            "failed"
        ) {
            val code =
                result.code
                    ?: WireErrorCodes
                        .INTEGRITY_MISMATCH
            _resumeReconnectState.value =
                ResumeReconnectState
                    .Failed(code)
            if (resumeBatch != null && !_state.value.isTerminal) {
                val failure = when (code) {
                    WireErrorCodes.INSUFFICIENT_STORAGE ->
                        TransferFailure.InsufficientStorage(accepted.totalSizeBytes, 0L)
                    WireErrorCodes.WRITE_FAILURE,
                    WireErrorCodes.DESTINATION_UNAVAILABLE ->
                        TransferFailure.WriteFailure("Receiver could not save the resumed file ($code)")
                    WireErrorCodes.TRANSFER_INTERRUPTED,
                    WireErrorCodes.PEER_LOST ->
                        TransferFailure.TransferInterrupted("Resumed transfer was interrupted")
                    else ->
                        TransferFailure.IntegrityMismatch(
                            Sha256Digest(accepted.wholeFileSha256Hex),
                            Sha256Digest("0".repeat(64))
                        )
                }
                dispatch(ReducerEvent.TransportFailure(failure, clock()))
            }
            return
        }

        val size =
            dev.glide.core.protocol
                .DecimalByteCount
                .parse(
                    result.sizeBytes
                        ?: throw ResumeJournalException(
                            "Verified resume result is missing sizeBytes"
                        )
                )
        val sha =
            result.sha256
                ?: throw ResumeJournalException(
                    "Verified resume result is missing sha256"
                )

        if (size !=
                accepted.totalSizeBytes ||
            sha !=
                accepted
                    .wholeFileSha256Hex
        ) {
            throw ResumeJournalException(
                "Verified RESUME_RESULT does not match sender source authority"
            )
        }

        try {
            if (resumeBatch == null) purgeResumeItemAuthority
                ?.invoke(
                    accepted
                        .originalSessionId,
                    accepted.itemId
                )
        } catch (_: Exception) {
            // A verified receiver result is authoritative; stale private sender state is TTL-bounded.
        }

        pendingSenderResumeStreamStart =
            null
        pendingResumeStreamBulkRef =
            null
        _resumeReconnectState.value =
            ResumeReconnectState
                .Verified(
                    originalSessionId =
                        accepted
                            .originalSessionId,
                    itemId =
                        accepted.itemId,
                    sizeBytes = size,
                    sha256Hex = sha
                )
        if (resumeBatch != null) advanceResumeBatchItem()
    }

    private suspend fun executeEffects(effects: List<ReducerEffect>) {
        for (effect in effects) {
            when (effect) {
                is ReducerEffect.SendControl -> {
                    val bytes = ProtocolCodec.encode(effect.envelope)
                    try {
                        transport.sendControl(peerId, bytes)
                    } catch (e: Exception) {
                        dispatch(ReducerEvent.TransportFailure(TransferFailure.TransferInterrupted("Failed to send control: ${e.message}"), clock()))
                    }
                }

                is ReducerEffect.StartBulkStream -> {
                    startSendingStream(effect.itemId, effect.bulkRef)
                }

                is ReducerEffect.PrepareDestinationStorage -> {
                    val ok = prepareDestination(effect.itemId, effect.sizeBytes)
                    if (!ok) {
                        break
                    }
                }

                is ReducerEffect.CommitDestinationFile -> {
                    commitDestination(effect.itemId)
                }

                is ReducerEffect.DeletePartialDestination -> {
                    withContext(ioDispatcher) {
                        val staging = stagingHandles.remove(effect.itemId) ?: currentStagingHandle
                        staging?.let { handle ->
                            try { receiveStore.discardStaging(handle) } catch (_: Exception) {}
                        }
                        if (currentStagingHandle == staging) {
                            currentStagingHandle = null
                        }
                    }
                }

                is ReducerEffect.CancelBulkStream -> {
                    try { transport.cancelPayload(effect.bulkRef) } catch (_: Exception) {}
                }

                is ReducerEffect.CloseTransportChannel -> {
                    // Keep the foreground-service owner alive until the terminal control has had a
                    // short flush opportunity and the transport is actually disconnected.
                    kotlinx.coroutines.delay(100)
                    try { transport.disconnect(peerId) } catch (_: Exception) {}
                }

                is ReducerEffect.UpdateTransferProgress -> {
                    // Progress already reflected in state
                }

                is ReducerEffect.NotifyTerminalOutcome -> {
                    if (resumeBatch == null &&
                        effect.phase == SessionPhase.Completed && isTrueResumeNegotiated()) {
                        try {
                            purgeAcceptedResumeBatch?.invoke(sessionId)
                        } catch (error: kotlinx.coroutines.CancellationException) {
                            throw error
                        } catch (_: Exception) {
                            // The peer's final verified receipt stands. Retained data expires independently.
                        }
                    }
                    val terminalOutcome = effect.phase.name
                    val failureCode = effect.failure?.code ?: _state.value.failure?.code
                    ensureSessionRecorded(terminalOutcome, failureCode)
                    historyStore?.updateSessionOutcome(sessionId, terminalOutcome, clock(), failureCode)
                    _state.value.itemStates.forEach { (id, itState) ->
                        if (itState.phase != ItemPhase.Verified) {
                            val itemFailureCode = itState.failure?.code ?: failureCode
                            historyStore?.updateItemOutcome(id, itState.phase.name, itState.transferredBytes, itState.actualDigest, itemFailureCode)
                        }
                    }
                }
            }
        }
    }

    private fun startSendingStream(itemId: ItemId, bulkRef: BulkRef) {
        launchTracked(ioDispatcher) {
            val prepared = synchronized(preparedSourcesLock) {
                preparedSources.remove(bulkRef)
            }
            if (prepared == null) {
                if (!_state.value.isTerminal) {
                    dispatch(
                        ReducerEvent.TransportFailure(
                            TransferFailure.TransferInterrupted("No prepared stream found for bulkRef ${bulkRef.value}"),
                            clock()
                        )
                    )
                }
                return@launchTracked
            }

            val hashingStream = prepared.stream
            try {
                val sampler = StreamProgressSampler(
                    clock = clock,
                    onSample = { bytesRead ->
                        launchTracked {
                            dispatch(ReducerEvent.StreamProgress(itemId, bytesRead, clock()))
                        }
                    }
                )
                hashingStream.setProgressCallback { bytesRead ->
                    sampler.onBytesRead(bytesRead)
                }

                transport.sendStream(peerId, bulkRef).collect { progress ->
                    sampler.onBytesRead(progress.bytesTransferred)
                    if (progress.isComplete) {
                        dispatch(ReducerEvent.TransportPayloadSuccess(itemId, bulkRef, clock()))
                    }
                }

                hashingStream.proveEof()
                val actualBytes = hashingStream.bytesRead
                val digest = hashingStream.sha256Digest
                sampler.onComplete(actualBytes)
                dispatch(ReducerEvent.StreamEof(itemId, actualBytes, digest, clock()))
            } catch (e: kotlinx.coroutines.CancellationException) {
                throw e
            } catch (e: Exception) {
                if (!_state.value.isTerminal) {
                    val failure = when {
                        e is java.io.FileNotFoundException ->
                            TransferFailure.SourceUnavailable("Source file unavailable: ${e.message}")
                        isResumableBatchActive() && (e is java.io.IOException || e is java.io.EOFException) ->
                            TransferFailure.TransferInterrupted("Transfer interrupted: ${e.message}")
                        e is java.io.EOFException || e is java.io.IOException || e is IllegalStateException ->
                            TransferFailure.ReadFailure("Stream read failed: ${e.message}")
                        else ->
                            TransferFailure.TransferInterrupted("Stream transfer failed: ${e.message}")
                    }
                    dispatch(ReducerEvent.TransportFailure(failure, clock()))
                }
            } finally {
                try { hashingStream.close() } catch (_: Exception) {}
            }
        }
    }

    private suspend fun prepareDestination(itemId: ItemId, sizeBytes: Long): Boolean {
        return withContext(ioDispatcher) {
            try {
                val item = _state.value.itemStates[itemId]?.item
                val displayName = item?.name ?: "received_file"
                val mimeType = item?.mimeType ?: "application/octet-stream"
                val stagingHandle = receiveStore.prepareStaging(
                    sessionId = sessionId,
                    itemId = itemId,
                    expectedBytes = sizeBytes,
                    displayName = displayName,
                    mimeType = mimeType,
                    relativePath = item?.relativePath
                )
                stagingHandles[itemId] = stagingHandle
                currentStagingHandle = stagingHandle

                // LAN-002, LAN-007: Only register typed stream expectation after staging preparation succeeds
                val bulkRef = _state.value.itemStates[itemId]?.bulkRef
                if (bulkRef != null) {
                    transport.registerExpectedStream(
                        StreamExpectation(
                            sessionId = sessionId,
                            itemId = itemId,
                            bulkRef = bulkRef,
                            sizeBytes = sizeBytes
                        )
                    )
                }
                true
            } catch (e: Exception) {
                val failure = (e as? dev.glide.core.ports.ReceiveStoreException)?.failure
                    ?: TransferFailure.InsufficientStorage(sizeBytes, 0)
                dispatch(ReducerEvent.TransportFailure(failure, clock()))
                false
            }
        }
    }

    private fun commitDestination(itemId: ItemId) {
        launchTracked(ioDispatcher) {
            val staging = stagingHandles[itemId] ?: currentStagingHandle ?: return@launchTracked
            val itemState = _state.value.itemStates[itemId] ?: return@launchTracked
            val digest = itemState.actualDigest ?: return@launchTracked
            try {
                val committed = receiveStore.commitVerified(staging, digest)
                _committedFiles.add(committed)
                _committedItemFiles[itemId] = committed
                lastCommittedFileHandle = committed
                stagingHandles.remove(itemId)
                if (currentStagingHandle == staging) {
                    currentStagingHandle = null
                }
                if (isTrueResumeNegotiated() && itemState.item.digest != null) {
                    try {
                        recordResumeBatchCommit?.invoke(sessionId, itemId, itemState.transferredBytes, digest)
                    } catch (error: Exception) {
                        if (error is kotlinx.coroutines.CancellationException) throw error
                        // The receive store's durable verified commit is authoritative after a crash.
                    }
                }
                historyStore?.updateItemOutcome(
                    itemId,
                    "Verified",
                    itemState.transferredBytes,
                    digest
                )

                if (isTrueResumeNegotiated() &&
                    itemHasResumeMetadata(
                        itemState.item
                    )
                ) {
                    try {
                        purgeResumeItemAuthority
                            ?.invoke(
                                sessionId,
                                itemId
                            )
                    } catch (_: Exception) {
                        // The verified public commit is authoritative. Any stale private resume
                        // journal remains non-public and is bounded by the 24-hour maintenance TTL.
                    }
                }

                dispatch(
                    ReducerEvent.LocalCommitSuccess(
                        itemId,
                        clock()
                    )
                )
            } catch (e: Exception) {
                dispatch(ReducerEvent.TransportFailure(TransferFailure.WriteFailure("Commit failed: ${e.message}"), clock()))
            }
        }
    }

    private fun isLockstepBatchEnvelope(envelope: Envelope): Boolean {
        val phase = _state.value.phase
        val activeTransferPhases = setOf(
            SessionPhase.PreparingItem,
            SessionPhase.TransferringItem,
            SessionPhase.VerifyingItem,
            SessionPhase.AwaitingReceipt
        )
        return when (role) {
            DeviceRole.Receiver -> (phase == SessionPhase.Offering && envelope.type == MessageTypes.OFFER_PAGE) ||
                (phase in activeTransferPhases && envelope.type in setOf(
                    MessageTypes.ITEM_START,
                    MessageTypes.ITEM_END,
                    MessageTypes.PACK_START,
                    MessageTypes.PACK_END,
                    MessageTypes.BATCH_END,
                    MessageTypes.RESUME_STREAM_START
                ))
            DeviceRole.Sender -> phase in activeTransferPhases && envelope.type in setOf(
                MessageTypes.ITEM_READY,
                MessageTypes.ITEM_RESULT,
                MessageTypes.PACK_READY,
                MessageTypes.PACK_RESULT,
                MessageTypes.BATCH_RESULT,
                MessageTypes.RESUME_STREAM_READY,
                MessageTypes.RESUME_RESULT
            )
        }
    }

    private suspend fun observeControlMessages() {
        transport.observeControl().collect { msg ->
            if (msg.peerId != peerId) return@collect

            val now = clock()

            // 1. Decode envelope (Fail closed on malformed message)
            val envelope = try {
                ProtocolCodec.decode(msg.payload)
            } catch (e: Exception) {
                dispatch(
                    ReducerEvent.TransportFailure(
                        TransferFailure.MalformedMessage("Failed to decode envelope: ${e.message}"),
                        now
                    )
                )
                return@collect
            }

            val currentSessionId = boundSessionId
            val lockstep = currentSessionId != null &&
                envelope.sessionId == currentSessionId &&
                isLockstepBatchEnvelope(envelope)

            // 2. Rate limiting check (Threat T08: Token bucket <=20 msg/s sustained, burst 40).
            // In-order lockstep batch envelopes are paced by the local receiver and are exempt on delivery,
            // while buffered/duplicate replays of those types remain subject to the token bucket.
            if (!lockstep) {
                val rateResult = rateLimiter?.tryAcquire(nowMs = now)
                if (rateResult is RateLimitResult.Throttled) {
                    dispatch(
                        ReducerEvent.TransportFailure(
                            TransferFailure.LimitExceeded(rateResult.reason),
                            now
                        )
                    )
                    return@collect
                }
            }

            // LAN-003: For receiver without predetermined session ID, bind first authenticated HELLO once
            if (currentSessionId == null) {
                if (role == DeviceRole.Receiver && envelope.type == MessageTypes.HELLO) {
                    boundSessionId = envelope.sessionId
                    _state.value = _state.value.copy(sessionId = envelope.sessionId)
                } else {
                    return@collect
                }
            } else if (envelope.sessionId != currentSessionId) {
                // LAN-001: Enforce exact session ownership before sequencer or dispatch
                dispatch(
                    ReducerEvent.TransportFailure(
                        TransferFailure.ProtocolOrder("Envelope sessionId ${envelope.sessionId.value} does not match active sessionId ${currentSessionId.value}"),
                        now
                    )
                )
                return@collect
            }

            // 3. Sequencer & replay protection (Threat T03: Monotonic seq, bounded buffer 8, 2s gap timeout, LRU 256)
            val seqResult = sequencer.processInbound(envelope, msg.payload, now)
            when (seqResult) {
                is SequencerResult.Deliver -> {
                    for (env in seqResult.envelopes) {
                        dispatchEnvelope(env, now)
                    }
                }
                is SequencerResult.Buffered -> {
                    if (lockstep) {
                        val rateResult = rateLimiter?.tryAcquire(nowMs = now)
                        if (rateResult is RateLimitResult.Throttled) {
                            dispatch(
                                ReducerEvent.TransportFailure(
                                    TransferFailure.LimitExceeded(rateResult.reason),
                                    now
                                )
                            )
                            return@collect
                        }
                    }
                    // Out-of-order envelope buffered waiting for missing sequence numbers
                    activeJobs += scope.launch {
                        kotlinx.coroutines.delay(sequencer.gapTimeoutMs + 50)
                        if (!_state.value.isTerminal) {
                            val violation = sequencer.checkTimeout(clock())
                            if (violation != null) {
                                dispatch(ReducerEvent.TransportFailure(violation.failure, clock()))
                            }
                        }
                    }
                }
                is SequencerResult.DuplicateIgnored -> {
                    if (lockstep) {
                        val rateResult = rateLimiter?.tryAcquire(nowMs = now)
                        if (rateResult is RateLimitResult.Throttled) {
                            dispatch(
                                ReducerEvent.TransportFailure(
                                    TransferFailure.LimitExceeded(rateResult.reason),
                                    now
                                )
                            )
                            return@collect
                        }
                    }
                    // Exact duplicate safely ignored (T03 idempotent replay protection)
                }
                is SequencerResult.Violation -> {
                    dispatch(ReducerEvent.TransportFailure(seqResult.failure, now))
                }
            }
        }
    }

    private suspend fun dispatchEnvelope(envelope: Envelope, now: Long) {
        try {
            when (envelope.type) {
                MessageTypes.HELLO -> {
                    val hello = ProtocolCodec.decodeBody<dev.glide.core.protocol.HelloBody>(envelope)
                    remoteDisplayName =
                        hello.displayName

                    if (expectedPeerFingerprintHex != null &&
                        NegotiationConstants
                            .CAPABILITY_PERSISTENT_IDENTITY_V1 !in
                        hello.optionalCapabilities
                    ) {
                        throw TrustedSessionAuthenticationException(
                            "Known trusted peer omitted identity-v1 from HELLO."
                        )
                    }

                    dispatch(
                        ReducerEvent.HelloReceived(
                            hello,
                            envelope.messageId,
                            envelope.seq,
                            now,
                            supportedOptionalCapabilities =
                                localOptionalCapabilities()
                                    .toSet()
                        )
                    )
                    beginTrustedSessionAfterNegotiation()
                }
                MessageTypes.HELLO_ACK -> {
                    val ack = ProtocolCodec.decodeBody<dev.glide.core.protocol.HelloAckBody>(envelope)
                    remoteDisplayName =
                        ack.displayName
                    dispatch(
                        ReducerEvent.HelloAckReceived(
                            ack,
                            envelope.messageId,
                            envelope.seq,
                            now
                        )
                    )
                    beginTrustedSessionAfterNegotiation()
                }
                MessageTypes.IDENTITY_CHALLENGE -> {
                    handleIdentityChallenge(
                        envelope
                    )
                }
                MessageTypes.IDENTITY_RESPONSE -> {
                    handleIdentityResponse(
                        envelope
                    )
                }
                MessageTypes.RESUME_REQUEST -> {
                    handleResumeRequest(
                        envelope
                    )
                }
                MessageTypes.RESUME_ACCEPT -> {
                    handleResumeAccept(
                        envelope
                    )
                }
                MessageTypes.RESUME_REJECT -> {
                    handleResumeReject(
                        envelope
                    )
                }
                MessageTypes.RESUME_STREAM_START -> {
                    handleResumeStreamStart(
                        envelope
                    )
                }
                MessageTypes.RESUME_STREAM_READY -> {
                    handleResumeStreamReady(
                        envelope
                    )
                }
                MessageTypes.RESUME_RESULT -> {
                    handleResumeResult(
                        envelope
                    )
                }
                MessageTypes.OFFER_BEGIN -> {
                    requireIdentityReadyForOffer()
                    val begin = ProtocolCodec.decodeBody<dev.glide.core.protocol.OfferBeginBody>(envelope)
                    dispatch(ReducerEvent.OfferBeginReceived(begin, envelope.messageId, envelope.seq, now))
                }
                MessageTypes.OFFER_PAGE -> {
                    requireIdentityReadyForOffer()
                    val page =
                        ProtocolCodec
                            .decodeBody<
                                dev.glide.core.protocol
                                    .OfferPageBody
                                >(envelope)
                    val carriesResumeMetadata =
                        page.items.any {
                            it.rootHash != null ||
                                it.chunkSize !=
                                    null
                        }
                    if (carriesResumeMetadata &&
                        !isTrueResumeNegotiated()
                    ) {
                        throw dev.glide.core.protocol
                            .ProtocolViolationException(
                                TransferFailure
                                    .UnsupportedProtocol(
                                        "OFFER_PAGE carried resume metadata without negotiated resume-v1"
                                    )
                            )
                    }
                    dispatch(
                        ReducerEvent
                            .OfferPageReceived(
                                page,
                                envelope.messageId,
                                envelope.seq,
                                now,
                                dev.glide.core.protocol.AppOfferMetadata.decode(envelope.extensions, page),
                                ResumeOfferMetadata.decode(envelope.extensions, page)
                            )
                    )
                }
                MessageTypes.OFFER_END -> {
                    requireIdentityReadyForOffer()
                    val end = ProtocolCodec.decodeBody<dev.glide.core.protocol.OfferEndBody>(envelope)
                    dispatch(ReducerEvent.OfferEndReceived(end, envelope.messageId, envelope.seq, now))
                    _state.value.batch?.let { recordInitialHistory(it) }
                }
                MessageTypes.OFFER_DECISION -> {
                    requireIdentityReadyForOffer()
                    if (resumeBatch != null) {
                        handleResumeBatchDecision(envelope)
                        return
                    }
                    val decision = ProtocolCodec.decodeBody<dev.glide.core.protocol.OfferDecisionBody>(envelope)
                    val acceptedDigest = ResumeOfferMetadata.decodeAcceptance(envelope.extensions)
                    if (acceptedDigest != null && (!isTrueResumeNegotiated() || !decision.accepted)) {
                        throw TrustedSessionAuthenticationException("Unexpected resume manifest acceptance")
                    }
                    val acceptedBatch = _state.value.batch
                    val canPrepare = role == DeviceRole.Sender &&
                        decision.accepted &&
                        _state.value.phase == SessionPhase.AwaitingConsent &&
                        acceptedBatch != null &&
                        acceptedBatch.id == decision.batchId

                    if (canPrepare) {
                        try {
                            if (acceptedDigest != null) {
                                saveAcceptedResumeBatch(requireNotNull(acceptedBatch), acceptedDigest)
                            }
                        } catch (error: TrustedSessionAuthenticationException) {
                            throw error
                        } catch (error: kotlinx.coroutines.CancellationException) {
                            throw error
                        } catch (_: Exception) {
                            dispatch(ReducerEvent.TransportFailure(
                                TransferFailure.WriteFailure("Could not save the accepted transfer for resume"), now
                            ))
                            return
                        }

                        if (isPackV1Negotiated() && acceptedBatch.items.size >= 2) {
                            val units = BatchPackagePlanner.plan(
                                items = acceptedBatch.items,
                                packV1Negotiated = true,
                                resumeV1Negotiated = isTrueResumeNegotiated()
                            )
                            if (units.any { it is TransferExecutionUnit.CoalescedPack }) {
                                senderUnits = units
                                senderUnitIndex = 0
                                mutex.withLock {
                                    if (_state.value.isTerminal) return
                                    _state.value = _state.value.copy(
                                        phase = SessionPhase.PreparingItem,
                                        currentItemIndex = 0,
                                        itemStates = acceptedBatch.items.associate { it.id to ItemTransferState(it) },
                                        lastActivityMonotonicMs = now
                                    )
                                }
                                startCurrentSenderUnit(now)
                                return
                            }
                        }
                    }

                    val bulkRef = if (canPrepare) {
                        val firstItem = acceptedBatch.items.firstOrNull()
                        if (firstItem != null) prepareSourceItem(firstItem) else null
                    } else null

                    if (canPrepare && bulkRef == null) {
                        val firstItemName = _state.value.batch?.items?.firstOrNull()?.name ?: "first item"
                        dispatch(
                            ReducerEvent.TransportFailure(
                                TransferFailure.SourceUnavailable("Failed to open source stream for item: $firstItemName"),
                                now
                            )
                        )
                    } else {
                        dispatch(ReducerEvent.OfferDecisionReceived(decision, envelope.messageId, envelope.seq, now, bulkRef))
                    }
                }
                MessageTypes.PACK_START -> {
                    val start = ProtocolCodec.decodeBody<PackStartBody>(envelope)
                    handlePackStart(start, now)
                }
                MessageTypes.PACK_READY -> {
                    val ready = ProtocolCodec.decodeBody<PackReadyBody>(envelope)
                    handlePackReady(ready, now)
                }
                MessageTypes.PACK_END -> {
                    val end = ProtocolCodec.decodeBody<PackEndBody>(envelope)
                    handlePackEnd(end, now)
                }
                MessageTypes.PACK_RESULT -> {
                    val result = ProtocolCodec.decodeBody<PackResultBody>(envelope)
                    handlePackResult(result, now)
                }
                MessageTypes.ITEM_START -> {
                    val start = ProtocolCodec.decodeBody<dev.glide.core.protocol.ItemStartBody>(envelope)
                    // LAN-002: Do NOT call transport.registerExpectedStream on unvalidated DTO receipt!
                    // Expected stream registration is deferred until after reducer validation and destination staging creation.
                    dispatch(ReducerEvent.ItemStartReceived(start, envelope.messageId, envelope.seq, now))
                }
                MessageTypes.ITEM_READY -> {
                    val ready = ProtocolCodec.decodeBody<dev.glide.core.protocol.ItemReadyBody>(envelope)
                    val curItem = _state.value.currentItemState
                    curItem?.bulkRef?.let { transport.markItemReady(it) }
                    dispatch(ReducerEvent.ItemReadyReceived(ready, envelope.messageId, envelope.seq, now))
                }
                MessageTypes.ITEM_END -> {
                    val end = ProtocolCodec.decodeBody<dev.glide.core.protocol.ItemEndBody>(envelope)
                    dispatch(ReducerEvent.ItemEndReceived(end, envelope.messageId, envelope.seq, now))
                }
                MessageTypes.ITEM_RESULT -> {
                    val result = ProtocolCodec.decodeBody<dev.glide.core.protocol.ItemResultBody>(envelope)
                    val curItem = _state.value.itemStates[result.itemId]
                    val outcome = if (result.status == "verified") "Verified" else "Failed"
                    historyStore?.updateItemOutcome(result.itemId, outcome, curItem?.transferredBytes, curItem?.actualDigest)

                    if (role == DeviceRole.Sender && senderUnits.isNotEmpty() && packLockstepSingleItem.compareAndSet(true, false)) {
                        if (result.status == "verified" && curItem != null) {
                            val batch = _state.value.batch
                            mutex.withLock {
                                val st = _state.value
                                val updated = st.itemStates + (result.itemId to curItem.copy(phase = ItemPhase.Verified, transferredBytes = curItem.item.sizeBytes))
                                _state.value = st.copy(
                                    itemStates = updated,
                                    lastActivityMonotonicMs = now
                                )
                            }
                            senderUnitIndex++
                            if (batch != null && senderUnitIndex >= senderUnits.size) {
                                mutex.withLock {
                                    _state.value = _state.value.copy(phase = SessionPhase.AwaitingReceipt, lastActivityMonotonicMs = now)
                                }
                                sendSessionControl(MessageTypes.BATCH_END, ProtocolCodec.encodeBody(BatchEndBody(batch.id)), null)
                            } else {
                                startCurrentSenderUnit(now)
                            }
                        } else {
                            dispatch(ReducerEvent.ItemResultReceived(result, envelope.messageId, envelope.seq, now, null))
                        }
                        return
                    }

                    val nextIdx = _state.value.currentItemIndex + 1
                    val nextItem = _state.value.batch?.items?.getOrNull(nextIdx)
                    val canPrepareNext = role == DeviceRole.Sender &&
                        result.status == "verified" &&
                        (_state.value.phase == SessionPhase.VerifyingItem || _state.value.phase == SessionPhase.TransferringItem) &&
                        nextItem != null

                    val nextBulkRef = if (canPrepareNext) {
                        prepareSourceItem(nextItem)
                    } else null

                    if (canPrepareNext && nextBulkRef == null) {
                        dispatch(
                            ReducerEvent.TransportFailure(
                                TransferFailure.SourceUnavailable("Failed to open source stream for item: ${nextItem.name}"),
                                now
                            )
                        )
                    } else {
                        dispatch(ReducerEvent.ItemResultReceived(result, envelope.messageId, envelope.seq, now, nextBulkRef))
                    }
                }
                MessageTypes.BATCH_END -> {
                    if (resumeBatch != null) {
                        finishResumeBatch(envelope, sender = false)
                        return
                    }
                    val batchEnd = ProtocolCodec.decodeBody<dev.glide.core.protocol.BatchEndBody>(envelope)
                    dispatch(ReducerEvent.BatchEndReceived(batchEnd, envelope.messageId, envelope.seq, now))
                }
                MessageTypes.BATCH_RESULT -> {
                    if (resumeBatch != null) {
                        finishResumeBatch(envelope, sender = true)
                        return
                    }
                    val batchResult = ProtocolCodec.decodeBody<dev.glide.core.protocol.BatchResultBody>(envelope)
                    dispatch(ReducerEvent.BatchResultReceived(batchResult, envelope.messageId, envelope.seq, now))
                }
                MessageTypes.CANCEL -> {
                    val cancel = ProtocolCodec.decodeBody<dev.glide.core.protocol.CancelBody>(envelope)
                    dispatch(ReducerEvent.CancelReceived(cancel, envelope.messageId, envelope.seq, now))
                }
                else -> {
                    // Unknown envelope types safely ignored
                }
            }
        } catch (e: kotlinx.coroutines.CancellationException) {
            throw e
        } catch (e: TrustedSessionAuthenticationException) {
            dispatch(
                ReducerEvent.TransportFailure(
                    TransferFailure.AuthenticationMismatch(
                        e.message
                            ?: "Persistent identity authentication failed."
                    ),
                    now
                )
            )
        } catch (e: Exception) {
            dispatch(
                ReducerEvent.TransportFailure(
                    TransferFailure.MalformedMessage("Malformed envelope body: ${e.message}"),
                    now
                )
            )
        }
    }

    private suspend fun observeBulkProgress() {
        transport.observeBulkProgress().collect { progress ->
            val senderPack = activeSenderPack
            if (senderPack != null && senderPack.bulkRef == progress.bulkRef && progress.isComplete) {
                senderPack.transportSuccess = true
                maybeFinalizeSenderPack(senderPack, clock())
                return@collect
            }
            val curItem = _state.value.itemStates.values.firstOrNull { it.bulkRef == progress.bulkRef }
                ?: return@collect
            if (curItem.bulkRef == progress.bulkRef && progress.isComplete) {
                dispatch(ReducerEvent.TransportPayloadSuccess(curItem.item.id, progress.bulkRef, clock()))
            }
        }
    }

    private suspend fun startCurrentSenderUnit(now: Long) {
        val batch = _state.value.batch ?: return
        if (_state.value.isTerminal) return
        val unit = senderUnits.getOrNull(senderUnitIndex) ?: return

        when (unit) {
            is TransferExecutionUnit.SingleItem -> {
                val bulkRef = prepareSourceItem(unit.item)
                if (bulkRef == null) {
                    dispatch(
                        ReducerEvent.TransportFailure(
                            TransferFailure.SourceUnavailable("Failed to open source stream for item: ${unit.item.name}"),
                            now
                        )
                    )
                    return
                }
                packLockstepSingleItem.set(true)
                mutex.withLock {
                    if (_state.value.isTerminal) return
                    val st = _state.value
                    val itemState = (st.itemStates[unit.item.id] ?: ItemTransferState(unit.item))
                        .copy(phase = ItemPhase.Preparing, bulkRef = bulkRef)
                    _state.value = st.copy(
                        phase = SessionPhase.PreparingItem,
                        currentItemIndex = unit.itemIndex,
                        itemStates = st.itemStates + (unit.item.id to itemState),
                        lastActivityMonotonicMs = now
                    )
                }
                sendSessionControl(
                    MessageTypes.ITEM_START,
                    ProtocolCodec.encodeBody(
                        dev.glide.core.protocol.ItemStartBody(
                            batchId = batch.id,
                            itemId = unit.item.id,
                            bulkRef = bulkRef,
                            sizeBytes = dev.glide.core.protocol.DecimalByteCount.serialize(unit.item.sizeBytes)
                        )
                    ),
                    null
                )
            }

            is TransferExecutionUnit.CoalescedPack -> {
                val packId = UUID.randomUUID().toString().lowercase()
                val pipe = BoundedBytePipe()
                val hashingStream = HashingInputStream(pipe.inputStream, expectedBytes = unit.packedStreamBytes)
                val bulkRef = try {
                    transport.prepareStream { hashingStream }
                } catch (_: Exception) {
                    null
                }
                if (bulkRef == null) {
                    pipe.closeReader()
                    pipe.closeWriter(null)
                    try { hashingStream.close() } catch (_: Exception) {}
                    dispatch(
                        ReducerEvent.TransportFailure(
                            TransferFailure.SourceUnavailable("Transport could not prepare packed stream"),
                            now
                        )
                    )
                    return
                }

                val pack = ActiveSenderPack(
                    packId = packId,
                    unit = unit,
                    bulkRef = bulkRef,
                    pipe = pipe,
                    hashingStream = hashingStream
                )
                synchronized(packStateLock) {
                    activeSenderPack = pack
                }
                mutex.withLock {
                    if (_state.value.isTerminal) return
                    val st = _state.value
                    val updated = st.itemStates.toMutableMap()
                    for (item in unit.items) {
                        val existing = updated[item.id] ?: ItemTransferState(item)
                        updated[item.id] = existing.copy(phase = ItemPhase.Preparing, bulkRef = bulkRef)
                    }
                    _state.value = st.copy(
                        phase = SessionPhase.PreparingItem,
                        currentItemIndex = unit.startItemIndex,
                        itemStates = updated,
                        lastActivityMonotonicMs = now
                    )
                }
                sendSessionControl(
                    MessageTypes.PACK_START,
                    ProtocolCodec.encodeBody(
                        PackStartBody(
                            batchId = batch.id,
                            packId = packId,
                            bulkRef = bulkRef,
                            startItemIndex = unit.startItemIndex,
                            itemCount = unit.itemCount,
                            packedStreamBytes = dev.glide.core.protocol.DecimalByteCount.serialize(unit.packedStreamBytes)
                        )
                    ),
                    null
                )
            }
        }
    }

    private suspend fun handlePackReady(ready: PackReadyBody, now: Long) {
        if (role != DeviceRole.Sender) return
        val batch = _state.value.batch ?: return
        val pack = activeSenderPack ?: return
        if (ready.batchId != batch.id || ready.packId != pack.packId) {
            dispatch(
                ReducerEvent.TransportFailure(
                    TransferFailure.ProtocolOrder("PACK_READY did not match active pack"),
                    now
                )
            )
            return
        }

        transport.markItemReady(pack.bulkRef)
        mutex.withLock {
            if (_state.value.isTerminal) return
            val st = _state.value
            val updated = st.itemStates.toMutableMap()
            for (item in pack.unit.items) {
                val existing = updated[item.id] ?: ItemTransferState(item)
                updated[item.id] = existing.copy(phase = ItemPhase.Streaming)
            }
            _state.value = st.copy(
                phase = SessionPhase.TransferringItem,
                currentItemIndex = pack.unit.startItemIndex,
                itemStates = updated,
                lastActivityMonotonicMs = now
            )
        }

        val lastProgressEmitNanos = java.util.concurrent.atomic.AtomicLong(0L)
        val writerJob = launchTracked(ioDispatcher) {
            try {
                val result = GlidePackStreamCodec.writePackStream(
                    items = pack.unit.items,
                    openSource = { item ->
                        val handle = sourceMap[item.id]
                            ?: throw java.io.FileNotFoundException("Source handle missing for ${item.name}")
                        sourceAccess.openSource(handle)
                    },
                    output = pack.pipe.outputStream,
                    onProgress = { idx, _, payloadSoFar ->
                        val tNow = System.nanoTime()
                        val prev = lastProgressEmitNanos.get()
                        if (tNow - prev >= 100_000_000L && lastProgressEmitNanos.compareAndSet(prev, tNow)) {
                            updatePackTransferProgress(pack.unit.startItemIndex, pack.unit.items, idx, payloadSoFar)
                        }
                    }
                )
                pack.writeResult = result
                pack.writeResultDeferred.complete(result)
                pack.pipe.closeWriter(null)
            } catch (e: kotlinx.coroutines.CancellationException) {
                pack.writeResultDeferred.cancel(e)
                pack.pipe.closeWriter(e)
                throw e
            } catch (e: Throwable) {
                pack.writeResultDeferred.completeExceptionally(e)
                pack.pipe.closeWriter(e)
            }
        }
        pack.writerJob = writerJob

        val sendJob = launchTracked(ioDispatcher) {
            try {
                transport.sendStream(peerId, pack.bulkRef).collect { progress ->
                    if (progress.isComplete) {
                        pack.transportSuccess = true
                    }
                }
                val writeResult = pack.writeResultDeferred.await()
                pack.hashingStream.proveEof()
                if (pack.hashingStream.bytesRead != pack.unit.packedStreamBytes ||
                    pack.hashingStream.sha256Digest != writeResult.packDigest
                ) {
                    throw PackIntegrityException("Packed stream digest or byte count mismatch on sender")
                }
                pack.streamEof = true
                maybeFinalizeSenderPack(pack, clock())
            } catch (e: kotlinx.coroutines.CancellationException) {
                throw e
            } catch (e: Throwable) {
                if (!_state.value.isTerminal) {
                    val failure = mapSenderPackFailure(e)
                    dispatch(ReducerEvent.TransportFailure(failure, clock()))
                }
            } finally {
                try { pack.hashingStream.close() } catch (_: Exception) {}
                pack.pipe.closeReader()
            }
        }
        pack.sendJob = sendJob
    }

    private suspend fun maybeFinalizeSenderPack(pack: ActiveSenderPack, now: Long) {
        val batch: TransferBatch
        val writeResult: PackWriteResult
        val shouldSend: Boolean
        mutex.withLock {
            val st = _state.value
            if (st.isTerminal || activeSenderPack !== pack || !pack.streamEof || !pack.transportSuccess || pack.packEndSent) {
                return
            }
            val b = st.batch ?: return
            val wr = pack.writeResult ?: return
            pack.packEndSent = true
            batch = b
            writeResult = wr
            val updated = st.itemStates.toMutableMap()
            for (item in pack.unit.items) {
                val existing = updated[item.id] ?: ItemTransferState(item)
                updated[item.id] = existing.copy(
                    phase = ItemPhase.Verifying,
                    transferredBytes = item.sizeBytes,
                    actualDigest = wr.itemDigests[item.id]
                )
            }
            _state.value = st.copy(
                phase = SessionPhase.VerifyingItem,
                currentItemIndex = pack.unit.startItemIndex + pack.unit.items.lastIndex,
                itemStates = updated,
                lastActivityMonotonicMs = now
            )
            shouldSend = true
        }
        if (shouldSend) {
            sendSessionControl(
                MessageTypes.PACK_END,
                ProtocolCodec.encodeBody(
                    PackEndBody(
                        batchId = batch.id,
                        packId = pack.packId,
                        actualStreamBytes = dev.glide.core.protocol.DecimalByteCount.serialize(writeResult.actualStreamBytes),
                        sha256 = writeResult.packDigest
                    )
                ),
                null
            )
        }
    }

    private suspend fun handlePackResult(result: PackResultBody, now: Long) {
        if (role != DeviceRole.Sender) return
        val batch = _state.value.batch ?: return
        val pack = activeSenderPack ?: return
        if (result.batchId != batch.id || result.packId != pack.packId) {
            dispatch(
                ReducerEvent.TransportFailure(
                    TransferFailure.ProtocolOrder("PACK_RESULT did not match active pack"),
                    now
                )
            )
            return
        }

        if (result.status == "verified") {
            val writeResult = pack.writeResult ?: run {
                dispatch(ReducerEvent.TransportFailure(TransferFailure.ProtocolOrder("PACK_RESULT arrived before pack finished streaming"), now))
                return
            }
            val expectedPayloadBytes = pack.unit.items.sumOf { it.sizeBytes }
            if (result.verifiedCount != pack.unit.itemCount ||
                result.totalVerifiedBytes != dev.glide.core.protocol.DecimalByteCount.serialize(expectedPayloadBytes) ||
                result.sha256 != writeResult.packDigest
            ) {
                dispatch(
                    ReducerEvent.TransportFailure(
                        TransferFailure.IntegrityMismatch(writeResult.packDigest, result.sha256 ?: Sha256Digest("0".repeat(64))),
                        now
                    )
                )
                return
            }

            synchronized(packStateLock) {
                if (activeSenderPack === pack) activeSenderPack = null
            }
            mutex.withLock {
                val st = _state.value
                val updated = st.itemStates.toMutableMap()
                for (item in pack.unit.items) {
                    val existing = updated[item.id] ?: ItemTransferState(item)
                    updated[item.id] = existing.copy(
                        phase = ItemPhase.Verified,
                        transferredBytes = item.sizeBytes,
                        actualDigest = writeResult.itemDigests[item.id]
                    )
                }
                _state.value = st.copy(
                    itemStates = updated,
                    lastActivityMonotonicMs = now
                )
            }
            for (item in pack.unit.items) {
                historyStore?.updateItemOutcome(item.id, "Verified", item.sizeBytes, writeResult.itemDigests[item.id])
            }
            senderUnitIndex++
            if (senderUnitIndex >= senderUnits.size) {
                mutex.withLock {
                    _state.value = _state.value.copy(
                        phase = SessionPhase.AwaitingReceipt,
                        lastActivityMonotonicMs = now
                    )
                }
                sendSessionControl(MessageTypes.BATCH_END, ProtocolCodec.encodeBody(BatchEndBody(batch.id)), null)
            } else {
                startCurrentSenderUnit(now)
            }
        } else {
            synchronized(packStateLock) {
                if (activeSenderPack === pack) activeSenderPack = null
            }
            val failure = when (result.code) {
                WireErrorCodes.INTEGRITY_MISMATCH -> TransferFailure.IntegrityMismatch(
                    expected = pack.writeResult?.packDigest ?: Sha256Digest("0".repeat(64)),
                    actual = Sha256Digest("0".repeat(64))
                )
                WireErrorCodes.INSUFFICIENT_STORAGE -> TransferFailure.InsufficientStorage(pack.unit.packedStreamBytes, 0L)
                WireErrorCodes.DESTINATION_UNAVAILABLE -> TransferFailure.DestinationUnavailable()
                WireErrorCodes.TRANSFER_INTERRUPTED -> TransferFailure.TransferInterrupted("Receiver reported interrupted package")
                else -> TransferFailure.WriteFailure(result.code ?: "Package transfer failed on receiver")
            }
            dispatch(ReducerEvent.TransportFailure(failure, now))
        }
    }

    private suspend fun handlePackStart(start: PackStartBody, now: Long) {
        if (role != DeviceRole.Receiver) return
        val st = _state.value
        val batch = st.batch
        if (!isPackV1Negotiated() ||
            batch == null ||
            start.batchId != batch.id ||
            (st.phase != SessionPhase.PreparingItem && st.phase != SessionPhase.TransferringItem) ||
            activeReceiverPack != null ||
            start.startItemIndex != st.currentItemIndex ||
            start.startItemIndex + start.itemCount > batch.items.size
        ) {
            dispatch(
                ReducerEvent.TransportFailure(
                    TransferFailure.ProtocolOrder("Invalid PACK_START for current session state"),
                    now
                )
            )
            return
        }

        val slice = batch.items.subList(start.startItemIndex, start.startItemIndex + start.itemCount)
        val expectedBytes = GlidePackStreamCodec.expectedPackedBytes(slice)
        val declaredBytes = dev.glide.core.protocol.DecimalByteCount.parse(start.packedStreamBytes)
        if (declaredBytes != expectedBytes) {
            dispatch(
                ReducerEvent.TransportFailure(
                    TransferFailure.ProtocolOrder("PACK_START packedStreamBytes $declaredBytes != expected $expectedBytes"),
                    now
                )
            )
            return
        }

        val pack = ActiveReceiverPack(
            packId = start.packId,
            bulkRef = start.bulkRef,
            startItemIndex = start.startItemIndex,
            items = slice.toList(),
            packedStreamBytes = expectedBytes
        )
        synchronized(packStateLock) {
            activeReceiverPack = pack
        }
        transport.registerExpectedStream(
            StreamExpectation(
                sessionId = sessionId,
                itemId = ItemId(start.packId),
                bulkRef = start.bulkRef,
                sizeBytes = expectedBytes
            )
        )
        mutex.withLock {
            if (_state.value.isTerminal) return
            val cur = _state.value
            val updated = cur.itemStates.toMutableMap()
            for (item in slice) {
                val existing = updated[item.id] ?: ItemTransferState(item)
                updated[item.id] = existing.copy(phase = ItemPhase.Preparing, bulkRef = start.bulkRef)
            }
            _state.value = cur.copy(
                phase = SessionPhase.TransferringItem,
                currentItemIndex = start.startItemIndex,
                itemStates = updated,
                lastActivityMonotonicMs = now
            )
        }
        sendSessionControl(
            MessageTypes.PACK_READY,
            ProtocolCodec.encodeBody(PackReadyBody(batch.id, start.packId)),
            null
        )
    }

    private suspend fun handlePackEnd(end: PackEndBody, now: Long) {
        if (role != DeviceRole.Receiver) return
        val batch = _state.value.batch ?: return
        val pack = activeReceiverPack ?: return
        if (end.batchId != batch.id || end.packId != pack.packId) {
            dispatch(
                ReducerEvent.TransportFailure(
                    TransferFailure.ProtocolOrder("PACK_END did not match active pack"),
                    now
                )
            )
            return
        }
        pack.packEndDeferred.complete(end)
    }

    private suspend fun receivePackStream(
        incoming: dev.glide.core.ports.IncomingStream,
        pack: ActiveReceiverPack
    ) {
        val batch = _state.value.batch ?: run {
            try { incoming.stream.close() } catch (_: Exception) {}
            return
        }
        val commitChannel = Channel<PendingPackCommit>(capacity = 4)
        val firstCommitError = java.util.concurrent.atomic.AtomicReference<Throwable?>(null)
        val verifiedDigests = ConcurrentHashMap<ItemId, Sha256Digest>()
        val committedCount = java.util.concurrent.atomic.AtomicInteger(0)
        val committedBytes = java.util.concurrent.atomic.AtomicLong(0L)
        val lastProgressEmitNanos = java.util.concurrent.atomic.AtomicLong(0L)

        val commitWorker = launchTracked(ioDispatcher) {
            for (pending in commitChannel) {
                try {
                    val committed = receiveStore.commitVerified(pending.staging, pending.digest)
                    _committedFiles.add(committed)
                    _committedItemFiles[pending.item.id] = committed
                    lastCommittedFileHandle = committed
                    stagingHandles.remove(pending.item.id)
                    pack.pendingStagings.remove(pending.item.id)
                    committedCount.incrementAndGet()
                    committedBytes.addAndGet(pending.actualBytes)
                    if (isTrueResumeNegotiated() && pending.item.digest != null) {
                        try {
                            recordResumeBatchCommit?.invoke(sessionId, pending.item.id, pending.actualBytes, pending.digest)
                        } catch (ce: kotlinx.coroutines.CancellationException) {
                            throw ce
                        } catch (_: Exception) {}
                    }
                    historyStore?.updateItemOutcome(pending.item.id, "Verified", pending.actualBytes, pending.digest)
                    if (isTrueResumeNegotiated() && itemHasResumeMetadata(pending.item)) {
                        try {
                            purgeResumeItemAuthority?.invoke(sessionId, pending.item.id)
                        } catch (_: Exception) {}
                    }
                } catch (ce: kotlinx.coroutines.CancellationException) {
                    throw ce
                } catch (err: Throwable) {
                    firstCommitError.compareAndSet(null, err)
                    stagingHandles.remove(pending.item.id)
                    pack.pendingStagings.remove(pending.item.id)
                    try { receiveStore.discardStaging(pending.staging) } catch (_: Exception) {}
                    commitChannel.close(err)
                    break
                }
            }
        }

        try {
            val readResult = GlidePackStreamCodec.demuxPackStream(
                input = incoming.stream,
                expectedItems = pack.items,
                openEntryStaging = { item ->
                    firstCommitError.get()?.let { throw it }
                    val staging = receiveStore.prepareStaging(
                        sessionId = sessionId,
                        itemId = item.id,
                        expectedBytes = item.sizeBytes,
                        displayName = item.name,
                        mimeType = item.mimeType,
                        relativePath = item.relativePath
                    )
                    stagingHandles[item.id] = staging
                    pack.pendingStagings[item.id] = staging
                    receiveStore.openStagingOutput(staging)
                },
                onEntryVerified = { idx, item, actualBytes, digest ->
                    val staging = pack.pendingStagings[item.id]
                        ?: throw IllegalStateException("Staging handle missing for ${item.name}")
                    receiveStore.recordVerifiedStagingDigest(staging, digest)
                    verifiedDigests[item.id] = digest
                    firstCommitError.get()?.let { throw it }
                    commitChannel.send(PendingPackCommit(idx, item, actualBytes, digest, staging))
                },
                onEntryFailed = { _, item, _ ->
                    val staging = pack.pendingStagings.remove(item.id)
                    stagingHandles.remove(item.id)
                    if (staging != null) {
                        try { receiveStore.discardStaging(staging) } catch (_: Exception) {}
                    }
                },
                onProgress = { idx, _, payloadSoFar ->
                    val tNow = System.nanoTime()
                    val prev = lastProgressEmitNanos.get()
                    if (tNow - prev >= 100_000_000L && lastProgressEmitNanos.compareAndSet(prev, tNow)) {
                        updatePackTransferProgress(pack.startItemIndex, pack.items, idx, payloadSoFar)
                    }
                }
            )

            mutex.withLock {
                if (!_state.value.isTerminal) {
                    val cur = _state.value
                    val updated = cur.itemStates.toMutableMap()
                    for (item in pack.items) {
                        val existing = updated[item.id] ?: ItemTransferState(item)
                        updated[item.id] = existing.copy(
                            phase = ItemPhase.Verifying,
                            transferredBytes = item.sizeBytes,
                            actualDigest = verifiedDigests[item.id]
                        )
                    }
                    _state.value = cur.copy(
                        phase = SessionPhase.VerifyingItem,
                        currentItemIndex = pack.startItemIndex + pack.items.lastIndex,
                        itemStates = updated,
                        lastActivityMonotonicMs = clock()
                    )
                }
            }

            commitChannel.close()
            commitWorker.join()
            firstCommitError.get()?.let { throw it }

            val packEnd = withTimeout(30_000L) { pack.packEndDeferred.await() }
            if (packEnd.actualStreamBytes != dev.glide.core.protocol.DecimalByteCount.serialize(readResult.actualStreamBytes) ||
                readResult.actualStreamBytes != pack.packedStreamBytes ||
                packEnd.sha256 != readResult.packDigest
            ) {
                throw PackIntegrityException("PACK_END digest or byte count mismatch")
            }

            synchronized(packStateLock) {
                if (activeReceiverPack === pack) activeReceiverPack = null
            }
            val nextStartIndex = pack.startItemIndex + pack.items.size
            val isLastUnit = nextStartIndex >= batch.items.size
            mutex.withLock {
                if (!_state.value.isTerminal) {
                    val cur = _state.value
                    val updated = cur.itemStates.toMutableMap()
                    for (item in pack.items) {
                        val existing = updated[item.id] ?: ItemTransferState(item)
                        updated[item.id] = existing.copy(
                            phase = ItemPhase.Verified,
                            transferredBytes = item.sizeBytes,
                            actualDigest = verifiedDigests[item.id]
                        )
                    }
                    _state.value = cur.copy(
                        phase = if (isLastUnit) SessionPhase.AwaitingReceipt else SessionPhase.PreparingItem,
                        currentItemIndex = if (isLastUnit) pack.startItemIndex + pack.items.lastIndex else nextStartIndex,
                        itemStates = updated,
                        lastActivityMonotonicMs = clock()
                    )
                }
            }

            sendSessionControl(
                MessageTypes.PACK_RESULT,
                ProtocolCodec.encodeBody(
                    PackResultBody(
                        batchId = batch.id,
                        packId = pack.packId,
                        status = "verified",
                        verifiedCount = readResult.verifiedCount,
                        totalVerifiedBytes = dev.glide.core.protocol.DecimalByteCount.serialize(readResult.totalVerifiedBytes),
                        sha256 = readResult.packDigest
                    )
                ),
                null
            )
        } catch (ce: kotlinx.coroutines.CancellationException) {
            commitChannel.close()
            commitWorker.cancel()
            cleanupUncommittedPackStagings(pack)
            throw ce
        } catch (e: Throwable) {
            if (e is PackIntegrityException) {
                commitChannel.close()
                commitWorker.cancel()
                try { commitWorker.join() } catch (_: Exception) {}
            } else {
                // Preserve already-verified queued commits on transport disconnect or pause.
                commitChannel.close()
                try { commitWorker.join() } catch (_: Exception) {}
            }
            cleanupUncommittedPackStagings(pack)
            synchronized(packStateLock) {
                if (activeReceiverPack === pack) activeReceiverPack = null
            }
            val failure = when {
                e is PackIntegrityException -> TransferFailure.IntegrityMismatch(
                    Sha256Digest("0".repeat(64)),
                    Sha256Digest("0".repeat(64))
                )
                e is dev.glide.core.ports.ReceiveStoreException -> e.failure
                e.isOutOfSpaceError() -> TransferFailure.InsufficientStorage(pack.packedStreamBytes, 0L)
                isResumableBatchActive() && e is java.io.IOException ->
                    TransferFailure.TransferInterrupted("Receive pack interrupted: ${e.message}")
                else -> TransferFailure.WriteFailure("Receive pack failed: ${e.message}")
            }
            try {
                if (!_state.value.isTerminal) {
                    sendSessionControl(
                        MessageTypes.PACK_RESULT,
                        ProtocolCodec.encodeBody(
                            PackResultBody(
                                batchId = batch.id,
                                packId = pack.packId,
                                status = "failed",
                                verifiedCount = committedCount.get(),
                                totalVerifiedBytes = dev.glide.core.protocol.DecimalByteCount.serialize(committedBytes.get()),
                                code = failure.code
                            )
                        ),
                        null
                    )
                }
            } catch (_: Exception) {}
            if (!_state.value.isTerminal) {
                dispatch(ReducerEvent.TransportFailure(failure, clock()))
            }
        } finally {
            try { incoming.stream.close() } catch (_: Exception) {}
        }
    }

    private suspend fun cleanupUncommittedPackStagings(pack: ActiveReceiverPack) {
        val handles = synchronized(pack.pendingStagings) {
            val list = pack.pendingStagings.entries.toList()
            pack.pendingStagings.clear()
            list
        }
        for ((itemId, handle) in handles) {
            stagingHandles.remove(itemId)
            try { receiveStore.discardStaging(handle) } catch (_: Exception) {}
        }
    }

    private fun mapSenderPackFailure(error: Throwable): TransferFailure {
        var cur: Throwable? = error
        while (cur != null) {
            if (cur is java.io.FileNotFoundException) {
                return TransferFailure.SourceUnavailable("Source file unavailable: ${cur.message}")
            }
            if (cur is PackIntegrityException) {
                return TransferFailure.IntegrityMismatch(
                    Sha256Digest("0".repeat(64)),
                    Sha256Digest("0".repeat(64))
                )
            }
            cur = cur.cause
        }
        return when {
            isResumableBatchActive() && (error is java.io.IOException || error is java.io.EOFException) ->
                TransferFailure.TransferInterrupted("Transfer interrupted: ${error.message}")
            error is java.io.EOFException || error is java.io.IOException || error is IllegalStateException ->
                TransferFailure.ReadFailure("Stream read failed: ${error.message}")
            else ->
                TransferFailure.TransferInterrupted("Stream transfer failed: ${error.message}")
        }
    }

    private fun updatePackTransferProgress(
        startItemIndex: Int,
        packItems: List<TransferItem>,
        currentLocalIndex: Int,
        packPayloadBytesSoFar: Long
    ) {
        val cur = _state.value
        if (cur.isTerminal || cur.phase != SessionPhase.TransferringItem) return
        var remaining = packPayloadBytesSoFar
        val updated = cur.itemStates.toMutableMap()
        for (i in 0..currentLocalIndex.coerceAtMost(packItems.lastIndex)) {
            val item = packItems[i]
            val itemBytes = minOf(item.sizeBytes, remaining.coerceAtLeast(0L))
            remaining -= itemBytes
            val existing = updated[item.id] ?: ItemTransferState(item)
            if (existing.phase != ItemPhase.Verified) {
                updated[item.id] = existing.copy(
                    phase = ItemPhase.Streaming,
                    transferredBytes = maxOf(existing.transferredBytes, itemBytes)
                )
            }
        }
        _state.value = cur.copy(
            currentItemIndex = startItemIndex + currentLocalIndex.coerceAtMost(packItems.lastIndex),
            itemStates = updated,
            lastActivityMonotonicMs = clock()
        )
    }

    private suspend fun observeIncomingStreams() {
        transport.observeIncomingStream().collect { incoming ->
            if (incoming.peerId != peerId) {
                try { incoming.stream.close() } catch (_: Exception) {}
                return@collect
            }

            val resumeStart =
                pendingReceiverResumeStreamStart
            val resumeBulkRef =
                pendingResumeStreamBulkRef
            if (resumeStart != null &&
                resumeBulkRef != null &&
                incoming.bulkRef ==
                    resumeBulkRef &&
                resumeReconnectPlan is
                    ResumeReconnectPlan
                        .Receiver
            ) {
                launchTracked(
                    ioDispatcher
                ) {
                    receiveResumeRemainder(
                        incoming,
                        resumeStart
                    )
                }
                return@collect
            }

            val receiverPack = activeReceiverPack
            if (receiverPack != null && incoming.bulkRef == receiverPack.bulkRef) {
                val job = launchTracked(ioDispatcher) {
                    receivePackStream(incoming, receiverPack)
                }
                receiverPack.job = job
                return@collect
            }

            launchTracked(ioDispatcher) {
                // If coordinator is already terminal, close stream immediately (LAN-001)
                if (_state.value.isTerminal) {
                    try { incoming.stream.close() } catch (_: Exception) {}
                    return@launchTracked
                }

                // Security check T04/T07/T17: Strict consent ordering
                val curPhase = _state.value.phase
                if (curPhase != SessionPhase.PreparingItem && curPhase != SessionPhase.TransferringItem) {
                    try { incoming.stream.close() } catch (_: Exception) {}
                    dispatch(
                        ReducerEvent.TransportFailure(
                            TransferFailure.ProtocolOrder("Stream packet received before explicit offer acceptance (phase: $curPhase)"),
                            clock()
                        )
                    )
                    return@launchTracked
                }

                // LAN-001: Exact bulkRef match required; never fall back to currentItemState
                val curItem = _state.value.itemStates.values.firstOrNull { it.bulkRef == incoming.bulkRef }
                if (curItem == null) {
                    try { incoming.stream.close() } catch (_: Exception) {}
                    dispatch(
                        ReducerEvent.TransportFailure(
                            TransferFailure.ProtocolOrder("Unknown incoming stream bulkRef ${incoming.bulkRef.value}"),
                            clock()
                        )
                    )
                    return@launchTracked
                }

                // LAN-001: Check for stale or inactive bulkRef
                val activeItem = _state.value.currentItemState
                if (curItem.phase.isTerminal || activeItem?.item?.id != curItem.item.id) {
                    try { incoming.stream.close() } catch (_: Exception) {}
                    dispatch(
                        ReducerEvent.TransportFailure(
                            TransferFailure.ProtocolOrder("Stale or inactive bulkRef ${incoming.bulkRef.value} for item ${curItem.item.id.value}"),
                            clock()
                        )
                    )
                    return@launchTracked
                }

                val staging = stagingHandles[curItem.item.id] ?: currentStagingHandle

                if (staging == null) {
                    try { incoming.stream.close() } catch (_: Exception) {}
                    dispatch(
                        ReducerEvent.TransportFailure(
                            TransferFailure.DestinationUnavailable("Staging storage unavailable for item ${curItem.item.id}"),
                            clock()
                        )
                    )
                    return@launchTracked
                }

                try {
                    val sampler = StreamProgressSampler(
                        clock = clock,
                        onSample = { bytesRead ->
                            launchTracked {
                                dispatch(ReducerEvent.StreamProgress(curItem.item.id, bytesRead, clock()))
                            }
                        }
                    )
                    val resumeEnabled =
                        isTrueResumeNegotiated() &&
                            itemHasResumeMetadata(
                                curItem.item
                            )

                    val hashResult = if (resumeEnabled) {
                        val chunkSize =
                            curItem.item.resumeChunkSize
                                ?: throw ResumeJournalException("Resume chunk size is missing")
                        val contiguousOpener = openReceiverResumeStream
                        val contiguousPromoter = promoteReceiverResumeToStaging
                        if (contiguousOpener != null && contiguousPromoter != null) {
                            val resumeStream = contiguousOpener.invoke(sessionId, curItem.item.id)
                                ?: throw ResumeJournalException("Contiguous receiver resume stream is unavailable")
                            val result = resumeStream.use { stream ->
                                val res = StreamHasher.copyAndHashPipelinedWithChunkDigests(
                                    inputStream = incoming.stream,
                                    outputStream = stream.outputStream,
                                    expectedBytes = curItem.item.sizeBytes,
                                    chunkSize = chunkSize,
                                    onChunkPersisted = { chunkIndex, chunkBytes, chunkSha256Hex ->
                                        val recorded = stream.recordVerifiedChunk(chunkIndex, chunkBytes, chunkSha256Hex)
                                        if (!recorded) {
                                            throw ResumeJournalException(
                                                "Durable resume journal rejected chunk $chunkIndex"
                                            )
                                        }
                                    },
                                    onProgress = { bytesRead ->
                                        sampler.onBytesRead(bytesRead)
                                    }
                                )
                                stream.flushCheckpoint()
                                res
                            }
                            if (!contiguousPromoter.invoke(sessionId, curItem.item.id, staging)) {
                                throw ResumeJournalException("Failed to promote verified resume payload to staging")
                            }
                            receiveStore.recordVerifiedStagingDigest(staging, result.digest)
                            result
                        } else {
                            receiveStore.openStagingOutput(staging).use { out ->
                                val recorder =
                                    recordReceiverResumeChunk
                                        ?: throw ResumeJournalException(
                                            "Receiver resume chunk authority is unavailable"
                                        )
                                val res = StreamHasher.copyAndHashWithChunks(
                                    inputStream = incoming.stream,
                                    outputStream = out,
                                    expectedBytes = curItem.item.sizeBytes,
                                    chunkSize = chunkSize,
                                    onChunk = { chunkIndex, chunkData ->
                                        val recorded = recorder(
                                            sessionId,
                                            curItem.item.id,
                                            chunkIndex,
                                            chunkData
                                        )
                                        if (!recorded) {
                                            throw ResumeJournalException(
                                                "Durable resume journal rejected chunk $chunkIndex"
                                            )
                                        }
                                    },
                                    onProgress = { bytesRead ->
                                        sampler.onBytesRead(bytesRead)
                                    }
                                )
                                receiveStore.recordVerifiedStagingDigest(staging, res.digest)
                                res
                            }
                        }
                    } else {
                        receiveStore.openStagingOutput(staging).use { out ->
                            StreamHasher.copyAndHash(
                                inputStream = incoming.stream,
                                outputStream = out,
                                expectedBytes = curItem.item.sizeBytes,
                                onProgress = { bytesRead ->
                                    sampler.onBytesRead(bytesRead)
                                }
                            )
                        }.also { res ->
                            receiveStore.recordVerifiedStagingDigest(staging, res.digest)
                        }
                    }
                    sampler.onComplete(hashResult.sizeBytes)
                    dispatch(ReducerEvent.StreamEof(curItem.item.id, hashResult.sizeBytes, hashResult.digest, clock()))
                } catch (e: kotlinx.coroutines.CancellationException) {
                    throw e
                } catch (
                    e: ResumeJournalException
                ) {
                    dispatch(
                        ReducerEvent.TransportFailure(
                            TransferFailure
                                .WriteFailure(
                                    "Receive resume journal failed: ${e.message}"
                                ),
                            clock()
                        )
                    )
                } catch (e: IllegalStateException) {
                    dispatch(ReducerEvent.TransportFailure(TransferFailure.LimitExceeded("Receive stream limit exceeded: ${e.message}"), clock()))
                } catch (e: Exception) {
                    val failure = when {
                        e is dev.glide.core.ports.ReceiveStoreException -> e.failure
                        e.isOutOfSpaceError() ->
                            TransferFailure.InsufficientStorage(curItem.item.sizeBytes, 0L)
                        isResumableBatchActive() && e is java.io.IOException ->
                            TransferFailure.TransferInterrupted("Receive stream interrupted: ${e.message}")
                        else ->
                            TransferFailure.WriteFailure("Receive stream failed: ${e.message}")
                    }
                    dispatch(ReducerEvent.TransportFailure(failure, clock()))
                } finally {
                    try { incoming.stream.close() } catch (_: Exception) {}
                }
            }
        }
    }

    private suspend fun receiveResumeRemainder(
        incoming: dev.glide.core.ports.IncomingStream,
        start: ResumeStreamStartDto
    ) {
        val accepted =
            _resumeReconnectState.value
                as? ResumeReconnectState
                    .ReceiverAccepted
                ?: run {
                    try {
                        incoming.stream.close()
                    } catch (_: Exception) {
                    }
                    return
                }
        val recorder = recordReceiverResumeChunk
        val contiguousOpener = openReceiverResumeStream
        if (recorder == null && contiguousOpener == null) {
            try {
                incoming.stream.close()
            } catch (_: Exception) {
            }
            _resumeReconnectState.value = ResumeReconnectState.Failed(WireErrorCodes.WRITE_FAILURE)
            return
        }
        val finalizer =
            finalizeReceiverResumeItem
                ?: run {
                    try {
                        incoming.stream.close()
                    } catch (_: Exception) {
                    }
                    _resumeReconnectState.value =
                        ResumeReconnectState
                            .Failed(
                                WireErrorCodes
                                    .WRITE_FAILURE
                            )
                    return
                }

        val remaining =
            dev.glide.core.protocol
                .DecimalByteCount
                .parse(
                    start.remainingBytes
                )

        try {
            try {
                reportResumedBytes(accepted.itemId, accepted.startByteOffset, force = true)
                val resumeStream = contiguousOpener?.invoke(accepted.originalSessionId, accepted.itemId)
                if (resumeStream != null) {
                    resumeStream.use { stream ->
                        StreamHasher.copyAndHashPipelinedWithChunkDigests(
                            inputStream = incoming.stream,
                            outputStream = stream.outputStream,
                            expectedBytes = remaining,
                            chunkSize = start.chunkSize,
                            startChunkIndex = start.startChunkIndex,
                            onChunkPersisted = { chunkIndex, chunkBytes, chunkSha256Hex ->
                                val recorded = stream.recordVerifiedChunk(chunkIndex, chunkBytes, chunkSha256Hex)
                                if (!recorded) {
                                    throw ResumeJournalException(
                                        "Resume chunk could not atomically advance the durable journal"
                                    )
                                }
                                reportResumedBytes(accepted.itemId, chunkIndex * start.chunkSize + chunkBytes)
                            }
                        )
                        stream.flushCheckpoint()
                    }
                } else {
                    val activeRecorder = recorder
                        ?: throw ResumeJournalException("Resume chunk recorder unavailable")
                    StreamHasher.copyAndHashWithChunks(
                        inputStream = incoming.stream,
                        outputStream = null,
                        expectedBytes = remaining,
                        chunkSize = start.chunkSize,
                        startChunkIndex = start.startChunkIndex,
                        onChunk = { chunkIndex, chunkData ->
                            val recorded = activeRecorder(
                                accepted.originalSessionId,
                                accepted.itemId,
                                chunkIndex,
                                chunkData
                            )
                            if (!recorded) {
                                throw ResumeJournalException(
                                    "Resume chunk could not atomically advance the durable journal"
                                )
                            }
                            reportResumedBytes(accepted.itemId, chunkIndex * start.chunkSize + chunkData.size)
                        }
                    )
                }
            } catch (error: kotlinx.coroutines.CancellationException) {
                throw error
            } catch (error: ResumeJournalException) {
                val result = ResumeResultDto(
                    profile = dev.glide.core.protocol.IdentityResumeTranscript.RESUME_PROFILE,
                    requestMessageId = accepted.requestMessageId,
                    originalSessionId = accepted.originalSessionId.value,
                    itemId = accepted.itemId.value,
                    status = "failed",
                    code = WireErrorCodes.WRITE_FAILURE
                )
                try {
                    sendHandshakeControl(MessageTypes.RESUME_RESULT, ProtocolCodec.encodeBody(result))
                } catch (_: Exception) {
                }
                _resumeReconnectState.value = ResumeReconnectState.Failed(WireErrorCodes.WRITE_FAILURE)
                if (resumeBatch != null && !_state.value.isTerminal) {
                    dispatch(
                        ReducerEvent.TransportFailure(
                            TransferFailure.WriteFailure("Resume journal failed: ${error.message}"),
                            clock()
                        )
                    )
                }
                return
            } catch (error: Exception) {
                if (error.isOutOfSpaceError()) {
                    val result = ResumeResultDto(
                        profile = dev.glide.core.protocol.IdentityResumeTranscript.RESUME_PROFILE,
                        requestMessageId = accepted.requestMessageId,
                        originalSessionId = accepted.originalSessionId.value,
                        itemId = accepted.itemId.value,
                        status = "failed",
                        code = WireErrorCodes.INSUFFICIENT_STORAGE
                    )
                    try {
                        sendHandshakeControl(MessageTypes.RESUME_RESULT, ProtocolCodec.encodeBody(result))
                    } catch (_: Exception) {
                    }
                    _resumeReconnectState.value = ResumeReconnectState.Failed(WireErrorCodes.INSUFFICIENT_STORAGE)
                    if (resumeBatch != null && !_state.value.isTerminal) {
                        dispatch(
                            ReducerEvent.TransportFailure(
                                TransferFailure.InsufficientStorage(accepted.totalSizeBytes, 0L),
                                clock()
                            )
                        )
                    }
                    return
                }
                _resumeReconnectState.value = ResumeReconnectState.Failed(WireErrorCodes.TRANSFER_INTERRUPTED)
                if (resumeBatch != null && !_state.value.isTerminal) {
                    dispatch(
                        ReducerEvent.TransportFailure(
                            TransferFailure.TransferInterrupted(
                                "Resumed receive interrupted: ${error.message ?: "connection closed"}"
                            ),
                            clock()
                        )
                    )
                }
                return
            }

            if (resumeBatch != null) {
                mutex.withLock {
                    if (!_state.value.isTerminal) {
                        _state.value = _state.value.copy(phase = SessionPhase.VerifyingItem)
                    }
                }
            }
            val committed =
                finalizer(
                    sessionId,
                    accepted
                        .originalSessionId,
                    accepted.itemId,
                    start
                        .wholeFileSha256Hex
                )
            _committedFiles.add(
                committed
            )
            _committedItemFiles[
                accepted.itemId
            ] = committed
            lastCommittedFileHandle =
                committed

            val result =
                ResumeResultDto(
                    profile =
                        dev.glide.core.protocol
                            .IdentityResumeTranscript
                            .RESUME_PROFILE,
                    requestMessageId =
                        accepted
                            .requestMessageId,
                    originalSessionId =
                        accepted
                            .originalSessionId
                            .value,
                    itemId =
                        accepted.itemId.value,
                    status = "verified",
                    sizeBytes =
                        dev.glide.core.protocol
                            .DecimalByteCount
                            .serialize(
                                accepted
                                    .totalSizeBytes
                            ),
                    sha256 =
                        start
                            .wholeFileSha256Hex
                )
            if (resumeBatch != null) {
                recordResumeBatchCommit?.invoke(accepted.originalSessionId, accepted.itemId,
                    accepted.totalSizeBytes, dev.glide.core.domain.Sha256Digest(start.wholeFileSha256Hex))
                advanceResumeBatchItem(startReceiver = false)
            }
            sendHandshakeControl(
                MessageTypes.RESUME_RESULT,
                ProtocolCodec.encodeBody(
                    result
                )
            )

            pendingReceiverResumeStreamStart =
                null
            pendingResumeStreamBulkRef =
                null
            if (resumeBatch != null) {
                startCurrentResumeItem()
                return
            }
            _resumeReconnectState.value =
                ResumeReconnectState
                    .Verified(
                        originalSessionId =
                            accepted
                                .originalSessionId,
                        itemId =
                            accepted.itemId,
                        sizeBytes =
                            accepted
                                .totalSizeBytes,
                        sha256Hex =
                            start
                                .wholeFileSha256Hex
                    )
        } catch (error: kotlinx.coroutines.CancellationException) {
            throw error
        } catch (
            error: Exception
        ) {
            val (code, mappedFailure) = when {
                error is dev.glide.core.ports.ReceiveStoreException ->
                    error.failure.code to error.failure
                error.isOutOfSpaceError() ->
                    WireErrorCodes.INSUFFICIENT_STORAGE to TransferFailure.InsufficientStorage(accepted.totalSizeBytes, 0L)
                error is java.io.IOException ->
                    WireErrorCodes.WRITE_FAILURE to TransferFailure.WriteFailure("Could not finalize resumed item: ${error.message ?: "storage error"}")
                else ->
                    WireErrorCodes.INTEGRITY_MISMATCH to TransferFailure.IntegrityMismatch(
                        Sha256Digest(start.wholeFileSha256Hex),
                        Sha256Digest("0".repeat(64))
                    )
            }
            val result =
                ResumeResultDto(
                    profile =
                        dev.glide.core.protocol
                            .IdentityResumeTranscript
                            .RESUME_PROFILE,
                    requestMessageId =
                        accepted
                            .requestMessageId,
                    originalSessionId =
                        accepted
                            .originalSessionId
                            .value,
                    itemId =
                        accepted.itemId.value,
                    status = "failed",
                    code = code
                )
            try {
                sendHandshakeControl(
                    MessageTypes.RESUME_RESULT,
                    ProtocolCodec.encodeBody(
                        result
                    )
                )
            } catch (_: Exception) {
            }

            _resumeReconnectState.value =
                ResumeReconnectState
                    .Failed(code)
            if (resumeBatch != null && !_state.value.isTerminal) {
                dispatch(ReducerEvent.TransportFailure(mappedFailure, clock()))
            }
        } finally {
            try {
                incoming.stream.close()
            } catch (_: Exception) {
            }
        }
    }

    /**
     * A sender that has delivered every verified item but never receives the final BATCH_RESULT
     * would otherwise wait forever when the peer vanished without a clean socket close.
     * After [receiptTimeoutMs] the session settles as DeliveryUnconfirmed instead of hanging.
     */
    private suspend fun observeSenderReceiptWatchdog() {
        if (role != DeviceRole.Sender) return
        _state
            .map { it.phase == SessionPhase.AwaitingReceipt }
            .distinctUntilChanged()
            .collectLatest { awaitingReceipt ->
                if (!awaitingReceipt) return@collectLatest
                delay(receiptTimeoutMs)
                if (_state.value.phase == SessionPhase.AwaitingReceipt && !_state.value.isTerminal) {
                    // Dispatch outside collectLatest so transitioning out of AwaitingReceipt
                    // cannot self-cancel CloseTransportChannel or NotifyTerminalOutcome.
                    launchTracked {
                        if (_state.value.phase == SessionPhase.AwaitingReceipt && !_state.value.isTerminal) {
                            dispatch(ReducerEvent.Timeout(SessionPhase.AwaitingReceipt.name, clock()))
                        }
                    }
                }
            }
    }

    private suspend fun observeConnectionEvents() {
        transport.observeConnectionEvents().collect { event ->
            val now = clock()
            when (event) {
                is ConnectionEvent.Disconnected -> {
                    if (event.peerId == peerId && !_state.value.isTerminal && !resumeBatchFinalizing) {
                        dispatch(ReducerEvent.TransportFailure(TransferFailure.PeerLost("Peer disconnected"), now))
                    }
                }
                is ConnectionEvent.Failed -> {
                    if (event.peerId == peerId && !_state.value.isTerminal && !resumeBatchFinalizing) {
                        dispatch(ReducerEvent.TransportFailure(TransferFailure.TransferInterrupted("Connection failed: ${event.reason}"), now))
                    }
                }
                else -> {}
            }
        }
    }
}
