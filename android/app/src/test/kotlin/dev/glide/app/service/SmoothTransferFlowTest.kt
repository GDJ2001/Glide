package dev.glide.app.service

import dev.glide.app.discovery.ProductionDiscoveryController
import dev.glide.app.lan.LanReceiverRuntimeState
import dev.glide.app.lan.LanSenderHostState
import dev.glide.app.lan.ProductionLanController
import dev.glide.app.shouldAutoStartTrustedLanReceiver
import dev.glide.app.ui.discovery.DiscoveryUiState
import dev.glide.app.ui.discovery.ReceiveReadinessUiState
import dev.glide.app.ui.pairing.PairingUiState
import dev.glide.app.ui.selection.SelectedTransferStore
import dev.glide.app.ui.transfer.ExportUiStatus
import dev.glide.app.ui.transfer.TransferUiState
import dev.glide.core.domain.BatchId
import dev.glide.core.domain.BulkRef
import dev.glide.core.domain.CommittedFileHandle
import dev.glide.core.domain.DeviceRole
import dev.glide.core.domain.ItemId
import dev.glide.core.domain.PeerDevice
import dev.glide.core.domain.PeerId
import dev.glide.core.domain.SessionId
import dev.glide.core.domain.Sha256Digest
import dev.glide.core.domain.SourceHandle
import dev.glide.core.domain.StagingHandle
import dev.glide.core.domain.TransferBatch
import dev.glide.core.domain.TransferItem
import dev.glide.core.domain.TrustedPeerRecord
import dev.glide.core.coordinator.TransferCoordinator
import dev.glide.core.ports.ReceiveStore
import dev.glide.core.ports.SourceAccess
import dev.glide.core.ports.SourceMetadata
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.receiveAsFlow
import kotlinx.coroutines.launch
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.InputStream
import java.io.OutputStream
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import dev.glide.core.identity.IdentityProofVerificationContext
import dev.glide.core.identity.IdentityProofVerifier
import dev.glide.core.identity.PeerIdentityVerifier
import dev.glide.core.identity.PersistentTrustManager
import dev.glide.core.identity.TrustedPeerStore
import dev.glide.core.identity.VerifiedPeerIdentity
import dev.glide.core.ports.AdvertisingEvent
import dev.glide.core.ports.BulkProgress
import dev.glide.core.ports.ConnectionEvent
import dev.glide.core.ports.ControlMessage
import dev.glide.core.ports.DiscoveryEvent
import dev.glide.core.ports.IncomingStream
import dev.glide.core.ports.InputStreamProvider
import dev.glide.core.ports.TransferTransport
import dev.glide.core.protocol.IdentityResponseDto
import dev.glide.core.protocol.IdentityResumeTranscript
import dev.glide.data.identity.JvmDeviceIdentityKeyStore
import dev.glide.transport.lan.network.LanNetworkScope
import dev.glide.transport.lan.network.LanNetworkState
import dev.glide.transport.lan.network.SubnetPrefix
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.emptyFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.test.StandardTestDispatcher
import kotlinx.coroutines.test.advanceUntilIdle
import kotlinx.coroutines.test.resetMain
import kotlinx.coroutines.test.runTest
import kotlinx.coroutines.test.setMain
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import java.net.InetAddress
import java.security.KeyPairGenerator
import java.security.spec.ECGenParameterSpec

@OptIn(ExperimentalCoroutinesApi::class)
class SmoothTransferFlowTest {

    private val dispatcher = StandardTestDispatcher()

    @Before
    fun setUp() {
        Dispatchers.setMain(dispatcher)
        SelectedTransferStore.clear()
    }

    @After
    fun tearDown() {
        SelectedTransferStore.clear()
        Dispatchers.resetMain()
    }

