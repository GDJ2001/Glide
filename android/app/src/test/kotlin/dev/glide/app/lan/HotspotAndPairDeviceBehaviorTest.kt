package dev.glide.app.lan

import android.content.pm.PermissionInfo
import dev.glide.app.MainActivity
import dev.glide.app.permission.PermissionPolicy
import dev.glide.app.shouldAutoStartTrustedLanReceiver
import dev.glide.app.service.TransferRuntime
import dev.glide.app.ui.pairing.PairingUiState
import dev.glide.core.domain.PeerId
import dev.glide.core.identity.PeerIdentityVerifier
import dev.glide.core.identity.PersistentIdentityStore
import dev.glide.core.identity.PersistentTrustManager
import dev.glide.core.identity.TrustedPeerStore
import dev.glide.transport.lan.LanTransferTransport
import dev.glide.transport.lan.discovery.NsdClientWrapper
import dev.glide.transport.lan.discovery.NsdDiscoveredService
import dev.glide.transport.lan.discovery.NsdDiscoveryAdapter
import dev.glide.transport.lan.discovery.NsdDiscoveryCallback
import dev.glide.transport.lan.discovery.NsdRegistrationCallback
import dev.glide.transport.lan.discovery.NsdResolveCallback
import dev.glide.transport.lan.network.LanNetworkScope
import dev.glide.transport.lan.network.LanNetworkState
import dev.glide.transport.lan.network.SubnetPrefix
import dev.glide.transport.lan.pairing.InvitationAuthority
import dev.glide.transport.lan.tls.LanLeaseIdentity
import dev.glide.transport.lan.tls.LanListener
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.InetAddress
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.spec.ECGenParameterSpec

class HotspotAndPairDeviceBehaviorTest {

    private class InMemoryIdentityStore : PersistentIdentityStore {
        private var kp: KeyPair? = KeyPairGenerator.getInstance("EC")
            .apply { initialize(ECGenParameterSpec("secp256r1")) }
            .generateKeyPair()
        override fun hasIdentity(): Boolean = kp != null
        override fun getOrCreatePublicKeyDer(): ByteArray = kp!!.public.encoded
        override fun getFingerprint(): String = PeerIdentityVerifier.deriveFingerprint(getOrCreatePublicKeyDer())
        override fun signTranscript(transcript: ByteArray): ByteArray =
            PeerIdentityVerifier.signTranscript(kp!!.private, transcript)
        override fun deleteIdentity() { kp = null }
    }

    private class EmptyPeerStore : TrustedPeerStore {
        private val flow = MutableStateFlow<List<dev.glide.core.domain.TrustedPeerRecord>>(emptyList())
        override fun observeAll(): Flow<List<dev.glide.core.domain.TrustedPeerRecord>> = flow
        override suspend fun getAll() = flow.value
        override suspend fun getByFingerprint(fingerprintHex: String) = null
        override suspend fun upsert(peer: dev.glide.core.domain.TrustedPeerRecord) {}
        override suspend fun updateLastSeen(fingerprintHex: String, lastSeenAtMs: Long) {}
        override suspend fun revoke(fingerprintHex: String) {}
        override suspend fun revokeAll() {}
        override suspend fun count() = 0
    }

    private class FakeNsdClient : NsdClientWrapper {
        var registerCalls = 0
        var unregisterCalls = 0
        override fun registerService(
            serviceName: String,
            serviceType: String,
            port: Int,
            attributes: Map<String, String>,
            callback: NsdRegistrationCallback
        ) {
            registerCalls++
        }
        override fun unregisterService(callback: NsdRegistrationCallback) {
            unregisterCalls++
            callback.onServiceUnregistered()
        }
        override fun discoverServices(serviceType: String, callback: NsdDiscoveryCallback) {}
        override fun stopServiceDiscovery(callback: NsdDiscoveryCallback) {}
        override fun resolveService(service: NsdDiscoveredService, callback: NsdResolveCallback) {}
    }

