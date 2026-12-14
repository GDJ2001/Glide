package dev.glide.core.coordinator

import dev.glide.core.domain.BatchId
import dev.glide.core.domain.BulkRef
import dev.glide.core.domain.CommittedFileHandle
import dev.glide.core.domain.DeviceRole
import dev.glide.core.domain.ItemId
import dev.glide.core.domain.PeerId
import dev.glide.core.domain.SessionId
import dev.glide.core.domain.SourceHandle
import dev.glide.core.domain.TransferBatch
import dev.glide.core.domain.TransferFailure
import dev.glide.core.domain.TransferItem
import dev.glide.core.domain.TrustedPeerRecord
import dev.glide.core.fakes.FakeHistoryStore
import dev.glide.core.fakes.FakeReceiveStore
import dev.glide.core.fakes.FakeSourceAccess
import dev.glide.core.identity.PeerIdentityVerifier
import dev.glide.core.identity.PersistentIdentityStore
import dev.glide.core.identity.PersistentTrustManager
import dev.glide.core.identity.TrustedPeerStore
import dev.glide.core.ports.AdvertisingEvent
import dev.glide.core.ports.AuthenticatedChannelContext
import dev.glide.core.ports.AuthenticatedChannelContextProvider
import dev.glide.core.ports.BulkProgress
import dev.glide.core.ports.ConnectionEvent
import dev.glide.core.ports.ControlMessage
import dev.glide.core.ports.DiscoveryEvent
import dev.glide.core.ports.IncomingStream
import dev.glide.core.ports.InputStreamProvider
import dev.glide.core.ports.SourceMetadata
import dev.glide.core.ports.TransferTransport
import dev.glide.core.protocol.Envelope
import dev.glide.core.protocol.MessageTypes
import dev.glide.core.protocol.ProtocolCodec
import dev.glide.core.resume.ResumeAuthorityLookup
import dev.glide.core.resume.ResumeBatchManifest
import dev.glide.core.resume.ResumeBatchReconnect
import dev.glide.core.resume.ResumeReconnectPlan
import dev.glide.core.resume.ResumeReconnectState
import dev.glide.core.resume.ResumeRequestAuthority
import dev.glide.core.resume.ResumeSenderReadySource
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.emptyFlow
import kotlinx.coroutines.flow.receiveAsFlow
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.spec.ECGenParameterSpec
import java.util.UUID

class TrustedSessionCoordinatorTest {

    @Test
    fun batchReconnectSkipsVerifiedFileAndContinuesFromRetainedByteOffset() = runBlocking {
        withTimeout(12_000L) {
            val session = SessionId(UUID.randomUUID().toString())
            val original = SessionId(UUID.randomUUID().toString())
            val senderPeer = PeerId("batch-resume-sender")
            val receiverPeer = PeerId("batch-resume-receiver")
            val senderIdentity = TestPersistentIdentityStore()
            val receiverIdentity = TestPersistentIdentityStore()
            fun enrolled(identity: TestPersistentIdentityStore) = TrustedPeerRecord(
                identity.getFingerprint(), with(PeerIdentityVerifier) { identity.getOrCreatePublicKeyDer().toHex() },
                "Test peer", 1, 1)
            val senderTrust = newTrustManager(listOf(enrolled(receiverIdentity)), senderIdentity)
            val receiverTrust = newTrustManager(listOf(enrolled(senderIdentity)), receiverIdentity)
            val senderWire = TrustedControlTransport(senderPeer, session, "ab".repeat(32))
            val receiverWire = TrustedControlTransport(receiverPeer, session, "ab".repeat(32))
            senderWire.remote = receiverWire
            receiverWire.remote = senderWire
            senderWire.deliverStreams = true
            val digest = dev.glide.core.domain.Sha256Digest.fromByteArray(
                java.security.MessageDigest.getInstance("SHA-256").digest())
            val payload = "parttail".encodeToByteArray()
            fun sha(bytes: ByteArray) = dev.glide.core.domain.Sha256Digest.fromByteArray(
                java.security.MessageDigest.getInstance("SHA-256").digest(bytes))
            val payloadDigest = sha(payload)
            val chunkDigests = payload.asIterable().chunked(4).map { sha(it.toByteArray()).value }
            val root = sha("approved chunk root".encodeToByteArray())
            val items = List(3) {
                ResumeBatchManifest.Item(ItemId(UUID.randomUUID().toString()), "empty-$it.txt", null, 0, 0, null, digest)
            }.toMutableList().apply {
                this[1] = this[1].copy(name = "remaining.bin", sizeBytes = payload.size.toLong(),
                    chunkSize = 4, rootHash = root, digest = payloadDigest)
            }
            val manifest = ResumeBatchManifest(original, BatchId(UUID.randomUUID().toString()),
                dev.glide.core.domain.Sha256Digest(senderIdentity.getFingerprint()),
                dev.glide.core.domain.Sha256Digest(receiverIdentity.getFingerprint()), items)
            val committed = mutableListOf<ItemId>()
            val receivedChunks = mutableListOf<ByteArray>()
            val sourceHandle = SourceHandle("test-original-source")
            val source = FakeSourceAccess().apply {
                registerSource(sourceHandle, dev.glide.core.ports.SourceMetadata("remaining.bin",
                    "application/octet-stream", payload.size.toLong()), payload)
            }
            var senderPurged = false
            var receiverPurged = false
            val sender = TransferCoordinator(
                session, DeviceRole.Sender, receiverPeer, transport = senderWire,
                sourceAccess = source, receiveStore = FakeReceiveStore(), scope = this,
                persistentTrustManager = senderTrust, expectedPeerFingerprintHex = receiverIdentity.getFingerprint(),
                resumeReconnectPlan = ResumeReconnectPlan.Sender(original, items.first().id, receiverIdentity.getFingerprint()),
                loadSenderResumeAuthority = { _, id, _ ->
                    assertEquals(items[1].id, id)
                    ResumeAuthorityLookup.Ready(ResumeSenderReadySource(
                        ResumeRequestAuthority.SenderSourceAuthority(original, id, 4, payload.size.toLong(), root.value),
                        sourceHandle, payloadDigest.value, chunkDigests))
                },
                resumeBatch = ResumeBatchReconnect(manifest, 0, true),
                purgeAcceptedResumeBatch = { senderPurged = it == original },
                enableTrueResumeCapability = true)
            val receiver = TransferCoordinator(
                session, DeviceRole.Receiver, senderPeer, transport = receiverWire,
                sourceAccess = FakeSourceAccess(), receiveStore = FakeReceiveStore(), scope = this,
                persistentTrustManager = receiverTrust, expectedPeerFingerprintHex = senderIdentity.getFingerprint(),
                resumeReconnectPlan = ResumeReconnectPlan.Receiver(original, items.first().id, senderIdentity.getFingerprint()),
                loadReceiverResumeAuthority = { _, id, _ ->
                    assertEquals(items[1].id, id)
                    ResumeAuthorityLookup.Ready(ResumeRequestAuthority.ReceiverJournal(
                        original, id, 1, 4, 4, payload.size.toLong(), root.value))
                },
                recordReceiverResumeChunk = { _, id, index, bytes ->
                    assertEquals(items[1].id, id)
                    assertEquals(1L, index)
                    receivedChunks.add(bytes.copyOf())
                    true
                },
                finalizeReceiverResumeItem = { _, _, id, expected ->
                    assertEquals(items[1].id, id)
                    assertEquals(payloadDigest.value, expected)
                    dev.glide.core.domain.CommittedFileHandle("retained-item")
                },
                recordResumeBatchCommit = { _, id, size, sha ->
                    val item = items.first { it.id == id }
                    assertEquals(item.sizeBytes, size)
                    assertEquals(item.digest, sha)
                    committed.add(id)
                },
                resumeBatch = ResumeBatchReconnect(manifest, 1, false),
                purgeAcceptedResumeBatch = { receiverPurged = it == original },
                enableTrueResumeCapability = true)
            try {
                receiver.start()
                sender.start()
                while (!receiver.state.value.isTerminal || !sender.state.value.isTerminal) delay(10)
                assertEquals(receiver.state.value.failure?.message, SessionPhase.Completed, receiver.state.value.phase)
                assertEquals(sender.state.value.failure?.message, SessionPhase.Completed, sender.state.value.phase)
                assertEquals(items.drop(1).map { it.id }, committed)
                org.junit.Assert.assertArrayEquals("tail".encodeToByteArray(), receivedChunks.single())
                assertTrue(senderPurged)
                assertTrue(receiverPurged)
            } finally {
                sender.stop()
                receiver.stop()
            }
        }
    }