    private class RecordingNearbyTransport(
        private val events: MutableList<String>
    ) : TransferTransport {
        val discoveryEvents = MutableSharedFlow<DiscoveryEvent>(extraBufferCapacity = 16)
        val advertisingEvents = MutableSharedFlow<AdvertisingEvent>(extraBufferCapacity = 16)
        val connectionEvents = MutableSharedFlow<ConnectionEvent>(extraBufferCapacity = 16)

        override suspend fun startDiscovery(serviceId: String): Flow<DiscoveryEvent> {
            events += "startDiscovery"
            return discoveryEvents.asSharedFlow()
        }

        override suspend fun stopDiscovery() {
            events += "stopDiscovery"
        }

        override suspend fun startAdvertising(
            serviceId: String,
            localDeviceName: String
        ): Flow<AdvertisingEvent> {
            events += "startAdvertising"
            return advertisingEvents.asSharedFlow()
        }

        override suspend fun stopAdvertising() {
            events += "stopAdvertising"
        }

        override suspend fun initiateConnection(peerId: PeerId, localDeviceName: String) {
            events += "initiateConnection:${peerId.value}"
        }

        override suspend fun acceptConnection(peerId: PeerId) {}
        override suspend fun rejectConnection(peerId: PeerId) {}
        override fun observeConnectionEvents(): Flow<ConnectionEvent> = connectionEvents.asSharedFlow()
        override suspend fun sendControl(peerId: PeerId, payload: ByteArray) {}
        override fun observeControl(): Flow<ControlMessage> = emptyFlow()
        override suspend fun sendStream(
            peerId: PeerId,
            bulkRef: dev.glide.core.domain.BulkRef,
            streamSource: InputStreamProvider
        ): Flow<BulkProgress> = emptyFlow()
        override fun observeIncomingStream(): Flow<IncomingStream> = emptyFlow()
        override suspend fun cancelPayload(bulkRef: dev.glide.core.domain.BulkRef) {}
        override suspend fun disconnect(peerId: PeerId) {}
    }

    private class InMemoryPeerStore : TrustedPeerStore {
        private val peersFlow = MutableStateFlow<List<TrustedPeerRecord>>(emptyList())
        override fun observeAll(): Flow<List<TrustedPeerRecord>> = peersFlow

        override suspend fun getAll(): List<TrustedPeerRecord> = peersFlow.value

        override suspend fun getByFingerprint(fingerprintHex: String): TrustedPeerRecord? =
            peersFlow.value.firstOrNull { it.peerFingerprintHex == fingerprintHex }

        override suspend fun upsert(peer: TrustedPeerRecord) {
            peersFlow.value = peersFlow.value
                .filterNot { it.peerFingerprintHex == peer.peerFingerprintHex } + peer
        }

        override suspend fun updateLastSeen(fingerprintHex: String, lastSeenAtMs: Long) {
            peersFlow.value = peersFlow.value.map {
                if (it.peerFingerprintHex == fingerprintHex) it.copy(lastSeenAtMs = lastSeenAtMs) else it
            }
        }

        override suspend fun revoke(fingerprintHex: String) {
            peersFlow.value = peersFlow.value.filterNot { it.peerFingerprintHex == fingerprintHex }
        }

        override suspend fun revokeAll() {
            peersFlow.value = emptyList()
        }

        override suspend fun count(): Int = peersFlow.value.size
    }

    @Test
    fun prepareForNewTransfer_clearsStaleCompletedAndEnrollmentState() = runTest(dispatcher) {
        val identity = JvmDeviceIdentityKeyStore()
        val peer = createVerifiedPeer(identity.getFingerprint())
        val runtime = TransferRuntime.forTesting(
            persistentTrustManager = PersistentTrustManager(identity, InMemoryPeerStore())
        )

        runtime.setTransferStateForTesting(
            TransferUiState.Completed(
                sessionId = "prev-send",
                role = DeviceRole.Sender,
                peerName = "Old Peer",
                itemName = "sample.png",
                totalBytes = 1024L
            )
        )
        runtime.setAutoSaveStatusForTesting(ExportUiStatus.Success("sample.png"))
        runtime.stageVerifiedPeerForEnrollment(peer)

        val nextPeer = PeerId("peer-2")
        runtime.prepareForNewTransfer(
            PairingUiState.Connecting(peerId = nextPeer, peerName = "New Peer")
        )

        assertTrue(runtime.transferState.value is TransferUiState.Idle)
        assertTrue(runtime.autoSaveStatus.value is ExportUiStatus.Idle)
        assertNull(runtime.trustState.value.pendingEnrollment)
        val pairing = runtime.pairingState.value as PairingUiState.Connecting
        assertEquals(nextPeer, pairing.peerId)
        assertEquals("New Peer", pairing.peerName)
    }

