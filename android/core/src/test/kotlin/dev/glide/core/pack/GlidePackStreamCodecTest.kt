package dev.glide.core.pack

import dev.glide.core.domain.BatchId
import dev.glide.core.domain.BulkRef
import dev.glide.core.domain.ItemId
import dev.glide.core.domain.MessageId
import dev.glide.core.domain.SessionId
import dev.glide.core.domain.Sha256Digest
import dev.glide.core.domain.TransferItem
import dev.glide.core.protocol.Envelope
import dev.glide.core.protocol.MessageTypes
import dev.glide.core.protocol.NegotiationConstants
import dev.glide.core.protocol.PackEndBody
import dev.glide.core.protocol.PackReadyBody
import dev.glide.core.protocol.PackResultBody
import dev.glide.core.protocol.PackStartBody
import dev.glide.core.protocol.ProtocolCodec
import dev.glide.core.protocol.ProtocolViolationException
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.EOFException
import java.util.UUID

class GlidePackStreamCodecTest {

    @Test
    fun headerWireBytes_matchCrossPlatformBigEndianVector() = runBlocking {
        val itemId = ItemId("11223344-5566-4788-99aa-bbccddeeff00")
        val payload = "hello".toByteArray(Charsets.UTF_8)
        val item = TransferItem(itemId, "hello.txt", "text/plain", payload.size.toLong())

        val out = ByteArrayOutputStream()
        val result = GlidePackStreamCodec.writePackStream(
            items = listOf(item),
            openSource = { ByteArrayInputStream(payload) },
            output = out
        )

        val bytes = out.toByteArray()
        assertEquals(GlidePackStreamCodec.expectedPackedBytes(listOf(item)), bytes.size.toLong())
        assertEquals(bytes.size.toLong(), result.actualStreamBytes)

        val prefixHex = bytes.copyOfRange(0, 40).joinToString("") { "%02x".format(it) }
        val expectedPrefix =
            "474c504b" + // GLPK
                "00000001" + // version 1
                "00000001" + // itemCount 1
                "47504b45" + // GPKE
                "112233445566478899aabbccddeeff00" + // big-endian UUID
                "0000000000000005" // sizeBytes 5
        assertEquals(expectedPrefix, prefixHex)
    }

    @Test
    fun roundTrip_oneThousandSmallFiles_includingZeroByteAndNestedPaths() = runBlocking {
        val items = mutableListOf<TransferItem>()
        val payloads = mutableMapOf<ItemId, ByteArray>()
        for (i in 0 until 1000) {
            val id = ItemId(UUID.randomUUID().toString())
            val data = if (i % 10 == 0) ByteArray(0) else "payload-$i-content".toByteArray(Charsets.UTF_8)
            val relPath = if (i % 3 == 0) "folder/sub/file_$i.txt" else null
            items += TransferItem(id, "file_$i.txt", "text/plain", data.size.toLong(), relativePath = relPath)
            payloads[id] = data
        }

        val out = ByteArrayOutputStream()
        val writeRes = GlidePackStreamCodec.writePackStream(
            items = items,
            openSource = { ByteArrayInputStream(payloads.getValue(it.id)) },
            output = out
        )

        val received = mutableMapOf<ItemId, ByteArrayOutputStream>()
        val verified = mutableListOf<ItemId>()
        val readRes = GlidePackStreamCodec.demuxPackStream(
            input = ByteArrayInputStream(out.toByteArray()),
            expectedItems = items,
            openEntryStaging = { item ->
                ByteArrayOutputStream().also { received[item.id] = it }
            },
            onEntryVerified = { _, item, actualBytes, digest ->
                assertEquals(item.sizeBytes, actualBytes)
                assertEquals(writeRes.itemDigests[item.id], digest)
                verified += item.id
            }
        )

        assertEquals(1000, verified.size)
        assertEquals(writeRes.actualStreamBytes, readRes.actualStreamBytes)
        assertEquals(writeRes.packDigest, readRes.packDigest)
        assertEquals(items.sumOf { it.sizeBytes }, readRes.totalVerifiedBytes)
        for (item in items) {
            assertTrue(payloads.getValue(item.id).contentEquals(received.getValue(item.id).toByteArray()))
        }
    }