    @Test
    fun resumedBatchCompletion_survivesImmediatePeerDisconnectDuringFinalization() = runBlocking {
        withTimeout(10_000L) {
            val session = SessionId(UUID.randomUUID().toString())
            val original = SessionId(UUID.randomUUID().toString())
            val senderPeer = PeerId("resume-race-sender")
            val receiverPeer = PeerId("resume-race-receiver")
            val senderIdentity = TestPersistentIdentityStore()
            val receiverIdentity = TestPersistentIdentityStore()
            fun enrolled(identity: TestPersistentIdentityStore) = TrustedPeerRecord(
                identity.getFingerprint(),
                with(PeerIdentityVerifier) { identity.getOrCreatePublicKeyDer().toHex() },
                "Test peer", 1, 1
            )
            val senderTrust = newTrustManager(listOf(enrolled(receiverIdentity)), senderIdentity)
            val receiverTrust = newTrustManager(listOf(enrolled(senderIdentity)), receiverIdentity)
            val senderWire = TrustedControlTransport(senderPeer, session, "ab".repeat(32))
            val receiverWire = TrustedControlTransport(receiverPeer, session, "ab".repeat(32)).apply {
                remote = senderWire
            }
            senderWire.remote = receiverWire
            senderWire.deliverStreams = true
            val payload = "parttail".encodeToByteArray()
            fun sha(bytes: ByteArray) = dev.glide.core.domain.Sha256Digest.fromByteArray(
                java.security.MessageDigest.getInstance("SHA-256").digest(bytes)
            )
            val payloadDigest = sha(payload)
            val chunkDigests = payload.asIterable().chunked(4).map { sha(it.toByteArray()).value }
            val root = sha("race root".encodeToByteArray())
            val items = listOf(
                ResumeBatchManifest.Item(
                    ItemId(UUID.randomUUID().toString()),
                    "remaining.bin",
                    null,
                    payload.size.toLong(),
                    4,
                    root,
                    payloadDigest
                )
            )
            val manifest = ResumeBatchManifest(
                original,
                BatchId(UUID.randomUUID().toString()),
                dev.glide.core.domain.Sha256Digest(senderIdentity.getFingerprint()),
                dev.glide.core.domain.Sha256Digest(receiverIdentity.getFingerprint()),
                items
            )
            val sourceHandle = SourceHandle("race-source")
            val source = FakeSourceAccess().apply {
                registerSource(
                    sourceHandle,
                    SourceMetadata("remaining.bin", "application/octet-stream", payload.size.toLong()),
                    payload
                )
            }
            var senderPurged = false
            var receiverPurged = false
            val sender = TransferCoordinator(
                session, DeviceRole.Sender, receiverPeer, transport = senderWire,
                sourceAccess = source, receiveStore = FakeReceiveStore(), scope = this,
                persistentTrustManager = senderTrust, expectedPeerFingerprintHex = receiverIdentity.getFingerprint(),
                resumeReconnectPlan = ResumeReconnectPlan.Sender(original, items.first().id, receiverIdentity.getFingerprint()),
                loadSenderResumeAuthority = { _, id, _ ->
                    ResumeAuthorityLookup.Ready(
                        ResumeSenderReadySource(
                            ResumeRequestAuthority.SenderSourceAuthority(original, id, 4, payload.size.toLong(), root.value),
                            sourceHandle,
                            payloadDigest.value,
                            chunkDigests
                        )
                    )
                },
                resumeBatch = ResumeBatchReconnect(manifest, 0, true),
                purgeAcceptedResumeBatch = { origId ->
                    senderWire.connectionEvents.trySend(ConnectionEvent.Disconnected(receiverPeer))
                    delay(50)
                    senderPurged = origId == original
                },
                enableTrueResumeCapability = true
            )
            val receiver = TransferCoordinator(
                session, DeviceRole.Receiver, senderPeer, transport = receiverWire,
                sourceAccess = FakeSourceAccess(), receiveStore = FakeReceiveStore(), scope = this,
                persistentTrustManager = receiverTrust, expectedPeerFingerprintHex = senderIdentity.getFingerprint(),
                resumeReconnectPlan = ResumeReconnectPlan.Receiver(original, items.first().id, senderIdentity.getFingerprint()),
                loadReceiverResumeAuthority = { _, id, _ ->
                    ResumeAuthorityLookup.Ready(
                        ResumeRequestAuthority.ReceiverJournal(
                            original, id, 1, 4, 4, payload.size.toLong(), root.value
                        )
                    )
                },
                recordReceiverResumeChunk = { _, _, _, _ -> true },
                finalizeReceiverResumeItem = { _, _, _, _ -> CommittedFileHandle("retained-item") },
                recordResumeBatchCommit = { _, _, _, _ -> },
                resumeBatch = ResumeBatchReconnect(manifest, 0, false),
                purgeAcceptedResumeBatch = { origId ->
                    receiverWire.connectionEvents.trySend(ConnectionEvent.Disconnected(senderPeer))
                    delay(50)
                    receiverPurged = origId == original
                },
                enableTrueResumeCapability = true
            )
            try {
                receiver.start()
                sender.start()
                while (!receiver.state.value.isTerminal || !sender.state.value.isTerminal) delay(10)
                receiver.awaitTerminalCleanup()
                sender.awaitTerminalCleanup()
                assertEquals(receiver.state.value.failure?.message, SessionPhase.Completed, receiver.state.value.phase)
                assertEquals(sender.state.value.failure?.message, SessionPhase.Completed, sender.state.value.phase)
                assertTrue(senderPurged)
                assertTrue(receiverPurged)
            } finally {
                sender.stop()
                receiver.stop()
            }
        }
    }

