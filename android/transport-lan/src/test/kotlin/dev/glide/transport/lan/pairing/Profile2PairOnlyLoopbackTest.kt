package dev.glide.transport.lan.pairing

import dev.glide.core.domain.PeerId
import dev.glide.core.domain.TrustedPeerRecord
import dev.glide.core.identity.PeerIdentityVerifier
import dev.glide.core.identity.PersistentIdentityStore
import dev.glide.core.identity.PersistentTrustManager
import dev.glide.core.identity.TrustedPeerStore
import dev.glide.core.pairing.LanEndpoint
import dev.glide.core.pairing.PairReadyWindowAuthority
import dev.glide.core.pairing.Profile2Constants
import dev.glide.core.ports.ConnectionEvent
import dev.glide.transport.lan.LanTransferTransport
import dev.glide.transport.lan.network.LanNetworkScope
import dev.glide.transport.lan.tls.LanLeaseIdentity
import dev.glide.transport.lan.tls.LanListener
import dev.glide.transport.lan.tls.PinnedTlsConnector
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.InetAddress
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.spec.ECGenParameterSpec

class Profile2PairOnlyLoopbackTest {

    private class InMemoryIdentityStore : PersistentIdentityStore {
        private var kp: KeyPair? = generate()
        override fun hasIdentity(): Boolean = kp != null
        override fun getOrCreatePublicKeyDer(): ByteArray = (kp ?: generate().also { kp = it }).public.encoded
        override fun getFingerprint(): String = PeerIdentityVerifier.deriveFingerprint(getOrCreatePublicKeyDer())
        override fun signTranscript(transcript: ByteArray): ByteArray =
            PeerIdentityVerifier.signTranscript((kp ?: generate().also { kp = it }).private, transcript)
        override fun deleteIdentity() { kp = null }
        private fun generate(): KeyPair =
            KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair()
    }

    private class InMemoryPeerStore : TrustedPeerStore {
        private val state = MutableStateFlow<List<TrustedPeerRecord>>(emptyList())
        override fun observeAll(): Flow<List<TrustedPeerRecord>> = state
        override suspend fun getAll(): List<TrustedPeerRecord> = state.value
        override suspend fun getByFingerprint(fingerprintHex: String): TrustedPeerRecord? =
            state.value.firstOrNull { it.peerFingerprintHex == fingerprintHex }
        override suspend fun upsert(peer: TrustedPeerRecord) {
            state.value = state.value.filterNot { it.peerFingerprintHex == peer.peerFingerprintHex } + peer
        }
        override suspend fun updateLastSeen(fingerprintHex: String, lastSeenAtMs: Long) {
            state.value = state.value.map {
                if (it.peerFingerprintHex == fingerprintHex) it.copy(lastSeenAtMs = lastSeenAtMs) else it
            }
        }
        override suspend fun revoke(fingerprintHex: String) {
            state.value = state.value.filterNot { it.peerFingerprintHex == fingerprintHex }
        }
        override suspend fun revokeAll() { state.value = emptyList() }
        override suspend fun count(): Int = state.value.size
    }

    private class LoopbackScope : LanNetworkScope(context = null, connectivityManager = null)

