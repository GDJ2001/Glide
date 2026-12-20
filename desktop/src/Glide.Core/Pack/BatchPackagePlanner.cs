namespace Glide.Core.Pack;

public sealed record PackPlanItem(
    string ItemId,
    string Name,
    long SizeBytes,
    string? ExpectedDigestHex = null);

public abstract record TransferExecutionUnit(int StartItemIndex, int ItemCount)
{
    public sealed record SingleItem(int ItemIndex, PackPlanItem Item)
        : TransferExecutionUnit(ItemIndex, 1);

    public sealed record CoalescedPack(
        int StartIndex,
        IReadOnlyList<PackPlanItem> Items,
        long PackedStreamBytes)
        : TransferExecutionUnit(StartIndex, Items.Count);
}

/// <summary>
/// Deterministic planner that partitions accepted multi-file batches into coalesced
/// <c>pack-v1</c> streams (matching Android <c>BatchPackagePlanner</c> byte-for-byte).
/// </summary>
public static class BatchPackagePlanner
{
    public const long MaxPackStreamBytes = 34_359_738_368L; // 32 GiB
    public const long StandaloneResumeItemThresholdBytes = 1_048_576L; // 1 MiB (matches resume-v1 Merkle chunk size)

    public static IReadOnlyList<TransferExecutionUnit> Plan(
        IReadOnlyList<PackPlanItem> items,
        bool packV1Negotiated,
        bool resumeV1Negotiated)
    {
        if (items.Count == 0) return Array.Empty<TransferExecutionUnit>();

        if (!packV1Negotiated || items.Count < 2)
        {
            var singletons = new List<TransferExecutionUnit>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                singletons.Add(new TransferExecutionUnit.SingleItem(i, items[i]));
            }
            return singletons;
        }

        var units = new List<TransferExecutionUnit>();
        var currentRun = new List<PackPlanItem>();
        int runStart = 0;
        long currentPayloadBytes = 0;

        void FlushRun()
        {
            if (currentRun.Count == 0) return;
            if (currentRun.Count >= 2)
            {
                long packedBytes = GlidePackStreamCodec.ExpectedPackedBytes(currentRun);
                units.Add(new TransferExecutionUnit.CoalescedPack(
                    runStart,
                    currentRun.ToArray(),
                    packedBytes));
            }
            else
            {
                units.Add(new TransferExecutionUnit.SingleItem(runStart, currentRun[0]));
            }
            currentRun.Clear();
            currentPayloadBytes = 0;
        }

        for (int i = 0; i < items.Count; i++)
        {
            PackPlanItem item = items[i];
            bool forceStandalone = resumeV1Negotiated && item.SizeBytes >= StandaloneResumeItemThresholdBytes;
            if (forceStandalone)
            {
                FlushRun();
                units.Add(new TransferExecutionUnit.SingleItem(i, item));
                runStart = i + 1;
                continue;
            }

            if (currentRun.Count > 0)
            {
                long candidateCount = currentRun.Count + 1;
                long candidatePayload = checked(currentPayloadBytes + item.SizeBytes);
                long candidatePacked = checked(
                    GlidePackStreamCodec.PackHeaderBytes +
                    checked(candidateCount * GlidePackStreamCodec.EntryFramingBytes) +
                    candidatePayload);
                if (candidatePacked > MaxPackStreamBytes)
                {
                    FlushRun();
                    runStart = i;
                }
            }
            else
            {
                runStart = i;
            }

            currentRun.Add(item);
            currentPayloadBytes = checked(currentPayloadBytes + item.SizeBytes);
        }

        FlushRun();
        return units;
    }
}