    @Test
    fun abruptDisconnectDuringResumableTransfer_transitionsToInterruptedNotFailed() = runBlocking {
        withTimeout(10_000L) {
            val session = SessionId(UUID.randomUUID().toString())
            val original = SessionId(UUID.randomUUID().toString())
            val senderPeer = PeerId("abrupt-sender")
            val receiverPeer = PeerId("abrupt-receiver")
            val senderIdentity = TestPersistentIdentityStore()
            val receiverIdentity = TestPersistentIdentityStore()
            fun enrolled(identity: TestPersistentIdentityStore) = TrustedPeerRecord(
                identity.getFingerprint(), with(PeerIdentityVerifier) { identity.getOrCreatePublicKeyDer().toHex() },
                "Test peer", 1, 1)
            val senderTrust = newTrustManager(listOf(enrolled(receiverIdentity)), senderIdentity)
            val receiverTrust = newTrustManager(listOf(enrolled(senderIdentity)), receiverIdentity)
            val payload = "parttail".encodeToByteArray()
            fun sha(bytes: ByteArray) = dev.glide.core.domain.Sha256Digest.fromByteArray(
                java.security.MessageDigest.getInstance("SHA-256").digest(bytes))
            val payloadDigest = sha(payload)
            val chunkDigests = payload.asIterable().chunked(4).map { sha(it.toByteArray()).value }
            val root = sha("abrupt root".encodeToByteArray())
            val item = ResumeBatchManifest.Item(
                ItemId(UUID.randomUUID().toString()), "item.bin", null, payload.size.toLong(), 4, root, payloadDigest
            )
            val manifest = ResumeBatchManifest(
                original,
                BatchId(UUID.randomUUID().toString()),
                dev.glide.core.domain.Sha256Digest(senderIdentity.getFingerprint()),
                dev.glide.core.domain.Sha256Digest(receiverIdentity.getFingerprint()),
                listOf(item)
            )
            val receiverWire = TrustedControlTransport(receiverPeer, session, "ab".repeat(32))
            val senderWire = TrustedControlTransport(senderPeer, session, "ab".repeat(32)).apply {
                remote = receiverWire
            }
            receiverWire.remote = senderWire

            val failingReceiver = TransferCoordinator(
                session, DeviceRole.Receiver, senderPeer, transport = receiverWire,
                sourceAccess = FakeSourceAccess(), receiveStore = FakeReceiveStore(), scope = this,
                persistentTrustManager = receiverTrust, expectedPeerFingerprintHex = senderIdentity.getFingerprint(),
                resumeReconnectPlan = ResumeReconnectPlan.Receiver(original, item.id, senderIdentity.getFingerprint()),
                loadReceiverResumeAuthority = { _, id, _ ->
                    ResumeAuthorityLookup.Ready(ResumeRequestAuthority.ReceiverJournal(
                        original, id, 0, 0, 4, payload.size.toLong(), root.value))
                },
                recordReceiverResumeChunk = { _, _, _, _ -> true },
                finalizeReceiverResumeItem = { _, _, _, _ -> error("Should not finalize on EOF") },
                resumeBatch = ResumeBatchReconnect(manifest, 0, false),
                enableTrueResumeCapability = true
            )
            val sourceHandle = SourceHandle("abrupt-source")
            val source = FakeSourceAccess().apply {
                registerSource(sourceHandle, dev.glide.core.ports.SourceMetadata("item.bin", "application/octet-stream", payload.size.toLong()), payload)
            }
            val sender = TransferCoordinator(
                session, DeviceRole.Sender, receiverPeer, transport = senderWire,
                sourceAccess = source, receiveStore = FakeReceiveStore(), scope = this,
                persistentTrustManager = senderTrust, expectedPeerFingerprintHex = receiverIdentity.getFingerprint(),
                resumeReconnectPlan = ResumeReconnectPlan.Sender(original, item.id, receiverIdentity.getFingerprint()),
                loadSenderResumeAuthority = { _, id, _ ->
                    ResumeAuthorityLookup.Ready(ResumeSenderReadySource(
                        ResumeRequestAuthority.SenderSourceAuthority(original, id, 4, payload.size.toLong(), root.value),
                        sourceHandle, payloadDigest.value, chunkDigests))
                },
                resumeBatch = ResumeBatchReconnect(manifest, 0, true),
                enableTrueResumeCapability = true
            )
            try {
                failingReceiver.start()
                sender.start()
                val deadlineStartMs = System.currentTimeMillis()
                // Inject an early EOF stream to simulate peer stop mid-transfer
                val eofStream = object : java.io.InputStream() {
                    private var pos = 0
                    override fun read(): Int = if (pos < 2) { pos++; 'a'.code } else throw java.io.EOFException("Early EOF")
                }
                while (failingReceiver.state.value.phase != SessionPhase.TransferringItem &&
                    System.currentTimeMillis() - deadlineStartMs < 5_000L) {
                    delay(10)
                }
                // Wait for RESUME_STREAM_READY by sending EOF stream right after handshake starts
                while (receiverWire.sentControls.none { it.type == dev.glide.core.protocol.MessageTypes.RESUME_STREAM_READY } &&
                    System.currentTimeMillis() - deadlineStartMs < 5_000L) {
                    delay(10)
                }
                receiverWire.incomingStreams.send(
                    dev.glide.core.ports.IncomingStream(senderPeer, BulkRef("test-resume-bulk-ref"), eofStream)
                )
                while (!failingReceiver.state.value.isTerminal) delay(10)
                assertEquals(SessionPhase.Interrupted, failingReceiver.state.value.phase)
                assertEquals(
                    dev.glide.core.protocol.WireErrorCodes.TRANSFER_INTERRUPTED,
                    failingReceiver.state.value.failure?.code
                )
            } finally {
                sender.stop()
                failingReceiver.stop()
            }
        }
    }

