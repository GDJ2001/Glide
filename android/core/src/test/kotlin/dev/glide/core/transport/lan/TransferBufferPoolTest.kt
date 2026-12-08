package dev.glide.core.transport.lan

import dev.glide.core.stream.StreamHasher
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.async
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.security.MessageDigest

class TransferBufferPoolTest {

    @Test
    fun idempotentCloseReleasesPermitExactlyOnce() = runBlocking {
        val pool = TransferBufferPool(bufferSize = 1024, maxPoolBytes = 2048)
        assertEquals(2, pool.maxBuffers)
        assertEquals(2, pool.availablePermits)

        val buf1 = pool.rent(512)
        val buf2 = pool.rent(256)
        assertEquals(0, pool.availablePermits)

        buf1.close()
        buf1.close() // duplicate close must not double-release semaphore permits
        assertEquals(1, pool.availablePermits)
        assertTrue(buf1.isReleased)

        buf2.close()
        assertEquals(2, pool.availablePermits)
    }

    @Test
    fun poolEnforcesBackpressureUntilPermitsReturned() = runBlocking {
        val pool = TransferBufferPool(bufferSize = 1024, maxPoolBytes = 2048)
        val b1 = pool.rent()
        val b2 = pool.rent()
        assertEquals(0, pool.availablePermits)

        val waiter = async {
            val b3 = pool.rent(128)
            assertEquals(128, b3.length)
            b3.close()
        }
        delay(30)
        assertFalse(waiter.isCompleted)

        b1.close()
        waiter.await()
        b2.close()
        assertEquals(2, pool.availablePermits)
    }

    @Test
    fun cancelledChannelReclaimsAllUndeliveredBuffers() = runBlocking {
        val pool = TransferBufferPool(bufferSize = 1024, maxPoolBytes = 4096)
        val channel = Channel<OwnedTransferBuffer>(
            capacity = 4,
            onUndeliveredElement = { it.close() }
        )

        val sender = launch {
            try {
                repeat(10) {
                    val buf = pool.rent()
                    channel.send(buf)
                }
            } catch (_: CancellationException) {
                // Expected cancellation
            }
        }
        delay(30)
        sender.cancel()
        sender.join()
        channel.cancel()

        assertEquals(4, pool.availablePermits)
    }

    @Test
    fun pipelinedChunkHashingMatchesSingleThreadSha256Exactly() = runBlocking {
        val payloadSize = 3 * 1024 * 1024 + 13_337 // ~3.01 MiB uneven tail
        val payload = ByteArray(payloadSize) { ((it * 31) and 0xFF).toByte() }
        val expectedDigest = MessageDigest.getInstance("SHA-256").digest(payload)

        val chunkSize = 1024 * 1024 // 1 MiB
        val expectedChunkDigests = mutableListOf<Pair<Long, String>>()
        var offset = 0
        var idx = 0L
        while (offset < payloadSize) {
            val len = minOf(chunkSize, payloadSize - offset)
            val md = MessageDigest.getInstance("SHA-256")
            md.update(payload, offset, len)
            expectedChunkDigests.add(idx to md.digest().joinToString("") { "%02x".format(it) })
            offset += len
            idx++
        }

        val pool = TransferBufferPool(bufferSize = 65_536, maxPoolBytes = 2 * 1024 * 1024)
        val output = ByteArrayOutputStream(payloadSize)
        val recorded = mutableListOf<Triple<Long, Int, String>>()

        val result = StreamHasher.copyAndHashPipelinedWithChunkDigests(
            inputStream = ByteArrayInputStream(payload),
            outputStream = output,
            expectedBytes = payloadSize.toLong(),
            chunkSize = chunkSize,
            bufferPool = pool,
            onChunkPersisted = { cIdx, cLen, cHex ->
                recorded.add(Triple(cIdx, cLen, cHex))
            }
        )

        assertEquals(payloadSize.toLong(), result.sizeBytes)
        assertEquals(
            expectedDigest.joinToString("") { "%02x".format(it) },
            result.digest.value
        )
        assertArrayEquals(payload, output.toByteArray())
        assertEquals(expectedChunkDigests.size, recorded.size)
        for (i in expectedChunkDigests.indices) {
            assertEquals(expectedChunkDigests[i].first, recorded[i].first)
            assertEquals(expectedChunkDigests[i].second, recorded[i].third)
        }
        assertEquals(pool.maxBuffers, pool.availablePermits)
    }
}