    @Test
    fun demux_rejectsCorruptedPayload_corruptedTrailer_truncation_andTrailingBytes() = runBlocking {
        val id1 = ItemId(UUID.randomUUID().toString())
        val id2 = ItemId(UUID.randomUUID().toString())
        val p1 = "alpha-bytes".toByteArray()
        val p2 = "bravo-bytes".toByteArray()
        val items = listOf(
            TransferItem(id1, "a.bin", "application/octet-stream", p1.size.toLong()),
            TransferItem(id2, "b.bin", "application/octet-stream", p2.size.toLong())
        )
        val out = ByteArrayOutputStream()
        GlidePackStreamCodec.writePackStream(
            items = items,
            openSource = { ByteArrayInputStream(if (it.id == id1) p1 else p2) },
            output = out
        )
        val good = out.toByteArray()

        // 1. Corrupt payload byte
        val badPayload = good.copyOf()
        badPayload[12 + 28 + 2] = (badPayload[12 + 28 + 2].toInt() xor 0xFF).toByte()
        val failedIds1 = mutableListOf<ItemId>()
        try {
            GlidePackStreamCodec.demuxPackStream(
                ByteArrayInputStream(badPayload),
                items,
                { ByteArrayOutputStream() },
                { _, _, _, _ -> },
                { _, item, _ -> failedIds1 += item.id }
            )
            throw AssertionError("Expected PackIntegrityException for corrupted payload")
        } catch (_: PackIntegrityException) {
            assertEquals(listOf(id1), failedIds1)
        }

        // 2. Corrupt trailer SHA-256 byte
        val badTrailer = good.copyOf()
        badTrailer[12 + 28 + p1.size + 10] = (badTrailer[12 + 28 + p1.size + 10].toInt() xor 0x01).toByte()
        try {
            GlidePackStreamCodec.demuxPackStream(
                ByteArrayInputStream(badTrailer),
                items,
                { ByteArrayOutputStream() },
                { _, _, _, _ -> }
            )
            throw AssertionError("Expected PackIntegrityException for corrupted trailer")
        } catch (_: PackIntegrityException) {}

        // 3. Truncated stream
        val truncated = good.copyOfRange(0, good.size - 5)
        try {
            GlidePackStreamCodec.demuxPackStream(
                ByteArrayInputStream(truncated),
                items,
                { ByteArrayOutputStream() },
                { _, _, _, _ -> }
            )
            throw AssertionError("Expected EOFException for truncated stream")
        } catch (_: EOFException) {}

        // 4. Trailing garbage byte
        val withTrailing = good + byteArrayOf(0x42)
        try {
            GlidePackStreamCodec.demuxPackStream(
                ByteArrayInputStream(withTrailing),
                items,
                { ByteArrayOutputStream() },
                { _, _, _, _ -> }
            )
            throw AssertionError("Expected PackIntegrityException for trailing bytes")
        } catch (_: PackIntegrityException) {}
    }

    @Test
    fun batchPackagePlanner_partitionsCorrectly() {
        val small1 = TransferItem(ItemId(UUID.randomUUID().toString()), "s1", "text/plain", 1024L)
        val small2 = TransferItem(ItemId(UUID.randomUUID().toString()), "s2", "text/plain", 2048L)
        val giant = TransferItem(ItemId(UUID.randomUUID().toString()), "g.iso", "application/octet-stream", BatchPackagePlanner.STANDALONE_RESUME_ITEM_THRESHOLD_BYTES)
        val small3 = TransferItem(ItemId(UUID.randomUUID().toString()), "s3", "text/plain", 512L)
        val small4 = TransferItem(ItemId(UUID.randomUUID().toString()), "s4", "text/plain", 512L)

        // Legacy peer fallback
        val legacy = BatchPackagePlanner.plan(listOf(small1, small2), packV1Negotiated = false, resumeV1Negotiated = false)
        assertEquals(2, legacy.size)
        assertTrue(legacy.all { it is TransferExecutionUnit.SingleItem })

        // Single file stays SingleItem
        val single = BatchPackagePlanner.plan(listOf(small1), packV1Negotiated = true, resumeV1Negotiated = false)
        assertEquals(1, single.size)
        assertTrue(single[0] is TransferExecutionUnit.SingleItem)

        // Mixed batch with resume-v1 splits around giant file
        val mixed = BatchPackagePlanner.plan(listOf(small1, small2, giant, small3, small4), packV1Negotiated = true, resumeV1Negotiated = true)
        assertEquals(3, mixed.size)
        assertTrue(mixed[0] is TransferExecutionUnit.CoalescedPack)
        assertTrue(mixed[1] is TransferExecutionUnit.SingleItem)
        assertTrue(mixed[2] is TransferExecutionUnit.CoalescedPack)
        assertEquals(0, mixed[0].startItemIndex)
        assertEquals(2, mixed[1].startItemIndex)
        assertEquals(3, mixed[2].startItemIndex)
    }