    @Test
    fun authenticatedConsentPersistsSameOrderedBatchOnBothPeers() = runBlocking {
        withTimeout(10_000) {
            val session = SessionId(UUID.randomUUID().toString())
            val senderId = PeerId("retained-sender")
            val receiverId = PeerId("retained-receiver")
            val senderTransport = TrustedControlTransport(senderId, session, "cd".repeat(32))
            val receiverTransport = TrustedControlTransport(receiverId, session, "cd".repeat(32))
            senderTransport.remote = receiverTransport
            receiverTransport.remote = senderTransport
            val senderIdentity = TestPersistentIdentityStore()
            val receiverIdentity = TestPersistentIdentityStore()
            fun record(identity: TestPersistentIdentityStore) = TrustedPeerRecord(
                identity.getFingerprint(),
                with(PeerIdentityVerifier) { identity.getOrCreatePublicKeyDer().toHex() },
                "Glide", 1L, 1L
            )
            val senderTrust = newTrustManager(listOf(record(receiverIdentity)), senderIdentity)
            val receiverTrust = newTrustManager(listOf(record(senderIdentity)), receiverIdentity)
            val item = TransferItem(ItemId(UUID.randomUUID().toString()), "empty.txt", "text/plain", 0)
            val batch = TransferBatch(BatchId(UUID.randomUUID().toString()), listOf(item))
            val handle = SourceHandle("empty")
            val source = FakeSourceAccess().apply {
                registerSource(handle, dev.glide.core.ports.SourceMetadata(item.name, item.mimeType, 0), byteArrayOf())
            }
            val saved = mutableMapOf<DeviceRole, ResumeBatchManifest>()
            val sender = TransferCoordinator(
                sessionId = session,
                role = DeviceRole.Sender,
                peerId = receiverId,
                transport = senderTransport,
                sourceAccess = source,
                receiveStore = FakeReceiveStore(),
                scope = this,
                senderBatch = batch,
                sourceMap = mapOf(item.id to handle),
                persistentTrustManager = senderTrust,
                expectedPeerFingerprintHex = receiverIdentity.getFingerprint(),
                resumeSourcePreflight = {
                    error("An empty file has no resumable chunks")
                },
                persistSenderResumeAuthority = { _, _, _, _, _ -> },
                persistAcceptedResumeBatch = { manifest, role -> saved[role] = manifest },
                enableTrueResumeCapability = true
            )
            val receiver = TransferCoordinator(
                sessionId = session,
                role = DeviceRole.Receiver,
                peerId = senderId,
                transport = receiverTransport,
                sourceAccess = FakeSourceAccess(),
                receiveStore = FakeReceiveStore(),
                scope = this,
                persistentTrustManager = receiverTrust,
                expectedPeerFingerprintHex = senderIdentity.getFingerprint(),
                persistReceiverResumeAuthority = { _, _, _ -> },
                recordReceiverResumeChunk = { _, _, _, _ -> true },
                persistAcceptedResumeBatch = { manifest, role -> saved[role] = manifest },
                enableTrueResumeCapability = true
            )
            try {
                receiver.start()
                sender.start()
                while (receiver.state.value.phase != SessionPhase.AwaitingConsent) delay(10)
                assertTrue(saved.isEmpty())
                receiver.acceptOffer()
                while (saved.size != 2) delay(10)
                assertEquals(saved[DeviceRole.Sender], saved[DeviceRole.Receiver])
                val manifest = saved.getValue(DeviceRole.Receiver)
                assertEquals(item.id, manifest.items.single().id)
                assertEquals(0, manifest.items.single().chunkSize)
            } finally {
                sender.stop()
                receiver.stop()
            }
        }
    }

    @Test
    fun identityV1_mutualProofCompletesBeforeOffer_andPreservesSequence() =
        runBlocking {
            withTimeout(10_000) {
                val sessionId =
                    SessionId(
                        UUID.randomUUID().toString()
                    )
                val binding =
                    "ab".repeat(32)
                val senderPeer =
                    PeerId("trusted-sender")
                val receiverPeer =
                    PeerId("trusted-receiver")

                val senderTransport =
                    TrustedControlTransport(
                        localPeerId = senderPeer,
                        sessionId = sessionId,
                        channelBindingHex = binding
                    )
                val receiverTransport =
                    TrustedControlTransport(
                        localPeerId = receiverPeer,
                        sessionId = sessionId,
                        channelBindingHex = binding
                    )
                senderTransport.remote =
                    receiverTransport
                receiverTransport.remote =
                    senderTransport

                val senderTrust =
                    newTrustManager()
                val receiverTrust =
                    newTrustManager()
                val senderVerified =
                    mutableListOf<String>()
                val receiverVerified =
                    mutableListOf<String>()

                val item =
                    TransferItem(
                        id =
                            ItemId(
                                UUID.randomUUID()
                                    .toString()
                            ),
                        name = "proof.txt",
                        mimeType = "text/plain",
                        sizeBytes = 4L
                    )
                val batch =
                    TransferBatch(
                        id =
                            BatchId(
                                UUID.randomUUID()
                                    .toString()
                            ),
                        items = listOf(item)
                    )
                val sourceMap =
                    mapOf(
                        item.id to
                            SourceHandle(
                                "source-proof"
                            )
                    )

                val sender =
                    TransferCoordinator(
                        sessionId = sessionId,
                        role = DeviceRole.Sender,
                        peerId = receiverPeer,
                        localDisplayName =
                            "Android Sender",
                        transport =
                            senderTransport,
                        sourceAccess =
                            FakeSourceAccess(),
                        receiveStore =
                            FakeReceiveStore(),
                        historyStore =
                            FakeHistoryStore(),
                        scope = this,
                        senderBatch = batch,
                        sourceMap = sourceMap,
                        persistentTrustManager =
                            senderTrust,
                        onVerifiedPeerIdentity = {
                            senderVerified +=
                                it.fingerprintHex
                        }
                    )
                val receiver =
                    TransferCoordinator(
                        sessionId = sessionId,
                        role = DeviceRole.Receiver,
                        peerId = senderPeer,
                        localDisplayName =
                            "Android Receiver",
                        transport =
                            receiverTransport,
                        sourceAccess =
                            FakeSourceAccess(),
                        receiveStore =
                            FakeReceiveStore(),
                        historyStore =
                            FakeHistoryStore(),
                        scope = this,
                        persistentTrustManager =
                            receiverTrust,
                        onVerifiedPeerIdentity = {
                            receiverVerified +=
                                it.fingerprintHex
                        }
                    )

                receiver.start()
                sender.start()

                while (receiver.state.value.phase !=
                    SessionPhase.AwaitingConsent
                ) {
                    delay(10)
                }

                assertEquals(
                    receiverTrust
                        .localFingerprintHex(),
                    sender
                        .authenticatedPeerFingerprintHex
                )
                assertEquals(
                    senderTrust
                        .localFingerprintHex(),
                    receiver
                        .authenticatedPeerFingerprintHex
                )
                assertEquals(
                    listOf(
                        receiverTrust
                            .localFingerprintHex()
                    ),
                    senderVerified
                )
                assertEquals(
                    listOf(
                        senderTrust
                            .localFingerprintHex()
                    ),
                    receiverVerified
                )

                val senderControls =
                    senderTransport.sentControls
                assertTrue(
                    senderControls.size >= 4
                )
                assertEquals(
                    listOf(
                        MessageTypes.HELLO,
                        MessageTypes.IDENTITY_CHALLENGE,
                        MessageTypes.IDENTITY_RESPONSE,
                        MessageTypes.OFFER_BEGIN
                    ),
                    senderControls
                        .take(4)
                        .map { it.type }
                )
                assertEquals(
                    listOf(1L, 2L, 3L, 4L),
                    senderControls
                        .take(4)
                        .map { it.seq }
                )

                val receiverControls =
                    receiverTransport.sentControls
                assertTrue(
                    receiverControls.size >= 3
                )
                assertEquals(
                    listOf(
                        MessageTypes.HELLO_ACK,
                        MessageTypes.IDENTITY_RESPONSE,
                        MessageTypes.IDENTITY_CHALLENGE
                    ),
                    receiverControls
                        .take(3)
                        .map { it.type }
                )
                assertEquals(
                    listOf(1L, 2L, 3L),
                    receiverControls
                        .take(3)
                        .map { it.seq }
                )

                sender.stop()
                receiver.stop()
            }
        }

