using System.Net;
using Glide.Core.Pairing;
using Glide.Desktop.Network;
using Glide.Transport.Discovery;

namespace Glide.Tests;

public sealed class DirectBridgeV2Tests
{
    [Fact]
    public async Task DirectBridgeStateMachine_PreflightBlocked_StopsBeforeHostingOrScanning()
    {
        var blocked = new DirectBridgeFailure(
            DirectBridgeFailureCode.HotspotDisabledByPolicy,
            "Mobile Hotspot blocked by policy",
            "Group policy disables hotspot hosting.",
            DirectBridgeFixAction.OpenMobileHotspotSettings,
            "TetheringCapability=DisabledByGroupPolicy");

        var fake = new FakeV2Backend
        {
            PreflightResult = new BridgePreflightReport(false, blocked, null, false, false, "Blocked")
        };

        using var service = new DesktopDirectBridgeService(
            fake, fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>());

        DesktopHotspotHostInfo? host = await service.StartHostingBridgeAsync("MY-PC");
        Assert.Null(host);
        Assert.Equal(DirectBridgePhase.Blocked, service.Snapshot.Phase);
        Assert.Equal(DirectBridgeFailureCode.HotspotDisabledByPolicy, service.Snapshot.Failure?.Code);
        Assert.Equal(DirectBridgeFixAction.OpenMobileHotspotSettings, service.Snapshot.Failure?.Fix);
        Assert.False(fake.IsHosting);
        Assert.NotNull(service.Snapshot.Steps);
        Assert.Equal(BridgeStepState.Failed, service.Snapshot.Steps![0].State);
    }

    [Fact]
    public async Task DirectBridgeStateMachine_ScanRetriesAndFindsLateBridgeOnThirdAttempt()
    {
        GlideBridgeCredentials bridge = GlideHotspotBridgeCodec.CreateSessionCredentials("LATE-HOST", "9Q4R");
        int scanCount = 0;
        var fake = new FakeV2Backend
        {
            ScanProvider = () =>
            {
                scanCount++;
                return scanCount < 3
                    ? Array.Empty<DiscoveredHotspotNetwork>()
                    : [new DiscoveredHotspotNetwork(bridge.Ssid, HotspotInvitationCodec.SecurityWpa2, 85, "5 GHz")];
            },
            JoinResult = new DesktopHotspotJoinResult(true, "Connected", "192.168.137.42", "iface-1", "192.168.137.1")
        };
        var hostPeer = new DiscoveredPeer("LATE-HOST", "192.168.137.1", 42424, new string('a', 32), LanDiscoveryConstants.DeviceTypeDesktop, IsPairReady: true, BridgeSessionTag: "9Q4R");

        using var service = new DesktopDirectBridgeService(
            fake, fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>(),
            probeUnicastPeerAsync: (_, gw, _, _, _) =>
            {
                Assert.Equal(IPAddress.Parse("192.168.137.1"), gw);
                return Task.FromResult<IReadOnlyList<DiscoveredPeer>>([hostPeer]);
            },
            maxScanAttempts: 3,
            scanRetryDelay: TimeSpan.FromMilliseconds(10),
            handshakeTimeout: TimeSpan.FromMilliseconds(100));

        bool bridged = await service.FindAndAutoBridgeAsync(autoConnectSingleBridge: true);
        Assert.True(bridged);
        Assert.Equal(3, scanCount);
        Assert.Equal(DirectBridgePhase.Bridged, service.Snapshot.Phase);
        Assert.Single(service.Snapshot.BridgedPeers);
    }

