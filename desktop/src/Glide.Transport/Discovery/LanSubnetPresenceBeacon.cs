using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace Glide.Transport.Discovery;

/// <summary>
/// Lightweight on-link UDP presence beacon and unicast/broadcast prober on UDP port 45848.
/// Matches Android's <c>LanSubnetPresenceBeacon</c> wire format byte-for-byte so Desktop &lt;-&gt; Phone
/// Hotspot and Desktop &lt;-&gt; Desktop Hotspot topologies discover reliably even when multicast mDNS
/// (224.0.0.251:5353) is dropped by SoftAP firmware or Windows Public firewall rules.
///
/// Security invariants:
/// - Advertises only the public <c>_glide._tcp</c> TXT fields (<c>v, tv, q, p, dn, dt, pair, tr</c>)
///   and TCP listener port; never transmits secrets, SPKI pins, tokens, or trust state.
/// - Validates responder/querier IPv4 addresses against active local subnets (rejects loopback
///   in production, link-local 169.254.0.0/16, multicast, and off-link sources).
/// </summary>
public sealed class LanSubnetPresenceBeacon : IDisposable
{
    public const int DefaultBeaconPort = 45848;
    public const int DefaultMaxPacketBytes = 768;
    public static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan EarlyCollectMin = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(280);

    private static readonly byte[] QueryBytes = "GLIDE_UDP_Q1\n"u8.ToArray();
    private static readonly byte[] ResponsePrefixBytes = "GLIDE_UDP_R1\n"u8.ToArray();

    private readonly int _beaconPort;
    private readonly bool _allowLoopbackForTesting;
    private readonly Lock _lock = new();

    private UdpClient? _responderClient;
    private CancellationTokenSource? _responderCts;
    private Task? _responderTask;
    private byte[]? _advertisedPayload;
    private string? _bridgeSessionTag;
    private string? _lastDeviceName;
    private int _lastTcpPort;
    private string? _lastPresenceId;
    private bool _lastPairReady;
    private bool _lastTrustedReconnect = true;
    private bool _disposed;

    public LanSubnetPresenceBeacon(
        int beaconPort = DefaultBeaconPort,
        bool allowLoopbackForTesting = false)
    {
        if (beaconPort is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(beaconPort));
        }

