using System.Net;
using Glide.Core.Pairing;
using Glide.Desktop.Network;
using Glide.Transport.Discovery;

namespace Glide.Tests;

public sealed class HotspotDiscoveryTests
{
    [Theory]
    [InlineData("GLIDE-1234", DiscoveredHotspotKind.GlideDesktop)]
    [InlineData("glide-abcd", DiscoveredHotspotKind.GlideDesktop)]
    [InlineData("DIRECT-GL-AB", DiscoveredHotspotKind.GlideWifiDirect)]
    [InlineData("DIRECT-xx-GLIDE", DiscoveredHotspotKind.GlideWifiDirect)]
    [InlineData("AndroidShare_123", DiscoveredHotspotKind.AndroidLocalHotspot)]
    [InlineData("CoffeeShop-WiFi", DiscoveredHotspotKind.OtherWifi)]
    [InlineData("", DiscoveredHotspotKind.OtherWifi)]
    [InlineData(null, DiscoveredHotspotKind.OtherWifi)]
    public void ClassifySsid_IdentifiesHotspotKinds(string? ssid, DiscoveredHotspotKind expected)
    {
        Assert.Equal(expected, DesktopHotspotDiscoveryClassifier.ClassifySsid(ssid));
    }

    [Theory]
    [InlineData("open", HotspotInvitationCodec.SecurityOpen)]
    [InlineData("Open", HotspotInvitationCodec.SecurityOpen)]
    [InlineData("none", HotspotInvitationCodec.SecurityOpen)]
    [InlineData("--", HotspotInvitationCodec.SecurityOpen)]
    [InlineData("", HotspotInvitationCodec.SecurityOpen)]
    [InlineData(null, HotspotInvitationCodec.SecurityOpen)]
    [InlineData("WPA3-Personal", HotspotInvitationCodec.SecurityWpa3)]
    [InlineData("SAE", HotspotInvitationCodec.SecurityWpa3)]
    [InlineData("WPA2-Personal", HotspotInvitationCodec.SecurityWpa2)]
    [InlineData("WPA2-PSK", HotspotInvitationCodec.SecurityWpa2)]
    public void NormalizeSecurity_MapsRawSecurityStrings(string? raw, string expected)
    {
        Assert.Equal(expected, DesktopHotspotDiscoveryClassifier.NormalizeSecurity(raw));
    }

    [Fact]
    public void NormalizeAndRank_FiltersDeduplicatesAndOrdersDeterministically()
    {
        string tooLongSsid = new('A', 33);
        var raw = new[]
        {
            new DiscoveredHotspotNetwork("OwnHost", "WPA2", 99),
            new DiscoveredHotspotNetwork("", "WPA2", 80),
            new DiscoveredHotspotNetwork("Bad\nCtrl", "WPA2", 80),
            new DiscoveredHotspotNetwork(tooLongSsid, "WPA2", 80),
            new DiscoveredHotspotNetwork("GLIDE-B", "Open", 40, "2.4 GHz", IsConnected: false, HasSavedProfile: false),
            new DiscoveredHotspotNetwork("GLIDE-B", "WPA3-Personal", 82, "5 GHz", IsConnected: false, HasSavedProfile: true),
            new DiscoveredHotspotNetwork("GLIDE-B", "WPA2-Personal", 75, "6 GHz", IsConnected: false, HasSavedProfile: false),
            new DiscoveredHotspotNetwork("SavedOffice", "WPA2", 95, "5 GHz"),
            new DiscoveredHotspotNetwork("HomeWifi", "WPA2", 65, "2.4 GHz"),
            new DiscoveredHotspotNetwork("GLIDE-A", "WPA2", 60, "5 GHz", IsConnected: true)
        };

        var saved = new HashSet<string>(StringComparer.Ordinal) { "SavedOffice" };
        IReadOnlyList<DiscoveredHotspotNetwork> ranked = DesktopHotspotDiscoveryClassifier.NormalizeAndRank(
            raw,
            ownHostedSsid: "OwnHost",
            connectedSsid: "GLIDE-A",
            savedProfiles: saved);

        Assert.Equal(["GLIDE-A", "GLIDE-B", "SavedOffice", "HomeWifi"], ranked.Select(n => n.Ssid).ToArray());

        DiscoveredHotspotNetwork glideB = ranked[1];
        Assert.Equal(HotspotInvitationCodec.SecurityWpa3, glideB.Security);
        // HotspotBandScorer selects the 6 GHz BSSID (75%) over the 5 GHz BSSID (82%) by effective goodput score.
        Assert.Equal(75, glideB.SignalPercent);
        Assert.Equal("6 GHz", glideB.Band);
        Assert.True(glideB.HasSavedProfile);
        Assert.Equal(DiscoveredHotspotKind.GlideDesktop, glideB.Kind);
    }

