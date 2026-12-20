import XCTest
import CryptoKit
@testable import GlideCoreKit

private actor PackTestFailureBox {
    var failedIds: [String] = []

    func record(_ id: String) {
        failedIds.append(id)
    }

    func snapshot() -> [String] {
        failedIds
    }
}

private actor PackTestFilesBox {
    private var buffers: [String: Data] = [:]

    func open(_ id: String) {
        buffers[id] = Data()
    }

    func append(_ id: String, data: Data) {
        buffers[id, default: Data()].append(data)
    }

    func content(_ id: String) -> Data? {
        buffers[id]
    }
}

final class PackV1CodecAndPlannerTests: XCTestCase {
    private func hex(_ data: Data) -> String {
        data.map { String(format: "%02x", $0) }.joined()
    }

    private func sha256Hex(_ data: Data) -> String {
        SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
    }

    func testCrossPlatformGoldenHeaderVector() async throws {
        let itemId = "11223344-5566-4788-99aa-bbccddeeff00"
        let payload = Data("hello".utf8)
        let item = PackPlanItem(itemId: itemId, name: "hello.txt", sizeBytes: Int64(payload.count))
        let sink = MemoryPackByteSink()

        let result = try await GlidePackStreamCodec.writePackStream(
            items: [item],
            openSource: { _ in MemoryPackByteSource(data: payload) },
            sink: sink
        )

        let bytes = await sink.snapshot()
        XCTAssertEqual(result.actualStreamBytes, Int64(bytes.count))
        XCTAssertEqual(
            result.actualStreamBytes,
            Int64(GlidePackStreamCodec.packHeaderBytes + GlidePackStreamCodec.entryFramingBytes + payload.count)
        )
        let first40Hex = hex(bytes.prefix(40))
        XCTAssertEqual(
            first40Hex,
            "474c504b000000010000000147504b45112233445566478899aabbccddeeff000000000000000005"
        )
    }

    func testRoundTrip100SmallAndEmptyFiles() async throws {
        var items = [PackPlanItem]()
        var payloads = [String: Data]()
        for i in 0..<100 {
            let id = UUID().uuidString.lowercased()
            let data = (i % 10 == 0) ? Data() : Data(repeating: UInt8(i % 251), count: (i * 17) % 1024 + 1)
            items.append(PackPlanItem(itemId: id, name: "file_\(i).bin", sizeBytes: Int64(data.count)))
            payloads[id] = data
        }

        let sink = MemoryPackByteSink()
        let written = try await GlidePackStreamCodec.writePackStream(
            items: items,
            openSource: { MemoryPackByteSource(data: payloads[$0.itemId] ?? Data()) },
            sink: sink
        )
        let streamData = await sink.snapshot()
        let expectedBytes = try GlidePackStreamCodec.expectedPackedBytes(for: items)
        XCTAssertEqual(written.actualStreamBytes, expectedBytes)
        XCTAssertEqual(Int64(streamData.count), expectedBytes)

        let receivedBox = PackTestFilesBox()
        let source = MemoryPackByteSource(data: streamData)
        let read = try await GlidePackStreamCodec.demuxPackStream(
            source: source,
            expectedItems: items,
            openEntryStaging: { await receivedBox.open($0.itemId) },
            writeEntryChunk: { item, chunk in
                XCTAssertLessThanOrEqual(chunk.count, GlidePackStreamCodec.copyBufferBytes)
                await receivedBox.append(item.itemId, data: chunk)
            },
            onEntryVerified: { _, item, actualBytes, digestHex in
                let data = await receivedBox.content(item.itemId)
                XCTAssertEqual(data, payloads[item.itemId])
                XCTAssertEqual(actualBytes, item.sizeBytes)
                XCTAssertEqual(digestHex, self.sha256Hex(payloads[item.itemId] ?? Data()))
            }
        )

        XCTAssertEqual(read.verifiedCount, items.count)
        XCTAssertEqual(read.actualStreamBytes, written.actualStreamBytes)
        XCTAssertEqual(read.packDigestHex, written.packDigestHex)
    }