    @Test
    fun resumeV1_enrolledReconnect_reachesExactAcceptedPrefixWithoutOrdinaryOffer() =
        runBlocking {
            withTimeout(10_000) {
                val activeSession =
                    SessionId(
                        UUID.randomUUID()
                            .toString()
                    )
                val originalSession =
                    SessionId(
                        UUID.randomUUID()
                            .toString()
                    )
                val itemId =
                    ItemId(
                        UUID.randomUUID()
                            .toString()
                    )
                val binding =
                    "34".repeat(32)

                val senderIdentity =
                    TestPersistentIdentityStore()
                val receiverIdentity =
                    TestPersistentIdentityStore()
                val senderFingerprint =
                    senderIdentity
                        .getFingerprint()
                val receiverFingerprint =
                    receiverIdentity
                        .getFingerprint()

                fun peerRecord(
                    identity:
                        TestPersistentIdentityStore,
                    name: String
                ) =
                    TrustedPeerRecord(
                        peerFingerprintHex =
                            identity
                                .getFingerprint(),
                        publicKeyDerHex =
                            with(
                                PeerIdentityVerifier
                            ) {
                                identity
                                    .getOrCreatePublicKeyDer()
                                    .toHex()
                            },
                        displayName = name,
                        pairedAtMs = 1L,
                        lastSeenAtMs = 1L
                    )

                val senderTrust =
                    newTrustManager(
                        initialPeers =
                            listOf(
                                peerRecord(
                                    receiverIdentity,
                                    "Receiver"
                                )
                            ),
                        identity =
                            senderIdentity
                    )
                val receiverTrust =
                    newTrustManager(
                        initialPeers =
                            listOf(
                                peerRecord(
                                    senderIdentity,
                                    "Sender"
                                )
                            ),
                        identity =
                            receiverIdentity
                    )

                val senderPeer =
                    PeerId(
                        "resume-sender"
                    )
                val receiverPeer =
                    PeerId(
                        "resume-receiver"
                    )
                val senderTransport =
                    TrustedControlTransport(
                        senderPeer,
                        activeSession,
                        binding
                    )
                val receiverTransport =
                    TrustedControlTransport(
                        receiverPeer,
                        activeSession,
                        binding
                    )
                senderTransport.remote =
                    receiverTransport
                receiverTransport.remote =
                    senderTransport

                val root =
                    "56".repeat(32)
                val whole =
                    "78".repeat(32)
                val prefixChunks = 2L
                val prefixBytes =
                    2L * 1024 * 1024
                val totalBytes =
                    5L * 1024 * 1024
                val senderSourceAccess =
                    FakeSourceAccess()
                senderSourceAccess
                    .registerSource(
                        SourceHandle(
                            "resume-source"
                        ),
                        SourceMetadata(
                            name =
                                "test-file",
                            mimeType =
                                "application/octet-stream",
                            sizeBytes =
                                totalBytes
                        ),
                        ByteArray(
                            totalBytes
                                .toInt()
                        )
                    )

                val sender =
                    TransferCoordinator(
                        sessionId =
                            activeSession,
                        role =
                            DeviceRole.Sender,
                        peerId =
                            receiverPeer,
                        transport =
                            senderTransport,
                        sourceAccess =
                            senderSourceAccess,
                        receiveStore =
                            FakeReceiveStore(),
                        historyStore =
                            FakeHistoryStore(),
                        scope = this,
                        persistentTrustManager =
                            senderTrust,
                        expectedPeerFingerprintHex =
                            receiverFingerprint,
                        resumeReconnectPlan =
                            ResumeReconnectPlan
                                .Sender(
                                    originalSessionId =
                                        originalSession,
                                    itemId =
                                        itemId,
                                    expectedPeerFingerprintHex =
                                        receiverFingerprint
                                ),
                        loadSenderResumeAuthority = {
                            requestedSession,
                            requestedItem,
                            peerFingerprint ->
                            assertEquals(
                                originalSession,
                                requestedSession
                            )
                            assertEquals(
                                itemId,
                                requestedItem
                            )
                            assertEquals(
                                receiverFingerprint,
                                peerFingerprint
                            )
                            ResumeAuthorityLookup.Ready(
                                    ResumeSenderReadySource(
                                        authority =
                                            ResumeRequestAuthority
                                                .SenderSourceAuthority(
                                                    originalSessionId =
                                                        originalSession,
                                                    itemId =
                                                        itemId,
                                                    chunkSize =
                                                        1024 * 1024,
                                                    totalSizeBytes =
                                                        totalBytes,
                                                    chunkRootHashHex =
                                                        root
                                                ),
                                        sourceHandle =
                                            SourceHandle(
                                                "resume-source"
                                            ),
                                        wholeFileSha256Hex =
                                            whole
                                    )
                                )
                        },
                        enableTrueResumeCapability =
                            true
                    )

                val receiver =
                    TransferCoordinator(
                        sessionId =
                            activeSession,
                        role =
                            DeviceRole.Receiver,
                        peerId =
                            senderPeer,
                        transport =
                            receiverTransport,
                        sourceAccess =
                            FakeSourceAccess(),
                        receiveStore =
                            FakeReceiveStore(),
                        historyStore =
                            FakeHistoryStore(),
                        scope = this,
                        persistentTrustManager =
                            receiverTrust,
                        expectedPeerFingerprintHex =
                            senderFingerprint,
                        resumeReconnectPlan =
                            ResumeReconnectPlan
                                .Receiver(
                                    originalSessionId =
                                        originalSession,
                                    itemId =
                                        itemId,
                                    expectedPeerFingerprintHex =
                                        senderFingerprint
                                ),
                        loadReceiverResumeAuthority = {
                            requestedSession,
                            requestedItem,
                            peerFingerprint ->
                            assertEquals(
                                originalSession,
                                requestedSession
                            )
                            assertEquals(
                                itemId,
                                requestedItem
                            )
                            assertEquals(
                                senderFingerprint,
                                peerFingerprint
                            )
                            ResumeAuthorityLookup.Ready(
                                    ResumeRequestAuthority
                                        .ReceiverJournal(
                                            originalSessionId =
                                                originalSession,
                                            itemId =
                                                itemId,
                                            verifiedChunkCount =
                                                prefixChunks,
                                            contiguousByteOffset =
                                                prefixBytes,
                                            chunkSize =
                                                1024 * 1024,
                                            totalSizeBytes =
                                                totalBytes,
                                            chunkRootHashHex =
                                                root
                                        )
                                )
                        },
                        recordReceiverResumeChunk = { _, _, _, _ -> true },
                        finalizeReceiverResumeItem = { _, _, _, _ -> CommittedFileHandle("test-file") },
                        enableTrueResumeCapability =
                            true
                    )

                receiver.start()
                sender.start()

                while (
                    sender
                        .resumeReconnectState
                        .value !is
                        ResumeReconnectState
                            .SenderAccepted ||
                    receiver
                        .resumeReconnectState
                        .value !is
                        ResumeReconnectState
                            .ReceiverAccepted
                ) {
                    delay(10)
                }

                val senderAccepted =
                    sender
                        .resumeReconnectState
                        .value as
                        ResumeReconnectState
                            .SenderAccepted
                val receiverAccepted =
                    receiver
                        .resumeReconnectState
                        .value as
                        ResumeReconnectState
                            .ReceiverAccepted

                assertEquals(
                    prefixChunks,
                    senderAccepted
                        .startChunkIndex
                )
                assertEquals(
                    prefixBytes,
                    senderAccepted
                        .startByteOffset
                )
                assertEquals(
                    prefixChunks,
                    receiverAccepted
                        .startChunkIndex
                )
                assertEquals(
                    prefixBytes,
                    receiverAccepted
                        .startByteOffset
                )

                assertTrue(
                    receiverTransport
                        .sentControls
                        .any {
                            it.type ==
                                MessageTypes
                                    .RESUME_REQUEST
                        }
                )
                assertTrue(
                    senderTransport
                        .sentControls
                        .any {
                            it.type ==
                                MessageTypes
                                    .RESUME_ACCEPT
                        }
                )
                assertFalse(
                    senderTransport
                        .sentControls
                        .any {
                            it.type ==
                                MessageTypes
                                    .OFFER_BEGIN
                        }
                )
                assertFalse(
                    receiverTransport
                        .sentControls
                        .any {
                            it.type ==
                                MessageTypes
                                    .OFFER_DECISION
                        }
                )

                val receiverSequence =
                    receiverTransport
                        .sentControls
                        .map {
                            it.seq
                        }
                assertEquals(
                    receiverSequence
                        .indices
                        .map {
                            it.toLong() + 1L
                        },
                    receiverSequence
                )

                val senderSequence =
                    senderTransport
                        .sentControls
                        .map {
                            it.seq
                        }
                assertEquals(
                    senderSequence
                        .indices
                        .map {
                            it.toLong() + 1L
                        },
                    senderSequence
                )

                sender.stop()
                receiver.stop()
            }
        }