    [Fact]
    public void ParseNetshNetworksOutput_ParsesMultipleSsidsAndBssids()
    {
        const string sample = """
            Interface name : Wi-Fi
            There are 3 networks currently visible.

            SSID 1 : GLIDE-HOST:1
                Network type            : Infrastructure
                Authentication          : WPA3-Personal
                Encryption              : CCMP
                BSSID 1                 : aa:bb:cc:dd:ee:01
                     Signal             : 55%
                     Radio type         : 802.11n
                     Band               : 2.4 GHz
                BSSID 2                 : aa:bb:cc:dd:ee:02
                     Signal             : 88%
                     Radio type         : 802.11ax
                     Band               : 5 GHz

            SSID 2 : Open Cafe: Guest
                Network type            : Infrastructure
                Authentication          : Open
                Encryption              : None
                BSSID 1                 : 11:22:33:44:55:66
                     Signal             : 72%
                     Band               : 2.4 GHz

            SSID 3 : CorpWiFi
                Network type            : Infrastructure
                Authentication          : WPA2-Personal
                Encryption              : CCMP
            """;

        IReadOnlyList<DiscoveredHotspotNetwork> parsed = HotspotScanParsers.ParseNetshNetworksOutput(sample);

        Assert.Equal(4, parsed.Count);
        Assert.Equal("GLIDE-HOST:1", parsed[0].Ssid);
        Assert.Equal(HotspotInvitationCodec.SecurityWpa3, parsed[0].Security);
        Assert.Equal(55, parsed[0].SignalPercent);
        Assert.Equal("2.4 GHz", parsed[0].Band);
        Assert.Equal(DiscoveredHotspotKind.GlideDesktop, parsed[0].Kind);

        Assert.Equal("GLIDE-HOST:1", parsed[1].Ssid);
        Assert.Equal(88, parsed[1].SignalPercent);
        Assert.Equal("5 GHz", parsed[1].Band);

        Assert.Equal("Open Cafe: Guest", parsed[2].Ssid);
        Assert.Equal(HotspotInvitationCodec.SecurityOpen, parsed[2].Security);
        Assert.Equal(72, parsed[2].SignalPercent);

        Assert.Equal("CorpWiFi", parsed[3].Ssid);
        Assert.Equal(HotspotInvitationCodec.SecurityWpa2, parsed[3].Security);
        Assert.Equal(0, parsed[3].SignalPercent);
    }

    [Fact]
    public void ParseConnectedSsidFromInterfaces_HandlesMultipleInterfacesAndIgnoresBssid()
    {
        const string connectedSample = """
            There are 2 interfaces on the system:

                Name                   : Wi-Fi 2
                Description            : USB Adapter
                State                  : disconnected
                SSID                   : OldNetwork

                Name                   : Wi-Fi
                Description            : Intel Wi-Fi
                State                  : connected
                BSSID                  : 12:34:56:78:9a:bc
                SSID                   : GLIDE-LAPTOP:99
                BSSID                  : 12:34:56:78:9a:bd
            """;

        Assert.Equal("GLIDE-LAPTOP:99", HotspotScanParsers.ParseConnectedSsidFromInterfaces(connectedSample));

        const string disconnectedSample = """
            There are 1 interfaces on the system:

                Name                   : Wi-Fi
                State                  : disconnected
                SSID                   : GLIDE-LAPTOP:99
            """;

        Assert.Null(HotspotScanParsers.ParseConnectedSsidFromInterfaces(disconnectedSample));
    }