    func testRejectsBadMagicCountUuidTruncationDigestAndTrailingBytes() async throws {
        let item1 = PackPlanItem(itemId: UUID().uuidString.lowercased(), name: "a.bin", sizeBytes: 5)
        let item2 = PackPlanItem(itemId: UUID().uuidString.lowercased(), name: "b.bin", sizeBytes: 3)
        let payloads: [String: Data] = [item1.itemId: Data("hello".utf8), item2.itemId: Data("xyz".utf8)]

        let sink = MemoryPackByteSink()
        _ = try await GlidePackStreamCodec.writePackStream(
            items: [item1, item2],
            openSource: { MemoryPackByteSource(data: payloads[$0.itemId]!) },
            sink: sink
        )
        let validBytes = [UInt8](await sink.snapshot())

        // 1. Bad pack magic
        var badMagic = validBytes
        badMagic[0] = 0x58
        do {
            _ = try await GlidePackStreamCodec.demuxPackStream(
                source: MemoryPackByteSource(data: Data(badMagic)),
                expectedItems: [item1, item2],
                openEntryStaging: { _ in },
                writeEntryChunk: { _, _ in },
                onEntryVerified: { _, _, _, _ in }
            )
            XCTFail("Expected invalidPackHeader")
        } catch PackIntegrityError.invalidPackHeader {
        }

        // 2. Wrong item count
        var wrongCount = validBytes
        wrongCount[11] = 0x09
        do {
            _ = try await GlidePackStreamCodec.demuxPackStream(
                source: MemoryPackByteSource(data: Data(wrongCount)),
                expectedItems: [item1, item2],
                openEntryStaging: { _ in },
                writeEntryChunk: { _, _ in },
                onEntryVerified: { _, _, _, _ in }
            )
            XCTFail("Expected invalidPackHeader")
        } catch PackIntegrityError.invalidPackHeader {
        }

        // 3. Bad entry magic
        var badEntryMagic = validBytes
        badEntryMagic[12] = 0x58
        do {
            _ = try await GlidePackStreamCodec.demuxPackStream(
                source: MemoryPackByteSource(data: Data(badEntryMagic)),
                expectedItems: [item1, item2],
                openEntryStaging: { _ in },
                writeEntryChunk: { _, _ in },
                onEntryVerified: { _, _, _, _ in }
            )
            XCTFail("Expected invalidEntryHeader")
        } catch PackIntegrityError.invalidEntryHeader {
        }

        // 4. UUID mismatch
        var uuidMismatch = validBytes
        uuidMismatch[16] ^= 0xFF
        do {
            _ = try await GlidePackStreamCodec.demuxPackStream(
                source: MemoryPackByteSource(data: Data(uuidMismatch)),
                expectedItems: [item1, item2],
                openEntryStaging: { _ in },
                writeEntryChunk: { _, _ in },
                onEntryVerified: { _, _, _, _ in }
            )
            XCTFail("Expected invalidEntryHeader")
        } catch PackIntegrityError.invalidEntryHeader {
        }

        // 5. Truncated stream
        let truncated = Data(validBytes.dropLast(5))
        let truncatedFailed = PackTestFailureBox()
        do {
            _ = try await GlidePackStreamCodec.demuxPackStream(
                source: MemoryPackByteSource(data: truncated),
                expectedItems: [item1, item2],
                openEntryStaging: { _ in },
                writeEntryChunk: { _, _ in },
                onEntryVerified: { _, _, _, _ in },
                onEntryFailed: { _, item, _ in await truncatedFailed.record(item.itemId) }
            )
            XCTFail("Expected unexpectedEndOfStream")
        } catch PackIntegrityError.unexpectedEndOfStream {
            let ids = await truncatedFailed.snapshot()
            XCTAssertEqual(ids, [item2.itemId])
        }

        // 6. Corrupted trailer digest invokes onEntryFailed
        var corruptedDigest = validBytes
        corruptedDigest[12 + 28 + 5 + 8] ^= 0x01
        let digestFailed = PackTestFailureBox()
        do {
            _ = try await GlidePackStreamCodec.demuxPackStream(
                source: MemoryPackByteSource(data: Data(corruptedDigest)),
                expectedItems: [item1, item2],
                openEntryStaging: { _ in },
                writeEntryChunk: { _, _ in },
                onEntryVerified: { _, _, _, _ in },
                onEntryFailed: { _, item, _ in await digestFailed.record(item.itemId) }
            )
            XCTFail("Expected digestMismatch")
        } catch PackIntegrityError.digestMismatch {
            let ids = await digestFailed.snapshot()
            XCTAssertEqual(ids, [item1.itemId])
        }

        // 7. Trailing byte after final trailer
        var withTrailing = validBytes
        withTrailing.append(0x00)
        do {
            _ = try await GlidePackStreamCodec.demuxPackStream(
                source: MemoryPackByteSource(data: Data(withTrailing)),
                expectedItems: [item1, item2],
                openEntryStaging: { _ in },
                writeEntryChunk: { _, _ in },
                onEntryVerified: { _, _, _, _ in }
            )
            XCTFail("Expected trailingBytes")
        } catch PackIntegrityError.trailingBytes {
        }
    }