    @Test
    fun expectedTrustedPeer_identityDowngradeFailsBeforeOffer() =
        runBlocking {
            withTimeout(10_000) {
                val sessionId =
                    SessionId(
                        UUID.randomUUID().toString()
                    )
                val binding =
                    "cd".repeat(32)
                val senderPeer =
                    PeerId("strict-sender")
                val receiverPeer =
                    PeerId("legacy-receiver")

                val senderTransport =
                    TrustedControlTransport(
                        senderPeer,
                        sessionId,
                        binding
                    )
                val receiverTransport =
                    TrustedControlTransport(
                        receiverPeer,
                        sessionId,
                        binding
                    )
                senderTransport.remote =
                    receiverTransport
                receiverTransport.remote =
                    senderTransport

                val expectedReceiverIdentity =
                    TestPersistentIdentityStore()
                val expectedFingerprint =
                    expectedReceiverIdentity
                        .getFingerprint()
                val senderTrust =
                    newTrustManager(
                        listOf(
                            TrustedPeerRecord(
                                peerFingerprintHex =
                                    expectedFingerprint,
                                publicKeyDerHex =
                                    with(
                                        PeerIdentityVerifier
                                    ) {
                                        expectedReceiverIdentity
                                            .getOrCreatePublicKeyDer()
                                            .toHex()
                                    },
                                displayName =
                                    "Expected receiver",
                                pairedAtMs = 1L,
                                lastSeenAtMs = 1L
                            )
                        )
                    )

                val item =
                    TransferItem(
                        id =
                            ItemId(
                                UUID.randomUUID()
                                    .toString()
                            ),
                        name = "blocked.txt",
                        mimeType = "text/plain",
                        sizeBytes = 1L
                    )
                val batch =
                    TransferBatch(
                        id =
                            BatchId(
                                UUID.randomUUID()
                                    .toString()
                            ),
                        items = listOf(item)
                    )

                val sender =
                    TransferCoordinator(
                        sessionId = sessionId,
                        role = DeviceRole.Sender,
                        peerId = receiverPeer,
                        localDisplayName =
                            "Strict Sender",
                        transport =
                            senderTransport,
                        sourceAccess =
                            FakeSourceAccess(),
                        receiveStore =
                            FakeReceiveStore(),
                        historyStore =
                            FakeHistoryStore(),
                        scope = this,
                        senderBatch = batch,
                        sourceMap =
                            mapOf(
                                item.id to
                                    SourceHandle(
                                        "strict-source"
                                    )
                            ),
                        persistentTrustManager =
                            senderTrust,
                        expectedPeerFingerprintHex =
                            expectedFingerprint
                    )
                val receiver =
                    TransferCoordinator(
                        sessionId = sessionId,
                        role = DeviceRole.Receiver,
                        peerId = senderPeer,
                        localDisplayName =
                            "Legacy Receiver",
                        transport =
                            receiverTransport,
                        sourceAccess =
                            FakeSourceAccess(),
                        receiveStore =
                            FakeReceiveStore(),
                        historyStore =
                            FakeHistoryStore(),
                        scope = this
                    )

                receiver.start()
                sender.start()

                while (!sender.state.value.isTerminal) {
                    delay(10)
                }

                assertTrue(
                    sender.state.value.failure is
                        TransferFailure.AuthenticationMismatch
                )
                assertFalse(
                    senderTransport.sentControls
                        .any {
                            it.type ==
                                MessageTypes.OFFER_BEGIN
                        }
                )
                assertEquals(
                    null,
                    sender
                        .authenticatedPeerFingerprintHex
                )

                sender.stop()
                receiver.stop()
            }
        }