    [Fact]
    public void ParseSavedProfileNames_ExtractsAllAndCurrentUserProfiles()
    {
        const string sample = """
            Profiles on interface Wi-Fi:

            Group policy profiles (read only)
            ---------------------------------
                <None>

            User profiles
            -------------
                All User Profile     : Home:Wi-Fi
                Current User Profile : GLIDE-HOST
            """;

        HashSet<string> profiles = HotspotScanParsers.ParseSavedProfileNames(sample);

        Assert.Contains("Home:Wi-Fi", profiles);
        Assert.Contains("GLIDE-HOST", profiles);
        Assert.Equal(2, profiles.Count);
    }

    [Fact]
    public void ParseNmcliWifiListOutput_HandlesEscapesFrequenciesAndOpenSecurity()
    {
        const string sample = """
            *:GLIDE-A\:B\\C:84:WPA2 WPA3:5180 MHz
             :AndroidShare_42:70:WPA2:2437 MHz
             :SixGigNet:65:WPA3:6115 MHz
             :OpenGuest:50:--:2412 MHz
            """;

        IReadOnlyList<DiscoveredHotspotNetwork> parsed = HotspotScanParsers.ParseNmcliWifiListOutput(sample);

        Assert.Equal(4, parsed.Count);

        Assert.True(parsed[0].IsConnected);
        Assert.Equal(@"GLIDE-A:B\C", parsed[0].Ssid);
        Assert.Equal(84, parsed[0].SignalPercent);
        Assert.Equal(HotspotInvitationCodec.SecurityWpa3, parsed[0].Security);
        Assert.Equal("5 GHz", parsed[0].Band);
        Assert.Equal(DiscoveredHotspotKind.GlideDesktop, parsed[0].Kind);

        Assert.False(parsed[1].IsConnected);
        Assert.Equal("2.4 GHz", parsed[1].Band);
        Assert.Equal(DiscoveredHotspotKind.AndroidLocalHotspot, parsed[1].Kind);

        Assert.Equal("6 GHz", parsed[2].Band);
        Assert.Equal(HotspotInvitationCodec.SecurityOpen, parsed[3].Security);
    }

    [Fact]
    public void ParseNmcliSavedWifiProfiles_AndActiveSsid_FilterProperly()
    {
        const string profilesOutput = """
            Wired connection 1:802-3-ethernet
            lo:loopback
            My\:Hotspot:802-11-wireless
            GLIDE-1234:802-11-wireless
            """;

        HashSet<string> profiles = HotspotScanParsers.ParseNmcliSavedWifiProfiles(profilesOutput);
        Assert.Equal(2, profiles.Count);
        Assert.Contains("My:Hotspot", profiles);
        Assert.Contains("GLIDE-1234", profiles);

        const string activeOutput = """
            no:OtherNet
            yes:GLIDE\:Peer
            """;
        Assert.Equal("GLIDE:Peer", HotspotScanParsers.ParseNmcliActiveWifiSsid(activeOutput));
        Assert.Null(HotspotScanParsers.ParseNmcliActiveWifiSsid("no:OtherNet\n"));
    }

    [Theory]
    [InlineData("192.168.137.1", "192.168.137.42", true)]
    [InlineData("192.168.137.1", "192.168.1.42", false)]
    [InlineData("127.0.0.1", "127.0.0.1", true)]
    [InlineData("169.254.1.1", "169.254.1.2", false)]
    [InlineData("224.0.0.251", "224.0.0.1", false)]
    [InlineData("0.0.0.0", "0.0.0.5", false)]
    [InlineData("not-an-ip", "192.168.137.2", false)]
    [InlineData("fe80::1", "fe80::2", false)]
    public void IsSameSlash24_ValidatesSubnets(string a, string b, bool expected)
    {
        Assert.Equal(expected, HotspotSubnetMatcher.IsSameSlash24(a, b));
    }

    [Theory]
    [InlineData("192.168.137.1", true)]
    [InlineData("192.168.49.1", true)]
    [InlineData("10.42.0.1", true)]
    [InlineData("192.168.1.10", false)]
    [InlineData("169.254.1.1", false)]
    public void IsKnownHotspotSubnet_MatchesStandardHotspotPrefixes(string ip, bool expected)
    {
        Assert.Equal(expected, HotspotSubnetMatcher.IsKnownHotspotSubnet(ip));
    }