    func testBatchPackagePlannerPartitioning() throws {
        let smallA = PackPlanItem(itemId: UUID().uuidString.lowercased(), name: "a", sizeBytes: 100)
        let smallB = PackPlanItem(itemId: UUID().uuidString.lowercased(), name: "b", sizeBytes: 200)
        let oneMiB = PackPlanItem(
            itemId: UUID().uuidString.lowercased(),
            name: "big",
            sizeBytes: BatchPackagePlanner.standaloneResumeItemThresholdBytes
        )
        let smallC = PackPlanItem(itemId: UUID().uuidString.lowercased(), name: "c", sizeBytes: 50)
        let smallD = PackPlanItem(itemId: UUID().uuidString.lowercased(), name: "d", sizeBytes: 75)

        // Single item stays single
        let singleUnits = try BatchPackagePlanner.plan(items: [smallA], packV1Negotiated: true, resumeV1Negotiated: false)
        XCTAssertEqual(singleUnits.count, 1)

        // Disabled pack-v1 keeps every item standalone
        let disabledUnits = try BatchPackagePlanner.plan(items: [smallA, smallB], packV1Negotiated: false, resumeV1Negotiated: false)
        XCTAssertEqual(disabledUnits.count, 2)

        // Coalesced small batch
        let coalesced = try BatchPackagePlanner.plan(items: [smallA, smallB], packV1Negotiated: true, resumeV1Negotiated: false)
        XCTAssertEqual(coalesced.count, 1)
        if case .coalescedPack(let startIndex, let items, let packedBytes) = coalesced[0] {
            XCTAssertEqual(startIndex, 0)
            XCTAssertEqual(items.count, 2)
            XCTAssertEqual(packedBytes, Int64(12 + 2 * 68 + 300))
        } else {
            XCTFail("Expected coalescedPack")
        }

        // Resume splits >= 1 MiB standalone
        let split = try BatchPackagePlanner.plan(
            items: [smallA, smallB, oneMiB, smallC, smallD],
            packV1Negotiated: true,
            resumeV1Negotiated: true
        )
        XCTAssertEqual(split.count, 3)
        XCTAssertEqual(split[0].itemCount, 2)
        XCTAssertEqual(split[1].itemCount, 1)
        XCTAssertEqual(split[2].itemCount, 2)

        // > 32 GiB pack limit splits cleanly
        let large1 = PackPlanItem(itemId: UUID().uuidString.lowercased(), name: "l1", sizeBytes: 20_000_000_000)
        let large2 = PackPlanItem(itemId: UUID().uuidString.lowercased(), name: "l2", sizeBytes: 20_000_000_000)
        let capped = try BatchPackagePlanner.plan(items: [large1, large2], packV1Negotiated: true, resumeV1Negotiated: false)
        XCTAssertEqual(capped.count, 2)
    }

