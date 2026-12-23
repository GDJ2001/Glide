using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Glide.Desktop.Network;

/// <summary>
/// Minimal embedded user-mode RFC 2131 DHCPv4 responder for offline Direct Laptop Bridge
/// virtual adapters (e.g., Windows Mobile Hotspot / Wi-Fi Direct AP on <c>192.168.137.1/24</c>).
/// Activates only when no system DHCP server is bound to <c>hostIp:67</c> or <c>0.0.0.0:67</c>
/// (such as when Hyper-V / WSL2 <c>SharedAccess</c> already occupies port 67 on another switch).
/// Intentionally omits Options 3 (Router) and 6 (DNS) so joining peers keep existing internet routes.
/// </summary>
public sealed class HotspotDhcpResponder : IDisposable
{
    public const int DefaultServerPort = 67;
    public const int DefaultClientPort = 68;
    public const uint DefaultLeaseSeconds = 3600;

    private const byte BootRequest = 1;
    private const byte BootReply = 2;
    private const byte HTypeEthernet = 1;
    private const byte HLenEthernet = 6;
    private const ushort BroadcastFlagMask = 0x8000;

    private const byte MsgDiscover = 1;
    private const byte MsgOffer = 2;
    private const byte MsgRequest = 3;
    private const byte MsgDecline = 4;
    private const byte MsgAck = 5;
    private const byte MsgNak = 6;
    private const byte MsgRelease = 7;
    private const byte MsgInform = 8;

    private const byte OptPad = 0;
    private const byte OptSubnetMask = 1;
    private const byte OptBroadcastAddress = 28;
    private const byte OptRequestedIp = 50;
    private const byte OptLeaseTime = 51;
    private const byte OptMessageType = 53;
    private const byte OptServerId = 54;
    private const byte OptRenewalTime = 58;
    private const byte OptRebindingTime = 59;
    private const byte OptEnd = 255;

    private const int MagicCookieOffset = 236;
    private const int OptionsOffset = 240;
    private const int MinReplyLength = 300;
    private const byte PoolStartOctet = 20;
    private const int PoolSize = 200; // 20..219 inclusive
    private const int IpUnicastIfSocketOption = 31;

    private static ReadOnlySpan<byte> MagicCookie => [99, 130, 83, 99];

    private readonly IPAddress _hostIp;
    private readonly byte[] _hostBytes;
    private readonly IPAddress _subnetBroadcast;
    private readonly int _serverPort;
    private readonly int _clientPort;
    private readonly Socket _socket;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loopTask;
    private readonly Lock _leaseLock = new();
    private readonly Dictionary<ulong, byte> _macToOctet = [];
    private readonly Dictionary<byte, ulong> _octetToMac = [];
    private readonly HashSet<byte> _declinedOctets = [];
    private int _disposed;

    private HotspotDhcpResponder(
        IPAddress hostIp,
        int serverPort,
        int clientPort,
        Socket socket)
    {
        _hostIp = hostIp;
        _hostBytes = hostIp.GetAddressBytes();
        _subnetBroadcast = new IPAddress([_hostBytes[0], _hostBytes[1], _hostBytes[2], 255]);
        _serverPort = serverPort;
        _clientPort = clientPort;
        _socket = socket;
        BoundPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
        _loopTask = Task.Run(RunReceiveLoopAsync);
    }

    public IPAddress HostIp => _hostIp;
    public int BoundPort { get; }