    [Fact]
    public void MatchesHotspotPeer_UsesLocalIpOrKnownHotspotSubnetFallback()
    {
        var sameSubnetPeer = new DiscoveredPeer("Laptop-B", "192.168.173.50", 42424, new string('a', 32));
        var otherSubnetPeer = new DiscoveredPeer("Router-C", "192.168.1.99", 42424, new string('b', 32));
        var standardHotspotPeer = new DiscoveredPeer("Laptop-D", "192.168.137.1", 42424, new string('c', 32));

        Assert.True(HotspotSubnetMatcher.MatchesHotspotPeer(sameSubnetPeer, "192.168.173.1"));
        Assert.False(HotspotSubnetMatcher.MatchesHotspotPeer(otherSubnetPeer, "192.168.173.1"));
        Assert.True(HotspotSubnetMatcher.MatchesHotspotPeer(standardHotspotPeer, null));
        Assert.False(HotspotSubnetMatcher.MatchesHotspotPeer(otherSubnetPeer, null));
    }

    [Fact]
    public async Task DiscoveryService_ScanHotspots_ExcludesOwnHostAndSurfacesErrors()
    {
        var fake = new FakeHotspotBackend
        {
            ActiveHost = new DesktopHotspotHostInfo("GLIDE-OWN", "Secret123", HotspotInvitationCodec.SecurityWpa2, false, "192.168.137.1"),
            ScanResults =
            [
                new DiscoveredHotspotNetwork("GLIDE-OWN", HotspotInvitationCodec.SecurityWpa2, 99),
                new DiscoveredHotspotNetwork("GLIDE-PEER", HotspotInvitationCodec.SecurityWpa2, 85, "5 GHz"),
                new DiscoveredHotspotNetwork("HomeWifi", HotspotInvitationCodec.SecurityWpa2, 90)
            ]
        };

        var currentPeers = new List<DiscoveredPeer>
        {
            new("ClientLaptop", "192.168.137.55", 42424, new string('1', 32), LanDiscoveryConstants.DeviceTypeDesktop, IsPairReady: true),
            new("OffSubnet", "192.168.1.40", 42424, new string('2', 32), LanDiscoveryConstants.DeviceTypeDesktop)
        };

        using var service = new DesktopHotspotDiscoveryService(
            fake,
            fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => currentPeers,
            maxPostJoinProbeAttempts: 2,
            probeTimeout: TimeSpan.FromMilliseconds(100));

        await service.ScanHotspotsAsync();

        HotspotDiscoverySnapshot snap = service.Snapshot;
        Assert.Equal(HotspotDiscoveryPhase.NetworksReady, snap.Phase);
        Assert.Equal(["GLIDE-PEER", "HomeWifi"], snap.Networks.Select(n => n.Ssid).ToArray());
        Assert.Single(snap.HotspotPeers);
        Assert.Equal("ClientLaptop", snap.HotspotPeers[0].DeviceName);

        fake.ScanException = new InvalidOperationException("Wi-Fi radio is off.");
        await service.ScanHotspotsAsync();
        Assert.Equal(HotspotDiscoveryPhase.Error, service.Snapshot.Phase);
        Assert.Equal("Wi-Fi radio is off.", service.Snapshot.Diagnostic);
    }