    @Test
    fun identityResponseFromOldChallenge_isRejectedBeforeOffer() =
        runBlocking {
            withTimeout(10_000) {
                val binding =
                    "ef".repeat(32)
                val senderIdentity =
                    TestPersistentIdentityStore()
                val receiverIdentity =
                    TestPersistentIdentityStore()
                val senderTrust =
                    newTrustManager(
                        identity =
                            senderIdentity
                    )
                val receiverTrust =
                    newTrustManager(
                        identity =
                            receiverIdentity
                    )

                val firstSession =
                    SessionId(
                        UUID.randomUUID()
                            .toString()
                    )
                val firstSenderTransport =
                    TrustedControlTransport(
                        PeerId("first-sender"),
                        firstSession,
                        binding
                    )
                val firstReceiverTransport =
                    TrustedControlTransport(
                        PeerId("first-receiver"),
                        firstSession,
                        binding
                    )
                firstSenderTransport.remote =
                    firstReceiverTransport
                firstReceiverTransport.remote =
                    firstSenderTransport

                val firstItem =
                    TransferItem(
                        id =
                            ItemId(
                                UUID.randomUUID()
                                    .toString()
                            ),
                        name = "first.txt",
                        mimeType = "text/plain",
                        sizeBytes = 1L
                    )
                val firstBatch =
                    TransferBatch(
                        id =
                            BatchId(
                                UUID.randomUUID()
                                    .toString()
                            ),
                        items = listOf(firstItem)
                    )
                val firstSender =
                    TransferCoordinator(
                        sessionId = firstSession,
                        role = DeviceRole.Sender,
                        peerId =
                            firstReceiverTransport
                                .localPeerId,
                        transport =
                            firstSenderTransport,
                        sourceAccess =
                            FakeSourceAccess(),
                        receiveStore =
                            FakeReceiveStore(),
                        historyStore =
                            FakeHistoryStore(),
                        scope = this,
                        senderBatch = firstBatch,
                        sourceMap =
                            mapOf(
                                firstItem.id to
                                    SourceHandle(
                                        "first-source"
                                    )
                            ),
                        persistentTrustManager =
                            senderTrust
                    )
                val firstReceiver =
                    TransferCoordinator(
                        sessionId = firstSession,
                        role = DeviceRole.Receiver,
                        peerId =
                            firstSenderTransport
                                .localPeerId,
                        transport =
                            firstReceiverTransport,
                        sourceAccess =
                            FakeSourceAccess(),
                        receiveStore =
                            FakeReceiveStore(),
                        historyStore =
                            FakeHistoryStore(),
                        scope = this,
                        persistentTrustManager =
                            receiverTrust
                    )

                firstReceiver.start()
                firstSender.start()

                while (firstReceiver.state.value.phase !=
                    SessionPhase.AwaitingConsent
                ) {
                    delay(10)
                }

                val staleResponse =
                    firstReceiverTransport
                        .sentControls
                        .first {
                            it.type ==
                                MessageTypes
                                    .IDENTITY_RESPONSE
                        }

                firstSender.stop()
                firstReceiver.stop()

                val secondSession =
                    SessionId(
                        UUID.randomUUID()
                            .toString()
                    )
                val secondSenderTransport =
                    TrustedControlTransport(
                        PeerId("second-sender"),
                        secondSession,
                        binding
                    )
                val secondReceiverTransport =
                    TrustedControlTransport(
                        PeerId("second-receiver"),
                        secondSession,
                        binding
                    )
                secondSenderTransport.remote =
                    secondReceiverTransport
                secondReceiverTransport.remote =
                    secondSenderTransport
                secondReceiverTransport
                    .rewriteOutgoing = {
                        envelope ->
                        if (envelope.type ==
                            MessageTypes
                                .IDENTITY_RESPONSE
                        ) {
                            envelope.copy(
                                body =
                                    staleResponse
                                        .body
                            )
                        } else {
                            envelope
                        }
                    }

                val secondItem =
                    TransferItem(
                        id =
                            ItemId(
                                UUID.randomUUID()
                                    .toString()
                            ),
                        name = "second.txt",
                        mimeType = "text/plain",
                        sizeBytes = 1L
                    )
                val secondBatch =
                    TransferBatch(
                        id =
                            BatchId(
                                UUID.randomUUID()
                                    .toString()
                            ),
                        items = listOf(secondItem)
                    )
                val secondSender =
                    TransferCoordinator(
                        sessionId = secondSession,
                        role = DeviceRole.Sender,
                        peerId =
                            secondReceiverTransport
                                .localPeerId,
                        transport =
                            secondSenderTransport,
                        sourceAccess =
                            FakeSourceAccess(),
                        receiveStore =
                            FakeReceiveStore(),
                        historyStore =
                            FakeHistoryStore(),
                        scope = this,
                        senderBatch =
                            secondBatch,
                        sourceMap =
                            mapOf(
                                secondItem.id to
                                    SourceHandle(
                                        "second-source"
                                    )
                            ),
                        persistentTrustManager =
                            senderTrust
                    )
                val secondReceiver =
                    TransferCoordinator(
                        sessionId = secondSession,
                        role = DeviceRole.Receiver,
                        peerId =
                            secondSenderTransport
                                .localPeerId,
                        transport =
                            secondReceiverTransport,
                        sourceAccess =
                            FakeSourceAccess(),
                        receiveStore =
                            FakeReceiveStore(),
                        historyStore =
                            FakeHistoryStore(),
                        scope = this,
                        persistentTrustManager =
                            receiverTrust
                    )

                secondReceiver.start()
                secondSender.start()

                while (!secondSender
                        .state.value
                        .isTerminal
                ) {
                    delay(10)
                }

                assertTrue(
                    secondSender
                        .state.value
                        .failure is
                        TransferFailure
                            .AuthenticationMismatch
                )
                assertFalse(
                    secondSenderTransport
                        .sentControls
                        .any {
                            it.type ==
                                MessageTypes
                                    .OFFER_BEGIN
                        }
                )
                assertEquals(
                    null,
                    secondSender
                        .authenticatedPeerFingerprintHex
                )

                secondSender.stop()
                secondReceiver.stop()
            }
        }

    @Test
    fun expectedTrustedPeer_revokedBeforeHandshake_isRejectedBeforeOffer() =
        runBlocking {
            withTimeout(10_000) {
                val sessionId =
                    SessionId(
                        UUID.randomUUID()
                            .toString()
                    )
                val binding =
                    "12".repeat(32)
                val senderPeer =
                    PeerId("revoked-sender")
                val receiverPeer =
                    PeerId("revoked-receiver")
                val receiverIdentity =
                    TestPersistentIdentityStore()
                val receiverFingerprint =
                    receiverIdentity
                        .getFingerprint()
                val senderTrust =
                    newTrustManager(
                        initialPeers =
                            listOf(
                                TrustedPeerRecord(
                                    peerFingerprintHex =
                                        receiverFingerprint,
                                    publicKeyDerHex =
                                        with(
                                            PeerIdentityVerifier
                                        ) {
                                            receiverIdentity
                                                .getOrCreatePublicKeyDer()
                                                .toHex()
                                        },
                                    displayName =
                                        "Revoked receiver",
                                    pairedAtMs = 1L,
                                    lastSeenAtMs = 1L
                                )
                            )
                    )
                senderTrust.revokePeer(
                    receiverFingerprint
                )
                val receiverTrust =
                    newTrustManager(
                        identity =
                            receiverIdentity
                    )

                val senderTransport =
                    TrustedControlTransport(
                        senderPeer,
                        sessionId,
                        binding
                    )
                val receiverTransport =
                    TrustedControlTransport(
                        receiverPeer,
                        sessionId,
                        binding
                    )
                senderTransport.remote =
                    receiverTransport
                receiverTransport.remote =
                    senderTransport

                val item =
                    TransferItem(
                        id =
                            ItemId(
                                UUID.randomUUID()
                                    .toString()
                            ),
                        name = "revoked.txt",
                        mimeType = "text/plain",
                        sizeBytes = 1L
                    )
                val batch =
                    TransferBatch(
                        id =
                            BatchId(
                                UUID.randomUUID()
                                    .toString()
                            ),
                        items = listOf(item)
                    )
                val sender =
                    TransferCoordinator(
                        sessionId = sessionId,
                        role = DeviceRole.Sender,
                        peerId = receiverPeer,
                        transport = senderTransport,
                        sourceAccess =
                            FakeSourceAccess(),
                        receiveStore =
                            FakeReceiveStore(),
                        historyStore =
                            FakeHistoryStore(),
                        scope = this,
                        senderBatch = batch,
                        sourceMap =
                            mapOf(
                                item.id to
                                    SourceHandle(
                                        "revoked-source"
                                    )
                            ),
                        persistentTrustManager =
                            senderTrust,
                        expectedPeerFingerprintHex =
                            receiverFingerprint
                    )
                val receiver =
                    TransferCoordinator(
                        sessionId = sessionId,
                        role = DeviceRole.Receiver,
                        peerId = senderPeer,
                        transport =
                            receiverTransport,
                        sourceAccess =
                            FakeSourceAccess(),
                        receiveStore =
                            FakeReceiveStore(),
                        historyStore =
                            FakeHistoryStore(),
                        scope = this,
                        persistentTrustManager =
                            receiverTrust
                    )

                receiver.start()
                sender.start()

                while (!sender.state.value.isTerminal) {
                    delay(10)
                }

                assertTrue(
                    sender.state.value.failure is
                        TransferFailure.AuthenticationMismatch
                )
                assertFalse(
                    senderTransport.sentControls
                        .any {
                            it.type ==
                                MessageTypes.OFFER_BEGIN
                        }
                )
                assertEquals(
                    null,
                    sender
                        .authenticatedPeerFingerprintHex
                )

                sender.stop()
                receiver.stop()
            }
        }

