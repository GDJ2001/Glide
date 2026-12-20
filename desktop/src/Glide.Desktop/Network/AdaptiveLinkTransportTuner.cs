namespace Glide.Desktop.Network;

/// <summary>
/// Maps live <see cref="HotspotBandScoreResult"/> tiers into bounded TCP socket windows
/// and pipeline coalescing options to maximize throughput on 5 GHz / MLO links while
/// minimizing bufferbloat on long-distance 2.4 GHz links.
/// </summary>
public static class AdaptiveLinkTransportTuner
{
    public const int UltraSocketBufferBytes = 8 * 1024 * 1024;
    public const int Standard5GhzSocketBufferBytes = 4 * 1024 * 1024;
    public const int LongRange24GhzSocketBufferBytes = 1 * 1024 * 1024;

    public static DesktopTransferIoOptions CreateIoOptions(
        HotspotBandScoreResult? score,
        DesktopTransferIoOptions? baseline = null)
    {
        DesktopTransferIoOptions baseOptions = baseline ?? DesktopTransferIoOptions.Default;
        if (score is null)
        {
            return baseOptions;
        }

        return score.Tier switch
        {
            HotspotTransportTier.UltraMultiGigOr5Ghz => baseOptions with
            {
                SocketBufferBytes = UltraSocketBufferBytes,
                WriteCoalesceBufferBytes = 2 * 1024 * 1024,
                QueueBufferCount = 128,
                MaxWriteBatchDelay = TimeSpan.FromMilliseconds(2)
            },
            HotspotTransportTier.Standard5Ghz => baseOptions with
            {
                SocketBufferBytes = Standard5GhzSocketBufferBytes,
                WriteCoalesceBufferBytes = 1 * 1024 * 1024,
                QueueBufferCount = 64,
                MaxWriteBatchDelay = TimeSpan.FromMilliseconds(2)
            },
            HotspotTransportTier.LongRange24Ghz => baseOptions with
            {
                SocketBufferBytes = LongRange24GhzSocketBufferBytes,
                WriteCoalesceBufferBytes = 256 * 1024,
                QueueBufferCount = 32,
                MaxWriteBatchDelay = TimeSpan.FromMilliseconds(1)
            },
            _ => baseOptions
        };
    }
}