    @Test
    fun idleLanReceiverStart_doesNotInterruptNearbyAdvertisingOrActivePairing() = runTest(dispatcher) {
        val events = mutableListOf<String>()
        val controller = ProductionDiscoveryController.forTesting(
            runtimeScope = backgroundScope,
            transportFactory = { RecordingNearbyTransport(events) }
        )
        val lanController = ProductionLanController.forTesting(
            networkScopeFactory = {
                LanNetworkScope().apply {
                    updateNetworkStateForTesting(
                        LanNetworkState.Available(
                            localAddresses = listOf(InetAddress.getByName("127.0.0.1")),
                            subnets = listOf(SubnetPrefix(InetAddress.getByName("127.0.0.1"), 8)),
                            generation = 1L
                        )
                    )
                }
            }
        )
        val runtime = TransferRuntime.forTesting(
            discoveryController = controller,
            lanController = lanController,
            persistentTrustManager = PersistentTrustManager(JvmDeviceIdentityKeyStore(), InMemoryPeerStore())
        )
        runtime.attachServiceScope(this)
        advanceUntilIdle()

        assertTrue(controller.startAdvertising("Pixel 9"))
        advanceUntilIdle()
        assertTrue(runtime.receiveReadinessState.value is ReceiveReadinessUiState.Advertising)

        runtime.setPairingStateForTesting(
            PairingUiState.Verifying(
                peerId = PeerId("nearby-1"),
                peerName = "Sender Phone",
                authDigits = "849201"
            )
        )

        assertTrue(
            runtime.dispatch(
                TransferRuntimeCommand.StartLanReceiver(
                    localDeviceName = "Pixel 9",
                    idleAutoStart = true
                )
            )
        )
        advanceUntilIdle()

        assertTrue(runtime.receiveReadinessState.value is ReceiveReadinessUiState.Advertising)
        assertTrue(runtime.pairingState.value is PairingUiState.Verifying)
        assertFalse(events.contains("stopAdvertising"))

        runtime.detachServiceScope()?.join()
    }

    @Test
    fun nearbySenderPairing_callsInitiateConnectionBeforeStopDiscovery() = runTest(dispatcher) {
        val events = mutableListOf<String>()
        val controller = ProductionDiscoveryController.forTesting(
            runtimeScope = backgroundScope,
            transportFactory = { RecordingNearbyTransport(events) }
        )
        val runtime = TransferRuntime.forTesting(discoveryController = controller)
        runtime.attachServiceScope(this)
        advanceUntilIdle()

        assertTrue(controller.startDiscovery())
        testScheduler.runCurrent()
        assertTrue(runtime.discoveryState.value is DiscoveryUiState.Searching)

        val batchId = BatchId("12345678-1234-4234-9234-123456789abc")
        val itemId = ItemId("11111111-1111-4111-8111-111111111111")
        val batch = TransferBatch(
            id = batchId,
            items = listOf(TransferItem(itemId, "photo.png", "image/png", 64L))
        )
        SelectedTransferStore.store(batch, mapOf(itemId to SourceHandle("content://sample/photo.png")))

        assertTrue(
            runtime.dispatch(
                TransferRuntimeCommand.StartNearbySenderPairing(
                    selectionId = batchId,
                    peerId = PeerId("endpoint-abc"),
                    peerDisplayName = "SM-J737S",
                    localDeviceName = "CPH2371"
                )
            )
        )
        testScheduler.runCurrent()
        kotlinx.coroutines.yield()
        testScheduler.runCurrent()

        val initIdx = events.indexOf("initiateConnection:endpoint-abc")
        val stopDiscIdx = events.indexOf("stopDiscovery")
        assertTrue("Expected initiateConnection in $events", initIdx >= 0)
        assertTrue("Expected stopDiscovery after initiateConnection in $events", stopDiscIdx > initIdx)

        runtime.detachServiceScope()?.join()
    }

    @Test
    fun shouldAutoStartTrustedLanReceiver_blocksDuringNearbyAdvertisingOrHotspotHost() {
        assertFalse(
            shouldAutoStartTrustedLanReceiver(
                hasTrustedPeers = true,
                lanReceiverState = LanReceiverRuntimeState.Idle,
                isSessionActive = false,
                pairingState = PairingUiState.Idle,
                isNearbyAdvertisingActive = true,
                lanSenderHostState = LanSenderHostState.Idle
            )
        )
        assertFalse(
            shouldAutoStartTrustedLanReceiver(
                hasTrustedPeers = true,
                lanReceiverState = LanReceiverRuntimeState.Idle,
                isSessionActive = false,
                pairingState = PairingUiState.Idle,
                isNearbyAdvertisingActive = false,
                lanSenderHostState = LanSenderHostState.Starting
            )
        )
    }

