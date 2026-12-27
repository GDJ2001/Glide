using System.Net;
using Glide.Core.Pairing;
using Glide.Desktop.Network;
using Glide.Transport.Discovery;

namespace Glide.Tests;

public sealed class DirectBridgeTests
{
    [Fact]
    public void CreateSessionCredentials_Enforces32ByteSsidAndValidDerivedPassphrase()
    {
        GlideBridgeCredentials creds = GlideHotspotBridgeCodec.CreateSessionCredentials(
            "My Ultra-Long Workstation Café_2026!! Name",
            nonceOverride: "7K3M");

        Assert.StartsWith("GLIDE-BR1-7K3M-", creds.Ssid, StringComparison.Ordinal);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(creds.Ssid) <= GlideHotspotBridgeCodec.MaxSsidBytes);
        Assert.Equal("7K3M", creds.SessionNonce);
        Assert.Equal("My-Ultra-Long-Wor", creds.HostDisplayName);
        Assert.Equal(GlideHotspotBridgeCodec.DerivedPassphraseLength, creds.Passphrase.Length);
        Assert.Equal(HotspotInvitationCodec.SecurityWpa2, creds.Security);
        Assert.True(creds.Passphrase.All(static c => c is >= ' ' and <= '~'));
        Assert.Equal(creds.Passphrase, GlideHotspotBridgeCodec.DeriveBridgePassphrase(creds.Ssid));