    @Test
    fun stopNsdAdvertisingOnly_preservesSubnetPresenceBeaconWithPairReadyFlag(): Unit = runBlocking {
        val scope = LanNetworkScope(null, null)
        scope.updateNetworkStateForTesting(
            LanNetworkState.Available(
                network = null,
                localAddresses = listOf(InetAddress.getByName("127.0.0.1")),
                subnets = listOf(SubnetPrefix(InetAddress.getByName("127.0.0.0"), 8)),
                generation = 1L
            )
        )
        val fakeNsd = FakeNsdClient()
        val adapter = NsdDiscoveryAdapter(fakeNsd, scope, allowLoopbackForTesting = true)
        val transport = LanTransferTransport(
            networkScope = scope,
            allowLoopbackForTesting = true,
            customNsdDiscoveryAdapter = adapter
        )
        val trustManager = PersistentTrustManager(InMemoryIdentityStore(), EmptyPeerStore()).apply { initialize() }
        val identity = LanLeaseIdentity.create(preferAndroidKeyStore = false)
        val listener = LanListener(
            identity = identity,
            networkScope = scope,
            bindAddress = InetAddress.getByName("127.0.0.1"),
            port = 0,
            allowLoopbackForTesting = true
        )

        try {
            transport.attachServerListener(listener, InvitationAuthority())
            transport.configureTrustedReceive(trustManager, "Hotspot Host")
            transport.advertiseTrustedListener(
                deviceName = "Hotspot Host",
                presenceId = "0123456789abcdef0123456789abcdef",
                enableNsd = true,
                isPairReady = true
            )
            assertEquals(1, fakeNsd.registerCalls)
            val beaconPort = transport.subnetPresenceBeacon.activeResponderPort
            assertTrue(beaconPort > 0)

            // Simulates NSD RegistrationStatus.Failed triggering stopNsdAdvertisingOnly()
            transport.stopNsdAdvertisingOnly()
            assertEquals(1, fakeNsd.unregisterCalls)
            assertTrue(transport.subnetPresenceBeacon.activeResponderPort > 0)

            val discovered = transport.subnetPresenceBeacon.probeOnce(
                timeoutMs = 700L,
                targetPortOverride = beaconPort
            )
            val candidate = discovered.single()
            assertEquals("Hotspot Host", candidate.displayName)
            assertTrue(candidate.isPairReady)
        } finally {
            transport.close()
            listener.close()
            identity.close()
        }
    }

    @Test
    fun android17PermissionHelpers_andAutoStartGuard_behaveSafely() {
        assertTrue(PermissionPolicy.lanTransferPermissions(37).contains(PermissionPolicy.PERMISSION_ACCESS_LOCAL_NETWORK))
        assertTrue(PermissionPolicy.nearbyTransferPermissions(37).contains(PermissionPolicy.PERMISSION_ACCESS_LOCAL_NETWORK))
        assertTrue(PermissionPolicy.isNonDangerousPermissionLevel(PermissionInfo.PROTECTION_NORMAL))
        assertFalse(PermissionPolicy.isNonDangerousPermissionLevel(PermissionInfo.PROTECTION_DANGEROUS))

        assertTrue(
            shouldAutoStartTrustedLanReceiver(
                hasTrustedPeers = true,
                lanReceiverState = LanReceiverRuntimeState.Idle,
                isSessionActive = false,
                pairingState = PairingUiState.Idle,
                isPairOnlyActive = false
            )
        )
        assertFalse(
            shouldAutoStartTrustedLanReceiver(
                hasTrustedPeers = true,
                lanReceiverState = LanReceiverRuntimeState.Idle,
                isSessionActive = false,
                pairingState = PairingUiState.Idle,
                isPairOnlyActive = true
            )
        )
        assertFalse(
            shouldAutoStartTrustedLanReceiver(
                hasTrustedPeers = false,
                lanReceiverState = LanReceiverRuntimeState.Idle,
                isSessionActive = false,
                pairingState = PairingUiState.Idle
            )
        )
        assertTrue(
            shouldAutoStartTrustedLanReceiver(
                hasTrustedPeers = false,
                lanReceiverState = LanReceiverRuntimeState.Idle,
                isSessionActive = false,
                pairingState = PairingUiState.Idle,
                allowUnpairedPresence = true
            )
        )
        assertFalse(LanPairOnlyState.Success("OPPO Reno7 5G").isActivePairingSession)
        assertFalse(LanPairOnlyState.Failed("Timed out").isActivePairingSession)
        assertTrue(
            shouldAutoStartTrustedLanReceiver(
                hasTrustedPeers = true,
                lanReceiverState = LanReceiverRuntimeState.Idle,
                isSessionActive = false,
                pairingState = PairingUiState.Idle,
                isPairOnlyActive = LanPairOnlyState.Success("OPPO Reno7 5G").isActivePairingSession
            )
        )
        assertTrue(
            shouldAutoStartTrustedLanReceiver(
                hasTrustedPeers = true,
                lanReceiverState = LanReceiverRuntimeState.Idle,
                isSessionActive = false,
                pairingState = PairingUiState.Idle,
                isPairOnlyActive = LanPairOnlyState.Failed("Timed out").isActivePairingSession
            )
        )
    }

