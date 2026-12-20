using System.Net;
using System.Net.Sockets;
using Glide.Core.Pairing;
using Glide.Transport.Discovery;

namespace Glide.Desktop.Network;

public enum DirectBridgePhase
{
    Idle,
    StartingHost,
    HostingWaitingForPeer,
    ScanningBridges,
    BridgesFound,
    ConnectingBridge,
    HandshakingPeer,
    BridgedWaitingForGlide,
    Bridged,
    NoBridgesFound,
    Error
}

public sealed record DirectBridgeCandidate(
    DiscoveredHotspotNetwork Network,
    string HostDisplayName,
    string SessionNonce);

public sealed record DirectBridgeSnapshot(
    DirectBridgePhase Phase,
    bool IsHosting,
    string? ActiveBridgeSsid,
    string? ActiveHostDisplayName,
    string? ActiveLocalIp,
    IReadOnlyList<DirectBridgeCandidate> Candidates,
    IReadOnlyList<DiscoveredPeer> BridgedPeers,
    string StatusMessage,
    string? Diagnostic,
    DateTimeOffset TimestampUtc,
    HotspotBandPreference BandPreference = HotspotBandPreference.SmartAuto5GhzPriority,
    string? ActiveBand = null,
    HotspotActiveLinkTelemetry? ActiveLinkTelemetry = null,
    HotspotBandScoreResult? ActiveLinkScore = null,
    bool AutoDownshiftedTo24Ghz = false)
{
    public static DirectBridgeSnapshot Initial { get; } = new(
        Phase: DirectBridgePhase.Idle,
        IsHosting: false,
        ActiveBridgeSsid: null,
        ActiveHostDisplayName: null,
        ActiveLocalIp: null,
        Candidates: Array.Empty<DirectBridgeCandidate>(),
        BridgedPeers: Array.Empty<DiscoveredPeer>(),
        StatusMessage: "Start a routerless Direct Bridge between two laptops with zero Wi-Fi passwords.",
        Diagnostic: null,
        TimestampUtc: DateTimeOffset.MinValue);

    public bool IsBusy =>
        Phase is DirectBridgePhase.StartingHost or
                 DirectBridgePhase.ScanningBridges or
                 DirectBridgePhase.ConnectingBridge or
                 DirectBridgePhase.HandshakingPeer;

    public bool IsActive =>
        IsHosting ||
        !string.IsNullOrWhiteSpace(ActiveBridgeSsid) ||
        Phase is DirectBridgePhase.StartingHost or
                 DirectBridgePhase.HostingWaitingForPeer or
                 DirectBridgePhase.ConnectingBridge or
                 DirectBridgePhase.HandshakingPeer or
                 DirectBridgePhase.BridgedWaitingForGlide or
                 DirectBridgePhase.Bridged;
}

/// <summary>
/// Zero-password laptop-to-laptop offline hotspot bridge orchestrator.
/// Pairs structured <c>GLIDE-BR1-&lt;Nonce4&gt;-&lt;HostSlug&gt;</c> beacons with HMAC-SHA256
/// derived Layer-2 WPA2 keys and aggressive UDP port 45848 subnet handshakes.
/// </summary>
public sealed class DesktopDirectBridgeService : IDisposable
{
    private static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan DefaultHostWatchInterval = TimeSpan.FromMilliseconds(2000);

    private readonly IDesktopHotspotService _hotspotService;
    private readonly IDesktopHotspotScanner _scanner;
    private readonly Func<IPAddress?, TimeSpan, CancellationToken, Task<IReadOnlyList<DiscoveredPeer>>> _probePeersAsync;
    private readonly Func<IReadOnlyList<DiscoveredPeer>> _getCurrentPeers;
    private readonly Func<bool> _isTransferBusy;
    private readonly TimeProvider _timeProvider;
    private readonly int _maxHandshakeAttempts;
    private readonly TimeSpan _probeTimeout;
    private readonly TimeSpan _hostWatchInterval;

    private readonly Lock _gate = new();
    private CancellationTokenSource? _activeOpCts;
    private Timer? _hostWatchTimer;
    private int _watchTickInFlight;
    private string? _activeEphemeralProfileSsid;
    private HotspotBandPreference _bandPreference = HotspotBandPreference.SmartAuto5GhzPriority;
    private readonly List<HotspotBandScoreResult> _recentLinkScores = [];
    private bool _alreadyDownshiftedThisSession;
    private int _disposed;

    private DirectBridgeSnapshot _snapshot = DirectBridgeSnapshot.Initial;

