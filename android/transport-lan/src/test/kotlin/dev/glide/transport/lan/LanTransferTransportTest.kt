package dev.glide.transport.lan

import dev.glide.core.domain.BulkRef
import dev.glide.core.domain.ItemId
import dev.glide.core.domain.PeerId
import dev.glide.core.domain.SessionId
import dev.glide.core.pairing.LanEndpoint
import dev.glide.core.ports.ConnectionEvent
import dev.glide.core.ports.StreamExpectation
import dev.glide.transport.lan.network.LanNetworkScope
import dev.glide.transport.lan.pairing.InvitationAuthority
import dev.glide.transport.lan.tls.LanLeaseIdentity
import dev.glide.transport.lan.tls.LanListener
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.toList
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.runTest
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.net.InetAddress

@OptIn(kotlinx.coroutines.ExperimentalCoroutinesApi::class)
class LanTransferTransportTest {

    private val testSessionId = SessionId("00000000-0000-4000-8000-000000000001")
    private val testItemId = ItemId("00000000-0000-4000-8000-000000000002")
    private val testBulkRef = BulkRef("00000000-0000-4000-8000-000000000003")
    private val testPeerId = PeerId("peer-lan-1")

    @Test
    fun testStreamExpectationAndReadinessRecorded() = runTest {
        val transport = LanTransferTransport(
            networkScope = LanNetworkScopeStub(),
            allowLoopbackForTesting = true
        )

        val expectation = StreamExpectation(
            sessionId = testSessionId,
            itemId = testItemId,
            bulkRef = testBulkRef,
            sizeBytes = 4096L
        )

        transport.registerExpectedStream(expectation)
        transport.markItemReady(testBulkRef)

        transport.close()
    }

    @Test
    fun testDisconnectEmitsConnectionEvent() = runTest(UnconfinedTestDispatcher()) {
        val transport = LanTransferTransport(
            networkScope = LanNetworkScopeStub(),
            allowLoopbackForTesting = true
        )

        val events = mutableListOf<ConnectionEvent>()
        val job = launch {
            transport.observeConnectionEvents().collect { events.add(it) }
        }

        transport.disconnect(testPeerId)
        assertEquals(1, events.size)
        assertTrue(events[0] is ConnectionEvent.Disconnected)
        assertEquals(testPeerId, (events[0] as ConnectionEvent.Disconnected).peerId)

        transport.rejectConnection(testPeerId)
        assertTrue(events.any { it is ConnectionEvent.Rejected && it.peerId == testPeerId })

        job.cancel()
        transport.close()
    }