    @Test
    fun deduplicatePairReadyCandidates_collapsesRotatedPortsAndExcludesSelf() {
        val now = 100_000L
        val rotated = listOf(
            dev.glide.transport.lan.discovery.NsdDiscoveryAdapter.TrustedReconnectCandidate(
                displayName = "OPPO Reno7 5G",
                address = "192.168.0.125",
                port = 44407,
                presenceId = "11111111111111111111111111111111",
                observedAtMs = now - 5_000L,
                networkGeneration = 1L,
                isPairReady = true,
                deviceType = "phone"
            ),
            dev.glide.transport.lan.discovery.NsdDiscoveryAdapter.TrustedReconnectCandidate(
                displayName = "OPPO Reno7 5G",
                address = "192.168.0.125",
                port = 46593,
                presenceId = "22222222222222222222222222222222",
                observedAtMs = now - 2_000L,
                networkGeneration = 1L,
                isPairReady = true,
                deviceType = "phone"
            ),
            dev.glide.transport.lan.discovery.NsdDiscoveryAdapter.TrustedReconnectCandidate(
                displayName = "OPPO Reno7 5G",
                address = "192.168.0.125",
                port = 35469,
                presenceId = "33333333333333333333333333333333",
                observedAtMs = now - 500L,
                networkGeneration = 1L,
                isPairReady = true,
                deviceType = "phone"
            ),
            dev.glide.transport.lan.discovery.NsdDiscoveryAdapter.TrustedReconnectCandidate(
                displayName = "Self Phone",
                address = "192.168.0.207",
                port = 39647,
                presenceId = "44444444444444444444444444444444",
                observedAtMs = now - 100L,
                networkGeneration = 1L,
                isPairReady = true,
                deviceType = "phone"
            )
        )
        val result = ProductionLanController.deduplicatePairReadyCandidates(
            candidates = rotated,
            localAddresses = setOf("192.168.0.207"),
            localPorts = setOf(39647),
            nowMs = now
        )
        assertEquals(1, result.size)
        assertEquals(35469, result.single().port)
        assertEquals("OPPO Reno7 5G", result.single().displayName)
    }

    @Test
    fun startPairReadyWindow_doesNotReuseCancelledReceiverListener() = runBlocking {
        val controller = ProductionLanController.forTesting(
            networkScopeFactory = {
                LanNetworkScope(null, null).apply {
                    updateNetworkStateForTesting(
                        LanNetworkState.Available(
                            network = null,
                            localAddresses = listOf(InetAddress.getByName("127.0.0.1")),
                            subnets = listOf(SubnetPrefix(InetAddress.getByName("127.0.0.0"), 8)),
                            generation = 1L
                        )
                    )
                }
            }
        )
        val trustManager = PersistentTrustManager(InMemoryIdentityStore(), EmptyPeerStore()).apply { initialize() }
        val receiverScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        val pairScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)