    @Test
    fun spake2PinV1_loopback_enrollsMutuallyAndSupportsImmediateTrustedReconnect(): Unit = runBlocking {
        val initTrust = PersistentTrustManager(InMemoryIdentityStore(), InMemoryPeerStore()).apply { initialize() }
        val respTrust = PersistentTrustManager(InMemoryIdentityStore(), InMemoryPeerStore()).apply { initialize() }
        val respScope = LoopbackScope()
        val initScope = LoopbackScope()
        val identity = LanLeaseIdentity.create(preferAndroidKeyStore = false)
        val listener = LanListener(
            identity = identity,
            networkScope = respScope,
            bindAddress = InetAddress.getByName("127.0.0.1"),
            port = 0,
            allowLoopbackForTesting = true
        )
        val respTransport = LanTransferTransport(networkScope = respScope, allowLoopbackForTesting = true)
        val initTransport = LanTransferTransport(networkScope = initScope, allowLoopbackForTesting = true)
        val presenceId = "0123456789abcdef0123456789abcdef"

        try {
            respTransport.attachServerListener(listener, InvitationAuthority())
            respTransport.configureTrustedReceive(respTrust, "Phone B")
            respTransport.advertiseTrustedListener("Phone B", presenceId, enableNsd = false, isPairReady = true)

            val window = PairReadyWindowAuthority(
                presenceId = presenceId,
                deviceName = "Phone B",
                platform = "android",
                endpoints = listOf(LanEndpoint("127.0.0.1", listener.localPort)),
                serverSpkiSha256Hex = identity.spkiSha256,
                fixedPinForTest = "042857"
            )
            respTransport.configurePairOnlyResponder(
                LanTransferTransport.PairOnlyResponderHandler(
                    activeWindowProvider = { window },
                    isBusyProvider = { false },
                    onVerifying = {},
                    approvePeer = { true },
                    onCompleted = {}
                )
            )

            val client = Profile2PairingClient(
                PinnedTlsConnector(networkScope = initScope, allowLoopbackForTesting = true)
            )
            val outcome = client.runPairOnlyWithPinAsync(
                host = "127.0.0.1",
                port = listener.localPort,
                expectedPresenceId = presenceId,
                sixDigitPin = "042857",
                localDeviceName = "Phone A",
                trustManager = initTrust,
                approvePeer = { true }
            )

            assertTrue(outcome.userMessage, outcome.succeeded)
            assertEquals(1, initTrust.trustedPeerSnapshot().size)
            assertEquals(1, respTrust.trustedPeerSnapshot().size)

            val pairedPhoneB = initTrust.trustedPeerSnapshot().single()
            assertEquals(respTrust.localFingerprintHex(), pairedPhoneB.peerFingerprintHex)

            // Immediate follow-up PURPOSE_TRUSTED_SEND without any QR or PIN
            val trustedPeerId = PeerId("trusted-follow-up")
            initTransport.registerPendingTrustedPeer(
                trustedPeerId,
                LanTransferTransport.PendingTrustedPeer(
                    expectedFingerprintHex = pairedPhoneB.peerFingerprintHex,
                    expectedPublicKeyDerHex = pairedPhoneB.publicKeyDerHex,
                    displayName = pairedPhoneB.displayName,
                    endpoints = listOf(LanEndpoint("127.0.0.1", listener.localPort)),
                    localIdentityPublicKeyDer = initTrust.localPublicKeyDer(),
                    expectedPresenceId = presenceId
                )
            )
            val clientConn = kotlinx.coroutines.CompletableDeferred<ConnectionEvent>()
            val serverConn = kotlinx.coroutines.CompletableDeferred<ConnectionEvent>()
            val cJob = launch(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) {
                clientConn.complete(initTransport.observeConnectionEvents().first { it is ConnectionEvent.Connected })
            }
            val sJob = launch(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) {
                serverConn.complete(respTransport.observeConnectionEvents().first { it is ConnectionEvent.Connected })
            }

            initTransport.initiateConnection(trustedPeerId, "Phone A")
            assertTrue(withTimeout(5_000) { clientConn.await() } is ConnectionEvent.Connected)
            assertTrue(withTimeout(5_000) { serverConn.await() } is ConnectionEvent.Connected)
            cJob.cancel()
            sJob.cancel()
        } finally {
            initTransport.close()
            respTransport.close()
            listener.close()
            identity.close()
        }
    }

