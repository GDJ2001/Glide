using System.Net;
using System.Net.Sockets;
using System.Text;
using Glide.Core.Discovery;
using Glide.Core.Pairing;
using Glide.Transport.Discovery;

namespace Glide.Desktop.Network;

public enum DiscoveredHotspotKind
{
    GlideDirectBridge,
    GlidePhoneBridge,
    GlideDesktop,
    GlideWifiDirect,
    AndroidLocalHotspot,
    LikelyPhoneHotspot,
    OtherWifi
}

public sealed record DiscoveredHotspotNetwork(
    string Ssid,
    string Security,
    int SignalPercent,
    string Band = "",
    bool IsConnected = false,
    bool HasSavedProfile = false,
    DiscoveredHotspotKind Kind = DiscoveredHotspotKind.OtherWifi,
    string RadioType = "",
    int Channel = 0)
{
    public bool IsDirectBridge => Kind is DiscoveredHotspotKind.GlideDirectBridge or DiscoveredHotspotKind.GlidePhoneBridge;
    public bool IsQuickConnectEligible => IsDirectBridge;
    public bool IsPhoneHotspot => Kind is DiscoveredHotspotKind.GlidePhoneBridge or DiscoveredHotspotKind.AndroidLocalHotspot or DiscoveredHotspotKind.GlideWifiDirect or DiscoveredHotspotKind.LikelyPhoneHotspot;
    public bool IsGlideHotspot => Kind is DiscoveredHotspotKind.GlideDirectBridge or DiscoveredHotspotKind.GlidePhoneBridge or DiscoveredHotspotKind.GlideDesktop or DiscoveredHotspotKind.GlideWifiDirect or DiscoveredHotspotKind.AndroidLocalHotspot;
    public bool IsRelevantHotspot => IsGlideHotspot || IsPhoneHotspot;
    public int LinkScore => HotspotBandScorer.EvaluateScanCandidate(this).Score;

    public string DisplayLabel =>
        GlideHotspotBridgeCodec.TryParseBridgeSsid(Ssid, out GlideBridgeBeaconInfo bridgeInfo)
            ? bridgeInfo.HostDisplayName
            : Ssid;

    public bool RequiresPassphrase =>
        !IsDirectBridge &&
        !string.Equals(Security, HotspotInvitationCodec.SecurityOpen, StringComparison.Ordinal) &&
        !IsConnected &&
        !HasSavedProfile;

    public string BadgeText => Kind switch
    {
        DiscoveredHotspotKind.GlideDirectBridge => "Hotspot Share · Auto-connect",
        DiscoveredHotspotKind.GlidePhoneBridge => "Glide Phone Hotspot · Quick Connect",
        DiscoveredHotspotKind.GlideDesktop => "Hotspot Share PC",
        DiscoveredHotspotKind.GlideWifiDirect => "Hotspot Share Phone",
        DiscoveredHotspotKind.AndroidLocalHotspot => "Android Hotspot",
        DiscoveredHotspotKind.LikelyPhoneHotspot => "Phone Hotspot",
        _ => "Wi-Fi"
    };

    public string SecurityLabel => Security switch
    {
        HotspotInvitationCodec.SecurityWpa3 => "WPA3",
        HotspotInvitationCodec.SecurityOpen => "Open",
        _ => "WPA2"
    };
}

public enum HotspotDiscoveryPhase
{
    Idle,
    ScanningNetworks,
    NetworksReady,
    JoiningHotspot,
    DiscoveringPeers,
    PeerReady,
    NoPeersFound,
    Error
}

public sealed record HotspotDiscoverySnapshot(
    HotspotDiscoveryPhase Phase,
    IReadOnlyList<DiscoveredHotspotNetwork> Networks,
    IReadOnlyList<DiscoveredPeer> HotspotPeers,
    string? ConnectedSsid,
    string? ConnectedLocalIp,
    string StatusMessage,
    string? Diagnostic,
    DateTimeOffset TimestampUtc,
    string? ConnectedGatewayIp = null,
    bool RequiresPasswordRetry = false,
    string? PasswordRetrySsid = null,
    string? RestoredNetworkMessage = null)
{
    public bool IsConnectedToHotspot =>
        !string.IsNullOrWhiteSpace(ConnectedSsid) &&
        (!string.IsNullOrWhiteSpace(ConnectedLocalIp) ||
         Phase is HotspotDiscoveryPhase.DiscoveringPeers
             or HotspotDiscoveryPhase.PeerReady
             or HotspotDiscoveryPhase.NoPeersFound);

    public static HotspotDiscoverySnapshot Initial { get; } = new(
        Phase: HotspotDiscoveryPhase.Idle,
        Networks: Array.Empty<DiscoveredHotspotNetwork>(),
        HotspotPeers: Array.Empty<DiscoveredPeer>(),
        ConnectedSsid: null,
        ConnectedLocalIp: null,
        StatusMessage: "Scan to find nearby Hotspot Share devices.",
        Diagnostic: null,
        TimestampUtc: DateTimeOffset.MinValue);
}

public interface IDesktopHotspotScanner
{
    Task<IReadOnlyList<DiscoveredHotspotNetwork>> ScanNetworksAsync(CancellationToken cancellationToken = default);
    Task<string?> GetConnectedSsidAsync(CancellationToken cancellationToken = default);
}

public interface IProgressiveHotspotScanner : IDesktopHotspotScanner
{
    Task<IReadOnlyList<DiscoveredHotspotNetwork>?> TryReadCachedNetworksAsync(CancellationToken cancellationToken = default);
}

public static class DesktopHotspotDiscoveryClassifier
{
    private static readonly string[] PhoneHotspotKeywords =
    [
        "iphone", "galaxy", "oppo", "reno", "xiaomi", "redmi", "poco",
        "pixel", "oneplus", "realme", "vivo", "iqoo", "huawei", "honor",
        "nothing phone", "moto ", "motorola", "xperia", "nokia", "infinix",
        "tecno", "androidap", "hotspot", "'s phone", "mobileap"
    ];

    public static DiscoveredHotspotKind ClassifySsid(string? ssid)
    {
        if (string.IsNullOrWhiteSpace(ssid)) return DiscoveredHotspotKind.OtherWifi;

        if (GlideHotspotBridgeCodec.TryParseBridgeSsid(ssid, out GlideBridgeBeaconInfo info))
        {
            return info.HostPlatform == GlideBridgeHostPlatform.Phone
                ? DiscoveredHotspotKind.GlidePhoneBridge
                : DiscoveredHotspotKind.GlideDirectBridge;
        }

        if (ssid.StartsWith("GLIDE-", StringComparison.OrdinalIgnoreCase))
        {
            return DiscoveredHotspotKind.GlideDesktop;
        }

        if (ssid.StartsWith("DIRECT-GL-", StringComparison.OrdinalIgnoreCase) ||
            (ssid.StartsWith("DIRECT-", StringComparison.OrdinalIgnoreCase) &&
             ssid.Contains("GLIDE", StringComparison.OrdinalIgnoreCase)))
        {
            return DiscoveredHotspotKind.GlideWifiDirect;
        }

        if (ssid.StartsWith("AndroidShare_", StringComparison.OrdinalIgnoreCase))
        {
            return DiscoveredHotspotKind.AndroidLocalHotspot;
        }

        foreach (string keyword in PhoneHotspotKeywords)
        {
            if (ssid.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return DiscoveredHotspotKind.LikelyPhoneHotspot;
            }
        }

        return DiscoveredHotspotKind.OtherWifi;
    }