    [Fact]
    public async Task DiscoveryService_JoinAndDiscover_CoversPeerReadyNoPeersAndJoinError()
    {
        var phases = new List<HotspotDiscoveryPhase>();
        var targetNetwork = new DiscoveredHotspotNetwork("GLIDE-HOST", HotspotInvitationCodec.SecurityWpa2, 90);
        int probeCount = 0;

        var fake = new FakeHotspotBackend
        {
            JoinResult = new DesktopHotspotJoinResult(true, "Connected", "192.168.137.45")
        };

        using var service = new DesktopHotspotDiscoveryService(
            fake,
            fake,
            (ip, _, _) =>
            {
                probeCount++;
                Assert.Equal(IPAddress.Parse("192.168.137.45"), ip);
                return Task.FromResult<IReadOnlyList<DiscoveredPeer>>(
                    probeCount >= 2
                        ? [new DiscoveredPeer("HostLaptop", "192.168.137.1", 42424, new string('a', 32), LanDiscoveryConstants.DeviceTypeDesktop, IsPairReady: true)]
                        : Array.Empty<DiscoveredPeer>());
            },
            () => Array.Empty<DiscoveredPeer>(),
            maxPostJoinProbeAttempts: 2,
            probeTimeout: TimeSpan.FromMilliseconds(100));

        service.SnapshotChanged += s => phases.Add(s.Phase);

        bool joined = await service.JoinAndDiscoverAsync(targetNetwork, "Passphrase12");

        Assert.True(joined);
        Assert.Equal(2, probeCount);
        Assert.Equal(HotspotDiscoveryPhase.PeerReady, service.Snapshot.Phase);
        Assert.Contains(HotspotDiscoveryPhase.JoiningHotspot, phases);
        Assert.Contains(HotspotDiscoveryPhase.DiscoveringPeers, phases);
        Assert.Single(service.Snapshot.HotspotPeers);
        Assert.Equal("HostLaptop", service.Snapshot.HotspotPeers[0].DeviceName);

        // No peers found after exhausting attempts
        using var emptyService = new DesktopHotspotDiscoveryService(
            fake,
            fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>(),
            maxPostJoinProbeAttempts: 2,
            probeTimeout: TimeSpan.FromMilliseconds(50));

        bool emptyJoined = await emptyService.JoinAndDiscoverAsync(targetNetwork, "Passphrase12");
        Assert.True(emptyJoined);
        Assert.Equal(HotspotDiscoveryPhase.NoPeersFound, emptyService.Snapshot.Phase);
        Assert.Empty(emptyService.Snapshot.HotspotPeers);

        // Join failure surfaces Error phase
        fake.JoinResult = new DesktopHotspotJoinResult(false, "Wrong password");
        bool failedJoin = await emptyService.JoinAndDiscoverAsync(targetNetwork, "BadPassword");
        Assert.False(failedJoin);
        Assert.Equal(HotspotDiscoveryPhase.Error, emptyService.Snapshot.Phase);
        Assert.Equal("Wrong password", emptyService.Snapshot.Diagnostic);
    }

    [Fact]
    public async Task DiscoveryService_NotifySnapshotAndHostWatch_TrackAndClearHostedPeers()
    {
        var fake = new FakeHotspotBackend
        {
            IsHosting = true,
            ActiveHost = new DesktopHotspotHostInfo("GLIDE-HOST", "Pass1234", HotspotInvitationCodec.SecurityWpa2, false, "192.168.137.1")
        };

        var probedPeer = new DiscoveredPeer("JoiningLaptop", "192.168.137.88", 42424, new string('d', 32), LanDiscoveryConstants.DeviceTypeDesktop);
        var peerFoundTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var service = new DesktopHotspotDiscoveryService(
            fake,
            fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>([probedPeer]),
            () => Array.Empty<DiscoveredPeer>(),
            probeTimeout: TimeSpan.FromMilliseconds(50),
            hostWatchInterval: TimeSpan.FromMilliseconds(150));

        service.SnapshotChanged += s =>
        {
            if (s.HotspotPeers.Any(p => p.DeviceName == "JoiningLaptop"))
            {
                peerFoundTcs.TrySetResult();
            }
        };

        service.StartBackgroundHostPeerWatch("192.168.137.1");
        await peerFoundTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Single(service.Snapshot.HotspotPeers);

        // Off-subnet peers in NotifyDiscoverySnapshot are filtered out while same-/24 peers replace.
        var snapshotPeer = new DiscoveredPeer("PhoneOnHotspot", "192.168.137.90", 42424, new string('e', 32), LanDiscoveryConstants.DeviceTypePhone);
        var lanPeer = new DiscoveredPeer("RouterLan", "192.168.1.15", 42424, new string('f', 32), LanDiscoveryConstants.DeviceTypeDesktop);
        service.NotifyDiscoverySnapshot(new DiscoverySnapshot(
            1,
            [snapshotPeer, lanPeer],
            new LanDiscoveryDiagnostics(LanDiscoveryDiagnosticStatus.Healthy, ["192.168.137.1"]),
            DateTimeOffset.UtcNow));

        Assert.Single(service.Snapshot.HotspotPeers);
        Assert.Equal("PhoneOnHotspot", service.Snapshot.HotspotPeers[0].DeviceName);

        // Stopping host watch clears hosted peers when not connected as a client.
        fake.IsHosting = false;
        fake.ActiveHost = null;
        service.StopBackgroundHostPeerWatch();
        Assert.Empty(service.Snapshot.HotspotPeers);
    }