    public DesktopDirectBridgeService(
        IDesktopHotspotService hotspotService,
        IDesktopHotspotScanner scanner,
        Func<IPAddress?, TimeSpan, CancellationToken, Task<IReadOnlyList<DiscoveredPeer>>> probePeersAsync,
        Func<IReadOnlyList<DiscoveredPeer>> getCurrentPeers,
        TimeProvider? timeProvider = null,
        int maxHandshakeAttempts = 6,
        TimeSpan? probeTimeout = null,
        TimeSpan? hostWatchInterval = null,
        Func<bool>? isTransferBusy = null)
    {
        _hotspotService = hotspotService ?? throw new ArgumentNullException(nameof(hotspotService));
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _probePeersAsync = probePeersAsync ?? throw new ArgumentNullException(nameof(probePeersAsync));
        _getCurrentPeers = getCurrentPeers ?? throw new ArgumentNullException(nameof(getCurrentPeers));
        _isTransferBusy = isTransferBusy ?? (static () => false);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxHandshakeAttempts = Math.Max(1, maxHandshakeAttempts);
        _probeTimeout = probeTimeout ?? DefaultProbeTimeout;
        _hostWatchInterval = hostWatchInterval ?? DefaultHostWatchInterval;
    }

    public HotspotBandPreference BandPreference
    {
        get { lock (_gate) return _bandPreference; }
        set
        {
            lock (_gate) _bandPreference = value;
            UpdateSnapshot(s => s with { BandPreference = value });
        }
    }

    public event Action<DirectBridgeSnapshot>? SnapshotChanged;

    public DirectBridgeSnapshot Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    public Task<DesktopHotspotHostInfo?> StartHostingBridgeAsync(
        string? hostDeviceName,
        CancellationToken cancellationToken = default) =>
        StartHostingBridgeAsync(hostDeviceName, BandPreference, cancellationToken);

    public async Task<DesktopHotspotHostInfo?> StartHostingBridgeAsync(
        string? hostDeviceName,
        HotspotBandPreference bandPreference,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return null;

        using CancellationTokenSource opCts = BeginExclusiveOperation(cancellationToken);
        CancellationToken opToken = opCts.Token;

        lock (_gate)
        {
            _bandPreference = bandPreference;
            _recentLinkScores.Clear();
            _alreadyDownshiftedThisSession = bandPreference == HotspotBandPreference.TwoPointFourGhzLongRange;
        }

        GlideBridgeCredentials credentials = GlideHotspotBridgeCodec.CreateSessionCredentials(hostDeviceName);

        UpdateSnapshot(s => s with
        {
            Phase = DirectBridgePhase.StartingHost,
            IsHosting = false,
            ActiveBridgeSsid = credentials.Ssid,
            ActiveHostDisplayName = credentials.HostDisplayName,
            ActiveLocalIp = null,
            Candidates = Array.Empty<DirectBridgeCandidate>(),
            BridgedPeers = Array.Empty<DiscoveredPeer>(),
            BandPreference = bandPreference,
            ActiveBand = null,
            ActiveLinkTelemetry = null,
            ActiveLinkScore = null,
            AutoDownshiftedTo24Ghz = bandPreference == HotspotBandPreference.TwoPointFourGhzLongRange && s.AutoDownshiftedTo24Ghz,
            StatusMessage = $"Starting Direct Bridge as '{credentials.HostDisplayName}'...",
            Diagnostic = null,
            TimestampUtc = _timeProvider.GetUtcNow()
        });

        try
        {
            DesktopHotspotHostInfo hostInfo = await _hotspotService.StartBridgeHostAsync(
                credentials.Ssid,
                credentials.Passphrase,
                bandPreference,
                opToken).ConfigureAwait(false);

            HotspotActiveLinkTelemetry? telemetry = await SafeGetTelemetryAsync(opToken).ConfigureAwait(false);
            HotspotBandScoreResult? score = telemetry != null ? HotspotBandScorer.EvaluateActiveLink(telemetry) : null;
            string activeBand = !string.IsNullOrWhiteSpace(hostInfo.ActiveBand) && !string.Equals(hostInfo.ActiveBand, "Auto", StringComparison.OrdinalIgnoreCase)
                ? hostInfo.ActiveBand
                : telemetry?.Band ?? "Auto";

            IReadOnlyList<DiscoveredPeer> initialPeers =
                FilterAndRankPeers(_getCurrentPeers(), hostInfo.LocalIpAddress);

            string ipSuffix = string.IsNullOrWhiteSpace(hostInfo.LocalIpAddress)
                ? string.Empty
                : $" ({hostInfo.LocalIpAddress})";
            string bandSuffix = !string.IsNullOrWhiteSpace(activeBand) && !string.Equals(activeBand, "Auto", StringComparison.OrdinalIgnoreCase)
                ? $" on {activeBand}"
                : string.Empty;
            string fallbackSuffix = string.IsNullOrWhiteSpace(hostInfo.FallbackReason)
                ? string.Empty
                : $" ({hostInfo.FallbackReason})";

            UpdateSnapshot(s => s with
            {
                Phase = initialPeers.Count > 0
                    ? DirectBridgePhase.Bridged
                    : DirectBridgePhase.HostingWaitingForPeer,
                IsHosting = true,
                ActiveBridgeSsid = hostInfo.Ssid,
                ActiveHostDisplayName = credentials.HostDisplayName,
                ActiveLocalIp = hostInfo.LocalIpAddress,
                Candidates = Array.Empty<DirectBridgeCandidate>(),
                BridgedPeers = initialPeers,
                BandPreference = bandPreference,
                ActiveBand = activeBand,
                ActiveLinkTelemetry = telemetry,
                ActiveLinkScore = score,
                AutoDownshiftedTo24Ghz = !string.IsNullOrWhiteSpace(hostInfo.FallbackReason) || s.AutoDownshiftedTo24Ghz,
                StatusMessage = initialPeers.Count > 0
                    ? $"Bridged with {initialPeers[0].DeviceName}{bandSuffix}{ipSuffix}."
                    : $"Bridge ready as '{credentials.HostDisplayName}'{bandSuffix}{ipSuffix}{fallbackSuffix}. Click 'Join Direct Bridge' on the other laptop.",
                Diagnostic = null,
                TimestampUtc = _timeProvider.GetUtcNow()
            });

            StartBridgeWatchTimer();
            return hostInfo;
        }
        catch (OperationCanceledException) when (opToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            StopBridgeWatchTimer();
            UpdateSnapshot(s => s with
            {
                Phase = DirectBridgePhase.Error,
                IsHosting = false,
                StatusMessage = $"Could not start Direct Bridge: {ex.Message}",
                Diagnostic = ex.Message,
                TimestampUtc = _timeProvider.GetUtcNow()
            });
            return null;
        }
        finally
        {
            EndExclusiveOperation(opCts);
        }
    }

