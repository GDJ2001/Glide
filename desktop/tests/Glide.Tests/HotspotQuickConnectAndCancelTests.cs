using System.Diagnostics;
using Glide.Core.Pairing;
using Glide.Desktop.Network;
using Glide.Transport.Discovery;

namespace Glide.Tests;

public sealed class HotspotQuickConnectAndCancelTests
{
    [Fact]
    public void PhoneDirectPrefix_ValidatesFormatAndRejectsUnstructuredLegacySsids()
    {
        GlideBridgeCredentials phone = GlideHotspotBridgeCodec.CreatePhoneDirectSessionCredentials("OPPO Reno7 5G", "8K4P");
        Assert.Equal("DIRECT-GL-8K4P-OPPO-Reno7-5G", phone.Ssid);
        Assert.Equal("OPPO-Reno7-5G", phone.HostDisplayName);
        Assert.Equal("8K4P", phone.SessionNonce);
        Assert.Equal(GlideBridgeHostPlatform.Phone, phone.HostPlatform);
        Assert.Equal(HotspotInvitationCodec.SecurityWpa2, phone.Security);
        Assert.Equal(16, phone.Passphrase.Length);
        Assert.Equal(phone.Passphrase, GlideHotspotBridgeCodec.DeriveBridgePassphrase(phone.Ssid));

        Assert.True(GlideHotspotBridgeCodec.TryParseBridgeSsid(phone.Ssid, out GlideBridgeBeaconInfo parsed));
        Assert.Equal(GlideBridgeHostPlatform.Phone, parsed.HostPlatform);
        Assert.Equal("8K4P", parsed.SessionNonce);
        Assert.Equal("OPPO-Reno7-5G", parsed.HostDisplayName);

        GlideBridgeCredentials blank = GlideHotspotBridgeCodec.CreatePhoneDirectSessionCredentials("   ", "AB23");
        Assert.Equal("DIRECT-GL-AB23-Phone", blank.Ssid);
        Assert.Equal("Phone", blank.HostDisplayName);

        Assert.False(GlideHotspotBridgeCodec.TryParseBridgeSsid("DIRECT-GL-AB", out _));
        Assert.False(GlideHotspotBridgeCodec.TryParseBridgeSsid("DIRECT-GL-123456", out _));
        Assert.False(GlideHotspotBridgeCodec.TryParseBridgeSsid("DIRECT-GL-8K4P-", out _));
    }

    [Fact]
    public void Classifier_SeparatesGlideQuickConnectFromManualPhoneHotspotsAndRouters()
    {
        string phoneBridgeSsid = GlideHotspotBridgeCodec.CreatePhoneDirectSessionCredentials("Pixel-9", "5R2M").Ssid;
        string pcBridgeSsid = GlideHotspotBridgeCodec.CreateSessionCredentials("LAPTOP-HOST", "7K3M").Ssid;

        var raw = new[]
        {
            new DiscoveredHotspotNetwork("GDJ Network 5GHz", HotspotInvitationCodec.SecurityWpa3, 100, "5 GHz"),
            new DiscoveredHotspotNetwork("OPPO Reno7 5G", HotspotInvitationCodec.SecurityWpa2, 95, "5 GHz"),
            new DiscoveredHotspotNetwork("AndroidShare_9683", HotspotInvitationCodec.SecurityWpa3, 99, "2.4 GHz"),
            new DiscoveredHotspotNetwork(phoneBridgeSsid, HotspotInvitationCodec.SecurityWpa2, 70, "5 GHz"),
            new DiscoveredHotspotNetwork(pcBridgeSsid, HotspotInvitationCodec.SecurityWpa2, 75, "5 GHz")
        };

        IReadOnlyList<DiscoveredHotspotNetwork> ranked = DesktopHotspotDiscoveryClassifier.NormalizeAndRank(raw);

        DiscoveredHotspotNetwork phoneBridge = ranked.Single(n => n.Ssid == phoneBridgeSsid);
        Assert.Equal(DiscoveredHotspotKind.GlidePhoneBridge, phoneBridge.Kind);
        Assert.True(phoneBridge.IsDirectBridge);
        Assert.True(phoneBridge.IsQuickConnectEligible);
        Assert.False(phoneBridge.RequiresPassphrase);
        Assert.Equal("Glide Phone Hotspot · Quick Connect", phoneBridge.BadgeText);

        DiscoveredHotspotNetwork pcBridge = ranked.Single(n => n.Ssid == pcBridgeSsid);
        Assert.Equal(DiscoveredHotspotKind.GlideDirectBridge, pcBridge.Kind);
        Assert.True(pcBridge.IsQuickConnectEligible);
        Assert.False(pcBridge.RequiresPassphrase);

        DiscoveredHotspotNetwork androidManual = ranked.Single(n => n.Ssid == "AndroidShare_9683");
        Assert.Equal(DiscoveredHotspotKind.AndroidLocalHotspot, androidManual.Kind);
        Assert.False(androidManual.IsQuickConnectEligible);
        Assert.True(androidManual.RequiresPassphrase);

        DiscoveredHotspotNetwork oppoManual = ranked.Single(n => n.Ssid == "OPPO Reno7 5G");
        Assert.Equal(DiscoveredHotspotKind.LikelyPhoneHotspot, oppoManual.Kind);
        Assert.False(oppoManual.IsQuickConnectEligible);

        // Both Glide Quick Connect entries rank strictly ahead of manual phone hotspots and routers.
        Assert.True(ranked[0].IsQuickConnectEligible);
        Assert.True(ranked[1].IsQuickConnectEligible);
        Assert.False(ranked[2].IsQuickConnectEligible);
    }