    public static bool IsSystemDhcpListeningOn(IPAddress hostIp, int port = DefaultServerPort)
    {
        try
        {
            foreach (IPEndPoint ep in IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners())
            {
                if (ep.Port == port && (ep.Address.Equals(IPAddress.Any) || ep.Address.Equals(hostIp)))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore inspection failures and let exclusive socket bind be the final arbiter.
        }

        return false;
    }

    public static bool IsAnyOtherDhcpListenerActive(IPAddress hostIp, int port = DefaultServerPort)
    {
        try
        {
            foreach (IPEndPoint ep in IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners())
            {
                if (ep.Port == port && !ep.Address.Equals(IPAddress.Any) && !ep.Address.Equals(hostIp))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore inspection failures.
        }

        return false;
    }

    public static HotspotDhcpResponder? TryStart(
        IPAddress hostIp,
        int serverPort = DefaultServerPort,
        int clientPort = DefaultClientPort)
    {
        if (hostIp.AddressFamily != AddressFamily.InterNetwork)
        {
            return null;
        }

        if (serverPort == DefaultServerPort && IPAddress.IsLoopback(hostIp))
        {
            return null;
        }

        if (serverPort == DefaultServerPort && IsSystemDhcpListeningOn(hostIp, serverPort))
        {
            return null;
        }

        Socket? socket = null;
        try
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
            {
                ExclusiveAddressUse = true,
                EnableBroadcast = true
            };
            socket.Bind(new IPEndPoint(hostIp, serverPort));

            if (OperatingSystem.IsWindows() && serverPort == DefaultServerPort)
            {
                TryPinWindowsUnicastInterface(socket, hostIp);
            }

            return new HotspotDhcpResponder(hostIp, serverPort, clientPort, socket);
        }
        catch (SocketException)
        {
            socket?.Dispose();
            return null;
        }
        catch (ObjectDisposedException)
        {
            socket?.Dispose();
            return null;
        }
    }

    public byte[]? ProcessPacket(
        ReadOnlySpan<byte> request,
        out bool sendBroadcast,
        out IPAddress unicastTarget)
    {
        sendBroadcast = false;
        unicastTarget = IPAddress.Any;

        if (request.Length < OptionsOffset)
        {
            return null;
        }

        if (request[0] != BootRequest || request[1] != HTypeEthernet || request[2] != HLenEthernet)
        {
            return null;
        }

        if (!request.Slice(MagicCookieOffset, 4).SequenceEqual(MagicCookie))
        {
            return null;
        }

        ReadOnlySpan<byte> chaddr = request.Slice(28, HLenEthernet);
        if (!TryEncodeMac(chaddr, out ulong macKey))
        {
            return null;
        }

        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(request.Slice(10, 2));
        bool broadcastFlag = (flags & BroadcastFlagMask) != 0;
        var ciaddr = new IPAddress(request.Slice(12, 4));

        if (!TryParseOptions(
                request.Slice(OptionsOffset),
                out byte messageType,
                out IPAddress? requestedIp,
                out IPAddress? serverId))
        {
            return null;
        }

        if (messageType == MsgDiscover)
        {
            byte octet;
            lock (_leaseLock)
            {
                octet = AllocateOrReuseOctetLocked(macKey, requestedIp);
            }

            var yiaddr = new IPAddress([_hostBytes[0], _hostBytes[1], _hostBytes[2], octet]);
            sendBroadcast = broadcastFlag || ciaddr.Equals(IPAddress.Any);
            unicastTarget = sendBroadcast ? IPAddress.Any : ciaddr;
            return BuildReply(request, MsgOffer, yiaddr, _hostIp, includeLeaseOptions: true, isInform: false);
        }

        if (messageType == MsgRequest)
        {
            if (serverId != null && !serverId.Equals(_hostIp))
            {
                return null;
            }

            IPAddress? targetIp = requestedIp;
            if (targetIp == null && !ciaddr.Equals(IPAddress.Any))
            {
                targetIp = ciaddr;
            }

            lock (_leaseLock)
            {
                if (targetIp == null && _macToOctet.TryGetValue(macKey, out byte existingOctet))
                {
                    targetIp = new IPAddress([_hostBytes[0], _hostBytes[1], _hostBytes[2], existingOctet]);
                }

                if (targetIp == null || !IsValidAssignableIpLocked(targetIp, macKey))
                {
                    sendBroadcast = true;
                    unicastTarget = IPAddress.Any;
                    return BuildNak(request);
                }

                byte assignedOctet = targetIp.GetAddressBytes()[3];
                if (_macToOctet.TryGetValue(macKey, out byte previousOctet) && previousOctet != assignedOctet)
                {
                    _octetToMac.Remove(previousOctet);
                }

                _macToOctet[macKey] = assignedOctet;
                _octetToMac[assignedOctet] = macKey;
            }

            sendBroadcast = broadcastFlag || ciaddr.Equals(IPAddress.Any);
            unicastTarget = sendBroadcast ? IPAddress.Any : ciaddr;
            return BuildReply(request, MsgAck, targetIp, _hostIp, includeLeaseOptions: true, isInform: false);
        }

        if (messageType == MsgInform)
        {
            bool hasCiaddr = !ciaddr.Equals(IPAddress.Any);
            sendBroadcast = broadcastFlag || !hasCiaddr;
            unicastTarget = sendBroadcast ? IPAddress.Any : ciaddr;
            return BuildReply(request, MsgAck, IPAddress.Any, _hostIp, includeLeaseOptions: false, isInform: true);
        }

        if (messageType == MsgDecline)
        {
            IPAddress? declined = requestedIp ?? (!ciaddr.Equals(IPAddress.Any) ? ciaddr : null);
            lock (_leaseLock)
            {
                if (declined != null && IsInHostSubnet(declined))
                {
                    byte declinedOctet = declined.GetAddressBytes()[3];
                    if (declinedOctet != 0 && declinedOctet != 255 && declinedOctet != _hostBytes[3])
                    {
                        _declinedOctets.Add(declinedOctet);
                        if (_octetToMac.TryGetValue(declinedOctet, out ulong owner) && owner == macKey)
                        {
                            _octetToMac.Remove(declinedOctet);
                        }
                    }
                }

                if (_macToOctet.TryGetValue(macKey, out byte mapped) &&
                    (declined == null || mapped == declined.GetAddressBytes()[3]))
                {
                    _macToOctet.Remove(macKey);
                    _octetToMac.Remove(mapped);
                }
            }

            return null;
        }

        if (messageType == MsgRelease)
        {
            lock (_leaseLock)
            {
                if (_macToOctet.TryGetValue(macKey, out byte releasedOctet))
                {
                    _macToOctet.Remove(macKey);
                    if (_octetToMac.TryGetValue(releasedOctet, out ulong owner) && owner == macKey)
                    {
                        _octetToMac.Remove(releasedOctet);
                    }
                }
            }

            return null;
        }

        return null;
    }

    private async Task RunReceiveLoopAsync()
    {
        byte[] buffer = new byte[2048];
        var remoteTemplate = new IPEndPoint(IPAddress.Any, 0);
        CancellationToken ct = _cts.Token;

        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, remoteTemplate, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    break;
                }
                continue;
            }