    [Fact]
    public async Task DirectBridgeStateMachine_FirewallSuspected_WhenGatewayReachableButNoGlideReply()
    {
        GlideBridgeCredentials bridge = GlideHotspotBridgeCodec.CreateSessionCredentials("FW-HOST", "4C7N");
        var fake = new FakeV2Backend
        {
            ScanProvider = () => [new DiscoveredHotspotNetwork(bridge.Ssid, HotspotInvitationCodec.SecurityWpa2, 88, "5 GHz")],
            JoinResult = new DesktopHotspotJoinResult(true, "Connected", "192.168.137.50", "iface-1", "192.168.137.1")
        };

        using var service = new DesktopDirectBridgeService(
            fake, fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>(),
            isNeighborReachable: ip => ip.Equals(IPAddress.Parse("192.168.137.1")),
            maxHandshakeAttempts: 1,
            probeTimeout: TimeSpan.FromMilliseconds(20),
            handshakeTimeout: TimeSpan.FromMilliseconds(40),
            hostWatchInterval: TimeSpan.FromSeconds(10));

        bool joined = await service.FindAndAutoBridgeAsync(autoConnectSingleBridge: true);
        Assert.True(joined);
        Assert.Equal(DirectBridgePhase.FirewallSuspected, service.Snapshot.Phase);
        Assert.Equal(DirectBridgeFailureCode.FirewallSuspectedRemote, service.Snapshot.Failure?.Code);

        // Local firewall blocked takes priority over remote diagnosis.
        fake.FirewallResult = new BridgeFirewallStatus(false, false, false, true, true, "netsh ...", "UDP 45848 blocked locally.");
        bool joinedLocal = await service.FindAndAutoBridgeAsync(autoConnectSingleBridge: true);
        Assert.True(joinedLocal);
        Assert.Equal(DirectBridgePhase.FirewallSuspected, service.Snapshot.Phase);
        Assert.Equal(DirectBridgeFailureCode.FirewallBlockedLocal, service.Snapshot.Failure?.Code);
        Assert.Equal(DirectBridgeFixAction.RepairFirewall, service.Snapshot.Failure?.Fix);
    }

    [Fact]
    public async Task DirectBridgeStateMachine_LinkDrop_RecoversOnSameSsid_AndFailsAfterWindow()
    {
        GlideBridgeCredentials bridge = GlideHotspotBridgeCodec.CreateSessionCredentials("DROP-HOST", "6H2W");
        string? reportedConnectedSsid = bridge.Ssid;
        int joinCalls = 0;
        bool allowRejoin = true;
        var fake = new FakeV2Backend
        {
            ScanProvider = () => [new DiscoveredHotspotNetwork(bridge.Ssid, HotspotInvitationCodec.SecurityWpa2, 90, "5 GHz")],
            ConnectedSsidProvider = () => reportedConnectedSsid,
            JoinHandler = (_, _, _) =>
            {
                joinCalls++;
                if (!allowRejoin && joinCalls > 1)
                {
                    return new DesktopHotspotJoinResult(false, "Network unavailable");
                }
                reportedConnectedSsid = bridge.Ssid;
                return new DesktopHotspotJoinResult(true, "Connected", "192.168.137.33", "iface-1", "192.168.137.1");
            }
        };
        var peer = new DiscoveredPeer("DROP-HOST", "192.168.137.1", 42424, new string('b', 32), LanDiscoveryConstants.DeviceTypeDesktop, BridgeSessionTag: "6H2W");

        using var service = new DesktopDirectBridgeService(
            fake, fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>([peer]),
            () => Array.Empty<DiscoveredPeer>(),
            maxHandshakeAttempts: 1,
            probeTimeout: TimeSpan.FromMilliseconds(20),
            handshakeTimeout: TimeSpan.FromMilliseconds(40),
            hostWatchInterval: TimeSpan.FromSeconds(10),
            recoveryWindow: TimeSpan.FromMilliseconds(250));

        Assert.True(await service.FindAndAutoBridgeAsync(autoConnectSingleBridge: true));
        Assert.Equal(DirectBridgePhase.Bridged, service.Snapshot.Phase);

        // First probe sees associated SSID (sets _sawAssociatedBridgeSsid).
        await service.ProbeBridgedPeersAsync();

        // Simulate link drop -> auto-recover back to Bridged.
        reportedConnectedSsid = null;
        fake.RaiseLinkChanged();
        await service.ProbeBridgedPeersAsync();

        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(3);
        while (DateTimeOffset.UtcNow < deadline && joinCalls < 2)
        {
            await Task.Delay(25);
        }
        Assert.True(joinCalls >= 2);
        while (DateTimeOffset.UtcNow < deadline && service.Snapshot.Phase != DirectBridgePhase.Bridged)
        {
            await Task.Delay(25);
        }
        Assert.Equal(DirectBridgePhase.Bridged, service.Snapshot.Phase);

        // Simulate permanent drop -> Failed after recovery window.
        allowRejoin = false;
        reportedConnectedSsid = null;
        fake.RaiseLinkChanged();
        await service.ProbeBridgedPeersAsync();

        deadline = DateTimeOffset.UtcNow.AddSeconds(3);
        while (DateTimeOffset.UtcNow < deadline && service.Snapshot.Phase != DirectBridgePhase.Failed)
        {
            await Task.Delay(25);
        }
        Assert.Equal(DirectBridgePhase.Failed, service.Snapshot.Phase);
        Assert.Equal(DirectBridgeFailureCode.LinkLost, service.Snapshot.Failure?.Code);
    }