    [Fact]
    public async Task DiscoveryService_CancelActiveOperation_AbortsSlowJoinImmediately()
    {
        var joinStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var joinCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new SlowHotspotBackend
        {
            OnJoin = async ct =>
            {
                joinStarted.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    return new DesktopHotspotJoinResult(true, "Should not finish");
                }
                catch (OperationCanceledException)
                {
                    joinCanceled.TrySetResult();
                    throw;
                }
            }
        };

        using var service = new DesktopHotspotDiscoveryService(
            fake,
            fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>());

        var target = new DiscoveredHotspotNetwork("AndroidShare_9683", HotspotInvitationCodec.SecurityWpa3, 100, "2.4 GHz");
        Task<bool> joinTask = service.JoinAndDiscoverAsync(target, "wrong-password");

        await joinStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(HotspotDiscoveryPhase.JoiningHotspot, service.Snapshot.Phase);

        var sw = Stopwatch.StartNew();
        service.CancelActiveOperation("Connection cancelled.");
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 200, $"Cancel took too long: {sw.ElapsedMilliseconds}ms");
        Assert.Equal(HotspotDiscoveryPhase.Idle, service.Snapshot.Phase);
        Assert.Equal("Connection cancelled.", service.Snapshot.StatusMessage);

        await joinCanceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        bool result = await joinTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(result);
    }

    [Fact]
    public async Task DirectBridgeService_DisconnectBridgeAsync_TransitionsToIdleBeforeSlowTeardownCompletes()
    {
        var releaseRestore = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restoreStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostCreds = GlideHotspotBridgeCodec.CreateSessionCredentials("LAPTOP-HOST", "7K3M");
        var fake = new SlowHotspotBackend
        {
            ActiveHost = new DesktopHotspotHostInfo(hostCreds.Ssid, hostCreds.Passphrase, HotspotInvitationCodec.SecurityWpa2, false, "192.168.137.1"),
            OnStopHost = async () =>
            {
                restoreStarted.TrySetResult();
                await releaseRestore.Task;
            }
        };

        using var service = new DesktopDirectBridgeService(
            fake,
            fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>());

        await service.StartHostingBridgeAsync("LAPTOP-HOST");
        Assert.True(service.Snapshot.IsHosting);

        Task disconnectTask = service.DisconnectBridgeAsync();
        await restoreStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // UI state MUST already be Idle even while OS teardown is still running.
        Assert.Equal(DirectBridgePhase.Idle, service.Snapshot.Phase);
        Assert.False(service.Snapshot.IsHosting);
        Assert.Null(service.Snapshot.ActiveBridgeSsid);

        releaseRestore.TrySetResult();
        await disconnectTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task DiscoveryService_ProgressiveScanner_EmitsCachedNetworksBeforeActiveSweepFinishes()
    {
        var cachedEmitted = new TaskCompletionSource<IReadOnlyList<DiscoveredHotspotNetwork>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowActiveFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string phoneBridgeSsid = GlideHotspotBridgeCodec.CreatePhoneDirectSessionCredentials("Pixel-9", "5R2M").Ssid;

        var fake = new SlowHotspotBackend
        {
            CachedResults = [new DiscoveredHotspotNetwork(phoneBridgeSsid, HotspotInvitationCodec.SecurityWpa2, 88, "5 GHz")],
            OnScan = async _ =>
            {
                await allowActiveFinish.Task;
                return
                [
                    new DiscoveredHotspotNetwork(phoneBridgeSsid, HotspotInvitationCodec.SecurityWpa2, 91, "5 GHz"),
                    new DiscoveredHotspotNetwork("OPPO Reno7 5G", HotspotInvitationCodec.SecurityWpa2, 70, "5 GHz")
                ];
            }
        };

        using var service = new DesktopHotspotDiscoveryService(
            fake,
            fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>());

        service.SnapshotChanged += snap =>
        {
            if (snap.Phase == HotspotDiscoveryPhase.ScanningNetworks && snap.Networks.Count > 0)
            {
                cachedEmitted.TrySetResult(snap.Networks);
            }
        };

        Task scanTask = service.ScanHotspotsAsync();
        IReadOnlyList<DiscoveredHotspotNetwork> cached = await cachedEmitted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Single(cached);
        Assert.Equal(phoneBridgeSsid, cached[0].Ssid);

        allowActiveFinish.TrySetResult();
        await scanTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(HotspotDiscoveryPhase.NetworksReady, service.Snapshot.Phase);
        Assert.Equal(2, service.Snapshot.Networks.Count);
    }

    [Fact]
    public async Task DiscoveryService_AdoptJoinedHotspotAsync_SetsConnectedStateAndMarksNetworkConnected()
    {
        string phoneBridgeSsid = GlideHotspotBridgeCodec.CreatePhoneDirectSessionCredentials("REDMI-Note-17-5G", "XK87").Ssid;
        var fake = new SlowHotspotBackend
        {
            CachedResults = [new DiscoveredHotspotNetwork(phoneBridgeSsid, HotspotInvitationCodec.SecurityWpa2, 95, "5 GHz")]
        };

        using var service = new DesktopHotspotDiscoveryService(
            fake,
            fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>());

        await service.AdoptJoinedHotspotAsync(
            phoneBridgeSsid,
            localIp: "192.168.49.226",
            gatewayIp: "192.168.49.1",
            statusMessage: "Joined DIRECT-GL.");

        Assert.True(service.Snapshot.Phase is HotspotDiscoveryPhase.DiscoveringPeers or HotspotDiscoveryPhase.NoPeersFound or HotspotDiscoveryPhase.PeerReady);
        Assert.Equal(phoneBridgeSsid, service.Snapshot.ConnectedSsid);
        Assert.Equal("192.168.49.226", service.Snapshot.ConnectedLocalIp);
        Assert.Equal("192.168.49.1", service.Snapshot.ConnectedGatewayIp);
    }

    [Fact]
    public async Task DiscoveryService_DetectAlreadyConnectedHotspotAsync_ProbesAndroid12PlusTenDotSubnetWithCustomSsid()
    {
        var fake = new SlowHotspotBackend();
        string? probedTarget = null;
        using var service = new DesktopHotspotDiscoveryService(
            fake,
            fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>(),
            probeUnicastPeerAsync: (_, target, _, _, _) =>
            {
                probedTarget = target.ToString();
                var phone = new DiscoveredPeer("REDMI Note 17 5G", target.ToString(), 42424, new string('a', 32), "phone", IsPairReady: true);
                return Task.FromResult<IReadOnlyList<DiscoveredPeer>>([phone]);
            });

        bool detected = await service.DetectAlreadyConnectedHotspotAsync(
            localIp: "10.124.192.136",
            gatewayIp: "10.124.192.213",
            connectedSsid: "17");

        Assert.True(detected);
        Assert.Equal("10.124.192.213", probedTarget);
        Assert.Equal(HotspotDiscoveryPhase.PeerReady, service.Snapshot.Phase);
        Assert.Equal("17", service.Snapshot.ConnectedSsid);
        Assert.Single(service.Snapshot.HotspotPeers);
    }

    [Fact]
    public void BuildPreferredEndpoints_AndClientClockSkewGrace_PreserveInvitationHash()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var inv = LanPairV2Invitation.CreateFresh(
            presence: new string('a', 32),
            name: "REDMI Note 17 5G",
            platform: "android",
            endpoints: [new LanEndpoint("192.168.0.105", 45777)],
            spkiSha256: new string('b', 64),
            ttlSeconds: 120,
            nowEpochSeconds: now - 200); // expired 80s ago, still inside 300s client clock-skew grace

        Assert.True(inv.IsExpired(now));
        Assert.False(inv.IsExpired(now - Glide.Transport.Pairing.Profile2PairingEngine.ClientClockSkewGraceSeconds));

        IReadOnlyList<LanEndpoint> ordered = Glide.Transport.Pairing.Profile2PairingEngine.BuildPreferredEndpoints(
            inv.Endpoints,
            "192.168.49.1");
        Assert.Equal(2, ordered.Count);
        Assert.Equal("192.168.49.1", ordered[0].Address);
        Assert.Equal(45777, ordered[0].Port);
        Assert.Equal("192.168.0.105", ordered[1].Address);
        // Original InvitationHash stays untouched.
        Assert.Equal(64, inv.InvitationHash.Length);
    }

    private sealed class SlowHotspotBackend : IDesktopHotspotService, IProgressiveHotspotScanner
    {
        public bool IsHosting => ActiveHost != null;
        public DesktopHotspotHostInfo? ActiveHost { get; set; }
        public IReadOnlyList<DiscoveredHotspotNetwork>? CachedResults { get; set; }
        public Func<CancellationToken, Task<DesktopHotspotJoinResult>>? OnJoin { get; set; }
        public Func<CancellationToken, Task<IReadOnlyList<DiscoveredHotspotNetwork>>>? OnScan { get; set; }
        public Func<Task>? OnStopHost { get; set; }

        public Task<DesktopHotspotHostInfo> StartHostAsync(CancellationToken ct = default) =>
            Task.FromResult(ActiveHost ?? new DesktopHotspotHostInfo("GLIDE-BR1-7K3M-HOST", "Pass12345678", HotspotInvitationCodec.SecurityWpa2, false, "192.168.137.1"));

        public Task<DesktopHotspotHostInfo> StartBridgeHostAsync(string ssid, string pass, HotspotBandPreference pref, CancellationToken ct = default)
        {
            ActiveHost = new DesktopHotspotHostInfo(ssid, pass, HotspotInvitationCodec.SecurityWpa2, false, "192.168.137.1", ActiveBand: "5 GHz");
            return Task.FromResult(ActiveHost);
        }

        public async Task StopHostAsync()
        {
            if (OnStopHost != null) await OnStopHost();
            ActiveHost = null;
        }

        public Task<DesktopHotspotJoinResult> JoinHotspotAsync(string ssid, string passphrase, string security, CancellationToken ct = default) =>
            OnJoin != null ? OnJoin(ct) : Task.FromResult(new DesktopHotspotJoinResult(false, "Not configured"));

        public Task<IReadOnlyList<DiscoveredHotspotNetwork>?> TryReadCachedNetworksAsync(CancellationToken ct = default) =>
            Task.FromResult(CachedResults);

        public Task<IReadOnlyList<DiscoveredHotspotNetwork>> ScanNetworksAsync(CancellationToken ct = default) =>
            OnScan != null ? OnScan(ct) : Task.FromResult<IReadOnlyList<DiscoveredHotspotNetwork>>(Array.Empty<DiscoveredHotspotNetwork>());

        public Task<string?> GetConnectedSsidAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
        public void Dispose() { }
    }
}