    @Test
    fun approvePeerEnrollment_persistsTrustedPeerWithoutActiveServiceScope() = runTest(dispatcher) {
        val identity = JvmDeviceIdentityKeyStore()
        val peerStore = InMemoryPeerStore()
        val runtime = TransferRuntime.forTesting(
            persistentTrustManager = PersistentTrustManager(identity, peerStore)
        )
        val verified = createVerifiedPeer(identity.getFingerprint())
        runtime.stageVerifiedPeerForEnrollment(verified)

        assertTrue(
            runtime.dispatch(
                TransferRuntimeCommand.ApprovePeerEnrollment(verified.fingerprintHex)
            )
        )
        advanceUntilIdle()

        assertNull(runtime.trustState.value.pendingEnrollment)
        val persisted = withContext(Dispatchers.Default) {
            withTimeout(2_000L) {
                peerStore.observeAll().first { peers ->
                    peers.any { it.peerFingerprintHex == verified.fingerprintHex }
                }
            }
        }
        assertTrue(persisted.any { it.peerFingerprintHex == verified.fingerprintHex })
    }

    @Test
    fun idleLanReceiverStart_preservesPairingFailedState() = runTest(dispatcher) {
        val lanController = ProductionLanController.forTesting(
            networkScopeFactory = {
                LanNetworkScope().apply {
                    updateNetworkStateForTesting(
                        LanNetworkState.Available(
                            localAddresses = listOf(InetAddress.getByName("127.0.0.1")),
                            subnets = listOf(SubnetPrefix(InetAddress.getByName("127.0.0.1"), 8)),
                            generation = 1L
                        )
                    )
                }
            }
        )
        val runtime = TransferRuntime.forTesting(
            lanController = lanController,
            persistentTrustManager = PersistentTrustManager(JvmDeviceIdentityKeyStore(), InMemoryPeerStore())
        )
        runtime.attachServiceScope(backgroundScope)
        advanceUntilIdle()

        val failure = PairingUiState.Failed("Connection Failed", "Outgoing connection failed")
        runtime.setPairingStateForTesting(failure)

        assertTrue(
            runtime.dispatch(
                TransferRuntimeCommand.StartLanReceiver(
                    localDeviceName = "SM-J737S",
                    idleAutoStart = true
                )
            )
        )
        advanceUntilIdle()

        assertEquals(failure, runtime.pairingState.value)
        runtime.detachServiceScope()?.join()
    }

