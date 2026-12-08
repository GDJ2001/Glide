package dev.glide.transport.lan.framing

import dev.glide.core.domain.BulkRef
import dev.glide.core.domain.ItemId
import dev.glide.core.domain.PeerId
import dev.glide.core.domain.SessionId
import dev.glide.core.ports.IncomingStream
import dev.glide.core.ports.StreamExpectation
import dev.glide.core.stream.HashingInputStream
import dev.glide.core.stream.StreamHasher
import dev.glide.core.transport.lan.LanRecord
import dev.glide.core.transport.lan.TransferBufferPool
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.PipedInputStream
import java.io.PipedOutputStream
import java.security.MessageDigest
import java.util.UUID

class LanMulticorePipelineTest {

    @Test
    fun bufferedReaderAndCoalescingWriterRoundTripZeroAllocOwnedData() = runBlocking {
        val pool = TransferBufferPool(bufferSize = 65_536, maxPoolBytes = 4 * 1024 * 1024)
        val pipeOut = PipedOutputStream()
        val pipeIn = PipedInputStream(pipeOut, 256 * 1024)
        val writer = LanRecordWriter(pipeOut, coalesceDataWrites = true)
        val bulkRef = BulkRef(UUID.randomUUID().toString())
        val chunks = List(20) { i ->
            ByteArray(if (i == 19) 12_345 else 65_520) { ((it + i) and 0xFF).toByte() }
        }
        val expectedTotal = chunks.sumOf { it.size.toLong() }

        val writerJob = launch(Dispatchers.IO) {
            chunks.forEachIndexed { index, bytes ->
                writer.writeData(bulkRef, bytes)
                if (index == 10) {
                    writer.writeControl("""{"type":"ping"}""".toByteArray())
                }
            }
            writer.writeStreamEnd(bulkRef, expectedTotal)
            pipeOut.close()
        }

        val reader = BufferedLanRecordReader(pipeIn, bufferPool = pool)
        val receivedChunks = mutableListOf<ByteArray>()
        var sawControl = false
        var sawStreamEnd = false

        while (true) {
            when (val record = reader.readPooledRecord()) {
                is PooledLanRecord.OwnedData -> {
                    record.buffer.use { owned ->
                        assertEquals(bulkRef, record.bulkRef)
                        receivedChunks.add(owned.data.copyOf(owned.length))
                    }
                }
                is PooledLanRecord.Other -> {
                    when (val r = record.record) {
                        is LanRecord.Control -> sawControl = true
                        is LanRecord.StreamEnd -> {
                            assertEquals(expectedTotal, r.actualBytes)
                            sawStreamEnd = true
                            break
                        }
                        else -> Unit
                    }
                }
            }
        }

        writerJob.join()
        assertTrue(sawControl)
        assertTrue(sawStreamEnd)
        assertEquals(chunks.size, receivedChunks.size)
        for (i in chunks.indices) {
            assertArrayEquals(chunks[i], receivedChunks[i])
        }
        assertEquals(pool.maxBuffers, pool.availablePermits)
    }