    [Fact]
    public async Task DirectBridgeRehost_ReusesNonce_AndDefersWhileTransferBusy()
    {
        bool transferBusy = false;
        var fake = new FakeV2Backend();
        using var service = new DesktopDirectBridgeService(
            fake, fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>(),
            isTransferBusy: () => transferBusy,
            hostWatchInterval: TimeSpan.FromSeconds(10));

        DesktopHotspotHostInfo? initial = await service.StartHostingBridgeAsync("MY-HOST", HotspotBandPreference.SmartAuto5GhzPriority);
        Assert.NotNull(initial);
        string originalSsid = initial.Ssid;
        string originalPsk = initial.Passphrase;

        // While transfer is busy, band change must be deferred without stopping/restarting host.
        transferBusy = true;
        int startCallsBefore = fake.StartHostCalls;
        DesktopHotspotHostInfo? deferred = await service.StartHostingBridgeAsync("MY-HOST", HotspotBandPreference.TwoPointFourGhzLongRange);
        Assert.Equal(startCallsBefore, fake.StartHostCalls);
        Assert.Equal(originalSsid, deferred?.Ssid);

        // Once transfer completes, next watch tick applies the deferred band change using the SAME SSID & PSK.
        transferBusy = false;
        await service.ProbeBridgedPeersAsync();
        Assert.Equal(startCallsBefore + 1, fake.StartHostCalls);
        Assert.Equal(originalSsid, fake.ActiveHost?.Ssid);
        Assert.Equal(originalPsk, fake.ActiveHost?.Passphrase);
        Assert.Equal(HotspotBandPreference.TwoPointFourGhzLongRange, fake.LastHostBandPreference);
    }

    [Fact]
    public async Task DirectBridgeRestoreNetwork_CapturesPreviousWifiAndRestoresOnDisconnect()
    {
        GlideBridgeCredentials bridge = GlideHotspotBridgeCodec.CreateSessionCredentials("RESTORE-HOST", "5K8M");
        var previous = new PreviousNetworkSnapshot("GDJ Network 5GHz", "GDJ Network 5GHz", "iface-wifi");
        var fake = new FakeV2Backend
        {
            PreviousNetwork = previous,
            ScanProvider = () => [new DiscoveredHotspotNetwork(bridge.Ssid, HotspotInvitationCodec.SecurityWpa2, 92, "5 GHz")],
            JoinResult = new DesktopHotspotJoinResult(true, "Connected", "192.168.137.77", "iface-wifi", "192.168.137.1")
        };

        using var service = new DesktopDirectBridgeService(
            fake, fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>(),
            maxHandshakeAttempts: 1,
            probeTimeout: TimeSpan.FromMilliseconds(20),
            handshakeTimeout: TimeSpan.FromMilliseconds(40),
            hostWatchInterval: TimeSpan.FromSeconds(10));

        Assert.True(await service.FindAndAutoBridgeAsync(autoConnectSingleBridge: true));
        await service.DisconnectBridgeAsync();

        Assert.Equal(bridge.Ssid, fake.LastCleanedProfileSsid);
        Assert.Equal(previous, fake.LastRestoredNetwork);
        Assert.Equal("Reconnected to GDJ Network 5GHz", service.Snapshot.RestoredNetworkMessage);
        Assert.Contains("Reconnected to GDJ Network 5GHz", service.Snapshot.StatusMessage);
    }

