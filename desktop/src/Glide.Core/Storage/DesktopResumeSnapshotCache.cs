using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Glide.Core.Storage;

/// <summary>
/// Thread-safe bounded cache of pre-verified <see cref="DesktopResumeSourceSnapshot"/> results,
/// keyed by canonical file path, byte length, last-write UTC timestamp, and chunk size.
/// Prevents redundant full-file hashing when UI selection pre-warming or concurrent send attempts
/// verify unchanged source files.
/// </summary>
public sealed class DesktopResumeSnapshotCache
{
    public const int DefaultMaxEntries = 64;

    public static DesktopResumeSnapshotCache Shared { get; } = new();

    private readonly record struct CacheKey(
        string CanonicalPath,
        long Length,
        long LastWriteUtcTicks,
        int ChunkSize);

    private sealed class CacheEntry
    {
        public required CacheKey Key { get; init; }
        public required Lazy<Task<DesktopResumeSourceSnapshot>> Computation { get; init; }
        public long LastAccessSequence;
    }

    private readonly int _maxEntries;
    private readonly ConcurrentDictionary<CacheKey, CacheEntry> _entries = new();
    private long _accessSequence;

    public DesktopResumeSnapshotCache(int maxEntries = DefaultMaxEntries)
    {
        _maxEntries = Math.Max(1, maxEntries);
    }

    public async Task<DesktopResumeSourceSnapshot> GetOrComputeAsync(
        string sourcePath,
        int chunkSize = DesktopResumeSourceVerifier.DefaultChunkSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);

        string fullPath = Path.GetFullPath(sourcePath);
        var info = new FileInfo(fullPath);
        if (!info.Exists || info.Length <= 0)
        {
            return await new DesktopResumeSourceVerifier()
                .SnapshotAsync(fullPath, chunkSize, cancellationToken)
                .ConfigureAwait(false);
        }

        string canonical = CanonicalPathKey(fullPath);
        var key = new CacheKey(canonical, info.Length, info.LastWriteTimeUtc.Ticks, chunkSize);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            CacheEntry entry = _entries.GetOrAdd(key, k => new CacheEntry
            {
                Key = k,
                LastAccessSequence = Interlocked.Increment(ref _accessSequence),
                Computation = new Lazy<Task<DesktopResumeSourceSnapshot>>(
                    () => ComputeSnapshotAsync(fullPath, chunkSize),
                    LazyThreadSafetyMode.ExecutionAndPublication)
            });

            Volatile.Write(ref entry.LastAccessSequence, Interlocked.Increment(ref _accessSequence));

            DesktopResumeSourceSnapshot snapshot;
            try
            {
                snapshot = await entry.Computation.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                _entries.TryRemove(new KeyValuePair<CacheKey, CacheEntry>(key, entry));
                throw;
            }

            info.Refresh();
            if (info.Exists &&
                info.Length == snapshot.TotalBytes &&
                info.LastWriteTimeUtc == snapshot.LastWriteTimeUtc)
            {
                TrimExcessEntries();
                return snapshot;
            }

            _entries.TryRemove(new KeyValuePair<CacheKey, CacheEntry>(key, entry));
            if (!info.Exists || info.Length <= 0)
            {
                return await new DesktopResumeSourceVerifier()
                    .SnapshotAsync(fullPath, chunkSize, cancellationToken)
                    .ConfigureAwait(false);
            }

            key = new CacheKey(canonical, info.Length, info.LastWriteTimeUtc.Ticks, chunkSize);
        }
    }

    public async Task PrewarmAsync(
        IEnumerable<string> filePaths,
        int chunkSize = DesktopResumeSourceVerifier.DefaultChunkSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filePaths);

        foreach (string path in filePaths)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length <= 0)
                {
                    continue;
                }

                await GetOrComputeAsync(path, chunkSize, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Best-effort speculative warm-up; send path validates and surfaces real errors.
            }
        }
    }

    public void Invalidate(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return;
        }

        string canonical = CanonicalPathKey(Path.GetFullPath(sourcePath));
        foreach (KeyValuePair<CacheKey, CacheEntry> pair in _entries)
        {
            if (string.Equals(pair.Key.CanonicalPath, canonical, StringComparison.Ordinal))
            {
                _entries.TryRemove(pair);
            }
        }
    }

    public void Clear() => _entries.Clear();

    private static Task<DesktopResumeSourceSnapshot> ComputeSnapshotAsync(string fullPath, int chunkSize) =>
        new DesktopResumeSourceVerifier().SnapshotAsync(fullPath, chunkSize, CancellationToken.None);

    private static string CanonicalPathKey(string fullPath) =>
        OperatingSystem.IsWindows() ? fullPath.ToUpperInvariant() : fullPath;

    private void TrimExcessEntries()
    {
        int count = _entries.Count;
        if (count <= _maxEntries)
        {
            return;
        }

        int toRemove = count - _maxEntries;
        foreach (KeyValuePair<CacheKey, CacheEntry> oldest in _entries
                     .OrderBy(static pair => Volatile.Read(ref pair.Value.LastAccessSequence))
                     .Take(toRemove))
        {
            _entries.TryRemove(oldest);
        }
    }
}
