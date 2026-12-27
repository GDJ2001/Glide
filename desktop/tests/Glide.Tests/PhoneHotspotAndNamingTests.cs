using System.Net;
using Glide.Core.Discovery;
using Glide.Core.Pairing;
using Glide.Desktop.Network;
using Glide.Transport.Discovery;

namespace Glide.Tests;

public sealed class PhoneHotspotAndNamingTests
{
    [Theory]
    [InlineData("OPPO Reno7 5G", DiscoveredHotspotKind.LikelyPhoneHotspot, "Phone Hotspot")]
    [InlineData("John's iPhone", DiscoveredHotspotKind.LikelyPhoneHotspot, "Phone Hotspot")]
    [InlineData("Galaxy S24 Ultra", DiscoveredHotspotKind.LikelyPhoneHotspot, "Phone Hotspot")]
    [InlineData("Redmi Note 13", DiscoveredHotspotKind.LikelyPhoneHotspot, "Phone Hotspot")]
    [InlineData("AndroidShare_1234", DiscoveredHotspotKind.AndroidLocalHotspot, "Android Hotspot")]
    [InlineData("HomeRouter_5G", DiscoveredHotspotKind.OtherWifi, "Wi-Fi")]
    public void Classifier_IdentifiesPhoneHotspotsAndBadgesClearly(
        string ssid,
        DiscoveredHotspotKind expectedKind,
        string expectedBadge)
    {
        DiscoveredHotspotKind kind = DesktopHotspotDiscoveryClassifier.ClassifySsid(ssid);
        Assert.Equal(expectedKind, kind);

        var network = new DiscoveredHotspotNetwork(ssid, HotspotInvitationCodec.SecurityWpa2, 80, Kind: kind);
        Assert.Equal(expectedBadge, network.BadgeText);
    }

    [Fact]
    public void HotspotSubnetMatcher_MatchesAndroid43AndGatewayOnRandomizedSubnet()
    {
        Assert.True(HotspotSubnetMatcher.IsKnownHotspotSubnet("192.168.43.1"));

        var randomizedPeer = new DiscoveredPeer("OPPO Reno7 5G", "10.158.75.252", 42424, new string('b', 32), LanDiscoveryConstants.DeviceTypePhone, IsPairReady: true);
        Assert.True(HotspotSubnetMatcher.MatchesHotspotPeer(randomizedPeer, localHotspotIp: "10.158.75.40", expectedBridgeSessionTag: null, gatewayIp: "10.158.75.252"));
    }

    [Fact]
    public async Task DiscoveryService_UnicastProbesGatewayAndRestoresPreviousWifiOnDisconnect()
    {
        var fake = new FakeHotspotBackend
        {
            Previous = new PreviousNetworkSnapshot("HomeWifi", "HomeWifi", "wlan0"),
            ConnectedSsid = "HomeWifi",
            JoinResult = new DesktopHotspotJoinResult(
                Succeeded: true,
                Message: "Connected",
                LocalIpAddress: "10.158.75.40",
                GatewayIpAddress: "10.158.75.252")
        };

        var probedTargets = new List<IPAddress>();
        var phonePeer = new DiscoveredPeer("CPH2371", "10.158.75.252", 42424, new string('c', 32), LanDiscoveryConstants.DeviceTypePhone, IsPairReady: true);

        using var service = new DesktopHotspotDiscoveryService(
            fake,
            fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>(),
            maxPostJoinProbeAttempts: 2,
            probeTimeout: TimeSpan.FromMilliseconds(50),
            hostWatchInterval: TimeSpan.FromMinutes(1),
            probeUnicastPeerAsync: (_, target, _, _, _) =>
            {
                probedTargets.Add(target);
                return Task.FromResult<IReadOnlyList<DiscoveredPeer>>(
                    target.Equals(IPAddress.Parse("10.158.75.252")) ? [phonePeer] : Array.Empty<DiscoveredPeer>());
            });

        var network = new DiscoveredHotspotNetwork("OPPO Reno7 5G", HotspotInvitationCodec.SecurityWpa2, 92, Kind: DiscoveredHotspotKind.LikelyPhoneHotspot);
        bool ok = await service.JoinAndDiscoverAsync(network, "200110903928");

        Assert.True(ok);
        Assert.Contains(IPAddress.Parse("10.158.75.252"), probedTargets);
        Assert.Equal(HotspotDiscoveryPhase.PeerReady, service.Snapshot.Phase);
        Assert.True(service.Snapshot.IsConnectedToHotspot);
        Assert.Single(service.Snapshot.HotspotPeers);
        Assert.Contains("OPPO Reno7 5G", service.Snapshot.StatusMessage);

        await service.DisconnectHotspotAsync();
        Assert.Equal("HomeWifi", fake.RestoredProfile?.Ssid);
        Assert.False(service.Snapshot.IsConnectedToHotspot);
        Assert.Empty(service.Snapshot.HotspotPeers);
    }