        GlideBridgeCredentials blankName = GlideHotspotBridgeCodec.CreateSessionCredentials("   !!!   ", "AB23");
        Assert.Equal("GLIDE-BR1-AB23-PC", blankName.Ssid);
        Assert.Equal("PC", blankName.HostDisplayName);
    }

    [Theory]
    [InlineData("GLIDE-BR1-7K3M-LAPTOP-0DL5ABDM", true, "LAPTOP-0DL5ABDM", "7K3M")]
    [InlineData("GLIDE-BR1-2345-A", true, "A", "2345")]
    [InlineData("GLIDE-1234", false, "", "")]
    [InlineData("LAPTOP-0DL5ABDM 7510", false, "", "")]
    [InlineData("GLIDE-BR1-7K3-TOO-SHORT-NONCE", false, "", "")]
    [InlineData("GLIDE-BR1-7K3M-", false, "", "")]
    [InlineData("GLIDE-BR1-7K3M-THIS-SLUG-IS-WAY-TOO-LONG", false, "", "")]
    [InlineData("GLIDE-BR1-7K3M-Bad\nChar", false, "", "")]
    [InlineData(null, false, "", "")]
    public void TryParseBridgeSsid_ValidatesStrictWireFormat(
        string? ssid,
        bool expectedOk,
        string expectedHost,
        string expectedNonce)
    {
        bool ok = GlideHotspotBridgeCodec.TryParseBridgeSsid(ssid, out GlideBridgeBeaconInfo info);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.Equal(expectedHost, info.HostDisplayName);
            Assert.Equal(expectedNonce, info.SessionNonce);
            Assert.Equal(ssid, info.Ssid);
        }
    }

    [Fact]
    public void DeriveBridgePassphrase_IsDeterministicAndDomainScopedPerSsid()
    {
        string ssidA = GlideHotspotBridgeCodec.CreateSessionCredentials("Laptop-A", "7K3M").Ssid;
        string ssidB = GlideHotspotBridgeCodec.CreateSessionCredentials("Laptop-A", "9P2Q").Ssid;
        string ssidC = GlideHotspotBridgeCodec.CreateSessionCredentials("Laptop-B", "7K3M").Ssid;

        string pskA1 = GlideHotspotBridgeCodec.DeriveBridgePassphrase(ssidA);
        string pskA2 = GlideHotspotBridgeCodec.DeriveBridgePassphrase(ssidA);
        string pskB = GlideHotspotBridgeCodec.DeriveBridgePassphrase(ssidB);
        string pskC = GlideHotspotBridgeCodec.DeriveBridgePassphrase(ssidC);

        Assert.Equal(pskA1, pskA2);
        Assert.NotEqual(pskA1, pskB);
        Assert.NotEqual(pskA1, pskC);
        Assert.Throws<ArgumentException>(() => GlideHotspotBridgeCodec.DeriveBridgePassphrase("LAPTOP-0DL5ABDM 7510"));
    }

    [Fact]
    public void Classifier_IdentifiesAndRanksDirectBridgeAboveLegacyAndRouterWifi()
    {
        string bridgeSsid = GlideHotspotBridgeCodec.CreateSessionCredentials("LAPTOP-HOST", "7K3M").Ssid;
        var networks = new[]
        {
            new DiscoveredHotspotNetwork("HomeWifi", "WPA2", 99),
            new DiscoveredHotspotNetwork("GLIDE-ABCD", "WPA2", 95),
            new DiscoveredHotspotNetwork(bridgeSsid, "WPA2", 75)
        };

        IReadOnlyList<DiscoveredHotspotNetwork> ranked = DesktopHotspotDiscoveryClassifier.NormalizeAndRank(networks);

        Assert.Equal(bridgeSsid, ranked[0].Ssid);
        Assert.Equal(DiscoveredHotspotKind.GlideDirectBridge, ranked[0].Kind);
        Assert.True(ranked[0].IsDirectBridge);
        Assert.False(ranked[0].RequiresPassphrase);
        Assert.Equal("LAPTOP-HOST", ranked[0].DisplayLabel);
        Assert.Equal("Hotspot Share · Auto-connect", ranked[0].BadgeText);
    }

    [Fact]
    public async Task DirectBridgeService_FindAndAutoBridge_SingleBridgeConnectsWithoutPassword()
    {
        GlideBridgeCredentials hostCreds = GlideHotspotBridgeCodec.CreateSessionCredentials("HOST-LAPTOP", "4M9R");
        var fake = new FakeDirectBridgeBackend
        {
            ScanResults =
            [
                new DiscoveredHotspotNetwork("Router-5G", HotspotInvitationCodec.SecurityWpa2, 99),
                new DiscoveredHotspotNetwork(hostCreds.Ssid, HotspotInvitationCodec.SecurityWpa2, 82, "5 GHz")
            ],
            JoinResult = new DesktopHotspotJoinResult(true, "Connected", "192.168.137.44")
        };

        var peer = new DiscoveredPeer("HOST-LAPTOP", "192.168.137.1", 42424, new string('a', 32), LanDiscoveryConstants.DeviceTypeDesktop, IsPairReady: true);
        var phases = new List<DirectBridgePhase>();

        using var service = new DesktopDirectBridgeService(
            fake,
            fake,
            (ip, _, _) =>
            {
                Assert.Equal(IPAddress.Parse("192.168.137.44"), ip);
                return Task.FromResult<IReadOnlyList<DiscoveredPeer>>([peer]);
            },
            () => Array.Empty<DiscoveredPeer>(),
            maxHandshakeAttempts: 2,
            probeTimeout: TimeSpan.FromMilliseconds(50));

        service.SnapshotChanged += s => phases.Add(s.Phase);

        bool bridged = await service.FindAndAutoBridgeAsync(autoConnectSingleBridge: true);

        Assert.True(bridged);
        Assert.Equal(hostCreds.Ssid, fake.LastJoinedSsid);
        Assert.Equal(hostCreds.Passphrase, fake.LastJoinedPassphrase);
        Assert.Equal(DirectBridgePhase.Bridged, service.Snapshot.Phase);
        Assert.Contains(DirectBridgePhase.ScanningBridges, phases);
        Assert.Contains(DirectBridgePhase.ConnectingBridge, phases);
        Assert.Contains(DirectBridgePhase.HandshakingPeer, phases);
        Assert.Single(service.Snapshot.BridgedPeers);
        Assert.Equal("HOST-LAPTOP", service.Snapshot.BridgedPeers[0].DeviceName);

        // Disconnect removes the ephemeral GLIDE-BR1-* profile and resets state.
        await service.DisconnectBridgeAsync();
        Assert.Equal(hostCreds.Ssid, fake.LastCleanedProfileSsid);
        Assert.Equal(DirectBridgePhase.Idle, service.Snapshot.Phase);
    }

    [Fact]
    public async Task DirectBridgeService_FindAndAutoBridge_MultipleBridgesShowsPickerThenConnects()
    {
        GlideBridgeCredentials bridge1 = GlideHotspotBridgeCodec.CreateSessionCredentials("LAPTOP-ALPHA", "3B5C");
        GlideBridgeCredentials bridge2 = GlideHotspotBridgeCodec.CreateSessionCredentials("LAPTOP-BETA", "8N4P");

        var fake = new FakeDirectBridgeBackend
        {
            ScanResults =
            [
                new DiscoveredHotspotNetwork(bridge1.Ssid, HotspotInvitationCodec.SecurityWpa2, 90),
                new DiscoveredHotspotNetwork(bridge2.Ssid, HotspotInvitationCodec.SecurityWpa2, 78)
            ],
            JoinResult = new DesktopHotspotJoinResult(true, "Connected", "192.168.137.88")
        };

        var peer2 = new DiscoveredPeer("LAPTOP-BETA", "192.168.137.1", 42424, new string('b', 32), LanDiscoveryConstants.DeviceTypeDesktop);
        using var service = new DesktopDirectBridgeService(
            fake,
            fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>([peer2]),
            () => Array.Empty<DiscoveredPeer>(),
            maxHandshakeAttempts: 2,
            probeTimeout: TimeSpan.FromMilliseconds(50));

        bool autoJoined = await service.FindAndAutoBridgeAsync(autoConnectSingleBridge: true);

        Assert.False(autoJoined);
        Assert.Equal(DirectBridgePhase.BridgesFound, service.Snapshot.Phase);
        Assert.Equal(2, service.Snapshot.Candidates.Count);
        Assert.Null(fake.LastJoinedSsid);

        bool connected = await service.ConnectToBridgeAsync(service.Snapshot.Candidates[1]);
        Assert.True(connected);
        Assert.Equal(bridge2.Ssid, fake.LastJoinedSsid);
        Assert.Equal(bridge2.Passphrase, fake.LastJoinedPassphrase);
        Assert.Equal(DirectBridgePhase.Bridged, service.Snapshot.Phase);
        Assert.Equal("LAPTOP-BETA", service.Snapshot.BridgedPeers[0].DeviceName);
    }

    [Fact]
    public async Task DirectBridgeService_StartHostingAndNotifySnapshot_TransitionsToBridgedOnPeerArrival()
    {
        var fake = new FakeDirectBridgeBackend();
        using var service = new DesktopDirectBridgeService(
            fake,
            fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>(),
            probeTimeout: TimeSpan.FromMilliseconds(40),
            hostWatchInterval: TimeSpan.FromSeconds(5));

        DesktopHotspotHostInfo? host = await service.StartHostingBridgeAsync("MY-WORKSTATION");
        Assert.NotNull(host);
        Assert.True(GlideHotspotBridgeCodec.TryParseBridgeSsid(host.Ssid, out GlideBridgeBeaconInfo info));
        Assert.Equal("MY-WORKSTATION", info.HostDisplayName);
        Assert.Equal(GlideHotspotBridgeCodec.DeriveBridgePassphrase(host.Ssid), host.Passphrase);
        Assert.Equal(DirectBridgePhase.HostingWaitingForPeer, service.Snapshot.Phase);

        // Off-subnet peer must not bridge.
        service.NotifyDiscoverySnapshot(new DiscoverySnapshot(
            1,
            [new DiscoveredPeer("RouterNeighbor", "192.168.1.55", 42424, new string('c', 32), LanDiscoveryConstants.DeviceTypeDesktop)],
            new LanDiscoveryDiagnostics(LanDiscoveryDiagnosticStatus.Healthy, ["192.168.137.1"]),
            DateTimeOffset.UtcNow));
        Assert.Equal(DirectBridgePhase.HostingWaitingForPeer, service.Snapshot.Phase);

        // On-subnet peer transitions host to Bridged.
        service.NotifyDiscoverySnapshot(new DiscoverySnapshot(
            2,
            [new DiscoveredPeer("JOINER-LAPTOP", "192.168.137.77", 42424, new string('d', 32), LanDiscoveryConstants.DeviceTypeDesktop, SupportsTrustedReconnect: true)],
            new LanDiscoveryDiagnostics(LanDiscoveryDiagnosticStatus.Healthy, ["192.168.137.1"]),
            DateTimeOffset.UtcNow));

        Assert.Equal(DirectBridgePhase.Bridged, service.Snapshot.Phase);
        Assert.Single(service.Snapshot.BridgedPeers);
        Assert.Equal("JOINER-LAPTOP", service.Snapshot.BridgedPeers[0].DeviceName);

        await service.DisconnectBridgeAsync();
        Assert.False(fake.IsHosting);
        Assert.Equal(DirectBridgePhase.Idle, service.Snapshot.Phase);
    }

    [Fact]
    public async Task DirectBridgeService_ClientWaitingForGlide_AutoPromotesViaBackgroundWatch()
    {
        GlideBridgeCredentials hostCreds = GlideHotspotBridgeCodec.CreateSessionCredentials("HOST-WAIT", "7P2K");
        var fake = new FakeDirectBridgeBackend
        {
            ScanResults =
            [
                new DiscoveredHotspotNetwork(
                    hostCreds.Ssid,
                    HotspotInvitationCodec.SecurityWpa2,
                    SignalPercent: 88,
                    Band: "5 GHz")
            ]
        };

        int probeCalls = 0;
        bool hostReady = false;
        using var service = new DesktopDirectBridgeService(
            fake,
            fake,
            probePeersAsync: (_, _, _) =>
            {
                probeCalls++;
                if (!hostReady) return Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>());
                return Task.FromResult<IReadOnlyList<DiscoveredPeer>>(
                [
                    new DiscoveredPeer("HOST-WAIT", "192.168.137.1", 42424, "presence-host", "windows", true)
                ]);
            },
            getCurrentPeers: () => Array.Empty<DiscoveredPeer>(),
            maxHandshakeAttempts: 1,
            probeTimeout: TimeSpan.FromMilliseconds(50),
            hostWatchInterval: TimeSpan.FromMilliseconds(80));

        bool joined = await service.FindAndAutoBridgeAsync(autoConnectSingleBridge: true);
        Assert.True(joined);
        Assert.Equal(DirectBridgePhase.BridgedWaitingForGlide, service.Snapshot.Phase);
        Assert.True(service.Snapshot.IsActive);

        hostReady = true;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
        while (DateTimeOffset.UtcNow < deadline && service.Snapshot.Phase != DirectBridgePhase.Bridged)
        {
            await Task.Delay(40);
        }

        Assert.Equal(DirectBridgePhase.Bridged, service.Snapshot.Phase);
        Assert.True(probeCalls >= 2);
        Assert.Single(service.Snapshot.BridgedPeers);
        Assert.Equal("HOST-WAIT", service.Snapshot.BridgedPeers[0].DeviceName);
    }

    private sealed class FakeDirectBridgeBackend : IDesktopHotspotService, IDesktopHotspotScanner
    {
        public bool IsHosting { get; private set; }
        public DesktopHotspotHostInfo? ActiveHost { get; private set; }
        public IReadOnlyList<DiscoveredHotspotNetwork> ScanResults { get; set; } = Array.Empty<DiscoveredHotspotNetwork>();
        public DesktopHotspotJoinResult JoinResult { get; set; } = new(true, "Connected", "192.168.137.10");

        public string? LastJoinedSsid { get; private set; }
        public string? LastJoinedPassphrase { get; private set; }
        public string? LastCleanedProfileSsid { get; private set; }

        public Task<DesktopHotspotHostInfo> StartHostAsync(CancellationToken cancellationToken = default)
        {
            GlideBridgeCredentials creds = GlideHotspotBridgeCodec.CreateSessionCredentials("FAKE-HOST", "5T7V");
            return StartBridgeHostAsync(creds.Ssid, creds.Passphrase, cancellationToken);
        }

        public Task<DesktopHotspotHostInfo> StartBridgeHostAsync(
            string preferredSsid,
            string preferredPassphrase,
            CancellationToken cancellationToken = default)
        {
            IsHosting = true;
            ActiveHost = new DesktopHotspotHostInfo(
                preferredSsid,
                preferredPassphrase,
                HotspotInvitationCodec.SecurityWpa2,
                IsExternalSystemHotspot: false,
                LocalIpAddress: "192.168.137.1");
            return Task.FromResult(ActiveHost);
        }

        public Task StopHostAsync()
        {
            IsHosting = false;
            ActiveHost = null;
            return Task.CompletedTask;
        }

        public Task<DesktopHotspotJoinResult> JoinHotspotAsync(
            string ssid,
            string passphrase,
            string security,
            CancellationToken cancellationToken = default)
        {
            LastJoinedSsid = ssid;
            LastJoinedPassphrase = passphrase;
            return Task.FromResult(JoinResult);
        }

        public Task CleanupEphemeralProfileAsync(string ssid, CancellationToken cancellationToken = default)
        {
            LastCleanedProfileSsid = ssid;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<DiscoveredHotspotNetwork>> ScanNetworksAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ScanResults);

        public Task<string?> GetConnectedSsidAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public void Dispose() { }
    }
}