    [Fact]
    public async Task LanSubnetPresenceBeacon_ProbeSubnetAsync_FindsLoopbackResponderAndFiltersUnmatchedSubnet()
    {
        using var responder = new LanSubnetPresenceBeacon(beaconPort: 0, allowLoopbackForTesting: true);
        responder.StartAdvertising(
            deviceName: "Laptop-Host",
            tcpPort: 42424,
            presenceId: LanDiscoveryConstants.GeneratePresenceId(),
            pairReady: true,
            trustedReconnectSupported: true);

        Assert.True(responder.ActiveResponderPort > 0);

        using var prober = new LanSubnetPresenceBeacon(beaconPort: 0, allowLoopbackForTesting: true);
        IReadOnlyList<DiscoveredPeer> found = await prober.ProbeSubnetAsync(
            IPAddress.Loopback,
            timeout: TimeSpan.FromMilliseconds(1500),
            targetPortOverride: responder.ActiveResponderPort);

        DiscoveredPeer peer = Assert.Single(found);
        Assert.Equal("Laptop-Host", peer.DeviceName);
        Assert.Equal(42424, peer.Port);
        Assert.True(peer.IsPairReady);
        Assert.True(peer.SupportsTrustedReconnect);

        IReadOnlyList<DiscoveredPeer> wrongSubnet = await prober.ProbeSubnetAsync(
            IPAddress.Parse("192.168.137.10"),
            timeout: TimeSpan.FromMilliseconds(300),
            targetPortOverride: responder.ActiveResponderPort);
        Assert.Empty(wrongSubnet);
    }

    [Fact]
    public async Task DisconnectAndFailedJoin_CleanupOnlyEphemeralProfiles()
    {
        var fake = new FakeHotspotBackend();
        using var service = new DesktopHotspotDiscoveryService(
            fake,
            fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>(),
            maxPostJoinProbeAttempts: 1,
            probeTimeout: TimeSpan.FromMilliseconds(100));

        // 1. Disconnect from AndroidShare_* cleans up the profile.
        fake.JoinResult = new DesktopHotspotJoinResult(true, "Connected", "192.168.43.12");
        Assert.True(await service.JoinAndDiscoverAsync(
            new DiscoveredHotspotNetwork("AndroidShare_9683", HotspotInvitationCodec.SecurityWpa2, 90, "5 GHz", Kind: DiscoveredHotspotKind.AndroidLocalHotspot),
            "TestPass123"));
        await service.DisconnectHotspotAsync();
        Assert.Contains("AndroidShare_9683", fake.CleanedProfiles);

        // 2. Disconnect from user-owned phone hotspot must NEVER delete it.
        fake.CleanedProfiles.Clear();
        Assert.True(await service.JoinAndDiscoverAsync(
            new DiscoveredHotspotNetwork("OPPO Reno7 5G", HotspotInvitationCodec.SecurityWpa2, 90, "5 GHz", Kind: DiscoveredHotspotKind.LikelyPhoneHotspot),
            "TestPass123"));
        await service.DisconnectHotspotAsync();
        Assert.Empty(fake.CleanedProfiles);

        // 3. Failed join to DIRECT-GL-* and GLIDE-BR1-* cleans up immediately.
        fake.JoinResult = new DesktopHotspotJoinResult(false, "Association failed");
        Assert.False(await service.JoinAndDiscoverAsync(
            new DiscoveredHotspotNetwork("DIRECT-GL-KDDV-REDMI", HotspotInvitationCodec.SecurityWpa2, 85, "5 GHz", Kind: DiscoveredHotspotKind.GlidePhoneBridge),
            "TestPass123"));
        Assert.False(await service.JoinAndDiscoverAsync(
            new DiscoveredHotspotNetwork("GLIDE-BR1-LL27-LAPTOP", HotspotInvitationCodec.SecurityWpa2, 85, "5 GHz", Kind: DiscoveredHotspotKind.GlideDirectBridge),
            "TestPass123"));
        Assert.Contains("DIRECT-GL-KDDV-REDMI", fake.CleanedProfiles);
        Assert.Contains("GLIDE-BR1-LL27-LAPTOP", fake.CleanedProfiles);
    }

