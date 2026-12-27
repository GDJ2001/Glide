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
}