    [Fact]
    public void PresenceBeaconSessionTag_RoundTrips_AndFiltersMismatchedTags()
    {
        string presence = new('f', 32);
        byte[] encoded = LanSubnetPresenceBeacon.EncodeResponse(
            tcpPort: 42424,
            deviceName: "BridgeHost",
            presenceId: presence,
            pairReady: true,
            trustedReconnectSupported: true,
            bridgeSessionTag: "7K3M");

        bool ok = LanSubnetPresenceBeacon.TryDecodeResponse(encoded, IPAddress.Parse("192.168.137.1"), out DiscoveredPeer? decoded);
        Assert.True(ok);
        Assert.NotNull(decoded);
        Assert.Equal("7K3M", decoded!.BridgeSessionTag);

        // Legacy peer without br= remains accepted under same /24.
        byte[] legacyBytes = LanSubnetPresenceBeacon.EncodeResponse(42424, "LegacyHost", presence, pairReady: true);
        Assert.True(LanSubnetPresenceBeacon.TryDecodeResponse(legacyBytes, IPAddress.Parse("192.168.137.1"), out DiscoveredPeer? legacyPeer));
        Assert.Null(legacyPeer!.BridgeSessionTag);

        Assert.True(HotspotSubnetMatcher.MatchesHotspotPeer(decoded, "192.168.137.55", "7K3M"));
        Assert.False(HotspotSubnetMatcher.MatchesHotspotPeer(decoded, "192.168.137.55", "9Z9Z"));
        Assert.True(HotspotSubnetMatcher.MatchesHotspotPeer(legacyPeer, "192.168.137.55", "7K3M"));
        Assert.Equal("7K3M", GlideHotspotBridgeCodec.TryGetSessionTag("GLIDE-BR1-7K3M-MY-PC"));
        Assert.Null(GlideHotspotBridgeCodec.TryGetSessionTag("HomeWiFi"));
    }