            if (received.RemoteEndPoint is not IPEndPoint remoteEp)
            {
                continue;
            }

            bool strictStandardPorts = _serverPort == DefaultServerPort && _clientPort == DefaultClientPort;
            if (strictStandardPorts && remoteEp.Port != DefaultClientPort)
            {
                continue;
            }

            byte[]? reply = ProcessPacket(
                buffer.AsSpan(0, received.ReceivedBytes),
                out bool sendBroadcast,
                out IPAddress unicastTarget);
            if (reply == null)
            {
                continue;
            }

            try
            {
                if (!strictStandardPorts)
                {
                    await _socket.SendToAsync(reply, SocketFlags.None, remoteEp, ct).ConfigureAwait(false);
                }
                else if (sendBroadcast)
                {
                    var limitedBroadcast = new IPEndPoint(IPAddress.Broadcast, _clientPort);
                    try
                    {
                        await _socket.SendToAsync(reply, SocketFlags.None, limitedBroadcast, ct).ConfigureAwait(false);
                    }
                    catch (SocketException)
                    {
                        var directedBroadcast = new IPEndPoint(_subnetBroadcast, _clientPort);
                        await _socket.SendToAsync(reply, SocketFlags.None, directedBroadcast, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    var targetEp = new IPEndPoint(unicastTarget, _clientPort);
                    await _socket.SendToAsync(reply, SocketFlags.None, targetEp, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                // Transient send error; keep responder alive for retries.
            }
        }
    }

    private byte AllocateOrReuseOctetLocked(ulong macKey, IPAddress? requestedIp)
    {
        if (requestedIp != null && IsValidAssignableIpLocked(requestedIp, macKey))
        {
            byte requestedOctet = requestedIp.GetAddressBytes()[3];
            if (requestedOctet >= PoolStartOctet && requestedOctet < PoolStartOctet + PoolSize)
            {
                AssignLeaseLocked(macKey, requestedOctet);
                return requestedOctet;
            }
        }

        if (_macToOctet.TryGetValue(macKey, out byte existing) &&
            existing != _hostBytes[3] &&
            !_declinedOctets.Contains(existing))
        {
            return existing;
        }

        int startOffset = ComputeFnv1aMacOffset(macKey);
        for (int i = 0; i < PoolSize; i++)
        {
            byte candidate = (byte)(PoolStartOctet + ((startOffset + i) % PoolSize));
            if (candidate == _hostBytes[3]) continue;
            if (_declinedOctets.Contains(candidate)) continue;
            if (_octetToMac.TryGetValue(candidate, out ulong owner) && owner != macKey) continue;

            AssignLeaseLocked(macKey, candidate);
            return candidate;
        }

        // Pool exhausted by declined entries: recycle oldest declined check without clobbering active owners.
        for (int i = 0; i < PoolSize; i++)
        {
            byte candidate = (byte)(PoolStartOctet + ((startOffset + i) % PoolSize));
            if (candidate == _hostBytes[3]) continue;
            if (_octetToMac.TryGetValue(candidate, out ulong owner) && owner != macKey) continue;

            _declinedOctets.Remove(candidate);
            AssignLeaseLocked(macKey, candidate);
            return candidate;
        }

        return (byte)(PoolStartOctet + startOffset);
    }

    private void AssignLeaseLocked(ulong macKey, byte octet)
    {
        if (_macToOctet.TryGetValue(macKey, out byte previous) && previous != octet)
        {
            _octetToMac.Remove(previous);
        }

        _macToOctet[macKey] = octet;
        _octetToMac[octet] = macKey;
    }

    private bool IsValidAssignableIpLocked(IPAddress ip, ulong macKey)
    {
        if (!IsInHostSubnet(ip)) return false;
        byte octet = ip.GetAddressBytes()[3];
        if (octet == 0 || octet == 255 || octet == _hostBytes[3]) return false;
        if (_declinedOctets.Contains(octet)) return false;
        if (_octetToMac.TryGetValue(octet, out ulong owner) && owner != macKey) return false;
        return true;
    }

    private bool IsInHostSubnet(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] b = ip.GetAddressBytes();
        return b[0] == _hostBytes[0] && b[1] == _hostBytes[1] && b[2] == _hostBytes[2];
    }

    private static bool TryParseOptions(
        ReadOnlySpan<byte> options,
        out byte messageType,
        out IPAddress? requestedIp,
        out IPAddress? serverId)
    {
        messageType = 0;
        requestedIp = null;
        serverId = null;

        int idx = 0;
        while (idx < options.Length)
        {
            byte code = options[idx++];
            if (code == OptPad) continue;
            if (code == OptEnd) break;
            if (idx >= options.Length) break;

            int len = options[idx++];
            if (idx + len > options.Length) break;

            ReadOnlySpan<byte> value = options.Slice(idx, len);
            idx += len;

            switch (code)
            {
                case OptMessageType when len == 1:
                    messageType = value[0];
                    break;
                case OptRequestedIp when len == 4:
                    requestedIp = new IPAddress(value);
                    break;
                case OptServerId when len == 4:
                    serverId = new IPAddress(value);
                    break;
            }
        }

        return messageType != 0;
    }

    private byte[] BuildReply(
        ReadOnlySpan<byte> request,
        byte replyMessageType,
        IPAddress yiaddr,
        IPAddress siaddr,
        bool includeLeaseOptions,
        bool isInform)
    {
        byte[] reply = new byte[MinReplyLength];
        reply[0] = BootReply;
        reply[1] = HTypeEthernet;
        reply[2] = HLenEthernet;
        reply[3] = 0; // hops

        request.Slice(4, 4).CopyTo(reply.AsSpan(4, 4));     // xid
        request.Slice(10, 2).CopyTo(reply.AsSpan(10, 2));   // flags
        if (isInform)
        {
            request.Slice(12, 4).CopyTo(reply.AsSpan(12, 4)); // ciaddr
        }

        yiaddr.TryWriteBytes(reply.AsSpan(16, 4), out _);   // yiaddr
        siaddr.TryWriteBytes(reply.AsSpan(20, 4), out _);   // siaddr
        request.Slice(24, 4).CopyTo(reply.AsSpan(24, 4));   // giaddr
        request.Slice(28, 16).CopyTo(reply.AsSpan(28, 16)); // chaddr
        MagicCookie.CopyTo(reply.AsSpan(MagicCookieOffset, 4));

        int pos = OptionsOffset;
        reply[pos++] = OptMessageType;
        reply[pos++] = 1;
        reply[pos++] = replyMessageType;

        reply[pos++] = OptServerId;
        reply[pos++] = 4;
        _hostBytes.CopyTo(reply.AsSpan(pos, 4));
        pos += 4;

        if (includeLeaseOptions)
        {
            reply[pos++] = OptLeaseTime;
            reply[pos++] = 4;
            BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(pos, 4), DefaultLeaseSeconds);
            pos += 4;

            reply[pos++] = OptRenewalTime;
            reply[pos++] = 4;
            BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(pos, 4), DefaultLeaseSeconds / 2);
            pos += 4;

            reply[pos++] = OptRebindingTime;
            reply[pos++] = 4;
            BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(pos, 4), (DefaultLeaseSeconds * 7) / 8);
            pos += 4;
        }

        reply[pos++] = OptSubnetMask;
        reply[pos++] = 4;
        reply[pos++] = 255;
        reply[pos++] = 255;
        reply[pos++] = 255;
        reply[pos++] = 0;

        reply[pos++] = OptBroadcastAddress;
        reply[pos++] = 4;
        _subnetBroadcast.TryWriteBytes(reply.AsSpan(pos, 4), out _);
        pos += 4;

        // Intentionally omit Option 3 (Router) and Option 6 (DNS) so clients preserve internet routes.
        reply[pos] = OptEnd;
        return reply;
    }

    private byte[] BuildNak(ReadOnlySpan<byte> request)
    {
        byte[] reply = new byte[MinReplyLength];
        reply[0] = BootReply;
        reply[1] = HTypeEthernet;
        reply[2] = HLenEthernet;
        reply[3] = 0;

        request.Slice(4, 4).CopyTo(reply.AsSpan(4, 4));     // xid
        request.Slice(10, 2).CopyTo(reply.AsSpan(10, 2));   // flags
        request.Slice(24, 4).CopyTo(reply.AsSpan(24, 4));   // giaddr
        request.Slice(28, 16).CopyTo(reply.AsSpan(28, 16)); // chaddr
        MagicCookie.CopyTo(reply.AsSpan(MagicCookieOffset, 4));

        int pos = OptionsOffset;
        reply[pos++] = OptMessageType;
        reply[pos++] = 1;
        reply[pos++] = MsgNak;

        reply[pos++] = OptServerId;
        reply[pos++] = 4;
        _hostBytes.CopyTo(reply.AsSpan(pos, 4));
        pos += 4;

        reply[pos] = OptEnd;
        return reply;
    }

    private static bool TryEncodeMac(ReadOnlySpan<byte> mac, out ulong key)
    {
        bool allZero = true;
        bool allFf = true;
        ulong value = 0;
        for (int i = 0; i < HLenEthernet; i++)
        {
            byte b = mac[i];
            if (b != 0) allZero = false;
            if (b != 0xFF) allFf = false;
            value = (value << 8) | b;
        }

        if (allZero || allFf)
        {
            key = 0;
            return false;
        }

        key = value;
        return true;
    }

    private static int ComputeFnv1aMacOffset(ulong macKey)
    {
        uint hash = 2166136261u;
        for (int shift = 40; shift >= 0; shift -= 8)
        {
            hash ^= (byte)((macKey >> shift) & 0xFF);
            hash *= 16777619u;
        }

        return (int)(hash % PoolSize);
    }

    private static void TryPinWindowsUnicastInterface(Socket socket, IPAddress hostIp)
    {
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                IPInterfaceProperties props = ni.GetIPProperties();
                bool ownsIp = false;
                foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                {
                    if (ua.Address.Equals(hostIp))
                    {
                        ownsIp = true;
                        break;
                    }
                }

                if (!ownsIp) continue;

                IPv4InterfaceProperties? ipv4Props = props.GetIPv4Properties();
                if (ipv4Props is { Index: > 0 })
                {
                    socket.SetSocketOption(
                        SocketOptionLevel.IP,
                        (SocketOptionName)IpUnicastIfSocketOption,
                        IPAddress.HostToNetworkOrder(ipv4Props.Index));
                }
                break;
            }
        }
        catch
        {
            // Best-effort pinning; Windows routing still chooses the matching subnet interface.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try { _cts.Cancel(); } catch { }
        try { _socket.Close(); } catch { }
        try { _socket.Dispose(); } catch { }
        try { _loopTask.Wait(TimeSpan.FromMilliseconds(250)); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}