    @Test
    fun wrongPinLockout_andDecline_leaveBothTrustStoresEmpty_andQrTokenV2Succeeds(): Unit = runBlocking {
        val initTrust = PersistentTrustManager(InMemoryIdentityStore(), InMemoryPeerStore()).apply { initialize() }
        val respTrust = PersistentTrustManager(InMemoryIdentityStore(), InMemoryPeerStore()).apply { initialize() }
        val respScope = LoopbackScope()
        val initScope = LoopbackScope()
        val identity = LanLeaseIdentity.create(preferAndroidKeyStore = false)
        val listener = LanListener(
            identity = identity,
            networkScope = respScope,
            bindAddress = InetAddress.getByName("127.0.0.1"),
            port = 0,
            allowLoopbackForTesting = true
        )
        val respTransport = LanTransferTransport(networkScope = respScope, allowLoopbackForTesting = true)

        try {
            respTransport.attachServerListener(listener, InvitationAuthority())
            respTransport.configureTrustedReceive(respTrust, "Phone B")
            val presence = "abcdef0123456789abcdef0123456789"
            var approveResponse = true
            var activeWindow = PairReadyWindowAuthority(
                presenceId = presence,
                deviceName = "Phone B",
                platform = "android",
                endpoints = listOf(LanEndpoint("127.0.0.1", listener.localPort)),
                serverSpkiSha256Hex = identity.spkiSha256,
                fixedPinForTest = "042857"
            )
            respTransport.configurePairOnlyResponder(
                LanTransferTransport.PairOnlyResponderHandler(
                    activeWindowProvider = { activeWindow },
                    isBusyProvider = { false },
                    onVerifying = {},
                    approvePeer = { approveResponse },
                    onCompleted = {}
                )
            )
            val client = Profile2PairingClient(
                PinnedTlsConnector(networkScope = initScope, allowLoopbackForTesting = true)
            )

            // 1. Wrong PIN x2 -> ERROR_AUTH_FAILED, then x3 -> ERROR_EXPIRED lockout
            val f1 = client.runPairOnlyWithPinAsync("127.0.0.1", listener.localPort, presence, "111111", "Phone A", initTrust, { true })
            assertEquals(Profile2Constants.ERROR_AUTH_FAILED, f1.errorCode)
            val f2 = client.runPairOnlyWithPinAsync("127.0.0.1", listener.localPort, presence, "222222", "Phone A", initTrust, { true })
            assertEquals(Profile2Constants.ERROR_AUTH_FAILED, f2.errorCode)
            val f3 = client.runPairOnlyWithPinAsync("127.0.0.1", listener.localPort, presence, "333333", "Phone A", initTrust, { true })
            assertEquals(Profile2Constants.ERROR_EXPIRED, f3.errorCode)
            val afterLockout = client.runPairOnlyWithPinAsync("127.0.0.1", listener.localPort, presence, "042857", "Phone A", initTrust, { true })
            assertFalse(afterLockout.succeeded)
            assertEquals(Profile2Constants.ERROR_EXPIRED, afterLockout.errorCode)

            // 2. Responder decline leaves both stores empty
            activeWindow = PairReadyWindowAuthority(
                presenceId = presence,
                deviceName = "Phone B",
                platform = "android",
                endpoints = listOf(LanEndpoint("127.0.0.1", listener.localPort)),
                serverSpkiSha256Hex = identity.spkiSha256,
                fixedPinForTest = "042857"
            )
            approveResponse = false
            val declined = client.runPairOnlyWithPinAsync("127.0.0.1", listener.localPort, presence, "042857", "Phone A", initTrust, { true })
            assertFalse(declined.succeeded)
            assertEquals(Profile2Constants.ERROR_DECLINED, declined.errorCode)
            assertTrue(initTrust.trustedPeerSnapshot().isEmpty())
            assertTrue(respTrust.trustedPeerSnapshot().isEmpty())

            // 3. QR-token-v2 fallback succeeds
            approveResponse = true
            val qrOutcome = client.runPairOnlyWithQrAsync(
                invitation = activeWindow.qrInvitation,
                localDeviceName = "Phone A",
                trustManager = initTrust,
                approvePeer = { true }
            )
            assertTrue(qrOutcome.userMessage, qrOutcome.succeeded)
            assertEquals(1, initTrust.trustedPeerSnapshot().size)
            assertEquals(1, respTrust.trustedPeerSnapshot().size)
        } finally {
            respTransport.close()
            listener.close()
            identity.close()
        }
    }
}