    [Fact]
    public void BridgeDiagnostics_AlwaysRedactsPassphrasesAndSecrets()
    {
        var buffer = new BridgeDiagnosticsBuffer(capacity: 5);
        for (int i = 0; i < 6; i++)
        {
            buffer.Record(DateTimeOffset.UtcNow, "test", $"code_{i}", $"passphrase=SuperSecretValue{i} raw=MyPskSecret99");
        }

        Assert.Equal(5, buffer.Count);
        string exported = buffer.ExportRedacted(["MyPskSecret99"]);
        Assert.DoesNotContain("SuperSecretValue", exported, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("MyPskSecret99", exported, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", exported, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DirectBridgeHost_SurfacesFirewallWarning_AndClearsAfterRepair()
    {
        var fake = new FakeV2Backend
        {
            PreflightResult = new BridgePreflightReport(
                IsReady: true,
                BlockingFailure: null,
                FirewallStatus: new BridgeFirewallStatus(
                    IsReady: false,
                    IsPublicProfileCovered: false,
                    IsBeaconPortCovered: true,
                    IsTransferPortCovered: true,
                    CanRepairInApp: true,
                    RepairCommandHint: "netsh ...",
                    Detail: "Missing UDP 67 (bridge DHCP).",
                    IsDhcpPortCovered: false),
                Supports5Ghz: true,
                Supports6Ghz: false,
                Summary: "Missing UDP 67"),
            FirewallResult = new BridgeFirewallStatus(
                IsReady: false,
                IsPublicProfileCovered: false,
                IsBeaconPortCovered: true,
                IsTransferPortCovered: true,
                CanRepairInApp: true,
                RepairCommandHint: "netsh ...",
                Detail: "Missing UDP 67 (bridge DHCP).",
                IsDhcpPortCovered: false)
        };

        using var service = new DesktopDirectBridgeService(
            fake, fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>(),
            hostWatchInterval: TimeSpan.FromSeconds(10));

        DesktopHotspotHostInfo? info = await service.StartHostingBridgeAsync("MY-HOST");
        Assert.NotNull(info);
        Assert.Equal(DirectBridgePhase.HostingWaitingForPeer, service.Snapshot.Phase);
        Assert.Equal(DirectBridgeFailureCode.FirewallBlockedLocal, service.Snapshot.Failure?.Code);
        Assert.Equal(DirectBridgeFixAction.RepairFirewall, service.Snapshot.Failure?.Fix);
        Assert.Equal(BridgeStepState.Warning, service.Snapshot.Steps![0].State);

        // Still blocked -> warning stays visible.
        await service.ProbeBridgedPeersAsync();
        Assert.Equal(DirectBridgeFailureCode.FirewallBlockedLocal, service.Snapshot.Failure?.Code);

        // Repaired -> warning clears cleanly.
        fake.FirewallResult = new BridgeFirewallStatus(true, true, true, true, false, null, "Ready", true);
        await service.ProbeBridgedPeersAsync();
        Assert.Null(service.Snapshot.Failure);
        Assert.Equal(BridgeStepState.Completed, service.Snapshot.Steps![0].State);
    }

    [Fact]
    public async Task DirectBridgeCandidates_ClearedOnBridged_AndRestoredOnJoinFailure()
    {
        GlideBridgeCredentials bridge1 = GlideHotspotBridgeCodec.CreateSessionCredentials("LAPTOP-ONE", "2B4D");
        GlideBridgeCredentials bridge2 = GlideHotspotBridgeCodec.CreateSessionCredentials("LAPTOP-TWO", "6F8H");
        bool shouldFailJoin = true;
        var hostPeer = new DiscoveredPeer("LAPTOP-TWO", "192.168.137.1", 42424, new string('e', 32), LanDiscoveryConstants.DeviceTypeDesktop, BridgeSessionTag: "6F8H");

        var fake = new FakeV2Backend
        {
            ScanProvider = () =>
            [
                new DiscoveredHotspotNetwork(bridge1.Ssid, HotspotInvitationCodec.SecurityWpa2, 90, "5 GHz"),
                new DiscoveredHotspotNetwork(bridge2.Ssid, HotspotInvitationCodec.SecurityWpa2, 84, "5 GHz")
            ],
            JoinHandler = (_, _, _) => shouldFailJoin
                ? new DesktopHotspotJoinResult(false, "Association timed out")
                : new DesktopHotspotJoinResult(true, "Connected", "192.168.137.42", "iface-1", "192.168.137.1")
        };

        using var service = new DesktopDirectBridgeService(
            fake, fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>([hostPeer]),
            () => Array.Empty<DiscoveredPeer>(),
            maxHandshakeAttempts: 1,
            probeTimeout: TimeSpan.FromMilliseconds(20),
            handshakeTimeout: TimeSpan.FromMilliseconds(40),
            hostWatchInterval: TimeSpan.FromSeconds(10));

        Assert.False(await service.FindAndAutoBridgeAsync(autoConnectSingleBridge: true));
        Assert.Equal(DirectBridgePhase.BridgesFound, service.Snapshot.Phase);
        Assert.Equal(2, service.Snapshot.Candidates.Count);

        // Failed join restores candidates so user can try the other bridge.
        DirectBridgeCandidate second = service.Snapshot.Candidates[1];
        Assert.False(await service.ConnectToBridgeAsync(second));
        Assert.Equal(DirectBridgePhase.Error, service.Snapshot.Phase);
        Assert.Equal(2, service.Snapshot.Candidates.Count);

        // Successful bridge clears stale candidates so no duplicate [Bridge] + [Send] rows appear.
        shouldFailJoin = false;
        Assert.True(await service.ConnectToBridgeAsync(second));
        Assert.Equal(DirectBridgePhase.Bridged, service.Snapshot.Phase);
        Assert.Empty(service.Snapshot.Candidates);
        Assert.Single(service.Snapshot.BridgedPeers);
    }

    private sealed class FakeV2Backend : IDesktopHotspotService, IDesktopHotspotScanner, IBridgeNetworkEvents
    {
        public event Action? NetworkLinkChanged;

        public bool IsHosting { get; private set; }
        public DesktopHotspotHostInfo? ActiveHost { get; private set; }
        public int StartHostCalls { get; private set; }
        public HotspotBandPreference LastHostBandPreference { get; private set; }
        public BridgePreflightReport PreflightResult { get; set; } = new(true, null, null, true, false, "Ready");
        public BridgeFirewallStatus FirewallResult { get; set; } = new(true, true, true, true, false, null, "Ready");
        public PreviousNetworkSnapshot? PreviousNetwork { get; set; }
        public PreviousNetworkSnapshot? LastRestoredNetwork { get; private set; }
        public string? LastCleanedProfileSsid { get; private set; }
        public Func<IReadOnlyList<DiscoveredHotspotNetwork>> ScanProvider { get; set; } = static () => Array.Empty<DiscoveredHotspotNetwork>();
        public Func<string?> ConnectedSsidProvider { get; set; } = static () => null;
        public DesktopHotspotJoinResult JoinResult { get; set; } = new(true, "Connected", "192.168.137.10", "iface", "192.168.137.1");
        public Func<string, string, string, DesktopHotspotJoinResult>? JoinHandler { get; set; }

        public void RaiseLinkChanged() => NetworkLinkChanged?.Invoke();

        public Task<BridgePreflightReport> CheckPreflightAsync(bool forHosting, CancellationToken cancellationToken = default) =>
            Task.FromResult(PreflightResult);

        public Task<BridgeFirewallStatus> CheckFirewallReadinessAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(FirewallResult);

        public Task<PreviousNetworkSnapshot?> CapturePreviousNetworkAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(PreviousNetwork);

        public Task<(bool Succeeded, string Message)> RestorePreviousNetworkAsync(PreviousNetworkSnapshot previous, CancellationToken cancellationToken = default)
        {
            LastRestoredNetwork = previous;
            return Task.FromResult((true, $"Reconnected to {previous.Ssid ?? previous.ProfileOrUuid}"));
        }

        public Task<DesktopHotspotHostInfo> StartHostAsync(CancellationToken cancellationToken = default)
        {
            GlideBridgeCredentials creds = GlideHotspotBridgeCodec.CreateSessionCredentials("FAKE", "2B3C");
            return StartBridgeHostAsync(creds.Ssid, creds.Passphrase, HotspotBandPreference.SmartAuto5GhzPriority, cancellationToken);
        }

        public Task<DesktopHotspotHostInfo> StartBridgeHostAsync(string preferredSsid, string preferredPassphrase, HotspotBandPreference bandPreference, CancellationToken cancellationToken = default)
        {
            StartHostCalls++;
            LastHostBandPreference = bandPreference;
            IsHosting = true;
            ActiveHost = new DesktopHotspotHostInfo(preferredSsid, preferredPassphrase, HotspotInvitationCodec.SecurityWpa2, false, "192.168.137.1", bandPreference == HotspotBandPreference.TwoPointFourGhzLongRange ? "2.4 GHz" : "5 GHz");
            return Task.FromResult(ActiveHost);
        }

        public Task StopHostAsync()
        {
            IsHosting = false;
            ActiveHost = null;
            return Task.CompletedTask;
        }

        public Task<DesktopHotspotJoinResult> JoinHotspotAsync(string ssid, string passphrase, string security, CancellationToken cancellationToken = default) =>
            Task.FromResult(JoinHandler != null ? JoinHandler(ssid, passphrase, security) : JoinResult);

        public Task CleanupEphemeralProfileAsync(string ssid, CancellationToken cancellationToken = default)
        {
            LastCleanedProfileSsid = ssid;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<DiscoveredHotspotNetwork>> ScanNetworksAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ScanProvider());

        public Task<string?> GetConnectedSsidAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ConnectedSsidProvider());

        public void Dispose() { }
    }
}
