using System.Net;
using System.Net.Sockets;
using System.Text;
using Glide.Transport.Discovery;
using Xunit;

namespace Glide.Tests;

public sealed class LanSubnetPresenceBeaconTests
{
    private const string PresenceHex = "0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task LoopbackBeacon_AdvertisesAndProbesPairReadyAndTrustedFlags()
    {
        using var probeSocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int responderPort = ((IPEndPoint)probeSocket.Client.LocalEndPoint!).Port;
        probeSocket.Dispose();

        using var beacon = new LanSubnetPresenceBeacon(beaconPort: responderPort, allowLoopbackForTesting: true);
        beacon.StartAdvertising(
            deviceName: "Laptop Host",
            tcpPort: 45847,
            presenceId: PresenceHex,
            pairReady: true,
            trustedReconnectSupported: true);

        IReadOnlyList<DiscoveredPeer> peers = await beacon.ProbeOnceAsync(
            timeout: TimeSpan.FromMilliseconds(900),
            targetPortOverride: beacon.ActiveResponderPort);

        var peer = Assert.Single(peers);
        Assert.Equal("Laptop Host", peer.DeviceName);
        Assert.Equal("127.0.0.1", peer.Host);
        Assert.Equal(45847, peer.Port);
        Assert.Equal(PresenceHex, peer.PresenceId);
        Assert.True(peer.IsPairReady);
        Assert.True(peer.SupportsTrustedReconnect);
    }

    [Fact]
    public void WireCodec_ValidatesTxtFieldsAndRejectsMalformedOrOversizedPayloads()
    {
        byte[] packet = LanSubnetPresenceBeacon.EncodeResponse(
            tcpPort: 45123,
            deviceName: "Desktop-A",
            presenceId: PresenceHex,
            pairReady: true,
            trustedReconnectSupported: true,
            deviceType: LanDiscoveryConstants.DeviceTypeDesktop);

        Assert.True(LanSubnetPresenceBeacon.TryDecodeResponse(packet, IPAddress.Parse("192.168.137.1"), out DiscoveredPeer? decoded));
        Assert.NotNull(decoded);
        Assert.Equal("Desktop-A", decoded!.DeviceName);
        Assert.Equal("192.168.137.1", decoded.Host);
        Assert.Equal(45123, decoded.Port);
        Assert.Equal(PresenceHex, decoded.PresenceId);
        Assert.Equal(LanDiscoveryConstants.DeviceTypeDesktop, decoded.DeviceType);
        Assert.True(decoded.IsPairReady);
        Assert.True(decoded.SupportsTrustedReconnect);

        Assert.False(LanSubnetPresenceBeacon.TryDecodeResponse(Encoding.ASCII.GetBytes("BAD_HEADER\n45123\n"), IPAddress.Parse("192.168.1.1"), out _));
        Assert.False(LanSubnetPresenceBeacon.TryDecodeResponse(new byte[LanSubnetPresenceBeacon.DefaultMaxPacketBytes + 1], IPAddress.Parse("192.168.1.1"), out _));

        byte[] neitherPairNorTrusted = LanSubnetPresenceBeacon.EncodeResponse(
            tcpPort: 45123,
            deviceName: "Desktop-A",
            presenceId: PresenceHex,
            pairReady: false,
            trustedReconnectSupported: false);
        Assert.False(LanSubnetPresenceBeacon.TryDecodeResponse(neitherPairNorTrusted, IPAddress.Parse("192.168.1.1"), out _));
    }

    [Fact]
    public async Task MdnsDiscoveryService_PropagatesSetPairReadinessToPresenceBeacon()
    {
        using var beacon = new LanSubnetPresenceBeacon(beaconPort: 0, allowLoopbackForTesting: true);
        using var mdns = new MdnsDiscoveryService(
            interfaceAddressProvider: () => [IPAddress.Loopback],
            presenceBeacon: beacon,
            enableSubnetBeacon: true);

        mdns.StartAdvertising("Pixel 9", port: 45900, presenceId: PresenceHex);
        IReadOnlyList<DiscoveredPeer> initial = await beacon.ProbeOnceAsync(
            timeout: TimeSpan.FromMilliseconds(700),
            targetPortOverride: beacon.ActiveResponderPort);
        var initialPeer = Assert.Single(initial);
        Assert.False(initialPeer.IsPairReady);
        Assert.True(initialPeer.SupportsTrustedReconnect);

        mdns.SetPairReadiness(true);
        IReadOnlyList<DiscoveredPeer> ready = await beacon.ProbeOnceAsync(
            timeout: TimeSpan.FromMilliseconds(700),
            targetPortOverride: beacon.ActiveResponderPort);
        var readyPeer = Assert.Single(ready);
        Assert.True(readyPeer.IsPairReady);
    }
}
