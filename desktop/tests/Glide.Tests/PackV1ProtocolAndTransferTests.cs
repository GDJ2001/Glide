using System.Text;
using System.Text.Json.Nodes;
using Glide.Core.Codec;
using Glide.Core.Models;
using Glide.Core.Pack;
using Glide.Core.Pairing;
using Glide.Core.Storage;
using Glide.Desktop;
using Glide.Transport.Sockets;

namespace Glide.Tests;

public sealed class PackV1ProtocolAndTransferTests : IDisposable
{
    private readonly string _root;

    public PackV1ProtocolAndTransferTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "GlidePackV1Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch { }
    }

    [Fact]
    public async Task HeaderWireBytes_MatchCrossPlatformBigEndianVector()
    {
        var item = new PackPlanItem("11223344-5566-4788-99aa-bbccddeeff00", "hello.txt", 5);
        byte[] payload = "hello"u8.ToArray();

        using var ms = new MemoryStream();
        PackWriteResult write = await GlidePackStreamCodec.WritePackStreamAsync(
            [item],
            (_, _) => ValueTask.FromResult<Stream>(new MemoryStream(payload)),
            ms);

        byte[] bytes = ms.ToArray();
        Assert.Equal(GlidePackStreamCodec.ExpectedPackedBytes([item]), bytes.Length);
        Assert.Equal(bytes.Length, write.ActualStreamBytes);

        string prefixHex = Convert.ToHexStringLower(bytes.AsSpan(0, 40));
        string expectedPrefix =
            "474c504b" + // GLPK
            "00000001" + // version 1
            "00000001" + // itemCount 1
            "47504b45" + // GPKE
            "112233445566478899aabbccddeeff00" + // big-endian UUID
            "0000000000000005"; // sizeBytes 5
        Assert.Equal(expectedPrefix, prefixHex);
    }

    [Fact]
    public void ProtocolCodec_ValidatesPackControlMessagesStrictly()
    {
        Assert.Contains(ProtocolCapabilities.PackV1, ProtocolCapabilities.ProductionOptional);
        Assert.DoesNotContain(ProtocolCapabilities.IdentityV1, ProtocolCapabilities.ProductionOptional);
        Assert.DoesNotContain(ProtocolCapabilities.ResumeV1, ProtocolCapabilities.ProductionOptional);

        var sid = new SessionId(Guid.NewGuid().ToString("D").ToLowerInvariant());
        string bid = Guid.NewGuid().ToString("D").ToLowerInvariant();
        string pid = Guid.NewGuid().ToString("D").ToLowerInvariant();
        string sha = new('a', 64);

        Envelope[] valid =
        [
            new(1, MessageTypes.PackStart, sid, new MessageId(Guid.NewGuid().ToString("D").ToLowerInvariant()), 1, new JsonObject
            {
                ["batchId"] = bid, ["packId"] = pid, ["bulkRef"] = "b1", ["startItemIndex"] = 0, ["itemCount"] = 2, ["packedStreamBytes"] = "150"
            }),
            new(1, MessageTypes.PackReady, sid, new MessageId(Guid.NewGuid().ToString("D").ToLowerInvariant()), 2, new JsonObject
            {
                ["batchId"] = bid, ["packId"] = pid
            }),
            new(1, MessageTypes.PackEnd, sid, new MessageId(Guid.NewGuid().ToString("D").ToLowerInvariant()), 3, new JsonObject
            {
                ["batchId"] = bid, ["packId"] = pid, ["actualStreamBytes"] = "150", ["sha256"] = sha
            }),
            new(1, MessageTypes.PackResult, sid, new MessageId(Guid.NewGuid().ToString("D").ToLowerInvariant()), 4, new JsonObject
            {
                ["batchId"] = bid, ["packId"] = pid, ["status"] = "verified", ["verifiedCount"] = 2, ["totalVerifiedBytes"] = "2", ["sha256"] = sha
            }),
            new(1, MessageTypes.PackResult, sid, new MessageId(Guid.NewGuid().ToString("D").ToLowerInvariant()), 5, new JsonObject
            {
                ["batchId"] = bid, ["packId"] = pid, ["status"] = "failed", ["verifiedCount"] = 0, ["totalVerifiedBytes"] = "0", ["code"] = WireErrorCodes.IntegrityMismatch
            })
        ];

        foreach (Envelope env in valid)
        {
            Envelope decoded = ProtocolCodec.Decode(ProtocolCodec.Encode(env));
            Assert.Equal(env.Type, decoded.Type);
        }

        var invalidStart = new Envelope(1, MessageTypes.PackStart, sid, new MessageId(Guid.NewGuid().ToString("D").ToLowerInvariant()), 6, new JsonObject
        {
            ["batchId"] = bid, ["packId"] = pid, ["bulkRef"] = "b1", ["startItemIndex"] = 0, ["itemCount"] = 2, ["packedStreamBytes"] = "11"
        });
        Assert.Throws<ProtocolViolationException>(() => ProtocolCodec.Decode(ProtocolCodec.Encode(invalidStart)));
    }

    [Fact]
    public void BatchPackagePlanner_SplitsAroundGiantResumableFile()
    {
        var items = new[]
        {
            new PackPlanItem(Guid.NewGuid().ToString("D"), "a", 100),
            new PackPlanItem(Guid.NewGuid().ToString("D"), "b", 200),
            new PackPlanItem(Guid.NewGuid().ToString("D"), "big.iso", BatchPackagePlanner.StandaloneResumeItemThresholdBytes),
            new PackPlanItem(Guid.NewGuid().ToString("D"), "c", 300),
            new PackPlanItem(Guid.NewGuid().ToString("D"), "d", 400)
        };

        IReadOnlyList<TransferExecutionUnit> legacy = BatchPackagePlanner.Plan(items, packV1Negotiated: false, resumeV1Negotiated: false);
        Assert.All(legacy, static u => Assert.IsType<TransferExecutionUnit.SingleItem>(u));

        IReadOnlyList<TransferExecutionUnit> planned = BatchPackagePlanner.Plan(items, packV1Negotiated: true, resumeV1Negotiated: true);
        Assert.Equal(3, planned.Count);
        Assert.IsType<TransferExecutionUnit.CoalescedPack>(planned[0]);
        Assert.IsType<TransferExecutionUnit.SingleItem>(planned[1]);
        Assert.IsType<TransferExecutionUnit.CoalescedPack>(planned[2]);
    }

    [Fact]
    public async Task EngineLoopback_FiveHundredSmallFiles_UsesPackV1_SingleHistoryBatch_AndNoPhaseFlicker()
    {
        string srcDir = Path.Combine(_root, "src");
        string dstDir = Path.Combine(_root, "dst");
        string stgDir = Path.Combine(_root, "stg");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);
        Directory.CreateDirectory(stgDir);

        var files = new List<DesktopTransferFile>(500);
        var expected = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (int i = 0; i < 500; i++)
        {
            string rel = i % 5 == 0 ? Path.Combine("sub", $"f_{i:D4}.txt") : $"f_{i:D4}.txt";
            string full = Path.Combine(srcDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            byte[] content = i % 10 == 0 ? [] : Encoding.UTF8.GetBytes($"pack-v1-file-{i}");
            await File.WriteAllBytesAsync(full, content);
            files.Add(new DesktopTransferFile(full, rel.Replace('\\', '/'), content.Length));
            expected[rel.Replace('\\', '/')] = content;
        }

        using var listener = new TlsSocketListener(port: 0);
        var authority = new LanInvitationAuthority();
        string token = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        LanInvitation invitation = authority.Publish(new LanInvitation(
            invitationId: Guid.NewGuid().ToString("D").ToLowerInvariant(),
            presence: Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)),
            name: "PackV1 Receiver",
            platform: "windows",
            endpoints: [new LanEndpoint("127.0.0.1", listener.BoundPort)],
            spkiSha256: listener.LocalSpkiSha256,
            token: token,
            expiresAt: (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120).ToString(),
            ttlSeconds: 120));
        var store = new QuarantineStagingStore(stgDir, dstDir);
        var engine = new DesktopTransferEngine();

        var recvInteraction = new RecordingPackInteraction();
        var sendInteraction = new RecordingPackInteraction();

        Task<DesktopTransferResult> serverTask = Task.Run(async () =>
        {
            await using TlsSocketConnection conn = await listener.AcceptConnectionAsync();
            return await engine.ReceiveAsync(
                conn,
                new DesktopReceiveRequest(store, authority, "PackV1 Receiver"),
                recvInteraction);
        });

        DesktopTransferResult sendResult = await engine.SendAsync(
            new DesktopSendRequest("127.0.0.1", listener.BoundPort, files, invitation, "PackV1 Sender"),
            sendInteraction);
        DesktopTransferResult recvResult = await serverTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(sendResult.Success, sendResult.Message);
        Assert.True(recvResult.Success, recvResult.Message);
        Assert.Equal(500, sendResult.VerifiedCount);
        Assert.Equal(500, recvResult.VerifiedCount);
        Assert.Equal(1, recvInteraction.HistoryBatchCalls);
        Assert.Equal(500, recvInteraction.TotalHistoryEntries);
        Assert.Equal(1, sendInteraction.HistoryBatchCalls);
        Assert.Equal(1, recvInteraction.VerifyingPhaseCount);
        Assert.Equal(1, recvInteraction.SavingPhaseCount);

        foreach ((string rel, byte[] content) in expected)
        {
            string committedPath = Path.Combine(dstDir, rel.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(committedPath), $"Missing committed file: {committedPath}");
            Assert.Equal(content, await File.ReadAllBytesAsync(committedPath));
        }
    }

    [Fact]
    public void StateStore_AppendVerifiedHistoryBatch_PersistsAtomicallyInOrder()
    {
        string statePath = Path.Combine(_root, "state.json");
        var store = new DesktopStateStore(statePath);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var batch = Enumerable.Range(0, 5)
            .Select(i => new DesktopHistoryEntry(DesktopTransferDirection.Receive, $"item-{i}.txt", i * 10, $"/tmp/item-{i}.txt", "Peer", now.AddSeconds(i)))
            .ToArray();

        store.AppendVerifiedHistoryBatch(batch);

        var reloaded = new DesktopStateStore(statePath).Load();
        Assert.Equal(5, reloaded.History.Count);
        Assert.Equal("item-4.txt", reloaded.History[0].ItemName);
        Assert.Equal("item-0.txt", reloaded.History[4].ItemName);
    }

    private sealed class RecordingPackInteraction : DesktopTransferInteractionBase
    {
        private readonly Lock _gate = new();
        public int HistoryBatchCalls { get; private set; }
        public int TotalHistoryEntries { get; private set; }
        public int VerifyingPhaseCount { get; private set; }
        public int SavingPhaseCount { get; private set; }

        public override Task<bool> ConfirmOfferAsync(DesktopOffer offer, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public override void OnPhase(DesktopTransferDirection direction, DesktopTransferPhase phase)
        {
            lock (_gate)
            {
                if (phase == DesktopTransferPhase.Verifying) VerifyingPhaseCount++;
                if (phase == DesktopTransferPhase.Saving) SavingPhaseCount++;
            }
        }

        public override void OnHistory(DesktopHistoryEntry entry)
        {
            lock (_gate)
            {
                TotalHistoryEntries++;
            }
        }

        public override void OnHistoryBatch(IReadOnlyList<DesktopHistoryEntry> entries)
        {
            lock (_gate)
            {
                HistoryBatchCalls++;
                TotalHistoryEntries += entries.Count;
            }
        }
    }
}