    @Test
    fun userInitiatedPause_keepsTransferPausedWordingInsteadOfConnectionInterrupted() {
        kotlinx.coroutines.runBlocking {
            withTimeout(10_000L) {
                val scope = kotlinx.coroutines.CoroutineScope(
                    kotlinx.coroutines.SupervisorJob() + Dispatchers.Default
                )
                val runtime = TransferRuntime.forTesting()
                runtime.attachServiceScope(scope)
                try {
                    val itemId = ItemId(UUID.randomUUID().toString())
                    val batchId = BatchId(UUID.randomUUID().toString())
                    val sessionId = SessionId(UUID.randomUUID().toString())
                    val payload = ByteArray(128) { it.toByte() }
                    val digestHex = "a".repeat(64)
                    val batch = TransferBatch(
                        id = batchId,
                        items = listOf(TransferItem(itemId, "big.bin", "application/octet-stream", payload.size.toLong()))
                    )
                    val manifest = dev.glide.core.resume.ResumeBatchManifest(
                        sessionId = sessionId,
                        batchId = batchId,
                        senderFingerprint = Sha256Digest("1".repeat(64)),
                        receiverFingerprint = Sha256Digest("2".repeat(64)),
                        items = listOf(
                            dev.glide.core.resume.ResumeBatchManifest.Item(
                                id = itemId,
                                name = "big.bin",
                                relativePath = null,
                                sizeBytes = payload.size.toLong(),
                                chunkSize = 64,
                                rootHash = Sha256Digest("b".repeat(64)),
                                digest = Sha256Digest(digestHex)
                            )
                        )
                    )
                    val transport = RecordingNearbyTransport(mutableListOf())
                    val sourceAccess = object : SourceAccess {
                        override suspend fun validateSource(handle: SourceHandle) =
                            SourceMetadata("big.bin", "application/octet-stream", payload.size.toLong())
                        override suspend fun openSource(handle: SourceHandle) = ByteArrayInputStream(payload)
                    }
                    val receiveStore = object : ReceiveStore {
                        override suspend fun hasAvailableSpace(requiredBytes: Long) = true
                        override suspend fun prepareStaging(
                            sessionId: SessionId,
                            itemId: ItemId,
                            expectedBytes: Long,
                            displayName: String,
                            mimeType: String,
                            relativePath: String?
                        ) = StagingHandle("stage-${itemId.value}")
                        override suspend fun openStagingOutput(handle: StagingHandle) = ByteArrayOutputStream()
                        override suspend fun commitVerified(handle: StagingHandle, digest: Sha256Digest) =
                            CommittedFileHandle("committed-${handle.value}")
                        override suspend fun discardStaging(handle: StagingHandle) {}
                    }
                    val coordinator = TransferCoordinator(
                        sessionId = sessionId,
                        role = DeviceRole.Sender,
                        peerId = PeerId("peer-pause"),
                        localDisplayName = "REDMI",
                        transport = transport,
                        sourceAccess = sourceAccess,
                        receiveStore = receiveStore,
                        scope = scope,
                        senderBatch = batch,
                        sourceMap = mapOf(itemId to SourceHandle("content://sample/big.bin")),
                        resumeBatch = dev.glide.core.resume.ResumeBatchReconnect(
                            manifest = manifest,
                            receiverVerifiedCount = 0,
                            localInitiated = true
                        )
                    )
                    assertTrue(runtime.attachCoordinatorForTesting(coordinator, "OPPO Reno7 5G"))
                    assertTrue(runtime.dispatch(TransferRuntimeCommand.Pause(sessionId.value, "USER_PAUSED")))

                    val paused = withContext(Dispatchers.Default) {
                        runtime.transferState.first { it is TransferUiState.Paused } as TransferUiState.Paused
                    }
                    // Give observeCoordinator a chance to run after finalizeTerminalCoordinator.
                    kotlinx.coroutines.delay(150L)
                    val settled = runtime.transferState.value as TransferUiState.Paused
                    assertEquals(sessionId.value, paused.sessionId)
                    assertEquals("Transfer paused", settled.statusMessage)
                } finally {
                    runtime.detachServiceScope()?.join()
                    scope.coroutineContext[kotlinx.coroutines.Job]?.cancel()
                }
            }
        }
    }

    @Test
    fun idleLanReceiverStart_recoversAfterNearbyAdvertisingStopped() = runTest(dispatcher) {
        val events = mutableListOf<String>()
        val transport = RecordingNearbyTransport(events)
        val controller = ProductionDiscoveryController.forTesting(
            runtimeScope = backgroundScope,
            transportFactory = { transport }
        )
        val lanController = ProductionLanController.forTesting(
            networkScopeFactory = {
                LanNetworkScope().apply {
                    updateNetworkStateForTesting(
                        LanNetworkState.Available(
                            localAddresses = listOf(InetAddress.getByName("127.0.0.1")),
                            subnets = listOf(SubnetPrefix(InetAddress.getByName("127.0.0.1"), 8)),
                            generation = 1L
                        )
                    )
                }
            }
        )
        val runtime = TransferRuntime.forTesting(
            discoveryController = controller,
            lanController = lanController,
            persistentTrustManager = PersistentTrustManager(JvmDeviceIdentityKeyStore(), InMemoryPeerStore())
        )
        val serviceScope = kotlinx.coroutines.CoroutineScope(
            kotlinx.coroutines.SupervisorJob() + Dispatchers.IO
        )
        runtime.attachServiceScope(serviceScope)
        try {
            assertTrue(controller.startAdvertising("REDMI Note 17 5G"))
            testScheduler.runCurrent()
            assertTrue(runtime.isNearbyAdvertisingActive.value)

            transport.advertisingEvents.emit(
                AdvertisingEvent.ConnectionInitiated(PeerDevice(PeerId("nearby-1"), "OPPO Reno7 5G"), "849201")
            )
            testScheduler.runCurrent()
            assertTrue(runtime.receiveReadinessState.value is ReceiveReadinessUiState.IncomingConnection)

            controller.stopAdvertising()
            assertFalse(runtime.isNearbyAdvertisingActive.value)

            assertTrue(
                runtime.dispatch(
                    TransferRuntimeCommand.StartLanReceiver(
                        localDeviceName = "REDMI Note 17 5G",
                        idleAutoStart = true
                    )
                )
            )
            val ready = withContext(Dispatchers.Default) {
                withTimeout(5_000L) {
                    runtime.lanReceiverState.first { it is LanReceiverRuntimeState.Ready }
                }
            }
            assertTrue(ready is LanReceiverRuntimeState.Ready)
        } finally {
            lanController.stopAll()
            runtime.detachServiceScope()?.join()
            serviceScope.coroutineContext[kotlinx.coroutines.Job]?.cancel()
        }
    }

