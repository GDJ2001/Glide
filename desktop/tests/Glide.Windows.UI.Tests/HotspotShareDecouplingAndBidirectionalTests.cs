using System.IO;
using System.Text;
using Glide.Core.Discovery;
using Glide.Core.Pairing;
using Glide.Core.Security;
using Glide.Desktop.Network;
using Glide.Desktop.Services;
using Glide.Transport.Discovery;
using Glide.Windows.UI.Services;
using Glide.Windows.UI.ViewModels;

namespace Glide.Windows.UI.Tests;

[Collection("WpfUi")]
public sealed class HotspotShareDecouplingAndBidirectionalTests
{
    private const string Exe = @"C:\Program Files\Glide\Glide.exe";

    [Theory]
    [InlineData("GLIDE-BR1-7K3M-LAPTOP-0DL5ABDM", "G17K3MLAPTOP-0DL5ABDM")]
    [InlineData("GLIDE-BR1-7K3M-My-Ultra-Long-Wor", "G17K3MMy-Ultra-Long-Wor")]
    [InlineData("GLIDE-BR1-AB23-PC", "G1AB23PC")]
    public void BleAdvertiser_EncodePayload_FitsWithin23BytesForAllValidBridgeSsids(string ssid, string expectedAscii)
    {
        byte[]? payload = WindowsBleBridgeAdvertiser.EncodePayload(ssid);
        Assert.NotNull(payload);
        Assert.InRange(payload.Length, 7, 23);
        Assert.Equal(expectedAscii, Encoding.ASCII.GetString(payload));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("HomeRouter5G")]
    [InlineData("GLIDE-1234")]
    [InlineData("GLIDE-BR1-7K3M-THIS-SLUG-IS-WAY-TOO-LONG")]
    public void BleAdvertiser_EncodePayload_RejectsInvalidSsids(string? ssid)
    {
        Assert.Null(WindowsBleBridgeAdvertiser.EncodePayload(ssid));
    }

    [Fact]
    public void HotspotPeerRowViewModel_FiltersInlinePinAndTransitionsToSendOnPair()
    {
        var peer = new DiscoveredPeer("REDMI Note 17 5G", "10.124.192.213", 45777, new string('a', 32), "phone", IsPairReady: true);
        var row = new HotspotPeerRowViewModel(peer, isTrustedPeer: false);

        Assert.True(row.ShowInlinePinBox);
        Assert.False(row.ShowSendButton);
        Assert.False(row.CanPairInline);

        row.InlinePinInput = "12ab34-5678";
        Assert.Equal("123456", row.InlinePinInput);
        Assert.True(row.CanPairInline);

        row.MarkPaired();
        Assert.True(row.IsTrustedPeer);
        Assert.False(row.ShowInlinePinBox);
        Assert.True(row.ShowSendButton);
        Assert.Equal(string.Empty, row.InlinePinInput);
    }

