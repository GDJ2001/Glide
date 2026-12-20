namespace Glide.Desktop;

/// <summary>
/// Bounded I/O and pipeline configuration for <see cref="DesktopTransferEngine"/>.
/// Defaults are tuned for sustained 1 Gbps+ LAN throughput: 64 buffers (~4 MiB) per stage queue,
/// 32 MiB process-wide application buffer cap, and 1 MiB / 2 ms write coalescing.
/// </summary>
public sealed record DesktopTransferIoOptions
{
    public const int DefaultChunkBufferBytes = 65_520;
    public const int DefaultQueueBufferCount = 64;
    public const long DefaultMaxProcessTransferBufferBytes = 32L * 1024 * 1024; // 32 MiB
    public const int DefaultWriteCoalesceBufferBytes = 1024 * 1024; // 1 MiB
    public const int DefaultSocketBufferBytes = 2 * 1024 * 1024; // 2 MiB
    public static readonly TimeSpan DefaultMaxWriteBatchDelay = TimeSpan.FromMilliseconds(2);

    public static DesktopTransferIoOptions Default { get; } = new();

    /// <summary>
    /// Legacy pre-optimization sequential pipeline configuration used for baseline A/B benchmarking.
    /// </summary>
    public static DesktopTransferIoOptions LegacyBaseline { get; } = new()
    {
        EnableCoalescedFraming = false,
        EnableBoundedPipeline = false
    };

    public int ChunkBufferBytes { get; init; } = DefaultChunkBufferBytes;

    public int QueueBufferCount { get; init; } = DefaultQueueBufferCount;

    public long MaxProcessTransferBufferBytes { get; init; } = DefaultMaxProcessTransferBufferBytes;

    public int WriteCoalesceBufferBytes { get; init; } = DefaultWriteCoalesceBufferBytes;

    public int SocketBufferBytes { get; init; } = DefaultSocketBufferBytes;

    public TimeSpan MaxWriteBatchDelay { get; init; } = DefaultMaxWriteBatchDelay;

    public bool EnableCoalescedFraming { get; init; } = true;

    public bool EnableBoundedPipeline { get; init; } = true;

    /// <summary>
    /// Benchmark-only mode (Path 2): executes full TLS 1.3 + LAN Record framing + control protocol
    /// while bypassing receiver disk writes and file commit. Never enabled in production.
    /// </summary>
    public bool DiscardStorageForBenchmark { get; init; } = false;
}