    [Fact]
    public async Task UnexpectedHotspotDisconnect_ClearsConnectedStateAndDeletesEphemeralProfile()
    {
        var fake = new FakeLinkEventHotspotBackend
        {
            ConnectedSsid = "AndroidShare_7350"
        };
        using var service = new DesktopHotspotDiscoveryService(
            fake,
            fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>(),
            maxPostJoinProbeAttempts: 1,
            probeTimeout: TimeSpan.FromMilliseconds(100),
            hostWatchInterval: TimeSpan.FromSeconds(30));

        await service.AdoptJoinedHotspotAsync("AndroidShare_7350", "10.92.232.226", "10.92.232.53");
        Assert.Equal("AndroidShare_7350", service.Snapshot.ConnectedSsid);

        fake.ConnectedSsid = "OPPO A73 5G";
        fake.RaiseLinkChanged();

        long deadline = Environment.TickCount64 + 4_000;
        while (Environment.TickCount64 < deadline &&
               (service.Snapshot.ConnectedSsid != null || !fake.CleanedProfiles.Contains("AndroidShare_7350")))
        {
            await Task.Delay(50);
        }

        Assert.Null(service.Snapshot.ConnectedSsid);
        Assert.Empty(service.Snapshot.HotspotPeers);
        Assert.Contains("AndroidShare_7350", fake.CleanedProfiles);
    }

    private sealed class FakeLinkEventHotspotBackend : IDesktopHotspotService, IDesktopHotspotScanner, IBridgeNetworkEvents
    {
        public event Action? NetworkLinkChanged;
        public bool IsHosting { get; set; }
        public DesktopHotspotHostInfo? ActiveHost { get; set; }
        public string? ConnectedSsid { get; set; }
        public List<string> CleanedProfiles { get; } = new();

        public void RaiseLinkChanged() => NetworkLinkChanged?.Invoke();

        public Task<DesktopHotspotHostInfo> StartHostAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DesktopHotspotHostInfo("GLIDE-TEST", "TestPass1", HotspotInvitationCodec.SecurityWpa2, false, "192.168.137.1"));

        public Task StopHostAsync() => Task.CompletedTask;

        public Task<DesktopHotspotJoinResult> JoinHotspotAsync(string ssid, string passphrase, string security, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DesktopHotspotJoinResult(true, "Connected", "10.92.232.226"));

        public Task CleanupEphemeralProfileAsync(string ssid, CancellationToken cancellationToken = default)
        {
            CleanedProfiles.Add(ssid);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<DiscoveredHotspotNetwork>> ScanNetworksAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DiscoveredHotspotNetwork>>(Array.Empty<DiscoveredHotspotNetwork>());

        public Task<string?> GetConnectedSsidAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ConnectedSsid);

        public void Dispose() { }
    }

    private sealed class FakeHotspotBackend : IDesktopHotspotService, IDesktopHotspotScanner
    {
        public bool IsHosting { get; set; }
        public DesktopHotspotHostInfo? ActiveHost { get; set; }
        public IReadOnlyList<DiscoveredHotspotNetwork> ScanResults { get; set; } = Array.Empty<DiscoveredHotspotNetwork>();
        public Exception? ScanException { get; set; }
        public string? ConnectedSsid { get; set; }
        public DesktopHotspotJoinResult JoinResult { get; set; } = new(true, "Connected", "192.168.137.2");
        public List<string> CleanedProfiles { get; } = new();

        public Task<DesktopHotspotHostInfo> StartHostAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ActiveHost ?? new DesktopHotspotHostInfo("GLIDE-TEST", "TestPass1", HotspotInvitationCodec.SecurityWpa2, false, "192.168.137.1"));

        public Task StopHostAsync()
        {
            IsHosting = false;
            ActiveHost = null;
            return Task.CompletedTask;
        }

        public Task<DesktopHotspotJoinResult> JoinHotspotAsync(string ssid, string passphrase, string security, CancellationToken cancellationToken = default) =>
            Task.FromResult(JoinResult);

        public Task CleanupEphemeralProfileAsync(string ssid, CancellationToken cancellationToken = default)
        {
            CleanedProfiles.Add(ssid);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<DiscoveredHotspotNetwork>> ScanNetworksAsync(CancellationToken cancellationToken = default)
        {
            if (ScanException != null) return Task.FromException<IReadOnlyList<DiscoveredHotspotNetwork>>(ScanException);
            return Task.FromResult(ScanResults);
        }

        public Task<string?> GetConnectedSsidAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ConnectedSsid);

        public void Dispose() { }
    }
}
