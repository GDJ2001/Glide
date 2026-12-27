namespace Glide.Desktop.Network;

/// <summary>
/// Maps live <see cref="HotspotBandScoreResult"/> tiers and negotiated link rates into bounded
/// TCP socket windows (~20 ms BDP) and pipeline coalescing options to maximize sustained
/// throughput while eliminating TX-ring bufferbloat and sawtooth oscillation on mixed Wi-Fi 5/6 links.
/// </summary>
public static class AdaptiveLinkTransportTuner
{
    public const int UltraSocketBufferBytes = 4 * 1024 * 1024;
    public const int Standard5GhzWifi6SocketBufferBytes = 2 * 1024 * 1024;
    public const int Standard5GhzWifi5SocketBufferBytes = 3 * 512 * 1024; // 1.5 MiB
    public const int LongRange24GhzSocketBufferBytes = 1 * 1024 * 1024;
    public const int MinSocketBufferBytes = 512 * 1024;
    public const int MaxSocketBufferBytes = 4 * 1024 * 1024;

    public static DesktopTransferIoOptions CreateIoOptions(
        HotspotBandScoreResult? score,
        DesktopTransferIoOptions? baseline = null,
        HotspotActiveLinkTelemetry? telemetry = null)
    {
        DesktopTransferIoOptions baseOptions = baseline ?? DesktopTransferIoOptions.Default;
        if (score is null && telemetry is null)
        {
            return baseOptions;
        }

        int linkRateMbps = telemetry is null ? 0 : Math.Max(telemetry.RxRateMbps, telemetry.TxRateMbps);
        int bdpSocketBytes = linkRateMbps > 0
            ? Math.Clamp(linkRateMbps * 2_500, MinSocketBufferBytes, MaxSocketBufferBytes)
            : 0;

        if (telemetry != null && bdpSocketBytes > 0)
        {
            bool isHighBand = HotspotBandScorer.IsHighFrequencyBand(telemetry.Band);
            int coalesce = linkRateMbps >= 600
                ? 2 * 1024 * 1024
                : isHighBand ? 1 * 1024 * 1024 : 256 * 1024;
            int queueCount = linkRateMbps >= 600 ? 96 : isHighBand ? 64 : 32;
            TimeSpan delay = isHighBand ? TimeSpan.FromMilliseconds(2) : TimeSpan.FromMilliseconds(1);

            return baseOptions with
            {
                SocketBufferBytes = bdpSocketBytes,
                WriteCoalesceBufferBytes = coalesce,
                QueueBufferCount = queueCount,
                MaxWriteBatchDelay = delay
            };
        }

        bool isWifi5 = score?.BandSummaryLabel.Contains("802.11ac", StringComparison.OrdinalIgnoreCase) == true;
        return score?.Tier switch
        {
            HotspotTransportTier.UltraMultiGigOr5Ghz => baseOptions with
            {
                SocketBufferBytes = isWifi5 ? Standard5GhzWifi5SocketBufferBytes : Standard5GhzWifi6SocketBufferBytes,
                WriteCoalesceBufferBytes = isWifi5 ? 1 * 1024 * 1024 : 2 * 1024 * 1024,
                QueueBufferCount = isWifi5 ? 64 : 96,
                MaxWriteBatchDelay = TimeSpan.FromMilliseconds(2)
            },
            HotspotTransportTier.Standard5Ghz => baseOptions with
            {
                SocketBufferBytes = isWifi5 ? Standard5GhzWifi5SocketBufferBytes : Standard5GhzWifi6SocketBufferBytes,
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