    @Test
    fun rejectedNearbyPairing_stopsAdvertisingAndAllowsIdleLanRecovery() = runTest(dispatcher) {
        val events = mutableListOf<String>()
        val transport = RecordingNearbyTransport(events)
        val controller = ProductionDiscoveryController.forTesting(
            runtimeScope = backgroundScope,
            transportFactory = { transport }
        )
        val lanController = ProductionLanController.forTesting(
            networkScopeFactory = {
                LanNetworkScope().apply {
                    updateNetworkStateForTesting(
                        LanNetworkState.Available(
                            localAddresses = listOf(InetAddress.getByName("127.0.0.1")),
                            subnets = listOf(SubnetPrefix(InetAddress.getByName("127.0.0.1"), 8)),
                            generation = 1L
                        )
                    )
                }
            }
        )
        val runtime = TransferRuntime.forTesting(
            discoveryController = controller,
            lanController = lanController,
            persistentTrustManager = PersistentTrustManager(JvmDeviceIdentityKeyStore(), InMemoryPeerStore())
        )
        val serviceScope = kotlinx.coroutines.CoroutineScope(
            kotlinx.coroutines.SupervisorJob() + Dispatchers.IO
        )
        runtime.attachServiceScope(serviceScope)
        try {
            assertTrue(
                runtime.dispatch(
                    TransferRuntimeCommand.StartReceiveAvailability("OPPO Reno7 5G")
                )
            )
            testScheduler.runCurrent()
            assertTrue(runtime.isNearbyAdvertisingActive.value)

            val remote = PeerDevice(PeerId("nearby-2"), "REDMI Note 17 5G")
            transport.connectionEvents.emit(ConnectionEvent.Initiated(remote, "482910"))
            withContext(Dispatchers.Default) {
                withTimeout(5_000L) {
                    runtime.pairingState.first { it is PairingUiState.Verifying }
                }
            }

            transport.connectionEvents.emit(ConnectionEvent.Rejected(remote.id))
            withContext(Dispatchers.Default) {
                withTimeout(5_000L) {
                    runtime.pairingState.first { it is PairingUiState.Failed }
                }
            }

            assertFalse(runtime.isNearbyAdvertisingActive.value)

            assertTrue(
                runtime.dispatch(
                    TransferRuntimeCommand.StartLanReceiver(
                        localDeviceName = "OPPO Reno7 5G",
                        idleAutoStart = true
                    )
                )
            )
            val ready = withContext(Dispatchers.Default) {
                withTimeout(5_000L) {
                    runtime.lanReceiverState.first { it is LanReceiverRuntimeState.Ready }
                }
            }
            assertTrue(ready is LanReceiverRuntimeState.Ready)
        } finally {
            lanController.stopAll()
            runtime.detachServiceScope()?.join()
            serviceScope.coroutineContext[kotlinx.coroutines.Job]?.cancel()
        }
    }

