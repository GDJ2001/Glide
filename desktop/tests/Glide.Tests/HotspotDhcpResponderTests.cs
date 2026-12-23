using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Glide.Desktop.Network;

namespace Glide.Tests;

public sealed class HotspotDhcpResponderTests
{
    private static readonly IPAddress BridgeHostIp = IPAddress.Parse("192.168.137.1");
    private static readonly byte[] MagicCookie = [99, 130, 83, 99];

    [Fact]
    public async Task LoopbackRoundTrip_DiscoverOfferRequestAck_AssignsExpectedOptionsWithoutRouter()
    {
        using HotspotDhcpResponder? responder = HotspotDhcpResponder.TryStart(
            IPAddress.Loopback,
            serverPort: 0,
            clientPort: 0);
        Assert.NotNull(responder);

        byte[] mac = [0x98, 0x43, 0xFA, 0x8C, 0x81, 0xA6];
        byte[] discover = BuildClientPacket(msgType: 1, xid: 0x12345678, mac: mac);

        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        client.ReceiveTimeout = 3000;
        var serverEp = new IPEndPoint(IPAddress.Loopback, responder!.BoundPort);

        await client.SendToAsync(discover, SocketFlags.None, serverEp);
        byte[] offerBuf = new byte[1024];
        SocketReceiveFromResult offerRes = await client.ReceiveFromAsync(offerBuf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0));
        byte[] offer = offerBuf[..offerRes.ReceivedBytes];

        Assert.True(offer.Length >= 300);
        Assert.Equal(2, offer[0]); // BOOTREPLY
        Assert.Equal(0x12345678u, BinaryPrimitives.ReadUInt32BigEndian(offer.AsSpan(4, 4)));
        var offeredIp = new IPAddress(offer.AsSpan(16, 4));
        byte[] offeredBytes = offeredIp.GetAddressBytes();
        Assert.Equal(127, offeredBytes[0]);
        Assert.Equal(0, offeredBytes[1]);
        Assert.Equal(0, offeredBytes[2]);
        Assert.InRange(offeredBytes[3], (byte)20, (byte)219);
        Assert.Equal(IPAddress.Loopback, new IPAddress(offer.AsSpan(20, 4)));

        Dictionary<byte, byte[]> offerOpts = ParseOptions(offer);
        Assert.Equal([2], offerOpts[53]); // DHCPOFFER
        Assert.Equal(IPAddress.Loopback.GetAddressBytes(), offerOpts[54]);
        Assert.Equal([255, 255, 255, 0], offerOpts[1]);
        Assert.Equal(HotspotDhcpResponder.DefaultLeaseSeconds, BinaryPrimitives.ReadUInt32BigEndian(offerOpts[51]));
        Assert.False(offerOpts.ContainsKey(3)); // Must not advertise default router
        Assert.False(offerOpts.ContainsKey(6)); // Must not advertise DNS

        byte[] request = BuildClientPacket(
            msgType: 3,
            xid: 0x12345678,
            mac: mac,
            requestedIp: offeredIp,
            serverId: IPAddress.Loopback);
        await client.SendToAsync(request, SocketFlags.None, serverEp);