    private fun newTrustManager(
        initialPeers: List<TrustedPeerRecord> =
            emptyList(),
        identity: TestPersistentIdentityStore =
            TestPersistentIdentityStore()
    ): PersistentTrustManager =
        PersistentTrustManager(
            identityStore =
                identity,
            trustedPeerStore =
                TestTrustedPeerStore(
                    initialPeers
                ),
            nowMs = { 10_000L }
        )

    private class TrustedControlTransport(
        val localPeerId: PeerId,
        private val sessionId: SessionId,
        private val channelBindingHex: String
    ) : TransferTransport,
        AuthenticatedChannelContextProvider {

        lateinit var remote:
            TrustedControlTransport

        private val controls =
            Channel<ControlMessage>(
                Channel.UNLIMITED
            )
        val incomingStreams = Channel<IncomingStream>(Channel.BUFFERED)
        val connectionEvents = Channel<ConnectionEvent>(Channel.UNLIMITED)
        var deliverStreams = false
        val sentControls =
            mutableListOf<Envelope>()
        var rewriteOutgoing:
            ((Envelope) -> Envelope)? = null

        override fun authenticatedChannelContext(
            peerId: PeerId
        ): AuthenticatedChannelContext =
            AuthenticatedChannelContext(
                sessionId,
                channelBindingHex
            )

        override suspend fun startDiscovery(
            serviceId: String
        ): Flow<DiscoveryEvent> =
            emptyFlow()

        override suspend fun stopDiscovery() {}

        override suspend fun startAdvertising(
            serviceId: String,
            localDeviceName: String
        ): Flow<AdvertisingEvent> =
            emptyFlow()

        override suspend fun stopAdvertising() {}

        override suspend fun initiateConnection(
            peerId: PeerId,
            localDeviceName: String
        ) {}

        override suspend fun acceptConnection(
            peerId: PeerId
        ) {}

        override suspend fun rejectConnection(
            peerId: PeerId
        ) {}

        override fun observeConnectionEvents():
            Flow<ConnectionEvent> =
            connectionEvents.receiveAsFlow()

        override suspend fun sendControl(
            peerId: PeerId,
            payload: ByteArray
        ) {
            val original =
                ProtocolCodec.decode(
                    payload
                )
            sentControls += original

            val delivered =
                rewriteOutgoing
                    ?.invoke(original)
                    ?: original

            remote.controls.send(
                ControlMessage(
                    localPeerId,
                    ProtocolCodec.encode(
                        delivered
                    )
                )
            )
        }

        override fun observeControl():
            Flow<ControlMessage> =
            controls.receiveAsFlow()

        override fun observeIncomingStream():
            Flow<IncomingStream> =
            incomingStreams.receiveAsFlow()

        override fun observeBulkProgress():
            Flow<BulkProgress> =
            emptyFlow()

        private var lastStreamSource: InputStreamProvider? = null

        override suspend fun prepareStream(
            streamSource: InputStreamProvider
        ): BulkRef {
            lastStreamSource = streamSource
            return BulkRef("test-resume-bulk-ref")
        }

        override suspend fun sendStream(
            peerId: PeerId,
            bulkRef: BulkRef
        ): Flow<BulkProgress> = kotlinx.coroutines.flow.flow {
            val s = lastStreamSource?.openStream()
            if (s != null) {
                if (deliverStreams) {
                    val bytes = s.readBytes()
                    remote.incomingStreams.send(IncomingStream(localPeerId, bulkRef, bytes.inputStream()))
                    emit(BulkProgress(bulkRef, bytes.size.toLong(), true))
                    return@flow
                }
                val buf = ByteArray(16384)
                while (s.read(buf) != -1) {
                }
            }
        }

        override suspend fun cancelPayload(
            bulkRef: BulkRef
        ) {}

        override suspend fun disconnect(
            peerId: PeerId
        ) {}
    }

    private class TestPersistentIdentityStore :
        PersistentIdentityStore {

        private var keyPair: KeyPair =
            generate()

        override fun hasIdentity():
            Boolean = true

        override fun getOrCreatePublicKeyDer():
            ByteArray =
            keyPair.public.encoded

        override fun getFingerprint():
            String =
            PeerIdentityVerifier
                .deriveFingerprint(
                    keyPair.public.encoded
                )

        override fun signTranscript(
            transcript: ByteArray
        ): ByteArray =
            PeerIdentityVerifier
                .signTranscript(
                    keyPair.private,
                    transcript
                )

        override fun deleteIdentity() {
            keyPair = generate()
        }

        private fun generate(): KeyPair =
            KeyPairGenerator
                .getInstance("EC")
                .apply {
                    initialize(
                        ECGenParameterSpec(
                            "secp256r1"
                        )
                    )
                }
                .generateKeyPair()
    }

    private class TestTrustedPeerStore(
        initialPeers:
            List<TrustedPeerRecord>
    ) : TrustedPeerStore {

        private val peers =
            MutableStateFlow(
                initialPeers
            )

        override fun observeAll():
            Flow<List<TrustedPeerRecord>> =
            peers

        override suspend fun getAll():
            List<TrustedPeerRecord> =
            peers.value

        override suspend fun getByFingerprint(
            fingerprintHex: String
        ): TrustedPeerRecord? =
            peers.value.firstOrNull {
                it.peerFingerprintHex ==
                    fingerprintHex
            }

        override suspend fun upsert(
            peer: TrustedPeerRecord
        ) {
            peers.value =
                peers.value
                    .filterNot {
                        it.peerFingerprintHex ==
                            peer.peerFingerprintHex
                    } + peer
        }

        override suspend fun updateLastSeen(
            fingerprintHex: String,
            lastSeenAtMs: Long
        ) {
            peers.value =
                peers.value.map { peer ->
                    if (peer.peerFingerprintHex ==
                        fingerprintHex
                    ) {
                        peer.copy(
                            lastSeenAtMs =
                                lastSeenAtMs
                        )
                    } else {
                        peer
                    }
                }
        }

        override suspend fun revoke(
            fingerprintHex: String
        ) {
            peers.value =
                peers.value.filterNot {
                    it.peerFingerprintHex ==
                        fingerprintHex
                }
        }

        override suspend fun revokeAll() {
            peers.value =
                emptyList()
        }

        override suspend fun count(): Int =
            peers.value.size
    }
}
