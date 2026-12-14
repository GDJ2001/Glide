package dev.glide.core.pairing

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.nio.charset.StandardCharsets

class GlideSpake2Test {

    @Test
    fun deterministicSpake2_matchesPinnedBoringSslVectorsByteForByte() {
        val myName = "glide-spake2-initiator-v1".toByteArray(StandardCharsets.UTF_8)
        val theirName = "glide-spake2-responder-v1".toByteArray(StandardCharsets.UTF_8)
        val password = "042857".toByteArray(StandardCharsets.UTF_8)

        val seedA = hexToBytes(
            "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20" +
                "2122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40"
        )
        val seedB = hexToBytes(
            "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210" +
                "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210"
        )

        GlideSpake2Session(Spake2Role.ALICE, myName, theirName).use { alice ->
            GlideSpake2Session(Spake2Role.BOB, theirName, myName).use { bob ->
                val pubA = alice.generateMessageDeterministicForTest(password, seedA)
                val pubB = bob.generateMessageDeterministicForTest(password, seedB)

                assertEquals(
                    "d372b69329e4ef3e188f2b8f96f91a05e9167989aa959c9151ef6fdf46438bb3",
                    bytesToHex(pubA)
                )
                assertEquals(
                    "92fe1465e17c45c7ef71ee2d1b7d445ac522252c6e5eadaebc8213725815aa5d",
                    bytesToHex(pubB)
                )

                val keyA = alice.processPeerMessage(pubB)
                val keyB = bob.processPeerMessage(pubA)
                assertEquals(64, keyA.size)
                assertArrayEquals(keyA, keyB)
                assertEquals(
                    "3431e4b78e32e61ed2168b6444ba50998a38b7f6997e8c2e8fee98463fc1fe85" +
                        "8678e94bec17371113415493d204450bd2093c170a47e139ca735c913c14a5bd",
                    bytesToHex(keyA)
                )
            }
        }
    }

    @Test
    fun wrongPinAndOffCurvePoint_areRejected() {
        val (aliceId, bobId) = GlideSpake2Session.buildRoleIdentifiers(
            sessionId = "770E8400-E29B-41D4-A716-446655440000",
            initiatorNonce32 = ByteArray(32) { 1 },
            responderNonce32 = ByteArray(32) { 2 }
        )
        assertTrue(String(aliceId, StandardCharsets.US_ASCII).startsWith("glide-pair-v2:initiator:770e8400-"))
        assertTrue(String(bobId, StandardCharsets.US_ASCII).startsWith("glide-pair-v2:responder:770e8400-"))

        GlideSpake2Session(Spake2Role.ALICE, aliceId, bobId).use { alice ->
            GlideSpake2Session(Spake2Role.BOB, bobId, aliceId).use { bob ->
                val msgA = alice.generateMessage("123456".toByteArray(StandardCharsets.US_ASCII))
                val msgB = bob.generateMessage("654321".toByteArray(StandardCharsets.US_ASCII))
                val secretA = alice.processPeerMessage(msgB)
                val secretB = bob.processPeerMessage(msgA)
                assertFalse(secretA.contentEquals(secretB))
            }
        }

        // Canonical off-curve y (y = 2 has no solution on Curve25519 Edwards form)
        GlideSpake2Session(Spake2Role.ALICE, aliceId, bobId).use { alice ->
            alice.generateMessage("123456".toByteArray(StandardCharsets.US_ASCII))
            val invalidPoint = ByteArray(32).apply { this[0] = 2 }
            val thrown = runCatching { alice.processPeerMessage(invalidPoint) }.exceptionOrNull()
            assertTrue(thrown is IllegalArgumentException)
        }
    }

    @Test
    fun pairReadyWindowAuthority_enforcesAttemptsTtlAndSingleConsume() {
        var nowMs = 1_700_000_000_000L
        val authority = PairReadyWindowAuthority(
            presenceId = "0123456789abcdef0123456789abcdef",
            deviceName = "Pixel 9",
            platform = "android",
            endpoints = listOf(LanEndpoint("192.168.43.1", 45847)),
            serverSpkiSha256Hex = "a".repeat(64),
            ttlSeconds = 999,
            fixedPinForTest = "042857",
            nowMsProvider = { nowMs }
        )

        assertEquals("042 857", authority.formattedPinDisplay)
        assertEquals(LanPairV2Invitation.MAX_TTL_SECONDS, authority.remainingSeconds())
        assertTrue(authority.isActive())
        assertNotNull(authority.copyPinBytes())
        assertTrue(authority.qrInvitationUri.startsWith(InvitationCodec.URI_PREFIX_V2))

        // Lockout on 3rd failed PIN attempt
        assertFalse(authority.recordFailedPinAttempt())
        assertTrue(authority.isActive())
        assertFalse(authority.recordFailedPinAttempt())
        assertTrue(authority.isActive())
        assertTrue(authority.recordFailedPinAttempt())
        assertFalse(authority.isActive())
        assertNull(authority.copyPinBytes())
        assertFalse(authority.tryConsumeSuccess())

        // Single-use & TTL expiry checks
        val fresh = PairReadyWindowAuthority(
            presenceId = "0123456789abcdef0123456789abcdef",
            deviceName = "Pixel 9",
            platform = "android",
            endpoints = listOf(LanEndpoint("192.168.43.1", 45847)),
            serverSpkiSha256Hex = "a".repeat(64),
            fixedPinForTest = "112233",
            nowMsProvider = { nowMs }
        )
        assertTrue(fresh.tryConsumeSuccess())
        assertFalse(fresh.isActive())
        assertFalse(fresh.tryConsumeSuccess())

        val expiring = PairReadyWindowAuthority(
            presenceId = "0123456789abcdef0123456789abcdef",
            deviceName = "Pixel 9",
            platform = "android",
            endpoints = listOf(LanEndpoint("192.168.43.1", 45847)),
            serverSpkiSha256Hex = "a".repeat(64),
            ttlSeconds = 30,
            fixedPinForTest = "445566",
            nowMsProvider = { nowMs }
        )
        nowMs += 31_000L
        assertFalse(expiring.isActive())
        assertEquals(0, expiring.remainingSeconds())
    }

    private fun hexToBytes(hex: String): ByteArray {
        val out = ByteArray(hex.length / 2)
        for (i in out.indices) {
            out[i] = hex.substring(i * 2, i * 2 + 2).toInt(16).toByte()
        }
        return out
    }

    private fun bytesToHex(bytes: ByteArray): String =
        bytes.joinToString("") { "%02x".format(it) }
}
