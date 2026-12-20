import Foundation

public struct PackPlanItem: Equatable, Sendable {
    public let itemId: String
    public let name: String
    public let sizeBytes: Int64
    public let expectedDigestHex: String?

    public init(
        itemId: String,
        name: String,
        sizeBytes: Int64,
        expectedDigestHex: String? = nil
    ) {
        self.itemId = itemId
        self.name = name
        self.sizeBytes = sizeBytes
        self.expectedDigestHex = expectedDigestHex
    }
}

public enum TransferExecutionUnit: Equatable, Sendable {
    case singleItem(itemIndex: Int, item: PackPlanItem)
    case coalescedPack(startIndex: Int, items: [PackPlanItem], packedStreamBytes: Int64)

    public var startItemIndex: Int {
        switch self {
        case .singleItem(let itemIndex, _):
            return itemIndex
        case .coalescedPack(let startIndex, _, _):
            return startIndex
        }
    }

    public var itemCount: Int {
        switch self {
        case .singleItem:
            return 1
        case .coalescedPack(_, let items, _):
            return items.count
        }
    }
}

/// Deterministic planner that partitions accepted multi-file batches into coalesced
/// `pack-v1` streams (matching Android `BatchPackagePlanner` and Desktop `BatchPackagePlanner` byte-for-byte).
public enum BatchPackagePlanner {
    public static let maxPackStreamBytes: Int64 = 34_359_738_368 // 32 GiB
    public static let standaloneResumeItemThresholdBytes: Int64 = 1_048_576 // 1 MiB (matches resume-v1 Merkle chunk size)

    public static func plan(
        items: [PackPlanItem],
        packV1Negotiated: Bool,
        resumeV1Negotiated: Bool
    ) throws -> [TransferExecutionUnit] {
        if items.isEmpty { return [] }

        if !packV1Negotiated || items.count < 2 {
            return items.enumerated().map { .singleItem(itemIndex: $0.offset, item: $0.element) }
        }

        var units = [TransferExecutionUnit]()
        var currentRun = [PackPlanItem]()
        var runStart = 0
        var currentPayloadBytes: Int64 = 0

        func flushRun() throws {
            guard !currentRun.isEmpty else { return }
            if currentRun.count >= 2 {
                let packedBytes = try GlidePackStreamCodec.expectedPackedBytes(for: currentRun)
                units.append(.coalescedPack(
                    startIndex: runStart,
                    items: currentRun,
                    packedStreamBytes: packedBytes
                ))
            } else {
                units.append(.singleItem(itemIndex: runStart, item: currentRun[0]))
            }
            currentRun.removeAll(keepingCapacity: true)
            currentPayloadBytes = 0
        }

        for (i, item) in items.enumerated() {
            if item.sizeBytes < 0 {
                throw PackIntegrityError.invalidInput("Item size must be non-negative: \(item.sizeBytes)")
            }

            let forceStandalone = resumeV1Negotiated && item.sizeBytes >= standaloneResumeItemThresholdBytes
            if forceStandalone {
                try flushRun()
                units.append(.singleItem(itemIndex: i, item: item))
                runStart = i + 1
                continue
            }

            if !currentRun.isEmpty {
                let candidateCount = Int64(currentRun.count + 1)
                let (candidatePayload, payloadOverflow) = currentPayloadBytes.addingReportingOverflow(item.sizeBytes)
                guard !payloadOverflow else {
                    throw PackIntegrityError.invalidInput("Pack payload byte count overflow")
                }
                let (framingTotal, framingMulOverflow) = candidateCount.multipliedReportingOverflow(by: Int64(GlidePackStreamCodec.entryFramingBytes))
                guard !framingMulOverflow else {
                    throw PackIntegrityError.invalidInput("Pack framing byte count overflow")
                }
                let (headerPlusFraming, headerAddOverflow) = Int64(GlidePackStreamCodec.packHeaderBytes).addingReportingOverflow(framingTotal)
                guard !headerAddOverflow else {
                    throw PackIntegrityError.invalidInput("Pack header+framing byte count overflow")
                }
                let (candidatePacked, packedOverflow) = headerPlusFraming.addingReportingOverflow(candidatePayload)
                guard !packedOverflow else {
                    throw PackIntegrityError.invalidInput("Packed stream byte count overflow")
                }
                if candidatePacked > maxPackStreamBytes {
                    try flushRun()
                    runStart = i
                }
            } else {
                runStart = i
            }

            let (nextPayload, overflow) = currentPayloadBytes.addingReportingOverflow(item.sizeBytes)
            guard !overflow else {
                throw PackIntegrityError.invalidInput("Pack payload byte count overflow")
            }
            currentRun.append(item)
            currentPayloadBytes = nextPayload
        }

        try flushRun()
        return units
    }
}