    @Test
    fun testFullLanTransferFlowOverTlsLoopback(): Unit = runBlocking {
        val loopbackAddress = InetAddress.getByName("127.0.0.1")

        val receiverScope = LanNetworkScopeStub()
        val senderScope = LanNetworkScopeStub()

        val receiverTransport = LanTransferTransport(
            networkScope = receiverScope,
            allowLoopbackForTesting = true
        )
        val senderTransport = LanTransferTransport(
            networkScope = senderScope,
            allowLoopbackForTesting = true
        )

        val identity = LanLeaseIdentity.create(preferAndroidKeyStore = false)
        val listener = LanListener(
            identity = identity,
            networkScope = receiverScope,
            bindAddress = loopbackAddress,
            port = 0,
            allowLoopbackForTesting = true
        )
        val authority = InvitationAuthority()

        try {
            receiverTransport.attachServerListener(listener, authority)

            val invitation = authority.mintInvitation(
                endpoints = listOf(LanEndpoint(loopbackAddress.hostAddress ?: "127.0.0.1", listener.localPort)),
                spkiSha256 = identity.spkiSha256,
                deviceName = "Receiver Device"
            )

            val serverPeerId = PeerId("lan-server-peer")
            senderTransport.registerPendingInvitation(serverPeerId, invitation)

            val clientConnectionDeferred = kotlinx.coroutines.CompletableDeferred<ConnectionEvent>()
            val clientConnJob = launch(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) {
                clientConnectionDeferred.complete(
                    senderTransport.observeConnectionEvents().first { it is ConnectionEvent.Connected }
                )
            }

            val serverConnectionDeferred = kotlinx.coroutines.CompletableDeferred<ConnectionEvent>()
            val serverConnJob = launch(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) {
                serverConnectionDeferred.complete(
                    receiverTransport.observeConnectionEvents().first { it is ConnectionEvent.Connected }
                )
            }

            // Connect sender to receiver
            senderTransport.initiateConnection(serverPeerId, "Sender Device")

            // Verify connection events
            val clientConnection = withTimeout(5_000) { clientConnectionDeferred.await() }
            assertTrue(clientConnection is ConnectionEvent.Connected)

            val serverConnection = withTimeout(5_000) { serverConnectionDeferred.await() }
            assertTrue(serverConnection is ConnectionEvent.Connected)
            val receiverConnectedPeer = (serverConnection as ConnectionEvent.Connected).peer

            val senderChannel =
                senderTransport.authenticatedChannelContext(
                    serverPeerId
                )
            val receiverChannel =
                receiverTransport.authenticatedChannelContext(
                    receiverConnectedPeer.id
                )
            assertNotNull(senderChannel)
            assertNotNull(receiverChannel)
            assertEquals(
                senderChannel!!.sessionId,
                receiverChannel!!.sessionId
            )
            assertEquals(
                identity.spkiSha256,
                senderChannel.channelBindingHex
            )
            assertEquals(
                identity.spkiSha256,
                receiverChannel.channelBindingHex
            )

            clientConnJob.cancel()
            serverConnJob.cancel()

            // 1. Control Message exchange
            val testControlPayload = "HELLO_V1_LAN_CONTROL".toByteArray(Charsets.UTF_8)
            val receivedControlDeferred = kotlinx.coroutines.CompletableDeferred<ByteArray>()
            val controlJob = launch(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) {
                val ctrl = receiverTransport.observeControl().first()
                receivedControlDeferred.complete(ctrl.payload)
            }

            senderTransport.sendControl(serverPeerId, testControlPayload)

            val receivedControl = withTimeout(5_000) { receivedControlDeferred.await() }
            assertArrayEquals(testControlPayload, receivedControl)
            controlJob.cancel()

            // 2. Stream transfer
            val testFileBytes = "Test file payload transferred over real TLS 1.3 LAN socket!".toByteArray(Charsets.UTF_8)
            val bulkRef = senderTransport.prepareStream { ByteArrayInputStream(testFileBytes) }!!

            // Register expectation on receiver before data arrives
            receiverTransport.registerExpectedStream(
                StreamExpectation(
                    sessionId = testSessionId,
                    itemId = testItemId,
                    bulkRef = bulkRef,
                    sizeBytes = testFileBytes.size.toLong()
                )
            )

            // Launch receiver incoming stream collector
            val incomingStreamDeferred = kotlinx.coroutines.CompletableDeferred<ByteArray>()
            val receiverJob = launch(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) {
                val incoming = receiverTransport.observeIncomingStream().first { it.bulkRef == bulkRef }
                val receivedData = incoming.stream.readBytes()
                incomingStreamDeferred.complete(receivedData)
            }

            // Sender sends stream
            val progressList = senderTransport.sendStream(serverPeerId, bulkRef).toList()
            assertTrue(progressList.isNotEmpty())
            assertTrue(progressList.last().isComplete)
            assertEquals(testFileBytes.size.toLong(), progressList.last().bytesTransferred)

            val receivedBytes = withTimeout(5_000) {
                incomingStreamDeferred.await()
            }
            assertArrayEquals(testFileBytes, receivedBytes)

            receiverJob.cancel()
        } finally {
            senderTransport.close()
            receiverTransport.close()
            listener.close()
            identity.close()
        }
    }

