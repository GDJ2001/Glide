using System.Net;
using System.Net.Sockets;
using Glide.Core.Pairing;
using Glide.Transport.Discovery;

namespace Glide.Desktop.Network;

public enum DirectBridgePhase
{
    Idle,
    Preflight,
    Blocked,
    StartingHost,
    HostingWaitingForPeer,
    ScanningBridges,
    BridgesFound,
    ConnectingBridge,
    HandshakingPeer,
    FirewallSuspected,
    BridgedWaitingForGlide,
    Bridged,
    Recovering,
    NoBridgesFound,
    Failed,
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
    bool AutoDownshiftedTo24Ghz = false,
    DirectBridgeFailure? Failure = null,
    IReadOnlyList<BridgeStep>? Steps = null,
    string? GatewayIp = null,
    string? RestoredNetworkMessage = null)
{
    public static DirectBridgeSnapshot Initial { get; } = new(
        Phase: DirectBridgePhase.Idle,
        IsHosting: false,
        ActiveBridgeSsid: null,
        ActiveHostDisplayName: null,
        ActiveLocalIp: null,
        Candidates: Array.Empty<DirectBridgeCandidate>(),
        BridgedPeers: Array.Empty<DiscoveredPeer>(),
        StatusMessage: "Start a Hotspot Share direct link between devices with zero Wi-Fi passwords.",
        Diagnostic: null,
        TimestampUtc: DateTimeOffset.MinValue);

    public bool IsBusy =>
        Phase is DirectBridgePhase.Preflight or
                 DirectBridgePhase.StartingHost or
                 DirectBridgePhase.ScanningBridges or
                 DirectBridgePhase.ConnectingBridge or
                 DirectBridgePhase.HandshakingPeer or
                 DirectBridgePhase.Recovering;

    public bool IsActive =>
        IsHosting ||
        !string.IsNullOrWhiteSpace(ActiveBridgeSsid) ||
        Phase is DirectBridgePhase.StartingHost or
                 DirectBridgePhase.HostingWaitingForPeer or
                 DirectBridgePhase.ConnectingBridge or
                 DirectBridgePhase.HandshakingPeer or
                 DirectBridgePhase.FirewallSuspected or
                 DirectBridgePhase.BridgedWaitingForGlide or
                 DirectBridgePhase.Bridged or
                 DirectBridgePhase.Recovering;
}

