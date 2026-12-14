using System.Security.Cryptography;
using System.Text;
using Glide.Core.Models;
using Glide.Core.Storage;
using Xunit;

namespace Glide.Tests;

public sealed class DesktopResumeStoreTests : IDisposable
{
    private readonly string _testRoot;
    private readonly string _testDestDir;
    private long _clock;
    private DesktopResumeStore _store;

    public DesktopResumeStoreTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "GlideTest_Resume_" + Guid.NewGuid().ToString("N"));
        _testDestDir = Path.Combine(Path.GetTempPath(), "GlideTest_ResumeDest_" + Guid.NewGuid().ToString("N"));
        _clock = 1_000_000L;
        _store = new DesktopResumeStore(_testRoot, () => _clock, () => 0L);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testRoot)) Directory.Delete(_testRoot, true);
            if (Directory.Exists(_testDestDir)) Directory.Delete(_testDestDir, true);
        }
        catch { }
    }

    [Fact]
    public async Task InitializeReceiverAsync_NewSession_CreatesJournal()
    {
        var sessionId = new SessionId("11111111-1111-4111-8111-111111111111");
        var itemId = new ItemId("22222222-2222-4222-8222-222222222222");
        var peer = new string('a', 64);
        var root = new string('b', 64);

        var journal = await _store.InitializeReceiverAsync(sessionId, itemId, "file.bin", peer, 1024, 256, root);

        Assert.Equal(sessionId.Value, journal.OriginalSessionId);
        Assert.Equal(itemId.Value, journal.ItemId);
        Assert.Equal(DesktopResumeJournalRoles.Receiver, journal.JournalRole);
        Assert.Equal(0, journal.VerifiedChunks);
        Assert.Equal(0, journal.ContiguousByteOffset);
        Assert.NotNull(journal.StagingPath);
        Assert.True(Directory.Exists(journal.StagingPath));
    }

    [Fact]
    public async Task InitializeReceiverAsync_DuplicateSessionId_ReturnsExisting()
    {
        var sessionId = new SessionId("11111111-1111-4111-8111-111111111111");
        var itemId = new ItemId("22222222-2222-4222-8222-222222222222");
        var peer = new string('a', 64);
        var root = new string('b', 64);

        var first = await _store.InitializeReceiverAsync(sessionId, itemId, "file.bin", peer, 1024, 256, root);
        var second = await _store.InitializeReceiverAsync(sessionId, itemId, "file.bin", peer, 1024, 256, root);

        Assert.Equal(first.VerifiedChunks, second.VerifiedChunks);
        Assert.Equal(first.StagingPath, second.StagingPath);
    }

    [Fact]
    public async Task InitializeReceiverAsync_ExpiredJournal_PurgesAndRecreates()
    {
        var sessionId = new SessionId("11111111-1111-4111-8111-111111111111");
        var itemId = new ItemId("22222222-2222-4222-8222-222222222222");
        var peer = new string('a', 64);
        var root = new string('b', 64);

        var first = await _store.InitializeReceiverAsync(sessionId, itemId, "file.bin", peer, 1024, 256, root);
        var oldStaging = first.StagingPath;

        _clock += DesktopResumeStore.MaxTtlMilliseconds + 1;

        var second = await _store.InitializeReceiverAsync(sessionId, itemId, "file.bin", peer, 1024, 256, root);

        Assert.Equal(0, second.VerifiedChunks);
        Assert.Equal(0, second.ContiguousByteOffset);
    }

    [Fact]
    public async Task RecordReceiverChunkAsync_ExactNextChunk_Advances()
    {
        var sessionId = new SessionId("11111111-1111-4111-8111-111111111111");
        var itemId = new ItemId("22222222-2222-4222-8222-222222222222");
        var peer = new string('a', 64);
        var root = new string('b', 64);

        var journal = await _store.InitializeReceiverAsync(sessionId, itemId, "file.bin", peer, 1024, 256, root);

        var data = new byte[256];
        Random.Shared.NextBytes(data);

        bool ok = await _store.RecordReceiverChunkAsync(sessionId, itemId, 0L, data);

        Assert.True(ok);
        var updated = await _store.LoadAsync(sessionId, itemId);
        Assert.NotNull(updated);
        Assert.Equal(1, updated.VerifiedChunks);
        Assert.Equal(256, updated.ContiguousByteOffset);
    }

    [Fact]
    public async Task RecordReceiverChunkAsync_WrongChunkIndex_Rejects()
    {
        var sessionId = new SessionId("11111111-1111-4111-8111-111111111111");
        var itemId = new ItemId("22222222-2222-4222-8222-222222222222");
        var peer = new string('a', 64);
        var root = new string('b', 64);

        await _store.InitializeReceiverAsync(sessionId, itemId, "file.bin", peer, 1024, 256, root);

        var data = new byte[256];
        bool ok = await _store.RecordReceiverChunkAsync(sessionId, itemId, 1L, data);

        Assert.False(ok);
    }

    [Fact]
    public async Task ReconcileReceiverAsync_ValidChunks_ReturnsReady()
    {
        var sessionId = new SessionId("11111111-1111-4111-8111-111111111111");
        var itemId = new ItemId("22222222-2222-4222-8222-222222222222");
        var peer = new string('a', 64);
        var root = new string('b', 64);

        await _store.InitializeReceiverAsync(sessionId, itemId, "file.bin", peer, 1024, 256, root);

        var data = new byte[256];
        for (int i = 0; i < 4; i++)
        {
            Random.Shared.NextBytes(data);
            await _store.RecordReceiverChunkAsync(sessionId, itemId, i, data);
        }

        // re-create store to simulate restart
        var store2 = new DesktopResumeStore(_testRoot, () => _clock);
        var result = await store2.ReconcileReceiverAsync(sessionId, itemId, peer, true);

        Assert.Equal(DesktopResumeValidationCode.Ready, result.Code);
        Assert.NotNull(result.Journal);
        Assert.Equal(4, result.Journal.VerifiedChunks);
    }

    [Fact]
    public async Task ReconcileReceiverAsync_PeerRevoked_ReturnsUnauthorized()
    {
        var sessionId = new SessionId("11111111-1111-4111-8111-111111111111");
        var itemId = new ItemId("22222222-2222-4222-8222-222222222222");
        var peer = new string('a', 64);
        var root = new string('b', 64);

        await _store.InitializeReceiverAsync(sessionId, itemId, "file.bin", peer, 1024, 256, root);

        var data = new byte[256];
        await _store.RecordReceiverChunkAsync(sessionId, itemId, 0L, data);

        var result = await _store.ReconcileReceiverAsync(sessionId, itemId, peer, false);

        Assert.Equal(DesktopResumeValidationCode.Unauthorized, result.Code);
    }

    [Fact]
    public async Task PurgeExpiredAsync_OldJournals_Purged()
    {
        var sessionId = new SessionId("11111111-1111-4111-8111-111111111111");
        var itemId = new ItemId("22222222-2222-4222-8222-222222222222");
        var peer = new string('a', 64);
        var root = new string('b', 64);

        await _store.InitializeReceiverAsync(sessionId, itemId, "file.bin", peer, 1024, 256, root);

        _clock += DesktopResumeStore.MaxTtlMilliseconds + 1;

        var purged = await _store.PurgeExpiredAsync();

        Assert.Equal(1, purged);
    }

    [Fact]
    public async Task ComputeMerkleRootHex_MatchesAndroidParity()
    {
        // Verify Merkle root computation matches Android ContentDigestTree.computeRoot exact digests.
        byte[] h0 = SHA256.HashData(new byte[] { 1, 2, 3, 4 });
        byte[] h1 = SHA256.HashData(new byte[] { 5, 6, 7, 8 });
        byte[] h2 = SHA256.HashData(new byte[] { 9, 10, 11, 12 });
        byte[] h2Mutated = SHA256.HashData(new byte[] { 9, 10, 11, 13 });

        string h0Hex = Convert.ToHexStringLower(h0);
        string h1Hex = Convert.ToHexStringLower(h1);
        string h2Hex = Convert.ToHexStringLower(h2);
        string h2MutatedHex = Convert.ToHexStringLower(h2Mutated);

        string expectedZeroPair = Convert.ToHexStringLower(SHA256.HashData(new byte[64]));
        string expectedTwo = Convert.ToHexStringLower(SHA256.HashData([.. h0, .. h1]));
        byte[] pair01 = SHA256.HashData([.. h0, .. h1]);
        string expectedThree = Convert.ToHexStringLower(SHA256.HashData([.. pair01, .. h2]));

        string actualTwo = DesktopResumeStore.ComputeMerkleRootHex([h0Hex, h1Hex]);
        string actualThree = DesktopResumeStore.ComputeMerkleRootHex([h0Hex, h1Hex, h2Hex]);
        string actualMutated = DesktopResumeStore.ComputeMerkleRootHex([h0Hex, h1Hex, h2MutatedHex]);

        Assert.NotEqual(expectedZeroPair, actualTwo);
        Assert.Equal(expectedTwo, actualTwo);
        Assert.Equal(expectedThree, actualThree);
        Assert.NotEqual(actualThree, actualMutated);
    }

    [Fact]
    public async Task AssembleVerifiedReceiverAsync_CompleteChunks_PromotesToDestination()
    {
        var sessionId = new SessionId("11111111-1111-4111-8111-111111111111");
        var itemId = new ItemId("22222222-2222-4222-8222-222222222222");
        var peer = new string('a', 64);
        var root = new string('b', 64);

        int chunkSize = 256;
        long totalBytes = 1024;
        long chunkCount = totalBytes / chunkSize;

        var chunkHashes = new List<string>();
        var allData = new byte[totalBytes];
        Random.Shared.NextBytes(allData);
        using (var wholeHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            wholeHash.AppendData(allData);
            var wholeDigest = new Sha256Digest(Convert.ToHexStringLower(wholeHash.GetHashAndReset()));

            for (long i = 0; i < chunkCount; i++)
            {
                var chunk = new byte[chunkSize];
                Buffer.BlockCopy(allData, (int)(i * chunkSize), chunk, 0, chunkSize);
                chunkHashes.Add(Convert.ToHexStringLower(SHA256.HashData(chunk)));
            }

            // Compute the Merkle root
            var merkleRoot = DesktopResumeStore.ComputeMerkleRootHex(chunkHashes);

            // Use a different peer fingerprint to avoid conflicts
            var testPeer = new string('c', 64);
            var journal = await _store.InitializeReceiverAsync(sessionId, itemId, "test.bin", testPeer, totalBytes, chunkSize, merkleRoot);

            for (long i = 0; i < chunkCount; i++)
            {
                var chunk = new byte[chunkSize];
                Buffer.BlockCopy(allData, (int)(i * chunkSize), chunk, 0, chunkSize);
                await _store.RecordReceiverChunkAsync(sessionId, itemId, i, chunk);
            }

            // Re-create store to simulate restart and reconcile
            var store2 = new DesktopResumeStore(_testRoot, () => _clock);
            var reconcileResult = await store2.ReconcileReceiverAsync(sessionId, itemId, testPeer, true);
            Assert.Equal(DesktopResumeValidationCode.Ready, reconcileResult.Code);

            // Assemble
            var destPath = Path.Combine(_testDestDir, "final.bin");
            Directory.CreateDirectory(_testDestDir);
            bool ok = await store2.AssembleVerifiedReceiverAsync(sessionId, itemId, wholeDigest, destPath);

            Assert.True(ok);
            Assert.True(File.Exists(destPath));
            Assert.Equal(totalBytes, new FileInfo(destPath).Length);
        }
    }

    [Fact]
    public async Task LoadAsync_NonExistent_ReturnsNull()
    {
        var sessionId = new SessionId("11111111-1111-4111-8111-111111111111");
        var itemId = new ItemId("22222222-2222-4222-8222-222222222222");

        var result = await _store.LoadAsync(sessionId, itemId);

        Assert.Null(result);
    }

    [Fact]
    public async Task InitializeSenderAsync_NewSession_CreatesJournal()
    {
        var sessionId = new SessionId("11111111-1111-4111-8111-111111111111");
        var itemId = new ItemId("22222222-2222-4222-8222-222222222222");
        var peer = new string('a', 64);
        var sourcePath = Path.Combine(_testRoot, "source.bin");
        Directory.CreateDirectory(_testRoot);
        await File.WriteAllBytesAsync(sourcePath, new byte[] { 1, 2, 3, 4, 5 });

        var verifier = new DesktopResumeSourceVerifier();
        var snapshot = await verifier.SnapshotAsync(sourcePath, 1024 * 1024);

        var journal = await _store.InitializeSenderAsync(sessionId, itemId, "source.bin", peer, snapshot);

        Assert.Equal(DesktopResumeJournalRoles.Sender, journal.JournalRole);
        Assert.Equal(sourcePath, journal.SourcePath);
    }

    [Fact]
    public async Task RevalidateSenderAsync_SourceChanged_ReturnsSourceChanged()
    {
        var sessionId = new SessionId("11111111-1111-4111-8111-111111111111");
        var itemId = new ItemId("22222222-2222-4222-8222-222222222222");
        var peer = new string('d', 64);
        var sourcePath = Path.Combine(_testRoot, "source.bin");
        Directory.CreateDirectory(_testRoot);
        await File.WriteAllBytesAsync(sourcePath, new byte[] { 1, 2, 3, 4, 5 });

        var verifier = new DesktopResumeSourceVerifier();
        var snapshot = await verifier.SnapshotAsync(sourcePath, 1024 * 1024);

        await _store.InitializeSenderAsync(sessionId, itemId, "source.bin", peer, snapshot);

        // Modify source
        await File.WriteAllBytesAsync(sourcePath, new byte[] { 10, 20, 30 });

        var store2 = new DesktopResumeStore(_testRoot, () => _clock);
        var result = await store2.RevalidateSenderAsync(sessionId, itemId, peer, true, verifier);

        Assert.Equal(DesktopResumeValidationCode.SourceChanged, result.Code);
    }

    [Fact]
    public async Task EvictUnderStoragePressureAsync_JournalsExist_EvictsOldest()
    {
        var peer = new string('e', 64);
        var root = new string('f', 64);

        for (int i = 0; i < 3; i++)
        {
            var sessionId = new SessionId($"11111111-1111-4111-8111-{i:D12}");
            var itemId = new ItemId($"22222222-2222-4222-8222-{i:D12}");
            await _store.InitializeReceiverAsync(sessionId, itemId, $"file{i}.bin", peer, 1024, 256, root);
            _clock += 1000;
        }

        var store2 = new DesktopResumeStore(_testRoot, () => _clock, () => 1L);
        var evicted = await store2.EvictUnderStoragePressureAsync(1024L * 1024L * 1024L);

        Assert.True(evicted >= 1);
    }

    [Fact]
    public async Task PurgePeerAsync_RemovesAllJournalsForPeer()
    {
        var peer = new string('e', 64);
        var root = new string('f', 64);

        for (int i = 0; i < 2; i++)
        {
            var sessionId = new SessionId($"11111111-1111-4111-8111-{i:D12}");
            var itemId = new ItemId($"22222222-2222-4222-8222-{i:D12}");
            await _store.InitializeReceiverAsync(sessionId, itemId, $"file{i}.bin", peer, 1024, 256, root);
        }

        var purged = await _store.PurgePeerAsync(peer);

        Assert.Equal(2, purged);
    }

    [Fact]
    public async Task SnapshotAsync_MultiBlockLargeFile_MatchesSingleThreadedReferenceHashesAndMerkleRoot()
    {
        Directory.CreateDirectory(_testRoot);
        string sourcePath = Path.Combine(_testRoot, "multi-block.bin");
        int chunkSize = DesktopResumeSourceVerifier.DefaultChunkSize; // 1 MiB
        int totalLength = (18 * chunkSize) + 12_345; // > 16 MiB (spans 3 x 8 MiB blocks + tail)
        byte[] payload = RandomNumberGenerator.GetBytes(totalLength);
        await File.WriteAllBytesAsync(sourcePath, payload);

        DesktopResumeSourceSnapshot snapshot =
            await new DesktopResumeSourceVerifier().SnapshotAsync(sourcePath, chunkSize);

        string expectedWhole = Convert.ToHexStringLower(SHA256.HashData(payload));
        int expectedChunkCount = (totalLength + chunkSize - 1) / chunkSize;
        var expectedChunks = new List<string>(expectedChunkCount);
        for (int offset = 0; offset < totalLength; offset += chunkSize)
        {
            int len = Math.Min(chunkSize, totalLength - offset);
            expectedChunks.Add(Convert.ToHexStringLower(SHA256.HashData(payload.AsSpan(offset, len))));
        }

        string expectedRoot = DesktopResumeStore.ComputeMerkleRootHex(expectedChunks);

        Assert.Equal(totalLength, snapshot.TotalBytes);
        Assert.Equal(expectedChunkCount, snapshot.ChunkHashesHex.Count);
        Assert.Equal(expectedWhole, snapshot.WholeFileSha256Hex);
        Assert.Equal(expectedRoot, snapshot.ChunkRootHashHex);
        Assert.Equal(expectedChunks, snapshot.ChunkHashesHex);
    }

    [Fact]
    public async Task DesktopResumeSnapshotCache_ReusesCachedSnapshot_AndInvalidatesOnFileChange()
    {
        Directory.CreateDirectory(_testRoot);
        string sourcePath = Path.Combine(_testRoot, "cached-source.bin");
        byte[] payload1 = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
        await File.WriteAllBytesAsync(sourcePath, payload1);

        var cache = new DesktopResumeSnapshotCache(maxEntries: 8);
        DesktopResumeSourceSnapshot first = await cache.GetOrComputeAsync(sourcePath);
        DesktopResumeSourceSnapshot second = await cache.GetOrComputeAsync(sourcePath);

        Assert.Same(first, second);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(payload1)), first.WholeFileSha256Hex);

        byte[] payload2 = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 513);
        await File.WriteAllBytesAsync(sourcePath, payload2);
        File.SetLastWriteTimeUtc(sourcePath, first.LastWriteTimeUtc.AddSeconds(5));

        DesktopResumeSourceSnapshot updated = await cache.GetOrComputeAsync(sourcePath);
        Assert.NotSame(first, updated);
        Assert.Equal(payload2.Length, updated.TotalBytes);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(payload2)), updated.WholeFileSha256Hex);
    }

    [Fact]
    public async Task OpenReceiverStreamWriterAsync_ContiguousPayload_CheckpointsTruncatesCrashTailAndResumesCleanly()
    {
        var sessionId = new SessionId("11111111-1111-4111-8111-111111111111");
        var itemId = new ItemId("22222222-2222-4222-8222-222222222222");
        string testPeer = new('c', 64);

        int chunkSize = DesktopResumeSourceVerifier.DefaultChunkSize; // 1 MiB
        long totalBytes = (5L * chunkSize) + 777;
        byte[] allData = RandomNumberGenerator.GetBytes((int)totalBytes);
        var wholeDigest = new Sha256Digest(Convert.ToHexStringLower(SHA256.HashData(allData)));

        int chunkCount = (int)((totalBytes + chunkSize - 1L) / chunkSize);
        var chunkHashes = new List<string>(chunkCount);
        for (int i = 0; i < chunkCount; i++)
        {
            int off = i * chunkSize;
            int len = Math.Min(chunkSize, allData.Length - off);
            chunkHashes.Add(Convert.ToHexStringLower(SHA256.HashData(allData.AsSpan(off, len))));
        }

        string merkleRoot = DesktopResumeStore.ComputeMerkleRootHex(chunkHashes);
        var journal = await _store.InitializeReceiverAsync(
            sessionId, itemId, "contiguous.bin", testPeer, totalBytes, chunkSize, merkleRoot);

        // Write first 3 chunks through contiguous writer, forcing checkpoint at 2 MiB + final dispose checkpoint at 3 MiB.
        await using (var writer = await _store.OpenReceiverStreamWriterAsync(
            sessionId, itemId, expectedStartOffset: 0, checkpointIntervalBytes: 2L * chunkSize))
        {
            for (int i = 0; i < 3; i++)
            {
                await writer.WriteChunkAsync(
                    i,
                    allData.AsMemory(i * chunkSize, chunkSize),
                    precomputedSha256Hex: chunkHashes[i]);
            }
        }

        // Simulate uncheckpointed partial tail written before an unexpected power loss / crash.
        string payloadPartPath = Path.Combine(journal.StagingPath!, "payload.part");
        Assert.True(File.Exists(payloadPartPath));
        await using (var tailStream = new FileStream(payloadPartPath, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            await tailStream.WriteAsync(new byte[12_345]);
        }
        Assert.Equal((3L * chunkSize) + 12_345, new FileInfo(payloadPartPath).Length);

        // Reconcile from fresh store instance: must verify chunks and truncate tail back to exact 3 MiB boundary.
        var restartedStore = new DesktopResumeStore(_testRoot, () => _clock);
        var reconcile = await restartedStore.ReconcileReceiverAsync(
            sessionId, itemId, testPeer, peerStillTrusted: true);
        Assert.Equal(DesktopResumeValidationCode.Ready, reconcile.Code);
        Assert.NotNull(reconcile.Journal);
        Assert.Equal(3, reconcile.Journal.VerifiedChunks);
        Assert.Equal(3L * chunkSize, reconcile.Journal.ContiguousByteOffset);
        Assert.Equal(3L * chunkSize, new FileInfo(payloadPartPath).Length);

        // Resume remaining chunks from offset = 3 MiB.
        await using (var resumeWriter = await restartedStore.OpenReceiverStreamWriterAsync(
            sessionId, itemId, expectedStartOffset: 3L * chunkSize))
        {
            for (int i = 3; i < chunkCount; i++)
            {
                int off = i * chunkSize;
                int len = Math.Min(chunkSize, allData.Length - off);
                await resumeWriter.WriteChunkAsync(i, allData.AsMemory(off, len));
            }
            await resumeWriter.FlushAndCheckpointAsync();
        }

        Directory.CreateDirectory(_testDestDir);
        string destPath = Path.Combine(_testDestDir, "contiguous-final.bin");
        bool assembled = await restartedStore.AssembleVerifiedReceiverAsync(
            sessionId, itemId, wholeDigest, destPath);
        Assert.True(assembled);
        Assert.True(File.Exists(destPath));
        Assert.Equal(allData, await File.ReadAllBytesAsync(destPath));
        Assert.Null(await restartedStore.LoadAsync(sessionId, itemId));
    }
}