        try {
            assertTrue(controller.startReceiver(receiverScope, "Receiver Host") { _, _ -> })
            val ready = withTimeout(5_000L) {
                controller.receiverState.first { it is LanReceiverRuntimeState.Ready }
            } as LanReceiverRuntimeState.Ready
            val deadPort = ready.invitation.endpoints.first().port

            receiverScope.cancel()
            delay(50L)

            assertTrue(controller.startPairReadyWindow(pairScope, "Pair Host", trustManager))
            val pairReady = withTimeout(5_000L) {
                controller.pairOnlyState.first { it is LanPairOnlyState.TargetReady }
            } as LanPairOnlyState.TargetReady
            val activePort = pairReady.endpointsSummary.substringAfter(":").trim().toInt()
            assertNotEquals(deadPort, activePort)

            val probe = java.net.Socket()
            probe.use {
                it.connect(java.net.InetSocketAddress(InetAddress.getByName("127.0.0.1"), activePort), 1_000)
            }
        } finally {
            controller.stopAll()
            receiverScope.cancel()
            pairScope.cancel()
        }
    }

    @Test
    fun detachServiceScope_transitionsConnectingWithoutCoordinatorToFailed() {
        val runtime = TransferRuntime.forTesting()
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Unconfined)
        try {
            runtime.attachServiceScope(scope)
            runtime.prepareForNewTransfer(
                PairingUiState.Connecting(
                    peerId = PeerId("saved-peer"),
                    peerName = "Glide device"
                )
            )
            runtime.detachServiceScope()
            assertFalse(runtime.isServiceAttached.value)
            assertTrue(runtime.pairingState.value is PairingUiState.Failed)
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun startSenderHotspotHost_configuresTrustedReceiveForEnrolledPeer() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        val peerIdentity = InMemoryIdentityStore()
        val hostIdentity = InMemoryIdentityStore()
        val peerPubHex = peerIdentity.getOrCreatePublicKeyDer().joinToString("") { "%02x".format(it.toInt() and 0xFF) }
        val peerFpHex = peerIdentity.getFingerprint()
        val trustedPeer = dev.glide.core.domain.TrustedPeerRecord(
            peerFingerprintHex = peerFpHex,
            publicKeyDerHex = peerPubHex,
            displayName = "Paired Laptop",
            pairedAtMs = 1_000L,
            lastSeenAtMs = 1_000L
        )
        val hostTrust = PersistentTrustManager(
            hostIdentity,
            object : TrustedPeerStore {
                private val flow = MutableStateFlow(listOf(trustedPeer))
                override fun observeAll(): Flow<List<dev.glide.core.domain.TrustedPeerRecord>> = flow
                override suspend fun getAll() = flow.value
                override suspend fun getByFingerprint(fingerprintHex: String) =
                    flow.value.firstOrNull { it.peerFingerprintHex.equals(fingerprintHex, ignoreCase = true) }
                override suspend fun upsert(peer: dev.glide.core.domain.TrustedPeerRecord) {}
                override suspend fun updateLastSeen(fingerprintHex: String, lastSeenAtMs: Long) {}
                override suspend fun revoke(fingerprintHex: String) {}
                override suspend fun revokeAll() {}
                override suspend fun count() = 1
            }
        ).apply { initialize() }

        val netScope = LanNetworkScope(null, null).apply {
            updateNetworkStateForTesting(
                LanNetworkState.Available(
                    network = null,
                    localAddresses = listOf(InetAddress.getByName("127.0.0.1")),
                    subnets = listOf(SubnetPrefix(InetAddress.getByName("127.0.0.0"), 8)),
                    generation = 1L
                )
            )
        }
        val controller = ProductionLanController.forTesting(networkScopeFactory = { netScope })
        controller.configureTrustedReceive(hostTrust)

        val connectedPeer = kotlinx.coroutines.CompletableDeferred<dev.glide.core.domain.PeerDevice>()
        try {
            assertTrue(
                controller.startSenderHotspotHost(
                    ownerScope = scope,
                    localDeviceName = "Sender Phone",
                    hostCreator = { null },
                    onConnected = { _, peer -> connectedPeer.complete(peer) }
                )
            )
            val ready = withTimeout(5_000L) {
                controller.senderHostState.first { it is LanSenderHostState.Ready }
            } as LanSenderHostState.Ready
            val endpoint = ready.invitation.endpoints.first()

            val clientTransport = LanTransferTransport(
                networkScope = netScope,
                allowLoopbackForTesting = true,
                coroutineScope = scope
            )
            val clientPeerId = PeerId("trusted-host-test")
            clientTransport.registerPendingTrustedPeer(
                clientPeerId,
                LanTransferTransport.PendingTrustedPeer(
                    expectedFingerprintHex = hostIdentity.getFingerprint(),
                    expectedPublicKeyDerHex = hostIdentity.getOrCreatePublicKeyDer().joinToString("") { "%02x".format(it.toInt() and 0xFF) },
                    displayName = "Sender Phone",
                    endpoints = listOf(endpoint),
                    localIdentityPublicKeyDer = peerIdentity.getOrCreatePublicKeyDer()
                )
            )
            try {
                clientTransport.initiateConnection(clientPeerId, "Paired Laptop")
                val accepted = withTimeout(5_000L) { connectedPeer.await() }
                assertEquals("Paired Laptop", accepted.displayName)
            } finally {
                clientTransport.close()
            }
        } finally {
            controller.stopAll()
            scope.cancel()
            netScope.close()
        }
    }

    @Test
    fun stopAllWithPreserveFlags_keepsPairSuccessAndHostedHotspot_andStopHostedClosesIt(): Unit = runBlocking {
        val controller = ProductionLanController.forTesting(
            networkScopeFactory = {
                LanNetworkScope(null, null).apply {
                    updateNetworkStateForTesting(
                        LanNetworkState.Available(
                            network = null,
                            localAddresses = listOf(InetAddress.getByName("127.0.0.1")),
                            subnets = listOf(SubnetPrefix(InetAddress.getByName("127.0.0.0"), 8)),
                            generation = 1L
                        )
                    )
                }
            }
        )
        var closedCount = 0
        try {
            dev.glide.transport.lan.network.AndroidHotspotConnections.setActiveHostForTesting(
                ssid = "AndroidShare_TEST",
                passphrase = "TestPassword12",
                addresses = setOf("127.0.0.1"),
                security = "WPA2",
                isExternalSystemHotspot = false
            ) {
                closedCount++
            }
            assertEquals("AndroidShare_TEST", dev.glide.transport.lan.network.AndroidHotspotConnections.activeHostedSsid.value)

            controller.setPairOnlyStateForTesting(LanPairOnlyState.Success("LAPTOP-H99OPQFQ"))
            controller.stopAll(preservePairSuccess = true, preserveHotspotHost = true)

            assertTrue(controller.pairOnlyState.value is LanPairOnlyState.Success)
            assertEquals("AndroidShare_TEST", dev.glide.transport.lan.network.AndroidHotspotConnections.activeHostedSsid.value)
            assertEquals(0, closedCount)

            controller.stopHostedHotspotShare()
            assertEquals(null, dev.glide.transport.lan.network.AndroidHotspotConnections.activeHostedSsid.value)
            assertEquals(1, closedCount)
        } finally {
            dev.glide.transport.lan.network.AndroidHotspotConnections.closeActiveHost()
            controller.stopAll()
        }
    }
}