    func testPackControlEnvelopesValidation() throws {
        let sessionId = UUID().uuidString.lowercased()
        let batchId = UUID().uuidString.lowercased()
        let packId = UUID().uuidString.lowercased()
        let bulkRef = UUID().uuidString.lowercased()
        let validSha = String(repeating: "a", count: 64)

        let packStart = try LanEnvelope(
            type: LanMessageTypes.packStart,
            sessionId: sessionId,
            seq: 1,
            body: [
                "batchId": .string(batchId),
                "packId": .string(packId),
                "bulkRef": .string(bulkRef),
                "startItemIndex": .int(0),
                "itemCount": .int(2),
                "packedStreamBytes": .string("150")
            ]
        )
        _ = try LanProtocolCodec.decode(try LanProtocolCodec.encode(packStart))

        let packReady = try LanEnvelope(
            type: LanMessageTypes.packReady,
            sessionId: sessionId,
            seq: 2,
            body: ["batchId": .string(batchId), "packId": .string(packId)]
        )
        _ = try LanProtocolCodec.decode(try LanProtocolCodec.encode(packReady))

        let packEnd = try LanEnvelope(
            type: LanMessageTypes.packEnd,
            sessionId: sessionId,
            seq: 3,
            body: [
                "batchId": .string(batchId),
                "packId": .string(packId),
                "actualStreamBytes": .string("150"),
                "sha256": .string(validSha)
            ]
        )
        _ = try LanProtocolCodec.decode(try LanProtocolCodec.encode(packEnd))

        let packResultVerified = try LanEnvelope(
            type: LanMessageTypes.packResult,
            sessionId: sessionId,
            seq: 4,
            body: [
                "batchId": .string(batchId),
                "packId": .string(packId),
                "status": .string("verified"),
                "verifiedCount": .int(2),
                "totalVerifiedBytes": .string("2"),
                "sha256": .string(validSha)
            ]
        )
        _ = try LanProtocolCodec.decode(try LanProtocolCodec.encode(packResultVerified))

        let packResultFailed = try LanEnvelope(
            type: LanMessageTypes.packResult,
            sessionId: sessionId,
            seq: 5,
            body: [
                "batchId": .string(batchId),
                "packId": .string(packId),
                "status": .string("failed"),
                "verifiedCount": .int(0),
                "totalVerifiedBytes": .string("0"),
                "code": .string(LanWireErrorCodes.integrityMismatch)
            ]
        )
        _ = try LanProtocolCodec.decode(try LanProtocolCodec.encode(packResultFailed))

        // Invalid: verified PACK_RESULT must not carry 'code'
        let invalidVerified = try LanEnvelope(
            type: LanMessageTypes.packResult,
            sessionId: sessionId,
            seq: 6,
            body: [
                "batchId": .string(batchId),
                "packId": .string(packId),
                "status": .string("verified"),
                "verifiedCount": .int(2),
                "totalVerifiedBytes": .string("2"),
                "sha256": .string(validSha),
                "code": .string(LanWireErrorCodes.integrityMismatch)
            ]
        )
        XCTAssertThrowsError(try LanProtocolCodec.decode(try LanProtocolCodec.encode(invalidVerified)))

        // Invalid: PACK_START packedStreamBytes < 12
        let invalidStart = try LanEnvelope(
            type: LanMessageTypes.packStart,
            sessionId: sessionId,
            seq: 7,
            body: [
                "batchId": .string(batchId),
                "packId": .string(packId),
                "bulkRef": .string(bulkRef),
                "startItemIndex": .int(0),
                "itemCount": .int(1),
                "packedStreamBytes": .string("11")
            ]
        )
        XCTAssertThrowsError(try LanProtocolCodec.decode(try LanProtocolCodec.encode(invalidStart)))
    }
}