        _beaconPort = beaconPort;
        _allowLoopbackForTesting = allowLoopbackForTesting;
    }

    public int ActiveResponderPort
    {
        get
        {
            lock (_lock)
            {
                return (_responderClient?.Client.LocalEndPoint as IPEndPoint)?.Port ?? -1;
            }
        }
    }

    public void StartAdvertising(
        string deviceName,
        int tcpPort,
        string presenceId,
        bool pairReady = false,
        bool trustedReconnectSupported = true,
        string? bridgeSessionTag = null)
    {
        if (tcpPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(tcpPort));
        }
        if (!LanDiscoveryConstants.IsValidPresenceId(presenceId))
        {
            throw new ArgumentException("Presence id must be 32 lowercase hex characters.", nameof(presenceId));
        }

        string? validatedTag = NormalizeBridgeSessionTag(bridgeSessionTag ?? _bridgeSessionTag);
        byte[] payload = EncodeResponse(
            tcpPort,
            deviceName,
            presenceId,
            pairReady: pairReady,
            trustedReconnectSupported: trustedReconnectSupported,
            bridgeSessionTag: validatedTag);

        lock (_lock)
        {
            if (_disposed) return;

            _lastDeviceName = deviceName;
            _lastTcpPort = tcpPort;
            _lastPresenceId = presenceId;
            _lastPairReady = pairReady;
            _lastTrustedReconnect = trustedReconnectSupported;
            if (bridgeSessionTag != null)
            {
                _bridgeSessionTag = validatedTag;
            }

            if (_responderClient != null && _responderTask != null && !_responderTask.IsCompleted)
            {
                Volatile.Write(ref _advertisedPayload, payload);
                return;
            }

            StopAdvertisingLocked();
            Volatile.Write(ref _advertisedPayload, payload);

            try
            {
                var client = new UdpClient(AddressFamily.InterNetwork);
                client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                client.ExclusiveAddressUse = false;
                client.EnableBroadcast = true;
                client.Client.Bind(new IPEndPoint(
                    _allowLoopbackForTesting ? IPAddress.Loopback : IPAddress.Any,
                    _beaconPort));

                var cts = new CancellationTokenSource();
                _responderClient = client;
                _responderCts = cts;
                _responderTask = Task.Run(() => ResponderLoopAsync(client, cts.Token), cts.Token);
            }
            catch
            {
                // Port unavailable in constrained environment; mDNS or explicit address remains active.
                StopAdvertisingLocked();
            }
        }
    }

    public void StopAdvertising()
    {
        lock (_lock)
        {
            StopAdvertisingLocked();
        }
    }

    private void StopAdvertisingLocked()
    {
        Volatile.Write(ref _advertisedPayload, null);
        try { _responderCts?.Cancel(); } catch { }
        try { _responderClient?.Dispose(); } catch { }
        _responderClient = null;
        _responderCts?.Dispose();
        _responderCts = null;
        _responderTask = null;
    }

    private async Task ResponderLoopAsync(UdpClient client, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult received = await client.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                if (!IsQueryPacket(received.Buffer)) continue;

                byte[]? payload = Volatile.Read(ref _advertisedPayload);
                if (payload == null) continue;

                if (received.RemoteEndPoint.Port is < 1 or > 65535) continue;
                if (!IsValidPeerAddress(received.RemoteEndPoint.Address, out _)) continue;

                await client.SendAsync(payload, received.RemoteEndPoint, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (cancellationToken.IsCancellationRequested) break;
                try { await Task.Delay(100, cancellationToken).ConfigureAwait(false); }
                catch { break; }
            }
        }
    }

    public void SetBridgeSessionTag(string? sessionTag)
    {
        string? normalized = NormalizeBridgeSessionTag(sessionTag);
        lock (_lock)
        {
            if (_disposed) return;
            _bridgeSessionTag = normalized;
            if (_responderClient != null &&
                _responderTask != null &&
                !_responderTask.IsCompleted &&
                _lastDeviceName != null &&
                _lastPresenceId != null &&
                _lastTcpPort is >= 1 and <= 65535)
            {
                byte[] payload = EncodeResponse(
                    _lastTcpPort,
                    _lastDeviceName,
                    _lastPresenceId,
                    pairReady: _lastPairReady,
                    trustedReconnectSupported: _lastTrustedReconnect,
                    bridgeSessionTag: _bridgeSessionTag);
                Volatile.Write(ref _advertisedPayload, payload);
            }
        }
    }

    public static bool IsNeighborInArpTable(IPAddress target)
    {
        if (target == null || target.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }
        IReadOnlyList<IPAddress> neighbors = ReadOsArpNeighbors();
        for (int i = 0; i < neighbors.Count; i++)
        {
            if (neighbors[i].Equals(target))
            {
                return true;
            }
        }
        return false;
    }

    public async Task<IReadOnlyList<DiscoveredPeer>> ProbeUnicastAsync(
        IPAddress localInterfaceAddress,
        IPAddress targetAddress,
        TimeSpan timeout,
        TimeSpan? interval = null,
        int? targetPortOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(localInterfaceAddress);
        ArgumentNullException.ThrowIfNull(targetAddress);
        if (Volatile.Read(ref _disposed)) return Array.Empty<DiscoveredPeer>();
        if (localInterfaceAddress.AddressFamily != AddressFamily.InterNetwork ||
            targetAddress.AddressFamily != AddressFamily.InterNetwork)
        {
            return Array.Empty<DiscoveredPeer>();
        }

        int targetPort = targetPortOverride ?? (_beaconPort > 0 ? _beaconPort : DefaultBeaconPort);
        if (targetPort is < 1 or > 65535)
        {
            return Array.Empty<DiscoveredPeer>();
        }

        List<LocalSubnetInfo> localSubnets = CollectLocalSubnets();
        HashSet<IPAddress> ownAddresses = localSubnets.Select(static s => s.Address).ToHashSet();

        UdpClient? client = null;
        Task<UdpReceiveResult>? rxTask = null;
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            client = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = false };
            try
            {
                client.Client.Bind(new IPEndPoint(localInterfaceAddress, 0));
            }
            catch
            {
                client.Dispose();
                client = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = false };
                client.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
            }

            long sendIntervalMs = Math.Max(50L, (long)(interval ?? TimeSpan.FromMilliseconds(150)).TotalMilliseconds);
            long deadlineMs = Environment.TickCount64 + Math.Max(150L, (long)timeout.TotalMilliseconds);
            long nextSendMs = 0;
            var endpoint = new IPEndPoint(targetAddress, targetPort);
            var discovered = new Dictionary<string, DiscoveredPeer>(StringComparer.OrdinalIgnoreCase);

            while (!probeCts.IsCancellationRequested)
            {
                long nowMs = Environment.TickCount64;
                if (nowMs >= deadlineMs) break;

                if (nowMs >= nextSendMs)
                {
                    try
                    {
                        await client.SendAsync(QueryBytes, endpoint, probeCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Transient send error while link settles; keep retrying until deadline.
                    }
                    nextSendMs = nowMs + sendIntervalMs;
                }

                long remainingMs = deadlineMs - Environment.TickCount64;
                if (remainingMs <= 0) break;
                long waitMs = Math.Min(sendIntervalMs, remainingMs);

                rxTask ??= client.ReceiveAsync(probeCts.Token).AsTask();
                Task delayTask = Task.Delay(TimeSpan.FromMilliseconds(waitMs), probeCts.Token);
                Task completed;
                try
                {
                    completed = await Task.WhenAny(rxTask, delayTask).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (ReferenceEquals(completed, rxTask))
                {
                    Task<UdpReceiveResult> done = rxTask;
                    rxTask = null;
                    try
                    {
                        UdpReceiveResult res = await done.ConfigureAwait(false);
                        if (IsValidPeerAddress(res.RemoteEndPoint.Address, ownAddresses, localSubnets) &&
                            TryDecodeResponse(res.Buffer, res.RemoteEndPoint.Address, out DiscoveredPeer? peer) &&
                            peer != null)
                        {
                            discovered[$"{peer.Host}:{peer.Port}"] = peer;
                            return discovered.Values.ToList();
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Ignore malformed or transient replies.
                    }
                }
            }

            return discovered.Values.ToList();
        }
        finally
        {
            probeCts.Cancel();
            try { client?.Dispose(); } catch { }
            if (rxTask is not null)
            {
                _ = rxTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }
    }

    public Task<IReadOnlyList<DiscoveredPeer>> ProbeOnceAsync(
        TimeSpan? timeout = null,
        int? targetPortOverride = null,
        CancellationToken cancellationToken = default) =>
        ProbeInternalAsync(
            localInterfaceFilter: null,
            timeout: timeout,
            targetPortOverride: targetPortOverride,
            cancellationToken: cancellationToken);

    public Task<IReadOnlyList<DiscoveredPeer>> ProbeSubnetAsync(
        IPAddress localInterfaceAddress,
        TimeSpan? timeout = null,
        int? targetPortOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(localInterfaceAddress);
        return ProbeInternalAsync(
            localInterfaceFilter: localInterfaceAddress,
            timeout: timeout,
            targetPortOverride: targetPortOverride,
            cancellationToken: cancellationToken);
    }

    private async Task<IReadOnlyList<DiscoveredPeer>> ProbeInternalAsync(
        IPAddress? localInterfaceFilter,
        TimeSpan? timeout,
        int? targetPortOverride,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed)) return Array.Empty<DiscoveredPeer>();

        List<LocalSubnetInfo> allSubnets = CollectLocalSubnets();
        HashSet<IPAddress> ownAddresses = allSubnets.Select(static s => s.Address).ToHashSet();
        List<LocalSubnetInfo> localSubnets = localInterfaceFilter == null
            ? allSubnets
            : allSubnets.Where(s => s.Address.Equals(localInterfaceFilter) || s.Matches(localInterfaceFilter)).ToList();

        if (localSubnets.Count == 0)
        {
            return Array.Empty<DiscoveredPeer>();
        }

        int targetPort = targetPortOverride ?? (_beaconPort > 0 ? _beaconPort : DefaultBeaconPort);
        if (targetPort is < 1 or > 65535)
        {
            return Array.Empty<DiscoveredPeer>();
        }

        IReadOnlyList<IPAddress> arpNeighbors = _allowLoopbackForTesting
            ? Array.Empty<IPAddress>()
            : ReadOsArpNeighbors();

        var socketEntries = new List<(UdpClient Client, List<IPAddress> Targets)>();
        Task<UdpReceiveResult>?[]? activeReceives = null;
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        try
        {
            if (_allowLoopbackForTesting)
            {
                var loopbackTargets = new List<IPAddress> { IPAddress.Loopback };
                var client = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
                client.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                socketEntries.Add((client, loopbackTargets));
            }
            else
            {
                foreach (LocalSubnetInfo subnet in localSubnets)
                {
                    List<IPAddress> subnetTargets = CollectProbeTargetsForSubnet(subnet, ownAddresses, arpNeighbors);
                    if (subnetTargets.Count == 0) continue;

                    UdpClient? boundClient = null;
                    try
                    {
                        boundClient = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
                        boundClient.Client.Bind(new IPEndPoint(subnet.Address, 0));
                        socketEntries.Add((boundClient, subnetTargets));
                        boundClient = null;
                    }
                    catch
                    {
                        boundClient?.Dispose();
                    }
                }

                if (socketEntries.Count == 0)
                {
                    List<IPAddress> mergedTargets = CollectProbeTargets(localSubnets, ownAddresses, arpNeighbors);
                    if (mergedTargets.Count > 0)
                    {
                        var fallbackClient = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
                        fallbackClient.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
                        socketEntries.Add((fallbackClient, mergedTargets));
                    }
                }
            }

            if (socketEntries.Count == 0)
            {
                return Array.Empty<DiscoveredPeer>();
            }

            TimeSpan effectiveTimeout = timeout ?? DefaultProbeTimeout;
            var discovered = new Dictionary<string, DiscoveredPeer>(StringComparer.OrdinalIgnoreCase);

            long startedMs = Environment.TickCount64;
            long deadlineMs = startedMs + Math.Max(150L, (long)effectiveTimeout.TotalMilliseconds);
            long nextSendMs = 0;

            activeReceives = new Task<UdpReceiveResult>?[socketEntries.Count];

            while (!probeCts.IsCancellationRequested)
            {
                long nowMs = Environment.TickCount64;
                if (nowMs >= deadlineMs) break;

                if (nowMs >= nextSendMs)
                {
                    foreach ((UdpClient client, List<IPAddress> targets) in socketEntries)
                    {
                        foreach (IPAddress target in targets)
                        {
                            try
                            {
                                await client.SendAsync(
                                    QueryBytes,
                                    new IPEndPoint(target, targetPort),
                                    probeCts.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch
                            {
                                // Individual interface / broadcast target may be unreachable.
                            }
                        }
                    }

                    nextSendMs = nowMs + (long)RetryInterval.TotalMilliseconds;
                }

                long remainingMs = deadlineMs - Environment.TickCount64;
                if (remainingMs <= 0) break;

                long waitSliceMs = discovered.Count > 0 &&
                    Environment.TickCount64 - startedMs >= (long)EarlyCollectMin.TotalMilliseconds
                    ? Math.Min(100L, remainingMs)
                    : Math.Min(150L, remainingMs);

                var tasksToWait = new List<Task>(socketEntries.Count + 1);
                for (int i = 0; i < socketEntries.Count; i++)
                {
                    activeReceives[i] ??= socketEntries[i].Client.ReceiveAsync(probeCts.Token).AsTask();
                    tasksToWait.Add(activeReceives[i]!);
                }
                Task delayTask = Task.Delay(TimeSpan.FromMilliseconds(waitSliceMs), probeCts.Token);
                tasksToWait.Add(delayTask);

                Task completed;
                try
                {
                    completed = await Task.WhenAny(tasksToWait).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (ReferenceEquals(completed, delayTask))
                {
                    if (discovered.Count > 0 &&
                        Environment.TickCount64 - startedMs >= (long)EarlyCollectMin.TotalMilliseconds)
                    {
                        break;
                    }
                    continue;
                }

                for (int i = 0; i < activeReceives.Length; i++)
                {
                    Task<UdpReceiveResult>? rxTask = activeReceives[i];
                    if (rxTask == null || !rxTask.IsCompleted) continue;

                    activeReceives[i] = null;
                    try
                    {
                        UdpReceiveResult result = await rxTask.ConfigureAwait(false);
                        if (IsValidPeerAddress(result.RemoteEndPoint.Address, ownAddresses, localSubnets) &&
                            TryDecodeResponse(
                                result.Buffer,
                                result.RemoteEndPoint.Address,
                                out DiscoveredPeer? peer) &&
                            peer != null)
                        {
                            discovered[$"{peer.Host}:{peer.Port}"] = peer;
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Ignore malformed or transient socket errors while collecting replies.
                    }
                }
            }

            return discovered.Values.ToList();
        }
        finally
        {
            probeCts.Cancel();
            foreach ((UdpClient client, _) in socketEntries)
            {
                try { client.Dispose(); } catch { }
            }
            if (activeReceives != null)
            {
                foreach (Task<UdpReceiveResult>? rx in activeReceives)
                {
                    if (rx is not null)
                    {
                        _ = rx.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    }
                }
            }
        }
    }

    public static byte[] EncodeResponse(
        int tcpPort,
        string deviceName,
        string presenceId,
        bool pairReady = false,
        bool trustedReconnectSupported = true,
        string deviceType = LanDiscoveryConstants.DeviceTypeDesktop,
        string? bridgeSessionTag = null)
    {
        if (tcpPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(tcpPort));
        }
        if (!LanDiscoveryConstants.IsValidPresenceId(presenceId))
        {
            throw new ArgumentException("Presence id must be 32 lowercase hex characters.", nameof(presenceId));
        }

        string normalizedName = LanDiscoveryConstants.NormalizeDeviceName(deviceName);
        string safeDeviceType = LanDiscoveryConstants.IsValidDeviceType(deviceType)
            ? deviceType
            : LanDiscoveryConstants.DeviceTypeDesktop;

        using var ms = new MemoryStream(256);
        byte[] header = Encoding.ASCII.GetBytes($"GLIDE_UDP_R1\n{tcpPort}\n");
        ms.Write(header);

        void WriteAttr(string key, string val)
        {
            byte[] keyBytes = Encoding.ASCII.GetBytes(key);
            byte[] valBytes = Encoding.UTF8.GetBytes(val);
            int entryLen = keyBytes.Length + 1 + valBytes.Length;
            if (entryLen > byte.MaxValue)
            {
                throw new InvalidOperationException($"TXT attribute '{key}' exceeds 255 bytes.");
            }
            ms.WriteByte((byte)entryLen);
            ms.Write(keyBytes);
            ms.WriteByte((byte)'=');
            ms.Write(valBytes);
        }

        WriteAttr("v", "1");
        WriteAttr("tv", "1");
        WriteAttr("q", "1");
        WriteAttr("p", presenceId);
        WriteAttr("dn", normalizedName);
        WriteAttr("dt", safeDeviceType);
        if (pairReady)
        {
            WriteAttr("pair", "1");
        }
        if (trustedReconnectSupported)
        {
            WriteAttr("tr", "1");
        }
        string? normalizedTag = NormalizeBridgeSessionTag(bridgeSessionTag);
        if (!string.IsNullOrEmpty(normalizedTag))
        {
            WriteAttr("br", normalizedTag);
        }

        byte[] bytes = ms.ToArray();
        if (bytes.Length > DefaultMaxPacketBytes)
        {
            throw new InvalidOperationException($"Encoded UDP presence payload exceeds {DefaultMaxPacketBytes} bytes.");
        }
        return bytes;
    }

    public static bool TryDecodeResponse(
        byte[] buffer,
        IPAddress senderAddress,
        out DiscoveredPeer? peer)
    {
        peer = null;
        if (buffer == null || buffer.Length <= ResponsePrefixBytes.Length || buffer.Length > DefaultMaxPacketBytes)
        {
            return false;
        }
        if (senderAddress.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        if (!buffer.AsSpan(0, ResponsePrefixBytes.Length).SequenceEqual(ResponsePrefixBytes))
        {
            return false;
        }

        int newlineIdx = -1;
        int limit = Math.Min(buffer.Length, ResponsePrefixBytes.Length + 10);
        for (int i = ResponsePrefixBytes.Length; i < limit; i++)
        {
            if (buffer[i] == (byte)'\n')
            {
                newlineIdx = i;
                break;
            }
        }
        if (newlineIdx <= ResponsePrefixBytes.Length)
        {
            return false;
        }

        string portStr = Encoding.ASCII.GetString(buffer, ResponsePrefixBytes.Length, newlineIdx - ResponsePrefixBytes.Length);
        if (!int.TryParse(portStr, out int tcpPort) || tcpPort is < 1 or > 65535)
        {
            return false;
        }

        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        int cursor = newlineIdx + 1;
        while (cursor < buffer.Length)
        {
            int entryLen = buffer[cursor++];
            if (entryLen <= 0 || cursor + entryLen > buffer.Length)
            {
                return false;
            }

            int eqOffset = -1;
            for (int j = 0; j < entryLen; j++)
            {
                if (buffer[cursor + j] == (byte)'=')
                {
                    eqOffset = j;
                    break;
                }
            }
            if (eqOffset <= 0)
            {
                return false;
            }

            string key = Encoding.ASCII.GetString(buffer, cursor, eqOffset);
            string val = Encoding.UTF8.GetString(buffer, cursor + eqOffset + 1, entryLen - eqOffset - 1);
            if (!attributes.TryAdd(key, val))
            {
                return false;
            }

            cursor += entryLen;
        }

        if (!MdnsDiscoveryService.IsCompatibleAvailabilityRecord(attributes))
        {
            return false;
        }

        bool isPairReady = attributes.TryGetValue("pair", out string? pairVal) && pairVal == "1";
        bool supportsTrusted = attributes.TryGetValue("tr", out string? trVal) && trVal == "1";
        if (!isPairReady && !supportsTrusted)
        {
            return false;
        }

        string? bridgeSessionTag = null;
        if (attributes.TryGetValue("br", out string? rawBr))
        {
            bridgeSessionTag = NormalizeBridgeSessionTag(rawBr);
        }

        string deviceType = attributes.GetValueOrDefault("dt", LanDiscoveryConstants.DeviceTypeUnknown);
        peer = new DiscoveredPeer(
            DeviceName: attributes["dn"],
            Host: senderAddress.ToString(),
            Port: tcpPort,
            PresenceId: attributes["p"],
            DeviceType: deviceType,
            IsPairReady: isPairReady,
            SupportsTrustedReconnect: supportsTrusted,
            BridgeSessionTag: bridgeSessionTag);
        return true;
    }

    private static string? NormalizeBridgeSessionTag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        if (trimmed.Length is < 1 or > 16) return null;
        foreach (char ch in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '-') return null;
        }
        return trimmed;
    }

    public static bool IsQueryPacket(byte[] buffer)
    {
        if (buffer == null || buffer.Length < QueryBytes.Length || buffer.Length > 64)
        {
            return false;
        }
        return buffer.AsSpan(0, QueryBytes.Length).SequenceEqual(QueryBytes);
    }

    private bool IsValidPeerAddress(IPAddress addr, out List<LocalSubnetInfo> localSubnets)
    {
        localSubnets = CollectLocalSubnets();
        HashSet<IPAddress> ownAddresses = localSubnets.Select(static s => s.Address).ToHashSet();
        return IsValidPeerAddress(addr, ownAddresses, localSubnets);
    }

    private bool IsValidPeerAddress(
        IPAddress addr,
        HashSet<IPAddress> ownAddresses,
        List<LocalSubnetInfo> localSubnets)
    {
        if (addr.AddressFamily != AddressFamily.InterNetwork) return false;
        if (addr.Equals(IPAddress.Any) || addr.Equals(IPAddress.Broadcast)) return false;

        if (_allowLoopbackForTesting && IPAddress.IsLoopback(addr))
        {
            return true;
        }
        if (IPAddress.IsLoopback(addr)) return false;
        if (ownAddresses.Contains(addr)) return false;

        byte[] b = addr.GetAddressBytes();
        if (b[0] == 169 && b[1] == 254) return false;

        bool isRfc1918OrCgnat =
            b[0] == 10 ||
            (b[0] == 172 && b[1] is >= 16 and <= 31) ||
            (b[0] == 192 && b[1] == 168) ||
            (b[0] == 100 && b[1] is >= 64 and <= 127);

        if (!isRfc1918OrCgnat) return false;
        return localSubnets.Count == 0 || localSubnets.Any(s => s.Matches(addr));
    }

    private List<LocalSubnetInfo> CollectLocalSubnets()
    {
        var list = new List<LocalSubnetInfo>();
        if (_allowLoopbackForTesting)
        {
            list.Add(new LocalSubnetInfo(
                IPAddress.Loopback,
                IPAddress.Parse("255.0.0.0"),
                8,
                Array.Empty<IPAddress>()));
            return list;
        }

        try
        {
            foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up) continue;
                if (adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                IPInterfaceProperties ipProps;
                try { ipProps = adapter.GetIPProperties(); }
                catch { continue; }

                var gateways = new List<IPAddress>();
                try
                {
                    foreach (GatewayIPAddressInformation gw in ipProps.GatewayAddresses)
                    {
                        if (gw?.Address != null &&
                            gw.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !IPAddress.IsLoopback(gw.Address) &&
                            !gw.Address.Equals(IPAddress.Any))
                        {
                            gateways.Add(gw.Address);
                        }
                    }
                    if (!OperatingSystem.IsMacOS())
                    {
                        foreach (IPAddress dhcp in ipProps.DhcpServerAddresses)
                        {
                            if (dhcp.AddressFamily == AddressFamily.InterNetwork &&
                                !IPAddress.IsLoopback(dhcp) &&
                                !dhcp.Equals(IPAddress.Any))
                            {
                                gateways.Add(dhcp);
                            }
                        }
                    }
                }
                catch { }

                try
                {
                    foreach (UnicastIPAddressInformation u in ipProps.UnicastAddresses)
                    {
                        IPAddress addr = u.Address;
                        if (addr.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (IPAddress.IsLoopback(addr) || addr.Equals(IPAddress.Any)) continue;
                        byte[] b = addr.GetAddressBytes();
                        if (b[0] == 169 && b[1] == 254) continue;

                        int prefix = u.PrefixLength is >= 1 and <= 32 ? u.PrefixLength : 24;
                        IPAddress mask = u.IPv4Mask ?? PrefixToMask(prefix);
                        list.Add(new LocalSubnetInfo(addr, mask, prefix, gateways));
                    }
                }
                catch { }
            }
        }
        catch { }

        return list;
    }

    private static List<IPAddress> CollectProbeTargets(
        List<LocalSubnetInfo> localSubnets,
        HashSet<IPAddress> ownAddresses,
        IReadOnlyList<IPAddress> arpNeighbors)
    {
        var targets = new HashSet<IPAddress>();
        foreach (LocalSubnetInfo subnet in localSubnets)
        {
            foreach (IPAddress target in CollectProbeTargetsForSubnet(subnet, ownAddresses, arpNeighbors))
            {
                targets.Add(target);
            }
        }
        return targets.ToList();
    }

    private static List<IPAddress> CollectProbeTargetsForSubnet(
        LocalSubnetInfo subnet,
        HashSet<IPAddress> ownAddresses,
        IReadOnlyList<IPAddress> arpNeighbors)
    {
        var targets = new HashSet<IPAddress>();

        foreach (IPAddress gw in subnet.Gateways)
        {
            if (!ownAddresses.Contains(gw))
            {
                targets.Add(gw);
            }
        }

        if (subnet.PrefixLength is >= 16 and <= 30)
        {
            uint ip = ToUInt32(subnet.Address);
            uint mask = ToUInt32(subnet.Mask);
            uint broadcast = ip | ~mask;
            IPAddress bcastAddr = FromUInt32(broadcast);
            if (!ownAddresses.Contains(bcastAddr))
            {
                targets.Add(bcastAddr);
            }

            uint dotOne = (ip & mask) | 1u;
            IPAddress dotOneAddr = FromUInt32(dotOne);
            if (!ownAddresses.Contains(dotOneAddr))
            {
                targets.Add(dotOneAddr);
            }
        }

        foreach (IPAddress neighbor in arpNeighbors)
        {
            if (!ownAddresses.Contains(neighbor) && subnet.Matches(neighbor))
            {
                targets.Add(neighbor);
            }
        }

        return targets.ToList();
    }

    private static IReadOnlyList<IPAddress> ReadOsArpNeighbors()
    {
        if (OperatingSystem.IsWindows())
        {
            return ReadWindowsArpNeighbors();
        }
        if (OperatingSystem.IsLinux())
        {
            return ReadLinuxArpNeighbors();
        }
        return Array.Empty<IPAddress>();
    }

    private static IReadOnlyList<IPAddress> ReadLinuxArpNeighbors()
    {
        var result = new List<IPAddress>();
        try
        {
            const string arpPath = "/proc/net/arp";
            if (!File.Exists(arpPath)) return result;
            foreach (string line in File.ReadLines(arpPath))
            {
                string[] cols = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (cols.Length >= 4 &&
                    cols[3] != "00:00:00:00:00:00" &&
                    cols[3].Contains(':') &&
                    IPAddress.TryParse(cols[0], out IPAddress? ip) &&
                    ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    result.Add(ip);
                }
            }
        }
        catch { }
        return result;
    }

    private static IReadOnlyList<IPAddress> ReadWindowsArpNeighbors()
    {
        var result = new List<IPAddress>();
        try
        {
            int bytesNeeded = 0;
            int rc = GetIpNetTable(IntPtr.Zero, ref bytesNeeded, false);
            if (rc != 122 || bytesNeeded <= 0 || bytesNeeded > 4 * 1024 * 1024) // ERROR_INSUFFICIENT_BUFFER
            {
                return result;
            }

            IntPtr buffer = Marshal.AllocHGlobal(bytesNeeded);
            try
            {
                rc = GetIpNetTable(buffer, ref bytesNeeded, false);
                if (rc != 0) return result;

                int entryCount = Marshal.ReadInt32(buffer);
                IntPtr rowPtr = IntPtr.Add(buffer, 4);
                int rowSize = Marshal.SizeOf<MibIpNetRow>();
                int maxEntries = Math.Max(0, (bytesNeeded - 4) / rowSize);
                int boundedCount = Math.Min(entryCount, maxEntries);

                for (int i = 0; i < boundedCount; i++)
                {
                    MibIpNetRow row = Marshal.PtrToStructure<MibIpNetRow>(IntPtr.Add(rowPtr, i * rowSize));
                    // 3 = Dynamic, 4 = Static
                    if (row.dwType is 3 or 4 && row.dwAddr != 0)
                    {
                        var ip = new IPAddress(row.dwAddr);
                        if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                        {
                            result.Add(ip);
                        }
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch { }
        return result;
    }

    [DllImport("iphlpapi.dll", SetLastError = false)]
    private static extern int GetIpNetTable(IntPtr pIpNetTable, ref int pdwSize, bool bOrder);

    [StructLayout(LayoutKind.Sequential)]
    private struct MibIpNetRow
    {
        public uint dwIndex;
        public uint dwPhysAddrLen;
        public byte bPhysAddr0, bPhysAddr1, bPhysAddr2, bPhysAddr3, bPhysAddr4, bPhysAddr5, bPhysAddr6, bPhysAddr7;
        public uint dwAddr;
        public uint dwType;
    }

    private static IPAddress PrefixToMask(int prefixLength)
    {
        uint mask = prefixLength <= 0 ? 0u : uint.MaxValue << (32 - Math.Clamp(prefixLength, 1, 32));
        return FromUInt32(mask);
    }

    private static uint ToUInt32(IPAddress address)
    {
        byte[] b = address.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    private static IPAddress FromUInt32(uint value) =>
        new([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);

    private sealed record LocalSubnetInfo(
        IPAddress Address,
        IPAddress Mask,
        int PrefixLength,
        IReadOnlyList<IPAddress> Gateways)
    {
        public bool Matches(IPAddress candidate) =>
            (ToUInt32(Address) & ToUInt32(Mask)) == (ToUInt32(candidate) & ToUInt32(Mask));
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            StopAdvertisingLocked();
        }
    }
}