    public async Task<bool> FindAndAutoBridgeAsync(
        bool autoConnectSingleBridge = true,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;

        using CancellationTokenSource opCts = BeginExclusiveOperation(cancellationToken);
        CancellationToken opToken = opCts.Token;

        UpdateSnapshot(s => s with
        {
            Phase = DirectBridgePhase.ScanningBridges,
            Candidates = Array.Empty<DirectBridgeCandidate>(),
            StatusMessage = "Scanning for nearby Glide Direct Bridges...",
            Diagnostic = null,
            TimestampUtc = _timeProvider.GetUtcNow()
        });

        try
        {
            IReadOnlyList<DiscoveredHotspotNetwork> raw =
                await _scanner.ScanNetworksAsync(opToken).ConfigureAwait(false);
            string? ownHostedSsid = _hotspotService.ActiveHost?.Ssid;

            IReadOnlyList<DiscoveredHotspotNetwork> ranked = DesktopHotspotDiscoveryClassifier.NormalizeAndRank(
                raw,
                ownHostedSsid: ownHostedSsid);

            var candidates = new List<DirectBridgeCandidate>();
            foreach (DiscoveredHotspotNetwork net in ranked)
            {
                if (GlideHotspotBridgeCodec.TryParseBridgeSsid(net.Ssid, out GlideBridgeBeaconInfo info))
                {
                    candidates.Add(new DirectBridgeCandidate(
                        Network: net,
                        HostDisplayName: info.HostDisplayName,
                        SessionNonce: info.SessionNonce));
                }
            }

            if (candidates.Count == 0)
            {
                UpdateSnapshot(s => s with
                {
                    Phase = DirectBridgePhase.NoBridgesFound,
                    Candidates = Array.Empty<DirectBridgeCandidate>(),
                    StatusMessage = "No Glide Direct Bridge found nearby. Click 'Host Direct Bridge' on the other laptop first.",
                    Diagnostic = null,
                    TimestampUtc = _timeProvider.GetUtcNow()
                });
                return false;
            }

            if (candidates.Count == 1 && autoConnectSingleBridge)
            {
                return await ConnectToBridgeInternalAsync(candidates[0], candidates, opToken).ConfigureAwait(false);
            }

            if (autoConnectSingleBridge && candidates.Count == 2 &&
                string.Equals(candidates[0].HostDisplayName, candidates[1].HostDisplayName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(candidates[0].Network.Band, candidates[1].Network.Band, StringComparison.OrdinalIgnoreCase))
            {
                DirectBridgeCandidate primary = candidates
                    .OrderByDescending(static c => HotspotBandScorer.EvaluateScanCandidate(c.Network).Score)
                    .First();
                DirectBridgeCandidate secondary = ReferenceEquals(primary, candidates[0]) ? candidates[1] : candidates[0];
                bool joinedPrimary = await ConnectToBridgeInternalAsync(primary, candidates, opToken).ConfigureAwait(false);
                if (joinedPrimary)
                {
                    HotspotActiveLinkTelemetry? t = await SafeGetTelemetryAsync(opToken).ConfigureAwait(false);
                    if (t is { ActiveWifiAdapterCount: >= 2 })
                    {
                        try
                        {
                            string secPsk = GlideHotspotBridgeCodec.DeriveBridgePassphrase(secondary.Network.Ssid);
                            _ = await _hotspotService.JoinHotspotOnInterfaceAsync(
                                secondary.Network.Ssid,
                                secPsk,
                                secondary.Network.Security,
                                interfaceName: null,
                                opToken).ConfigureAwait(false);
                        }
                        catch { }
                    }
                }
                return joinedPrimary;
            }

            UpdateSnapshot(s => s with
            {
                Phase = DirectBridgePhase.BridgesFound,
                Candidates = candidates,
                StatusMessage = candidates.Count == 1
                    ? $"Found Glide Direct Bridge '{candidates[0].HostDisplayName}'."
                    : $"Found {candidates.Count} Glide laptops ready to bridge. Choose one to connect with zero password.",
                Diagnostic = null,
                TimestampUtc = _timeProvider.GetUtcNow()
            });
            return false;
        }
        catch (OperationCanceledException) when (opToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            UpdateSnapshot(s => s with
            {
                Phase = DirectBridgePhase.Error,
                StatusMessage = $"Could not scan for Direct Bridges: {ex.Message}",
                Diagnostic = ex.Message,
                TimestampUtc = _timeProvider.GetUtcNow()
            });
            return false;
        }
        finally
        {
            EndExclusiveOperation(opCts);
        }
    }

    public async Task<bool> ConnectToBridgeAsync(
        DirectBridgeCandidate candidate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (Volatile.Read(ref _disposed) != 0) return false;

        using CancellationTokenSource opCts = BeginExclusiveOperation(cancellationToken);
        CancellationToken opToken = opCts.Token;

        try
        {
            return await ConnectToBridgeInternalAsync(
                candidate,
                Snapshot.Candidates,
                opToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (opToken.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            EndExclusiveOperation(opCts);
        }
    }

    public async Task<IReadOnlyList<DiscoveredPeer>> ProbeBridgedPeersAsync(
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return Array.Empty<DiscoveredPeer>();

        DirectBridgeSnapshot current = Snapshot;
        string? targetIp = _hotspotService.ActiveHost?.LocalIpAddress ?? current.ActiveLocalIp;
        IPAddress? parsedIp = TryParseIpv4(targetIp);

        IReadOnlyList<DiscoveredPeer> probed;
        try
        {
            probed = await _probePeersAsync(parsedIp, _probeTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Snapshot.BridgedPeers;
        }
        catch
        {
            probed = Array.Empty<DiscoveredPeer>();
        }

        IReadOnlyList<DiscoveredPeer> matched = MergeAndFilterPeers(probed, _getCurrentPeers(), targetIp);
        HotspotActiveLinkTelemetry? telemetry = await SafeGetTelemetryAsync(cancellationToken).ConfigureAwait(false);
        HotspotBandScoreResult? score = telemetry != null ? HotspotBandScorer.EvaluateActiveLink(telemetry) : null;

        bool triggerDownshift = false;
        bool isHostingNow;
        string? activeHostName;
        HotspotBandPreference activePref;
        bool alreadyDownshifted;
        if (score != null)
        {
            lock (_gate)
            {
                _recentLinkScores.Add(score);
                while (_recentLinkScores.Count > HotspotBandScorer.RequiredConsecutiveDegradedSamples)
                {
                    _recentLinkScores.RemoveAt(0);
                }
                activePref = _bandPreference;
                alreadyDownshifted = _alreadyDownshiftedThisSession;
                isHostingNow = _snapshot.IsHosting;
                activeHostName = _snapshot.ActiveHostDisplayName;
                if (activePref == HotspotBandPreference.SmartAuto5GhzPriority &&
                    HotspotBandScorer.IsHighFrequencyBand(telemetry?.Band) &&
                    HotspotBandScorer.ShouldDownshiftTo24Ghz(_recentLinkScores, _isTransferBusy(), alreadyDownshifted))
                {
                    _alreadyDownshiftedThisSession = true;
                    triggerDownshift = true;
                }
            }
        }
        else
        {
            lock (_gate)
            {
                activePref = _bandPreference;
                isHostingNow = _snapshot.IsHosting;
                activeHostName = _snapshot.ActiveHostDisplayName;
            }
        }

        UpdateSnapshot(s =>
        {
            DirectBridgePhase nextPhase = s.Phase switch
            {
                DirectBridgePhase.HostingWaitingForPeer when matched.Count > 0 => DirectBridgePhase.Bridged,
                DirectBridgePhase.Bridged when matched.Count == 0 && s.IsHosting => DirectBridgePhase.HostingWaitingForPeer,
                DirectBridgePhase.Bridged when matched.Count == 0 => DirectBridgePhase.BridgedWaitingForGlide,
                DirectBridgePhase.HandshakingPeer or DirectBridgePhase.BridgedWaitingForGlide or DirectBridgePhase.NoBridgesFound when matched.Count > 0 => DirectBridgePhase.Bridged,
                _ => s.Phase
            };

            string nextStatus = triggerDownshift && !isHostingNow
                ? $"Weak 5 GHz signal (Score {score!.Score}/100) — move closer or switch host to 2.4 GHz Long-Range."
                : matched.Count > 0
                    ? matched.Count == 1
                        ? $"Bridged with {matched[0].DeviceName} ({matched[0].Host})."
                        : $"Bridged with {matched.Count} Glide devices."
                    : s.IsHosting
                        ? $"Bridge ready as '{s.ActiveHostDisplayName}'. Click 'Join Direct Bridge' on the other laptop."
                        : nextPhase == DirectBridgePhase.BridgedWaitingForGlide
                            ? $"Wi-Fi bridged to '{s.ActiveHostDisplayName}'" +
                                (string.IsNullOrWhiteSpace(s.ActiveLocalIp) ? "" : $" ({s.ActiveLocalIp})") +
                                " — waiting for Glide on the other laptop…"
                            : s.StatusMessage;

            return s with
            {
                Phase = nextPhase,
                BridgedPeers = matched,
                ActiveBand = !string.IsNullOrWhiteSpace(telemetry?.Band) ? telemetry.Band : s.ActiveBand,
                ActiveLinkTelemetry = telemetry ?? s.ActiveLinkTelemetry,
                ActiveLinkScore = score ?? s.ActiveLinkScore,
                StatusMessage = nextStatus,
                TimestampUtc = _timeProvider.GetUtcNow()
            };
        });

        if (triggerDownshift)
        {
            if (isHostingNow)
            {
                await StartHostingBridgeAsync(
                    activeHostName,
                    HotspotBandPreference.TwoPointFourGhzLongRange,
                    cancellationToken).ConfigureAwait(false);
                UpdateSnapshot(s => s with
                {
                    AutoDownshiftedTo24Ghz = true,
                    BandPreference = activePref,
                    StatusMessage = "Weak 5 GHz signal detected — switched bridge to 2.4 GHz Long-Range.",
                    TimestampUtc = _timeProvider.GetUtcNow()
                });
            }
            else if (!string.IsNullOrWhiteSpace(activeHostName))
            {
                try
                {
                    IReadOnlyList<DiscoveredHotspotNetwork> rescanned =
                        await _scanner.ScanNetworksAsync(cancellationToken).ConfigureAwait(false);
                    DiscoveredHotspotNetwork? fallback24 = rescanned.FirstOrDefault(n =>
                        GlideHotspotBridgeCodec.TryParseBridgeSsid(n.Ssid, out GlideBridgeBeaconInfo info) &&
                        string.Equals(info.HostDisplayName, activeHostName, StringComparison.OrdinalIgnoreCase) &&
                        !HotspotBandScorer.IsHighFrequencyBand(n.Band));
                    if (fallback24 != null)
                    {
                        var fbCandidate = new DirectBridgeCandidate(fallback24, activeHostName, fallback24.Ssid.Split('-')[2]);
                        await ConnectToBridgeAsync(fbCandidate, cancellationToken).ConfigureAwait(false);
                        UpdateSnapshot(s => s with
                        {
                            AutoDownshiftedTo24Ghz = true,
                            StatusMessage = $"Switched bridge to 2.4 GHz Long-Range for '{activeHostName}'.",
                            TimestampUtc = _timeProvider.GetUtcNow()
                        });
                    }
                }
                catch { }
            }
        }

        return matched;
    }

    public void NotifyDiscoverySnapshot(DiscoverySnapshot discoverySnapshot)
    {
        ArgumentNullException.ThrowIfNull(discoverySnapshot);
        if (Volatile.Read(ref _disposed) != 0) return;

        DirectBridgeSnapshot current = Snapshot;
        string? activeIp = _hotspotService.ActiveHost?.LocalIpAddress ?? current.ActiveLocalIp;
        bool isBridgeActive = current.IsHosting || !string.IsNullOrWhiteSpace(current.ActiveLocalIp);
        if (!isBridgeActive) return;

        IReadOnlyList<DiscoveredPeer> matched = FilterAndRankPeers(discoverySnapshot.Peers, activeIp);
        UpdateSnapshot(s =>
        {
            if (PeerListsEqual(s.BridgedPeers, matched)) return s;

            DirectBridgePhase nextPhase = s.Phase switch
            {
                DirectBridgePhase.HostingWaitingForPeer when matched.Count > 0 => DirectBridgePhase.Bridged,
                DirectBridgePhase.Bridged when matched.Count == 0 && s.IsHosting => DirectBridgePhase.HostingWaitingForPeer,
                DirectBridgePhase.Bridged when matched.Count == 0 => DirectBridgePhase.BridgedWaitingForGlide,
                DirectBridgePhase.HandshakingPeer or DirectBridgePhase.BridgedWaitingForGlide or DirectBridgePhase.NoBridgesFound when matched.Count > 0 => DirectBridgePhase.Bridged,
                _ => s.Phase
            };

            string nextStatus = matched.Count > 0
                ? $"Bridged with {matched[0].DeviceName} ({matched[0].Host})."
                : s.IsHosting
                    ? $"Bridge ready as '{s.ActiveHostDisplayName}'. Click 'Join Direct Bridge' on the other laptop."
                    : nextPhase == DirectBridgePhase.BridgedWaitingForGlide
                        ? $"Wi-Fi bridged to '{s.ActiveHostDisplayName}'" +
                            (string.IsNullOrWhiteSpace(s.ActiveLocalIp) ? "" : $" ({s.ActiveLocalIp})") +
                            " — waiting for Glide on the other laptop…"
                        : s.StatusMessage;

            return s with
            {
                Phase = nextPhase,
                BridgedPeers = matched,
                StatusMessage = nextStatus,
                TimestampUtc = _timeProvider.GetUtcNow()
            };
        });
    }

    public async Task DisconnectBridgeAsync(CancellationToken cancellationToken = default)
    {
        StopBridgeWatchTimer();
        CancelActiveOperation();

        string? ephemeralSsid;
        lock (_gate)
        {
            ephemeralSsid = _activeEphemeralProfileSsid;
            _activeEphemeralProfileSsid = null;
            _recentLinkScores.Clear();
            _alreadyDownshiftedThisSession = false;
        }

        if (_hotspotService.IsHosting)
        {
            try
            {
                await _hotspotService.StopHostAsync().ConfigureAwait(false);
            }
            catch
            {
                // Best-effort host shutdown.
            }
        }

        if (!string.IsNullOrWhiteSpace(ephemeralSsid) &&
            GlideHotspotBridgeCodec.TryParseBridgeSsid(ephemeralSsid, out _))
        {
            try
            {
                await _hotspotService.CleanupEphemeralProfileAsync(ephemeralSsid, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            HotspotBandPreference retainedPref = BandPreference;
            UpdateSnapshot(_ => DirectBridgeSnapshot.Initial with
            {
                BandPreference = retainedPref,
                TimestampUtc = _timeProvider.GetUtcNow()
            });
        }
    }

    private async Task<bool> ConnectToBridgeInternalAsync(
        DirectBridgeCandidate candidate,
        IReadOnlyList<DirectBridgeCandidate> retainedCandidates,
        CancellationToken opToken)
    {
        string derivedPassphrase = GlideHotspotBridgeCodec.DeriveBridgePassphrase(candidate.Network.Ssid);
        string? previousEphemeralSsid;
        lock (_gate)
        {
            previousEphemeralSsid = _activeEphemeralProfileSsid;
            _activeEphemeralProfileSsid = candidate.Network.Ssid;
        }

        if (!string.IsNullOrWhiteSpace(previousEphemeralSsid) &&
            !string.Equals(previousEphemeralSsid, candidate.Network.Ssid, StringComparison.Ordinal) &&
            GlideHotspotBridgeCodec.TryParseBridgeSsid(previousEphemeralSsid, out _))
        {
            try
            {
                await _hotspotService.CleanupEphemeralProfileAsync(previousEphemeralSsid, opToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Non-fatal cleanup.
            }
        }

        UpdateSnapshot(s => s with
        {
            Phase = DirectBridgePhase.ConnectingBridge,
            IsHosting = false,
            ActiveBridgeSsid = candidate.Network.Ssid,
            ActiveHostDisplayName = candidate.HostDisplayName,
            ActiveLocalIp = null,
            Candidates = retainedCandidates,
            BridgedPeers = Array.Empty<DiscoveredPeer>(),
            StatusMessage = $"Bridging to '{candidate.HostDisplayName}'...",
            Diagnostic = null,
            TimestampUtc = _timeProvider.GetUtcNow()
        });

        try
        {
            DesktopHotspotJoinResult joinResult = await _hotspotService.JoinHotspotAsync(
                candidate.Network.Ssid,
                derivedPassphrase,
                candidate.Network.Security,
                opToken).ConfigureAwait(false);

            if (!joinResult.Succeeded)
            {
                UpdateSnapshot(s => s with
                {
                    Phase = DirectBridgePhase.Error,
                    StatusMessage = joinResult.Message,
                    Diagnostic = joinResult.Message,
                    TimestampUtc = _timeProvider.GetUtcNow()
                });
                return false;
            }

            string? localIpText = joinResult.LocalIpAddress;
            UpdateSnapshot(s => s with
            {
                Phase = DirectBridgePhase.HandshakingPeer,
                ActiveBridgeSsid = candidate.Network.Ssid,
                ActiveHostDisplayName = candidate.HostDisplayName,
                ActiveLocalIp = localIpText,
                StatusMessage = string.IsNullOrWhiteSpace(localIpText)
                    ? $"Wi-Fi bridged to '{candidate.HostDisplayName}'. Handshaking with Glide..."
                    : $"Wi-Fi bridged to '{candidate.HostDisplayName}' ({localIpText}). Discovering Glide...",
                Diagnostic = null,
                TimestampUtc = _timeProvider.GetUtcNow()
            });

            IPAddress? localIp = TryParseIpv4(localIpText);
            for (int attempt = 0; attempt < _maxHandshakeAttempts; attempt++)
            {
                opToken.ThrowIfCancellationRequested();

                IReadOnlyList<DiscoveredPeer> probed = await _probePeersAsync(localIp, _probeTimeout, opToken)
                    .ConfigureAwait(false);
                IReadOnlyList<DiscoveredPeer> matched = MergeAndFilterPeers(probed, _getCurrentPeers(), localIpText);

                if (matched.Count > 0)
                {
                    HotspotActiveLinkTelemetry? telemetry = await SafeGetTelemetryAsync(opToken).ConfigureAwait(false);
                    HotspotBandScoreResult? score = telemetry != null ? HotspotBandScorer.EvaluateActiveLink(telemetry) : null;
                    string activeBand = !string.IsNullOrWhiteSpace(telemetry?.Band)
                        ? telemetry.Band
                        : candidate.Network.Band;
                    UpdateSnapshot(s => s with
                    {
                        Phase = DirectBridgePhase.Bridged,
                        ActiveBridgeSsid = candidate.Network.Ssid,
                        ActiveHostDisplayName = candidate.HostDisplayName,
                        ActiveLocalIp = localIpText,
                        ActiveBand = string.IsNullOrWhiteSpace(activeBand) ? s.ActiveBand : activeBand,
                        ActiveLinkTelemetry = telemetry,
                        ActiveLinkScore = score,
                        BridgedPeers = matched,
                        StatusMessage = $"Bridged with {matched[0].DeviceName} ({matched[0].Host}).",
                        Diagnostic = null,
                        TimestampUtc = _timeProvider.GetUtcNow()
                    });
                    StartBridgeWatchTimer();
                    return true;
                }
            }

            UpdateSnapshot(s => s with
            {
                Phase = DirectBridgePhase.BridgedWaitingForGlide,
                ActiveBridgeSsid = candidate.Network.Ssid,
                ActiveHostDisplayName = candidate.HostDisplayName,
                ActiveLocalIp = localIpText,
                BridgedPeers = Array.Empty<DiscoveredPeer>(),
                StatusMessage = $"Wi-Fi bridged to '{candidate.HostDisplayName}'" +
                    (string.IsNullOrWhiteSpace(localIpText) ? "" : $" ({localIpText})") +
                    " — waiting for Glide on the other laptop…",
                Diagnostic = null,
                TimestampUtc = _timeProvider.GetUtcNow()
            });
            StartBridgeWatchTimer();
            return true;
        }
        catch (OperationCanceledException) when (opToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            UpdateSnapshot(s => s with
            {
                Phase = DirectBridgePhase.Error,
                StatusMessage = $"Could not bridge to '{candidate.HostDisplayName}': {ex.Message}",
                Diagnostic = ex.Message,
                TimestampUtc = _timeProvider.GetUtcNow()
            });
            return false;
        }
    }

    private async Task<HotspotActiveLinkTelemetry?> SafeGetTelemetryAsync(CancellationToken ct)
    {
        try
        {
            return await _hotspotService.GetActiveLinkTelemetryAsync(ct).ConfigureAwait(false);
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

    private void StartBridgeWatchTimer()
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _hostWatchTimer ??= new Timer(
                static state => ((DesktopDirectBridgeService)state!).OnWatchTick(),
                this,
                TimeSpan.FromMilliseconds(350),
                _hostWatchInterval);
            _hostWatchTimer.Change(TimeSpan.FromMilliseconds(350), _hostWatchInterval);
        }
    }

    private void StopBridgeWatchTimer()
    {
        lock (_gate)
        {
            _hostWatchTimer?.Dispose();
            _hostWatchTimer = null;
        }
    }

    private void OnWatchTick()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.CompareExchange(ref _watchTickInFlight, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await ProbeBridgedPeersAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort bridge watch tick.
            }
            finally
            {
                Interlocked.Exchange(ref _watchTickInFlight, 0);
            }
        });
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

    private void CancelActiveOperation()
    {
        CancellationTokenSource? op;
        lock (_gate)
        {
            op = _activeOpCts;
            _activeOpCts = null;
        }
        try { op?.Cancel(); } catch { }
    }

    private void UpdateSnapshot(Func<DirectBridgeSnapshot, DirectBridgeSnapshot> transform)
    {
        DirectBridgeSnapshot next;
        lock (_gate)
        {
            next = transform(_snapshot);
            if (Equals(next, _snapshot)) return;
            _snapshot = next;
        }

        SnapshotChanged?.Invoke(next);
    }

    private static IReadOnlyList<DiscoveredPeer> MergeAndFilterPeers(
        IEnumerable<DiscoveredPeer> probed,
        IEnumerable<DiscoveredPeer> cached,
        string? localHotspotIp)
    {
        var merged = new Dictionary<string, DiscoveredPeer>(StringComparer.OrdinalIgnoreCase);
        foreach (DiscoveredPeer peer in cached)
        {
            if (peer != null) merged[$"{peer.Host}:{peer.Port}"] = peer;
        }
        foreach (DiscoveredPeer peer in probed)
        {
            if (peer != null) merged[$"{peer.Host}:{peer.Port}"] = peer;
        }
        return FilterAndRankPeers(merged.Values, localHotspotIp);
    }

    private static IReadOnlyList<DiscoveredPeer> FilterAndRankPeers(
        IEnumerable<DiscoveredPeer> peers,
        string? localHotspotIp)
    {
        return peers
            .Where(p => HotspotSubnetMatcher.MatchesHotspotPeer(p, localHotspotIp))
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        StopBridgeWatchTimer();

        string? ephemeralSsid;
        CancellationTokenSource? op;
        lock (_gate)
        {
            ephemeralSsid = _activeEphemeralProfileSsid;
            _activeEphemeralProfileSsid = null;
            op = _activeOpCts;
            _activeOpCts = null;
        }
        try { op?.Cancel(); } catch { }
        op?.Dispose();

        if (!string.IsNullOrWhiteSpace(ephemeralSsid) &&
            GlideHotspotBridgeCodec.TryParseBridgeSsid(ephemeralSsid, out _))
        {
            _ = Task.Run(async () =>
            {
                try { await _hotspotService.CleanupEphemeralProfileAsync(ephemeralSsid, CancellationToken.None).ConfigureAwait(false); }
                catch { }
            });
        }
    }
}