        byte[] ackBuf = new byte[1024];
        SocketReceiveFromResult ackRes = await client.ReceiveFromAsync(ackBuf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0));
        byte[] ack = ackBuf[..ackRes.ReceivedBytes];

        Assert.True(ack.Length >= 300);
        Assert.Equal(offeredIp, new IPAddress(ack.AsSpan(16, 4)));
        Dictionary<byte, byte[]> ackOpts = ParseOptions(ack);
        Assert.Equal([5], ackOpts[53]); // DHCPACK
        Assert.Equal(IPAddress.Loopback.GetAddressBytes(), ackOpts[54]);
        Assert.False(ackOpts.ContainsKey(3));
    }

    [Fact]
    public void ProcessPacket_OffSubnetRequest_ReturnsBroadcastNak()
    {
        using HotspotDhcpResponder? responder = HotspotDhcpResponder.TryStart(IPAddress.Loopback, serverPort: 0, clientPort: 0);
        Assert.NotNull(responder);

        // Request an address from a different /24 (e.g., home Wi-Fi INIT-REBOOT).
        byte[] mac = [0x02, 0x11, 0x22, 0x33, 0x44, 0x55];
        byte[] request = BuildClientPacket(
            msgType: 3,
            xid: 0xCAFEBABE,
            mac: mac,
            requestedIp: IPAddress.Parse("192.168.0.45"));

        byte[]? reply = responder!.ProcessPacket(request, out bool sendBroadcast, out _);
        Assert.NotNull(reply);
        Assert.True(sendBroadcast);
        Assert.True(reply!.Length >= 300);
        Assert.Equal(IPAddress.Any, new IPAddress(reply.AsSpan(16, 4)));
        Assert.Equal(IPAddress.Any, new IPAddress(reply.AsSpan(20, 4)));
        Dictionary<byte, byte[]> opts = ParseOptions(reply);
        Assert.Equal([6], opts[53]); // DHCPNAK
        Assert.Equal(IPAddress.Loopback.GetAddressBytes(), opts[54]);
    }

    [Fact]
    public void ProcessPacket_RequestForAnotherServer_IsIgnored()
    {
        using HotspotDhcpResponder? responder = HotspotDhcpResponder.TryStart(IPAddress.Loopback, serverPort: 0, clientPort: 0);
        Assert.NotNull(responder);

        byte[] mac = [0x02, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE];
        byte[] request = BuildClientPacket(
            msgType: 3,
            xid: 0x01020304,
            mac: mac,
            requestedIp: IPAddress.Parse("127.0.0.50"),
            serverId: BridgeHostIp);

        byte[]? reply = responder!.ProcessPacket(request, out _, out _);
        Assert.Null(reply);
    }

    [Fact]
    public void ProcessPacket_StableLeasePerMac_DistinctAcrossMacs_DeclineMovesLease()
    {
        using HotspotDhcpResponder? responder = HotspotDhcpResponder.TryStart(IPAddress.Loopback, serverPort: 0, clientPort: 0);
        Assert.NotNull(responder);

        byte[] macA = [0x98, 0x43, 0xFA, 0x00, 0x00, 0x01];
        byte[] macB = [0x98, 0x43, 0xFA, 0x00, 0x00, 0x02];

        IPAddress ipA1 = DiscoverYiaddr(responder!, macA, 1);
        IPAddress ipA2 = DiscoverYiaddr(responder!, macA, 2);
        IPAddress ipB1 = DiscoverYiaddr(responder!, macB, 3);

        Assert.Equal(ipA1, ipA2);
        Assert.NotEqual(ipA1, ipB1);

        // Decline ipA1; subsequent DISCOVER must hand out a fresh IP.
        byte[] decline = BuildClientPacket(msgType: 4, xid: 4, mac: macA, requestedIp: ipA1, serverId: IPAddress.Loopback);
        Assert.Null(responder!.ProcessPacket(decline, out _, out _));

        IPAddress ipAAfterDecline = DiscoverYiaddr(responder!, macA, 5);
        Assert.NotEqual(ipA1, ipAAfterDecline);
        Assert.NotEqual(ipB1, ipAAfterDecline);
    }

    private static IPAddress DiscoverYiaddr(HotspotDhcpResponder responder, byte[] mac, uint xid)
    {
        byte[] discover = BuildClientPacket(msgType: 1, xid: xid, mac: mac);
        byte[]? offer = responder.ProcessPacket(discover, out _, out _);
        Assert.NotNull(offer);
        return new IPAddress(offer!.AsSpan(16, 4));
    }

    private static byte[] BuildClientPacket(
        byte msgType,
        uint xid,
        byte[] mac,
        IPAddress? requestedIp = null,
        IPAddress? serverId = null)
    {
        byte[] packet = new byte[300];
        packet[0] = 1; // BOOTREQUEST
        packet[1] = 1; // Ethernet
        packet[2] = 6; // MAC length
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), xid);
        mac.CopyTo(packet.AsSpan(28, 6));
        MagicCookie.CopyTo(packet.AsSpan(236, 4));

        int pos = 240;
        packet[pos++] = 53;
        packet[pos++] = 1;
        packet[pos++] = msgType;

        if (requestedIp != null)
        {
            packet[pos++] = 50;
            packet[pos++] = 4;
            requestedIp.TryWriteBytes(packet.AsSpan(pos, 4), out _);
            pos += 4;
        }

        if (serverId != null)
        {
            packet[pos++] = 54;
            packet[pos++] = 4;
            serverId.TryWriteBytes(packet.AsSpan(pos, 4), out _);
            pos += 4;
        }

        packet[pos] = 255;
        return packet;
    }

    private static Dictionary<byte, byte[]> ParseOptions(byte[] packet)
    {
        var result = new Dictionary<byte, byte[]>();
        int idx = 240;
        while (idx < packet.Length)
        {
            byte code = packet[idx++];
            if (code == 0) continue;
            if (code == 255) break;
            int len = packet[idx++];
            result[code] = packet.AsSpan(idx, len).ToArray();
            idx += len;
        }
        return result;
    }
}