/// <summary>
/// Zero-password laptop-to-laptop offline hotspot bridge orchestrator (v2).
/// Pairs structured <c>GLIDE-BR1-&lt;Nonce4&gt;-&lt;HostSlug&gt;</c> beacons with HMAC-SHA256
/// derived Layer-2 WPA2 keys, preflight capability reporting, same-SSID rehost nonce reuse,
/// gateway-direct unicast UDP 45848 handshakes with session tags, firewall diagnosis,
/// previous-Wi-Fi restoration, automatic link recovery, and redacted diagnostics export.
/// </summary>
public sealed class DesktopDirectBridgeService : IDisposable
{
    private static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan DefaultHostWatchInterval = TimeSpan.FromMilliseconds(2000);
    private static readonly TimeSpan DefaultScanRetryDelay = TimeSpan.FromMilliseconds(2200);
    private static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan DefaultHandshakeInterval = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan DefaultRecoveryWindow = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan[] RecoveryBackoffSteps =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8)
    ];

    private readonly IDesktopHotspotService _hotspotService;
    private readonly IDesktopHotspotScanner _scanner;
    private readonly Func<IPAddress?, TimeSpan, CancellationToken, Task<IReadOnlyList<DiscoveredPeer>>> _probePeersAsync;
    private readonly Func<IPAddress, IPAddress, TimeSpan, TimeSpan, CancellationToken, Task<IReadOnlyList<DiscoveredPeer>>>? _probeUnicastPeerAsync;
    private readonly Action<string?>? _onBridgeSessionTagChanged;
    private readonly Func<IPAddress, bool>? _isNeighborReachable;
    private readonly Func<IReadOnlyList<DiscoveredPeer>> _getCurrentPeers;
    private readonly Func<bool> _isTransferBusy;
    private readonly Func<bool> _isRadioQuietRequired;
    private readonly TimeProvider _timeProvider;
    private readonly int _maxHandshakeAttempts;
    private readonly int _maxScanAttempts;
    private readonly TimeSpan _probeTimeout;
    private readonly TimeSpan _hostWatchInterval;
    private readonly TimeSpan _scanRetryDelay;
    private readonly TimeSpan _handshakeTimeout;
    private readonly TimeSpan _handshakeInterval;
    private readonly TimeSpan _recoveryWindow;

    private readonly BridgeDiagnosticsBuffer _diagnostics = new();
    private readonly Lock _gate = new();
    private readonly List<HotspotBandScoreResult> _recentLinkScores = [];
    private readonly HashSet<string> _secretsToRedact = new(StringComparer.Ordinal);

    private CancellationTokenSource? _activeOpCts;
    private Timer? _hostWatchTimer;
    private int _watchTickInFlight;
    private int _recoveryInFlight;
    private string? _activeEphemeralProfileSsid;
    private string? _currentSessionNonce;
    private string? _activeHostDeviceName;
    private PreviousNetworkSnapshot? _previousNetwork;
    private HotspotBandPreference _bandPreference = HotspotBandPreference.SmartAuto5GhzPriority;
    private HotspotBandPreference? _pendingBandPreference;
    private bool _alreadyDownshiftedThisSession;
    private bool _sawAssociatedBridgeSsid;
    private bool _linkChangeSignaled;
    private int _consecutiveDisconnectObservations;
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
        Func<bool>? isTransferBusy = null,
        Func<IPAddress, IPAddress, TimeSpan, TimeSpan, CancellationToken, Task<IReadOnlyList<DiscoveredPeer>>>? probeUnicastPeerAsync = null,
        Action<string?>? onBridgeSessionTagChanged = null,
        Func<IPAddress, bool>? isNeighborReachable = null,
        int maxScanAttempts = 3,
        TimeSpan? scanRetryDelay = null,
        TimeSpan? handshakeTimeout = null,
        TimeSpan? handshakeInterval = null,
        TimeSpan? recoveryWindow = null,
        Func<bool>? isRadioQuietRequired = null)
    {
        _hotspotService = hotspotService ?? throw new ArgumentNullException(nameof(hotspotService));
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _probePeersAsync = probePeersAsync ?? throw new ArgumentNullException(nameof(probePeersAsync));
        _getCurrentPeers = getCurrentPeers ?? throw new ArgumentNullException(nameof(getCurrentPeers));
        _isTransferBusy = isTransferBusy ?? (static () => false);
        _isRadioQuietRequired = isRadioQuietRequired ?? _isTransferBusy;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxHandshakeAttempts = Math.Max(1, maxHandshakeAttempts);
        _maxScanAttempts = Math.Max(1, maxScanAttempts);
        _probeTimeout = probeTimeout ?? DefaultProbeTimeout;
        _hostWatchInterval = hostWatchInterval ?? DefaultHostWatchInterval;
        _probeUnicastPeerAsync = probeUnicastPeerAsync;
        _onBridgeSessionTagChanged = onBridgeSessionTagChanged;
        _isNeighborReachable = isNeighborReachable;
        _scanRetryDelay = scanRetryDelay ?? DefaultScanRetryDelay;
        _handshakeTimeout = handshakeTimeout ?? DefaultHandshakeTimeout;
        _handshakeInterval = handshakeInterval ?? DefaultHandshakeInterval;
        _recoveryWindow = recoveryWindow ?? DefaultRecoveryWindow;

        if (_hotspotService is IBridgeNetworkEvents events)
        {
            events.NetworkLinkChanged += OnNetworkLinkChanged;
        }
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

    public string ExportDiagnostics()
    {
        string?[] secrets;
        lock (_gate)
        {
            secrets = _secretsToRedact.ToArray();
        }
        return _diagnostics.ExportRedacted(secrets);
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

        bool isRehostWhileActive;
        string? reusedNonce;
        lock (_gate)
        {
            isRehostWhileActive = _snapshot.IsHosting && !string.IsNullOrWhiteSpace(_currentSessionNonce);
            reusedNonce = isRehostWhileActive ? _currentSessionNonce : null;
            if (isRehostWhileActive && _isTransferBusy())
            {
                _pendingBandPreference = bandPreference;
                _bandPreference = bandPreference;
                _diagnostics.Record(_timeProvider.GetUtcNow(), "rehost", "deferred", $"Band change to {bandPreference} deferred while transfer is active.");
                return _hotspotService.ActiveHost;
            }

            _pendingBandPreference = null;
            _bandPreference = bandPreference;
            _activeHostDeviceName = hostDeviceName;
            _recentLinkScores.Clear();
            _alreadyDownshiftedThisSession = bandPreference == HotspotBandPreference.TwoPointFourGhzLongRange;
        }

        using CancellationTokenSource opCts = BeginExclusiveOperation(cancellationToken);
        CancellationToken opToken = opCts.Token;

        UpdateSnapshot(s => s with
        {
            Phase = DirectBridgePhase.Preflight,
            IsHosting = isRehostWhileActive,
            BandPreference = bandPreference,
            StatusMessage = "Checking Hotspot Share readiness...",
            Diagnostic = null,
            Failure = null,
            RestoredNetworkMessage = null,
            Steps = BuildHostSteps(DirectBridgePhase.Preflight, null, null, null),
            TimestampUtc = _timeProvider.GetUtcNow()
        });
        _diagnostics.Record(_timeProvider.GetUtcNow(), "preflight", "host_start", $"bandPref={bandPreference};rehost={isRehostWhileActive}");

        try
        {
            BridgePreflightReport preflight = await _hotspotService.CheckPreflightAsync(forHosting: true, opToken).ConfigureAwait(false);
            if (!preflight.IsReady)
            {
                DirectBridgeFailure failure = preflight.BlockingFailure ?? new DirectBridgeFailure(
                    DirectBridgeFailureCode.HotspotUnsupportedByHardware,
                    "Hotspot Share unavailable",
                    preflight.Summary,
                    DirectBridgeFixAction.OpenMobileHotspotSettings,
                    preflight.Summary);
                StopBridgeWatchTimer();
                _diagnostics.Record(_timeProvider.GetUtcNow(), "preflight", failure.Code.ToString(), failure.TechnicalDetail);
                UpdateSnapshot(s => s with
                {
                    Phase = DirectBridgePhase.Blocked,
                    IsHosting = false,
                    StatusMessage = failure.Explanation,
                    Diagnostic = failure.TechnicalDetail,
                    Failure = failure,
                    Steps = BuildHostSteps(DirectBridgePhase.Blocked, null, null, failure),
                    TimestampUtc = _timeProvider.GetUtcNow()
                });
                return null;
            }

            GlideBridgeCredentials credentials = GlideHotspotBridgeCodec.CreateSessionCredentials(hostDeviceName, reusedNonce);
            lock (_gate)
            {
                _currentSessionNonce = credentials.SessionNonce;
                _secretsToRedact.Add(credentials.Passphrase);
            }
            NotifySessionTagChanged(credentials.SessionNonce);

            UpdateSnapshot(s => s with
            {
                Phase = DirectBridgePhase.StartingHost,
                IsHosting = isRehostWhileActive,
                ActiveBridgeSsid = credentials.Ssid,
                ActiveHostDisplayName = credentials.HostDisplayName,
                ActiveLocalIp = null,
                GatewayIp = null,
                Candidates = Array.Empty<DirectBridgeCandidate>(),
                BridgedPeers = Array.Empty<DiscoveredPeer>(),
                BandPreference = bandPreference,
                ActiveBand = null,
                ActiveLinkTelemetry = null,
                ActiveLinkScore = null,
                Failure = null,
                AutoDownshiftedTo24Ghz = bandPreference == HotspotBandPreference.TwoPointFourGhzLongRange && s.AutoDownshiftedTo24Ghz,
                StatusMessage = isRehostWhileActive
                    ? $"Switching Hotspot Share '{credentials.HostDisplayName}' band..."
                    : $"Starting Hotspot Share as '{credentials.HostDisplayName}'...",
                Diagnostic = null,
                Steps = BuildHostSteps(DirectBridgePhase.StartingHost, credentials.Ssid, null, null),
                TimestampUtc = _timeProvider.GetUtcNow()
            });

            DesktopHotspotHostInfo hostInfo = await _hotspotService.StartBridgeHostAsync(
                credentials.Ssid,
                credentials.Passphrase,
                bandPreference,
                opToken).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(hostInfo.Passphrase))
            {
                lock (_gate) _secretsToRedact.Add(hostInfo.Passphrase);
            }

            if (hostInfo.Failure != null)
            {
                StopBridgeWatchTimer();
                _diagnostics.Record(_timeProvider.GetUtcNow(), "host", hostInfo.Failure.Code.ToString(), hostInfo.Failure.TechnicalDetail);
                UpdateSnapshot(s => s with
                {
                    Phase = DirectBridgePhase.Error,
                    IsHosting = false,
                    StatusMessage = hostInfo.Failure.Explanation,
                    Diagnostic = hostInfo.Failure.TechnicalDetail,
                    Failure = hostInfo.Failure,
                    Steps = BuildHostSteps(DirectBridgePhase.Error, credentials.Ssid, null, hostInfo.Failure),
                    TimestampUtc = _timeProvider.GetUtcNow()
                });
                return null;
            }

            string? effectiveNonce = GlideHotspotBridgeCodec.TryGetSessionTag(hostInfo.Ssid) ?? credentials.SessionNonce;
            lock (_gate) _currentSessionNonce = effectiveNonce;
            NotifySessionTagChanged(effectiveNonce);

            HotspotActiveLinkTelemetry? telemetry = await SafeGetTelemetryAsync(opToken).ConfigureAwait(false);
            HotspotBandScoreResult? score = telemetry != null ? HotspotBandScorer.EvaluateActiveLink(telemetry) : null;
            string activeBand = !string.IsNullOrWhiteSpace(hostInfo.ActiveBand) && !string.Equals(hostInfo.ActiveBand, "Auto", StringComparison.OrdinalIgnoreCase)
                ? hostInfo.ActiveBand
                : telemetry?.Band ?? "Auto";

            IReadOnlyList<DiscoveredPeer> initialPeers =
                FilterAndRankPeers(_getCurrentPeers(), hostInfo.LocalIpAddress, effectiveNonce, hostInfo.LocalIpAddress);

            string ipSuffix = string.IsNullOrWhiteSpace(hostInfo.LocalIpAddress)
                ? string.Empty
                : $" ({hostInfo.LocalIpAddress})";
            string bandSuffix = !string.IsNullOrWhiteSpace(activeBand) && !string.Equals(activeBand, "Auto", StringComparison.OrdinalIgnoreCase)
                ? $" on {activeBand}"
                : string.Empty;
            string fallbackSuffix = string.IsNullOrWhiteSpace(hostInfo.FallbackReason)
                ? string.Empty
                : $" ({hostInfo.FallbackReason})";

            DirectBridgePhase readyPhase = initialPeers.Count > 0
                ? DirectBridgePhase.Bridged
                : DirectBridgePhase.HostingWaitingForPeer;

            DirectBridgeFailure? hostWarning =
                readyPhase == DirectBridgePhase.HostingWaitingForPeer &&
                preflight.FirewallStatus is { IsReady: false } fw
                    ? new DirectBridgeFailure(
                        DirectBridgeFailureCode.FirewallBlockedLocal,
                        "Allow Hotspot Share in Windows Firewall",
                        fw.Detail,
                        fw.CanRepairInApp ? DirectBridgeFixAction.RepairFirewall : null,
                        fw.RepairCommandHint ?? fw.Detail)
                    : null;

            _diagnostics.Record(_timeProvider.GetUtcNow(), "host", "ready", $"ssid={hostInfo.Ssid};band={activeBand};ip={hostInfo.LocalIpAddress ?? "none"};fwReady={hostWarning == null}");

            UpdateSnapshot(s => s with
            {
                Phase = readyPhase,
                IsHosting = true,
                ActiveBridgeSsid = hostInfo.Ssid,
                ActiveHostDisplayName = credentials.HostDisplayName,
                ActiveLocalIp = hostInfo.LocalIpAddress,
                GatewayIp = hostInfo.LocalIpAddress,
                Candidates = Array.Empty<DirectBridgeCandidate>(),
                BridgedPeers = initialPeers,
                BandPreference = bandPreference,
                ActiveBand = activeBand,
                ActiveLinkTelemetry = telemetry,
                ActiveLinkScore = score,
                Failure = hostWarning,
                AutoDownshiftedTo24Ghz = !string.IsNullOrWhiteSpace(hostInfo.FallbackReason) || s.AutoDownshiftedTo24Ghz,
                StatusMessage = initialPeers.Count > 0
                    ? $"Bridged with {initialPeers[0].DeviceName}{bandSuffix}{ipSuffix}."
                    : $"Hotspot Share ready as '{credentials.HostDisplayName}'{bandSuffix}{ipSuffix}{fallbackSuffix}. Click 'Join Hotspot Share' on the other device.",
                Diagnostic = null,
                Steps = BuildHostSteps(readyPhase, hostInfo.Ssid, hostInfo.LocalIpAddress, hostWarning),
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
            var failure = new DirectBridgeFailure(
                DirectBridgeFailureCode.HelperUnavailable,
                "Could not start Hotspot Share",
                ex.Message,
                DirectBridgeFixAction.OpenMobileHotspotSettings,
                ex.ToString());
            _diagnostics.Record(_timeProvider.GetUtcNow(), "host", "exception", ex.Message);
            UpdateSnapshot(s => s with
            {
                Phase = DirectBridgePhase.Error,
                IsHosting = false,
                StatusMessage = $"Could not start Hotspot Share: {ex.Message}",
                Diagnostic = ex.Message,
                Failure = failure,
                Steps = BuildHostSteps(DirectBridgePhase.Error, null, null, failure),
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
            Phase = DirectBridgePhase.Preflight,
            Candidates = Array.Empty<DirectBridgeCandidate>(),
            Failure = null,
            RestoredNetworkMessage = null,
            StatusMessage = "Checking Wi-Fi readiness...",
            Diagnostic = null,
            Steps = BuildJoinSteps(DirectBridgePhase.Preflight, null, null, null),
            TimestampUtc = _timeProvider.GetUtcNow()
        });

        try
        {
            BridgePreflightReport preflight = await _hotspotService.CheckPreflightAsync(forHosting: false, opToken).ConfigureAwait(false);
            if (!preflight.IsReady)
            {
                DirectBridgeFailure failure = preflight.BlockingFailure ?? new DirectBridgeFailure(
                    DirectBridgeFailureCode.WifiRadioOff,
                    "Wi-Fi not ready",
                    preflight.Summary,
                    DirectBridgeFixAction.OpenWifiSettings,
                    preflight.Summary);
                _diagnostics.Record(_timeProvider.GetUtcNow(), "preflight", failure.Code.ToString(), failure.TechnicalDetail);
                UpdateSnapshot(s => s with
                {
                    Phase = DirectBridgePhase.Blocked,
                    StatusMessage = failure.Explanation,
                    Diagnostic = failure.TechnicalDetail,
                    Failure = failure,
                    Steps = BuildJoinSteps(DirectBridgePhase.Blocked, null, null, failure),
                    TimestampUtc = _timeProvider.GetUtcNow()
                });
                return false;
            }

            string? ownHostedSsid = _hotspotService.ActiveHost?.Ssid;
            var candidates = new List<DirectBridgeCandidate>();

            for (int attempt = 1; attempt <= _maxScanAttempts; attempt++)
            {
                opToken.ThrowIfCancellationRequested();

                string scanMsg = _maxScanAttempts > 1 && attempt > 1
                    ? $"Scanning for nearby Hotspot Share devices (attempt {attempt} of {_maxScanAttempts})..."
                    : "Scanning for nearby Hotspot Share devices...";

                UpdateSnapshot(s => s with
                {
                    Phase = DirectBridgePhase.ScanningBridges,
                    Candidates = Array.Empty<DirectBridgeCandidate>(),
                    StatusMessage = scanMsg,
                    Diagnostic = null,
                    Steps = BuildJoinSteps(DirectBridgePhase.ScanningBridges, null, $"Scan {attempt}/{_maxScanAttempts}", null),
                    TimestampUtc = _timeProvider.GetUtcNow()
                });

                IReadOnlyList<DiscoveredHotspotNetwork> raw =
                    await _scanner.ScanNetworksAsync(opToken).ConfigureAwait(false);

                IReadOnlyList<DiscoveredHotspotNetwork> ranked = DesktopHotspotDiscoveryClassifier.NormalizeAndRank(
                    raw,
                    ownHostedSsid: ownHostedSsid);

                candidates.Clear();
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

                _diagnostics.Record(_timeProvider.GetUtcNow(), "scan", $"attempt_{attempt}", $"found={candidates.Count}");
                if (candidates.Count > 0) break;

                if (attempt < _maxScanAttempts && _scanRetryDelay > TimeSpan.Zero)
                {
                    await DelayAsync(_scanRetryDelay, opToken).ConfigureAwait(false);
                }
            }

            if (candidates.Count == 0)
            {
                var notFound = new DirectBridgeFailure(
                    DirectBridgeFailureCode.BridgeNotFound,
                    "No Hotspot Share device found",
                    "No Hotspot Share device was detected nearby. Start Hotspot Share on the other device and retry.",
                    DirectBridgeFixAction.Retry,
                    $"Scanned {_maxScanAttempts} attempt(s) with 0 GLIDE-BR1-* beacons.");
                UpdateSnapshot(s => s with
                {
                    Phase = DirectBridgePhase.NoBridgesFound,
                    Candidates = Array.Empty<DirectBridgeCandidate>(),
                    StatusMessage = notFound.Explanation,
                    Diagnostic = notFound.TechnicalDetail,
                    Failure = notFound,
                    Steps = BuildJoinSteps(DirectBridgePhase.NoBridgesFound, null, null, notFound),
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
                            lock (_gate) _secretsToRedact.Add(secPsk);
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
                Failure = null,
                StatusMessage = candidates.Count == 1
                    ? $"Found Glide Direct Bridge '{candidates[0].HostDisplayName}'."
                    : $"Found {candidates.Count} Glide laptops ready to bridge. Choose one to connect with zero password.",
                Diagnostic = null,
                Steps = BuildJoinSteps(DirectBridgePhase.BridgesFound, null, null, null),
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
            var failure = new DirectBridgeFailure(
                DirectBridgeFailureCode.Unknown,
                "Could not scan for Direct Bridges",
                ex.Message,
                DirectBridgeFixAction.Retry,
                ex.ToString());
            _diagnostics.Record(_timeProvider.GetUtcNow(), "scan", "exception", ex.Message);
            UpdateSnapshot(s => s with
            {
                Phase = DirectBridgePhase.Error,
                StatusMessage = $"Could not scan for Direct Bridges: {ex.Message}",
                Diagnostic = ex.Message,
                Failure = failure,
                Steps = BuildJoinSteps(DirectBridgePhase.Error, null, null, failure),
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

    public Task<IReadOnlyList<DiscoveredPeer>> ProbeBridgedPeersAsync(
        CancellationToken cancellationToken = default) =>
        ProbeBridgedPeersCoreAsync(fromBackgroundTimer: false, cancellationToken);

    private async Task<IReadOnlyList<DiscoveredPeer>> ProbeBridgedPeersCoreAsync(
        bool fromBackgroundTimer,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return Array.Empty<DiscoveredPeer>();
        if (fromBackgroundTimer && _isRadioQuietRequired())
        {
            return Snapshot.BridgedPeers;
        }

        // Apply any band change deferred while a transfer was busy.
        HotspotBandPreference? deferredPref = null;
        string? hostNameForDeferred = null;
        lock (_gate)
        {
            if (_pendingBandPreference.HasValue && _snapshot.IsHosting && !_isTransferBusy())
            {
                deferredPref = _pendingBandPreference.Value;
                _pendingBandPreference = null;
                hostNameForDeferred = _activeHostDeviceName ?? _snapshot.ActiveHostDisplayName;
            }
        }
        if (deferredPref.HasValue)
        {
            await StartHostingBridgeAsync(hostNameForDeferred, deferredPref.Value, cancellationToken).ConfigureAwait(false);
        }

        DirectBridgeSnapshot current = Snapshot;
        string? targetIp = _hotspotService.ActiveHost?.LocalIpAddress ?? current.ActiveLocalIp;
        string? expectedTag;
        bool checkClientLink;
        string? activeBridgeSsid;
        lock (_gate)
        {
            expectedTag = _currentSessionNonce;
            checkClientLink = !_snapshot.IsHosting &&
                              !string.IsNullOrWhiteSpace(_snapshot.ActiveBridgeSsid) &&
                              _snapshot.Phase is DirectBridgePhase.Bridged
                                  or DirectBridgePhase.BridgedWaitingForGlide
                                  or DirectBridgePhase.FirewallSuspected;
            activeBridgeSsid = _snapshot.ActiveBridgeSsid;
        }

        // Link supervision for joined clients.
        if (checkClientLink && !string.IsNullOrWhiteSpace(activeBridgeSsid))
        {
            string? connectedSsid = null;
            try
            {
                connectedSsid = await _scanner.GetConnectedSsidAsync(cancellationToken).ConfigureAwait(false);
            }
            catch { }

            bool shouldRecover = false;
            lock (_gate)
            {
                if (string.Equals(connectedSsid, activeBridgeSsid, StringComparison.Ordinal))
                {
                    _sawAssociatedBridgeSsid = true;
                    _consecutiveDisconnectObservations = 0;
                    _linkChangeSignaled = false;
                }
                else if (_sawAssociatedBridgeSsid || _linkChangeSignaled)
                {
                    _consecutiveDisconnectObservations++;
                    if (_linkChangeSignaled || _consecutiveDisconnectObservations >= 2)
                    {
                        shouldRecover = true;
                        _linkChangeSignaled = false;
                        _consecutiveDisconnectObservations = 0;
                    }
                }
            }

            if (shouldRecover)
            {
                _ = Task.Run(() => RecoverClientLinkAsync(activeBridgeSsid), CancellationToken.None);
                return Snapshot.BridgedPeers;
            }
        }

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

        IReadOnlyList<DiscoveredPeer> matched = MergeAndFilterPeers(probed, _getCurrentPeers(), targetIp, expectedTag, current.GatewayIp);

        // If client still sees 0 peers via broadcast probe, also try a quick unicast probe to the gateway.
        if (matched.Count == 0 && !current.IsHosting && _probeUnicastPeerAsync != null && parsedIp != null)
        {
            IPAddress? gwIp = TryParseIpv4(current.GatewayIp) ?? DeriveGatewayIp(parsedIp);
            if (gwIp != null && !gwIp.Equals(parsedIp))
            {
                try
                {
                    IReadOnlyList<DiscoveredPeer> unicast = await _probeUnicastPeerAsync(
                        parsedIp, gwIp, TimeSpan.FromMilliseconds(500), _handshakeInterval, cancellationToken).ConfigureAwait(false);
                    matched = MergeAndFilterPeers(unicast, _getCurrentPeers(), targetIp, expectedTag, gwIp.ToString());
                }
                catch { }
            }
        }

        HotspotActiveLinkTelemetry? telemetry = await SafeGetTelemetryAsync(cancellationToken).ConfigureAwait(false);
        HotspotBandScoreResult? score = telemetry != null ? HotspotBandScorer.EvaluateActiveLink(telemetry) : null;

        bool triggerDownshift = false;
        bool isHostingNow;
        string? activeHostName;
        HotspotBandPreference activePref;
        bool alreadyDownshifted;
        if (score != null && HotspotBandScorer.HasMeasuredSignal(telemetry))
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
                activeHostName = _activeHostDeviceName ?? _snapshot.ActiveHostDisplayName;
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
                activeHostName = _activeHostDeviceName ?? _snapshot.ActiveHostDisplayName;
            }
        }

        bool clearHostFirewallWarning = false;
        if (current.IsHosting && current.Failure?.Code == DirectBridgeFailureCode.FirewallBlockedLocal)
        {
            try
            {
                BridgeFirewallStatus fwStatus = await _hotspotService.CheckFirewallReadinessAsync(cancellationToken).ConfigureAwait(false);
                if (fwStatus.IsReady)
                {
                    clearHostFirewallWarning = true;
                }
            }
            catch { }
        }

        UpdateSnapshot(s =>
        {
            DirectBridgePhase nextPhase = s.Phase switch
            {
                DirectBridgePhase.HostingWaitingForPeer when matched.Count > 0 => DirectBridgePhase.Bridged,
                DirectBridgePhase.Bridged when matched.Count == 0 && s.IsHosting => DirectBridgePhase.HostingWaitingForPeer,
                DirectBridgePhase.Bridged when matched.Count == 0 => DirectBridgePhase.BridgedWaitingForGlide,
                DirectBridgePhase.HandshakingPeer or DirectBridgePhase.FirewallSuspected or DirectBridgePhase.BridgedWaitingForGlide or DirectBridgePhase.NoBridgesFound when matched.Count > 0 => DirectBridgePhase.Bridged,
                _ => s.Phase
            };

            string nextStatus = triggerDownshift && !isHostingNow
                ? $"Weak 5 GHz signal (Score {score!.Score}/100) — move closer or switch host to 2.4 GHz Long-Range."
                : matched.Count > 0
                    ? matched.Count == 1
                        ? $"Bridged with {matched[0].DeviceName} ({matched[0].Host})."
                        : $"Bridged with {matched.Count} Glide devices."
                    : s.IsHosting
                        ? $"Hotspot Share ready as '{s.ActiveHostDisplayName}'. Click 'Join Hotspot Share' on the other device."
                        : nextPhase == DirectBridgePhase.BridgedWaitingForGlide
                            ? $"Wi-Fi bridged to '{s.ActiveHostDisplayName}'" +
                                (string.IsNullOrWhiteSpace(s.ActiveLocalIp) ? "" : $" ({s.ActiveLocalIp})") +
                                " — waiting for Glide on the other device…"
                            : s.StatusMessage;

            DirectBridgeFailure? nextFailure =
                (nextPhase == DirectBridgePhase.Bridged && s.Failure?.Code != DirectBridgeFailureCode.FirewallBlockedLocal) ||
                clearHostFirewallWarning
                    ? null
                    : s.Failure;
            IReadOnlyList<BridgeStep> steps = s.IsHosting
                ? BuildHostSteps(nextPhase, s.ActiveBridgeSsid, s.ActiveLocalIp, nextFailure)
                : BuildJoinSteps(nextPhase, s.ActiveBridgeSsid, s.ActiveLocalIp, nextFailure);

            return s with
            {
                Phase = nextPhase,
                BridgedPeers = matched,
                ActiveBand = !string.IsNullOrWhiteSpace(telemetry?.Band) ? telemetry.Band : s.ActiveBand,
                ActiveLinkTelemetry = telemetry ?? s.ActiveLinkTelemetry,
                ActiveLinkScore = score ?? s.ActiveLinkScore,
                StatusMessage = nextStatus,
                Failure = nextFailure,
                Steps = steps,
                TimestampUtc = _timeProvider.GetUtcNow()
            };
        });

        if (triggerDownshift && isHostingNow)
        {
            await StartHostingBridgeAsync(
                activeHostName,
                HotspotBandPreference.TwoPointFourGhzLongRange,
                cancellationToken).ConfigureAwait(false);
            UpdateSnapshot(s => s with
            {
                AutoDownshiftedTo24Ghz = true,
                BandPreference = activePref,
                StatusMessage = "Weak 5 GHz signal detected — switched bridge to 2.4 GHz Long-Range (same network name).",
                TimestampUtc = _timeProvider.GetUtcNow()
            });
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

        string? expectedTag;
        lock (_gate) expectedTag = _currentSessionNonce;

        IReadOnlyList<DiscoveredPeer> matched = FilterAndRankPeers(discoverySnapshot.Peers, activeIp, expectedTag, current.GatewayIp);
        UpdateSnapshot(s =>
        {
            if (PeerListsEqual(s.BridgedPeers, matched)) return s;

            DirectBridgePhase nextPhase = s.Phase switch
            {
                DirectBridgePhase.HostingWaitingForPeer when matched.Count > 0 => DirectBridgePhase.Bridged,
                DirectBridgePhase.Bridged when matched.Count == 0 && s.IsHosting => DirectBridgePhase.HostingWaitingForPeer,
                DirectBridgePhase.Bridged when matched.Count == 0 => DirectBridgePhase.BridgedWaitingForGlide,
                DirectBridgePhase.HandshakingPeer or DirectBridgePhase.FirewallSuspected or DirectBridgePhase.BridgedWaitingForGlide or DirectBridgePhase.NoBridgesFound when matched.Count > 0 => DirectBridgePhase.Bridged,
                _ => s.Phase
            };

            string nextStatus = matched.Count > 0
                ? $"Bridged with {matched[0].DeviceName} ({matched[0].Host})."
                : s.IsHosting
                    ? $"Hotspot Share ready as '{s.ActiveHostDisplayName}'. Click 'Join Hotspot Share' on the other device."
                    : nextPhase == DirectBridgePhase.BridgedWaitingForGlide
                        ? $"Wi-Fi bridged to '{s.ActiveHostDisplayName}'" +
                            (string.IsNullOrWhiteSpace(s.ActiveLocalIp) ? "" : $" ({s.ActiveLocalIp})") +
                            " — waiting for Glide on the other device…"
                        : s.StatusMessage;

            DirectBridgeFailure? nextFailure =
                nextPhase == DirectBridgePhase.Bridged && s.Failure?.Code != DirectBridgeFailureCode.FirewallBlockedLocal
                    ? null
                    : s.Failure;
            IReadOnlyList<BridgeStep> steps = s.IsHosting
                ? BuildHostSteps(nextPhase, s.ActiveBridgeSsid, s.ActiveLocalIp, nextFailure)
                : BuildJoinSteps(nextPhase, s.ActiveBridgeSsid, s.ActiveLocalIp, nextFailure);

            return s with
            {
                Phase = nextPhase,
                BridgedPeers = matched,
                Failure = nextFailure,
                StatusMessage = nextStatus,
                Steps = steps,
                TimestampUtc = _timeProvider.GetUtcNow()
            };
        });
    }

    public async Task DisconnectBridgeAsync(CancellationToken cancellationToken = default)
    {
        StopBridgeWatchTimer();
        CancelActiveOperation();

        string? ephemeralSsid;
        PreviousNetworkSnapshot? previousNetwork;
        lock (_gate)
        {
            ephemeralSsid = _activeEphemeralProfileSsid;
            _activeEphemeralProfileSsid = null;
            previousNetwork = _previousNetwork;
            _previousNetwork = null;
            _currentSessionNonce = null;
            _pendingBandPreference = null;
            _recentLinkScores.Clear();
            _alreadyDownshiftedThisSession = false;
            _sawAssociatedBridgeSsid = false;
            _linkChangeSignaled = false;
            _consecutiveDisconnectObservations = 0;
        }

        NotifySessionTagChanged(null);

        if (Volatile.Read(ref _disposed) == 0)
        {
            HotspotBandPreference retainedPref = BandPreference;
            UpdateSnapshot(_ => DirectBridgeSnapshot.Initial with
            {
                BandPreference = retainedPref,
                StatusMessage = "Hotspot Share stopped.",
                TimestampUtc = _timeProvider.GetUtcNow()
            });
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
            GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(ephemeralSsid))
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

        string? restoredMessage = null;
        if (previousNetwork != null)
        {
            try
            {
                (bool ok, _) = await _hotspotService.RestorePreviousNetworkAsync(previousNetwork, cancellationToken)
                    .ConfigureAwait(false);
                if (ok)
                {
                    string display = !string.IsNullOrWhiteSpace(previousNetwork.Ssid)
                        ? previousNetwork.Ssid
                        : previousNetwork.ProfileOrUuid;
                    restoredMessage = $"Reconnected to {display}";
                    _diagnostics.Record(_timeProvider.GetUtcNow(), "disconnect", "restored", restoredMessage);
                }
            }
            catch
            {
                // Best-effort restore.
            }
        }

        if (restoredMessage != null && Volatile.Read(ref _disposed) == 0)
        {
            UpdateSnapshot(s => s.Phase == DirectBridgePhase.Idle
                ? s with
                {
                    StatusMessage = restoredMessage,
                    RestoredNetworkMessage = restoredMessage,
                    TimestampUtc = _timeProvider.GetUtcNow()
                }
                : s);
        }
    }

    private async Task<bool> ConnectToBridgeInternalAsync(
        DirectBridgeCandidate candidate,
        IReadOnlyList<DirectBridgeCandidate> retainedCandidates,
        CancellationToken opToken)
    {
        string derivedPassphrase = GlideHotspotBridgeCodec.DeriveBridgePassphrase(candidate.Network.Ssid);
        string sessionNonce = GlideHotspotBridgeCodec.TryGetSessionTag(candidate.Network.Ssid) ?? candidate.SessionNonce;
        string? previousEphemeralSsid;
        bool shouldCapturePrevious;
        lock (_gate)
        {
            previousEphemeralSsid = _activeEphemeralProfileSsid;
            _activeEphemeralProfileSsid = candidate.Network.Ssid;
            _currentSessionNonce = sessionNonce;
            _secretsToRedact.Add(derivedPassphrase);
            shouldCapturePrevious = _previousNetwork == null;
            _sawAssociatedBridgeSsid = false;
            _linkChangeSignaled = false;
            _consecutiveDisconnectObservations = 0;
        }

        NotifySessionTagChanged(sessionNonce);

        if (shouldCapturePrevious)
        {
            try
            {
                PreviousNetworkSnapshot? captured = await _hotspotService.CapturePreviousNetworkAsync(opToken).ConfigureAwait(false);
                if (captured != null && !GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(captured.Ssid ?? captured.ProfileOrUuid))
                {
                    lock (_gate) _previousNetwork ??= captured;
                    _diagnostics.Record(_timeProvider.GetUtcNow(), "join", "captured_previous", captured.Ssid ?? captured.ProfileOrUuid);
                }
            }
            catch
            {
                // Best-effort capture.
            }
        }

        if (!string.IsNullOrWhiteSpace(previousEphemeralSsid) &&
            !string.Equals(previousEphemeralSsid, candidate.Network.Ssid, StringComparison.Ordinal) &&
            GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(previousEphemeralSsid))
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
            GatewayIp = null,
            Candidates = Array.Empty<DirectBridgeCandidate>(),
            BridgedPeers = Array.Empty<DiscoveredPeer>(),
            Failure = null,
            StatusMessage = $"Bridging to '{candidate.HostDisplayName}'...",
            Diagnostic = null,
            Steps = BuildJoinSteps(DirectBridgePhase.ConnectingBridge, candidate.Network.Ssid, null, null),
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
                if (GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(candidate.Network.Ssid))
                {
                    try
                    {
                        await _hotspotService.CleanupEphemeralProfileAsync(candidate.Network.Ssid, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch { }
                }

                DirectBridgeFailure failure = joinResult.Failure ?? new DirectBridgeFailure(
                    DirectBridgeFailureCode.AssociationTimeout,
                    "Could not join Hotspot Share",
                    joinResult.Message,
                    DirectBridgeFixAction.Retry,
                    joinResult.Message);
                _diagnostics.Record(_timeProvider.GetUtcNow(), "join", failure.Code.ToString(), failure.TechnicalDetail);
                UpdateSnapshot(s => s with
                {
                    Phase = DirectBridgePhase.Error,
                    Candidates = retainedCandidates,
                    StatusMessage = joinResult.Message,
                    Diagnostic = failure.TechnicalDetail,
                    Failure = failure,
                    Steps = BuildJoinSteps(DirectBridgePhase.Error, candidate.Network.Ssid, null, failure),
                    TimestampUtc = _timeProvider.GetUtcNow()
                });
                return false;
            }

            string? localIpText = joinResult.LocalIpAddress;
            IPAddress? localIp = TryParseIpv4(localIpText);
            IPAddress? gatewayIp = TryParseIpv4(joinResult.GatewayIpAddress) ?? DeriveGatewayIp(localIp);
            string? gatewayIpText = gatewayIp?.ToString();

            UpdateSnapshot(s => s with
            {
                Phase = DirectBridgePhase.HandshakingPeer,
                ActiveBridgeSsid = candidate.Network.Ssid,
                ActiveHostDisplayName = candidate.HostDisplayName,
                ActiveLocalIp = localIpText,
                GatewayIp = gatewayIpText,
                Failure = null,
                StatusMessage = string.IsNullOrWhiteSpace(localIpText)
                    ? $"Wi-Fi bridged to '{candidate.HostDisplayName}'. Handshaking with Glide..."
                    : $"Wi-Fi bridged to '{candidate.HostDisplayName}' ({localIpText}). Discovering Glide...",
                Diagnostic = null,
                Steps = BuildJoinSteps(DirectBridgePhase.HandshakingPeer, candidate.Network.Ssid, localIpText, null),
                TimestampUtc = _timeProvider.GetUtcNow()
            });

            IReadOnlyList<DiscoveredPeer> matched = await RunHandshakeAsync(localIp, gatewayIp, localIpText, sessionNonce, opToken).ConfigureAwait(false);
            if (matched.Count > 0)
            {
                HotspotActiveLinkTelemetry? telemetry = await SafeGetTelemetryAsync(opToken).ConfigureAwait(false);
                HotspotBandScoreResult? score = telemetry != null ? HotspotBandScorer.EvaluateActiveLink(telemetry) : null;
                string activeBand = !string.IsNullOrWhiteSpace(telemetry?.Band)
                    ? telemetry.Band
                    : candidate.Network.Band;
                _diagnostics.Record(_timeProvider.GetUtcNow(), "handshake", "ready", $"peer={matched[0].Host}:{matched[0].Port};tag={matched[0].BridgeSessionTag ?? "legacy"}");
                UpdateSnapshot(s => s with
                {
                    Phase = DirectBridgePhase.Bridged,
                    ActiveBridgeSsid = candidate.Network.Ssid,
                    ActiveHostDisplayName = candidate.HostDisplayName,
                    ActiveLocalIp = localIpText,
                    GatewayIp = gatewayIpText,
                    ActiveBand = string.IsNullOrWhiteSpace(activeBand) ? s.ActiveBand : activeBand,
                    ActiveLinkTelemetry = telemetry,
                    ActiveLinkScore = score,
                    Candidates = Array.Empty<DirectBridgeCandidate>(),
                    BridgedPeers = matched,
                    Failure = null,
                    StatusMessage = $"Bridged with {matched[0].DeviceName} ({matched[0].Host}).",
                    Diagnostic = null,
                    Steps = BuildJoinSteps(DirectBridgePhase.Bridged, candidate.Network.Ssid, localIpText, null),
                    TimestampUtc = _timeProvider.GetUtcNow()
                });
                StartBridgeWatchTimer();
                return true;
            }

            // No Glide reply within handshake window: diagnose local vs remote firewall.
            BridgeFirewallStatus? fwStatus = null;
            try
            {
                fwStatus = await _hotspotService.CheckFirewallReadinessAsync(opToken).ConfigureAwait(false);
            }
            catch { }

            if (fwStatus is { IsReady: false })
            {
                var fwFailure = new DirectBridgeFailure(
                    DirectBridgeFailureCode.FirewallBlockedLocal,
                    "Allow Hotspot Share in Windows Firewall",
                    fwStatus.Detail,
                    fwStatus.CanRepairInApp ? DirectBridgeFixAction.RepairFirewall : DirectBridgeFixAction.Retry,
                    fwStatus.RepairCommandHint ?? fwStatus.Detail);
                _diagnostics.Record(_timeProvider.GetUtcNow(), "handshake", fwFailure.Code.ToString(), fwFailure.TechnicalDetail);
                UpdateSnapshot(s => s with
                {
                    Phase = DirectBridgePhase.FirewallSuspected,
                    ActiveBridgeSsid = candidate.Network.Ssid,
                    ActiveHostDisplayName = candidate.HostDisplayName,
                    ActiveLocalIp = localIpText,
                    GatewayIp = gatewayIpText,
                    BridgedPeers = Array.Empty<DiscoveredPeer>(),
                    Failure = fwFailure,
                    StatusMessage = fwFailure.Explanation,
                    Diagnostic = fwFailure.TechnicalDetail,
                    Steps = BuildJoinSteps(DirectBridgePhase.FirewallSuspected, candidate.Network.Ssid, localIpText, fwFailure),
                    TimestampUtc = _timeProvider.GetUtcNow()
                });
                StartBridgeWatchTimer();
                return true;
            }

            bool gatewayInArp = false;
            if (gatewayIp != null)
            {
                try
                {
                    gatewayInArp = _isNeighborReachable != null && _isNeighborReachable(gatewayIp);
                }
                catch { }
            }

            if (gatewayInArp)
            {
                var remoteFw = new DirectBridgeFailure(
                    DirectBridgeFailureCode.FirewallSuspectedRemote,
                    "Connected to Wi-Fi, but Glide did not reply",
                    $"Host '{candidate.HostDisplayName}' ({gatewayIpText}) is reachable on Wi-Fi, so its firewall may be blocking UDP 45848 / TCP 42424 or Glide may not be running there.",
                    DirectBridgeFixAction.Retry,
                    $"ARP reachable at {gatewayIpText}; 0 Glide beacon replies within {_handshakeTimeout.TotalSeconds:0.#}s.");
                _diagnostics.Record(_timeProvider.GetUtcNow(), "handshake", remoteFw.Code.ToString(), remoteFw.TechnicalDetail);
                UpdateSnapshot(s => s with
                {
                    Phase = DirectBridgePhase.FirewallSuspected,
                    ActiveBridgeSsid = candidate.Network.Ssid,
                    ActiveHostDisplayName = candidate.HostDisplayName,
                    ActiveLocalIp = localIpText,
                    GatewayIp = gatewayIpText,
                    BridgedPeers = Array.Empty<DiscoveredPeer>(),
                    Failure = remoteFw,
                    StatusMessage = remoteFw.Explanation,
                    Diagnostic = remoteFw.TechnicalDetail,
                    Steps = BuildJoinSteps(DirectBridgePhase.FirewallSuspected, candidate.Network.Ssid, localIpText, remoteFw),
                    TimestampUtc = _timeProvider.GetUtcNow()
                });
                StartBridgeWatchTimer();
                return true;
            }

            UpdateSnapshot(s => s with
            {
                Phase = DirectBridgePhase.BridgedWaitingForGlide,
                ActiveBridgeSsid = candidate.Network.Ssid,
                ActiveHostDisplayName = candidate.HostDisplayName,
                ActiveLocalIp = localIpText,
                GatewayIp = gatewayIpText,
                BridgedPeers = Array.Empty<DiscoveredPeer>(),
                Failure = null,
                StatusMessage = $"Wi-Fi bridged to '{candidate.HostDisplayName}'" +
                    (string.IsNullOrWhiteSpace(localIpText) ? "" : $" ({localIpText})") +
                    " — waiting for Glide on the other device…",
                Diagnostic = null,
                Steps = BuildJoinSteps(DirectBridgePhase.BridgedWaitingForGlide, candidate.Network.Ssid, localIpText, null),
                TimestampUtc = _timeProvider.GetUtcNow()
            });
            StartBridgeWatchTimer();
            return true;
        }
        catch (OperationCanceledException) when (opToken.IsCancellationRequested)
        {
            if (GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(candidate.Network.Ssid))
            {
                try
                {
                    await _hotspotService.CleanupEphemeralProfileAsync(candidate.Network.Ssid, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch { }
            }
            return false;
        }
        catch (Exception ex)
        {
            if (GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(candidate.Network.Ssid))
            {
                try
                {
                    await _hotspotService.CleanupEphemeralProfileAsync(candidate.Network.Ssid, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch { }
            }
            var failure = new DirectBridgeFailure(
                DirectBridgeFailureCode.Unknown,
                $"Could not bridge to '{candidate.HostDisplayName}'",
                ex.Message,
                DirectBridgeFixAction.Retry,
                ex.ToString());
            _diagnostics.Record(_timeProvider.GetUtcNow(), "join", "exception", ex.Message);
            UpdateSnapshot(s => s with
            {
                Phase = DirectBridgePhase.Error,
                StatusMessage = $"Could not bridge to '{candidate.HostDisplayName}': {ex.Message}",
                Diagnostic = ex.Message,
                Failure = failure,
                Steps = BuildJoinSteps(DirectBridgePhase.Error, candidate.Network.Ssid, null, failure),
                TimestampUtc = _timeProvider.GetUtcNow()
            });
            return false;
        }
    }

    private async Task<IReadOnlyList<DiscoveredPeer>> RunHandshakeAsync(
        IPAddress? localIp,
        IPAddress? gatewayIp,
        string? localIpText,
        string sessionNonce,
        CancellationToken opToken)
    {
        if (_probeUnicastPeerAsync != null && localIp != null && gatewayIp != null && !gatewayIp.Equals(localIp))
        {
            try
            {
                IReadOnlyList<DiscoveredPeer> unicast = await _probeUnicastPeerAsync(
                    localIp,
                    gatewayIp,
                    _handshakeTimeout,
                    _handshakeInterval,
                    opToken).ConfigureAwait(false);
                IReadOnlyList<DiscoveredPeer> unicastMatched = MergeAndFilterPeers(unicast, _getCurrentPeers(), localIpText, sessionNonce, gatewayIp.ToString());
                if (unicastMatched.Count > 0)
                {
                    return unicastMatched;
                }
            }
            catch (OperationCanceledException) when (opToken.IsCancellationRequested)
            {
                throw;
            }
            catch { }
        }

        for (int attempt = 0; attempt < _maxHandshakeAttempts; attempt++)
        {
            opToken.ThrowIfCancellationRequested();

            IReadOnlyList<DiscoveredPeer> probed = await _probePeersAsync(localIp, _probeTimeout, opToken)
                .ConfigureAwait(false);
            IReadOnlyList<DiscoveredPeer> matched = MergeAndFilterPeers(probed, _getCurrentPeers(), localIpText, sessionNonce, gatewayIp?.ToString());
            if (matched.Count > 0)
            {
                return matched;
            }
        }

        return Array.Empty<DiscoveredPeer>();
    }

    private async Task RecoverClientLinkAsync(string ssid)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.CompareExchange(ref _recoveryInFlight, 1, 0) != 0) return;

        using CancellationTokenSource opCts = BeginExclusiveOperation(CancellationToken.None);
        CancellationToken opToken = opCts.Token;

        try
        {
            string derivedPassphrase = GlideHotspotBridgeCodec.DeriveBridgePassphrase(ssid);
            string sessionNonce = GlideHotspotBridgeCodec.TryGetSessionTag(ssid) ?? string.Empty;
            string hostName = Snapshot.ActiveHostDisplayName ?? ssid;
            DateTimeOffset deadline = _timeProvider.GetUtcNow() + _recoveryWindow;

            _diagnostics.Record(_timeProvider.GetUtcNow(), "recover", "started", $"ssid={ssid}");
            UpdateSnapshot(s => s with
            {
                Phase = DirectBridgePhase.Recovering,
                StatusMessage = $"Connection to '{hostName}' dropped. Reconnecting...",
                Failure = null,
                Steps = BuildJoinSteps(DirectBridgePhase.Recovering, ssid, null, null),
                TimestampUtc = _timeProvider.GetUtcNow()
            });

            int attempt = 0;
            while (_timeProvider.GetUtcNow() < deadline && !opToken.IsCancellationRequested)
            {
                attempt++;
                TimeSpan backoff = RecoveryBackoffSteps[Math.Min(attempt - 1, RecoveryBackoffSteps.Length - 1)];
                TimeSpan remaining = deadline - _timeProvider.GetUtcNow();
                if (remaining <= TimeSpan.Zero) break;

                try
                {
                    DesktopHotspotJoinResult rejoin = await _hotspotService.JoinHotspotAsync(
                        ssid,
                        derivedPassphrase,
                        HotspotInvitationCodec.SecurityWpa2,
                        opToken).ConfigureAwait(false);

                    if (rejoin.Succeeded)
                    {
                        IPAddress? localIp = TryParseIpv4(rejoin.LocalIpAddress);
                        IPAddress? gwIp = TryParseIpv4(rejoin.GatewayIpAddress) ?? DeriveGatewayIp(localIp);
                        IReadOnlyList<DiscoveredPeer> matched = await RunHandshakeAsync(
                            localIp, gwIp, rejoin.LocalIpAddress, sessionNonce, opToken).ConfigureAwait(false);

                        lock (_gate)
                        {
                            _sawAssociatedBridgeSsid = true;
                            _consecutiveDisconnectObservations = 0;
                            _linkChangeSignaled = false;
                        }

                        DirectBridgePhase restoredPhase = matched.Count > 0
                            ? DirectBridgePhase.Bridged
                            : DirectBridgePhase.BridgedWaitingForGlide;

                        _diagnostics.Record(_timeProvider.GetUtcNow(), "recover", "succeeded", $"attempt={attempt};peers={matched.Count}");
                        UpdateSnapshot(s => s with
                        {
                            Phase = restoredPhase,
                            ActiveLocalIp = rejoin.LocalIpAddress,
                            GatewayIp = gwIp?.ToString(),
                            BridgedPeers = matched,
                            Failure = null,
                            StatusMessage = matched.Count > 0
                                ? $"Reconnected with {matched[0].DeviceName} ({matched[0].Host})."
                                : $"Reconnected to '{hostName}' — waiting for Glide…",
                            Steps = BuildJoinSteps(restoredPhase, ssid, rejoin.LocalIpAddress, null),
                            TimestampUtc = _timeProvider.GetUtcNow()
                        });
                        StartBridgeWatchTimer();
                        return;
                    }
                }
                catch (OperationCanceledException) when (opToken.IsCancellationRequested)
                {
                    return;
                }
                catch { }

                TimeSpan sleep = backoff < remaining ? backoff : remaining;
                if (sleep > TimeSpan.Zero)
                {
                    await DelayAsync(sleep, opToken).ConfigureAwait(false);
                }
            }

            if (opToken.IsCancellationRequested) return;

            StopBridgeWatchTimer();
            if (GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(ssid))
            {
                try
                {
                    await _hotspotService.CleanupEphemeralProfileAsync(ssid, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch { }
            }
            var lostFailure = new DirectBridgeFailure(
                DirectBridgeFailureCode.LinkLost,
                "Hotspot Share connection lost",
                $"Could not reconnect to '{hostName}' within {(int)_recoveryWindow.TotalSeconds} seconds.",
                DirectBridgeFixAction.Retry,
                $"Exhausted {attempt} reconnect attempt(s) for '{ssid}'.");
            _diagnostics.Record(_timeProvider.GetUtcNow(), "recover", "exhausted", lostFailure.TechnicalDetail);
            UpdateSnapshot(s => s with
            {
                Phase = DirectBridgePhase.Failed,
                BridgedPeers = Array.Empty<DiscoveredPeer>(),
                Failure = lostFailure,
                StatusMessage = lostFailure.Explanation,
                Diagnostic = lostFailure.TechnicalDetail,
                Steps = BuildJoinSteps(DirectBridgePhase.Failed, ssid, null, lostFailure),
                TimestampUtc = _timeProvider.GetUtcNow()
            });
        }
        finally
        {
            EndExclusiveOperation(opCts);
            Interlocked.Exchange(ref _recoveryInFlight, 0);
        }
    }

    private void OnNetworkLinkChanged()
    {
        lock (_gate)
        {
            if (!_snapshot.IsHosting && !string.IsNullOrWhiteSpace(_snapshot.ActiveBridgeSsid))
            {
                _linkChangeSignaled = true;
            }
        }
    }

    private async Task DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        if (delay <= TimeSpan.Zero) return;
        await Task.Delay(delay, _timeProvider, ct).ConfigureAwait(false);
    }

    private void NotifySessionTagChanged(string? tag)
    {
        try { _onBridgeSessionTagChanged?.Invoke(tag); }
        catch { }
    }

    private static IReadOnlyList<BridgeStep> BuildHostSteps(
        DirectBridgePhase phase,
        string? ssid,
        string? localIp,
        DirectBridgeFailure? failure)
    {
        bool hasFailure = failure != null;
        return phase switch
        {
            DirectBridgePhase.Preflight =>
            [
                new("check", "Check", BridgeStepState.Active),
                new("start", "Start Hotspot Share", BridgeStepState.Pending),
                new("link", "Wi-Fi linked", BridgeStepState.Pending),
                new("glide", "Glide found", BridgeStepState.Pending),
                new("ready", "Ready", BridgeStepState.Pending)
            ],
            DirectBridgePhase.Blocked =>
            [
                new("check", "Check", BridgeStepState.Failed, failure?.Title),
                new("start", "Start Hotspot Share", BridgeStepState.Pending),
                new("link", "Wi-Fi linked", BridgeStepState.Pending),
                new("glide", "Glide found", BridgeStepState.Pending),
                new("ready", "Ready", BridgeStepState.Pending)
            ],
            DirectBridgePhase.StartingHost =>
            [
                new("check", "Check", BridgeStepState.Completed),
                new("start", "Start Hotspot Share", BridgeStepState.Active, ssid),
                new("link", "Wi-Fi linked", BridgeStepState.Pending),
                new("glide", "Glide found", BridgeStepState.Pending),
                new("ready", "Ready", BridgeStepState.Pending)
            ],
            DirectBridgePhase.HostingWaitingForPeer =>
            [
                new("check", "Check", failure != null ? BridgeStepState.Warning : BridgeStepState.Completed, failure?.Title),
                new("start", "Start Hotspot Share", BridgeStepState.Completed, ssid),
                new("link", "Wi-Fi linked", BridgeStepState.Completed, localIp),
                new("glide", "Glide found", BridgeStepState.Active, "Waiting for device"),
                new("ready", "Ready", BridgeStepState.Pending)
            ],
            DirectBridgePhase.Bridged =>
            [
                new("check", "Check", BridgeStepState.Completed),
                new("start", "Start Hotspot Share", BridgeStepState.Completed, ssid),
                new("link", "Wi-Fi linked", BridgeStepState.Completed, localIp),
                new("glide", "Glide found", BridgeStepState.Completed),
                new("ready", "Ready", BridgeStepState.Completed)
            ],
            DirectBridgePhase.Error or DirectBridgePhase.Failed =>
            [
                new("check", "Check", BridgeStepState.Completed),
                new("start", "Start Hotspot Share", hasFailure ? BridgeStepState.Failed : BridgeStepState.Completed, failure?.Title),
                new("link", "Wi-Fi linked", BridgeStepState.Pending),
                new("glide", "Glide found", BridgeStepState.Pending),
                new("ready", "Ready", BridgeStepState.Pending)
            ],
            _ => Array.Empty<BridgeStep>()
        };
    }

    private static IReadOnlyList<BridgeStep> BuildJoinSteps(
        DirectBridgePhase phase,
        string? ssid,
        string? localIp,
        DirectBridgeFailure? failure)
    {
        return phase switch
        {
            DirectBridgePhase.Preflight =>
            [
                new("check", "Check", BridgeStepState.Active),
                new("find", "Find bridge", BridgeStepState.Pending),
                new("link", "Wi-Fi linked", BridgeStepState.Pending),
                new("glide", "Glide found", BridgeStepState.Pending),
                new("ready", "Ready", BridgeStepState.Pending)
            ],
            DirectBridgePhase.Blocked =>
            [
                new("check", "Check", BridgeStepState.Failed, failure?.Title),
                new("find", "Find bridge", BridgeStepState.Pending),
                new("link", "Wi-Fi linked", BridgeStepState.Pending),
                new("glide", "Glide found", BridgeStepState.Pending),
                new("ready", "Ready", BridgeStepState.Pending)
            ],
            DirectBridgePhase.ScanningBridges =>
            [
                new("check", "Check", BridgeStepState.Completed),
                new("find", "Find bridge", BridgeStepState.Active, localIp),
                new("link", "Wi-Fi linked", BridgeStepState.Pending),
                new("glide", "Glide found", BridgeStepState.Pending),
                new("ready", "Ready", BridgeStepState.Pending)
            ],
            DirectBridgePhase.NoBridgesFound =>
            [
                new("check", "Check", BridgeStepState.Completed),
                new("find", "Find bridge", BridgeStepState.Warning, "None found"),
                new("link", "Wi-Fi linked", BridgeStepState.Pending),
                new("glide", "Glide found", BridgeStepState.Pending),
                new("ready", "Ready", BridgeStepState.Pending)
            ],
            DirectBridgePhase.BridgesFound =>
            [
                new("check", "Check", BridgeStepState.Completed),
                new("find", "Find bridge", BridgeStepState.Completed, "Select device"),
                new("link", "Wi-Fi linked", BridgeStepState.Pending),
                new("glide", "Glide found", BridgeStepState.Pending),
                new("ready", "Ready", BridgeStepState.Pending)
            ],
            DirectBridgePhase.ConnectingBridge =>
            [
                new("check", "Check", BridgeStepState.Completed),
                new("find", "Find bridge", BridgeStepState.Completed, ssid),
                new("link", "Wi-Fi linked", BridgeStepState.Active),
                new("glide", "Glide found", BridgeStepState.Pending),
                new("ready", "Ready", BridgeStepState.Pending)
            ],
            DirectBridgePhase.HandshakingPeer or DirectBridgePhase.BridgedWaitingForGlide =>
            [
                new("check", "Check", BridgeStepState.Completed),
                new("find", "Find bridge", BridgeStepState.Completed, ssid),
                new("link", "Wi-Fi linked", BridgeStepState.Completed, localIp),
                new("glide", "Glide found", BridgeStepState.Active),
                new("ready", "Ready", BridgeStepState.Pending)
            ],
            DirectBridgePhase.FirewallSuspected =>
            [
                new("check", "Check", BridgeStepState.Completed),
                new("find", "Find bridge", BridgeStepState.Completed, ssid),
                new("link", "Wi-Fi linked", BridgeStepState.Completed, localIp),
                new("glide", "Glide found", BridgeStepState.Warning, "Firewall?"),
                new("ready", "Ready", BridgeStepState.Pending)
            ],
            DirectBridgePhase.Recovering =>
            [
                new("check", "Check", BridgeStepState.Completed),
                new("find", "Find bridge", BridgeStepState.Completed, ssid),
                new("link", "Wi-Fi linked", BridgeStepState.Active, "Reconnecting"),
                new("glide", "Glide found", BridgeStepState.Pending),
                new("ready", "Ready", BridgeStepState.Pending)
            ],
            DirectBridgePhase.Bridged =>
            [
                new("check", "Check", BridgeStepState.Completed),
                new("find", "Find bridge", BridgeStepState.Completed, ssid),
                new("link", "Wi-Fi linked", BridgeStepState.Completed, localIp),
                new("glide", "Glide found", BridgeStepState.Completed),
                new("ready", "Ready", BridgeStepState.Completed)
            ],
            DirectBridgePhase.Error or DirectBridgePhase.Failed =>
            [
                new("check", "Check", BridgeStepState.Completed),
                new("find", "Find bridge", BridgeStepState.Completed, ssid),
                new("link", "Wi-Fi linked", BridgeStepState.Failed, failure?.Title),
                new("glide", "Glide found", BridgeStepState.Pending),
                new("ready", "Ready", BridgeStepState.Pending)
            ],
            _ => Array.Empty<BridgeStep>()
        };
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
        if (_isRadioQuietRequired()) return;
        if (Interlocked.CompareExchange(ref _watchTickInFlight, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await ProbeBridgedPeersCoreAsync(fromBackgroundTimer: true, CancellationToken.None).ConfigureAwait(false);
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
        string? localHotspotIp,
        string? expectedSessionTag,
        string? gatewayIp = null)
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
        return FilterAndRankPeers(merged.Values, localHotspotIp, expectedSessionTag, gatewayIp);
    }

    private static IReadOnlyList<DiscoveredPeer> FilterAndRankPeers(
        IEnumerable<DiscoveredPeer> peers,
        string? localHotspotIp,
        string? expectedSessionTag,
        string? gatewayIp = null)
    {
        return peers
            .Where(p => HotspotSubnetMatcher.MatchesHotspotPeer(p, localHotspotIp, expectedSessionTag, gatewayIp))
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

    private static IPAddress? DeriveGatewayIp(IPAddress? localIp)
    {
        if (localIp == null || localIp.AddressFamily != AddressFamily.InterNetwork) return null;
        byte[] b = localIp.GetAddressBytes();
        if (b[0] == 127) return null;
        return new IPAddress([b[0], b[1], b[2], 1]);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        if (_hotspotService is IBridgeNetworkEvents events)
        {
            events.NetworkLinkChanged -= OnNetworkLinkChanged;
        }

        StopBridgeWatchTimer();
        NotifySessionTagChanged(null);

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
            GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(ephemeralSsid))
        {
            try
            {
                _ = Task.Run(async () =>
                {
                    try { await _hotspotService.CleanupEphemeralProfileAsync(ephemeralSsid, CancellationToken.None).ConfigureAwait(false); }
                    catch { }
                }).Wait(TimeSpan.FromSeconds(2));
            }
            catch { }
        }
    }
}