    @Test
    fun completedSenderSession_disconnectsTransportOnFinalize_whileReceiverStaysOpen() {
        kotlinx.coroutines.runBlocking {
            withTimeout(10_000L) {
            class LoopbackTransport(val localPeerId: PeerId) : TransferTransport {
                lateinit var remote: LoopbackTransport
                val controlChannel = Channel<ControlMessage>(Channel.UNLIMITED)
                val streamChannel = Channel<IncomingStream>(Channel.UNLIMITED)
                val progressChannel = Channel<BulkProgress>(Channel.UNLIMITED)
                val prepared = ConcurrentHashMap<BulkRef, ByteArray>()
                @Volatile var disconnectCalls = 0

                override suspend fun startDiscovery(serviceId: String) = emptyFlow<DiscoveryEvent>()
                override suspend fun stopDiscovery() {}
                override suspend fun startAdvertising(serviceId: String, localDeviceName: String) = emptyFlow<AdvertisingEvent>()
                override suspend fun stopAdvertising() {}
                override suspend fun initiateConnection(peerId: PeerId, localDeviceName: String) {}
                override suspend fun acceptConnection(peerId: PeerId) {}
                override suspend fun rejectConnection(peerId: PeerId) {}
                override fun observeConnectionEvents() = emptyFlow<ConnectionEvent>()
                override suspend fun sendControl(peerId: PeerId, payload: ByteArray) {
                    remote.controlChannel.send(ControlMessage(localPeerId, payload))
                }
                override fun observeControl() = controlChannel.receiveAsFlow()
                override suspend fun prepareStream(streamSource: InputStreamProvider): BulkRef {
                    val ref = BulkRef("ref-${prepared.size + 1}")
                    prepared[ref] = streamSource.openStream().use { it.readBytes() }
                    return ref
                }
                override suspend fun markItemReady(bulkRef: BulkRef) {}
                override suspend fun sendStream(peerId: PeerId, bulkRef: BulkRef): Flow<BulkProgress> = flowFromBytes(bulkRef)
                override suspend fun sendStream(peerId: PeerId, bulkRef: BulkRef, streamSource: InputStreamProvider): Flow<BulkProgress> {
                    prepared.putIfAbsent(bulkRef, streamSource.openStream().use { it.readBytes() })
                    return flowFromBytes(bulkRef)
                }
                private fun flowFromBytes(bulkRef: BulkRef): Flow<BulkProgress> = kotlinx.coroutines.flow.flow {
                    val bytes = prepared[bulkRef] ?: ByteArray(0)
                    remote.streamChannel.send(IncomingStream(localPeerId, bulkRef, ByteArrayInputStream(bytes)))
                    val total = bytes.size.toLong()
                    emit(BulkProgress(bulkRef, total, true))
                    remote.progressChannel.send(BulkProgress(bulkRef, total, true))
                }
                override fun observeIncomingStream() = streamChannel.receiveAsFlow()
                override fun observeBulkProgress() = progressChannel.receiveAsFlow()
                override suspend fun cancelPayload(bulkRef: BulkRef) {}
                override suspend fun disconnect(peerId: PeerId) {
                    disconnectCalls++
                }
            }

            val sTransport = LoopbackTransport(PeerId("sender-1"))
            val rTransport = LoopbackTransport(PeerId("receiver-1"))
            sTransport.remote = rTransport
            rTransport.remote = sTransport

            val payload = "smooth-nearby-payload".toByteArray()
            val itemId = ItemId(UUID.randomUUID().toString())
            val batch = TransferBatch(
                id = BatchId(UUID.randomUUID().toString()),
                items = listOf(TransferItem(itemId, "sample.txt", "text/plain", payload.size.toLong()))
            )
            val sourceHandle = SourceHandle("content://smooth/sample.txt")

            val sourceAccess = object : SourceAccess {
                override suspend fun validateSource(handle: SourceHandle) =
                    SourceMetadata("sample.txt", "text/plain", payload.size.toLong())
                override suspend fun openSource(handle: SourceHandle) = ByteArrayInputStream(payload)
            }
            val receiveStore = object : ReceiveStore {
                override suspend fun hasAvailableSpace(requiredBytes: Long) = true
                override suspend fun prepareStaging(
                    sessionId: SessionId,
                    itemId: ItemId,
                    expectedBytes: Long,
                    displayName: String,
                    mimeType: String,
                    relativePath: String?
                ) = StagingHandle("stage-${itemId.value}")
                override suspend fun openStagingOutput(handle: StagingHandle) = ByteArrayOutputStream()
                override suspend fun commitVerified(handle: StagingHandle, digest: Sha256Digest) =
                    CommittedFileHandle("committed-${handle.value}")
                override suspend fun discardStaging(handle: StagingHandle) {}
            }

            val senderScope = kotlinx.coroutines.CoroutineScope(kotlinx.coroutines.SupervisorJob() + Dispatchers.Default)
            val receiverScope = kotlinx.coroutines.CoroutineScope(kotlinx.coroutines.SupervisorJob() + Dispatchers.Default)
            val senderRuntime = TransferRuntime.forTesting()
            val receiverRuntime = TransferRuntime.forTesting()
            senderRuntime.attachServiceScope(senderScope)
            receiverRuntime.attachServiceScope(receiverScope)

            val sessionId = SessionId(UUID.randomUUID().toString())
            val senderCoordinator = TransferCoordinator(
                sessionId = sessionId,
                role = DeviceRole.Sender,
                peerId = rTransport.localPeerId,
                localDisplayName = "Sender",
                transport = sTransport,
                sourceAccess = sourceAccess,
                receiveStore = receiveStore,
                scope = senderScope,
                senderBatch = batch,
                sourceMap = mapOf(itemId to sourceHandle)
            )
            val receiverCoordinator = TransferCoordinator(
                sessionId = sessionId,
                role = DeviceRole.Receiver,
                peerId = sTransport.localPeerId,
                localDisplayName = "Receiver",
                transport = rTransport,
                sourceAccess = sourceAccess,
                receiveStore = receiveStore,
                scope = receiverScope
            )

            assertTrue(receiverRuntime.attachCoordinatorForTesting(receiverCoordinator, "Sender"))
            assertTrue(senderRuntime.attachCoordinatorForTesting(senderCoordinator, "Receiver"))

            val awaiting = withContext(Dispatchers.Default) {
                receiverRuntime.transferState.first { it is TransferUiState.AwaitingConsent } as TransferUiState.AwaitingConsent
            }
            assertTrue(receiverRuntime.dispatch(TransferRuntimeCommand.AcceptOffer(awaiting.sessionId)))

            withContext(Dispatchers.Default) {
                senderRuntime.transferState.first { it is TransferUiState.Completed }
                receiverRuntime.transferState.first { it is TransferUiState.Completed }
                while (sTransport.disconnectCalls == 0) {
                    kotlinx.coroutines.delay(10L)
                }
            }

            assertEquals(1, sTransport.disconnectCalls)
            assertEquals(0, rTransport.disconnectCalls)

            senderRuntime.detachServiceScope()?.join()
            receiverRuntime.detachServiceScope()?.join()
        }
        }
    }