    @Test
    fun testOffLinkDestinationRejectionThrowsTypedFailure(): Unit = runBlocking {
        val senderScope = LanNetworkScopeStub()
        // allowLoopbackForTesting = false ensures 10.0.2.15 is rejected as off-link
        val senderTransport = LanTransferTransport(
            networkScope = senderScope,
            allowLoopbackForTesting = false
        )
        val authority = InvitationAuthority()
        val offLinkInvitation = authority.mintInvitation(
            endpoints = listOf(LanEndpoint(address = "10.0.2.15", port = 45123)),
            spkiSha256 = "1".repeat(64),
            deviceName = "Linux VM",
            platform = "linux"
        )
        val peerId = PeerId("peer-offlink")
        senderTransport.registerPendingInvitation(peerId, offLinkInvitation)

        try {
            var threwOffLink = false
            try {
                senderTransport.initiateConnection(peerId, "Local Phone")
            } catch (e: LanConnectionException) {
                if (e.failure is LanConnectionFailure.OffLinkDestination) {
                    threwOffLink = true
                }
            }
            assertTrue("Expected LanConnectionException with OffLinkDestination", threwOffLink)
        } finally {
            senderTransport.close()
        }
    }

    @Test
    fun testSilentInboundStreamTimesOutAndFreesConnection(): Unit = runBlocking {
        val loopbackAddress = InetAddress.getByName("127.0.0.1")
        val receiverScope = LanNetworkScopeStub()
        val receiverTransport = LanTransferTransport(
            networkScope = receiverScope,
            allowLoopbackForTesting = true,
            inboundStreamSilenceTimeoutMs = 300L,
            inboundStreamWatchdogPollMs = 50L
        )
        val senderScope = LanNetworkScopeStub()
        val senderTransport = LanTransferTransport(
            networkScope = senderScope,
            allowLoopbackForTesting = true
        )
        val identity = LanLeaseIdentity.create(preferAndroidKeyStore = false)
        val listener = LanListener(
            identity = identity,
            networkScope = receiverScope,
            bindAddress = loopbackAddress,
            port = 0,
            allowLoopbackForTesting = true
        )
        val authority = InvitationAuthority()

        try {
            receiverTransport.attachServerListener(listener, authority)
            val invitation1 = authority.mintInvitation(
                endpoints = listOf(LanEndpoint("127.0.0.1", listener.localPort)),
                spkiSha256 = identity.spkiSha256,
                deviceName = "Receiver Device"
            )
            val serverPeerId = PeerId("lan-stall-peer")
            senderTransport.registerPendingInvitation(serverPeerId, invitation1)

            val serverConnDeferred = kotlinx.coroutines.CompletableDeferred<ConnectionEvent.Connected>()
            val serverConnJob = launch(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) {
                serverConnDeferred.complete(
                    receiverTransport.observeConnectionEvents().first { it is ConnectionEvent.Connected } as ConnectionEvent.Connected
                )
            }
            senderTransport.initiateConnection(serverPeerId, "Stalling Sender")
            val serverPeer = withTimeout(5_000) { serverConnDeferred.await() }.peer
            serverConnJob.cancel()

            val disconnectedDeferred = kotlinx.coroutines.CompletableDeferred<ConnectionEvent.Disconnected>()
            val disconnectJob = launch(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) {
                disconnectedDeferred.complete(
                    receiverTransport.observeConnectionEvents().first { it is ConnectionEvent.Disconnected && it.peerId == serverPeer.id } as ConnectionEvent.Disconnected
                )
            }

            // Expect 4 MiB, send > 1 MiB (flushes coalesced writer) then block without closing socket
            val streamRelease = java.util.concurrent.CountDownLatch(1)
            val bytesToSendBeforeStall = 1_500_000
            val bulkRef = senderTransport.prepareStream {
                object : java.io.InputStream() {
                    private var remaining = bytesToSendBeforeStall
                    override fun read(): Int = -1
                    override fun read(b: ByteArray, off: Int, len: Int): Int {
                        if (remaining > 0) {
                            val n = minOf(remaining, len)
                            java.util.Arrays.fill(b, off, off + n, 0x42.toByte())
                            remaining -= n
                            return n
                        }
                        streamRelease.await(5, java.util.concurrent.TimeUnit.SECONDS)
                        return -1
                    }
                    override fun close() {
                        streamRelease.countDown()
                    }
                }
            }!!
            receiverTransport.registerExpectedStream(
                StreamExpectation(
                    sessionId = testSessionId,
                    itemId = testItemId,
                    bulkRef = bulkRef,
                    sizeBytes = 4L * 1024L * 1024L
                )
            )

            val readFailedDeferred = kotlinx.coroutines.CompletableDeferred<Boolean>()
            val receiverReadJob = launch(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) {
                val incoming = receiverTransport.observeIncomingStream().first { it.bulkRef == bulkRef }
                val failedWithIo = try {
                    kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
                        incoming.stream.readBytes()
                    }
                    false
                } catch (_: java.io.IOException) {
                    true
                }
                readFailedDeferred.complete(failedWithIo)
            }

            val sendJob = launch(kotlinx.coroutines.Dispatchers.IO) {
                runCatching { senderTransport.sendStream(serverPeerId, bulkRef).toList() }
                Unit
            }

            try {
                assertTrue("Expected stalled inbound stream to fail with IOException", withTimeout(5_000) { readFailedDeferred.await() })
                withTimeout(5_000) { disconnectedDeferred.await() }
            } finally {
                streamRelease.countDown()
                disconnectJob.cancel()
                receiverReadJob.cancel()
                sendJob.cancel()
            }

            // Verify receiver connection slot is now freed for a fresh connection
            val invitation2 = authority.mintInvitation(
                endpoints = listOf(LanEndpoint("127.0.0.1", listener.localPort)),
                spkiSha256 = identity.spkiSha256,
                deviceName = "Receiver Device"
            )
            val sender2 = LanTransferTransport(networkScope = senderScope, allowLoopbackForTesting = true)
            try {
                val serverPeerId2 = PeerId("lan-resume-peer")
                sender2.registerPendingInvitation(serverPeerId2, invitation2)
                val conn2 = kotlinx.coroutines.CompletableDeferred<ConnectionEvent.Connected>()
                val conn2Job = launch(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) {
                    conn2.complete(
                        receiverTransport.observeConnectionEvents().first { it is ConnectionEvent.Connected && it.peer.id != serverPeer.id } as ConnectionEvent.Connected
                    )
                }
                sender2.initiateConnection(serverPeerId2, "Resuming Sender")
                withTimeout(5_000) { conn2.await() }
                conn2Job.cancel()
            } finally {
                sender2.close()
            }
        } finally {
            senderTransport.close()
            receiverTransport.close()
            listener.close()
            identity.close()
        }
    }

    @Test
    fun testTrustedReconnectRetriesWithoutPresenceOnStalePresence() = runBlocking {
        val senderScope = LanNetworkScopeStub()
        val receiverScope = LanNetworkScopeStub()
        val identity = LanLeaseIdentity.create(preferAndroidKeyStore = false)
        val listener = LanListener(
            identity = identity,
            networkScope = receiverScope,
            bindAddress = InetAddress.getByName("127.0.0.1"),
            port = 0,
            allowLoopbackForTesting = true
        )
        val senderTransport = LanTransferTransport(
            networkScope = senderScope,
            allowLoopbackForTesting = true
        )
        val kpg = java.security.KeyPairGenerator.getInstance("EC").apply {
            initialize(java.security.spec.ECGenParameterSpec("secp256r1"))
        }
        val responderKeyPair = kpg.generateKeyPair()
        val responderSpki = responderKeyPair.public.encoded
        val responderFp = dev.glide.core.identity.PeerIdentityVerifier.deriveFingerprint(responderSpki)
        val responderPubHex = responderSpki.joinToString("") { "%02x".format(it.toInt() and 0xff) }
        val responderB64 = java.util.Base64.getUrlEncoder().withoutPadding().encodeToString(responderSpki)
        val observedPresenceIds = java.util.Collections.synchronizedList(mutableListOf<String?>())

        val serverJob = launch(kotlinx.coroutines.Dispatchers.IO) {
            var count = 0
            for (socket in listener.incomingSockets) {
                count++
                val input = socket.inputStream
                val output = socket.outputStream
                val magic = ByteArray(4)
                var read = 0
                while (read < 4) {
                    val r = input.read(magic, read, 4 - read)
                    if (r < 0) break
                    read += r
                }
                val open = dev.glide.core.pairing.Profile2WireCodec.readMessage(input)
                    as dev.glide.core.pairing.Profile2Message.SessionOpen
                observedPresenceIds.add(open.expectedPresenceId)
                if (count == 1) {
                    dev.glide.core.pairing.Profile2WireCodec.writeMessage(
                        output,
                        dev.glide.core.pairing.Profile2Message.SessionOpenAck(
                            sessionId = open.sessionId,
                            accepted = false,
                            errorCode = dev.glide.core.pairing.Profile2Constants.ERROR_STALE_PRESENCE
                        )
                    )
                    socket.close()
                } else {
                    dev.glide.core.pairing.Profile2WireCodec.writeMessage(
                        output,
                        dev.glide.core.pairing.Profile2Message.SessionOpenAck(
                            sessionId = open.sessionId,
                            accepted = true,
                            responderDeviceName = "OPPO Reno7 5G",
                            responderPlatform = "android",
                            responderIdentityPublicKey = responderB64
                        )
                    )
                    kotlinx.coroutines.delay(250L)
                    runCatching { socket.close() }
                    break
                }
            }
        }

        try {
            val peerId = PeerId("lan-trusted-stale-retry")
            senderTransport.registerPendingTrustedPeer(
                peerId,
                LanTransferTransport.PendingTrustedPeer(
                    expectedFingerprintHex = responderFp,
                    expectedPublicKeyDerHex = responderPubHex,
                    displayName = "OPPO Reno7 5G",
                    endpoints = listOf(LanEndpoint("127.0.0.1", listener.localPort)),
                    localIdentityPublicKeyDer = kpg.generateKeyPair().public.encoded,
                    expectedPresenceId = "0123456789abcdef0123456789abcdef",
                    candidates = listOf(
                        LanTransferTransport.TrustedCandidateEndpoint(
                            endpoint = LanEndpoint("127.0.0.1", listener.localPort),
                            expectedPresenceId = "0123456789abcdef0123456789abcdef",
                            isSavedEndpoint = false,
                            displayNameMatched = true
                        )
                    )
                )
            )
            val connectedDeferred = kotlinx.coroutines.CompletableDeferred<ConnectionEvent.Connected>()
            val obsJob = launch(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) {
                connectedDeferred.complete(
                    senderTransport.observeConnectionEvents().first { it is ConnectionEvent.Connected } as ConnectionEvent.Connected
                )
            }
            senderTransport.initiateConnection(peerId, "REDMI Note 17 5G")
            val event = withTimeout(5_000L) { connectedDeferred.await() }
            assertEquals(peerId, event.peer.id)
            assertEquals("OPPO Reno7 5G", event.peer.displayName)
            assertEquals(listOf("0123456789abcdef0123456789abcdef", null), observedPresenceIds)
            obsJob.cancel()
        } finally {
            serverJob.cancel()
            senderTransport.close()
            listener.close()
            identity.close()
        }
    }

    @Test
    fun testTrustedReconnectSkipsUnrelatedNonSavedCandidate() = runBlocking {
        val senderScope = LanNetworkScopeStub()
        val receiverScope = LanNetworkScopeStub()
        val identity = LanLeaseIdentity.create(preferAndroidKeyStore = false)
        val unrelatedListener = LanListener(
            identity = identity,
            networkScope = receiverScope,
            bindAddress = InetAddress.getByName("127.0.0.1"),
            port = 0,
            allowLoopbackForTesting = true
        )
        val deadListener = LanListener(
            identity = identity,
            networkScope = receiverScope,
            bindAddress = InetAddress.getByName("127.0.0.1"),
            port = 0,
            allowLoopbackForTesting = true
        )
        val deadPort = deadListener.localPort
        deadListener.close()

        val senderTransport = LanTransferTransport(
            networkScope = senderScope,
            allowLoopbackForTesting = true
        )
        val kpg = java.security.KeyPairGenerator.getInstance("EC").apply {
            initialize(java.security.spec.ECGenParameterSpec("secp256r1"))
        }
        val expectedKey = kpg.generateKeyPair().public.encoded
        val expectedFp = dev.glide.core.identity.PeerIdentityVerifier.deriveFingerprint(expectedKey)
        val expectedPubHex = expectedKey.joinToString("") { "%02x".format(it.toInt() and 0xff) }
        val serverJob = launch(kotlinx.coroutines.Dispatchers.IO) {
            for (socket in unrelatedListener.incomingSockets) {
                val input = socket.inputStream
                val output = socket.outputStream
                val magic = ByteArray(4)
                var read = 0
                while (read < 4) {
                    val r = input.read(magic, read, 4 - read)
                    if (r < 0) break
                    read += r
                }
                val open = dev.glide.core.pairing.Profile2WireCodec.readMessage(input)
                    as dev.glide.core.pairing.Profile2Message.SessionOpen
                dev.glide.core.pairing.Profile2WireCodec.writeMessage(
                    output,
                    dev.glide.core.pairing.Profile2Message.SessionOpenAck(
                        sessionId = open.sessionId,
                        accepted = false,
                        errorCode = dev.glide.core.pairing.Profile2Constants.ERROR_IDENTITY_CHANGED
                    )
                )
                socket.close()
                break
            }
        }

        try {
            val peerId = PeerId("lan-trusted-unrelated-skip")
            senderTransport.registerPendingTrustedPeer(
                peerId,
                LanTransferTransport.PendingTrustedPeer(
                    expectedFingerprintHex = expectedFp,
                    expectedPublicKeyDerHex = expectedPubHex,
                    displayName = "OPPO Reno7 5G",
                    endpoints = listOf(
                        LanEndpoint("127.0.0.1", unrelatedListener.localPort),
                        LanEndpoint("127.0.0.1", deadPort)
                    ),
                    localIdentityPublicKeyDer = kpg.generateKeyPair().public.encoded,
                    candidates = listOf(
                        LanTransferTransport.TrustedCandidateEndpoint(
                            endpoint = LanEndpoint("127.0.0.1", unrelatedListener.localPort),
                            expectedPresenceId = null,
                            isSavedEndpoint = false,
                            displayNameMatched = false
                        ),
                        LanTransferTransport.TrustedCandidateEndpoint(
                            endpoint = LanEndpoint("127.0.0.1", deadPort),
                            expectedPresenceId = null,
                            isSavedEndpoint = true,
                            displayNameMatched = true
                        )
                    )
                )
            )
            var thrown: Throwable? = null
            try {
                senderTransport.initiateConnection(peerId, "REDMI Note 17 5G")
            } catch (t: Throwable) {
                thrown = t
            }
            assertNotNull(thrown)
            assertEquals("Couldn’t reach this device — check the local network", thrown?.message)
        } finally {
            serverJob.cancel()
            senderTransport.close()
            unrelatedListener.close()
            identity.close()
        }
    }

    private class LanNetworkScopeStub : LanNetworkScope(context = null, connectivityManager = null)
}