    @Test
    fun streamBridgeThreeStageSendAndReceiveMatchesDigestAndReclaimsBuffers() = runBlocking {
        val pool = TransferBufferPool(bufferSize = 65_536, maxPoolBytes = 8 * 1024 * 1024)
        val bridge = LanStreamBridge(bufferPool = pool)

        val payloadSize = 5 * 1024 * 1024 + 777 // ~5 MiB
        val payload = ByteArray(payloadSize) { ((it * 17 + 3) and 0xFF).toByte() }
        val expectedSha = MessageDigest.getInstance("SHA-256").digest(payload)
            .joinToString("") { "%02x".format(it) }

        val hashingInput = HashingInputStream(
            delegate = ByteArrayInputStream(payload),
            expectedBytes = payloadSize.toLong()
        )
        val bulkRef = bridge.prepareStream { hashingInput }
        val peerId = PeerId("peer-pipeline")
        bridge.registerExpectedStream(
            StreamExpectation(
                sessionId = SessionId(UUID.randomUUID().toString()),
                itemId = ItemId(UUID.randomUUID().toString()),
                bulkRef = bulkRef,
                sizeBytes = payloadSize.toLong()
            )
        )

        val pipeOut = PipedOutputStream()
        val pipeIn = PipedInputStream(pipeOut, 512 * 1024)
        val writer = LanRecordWriter(pipeOut, coalesceDataWrites = true)

        var incomingStream: IncomingStream? = null
        val receiveReader = BufferedLanRecordReader(pipeIn, bufferPool = pool)
        val incomingReady = kotlinx.coroutines.CompletableDeferred<IncomingStream>()

        val netReadJob = launch(Dispatchers.IO) {
            while (true) {
                when (val pooled = receiveReader.readPooledRecord()) {
                    is PooledLanRecord.OwnedData -> {
                        bridge.handleIncomingData(
                            peerId = peerId,
                            bulkRef = pooled.bulkRef,
                            buffer = pooled.buffer,
                            onIncomingStream = { stream ->
                                incomingStream = stream
                                incomingReady.complete(stream)
                            },
                            onBulkProgress = {}
                        )
                    }
                    is PooledLanRecord.Other -> {
                        val rec = pooled.record
                        if (rec is LanRecord.StreamEnd) {
                            bridge.handleIncomingStreamEnd(
                                peerId = peerId,
                                record = rec,
                                onIncomingStream = { incomingReady.complete(it) },
                                onBulkProgress = {}
                            )
                            break
                        }
                    }
                }
            }
        }

        val sendJob = launch(Dispatchers.IO) {
            bridge.sendStream(peerId, bulkRef, writer).collect()
            pipeOut.close()
        }

        val consumerDeferred = async(Dispatchers.IO) {
            val incoming = incomingReady.await()
            StreamHasher.copyAndHash(
                inputStream = incoming.stream,
                outputStream = null,
                expectedBytes = payloadSize.toLong()
            )
        }

        sendJob.join()
        netReadJob.join()
        val consumerResult = consumerDeferred.await()

        assertTrue(hashingInput.isEof)
        assertEquals(payloadSize.toLong(), hashingInput.bytesRead)
        assertEquals(expectedSha, hashingInput.sha256Digest.value)
        assertEquals(payloadSize.toLong(), consumerResult.sizeBytes)
        assertEquals(expectedSha, consumerResult.digest.value)

        bridge.close()
        assertEquals(pool.maxBuffers, pool.availablePermits)
    }

    @Test
    fun streamBridgeCancellationReclaimsAllPoolPermits() = runBlocking {
        val pool = TransferBufferPool(bufferSize = 65_536, maxPoolBytes = 1024 * 1024) // 16 buffers
        val bridge = LanStreamBridge(bufferPool = pool)

        val totalSize = 16L * 1024L * 1024L
        val bulkRef = BulkRef(UUID.randomUUID().toString())
        val peerId = PeerId("peer-cancel")
        bridge.registerExpectedStream(
            StreamExpectation(
                sessionId = SessionId(UUID.randomUUID().toString()),
                itemId = ItemId(UUID.randomUUID().toString()),
                bulkRef = bulkRef,
                sizeBytes = totalSize
            )
        )

        val feeder = launch(Dispatchers.IO) {
            try {
                repeat(40) {
                    val buf = pool.rent(65_520)
                    bridge.handleIncomingData(
                        peerId = peerId,
                        bulkRef = bulkRef,
                        buffer = buf,
                        onIncomingStream = {},
                        onBulkProgress = {}
                    )
                }
            } catch (_: CancellationException) {
            } catch (_: java.io.IOException) {
                // Expected once cancelPayload/close removes expectedStream or closes channel
            }
        }

        delay(40)
        bridge.cancelPayload(bulkRef)
        feeder.cancel()
        feeder.join()
        bridge.close()

        assertEquals(pool.maxBuffers, pool.availablePermits)
    }
}