    public static string NormalizeSecurity(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return HotspotInvitationCodec.SecurityOpen;

        string trimmed = raw.Trim();
        if (trimmed.Equals("open", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("--", StringComparison.Ordinal))
        {
            return HotspotInvitationCodec.SecurityOpen;
        }

        if (trimmed.Contains("WPA3", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("SAE", StringComparison.OrdinalIgnoreCase))
        {
            return HotspotInvitationCodec.SecurityWpa3;
        }

        return HotspotInvitationCodec.SecurityWpa2;
    }

    public static IReadOnlyList<DiscoveredHotspotNetwork> NormalizeAndRank(
        IEnumerable<DiscoveredHotspotNetwork> raw,
        string? ownHostedSsid = null,
        string? connectedSsid = null,
        IReadOnlySet<string>? savedProfiles = null)
    {
        ArgumentNullException.ThrowIfNull(raw);

        var bySsid = new Dictionary<string, DiscoveredHotspotNetwork>(StringComparer.Ordinal);
        foreach (DiscoveredHotspotNetwork item in raw)
        {
            if (item is null ||
                string.IsNullOrWhiteSpace(item.Ssid) ||
                item.Ssid.Any(char.IsControl) ||
                Encoding.UTF8.GetByteCount(item.Ssid) > 32)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(ownHostedSsid) &&
                string.Equals(item.Ssid, ownHostedSsid, StringComparison.Ordinal))
            {
                continue;
            }

            string normalizedSecurity = NormalizeSecurity(item.Security);
            int clampedSignal = Math.Clamp(item.SignalPercent, 0, 100);
            string normalizedBand = item.Band?.Trim() ?? string.Empty;
            bool isConnected = item.IsConnected ||
                (!string.IsNullOrEmpty(connectedSsid) &&
                 string.Equals(item.Ssid, connectedSsid, StringComparison.Ordinal));
            bool hasSaved = item.HasSavedProfile ||
                (savedProfiles != null && savedProfiles.Contains(item.Ssid));
            DiscoveredHotspotKind kind = item.Kind != DiscoveredHotspotKind.OtherWifi
                ? item.Kind
                : ClassifySsid(item.Ssid);

            var candidate = new DiscoveredHotspotNetwork(
                Ssid: item.Ssid,
                Security: normalizedSecurity,
                SignalPercent: clampedSignal,
                Band: normalizedBand,
                IsConnected: isConnected,
                HasSavedProfile: hasSaved,
                Kind: kind,
                RadioType: item.RadioType?.Trim() ?? string.Empty,
                Channel: Math.Max(0, item.Channel));

            if (!bySsid.TryGetValue(candidate.Ssid, out DiscoveredHotspotNetwork? existing))
            {
                bySsid[candidate.Ssid] = candidate;
                continue;
            }

            HotspotBandScoreResult existingScore = HotspotBandScorer.EvaluateScanCandidate(existing);
            HotspotBandScoreResult candidateScore = HotspotBandScorer.EvaluateScanCandidate(candidate);
            DiscoveredHotspotNetwork winner = candidateScore.Score > existingScore.Score
                ? candidate
                : candidateScore.Score == existingScore.Score && candidate.SignalPercent > existing.SignalPercent
                    ? candidate
                    : existing;

            bySsid[candidate.Ssid] = winner with
            {
                Security = StrongestSecurity(existing.Security, candidate.Security),
                IsConnected = existing.IsConnected || candidate.IsConnected,
                HasSavedProfile = existing.HasSavedProfile || candidate.HasSavedProfile,
                Kind = existing.Kind != DiscoveredHotspotKind.OtherWifi ? existing.Kind : candidate.Kind,
                Band = !string.IsNullOrWhiteSpace(winner.Band) ? winner.Band : PreferredBand(existing.Band, candidate.Band),
                RadioType = !string.IsNullOrWhiteSpace(winner.RadioType) ? winner.RadioType : (!string.IsNullOrWhiteSpace(existing.RadioType) ? existing.RadioType : candidate.RadioType),
                Channel = winner.Channel > 0 ? winner.Channel : Math.Max(existing.Channel, candidate.Channel)
            };
        }

        return bySsid.Values
            .OrderByDescending(static n => n.IsConnected)
            .ThenByDescending(static n => n.IsDirectBridge)
            .ThenByDescending(static n => n.IsGlideHotspot)
            .ThenByDescending(static n => n.IsPhoneHotspot)
            .ThenByDescending(static n => n.HasSavedProfile)
            .ThenByDescending(static n => n.LinkScore)
            .ThenByDescending(static n => n.SignalPercent)
            .ThenBy(static n => n.Ssid, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string StrongestSecurity(string a, string b)
    {
        static int Rank(string s) => s switch
        {
            HotspotInvitationCodec.SecurityWpa3 => 3,
            HotspotInvitationCodec.SecurityWpa2 => 2,
            _ => 1
        };
        return Rank(a) >= Rank(b) ? a : b;
    }

    private static string PreferredBand(string a, string b)
    {
        static int Rank(string band)
        {
            if (string.IsNullOrWhiteSpace(band)) return 0;
            if (band.Contains("6", StringComparison.Ordinal)) return 3;
            if (band.Contains("5", StringComparison.Ordinal)) return 2;
            if (band.Contains("2.4", StringComparison.Ordinal)) return 1;
            return 0;
        }

        if (Rank(b) > Rank(a)) return b;
        if (!string.IsNullOrWhiteSpace(a)) return a;
        return b;
    }
}

public static class HotspotSubnetMatcher
{
    public static bool IsSameSlash24(string? ipA, string? ipB)
    {
        if (!TryGetIpv4Bytes(ipA, out byte[] a) || !TryGetIpv4Bytes(ipB, out byte[] b))
        {
            return false;
        }

        bool loopA = a[0] == 127;
        bool loopB = b[0] == 127;
        if (loopA || loopB)
        {
            return loopA && loopB;
        }

        if (IsInvalidUnicast(a) || IsInvalidUnicast(b))
        {
            return false;
        }

        return a[0] == b[0] && a[1] == b[1] && a[2] == b[2];
    }

    public static bool IsKnownHotspotSubnet(string? ip)
    {
        if (!TryGetIpv4Bytes(ip, out byte[] b) || IsInvalidUnicast(b))
        {
            return false;
        }

        return (b[0] == 192 && b[1] == 168 && b[2] is 137 or 49 or 43) ||
               (b[0] == 10 && b[1] == 42 && b[2] == 0);
    }

    public static bool MatchesHotspotPeer(DiscoveredPeer peer, string? localHotspotIp) =>
        MatchesHotspotPeer(peer, localHotspotIp, expectedBridgeSessionTag: null, gatewayIp: null);

    public static bool MatchesHotspotPeer(
        DiscoveredPeer peer,
        string? localHotspotIp,
        string? expectedBridgeSessionTag,
        string? gatewayIp = null)
    {
        if (peer == null) return false;

        if (!string.IsNullOrWhiteSpace(expectedBridgeSessionTag) &&
            !string.IsNullOrWhiteSpace(peer.BridgeSessionTag))
        {
            return string.Equals(
                peer.BridgeSessionTag.Trim(),
                expectedBridgeSessionTag.Trim(),
                StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(gatewayIp) &&
            (string.Equals(peer.Host?.Trim(), gatewayIp.Trim(), StringComparison.OrdinalIgnoreCase) ||
             IsSameSlash24(peer.Host, gatewayIp)))
        {
            return true;
        }

        if (TryGetIpv4Bytes(localHotspotIp, out byte[] localBytes) &&
            (localBytes[0] == 127 || !IsInvalidUnicast(localBytes)))
        {
            return IsSameSlash24(peer.Host, localHotspotIp);
        }

        return IsKnownHotspotSubnet(peer.Host);
    }

    private static bool TryGetIpv4Bytes(string? raw, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(raw)) return false;

        if (!IPAddress.TryParse(raw.Trim(), out IPAddress? addr) ||
            addr.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        bytes = addr.GetAddressBytes();
        return bytes.Length == 4;
    }

    private static bool IsInvalidUnicast(byte[] b) =>
        b[0] == 0 ||
        b[0] >= 224 ||
        (b[0] == 169 && b[1] == 254);
}

public sealed class DesktopHotspotDiscoveryService : IDisposable
{
    private static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan DefaultHostWatchInterval = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan DefaultUnicastTimeout = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan DefaultUnicastInterval = TimeSpan.FromMilliseconds(150);

    private readonly IDesktopHotspotService _hotspotService;
    private readonly IDesktopHotspotScanner _scanner;
    private readonly Func<IPAddress?, TimeSpan, CancellationToken, Task<IReadOnlyList<DiscoveredPeer>>> _probePeersAsync;
    private readonly Func<IPAddress, IPAddress, TimeSpan, TimeSpan, CancellationToken, Task<IReadOnlyList<DiscoveredPeer>>>? _probeUnicastPeerAsync;
    private readonly Func<IReadOnlyList<DiscoveredPeer>> _getCurrentPeers;
    private readonly Func<bool> _isRadioQuietRequired;
    private readonly TimeProvider _timeProvider;
    private readonly int _maxPostJoinProbeAttempts;
    private readonly TimeSpan _probeTimeout;
    private readonly TimeSpan _hostWatchInterval;

    private readonly Lock _gate = new();
    private CancellationTokenSource? _activeOpCts;
    private Timer? _hostWatchTimer;
    private string? _watchedHostIp;
    private string? _watchedGatewayIp;
    private string? _activeJoinAttemptSsid;
    private PreviousNetworkSnapshot? _previousNetwork;
    private int _watchTickInFlight;
    private int _disconnectCheckInFlight;
    private int _disposed;

    private HotspotDiscoverySnapshot _snapshot = HotspotDiscoverySnapshot.Initial;

    public DesktopHotspotDiscoveryService(
        IDesktopHotspotService hotspotService,
        IDesktopHotspotScanner scanner,
        Func<IPAddress?, TimeSpan, CancellationToken, Task<IReadOnlyList<DiscoveredPeer>>> probePeersAsync,
        Func<IReadOnlyList<DiscoveredPeer>> getCurrentPeers,
        TimeProvider? timeProvider = null,
        int maxPostJoinProbeAttempts = 4,
        TimeSpan? probeTimeout = null,
        TimeSpan? hostWatchInterval = null,
        Func<IPAddress, IPAddress, TimeSpan, TimeSpan, CancellationToken, Task<IReadOnlyList<DiscoveredPeer>>>? probeUnicastPeerAsync = null,
        Func<bool>? isRadioQuietRequired = null)
    {
        _hotspotService = hotspotService ?? throw new ArgumentNullException(nameof(hotspotService));
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _probePeersAsync = probePeersAsync ?? throw new ArgumentNullException(nameof(probePeersAsync));
        _getCurrentPeers = getCurrentPeers ?? throw new ArgumentNullException(nameof(getCurrentPeers));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxPostJoinProbeAttempts = Math.Max(1, maxPostJoinProbeAttempts);
        _probeTimeout = probeTimeout ?? DefaultProbeTimeout;
        _hostWatchInterval = hostWatchInterval ?? DefaultHostWatchInterval;
        _probeUnicastPeerAsync = probeUnicastPeerAsync;
        _isRadioQuietRequired = isRadioQuietRequired ?? (static () => false);
        if (_hotspotService is IBridgeNetworkEvents netEvents)
        {
            netEvents.NetworkLinkChanged += OnNetworkLinkChanged;
        }
    }

    public event Action<HotspotDiscoverySnapshot>? SnapshotChanged;

    public HotspotDiscoverySnapshot Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    public async Task ScanHotspotsAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        using CancellationTokenSource opCts = BeginExclusiveOperation(cancellationToken);
        CancellationToken opToken = opCts.Token;

        UpdateSnapshot(s => s with
        {
            Phase = HotspotDiscoveryPhase.ScanningNetworks,
            StatusMessage = "Scanning nearby Wi-Fi hotspots...",
            Diagnostic = null,
            TimestampUtc = _timeProvider.GetUtcNow()
        });

        try
        {
            string? ownHostedSsid = _hotspotService.ActiveHost?.Ssid;

            if (_scanner is IProgressiveHotspotScanner progressive)
            {
                try
                {
                    IReadOnlyList<DiscoveredHotspotNetwork>? cached =
                        await progressive.TryReadCachedNetworksAsync(opToken).ConfigureAwait(false);
                    if (cached is { Count: > 0 } && !opToken.IsCancellationRequested)
                    {
                        IReadOnlyList<DiscoveredHotspotNetwork> cachedRanked =
                            DesktopHotspotDiscoveryClassifier.NormalizeAndRank(
                                cached,
                                ownHostedSsid: ownHostedSsid);
                        UpdateSnapshot(s => s with
                        {
                            Phase = HotspotDiscoveryPhase.ScanningNetworks,
                            Networks = cachedRanked,
                            StatusMessage = "Updating nearby Wi-Fi hotspots...",
                            Diagnostic = null,
                            TimestampUtc = _timeProvider.GetUtcNow()
                        });
                    }
                }
                catch (OperationCanceledException) when (opToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Proceed directly to active scan if cache read fails.
                }
            }

            IReadOnlyList<DiscoveredHotspotNetwork> raw =
                await _scanner.ScanNetworksAsync(opToken).ConfigureAwait(false);
            string? connectedSsid = raw.FirstOrDefault(static n => n.IsConnected)?.Ssid;
            if (string.IsNullOrWhiteSpace(connectedSsid))
            {
                connectedSsid = await SafeGetConnectedSsidAsync(opToken).ConfigureAwait(false);
            }

            IReadOnlyList<DiscoveredHotspotNetwork> ranked = DesktopHotspotDiscoveryClassifier.NormalizeAndRank(
                raw,
                ownHostedSsid: ownHostedSsid,
                connectedSsid: connectedSsid);

            string? activeHotspotIp = _hotspotService.ActiveHost?.LocalIpAddress ?? Snapshot.ConnectedLocalIp;
            IReadOnlyList<DiscoveredPeer> peers = FilterAndRankPeers(_getCurrentPeers(), activeHotspotIp);

            int glideCount = ranked.Count(static n => n.IsGlideHotspot);
            int phoneCount = ranked.Count(static n => n.IsPhoneHotspot && !n.IsGlideHotspot);
            string status = (glideCount, phoneCount) switch
            {
                ( > 0, > 0) => $"Found {glideCount} Glide hotspot(s) and {phoneCount} phone hotspot(s) nearby.",
                (1, 0) => "Found 1 Glide hotspot nearby.",
                ( > 1, 0) => $"Found {glideCount} Glide hotspots nearby.",
                (0, 1) => "Found 1 phone hotspot nearby. Tap Connect to join.",
                (0, > 1) => $"Found {phoneCount} phone hotspots nearby. Tap Connect to join.",
                _ => ranked.Count > 0
                    ? "Select a phone or PC hotspot below, or turn on Personal Hotspot on your phone and scan again."
                    : "No Wi-Fi hotspots found yet. Turn on Personal Hotspot on your phone or Start PC Hotspot on the other laptop."
            };

            UpdateSnapshot(s => s with
            {
                Phase = HotspotDiscoveryPhase.NetworksReady,
                Networks = ranked,
                HotspotPeers = peers,
                ConnectedSsid = connectedSsid ?? s.ConnectedSsid,
                StatusMessage = status,
                Diagnostic = null,
                RequiresPasswordRetry = false,
                PasswordRetrySsid = null,
                TimestampUtc = _timeProvider.GetUtcNow()
            });
        }
        catch (OperationCanceledException) when (opToken.IsCancellationRequested)
        {
            // Superseded by a newer scan/join or disposed.
        }
        catch (Exception ex)
        {
            UpdateSnapshot(s => s with
            {
                Phase = HotspotDiscoveryPhase.Error,
                StatusMessage = "Could not scan nearby Wi-Fi hotspots.",
                Diagnostic = ex.Message,
                TimestampUtc = _timeProvider.GetUtcNow()
            });
        }
        finally
        {
            EndExclusiveOperation(opCts);
        }
    }

    public async Task<bool> JoinAndDiscoverAsync(
        DiscoveredHotspotNetwork network,
        string passphrase,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(network);
        if (Volatile.Read(ref _disposed) != 0) return false;

        using CancellationTokenSource opCts = BeginExclusiveOperation(cancellationToken);
        CancellationToken opToken = opCts.Token;
        lock (_gate) _activeJoinAttemptSsid = network.Ssid;

        UpdateSnapshot(s => s with
        {
            Phase = HotspotDiscoveryPhase.JoiningHotspot,
            HotspotPeers = Array.Empty<DiscoveredPeer>(),
            StatusMessage = $"Connecting to '{network.Ssid}'...",
            Diagnostic = null,
            RequiresPasswordRetry = false,
            PasswordRetrySsid = null,
            RestoredNetworkMessage = null,
            TimestampUtc = _timeProvider.GetUtcNow()
        });

        try
        {
            string? priorSsid = await SafeGetConnectedSsidAsync(opToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(priorSsid) &&
                !string.Equals(priorSsid, network.Ssid, StringComparison.Ordinal))
            {
                PreviousNetworkSnapshot? captured = null;
                try { captured = await _hotspotService.CapturePreviousNetworkAsync(opToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (opToken.IsCancellationRequested) { throw; }
                catch { }
                if (captured != null)
                {
                    lock (_gate) _previousNetwork = captured;
                }
            }

            DesktopHotspotJoinResult joinResult = await _hotspotService.JoinHotspotAsync(
                network.Ssid,
                passphrase ?? string.Empty,
                network.Security,
                opToken).ConfigureAwait(false);

            if (!joinResult.Succeeded)
            {
                if (GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(network.Ssid))
                {
                    try
                    {
                        await _hotspotService.CleanupEphemeralProfileAsync(network.Ssid, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch { }
                }

                bool retryPassword = joinResult.RequiresPasswordRetry ||
                    joinResult.Failure?.Code == DirectBridgeFailureCode.WrongCredential;
                UpdateSnapshot(s => s with
                {
                    Phase = HotspotDiscoveryPhase.Error,
                    StatusMessage = joinResult.Message,
                    Diagnostic = joinResult.Message,
                    RequiresPasswordRetry = retryPassword,
                    PasswordRetrySsid = retryPassword ? network.Ssid : null,
                    TimestampUtc = _timeProvider.GetUtcNow()
                });
                return false;
            }

            string? localIpText = joinResult.LocalIpAddress;
            string? gatewayIpText = !string.IsNullOrWhiteSpace(joinResult.GatewayIpAddress)
                ? joinResult.GatewayIpAddress
                : TryDeriveDotOneGateway(localIpText);

            UpdateSnapshot(s => s with
            {
                Phase = HotspotDiscoveryPhase.DiscoveringPeers,
                ConnectedSsid = network.Ssid,
                ConnectedLocalIp = localIpText,
                ConnectedGatewayIp = gatewayIpText,
                Networks = MarkNetworkConnected(s.Networks, network.Ssid),
                StatusMessage = string.IsNullOrWhiteSpace(localIpText)
                    ? $"Connected to '{network.Ssid}'. Searching for Glide..."
                    : $"Connected to '{network.Ssid}' ({localIpText}). Searching for Glide...",
                Diagnostic = null,
                RequiresPasswordRetry = false,
                PasswordRetrySsid = null,
                TimestampUtc = _timeProvider.GetUtcNow()
            });

            IPAddress? localIp = TryParseIpv4(localIpText);
            IPAddress? gatewayIp = TryParseIpv4(gatewayIpText);
            for (int attempt = 0; attempt < _maxPostJoinProbeAttempts; attempt++)
            {
                opToken.ThrowIfCancellationRequested();

                IReadOnlyList<DiscoveredPeer> probed = await ProbeAllAsync(localIp, gatewayIp, opToken)
                    .ConfigureAwait(false);
                IReadOnlyList<DiscoveredPeer> matched = MergeAndFilterPeers(probed, _getCurrentPeers(), localIpText, gatewayIpText);

                if (matched.Count > 0)
                {
                    UpdateSnapshot(s => s with
                    {
                        Phase = HotspotDiscoveryPhase.PeerReady,
                        HotspotPeers = matched,
                        StatusMessage = matched.Count == 1
                            ? $"Found {FriendlyPeerNameFormatter.FormatDisplayName(matched[0].DeviceName)} on '{network.Ssid}'."
                            : $"Found {matched.Count} Glide devices on '{network.Ssid}'.",
                        Diagnostic = null,
                        TimestampUtc = _timeProvider.GetUtcNow()
                    });
                    StartBackgroundHostPeerWatch(localIpText, gatewayIpText);
                    return true;
                }
            }

            StartBackgroundHostPeerWatch(localIpText, gatewayIpText);
            UpdateSnapshot(s => s with
            {
                Phase = HotspotDiscoveryPhase.NoPeersFound,
                HotspotPeers = Array.Empty<DiscoveredPeer>(),
                StatusMessage = $"Connected to '{network.Ssid}'" +
                    (string.IsNullOrWhiteSpace(localIpText) ? "" : $" ({localIpText})") +
                    ", but no Glide device responded yet. Open Glide on your phone or laptop and it will appear automatically.",
                Diagnostic = null,
                TimestampUtc = _timeProvider.GetUtcNow()
            });
            return true;
        }
        catch (OperationCanceledException) when (opToken.IsCancellationRequested)
        {
            if (GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(network.Ssid))
            {
                try
                {
                    await _hotspotService.CleanupEphemeralProfileAsync(network.Ssid, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch { }
            }
            return false;
        }
        catch (Exception ex)
        {
            if (GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(network.Ssid))
            {
                try
                {
                    await _hotspotService.CleanupEphemeralProfileAsync(network.Ssid, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch { }
            }
            UpdateSnapshot(s => s with
            {
                Phase = HotspotDiscoveryPhase.Error,
                StatusMessage = $"Could not connect to '{network.Ssid}': {ex.Message}",
                Diagnostic = ex.Message,
                TimestampUtc = _timeProvider.GetUtcNow()
            });
            return false;
        }
        finally
        {
            lock (_gate)
            {
                if (string.Equals(_activeJoinAttemptSsid, network.Ssid, StringComparison.Ordinal))
                {
                    _activeJoinAttemptSsid = null;
                }
            }
            EndExclusiveOperation(opCts);
        }
    }

    public async Task<IReadOnlyList<DiscoveredPeer>> ProbeConnectedHotspotPeersAsync(
        string? localIpOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return Array.Empty<DiscoveredPeer>();

        string? targetIp = localIpOverride ?? _hotspotService.ActiveHost?.LocalIpAddress ?? Snapshot.ConnectedLocalIp;
        string? gatewayIpText = Snapshot.ConnectedGatewayIp ?? _watchedGatewayIp ?? TryDeriveDotOneGateway(targetIp);
        IPAddress? parsedLocal = TryParseIpv4(targetIp);
        IPAddress? parsedGateway = TryParseIpv4(gatewayIpText);

        IReadOnlyList<DiscoveredPeer> probed;
        try
        {
            probed = await ProbeAllAsync(parsedLocal, parsedGateway, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Snapshot.HotspotPeers;
        }
        catch
        {
            probed = Array.Empty<DiscoveredPeer>();
        }

        IReadOnlyList<DiscoveredPeer> matched = MergeAndFilterPeers(probed, _getCurrentPeers(), targetIp, gatewayIpText);

        UpdateSnapshot(s =>
        {
            HotspotDiscoveryPhase nextPhase = s.Phase is HotspotDiscoveryPhase.DiscoveringPeers or
                HotspotDiscoveryPhase.NoPeersFound or
                HotspotDiscoveryPhase.PeerReady
                ? (matched.Count > 0 ? HotspotDiscoveryPhase.PeerReady : HotspotDiscoveryPhase.NoPeersFound)
                : s.Phase;

            string nextStatus = s.Phase is HotspotDiscoveryPhase.DiscoveringPeers or
                HotspotDiscoveryPhase.NoPeersFound or
                HotspotDiscoveryPhase.PeerReady
                ? (matched.Count > 0
                    ? matched.Count == 1
                        ? $"Found {FriendlyPeerNameFormatter.FormatDisplayName(matched[0].DeviceName)} on this hotspot."
                        : $"Found {matched.Count} Glide devices on this hotspot."
                    : "No Glide devices responded on this hotspot yet.")
                : s.StatusMessage;

            return s with
            {
                Phase = nextPhase,
                HotspotPeers = matched,
                ConnectedLocalIp = _hotspotService.IsHosting && string.IsNullOrWhiteSpace(s.ConnectedSsid)
                    ? s.ConnectedLocalIp
                    : (targetIp ?? s.ConnectedLocalIp),
                ConnectedGatewayIp = gatewayIpText ?? s.ConnectedGatewayIp,
                StatusMessage = nextStatus,
                TimestampUtc = _timeProvider.GetUtcNow()
            };
        });

        return matched;
    }

    public async Task<bool> DetectAlreadyConnectedHotspotAsync(
        string? localIp,
        string? gatewayIp,
        string? connectedSsid,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            string.IsNullOrWhiteSpace(connectedSsid) ||
            string.IsNullOrWhiteSpace(localIp))
        {
            return false;
        }

        bool isLikelyHotspot =
            DesktopHotspotDiscoveryClassifier.ClassifySsid(connectedSsid) != DiscoveredHotspotKind.OtherWifi ||
            HotspotSubnetMatcher.IsKnownHotspotSubnet(localIp) ||
            HotspotSubnetMatcher.IsKnownHotspotSubnet(gatewayIp);
        string? effectiveGw = !string.IsNullOrWhiteSpace(gatewayIp) ? gatewayIp : TryDeriveDotOneGateway(localIp);
        IPAddress? parsedLocal = TryParseIpv4(localIp);
        IPAddress? parsedGw = TryParseIpv4(effectiveGw);
        if (parsedLocal == null || parsedGw == null)
        {
            return false;
        }
        // Only probe private RFC1918 IPv4 interfaces (covers Android 12-17 randomized 10.x.x.x SoftAP
        // subnets with custom SSIDs as well as classic 192.168.43.x / 192.168.49.x / 192.168.137.x).
        if (!isLikelyHotspot && !IsPrivateIpv4(parsedLocal))
        {
            return false;
        }

        IReadOnlyList<DiscoveredPeer> probed;
        try
        {
            probed = _probeUnicastPeerAsync != null
                ? await _probeUnicastPeerAsync(parsedLocal, parsedGw, DefaultUnicastTimeout, DefaultUnicastInterval, cancellationToken).ConfigureAwait(false)
                : await _probePeersAsync(parsedLocal, _probeTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            return false;
        }

        IReadOnlyList<DiscoveredPeer> matched = MergeAndFilterPeers(probed, _getCurrentPeers(), localIp, effectiveGw);
        if (matched.Count == 0)
        {
            return false;
        }

        UpdateSnapshot(s => s with
        {
            Phase = HotspotDiscoveryPhase.PeerReady,
            ConnectedSsid = connectedSsid,
            ConnectedLocalIp = localIp,
            ConnectedGatewayIp = effectiveGw,
            HotspotPeers = matched,
            Networks = MarkNetworkConnected(s.Networks, connectedSsid),
            StatusMessage = matched.Count == 1
                ? $"Found {FriendlyPeerNameFormatter.FormatDisplayName(matched[0].DeviceName)} on '{connectedSsid}'."
                : $"Found {matched.Count} Glide devices on '{connectedSsid}'.",
            Diagnostic = null,
            TimestampUtc = _timeProvider.GetUtcNow()
        });
        StartBackgroundHostPeerWatch(localIp, effectiveGw);
        return true;
    }

    /// <summary>
    /// Adopts a hotspot that was joined externally (for example via a BLE GATT
    /// <c>glide://hotspot/v1#</c> invitation) into the discovery state machine so the UI
    /// tracks the connected SSID, watches for peers, and handles teardown cleanly.
    /// </summary>
    public async Task AdoptJoinedHotspotAsync(
        string ssid,
        string? localIp = null,
        string? gatewayIp = null,
        string? statusMessage = null,
        CancellationToken cancellationToken = default,
        PreviousNetworkSnapshot? previousNetwork = null)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(ssid))
        {
            return;
        }

        if (previousNetwork != null && !GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(previousNetwork.Ssid ?? previousNetwork.ProfileOrUuid))
        {
            lock (_gate) _previousNetwork ??= previousNetwork;
        }

        string? effectiveLocalIp = !string.IsNullOrWhiteSpace(localIp) ? localIp : Snapshot.ConnectedLocalIp;
        string? effectiveGw = !string.IsNullOrWhiteSpace(gatewayIp)
            ? gatewayIp
            : TryDeriveDotOneGateway(effectiveLocalIp);

        UpdateSnapshot(s => s with
        {
            Phase = HotspotDiscoveryPhase.DiscoveringPeers,
            ConnectedSsid = ssid,
            ConnectedLocalIp = effectiveLocalIp,
            ConnectedGatewayIp = effectiveGw,
            Networks = MarkNetworkConnected(s.Networks, ssid),
            StatusMessage = string.IsNullOrWhiteSpace(statusMessage)
                ? $"Connected to '{ssid}'."
                : statusMessage,
            Diagnostic = null,
            RequiresPasswordRetry = false,
            PasswordRetrySsid = null,
            TimestampUtc = _timeProvider.GetUtcNow()
        });

        if (!string.IsNullOrWhiteSpace(effectiveLocalIp))
        {
            StartBackgroundHostPeerWatch(effectiveLocalIp, effectiveGw);
            await ProbeConnectedHotspotPeersAsync(effectiveLocalIp, cancellationToken).ConfigureAwait(false);
        }
    }

    public void CancelActiveOperation(string? statusMessage = "Cancelled.")
    {
        CancellationTokenSource? op;
        string? attemptSsid;
        lock (_gate)
        {
            op = _activeOpCts;
            _activeOpCts = null;
            attemptSsid = _activeJoinAttemptSsid;
            _activeJoinAttemptSsid = null;
        }
        try { op?.Cancel(); } catch { }
        StopBackgroundHostPeerWatch();

        if (!string.IsNullOrWhiteSpace(attemptSsid) &&
            GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(attemptSsid))
        {
            _ = Task.Run(async () =>
            {
                try { await _hotspotService.CleanupEphemeralProfileAsync(attemptSsid, CancellationToken.None).ConfigureAwait(false); }
                catch { }
            });
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            UpdateSnapshot(s => s.Phase is HotspotDiscoveryPhase.ScanningNetworks
                or HotspotDiscoveryPhase.JoiningHotspot
                or HotspotDiscoveryPhase.DiscoveringPeers
                ? s with
                {
                    Phase = s.Networks.Count > 0 ? HotspotDiscoveryPhase.NetworksReady : HotspotDiscoveryPhase.Idle,
                    StatusMessage = string.IsNullOrWhiteSpace(statusMessage) ? "Cancelled." : statusMessage,
                    Diagnostic = null,
                    RequiresPasswordRetry = false,
                    PasswordRetrySsid = null,
                    TimestampUtc = _timeProvider.GetUtcNow()
                }
                : s);
        }
    }

    public async Task DisconnectHotspotAsync(CancellationToken cancellationToken = default)
    {
        CancelActiveOperation("Disconnecting...");
        string? activeSsid = Snapshot.ConnectedSsid;
        PreviousNetworkSnapshot? toRestore;
        lock (_gate)
        {
            toRestore = _previousNetwork;
            _previousNetwork = null;
        }

        UpdateSnapshot(s => s with
        {
            Phase = s.Networks.Count > 0 ? HotspotDiscoveryPhase.NetworksReady : HotspotDiscoveryPhase.Idle,
            ConnectedSsid = null,
            ConnectedLocalIp = null,
            ConnectedGatewayIp = null,
            HotspotPeers = Array.Empty<DiscoveredPeer>(),
            Networks = s.Networks.Select(static n => n with { IsConnected = false }).ToList(),
            StatusMessage = "Disconnected from hotspot.",
            RestoredNetworkMessage = null,
            RequiresPasswordRetry = false,
            PasswordRetrySsid = null,
            TimestampUtc = _timeProvider.GetUtcNow()
        });

        if (!string.IsNullOrWhiteSpace(activeSsid) &&
            GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(activeSsid))
        {
            try
            {
                await _hotspotService.CleanupEphemeralProfileAsync(activeSsid, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Best-effort cleanup of ephemeral Hotspot Share profile.
            }
        }

        string? restoredMessage = null;
        if (toRestore != null)
        {
            try
            {
                (bool ok, string msg) = await _hotspotService.RestorePreviousNetworkAsync(toRestore, cancellationToken)
                    .ConfigureAwait(false);
                restoredMessage = ok ? msg : $"Disconnected from hotspot. ({msg})";
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                restoredMessage = $"Disconnected from hotspot. ({ex.Message})";
            }
        }

        if (restoredMessage != null && Volatile.Read(ref _disposed) == 0)
        {
            UpdateSnapshot(s => s with
            {
                StatusMessage = restoredMessage,
                RestoredNetworkMessage = restoredMessage,
                TimestampUtc = _timeProvider.GetUtcNow()
            });
        }
    }

    public void StartBackgroundHostPeerWatch(string? hostLocalIp, string? gatewayIp = null)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _watchedHostIp = hostLocalIp;
            _watchedGatewayIp = gatewayIp ?? TryDeriveDotOneGateway(hostLocalIp);
            _hostWatchTimer ??= new Timer(
                static state => ((DesktopHotspotDiscoveryService)state!).OnWatchTick(),
                this,
                TimeSpan.FromMilliseconds(400),
                _hostWatchInterval);
            _hostWatchTimer.Change(TimeSpan.FromMilliseconds(400), _hostWatchInterval);
        }
    }

    public void StopBackgroundHostPeerWatch()
    {
        lock (_gate)
        {
            _watchedHostIp = null;
            _watchedGatewayIp = null;
            _hostWatchTimer?.Dispose();
            _hostWatchTimer = null;
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            UpdateSnapshot(s => string.IsNullOrWhiteSpace(s.ConnectedSsid) &&
                                (s.HotspotPeers.Count > 0 || !string.IsNullOrWhiteSpace(s.ConnectedLocalIp))
                ? s with
                {
                    HotspotPeers = Array.Empty<DiscoveredPeer>(),
                    ConnectedLocalIp = null,
                    ConnectedGatewayIp = null,
                    TimestampUtc = _timeProvider.GetUtcNow()
                }
                : s);
        }
    }

    public void NotifyDiscoverySnapshot(DiscoverySnapshot discoverySnapshot)
    {
        ArgumentNullException.ThrowIfNull(discoverySnapshot);
        if (Volatile.Read(ref _disposed) != 0) return;

        string? activeIp;
        string? activeGw;
        bool isActiveHotspot;
        lock (_gate)
        {
            activeIp = _hotspotService.ActiveHost?.LocalIpAddress ?? _snapshot.ConnectedLocalIp ?? _watchedHostIp;
            activeGw = _snapshot.ConnectedGatewayIp ?? _watchedGatewayIp ?? TryDeriveDotOneGateway(activeIp);
            isActiveHotspot = _hotspotService.IsHosting ||
                !string.IsNullOrWhiteSpace(_snapshot.ConnectedLocalIp) ||
                !string.IsNullOrWhiteSpace(_watchedHostIp);
        }

        if (!isActiveHotspot) return;

        IReadOnlyList<DiscoveredPeer> matched = FilterAndRankPeers(discoverySnapshot.Peers, activeIp, activeGw);
        UpdateSnapshot(s =>
        {
            if (PeerListsEqual(s.HotspotPeers, matched)) return s;

            HotspotDiscoveryPhase nextPhase = s.Phase is HotspotDiscoveryPhase.DiscoveringPeers or
                HotspotDiscoveryPhase.NoPeersFound or
                HotspotDiscoveryPhase.PeerReady
                ? (matched.Count > 0 ? HotspotDiscoveryPhase.PeerReady : HotspotDiscoveryPhase.NoPeersFound)
                : s.Phase;

            return s with
            {
                Phase = nextPhase,
                HotspotPeers = matched,
                TimestampUtc = _timeProvider.GetUtcNow()
            };
        });
    }

    private void OnWatchTick()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (_isRadioQuietRequired()) return;
        if (Interlocked.CompareExchange(ref _watchTickInFlight, 1, 0) != 0) return;

        string? hostIp;
        lock (_gate)
        {
            hostIp = _hotspotService.ActiveHost?.LocalIpAddress ?? _watchedHostIp;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (!_hotspotService.IsHosting && !string.IsNullOrWhiteSpace(Snapshot.ConnectedSsid))
                {
                    if (await CheckUnexpectedHotspotDisconnectAsync(allowNullSsidDisconnect: false).ConfigureAwait(false))
                    {
                        return;
                    }
                }
                await ProbeConnectedHotspotPeersAsync(hostIp, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort host watch tick.
            }
            finally
            {
                Interlocked.Exchange(ref _watchTickInFlight, 0);
            }
        });
    }

    private void OnNetworkLinkChanged()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (_hotspotService.IsHosting || string.IsNullOrWhiteSpace(Snapshot.ConnectedSsid)) return;
        if (Interlocked.CompareExchange(ref _disconnectCheckInFlight, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1_200).ConfigureAwait(false);
                if (Volatile.Read(ref _disposed) != 0) return;
                await CheckUnexpectedHotspotDisconnectAsync(allowNullSsidDisconnect: true).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort disconnect check.
            }
            finally
            {
                Interlocked.Exchange(ref _disconnectCheckInFlight, 0);
            }
        });
    }

    private async Task<bool> CheckUnexpectedHotspotDisconnectAsync(bool allowNullSsidDisconnect)
    {
        if (Volatile.Read(ref _disposed) != 0 || _hotspotService.IsHosting)
        {
            return false;
        }

        string? connectedSsid = Snapshot.ConnectedSsid;
        if (string.IsNullOrWhiteSpace(connectedSsid))
        {
            return false;
        }

        string? liveSsid = await SafeGetConnectedSsidAsync(CancellationToken.None).ConfigureAwait(false);
        bool disconnected =
            (!string.IsNullOrWhiteSpace(liveSsid) && !string.Equals(liveSsid, connectedSsid, StringComparison.Ordinal)) ||
            (allowNullSsidDisconnect && string.IsNullOrWhiteSpace(liveSsid));
        if (!disconnected)
        {
            return false;
        }

        StopBackgroundHostPeerWatch();
        lock (_gate)
        {
            if (_previousNetwork != null &&
                !string.IsNullOrWhiteSpace(liveSsid) &&
                string.Equals(liveSsid, _previousNetwork.Ssid, StringComparison.Ordinal))
            {
                _previousNetwork = null;
            }
        }

        UpdateSnapshot(s => s with
        {
            Phase = s.Networks.Count > 0 ? HotspotDiscoveryPhase.NetworksReady : HotspotDiscoveryPhase.Idle,
            ConnectedSsid = null,
            ConnectedLocalIp = null,
            ConnectedGatewayIp = null,
            HotspotPeers = Array.Empty<DiscoveredPeer>(),
            Networks = s.Networks.Select(n => n with
            {
                IsConnected = !string.IsNullOrWhiteSpace(liveSsid) &&
                              string.Equals(n.Ssid, liveSsid, StringComparison.Ordinal)
            }).ToList(),
            StatusMessage = $"Hotspot '{connectedSsid}' disconnected.",
            Diagnostic = null,
            RequiresPasswordRetry = false,
            PasswordRetrySsid = null,
            TimestampUtc = _timeProvider.GetUtcNow()
        });

        if (GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(connectedSsid))
        {
            try
            {
                await _hotspotService.CleanupEphemeralProfileAsync(connectedSsid, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup of ephemeral Hotspot Share profile.
            }
        }

        return true;
    }

    private async Task<string?> SafeGetConnectedSsidAsync(CancellationToken ct)
    {
        try
        {
            return await _scanner.GetConnectedSsidAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private CancellationTokenSource BeginExclusiveOperation(CancellationToken external)
    {
        var next = CancellationTokenSource.CreateLinkedTokenSource(external);
        CancellationTokenSource? previous;
        lock (_gate)
        {
            previous = _activeOpCts;
            _activeOpCts = next;
        }
        try { previous?.Cancel(); } catch { }
        return next;
    }

    private void EndExclusiveOperation(CancellationTokenSource completed)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_activeOpCts, completed))
            {
                _activeOpCts = null;
            }
        }
    }

    private void UpdateSnapshot(Func<HotspotDiscoverySnapshot, HotspotDiscoverySnapshot> transform)
    {
        HotspotDiscoverySnapshot next;
        lock (_gate)
        {
            next = transform(_snapshot);
            if (Equals(next, _snapshot)) return;
            _snapshot = next;
        }

        SnapshotChanged?.Invoke(next);
    }

    private static IReadOnlyList<DiscoveredHotspotNetwork> MarkNetworkConnected(
        IReadOnlyList<DiscoveredHotspotNetwork> existing,
        string connectedSsid)
    {
        if (existing.Count == 0) return existing;

        return existing.Select(n => n with
        {
            IsConnected = string.Equals(n.Ssid, connectedSsid, StringComparison.Ordinal)
        }).ToList();
    }

    private async Task<IReadOnlyList<DiscoveredPeer>> ProbeAllAsync(
        IPAddress? localIp,
        IPAddress? gatewayIp,
        CancellationToken ct)
    {
        var results = new List<DiscoveredPeer>();
        IReadOnlyList<DiscoveredPeer> broadcast = await _probePeersAsync(localIp, _probeTimeout, ct)
            .ConfigureAwait(false);
        if (broadcast.Count > 0) results.AddRange(broadcast);

        if (_probeUnicastPeerAsync != null && localIp != null)
        {
            var targets = new List<IPAddress>(2);
            if (gatewayIp != null && !gatewayIp.Equals(localIp))
            {
                targets.Add(gatewayIp);
            }
            IPAddress? dotOne = TryParseIpv4(TryDeriveDotOneGateway(localIp.ToString()));
            if (dotOne != null && !dotOne.Equals(localIp) && !targets.Contains(dotOne))
            {
                targets.Add(dotOne);
            }

            foreach (IPAddress target in targets)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    IReadOnlyList<DiscoveredPeer> unicast = await _probeUnicastPeerAsync(
                        localIp, target, DefaultUnicastTimeout, DefaultUnicastInterval, ct).ConfigureAwait(false);
                    if (unicast.Count > 0) results.AddRange(unicast);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Best-effort unicast gateway probe.
                }
            }
        }

        return results;
    }

    private static string? TryDeriveDotOneGateway(string? localIpText)
    {
        IPAddress? ip = TryParseIpv4(localIpText);
        if (ip == null) return null;
        byte[] b = ip.GetAddressBytes();
        if (b[0] == 127 || b[0] == 0 || b[0] >= 224 || (b[0] == 169 && b[1] == 254)) return null;
        if (b[3] == 1) return null;
        return $"{b[0]}.{b[1]}.{b[2]}.1";
    }

    private static IReadOnlyList<DiscoveredPeer> MergeAndFilterPeers(
        IEnumerable<DiscoveredPeer> probed,
        IEnumerable<DiscoveredPeer> cached,
        string? localHotspotIp,
        string? gatewayIp = null)
    {
        var merged = new Dictionary<string, DiscoveredPeer>(StringComparer.OrdinalIgnoreCase);
        foreach (DiscoveredPeer peer in cached)
        {
            if (peer != null)
            {
                merged[$"{peer.Host}:{peer.Port}"] = peer;
            }
        }
        foreach (DiscoveredPeer peer in probed)
        {
            if (peer != null)
            {
                merged[$"{peer.Host}:{peer.Port}"] = peer;
            }
        }
        return FilterAndRankPeers(merged.Values, localHotspotIp, gatewayIp);
    }

    private static IReadOnlyList<DiscoveredPeer> FilterAndRankPeers(
        IEnumerable<DiscoveredPeer> peers,
        string? localHotspotIp,
        string? gatewayIp = null)
    {
        return peers
            .Where(p => HotspotSubnetMatcher.MatchesHotspotPeer(p, localHotspotIp, expectedBridgeSessionTag: null, gatewayIp))
            .OrderByDescending(static p => string.Equals(p.DeviceType, LanDiscoveryConstants.DeviceTypeDesktop, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(static p => p.IsPairReady)
            .ThenByDescending(static p => p.SupportsTrustedReconnect)
            .ThenBy(static p => p.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool PeerListsEqual(IReadOnlyList<DiscoveredPeer> a, IReadOnlyList<DiscoveredPeer> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    private static IPAddress? TryParseIpv4(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return IPAddress.TryParse(text.Trim(), out IPAddress? ip) &&
               ip.AddressFamily == AddressFamily.InterNetwork
            ? ip
            : null;
    }

    private static bool IsPrivateIpv4(IPAddress ip)
    {
        byte[] b = ip.GetAddressBytes();
        return b[0] == 10 ||
               (b[0] == 172 && b[1] is >= 16 and <= 31) ||
               (b[0] == 192 && b[1] == 168);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        if (_hotspotService is IBridgeNetworkEvents netEvents)
        {
            netEvents.NetworkLinkChanged -= OnNetworkLinkChanged;
        }

        StopBackgroundHostPeerWatch();
        CancellationTokenSource? op;
        string? ephemeral;
        PreviousNetworkSnapshot? prev;
        lock (_gate)
        {
            op = _activeOpCts;
            _activeOpCts = null;
            ephemeral = _activeJoinAttemptSsid ?? _snapshot.ConnectedSsid;
            _activeJoinAttemptSsid = null;
            prev = _previousNetwork;
            _previousNetwork = null;
        }
        try { op?.Cancel(); } catch { }
        op?.Dispose();

        if (!string.IsNullOrWhiteSpace(ephemeral) &&
            GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(ephemeral))
        {
            try
            {
                _ = Task.Run(async () =>
                {
                    try { await _hotspotService.CleanupEphemeralProfileAsync(ephemeral, CancellationToken.None).ConfigureAwait(false); }
                    catch { }
                    if (prev != null)
                    {
                        try { _ = await _hotspotService.RestorePreviousNetworkAsync(prev, CancellationToken.None).ConfigureAwait(false); }
                        catch { }
                    }
                }).Wait(TimeSpan.FromSeconds(2));
            }
            catch { }
        }
    }
}