    @Test
    fun protocolCodec_validatesPackControlMessagesStrictly() {
        assertTrue(NegotiationConstants.CAPABILITY_PACK_V1 in NegotiationConstants.OPTIONAL_CAPABILITIES)
        assertFalse(NegotiationConstants.CAPABILITY_PERSISTENT_IDENTITY_V1 in NegotiationConstants.OPTIONAL_CAPABILITIES)
        assertFalse(NegotiationConstants.CAPABILITY_TRUE_RESUME_V1 in NegotiationConstants.OPTIONAL_CAPABILITIES)

        val sid = SessionId(UUID.randomUUID().toString())
        val bid = BatchId(UUID.randomUUID().toString())
        val pid = UUID.randomUUID().toString()
        val digest = Sha256Digest("a".repeat(64))

        val validEnvelopes = listOf(
            Envelope(1, MessageTypes.PACK_START, sid, MessageId(UUID.randomUUID().toString()), 1,
                ProtocolCodec.encodeBody(PackStartBody(bid, pid, BulkRef("b1"), 0, 2, "150"))),
            Envelope(1, MessageTypes.PACK_READY, sid, MessageId(UUID.randomUUID().toString()), 2,
                ProtocolCodec.encodeBody(PackReadyBody(bid, pid))),
            Envelope(1, MessageTypes.PACK_END, sid, MessageId(UUID.randomUUID().toString()), 3,
                ProtocolCodec.encodeBody(PackEndBody(bid, pid, "150", digest))),
            Envelope(1, MessageTypes.PACK_RESULT, sid, MessageId(UUID.randomUUID().toString()), 4,
                ProtocolCodec.encodeBody(PackResultBody(bid, pid, "verified", verifiedCount = 2, totalVerifiedBytes = "2", sha256 = digest))),
            Envelope(1, MessageTypes.PACK_RESULT, sid, MessageId(UUID.randomUUID().toString()), 5,
                ProtocolCodec.encodeBody(PackResultBody(bid, pid, "failed", verifiedCount = 0, totalVerifiedBytes = "0", code = "INTEGRITY_MISMATCH")))
        )
        for (env in validEnvelopes) {
            val decoded = ProtocolCodec.decode(ProtocolCodec.encode(env))
            assertEquals(env.type, decoded.type)
        }

        // Invalid: PACK_START with packedStreamBytes < 12
        val badStart = Envelope(1, MessageTypes.PACK_START, sid, MessageId(UUID.randomUUID().toString()), 6,
            ProtocolCodec.encodeBody(PackStartBody(bid, pid, BulkRef("b1"), 0, 2, "11")))
        assertThrows(ProtocolViolationException::class.java) {
            ProtocolCodec.decode(ProtocolCodec.encode(badStart))
        }

        // Invalid: PACK_RESULT verified carrying 'code'
        val badVerified = Envelope(1, MessageTypes.PACK_RESULT, sid, MessageId(UUID.randomUUID().toString()), 7,
            ProtocolCodec.encodeBody(PackResultBody(bid, pid, "verified", verifiedCount = 2, totalVerifiedBytes = "2", sha256 = digest, code = "WRITE_FAILURE")))
        assertThrows(ProtocolViolationException::class.java) {
            ProtocolCodec.decode(ProtocolCodec.encode(badVerified))
        }
    }
}