    [Fact]
    public void WindowsFirewallReadiness_ChecksCustomTcpPortAndOmitsLocalSubnetOnTcpRule()
    {
        var rules = new List<FirewallRuleSnapshot>
        {
            new("Glide TCP", Exe, true, WindowsFirewallReadiness.NetFwRuleDirIn, WindowsFirewallReadiness.NetFwActionAllow, WindowsFirewallReadiness.NetFwIpProtocolTcp, "42424", WindowsFirewallReadiness.RequiredProfileMask),
            new("Glide Beacon", Exe, true, WindowsFirewallReadiness.NetFwRuleDirIn, WindowsFirewallReadiness.NetFwActionAllow, WindowsFirewallReadiness.NetFwIpProtocolUdp, "45848", WindowsFirewallReadiness.RequiredProfileMask)
        };

        BridgeFirewallStatus missingCustomPort = WindowsFirewallReadiness.EvaluateRules(rules, Exe, isPackagedApp: false, requireDhcpServerPort: false, activeTcpPort: 45900);
        Assert.False(missingCustomPort.IsReady);
        Assert.Contains("45900", missingCustomPort.Detail);

        string cmd = WindowsFirewallReadiness.BuildNetshRepairCommand(Exe, activeTcpPort: 45900);
        string tcpClause = cmd.Split('&').Single(part => part.Contains("add rule name=\"Glide Direct Bridge (TCP)\"", StringComparison.Ordinal));
        Assert.Contains("localport=42424,45900", tcpClause, StringComparison.Ordinal);
        Assert.DoesNotContain("remoteip=localsubnet", tcpClause, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Glide Direct Bridge (UDP DHCP)", cmd, StringComparison.Ordinal);
    }

    [Fact]
    public void TrustedEndpointResolver_MatchesNormalizedOemModelCodeAndLastKnownHost()
    {
        var trusted = new DesktopTrustedPeer(
            FingerprintHex: new string('f', 64),
            PublicKeyDerHex: new string('b', 64),
            DisplayName: "OPPO Reno7 5G",
            EnrolledAtUnixMs: 1_000,
            LastSeenAtUnixMs: 1_000,
            LastKnownHost: "10.124.192.213");

        var byOem = new DiscoveredPeer("CPH2371", "10.124.192.50", 42424, new string('c', 32), "phone", SupportsTrustedReconnect: true);
        IReadOnlyList<TrustedEndpointCandidate> oemMatches = TrustedEndpointResolver.ResolveCandidates(trusted, [byOem]);
        Assert.Single(oemMatches);
        Assert.Equal("10.124.192.50", oemMatches[0].Endpoint.Address);
        Assert.True(oemMatches[0].DisplayNameMatched);

        var byHost = new DiscoveredPeer("Unknown Device", "10.124.192.213", 42424, new string('d', 32), "phone", SupportsTrustedReconnect: true);
        IReadOnlyList<TrustedEndpointCandidate> hostMatches = TrustedEndpointResolver.ResolveCandidates(trusted, [byHost]);
        Assert.Single(hostMatches);
        Assert.Equal("10.124.192.213", hostMatches[0].Endpoint.Address);
        Assert.True(hostMatches[0].DisplayNameMatched);
    }

    [Fact]
    public void WindowsWlanLinkInspector_LiveProbeDoesNotThrowOrCorruptRates()
    {
        (HotspotActiveLinkTelemetry? telemetry, WifiCapabilityProfile cap) = WindowsWlanLinkInspector.TryInspectActiveLink();
        Assert.NotNull(cap);
        if (telemetry != null)
        {
            Assert.InRange(telemetry.SignalPercent, 0, 100);
            Assert.InRange(telemetry.RxRateMbps, 0, 50_000);
            Assert.InRange(telemetry.TxRateMbps, 0, 50_000);
        }
    }

    [Fact]
    public async Task SuperGlideViewModel_StartHostedQrAsync_WrapsPairV2WithHotspotCredentialsAndHostEndpoint()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "glide-sg-qr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        using var listener = new Glide.Transport.Sockets.TlsSocketListener(0);
        using var mdns = new MdnsDiscoveryService();
        try
        {
            var trust = new DesktopPersistentTrustManager(
                new DesktopPersistentIdentityStore(Path.Combine(tempDir, "id")),
                new DesktopTrustStore(Path.Combine(tempDir, "trust.json")));
            trust.Initialize();

            var invMgr = new DesktopInvitationManager
            {
                HostedHotspotAddressProvider = () => "192.168.137.1",
                PreferHostedHotspotOnly = true,
                PreserveOnNetworkChangePredicate = () => true
            };

            using var hotspotSvc = new WindowsHotspotService();
            using var vm = new SuperGlideViewModel(
                trust,
                invMgr,
                mdns,
                hotspotSvc,
                _ => Task.FromResult(listener),
                () => { },
                () => false,
                _ => null,
                _ => { },
                () => { },
                action => action(),
                hostedCredentialsProvider: () => ("GLIDE-BR1-9X2K-LAPTOP", "glide-pass-9876", HotspotInvitationCodec.SecurityWpa2));

            await vm.StartHostedQrAsync();

            Assert.True(vm.IsShowingOwnPairCode);
            Assert.True(vm.HasHostedCredentialsInQr);
            Assert.StartsWith(HotspotInvitationCodec.Prefix, vm.EffectiveOwnQrUri, StringComparison.Ordinal);

            HotspotInvitation decoded = HotspotInvitationCodec.Decode(vm.EffectiveOwnQrUri);
            Assert.True(decoded.IsPairOnly);
            Assert.Equal("GLIDE-BR1-9X2K-LAPTOP", decoded.Ssid);
            Assert.Equal("glide-pass-9876", decoded.Passphrase);
            Assert.Single(decoded.TargetEndpoints);
            Assert.Equal("192.168.137.1", decoded.TargetEndpoints[0].Address);
            Assert.Equal(listener.BoundPort, decoded.TargetEndpoints[0].Port);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WindowsBleHotspotWatcher_DecodesMetaBeaconAndReassemblesChunks()
    {
        // Service data payload: [uuidLo 0x69, uuidHi 0xFD, ver 0x01, flags 0x01, tag(4B), "OPPO Reno7"]
        byte[] nameBytes = Encoding.UTF8.GetBytes("OPPO Reno7");
        byte[] meta = [0x69, 0xFD, 0x01, 0x01, 0x11, 0x22, 0x33, 0x44, .. nameBytes];
        Assert.True(WindowsBleHotspotWatcher.TryDecodeScanMeta(meta, out bool hasCreds, out string tagHex, out string senderName));
        Assert.True(hasCreds);
        Assert.Equal("11223344", tagHex);
        Assert.Equal("OPPO Reno7", senderName);

        byte[] beaconPayload = Encoding.ASCII.GetBytes("G17K3MLAPTOP-HOST");
        Assert.True(WindowsBleHotspotWatcher.TryDecodeSuperGlideBeacon(beaconPayload, out string ssid, out GlideBridgeBeaconInfo info));
        Assert.Equal("GLIDE-BR1-7K3M-LAPTOP-HOST", ssid);
        Assert.Equal("7K3M", info.SessionNonce);
        Assert.Equal("LAPTOP-HOST", info.HostDisplayName);

        string longUri = "glide://hotspot/v1#" + new string('A', 520);
        byte[] utf8 = Encoding.UTF8.GetBytes(longUri);
        int chunkCount = (utf8.Length + 239) / 240;
        var chunks = new List<byte[]>();
        for (int i = chunkCount - 1; i >= 0; i--) // deliberately out of order
        {
            int start = i * 240;
            int len = Math.Min(240, utf8.Length - start);
            byte[] packet = new byte[2 + len];
            packet[0] = (byte)i;
            packet[1] = (byte)chunkCount;
            Buffer.BlockCopy(utf8, start, packet, 2, len);
            chunks.Add(packet);
        }

        Assert.True(WindowsBleHotspotWatcher.TryReassembleChunks(chunks, out string reassembled));
        Assert.Equal(longUri, reassembled);
    }

    [Fact]
    public void SuperGlideViewModel_RebuildHotspotCatalog_SeparatesTier1QuickConnectFromTier2ManualAndHidesRouters()
    {
        using var mdns = new MdnsDiscoveryService();
        var invMgr = new DesktopInvitationManager();
        using var hotspotSvc = new WindowsHotspotService();
        using var vm = new SuperGlideViewModel(
            null, invMgr, mdns, hotspotSvc,
            _ => throw new NotSupportedException(), () => { }, () => false,
            _ => null, _ => { }, () => { }, action => action());

        string phoneBridgeSsid = GlideHotspotBridgeCodec.CreatePhoneDirectSessionCredentials("Pixel-9", "5R2M").Ssid;
        var wifi = new List<DiscoveredHotspotNetwork>
        {
            new(phoneBridgeSsid, HotspotInvitationCodec.SecurityWpa2, 85, "5 GHz", Kind: DiscoveredHotspotKind.GlidePhoneBridge),
            new("OPPO Reno7 5G", HotspotInvitationCodec.SecurityWpa2, 92, "5 GHz", Kind: DiscoveredHotspotKind.LikelyPhoneHotspot),
            new("GDJ Network 5GHz", HotspotInvitationCodec.SecurityWpa3, 100, "5 GHz", Kind: DiscoveredHotspotKind.OtherWifi)
        };
        var ble = new List<DiscoveredBleGlideHotspot>
        {
            new("ble-gatt:aabbccdd", 0x112233445566, "Galaxy S24", null, HasGattInvitation: true, HasHotspotCredentials: true, Rssi: -52, LastSeenUtc: DateTimeOffset.UtcNow)
        };

        vm.RebuildHotspotCatalog(wifi, ble, showAllWifi: false);

        // Column 1: App-originated Glide Phone Bridge + BLE GATT Glide Host only.
        Assert.Equal(2, vm.GlideHotspots.Count);
        Assert.All(vm.GlideHotspots, t => Assert.Equal("Auto-connect", t.ActionText));
        Assert.Contains(vm.GlideHotspots, t => t.DisplayName == "Pixel-9");
        Assert.Contains(vm.GlideHotspots, t => t.DisplayName == "Galaxy S24" && t.BleHost?.HasGattInvitation == true);

        // Column 2 with showAllWifi == false: manual phone hotspot shown, home router hidden.
        Assert.Single(vm.VisibleNetworks);
        Assert.Equal("OPPO Reno7 5G", vm.VisibleNetworks[0].DisplayName);

        // Column 2 with showAllWifi == true: router also visible.
        vm.RebuildHotspotCatalog(wifi, ble, showAllWifi: true);
        Assert.Equal(2, vm.VisibleNetworks.Count);
        Assert.Contains(vm.VisibleNetworks, n => n.DisplayName == "GDJ Network 5GHz");

        // Single unmatched AndroidShare_* hotspot merges into Column 1 with single unmatched BLE GATT phone host.
        var androidShareWifi = new List<DiscoveredHotspotNetwork>
        {
            new("AndroidShare_9683", HotspotInvitationCodec.SecurityWpa2, 95, "5 GHz", Kind: DiscoveredHotspotKind.AndroidLocalHotspot),
            new("OPPO Reno7 5G", HotspotInvitationCodec.SecurityWpa2, 90, "5 GHz", Kind: DiscoveredHotspotKind.LikelyPhoneHotspot)
        };
        var singleBle = new List<DiscoveredBleGlideHotspot>
        {
            new("ble-gatt:deadbeef", 0xAABBCCDDEEFF, "OPPO Reno7 5G", null, HasGattInvitation: true, HasHotspotCredentials: true, Rssi: -50, LastSeenUtc: DateTimeOffset.UtcNow)
        };
        vm.RebuildHotspotCatalog(androidShareWifi, singleBle, showAllWifi: false);
        Assert.Single(vm.GlideHotspots);
        Assert.Equal("OPPO Reno7 5G", vm.GlideHotspots[0].DisplayName);
        Assert.Equal("AndroidShare_9683", vm.GlideHotspots[0].WifiNetwork?.Ssid);
        Assert.True(vm.GlideHotspots[0].BleHost?.HasGattInvitation);
        Assert.Single(vm.VisibleNetworks);
        Assert.Equal("OPPO Reno7 5G", vm.VisibleNetworks[0].DisplayName);
        Assert.False(vm.VisibleNetworks[0].IsGlideHotspot);
    }

    [Theory]
    [InlineData(-127)]
    [InlineData(0)]
    public void GlideQuickConnectTargetViewModel_InvalidBleRssi_NeverDisplaysZeroPercent(short sentinelRssi)
    {
        var ble = new DiscoveredBleGlideHotspot(
            "ble-gatt:deadbeef",
            0x112233445566,
            "REDMI Note 17 5G",
            null,
            HasGattInvitation: true,
            HasHotspotCredentials: true,
            Rssi: sentinelRssi,
            LastSeenUtc: DateTimeOffset.UtcNow);

        var target = new GlideQuickConnectTargetViewModel(null, ble);
        Assert.DoesNotContain("0%", target.DetailsText, StringComparison.Ordinal);
        Assert.StartsWith("Nearby · Instant Bluetooth + Wi-Fi", target.DetailsText, StringComparison.Ordinal);
        Assert.Equal(80, target.SignalPercent);
    }

    [Fact]
    public void WindowsBleHotspotWatcher_DecodesRoleFlags_G2PhoneBeacon_AndDeduplicatesPlaceholder()
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes("REDMI Note 17 5G");
        byte[] pairMeta = [0x69, 0xFD, 0x01, 0x03, 0x11, 0x22, 0x33, 0x44, .. nameBytes];
        Assert.True(WindowsBleHotspotWatcher.TryDecodeScanMeta(pairMeta, out bool hasCreds, out string tagHex, out string senderName, out string role));
        Assert.True(hasCreds);
        Assert.Equal("11223344", tagHex);
        Assert.Equal("REDMI Note 17 5G", senderName);
        Assert.Equal(HotspotInvitationCodec.RolePairOnly, role);

        byte[] recvMeta = [0x69, 0xFD, 0x01, 0x05, 0x55, 0x66, 0x77, 0x88, .. nameBytes];
        Assert.True(WindowsBleHotspotWatcher.TryDecodeScanMeta(recvMeta, out _, out _, out _, out string recvRole));
        Assert.Equal(HotspotInvitationCodec.RoleReceiver, recvRole);

        byte[] g2Beacon = Encoding.ASCII.GetBytes("G28K4POPPO-Reno7");
        Assert.True(WindowsBleHotspotWatcher.TryDecodeSuperGlideBeacon(g2Beacon, out string phoneSsid, out GlideBridgeBeaconInfo info));
        Assert.Equal("DIRECT-GL-8K4P-OPPO-Reno7", phoneSsid);
        Assert.Equal(GlideBridgeHostPlatform.Phone, info.HostPlatform);

        using var watcher = new WindowsBleHotspotWatcher();
        ulong addr = 0x112233445566;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.True(watcher.RecordFallbackGattServiceHost(addr, string.Empty, -66, now));
        Assert.Single(watcher.GetCurrentHosts());

        watcher.RecordGattMetaHost(addr, true, "11223344", "REDMI Note 17 5G", HotspotInvitationCodec.RolePairOnly, -52, now.AddMilliseconds(100));
        IReadOnlyList<DiscoveredBleGlideHotspot> afterMeta = watcher.GetCurrentHosts();
        Assert.Single(afterMeta);
        Assert.Equal("REDMI Note 17 5G", afterMeta[0].DisplayName);
        Assert.Equal(HotspotInvitationCodec.RolePairOnly, afterMeta[0].HostRole);

        Assert.True(watcher.RecordFallbackGattServiceHost(addr, string.Empty, -48, now.AddMilliseconds(200)));
        IReadOnlyList<DiscoveredBleGlideHotspot> afterRepeatAdv = watcher.GetCurrentHosts();
        Assert.Single(afterRepeatAdv);
        Assert.Equal(-48, afterRepeatAdv[0].Rssi);

        // Merging a "G2" manufacturer SSID beacon on the same Bluetooth address preserves both GATT + BridgeSsid.
        watcher.RecordSsidBeaconHost(addr, phoneSsid, info, -45, now.AddMilliseconds(300));
        IReadOnlyList<DiscoveredBleGlideHotspot> afterSsidMerge = watcher.GetCurrentHosts();
        Assert.Single(afterSsidMerge);
        Assert.True(afterSsidMerge[0].HasGattInvitation);
        Assert.Equal(phoneSsid, afterSsidMerge[0].BridgeSsid);

        // Reverse arrival order (SSID beacon first, GATT meta second) also merges cleanly.
        ulong addr2 = 0x223344556677;
        watcher.RecordSsidBeaconHost(addr2, "DIRECT-GL-9K5P-Pixel-9", new GlideBridgeBeaconInfo("DIRECT-GL-9K5P-Pixel-9", "Pixel-9", "9K5P", GlideBridgeHostPlatform.Phone), -55, now.AddMilliseconds(400));
        watcher.RecordGattMetaHost(addr2, true, "99887766", "Pixel-9", HotspotInvitationCodec.RoleSender, -50, now.AddMilliseconds(450));
        DiscoveredBleGlideHotspot mergedReverse = Assert.Single(watcher.GetCurrentHosts(), h => h.BluetoothAddress == addr2);
        Assert.True(mergedReverse.HasGattInvitation);
        Assert.Equal("DIRECT-GL-9K5P-Pixel-9", mergedReverse.BridgeSsid);
    }

    [Fact]
    public void BleAdvertiser_EncodePayload_EncodesG1ForPcAndG2ForPhone()
    {
        byte[]? pcBytes = WindowsBleBridgeAdvertiser.EncodePayload("GLIDE-BR1-7K3M-LAPTOP-HOST");
        Assert.NotNull(pcBytes);
        Assert.Equal("G17K3MLAPTOP-HOST", Encoding.ASCII.GetString(pcBytes!));

        byte[]? phoneBytes = WindowsBleBridgeAdvertiser.EncodePayload("DIRECT-GL-8K4P-OPPO-Reno7");
        Assert.NotNull(phoneBytes);
        Assert.Equal("G28K4POPPO-Reno7", Encoding.ASCII.GetString(phoneBytes!));
    }

    [Fact]
    public void SuperGlideViewModel_RebuildHotspotCatalog_MergesBleNameWithHyphenatedDirectSsidIntoSingleTarget()
    {
        using var mdns = new MdnsDiscoveryService();
        var invMgr = new DesktopInvitationManager();
        using var hotspotSvc = new WindowsHotspotService();
        using var vm = new SuperGlideViewModel(
            null, invMgr, mdns, hotspotSvc,
            _ => throw new NotSupportedException(), () => { }, () => false,
            _ => null, _ => { }, () => { }, action => action());

        string phoneBridgeSsid = GlideHotspotBridgeCodec.CreatePhoneDirectSessionCredentials("REDMI Note 17 5G", "8K4P").Ssid;
        var wifi = new List<DiscoveredHotspotNetwork>
        {
            new(phoneBridgeSsid, HotspotInvitationCodec.SecurityWpa2, 85, "5 GHz", Kind: DiscoveredHotspotKind.GlidePhoneBridge)
        };
        var ble = new List<DiscoveredBleGlideHotspot>
        {
            new("ble-gatt:aabbccdd", 0x112233445566, "REDMI Note 17 5G", null, HasGattInvitation: true, HasHotspotCredentials: true, Rssi: -52, LastSeenUtc: DateTimeOffset.UtcNow, HostRole: HotspotInvitationCodec.RolePairOnly)
        };

        vm.RebuildHotspotCatalog(wifi, ble, showAllWifi: false);

        Assert.Single(vm.GlideHotspots);
        Assert.Equal("REDMI Note 17 5G", vm.GlideHotspots[0].DisplayName);
        Assert.NotNull(vm.GlideHotspots[0].WifiNetwork);
        Assert.NotNull(vm.GlideHotspots[0].BleHost);
        Assert.Equal(phoneBridgeSsid, vm.GlideHotspots[0].WifiNetwork!.Ssid);
        Assert.True(vm.GlideHotspots[0].BleHost!.HasGattInvitation);
    }

    [Fact]
    public void MainViewModel_ManualHotspotFallback_IsHiddenByDefaultAndTogglesExplicitly()
    {
        Exception? failure = null;
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            try
            {
                using var vm = new MainViewModel();
                Assert.False(vm.ShowManualHotspotFallback);
                vm.ToggleManualHotspotFallbackCommand.Execute(null);
                Assert.True(vm.ShowManualHotspotFallback);
                vm.ToggleManualHotspotFallbackCommand.Execute(null);
                Assert.False(vm.ShowManualHotspotFallback);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                try { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); } catch { }
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(15)));
        if (failure != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    [Fact]
    public void ToggleListenerOff_WithTrustedOrPcHotspot_KeepsSharedListenerBoundAndClean()
    {
        Exception? failure = null;
        string stage = "init";
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            try
            {
                stage = "ctor";
                using var vm = new MainViewModel();

                var toggleMethod = typeof(MainViewModel).GetMethod(
                    "ToggleListenerAsync",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var listenerField = typeof(MainViewModel).GetField(
                    "_listener",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var pcHotspotField = typeof(MainViewModel).GetField(
                    "_isPcHotspotActive",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                Assert.NotNull(toggleMethod);
                Assert.NotNull(listenerField);
                Assert.NotNull(pcHotspotField);

                // Clear any loaded user trust store entries for isolated lifecycle assertions.
                vm.TrustedDevices.Clear();

                static void AwaitPumping(Task task)
                {
                    if (!task.IsCompleted)
                    {
                        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                        var frame = new System.Windows.Threading.DispatcherFrame();
                        _ = task.ContinueWith(
                            _ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)),
                            TaskScheduler.Default);
                        System.Windows.Threading.Dispatcher.PushFrame(frame);
                    }
                    task.GetAwaiter().GetResult();
                }

                stage = "wait-startup-listener";
                long startupDeadline = Environment.TickCount64 + 5_000;
                while ((!vm.IsListening || string.IsNullOrEmpty(vm.ActiveInvitationUri)) && Environment.TickCount64 < startupDeadline)
                {
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() => { }));
                    Thread.Sleep(25);
                }

                // Case 1: Active PC Hotspot Share keeps shared listener alive when Receive is turned OFF.
                stage = "case1-on";
                if (!vm.IsListening)
                {
                    AwaitPumping((Task)toggleMethod!.Invoke(vm, null)!);
                }
                Assert.True(vm.IsListening);
                int boundPort = vm.ListeningPort;
                Assert.True(boundPort > 0);
                pcHotspotField!.SetValue(vm, true);

                stage = "case1-off";
                AwaitPumping((Task)toggleMethod!.Invoke(vm, null)!);
                Assert.False(vm.IsListening);
                Assert.Equal(string.Empty, vm.ActiveInvitationUri);
                Assert.NotNull(listenerField!.GetValue(vm));
                Assert.DoesNotContain("Inbound connection failed", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);

                stage = "case1-tcp";
                using (var tcp = new System.Net.Sockets.TcpClient())
                {
                    tcp.Connect(System.Net.IPAddress.Loopback, boundPort);
                    Assert.True(tcp.Connected);
                }

                // Case 2: Turning Receive ON then OFF with a trusted device also keeps shared listener alive.
                stage = "case2-on";
                pcHotspotField.SetValue(vm, false);
                vm.TrustedDevices.Add(new TrustedDeviceViewModel(
                    new DesktopTrustedPeer(new string('a', 64), "deadbeef", "Test Phone", 1, 1)));
                AwaitPumping((Task)toggleMethod.Invoke(vm, null)!);
                Assert.True(vm.IsListening);
                stage = "case2-off";
                AwaitPumping((Task)toggleMethod.Invoke(vm, null)!);
                Assert.False(vm.IsListening);
                Assert.NotNull(listenerField.GetValue(vm));
                Assert.DoesNotContain("Inbound connection failed", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);

                // Case 3: With neither Receive, Hotspot Share, nor trusted devices, listener closes cleanly with no abort error.
                stage = "case3-on";
                vm.TrustedDevices.Clear();
                AwaitPumping((Task)toggleMethod.Invoke(vm, null)!);
                Assert.True(vm.IsListening);
                stage = "case3-off";
                AwaitPumping((Task)toggleMethod.Invoke(vm, null)!);
                Thread.Sleep(150);
                Assert.False(vm.IsListening);
                Assert.Null(listenerField.GetValue(vm));
                Assert.DoesNotContain("Inbound connection failed", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
                stage = "dispose";
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                stage = "done";
                try { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); } catch { }
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(20)), $"Timed out running listener lifecycle regression test (stage: {stage}).");
        if (failure != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    [Fact]
    public void WindowsBleHotspotWatcher_PreservesAddressTypeAcrossGattAndBeaconMerges()
    {
        using var watcher = new WindowsBleHotspotWatcher();
        ulong addr = 0x30E7BCDE12DE;
        DateTimeOffset now = DateTimeOffset.UtcNow;

        watcher.RecordGattMetaHost(
            addr,
            hasCreds: true,
            tagHex: "aabbccdd",
            senderName: "OPPO Reno7 5G",
            hostRole: HotspotInvitationCodec.RolePairOnly,
            rssi: -52,
            now: now,
            addressType: global::Windows.Devices.Bluetooth.BluetoothAddressType.Public);

        string phoneSsid = GlideHotspotBridgeCodec.CreatePhoneDirectSessionCredentials("OPPO Reno7 5G", "ZFDD").Ssid;
        Assert.True(GlideHotspotBridgeCodec.TryParseBridgeSsid(phoneSsid, out GlideBridgeBeaconInfo beacon));
        watcher.RecordSsidBeaconHost(
            addr,
            phoneSsid,
            beacon,
            rssi: -50,
            now: now.AddMilliseconds(100),
            addressType: global::Windows.Devices.Bluetooth.BluetoothAddressType.Random);

        DiscoveredBleGlideHotspot merged = Assert.Single(watcher.GetCurrentHosts());
        Assert.Equal(global::Windows.Devices.Bluetooth.BluetoothAddressType.Public, merged.AddressType);
        Assert.Equal(phoneSsid, merged.BridgeSsid);
        Assert.True(merged.HasGattInvitation);
    }

    [Fact]
    public void MainViewModel_ConfirmJoinHotspot_RejectsShortWpa2PassphraseWithoutThrowing()
    {
        Exception? failure = null;
        using var done = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            try
            {
                if (System.Windows.Application.Current is null)
                {
                    _ = new App { IsIntegrationTestHost = true };
                }
                using var vm = new MainViewModel();
                var row = new DiscoveredHotspotViewModel(new DiscoveredHotspotNetwork(
                    "TestHotspot",
                    HotspotInvitationCodec.SecurityWpa2,
                    90,
                    "5 GHz",
                    Kind: DiscoveredHotspotKind.LikelyPhoneHotspot));
                var selectedProp = typeof(MainViewModel).GetProperty(nameof(MainViewModel.SelectedHotspotForJoin))!;
                selectedProp.SetValue(vm, row);
                vm.HotspotJoinPassphrase = "1234";

                vm.ConfirmJoinHotspotCommand.Execute(null);

                Assert.Equal("Wi-Fi passwords must be 8 to 63 characters.", vm.ManualPasswordPromptSubtitle);
                Assert.True(vm.IsHotspotPassphrasePromptVisible);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                try { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); } catch { }
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(15)));
        if (failure != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    [Fact]
    public void GlideHotspotsHeaderAutoConnect_HidesWhenLowerRowButtonsExist()
    {
        using var mdns = new MdnsDiscoveryService();
        var invMgr = new DesktopInvitationManager();
        using var hotspotSvc = new WindowsHotspotService();
        using var vm = new SuperGlideViewModel(
            null, invMgr, mdns, hotspotSvc,
            _ => throw new NotSupportedException(), () => { }, () => false,
            _ => null, _ => { }, () => { }, action => action());

        Assert.True(vm.HasNoGlideHotspots);

        var ble = new List<DiscoveredBleGlideHotspot>
        {
            new("ble-gatt:11223344", 0x112233445566, "OPPO Reno7 5G", null, HasGattInvitation: true, HasHotspotCredentials: true, Rssi: -48, LastSeenUtc: DateTimeOffset.UtcNow)
        };
        vm.RebuildHotspotCatalog(Array.Empty<DiscoveredHotspotNetwork>(), ble, showAllWifi: false);
        Assert.False(vm.HasNoGlideHotspots);

        vm.RebuildHotspotCatalog(Array.Empty<DiscoveredHotspotNetwork>(), Array.Empty<DiscoveredBleGlideHotspot>(), showAllWifi: false);
        Assert.True(vm.HasNoGlideHotspots);

        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        string? xamlPath = null;
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "desktop", "windows", "Glide.Windows.UI", "Views", "MainWindow.xaml");
            if (File.Exists(candidate))
            {
                xamlPath = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(xamlPath);
        string xaml = File.ReadAllText(xamlPath!);
        Assert.Contains("AutomationProperties.Name=\"Auto-connect to Glide hotspot\"", xaml);
        Assert.Matches(
            @"AutomationProperties\.Name=""Auto-connect to Glide hotspot""\s+Visibility=""\{Binding SuperGlide\.HasNoGlideHotspots, Converter=\{StaticResource BoolToVis\}\}""",
            xaml);
    }
}