    [Fact]
    public async Task DiscoveryService_SavedProfileAuthFailure_SetsRequiresPasswordRetry()
    {
        var fake = new FakeHotspotBackend
        {
            JoinResult = new DesktopHotspotJoinResult(
                Succeeded: false,
                Message: "Saved Wi-Fi password did not work.",
                RequiresPasswordRetry: true)
        };

        using var service = new DesktopHotspotDiscoveryService(
            fake,
            fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>(),
            maxPostJoinProbeAttempts: 1,
            probeTimeout: TimeSpan.FromMilliseconds(30));

        var network = new DiscoveredHotspotNetwork("OPPO Reno7 5G", HotspotInvitationCodec.SecurityWpa2, 90, HasSavedProfile: true, Kind: DiscoveredHotspotKind.LikelyPhoneHotspot);
        bool ok = await service.JoinAndDiscoverAsync(network, string.Empty);

        Assert.False(ok);
        Assert.True(service.Snapshot.RequiresPasswordRetry);
        Assert.Equal("OPPO Reno7 5G", service.Snapshot.PasswordRetrySsid);
    }

    [Theory]
    [InlineData("CPH2371", "OPPO Reno7 5G")]
    [InlineData("SM-A546E", "Samsung Galaxy A54")]
    [InlineData("SM-S928B", "Samsung Galaxy S24 Ultra")]
    [InlineData("SM-A135F", "Samsung Galaxy A13")]
    [InlineData("2201116SG", "Xiaomi (2201116SG)")]
    [InlineData("RMX3851", "realme (RMX3851)")]
    [InlineData("Pixel 9 Pro", "Pixel 9 Pro")]
    [InlineData("LAPTOP-H99OPQFQ", "LAPTOP-H99OPQFQ")]
    public void FriendlyPeerNameFormatter_FormatsOnlyConfusingCodes(string raw, string expected)
    {
        Assert.Equal(expected, FriendlyPeerNameFormatter.FormatDisplayName(raw));
    }

    [Theory]
    [InlineData("Glide Device", "OPPO Reno7 5G", null, "OPPO Reno7 5G")]
    [InlineData("Glide device", "CPH2371", "Ignored Invite", "OPPO Reno7 5G")]
    [InlineData("Android", null, "My Tablet", "My Tablet")]
    [InlineData("Remote Peer", "Pixel 9 Pro", null, "Pixel 9 Pro")]
    [InlineData("CPH2371", "Old Name", null, "OPPO Reno7 5G")]
    [InlineData("Glide Device", null, null, "Glide Device")]
    [InlineData(null, null, null, "Remote Peer")]
    public void ResolveOutboundPeerDisplayName_PrefersSpecificTrustedNameOverGeneric(
        string? helloAckName,
        string? trustedFallback,
        string? invitationName,
        string expected)
    {
        string resolved = FriendlyPeerNameFormatter.ResolveOutboundPeerDisplayName(
            helloAckName,
            trustedFallback,
            invitationName);
        Assert.Equal(expected, resolved);
    }

    [Fact]
    public void DiscoveryService_StopBackgroundHostPeerWatch_ClearsStalePeersWhenDisconnected()
    {
        var fake = new FakeHotspotBackend();
        using var service = new DesktopHotspotDiscoveryService(
            fake,
            fake,
            (_, _, _) => Task.FromResult<IReadOnlyList<DiscoveredPeer>>(Array.Empty<DiscoveredPeer>()),
            () => Array.Empty<DiscoveredPeer>());

        // Calling StopBackgroundHostPeerWatch when not actively watching must still complete cleanly and leave peers empty.
        service.StopBackgroundHostPeerWatch();
        Assert.Empty(service.Snapshot.HotspotPeers);
        Assert.Null(service.Snapshot.ConnectedLocalIp);
    }

    private sealed class FakeHotspotBackend : IDesktopHotspotService, IDesktopHotspotScanner
    {
        public bool IsHosting => false;
        public DesktopHotspotHostInfo? ActiveHost => null;
        public PreviousNetworkSnapshot? Previous { get; set; }
        public PreviousNetworkSnapshot? RestoredProfile { get; private set; }
        public string? ConnectedSsid { get; set; }
        public DesktopHotspotJoinResult JoinResult { get; set; } = new(false, "Not configured");

        public Task<DesktopHotspotHostInfo> StartHostAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task StopHostAsync() => Task.CompletedTask;
        public Task<DesktopHotspotJoinResult> JoinHotspotAsync(string ssid, string passphrase, string security, CancellationToken ct = default) =>
            Task.FromResult(JoinResult);
        public Task<IReadOnlyList<DiscoveredHotspotNetwork>> ScanNetworksAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DiscoveredHotspotNetwork>>(Array.Empty<DiscoveredHotspotNetwork>());
        public Task<string?> GetConnectedSsidAsync(CancellationToken ct = default) => Task.FromResult(ConnectedSsid);
        public Task<PreviousNetworkSnapshot?> CapturePreviousNetworkAsync(CancellationToken ct = default) => Task.FromResult(Previous);
        public Task<(bool Succeeded, string Message)> RestorePreviousNetworkAsync(PreviousNetworkSnapshot previous, CancellationToken ct = default)
        {
            RestoredProfile = previous;
            return Task.FromResult((true, $"Reconnected to {previous.Ssid}."));
        }
        public void Dispose() { }
    }
}