    private fun createVerifiedPeer(verifierFingerprint: String): VerifiedPeerIdentity {
        val generator = KeyPairGenerator.getInstance("EC")
        generator.initialize(ECGenParameterSpec("secp256r1"))
        val signer = generator.generateKeyPair()
        val signerFingerprint = PeerIdentityVerifier.deriveFingerprint(signer.public.encoded)
        val capabilities = setOf("stream-v1", "sha256", "folder-v1", "identity-v1")
        val context = IdentityProofVerificationContext(
            activeSessionId = "11111111-1111-4111-8111-111111111111",
            challengeMessageId = "22222222-2222-4222-8222-222222222222",
            signerRole = "sender",
            verifierRole = "receiver",
            verifierFingerprintHex = verifierFingerprint,
            challengeNonceHex = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff",
            channelBindingHex = "ffeeddccbbaa99887766554433221100ffeeddccbbaa99887766554433221100",
            negotiatedCapabilities = capabilities
        )
        val transcript = IdentityResumeTranscript.identityProofBytes(
            activeSessionId = context.activeSessionId,
            challengeMessageId = context.challengeMessageId,
            signerRole = context.signerRole,
            verifierRole = context.verifierRole,
            signerFingerprintHex = signerFingerprint,
            verifierFingerprintHex = context.verifierFingerprintHex,
            challengeNonceHex = context.challengeNonceHex,
            channelBindingHex = context.channelBindingHex,
            capabilityHashHex = IdentityResumeTranscript.capabilityHashHex(capabilities)
        )
        val signature = PeerIdentityVerifier.signTranscript(signer.private, transcript)
        return IdentityProofVerifier.verify(
            context = context,
            response = IdentityResponseDto(
                profile = IdentityResumeTranscript.IDENTITY_PROFILE,
                challengeMessageId = context.challengeMessageId,
                challengeNonceHex = context.challengeNonceHex,
                signerFingerprintHex = signerFingerprint,
                publicKeyDerHex = with(PeerIdentityVerifier) { signer.public.encoded.toHex() },
                signatureHex = with(PeerIdentityVerifier) { signature.toHex() }
            ),
            displayName = "Smooth Peer"
        )
    }
}
