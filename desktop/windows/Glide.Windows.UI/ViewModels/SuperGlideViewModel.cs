using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using Glide.Core.Discovery;
using Glide.Core.Pairing;
using Glide.Core.Security;
using Glide.Desktop;
using Glide.Desktop.Network;
using Glide.Desktop.Pairing;
using Glide.Desktop.Services;
using Glide.Transport.Discovery;
using Glide.Transport.Pairing;
using Glide.Transport.Sockets;
using Glide.Windows.UI.Common;
using Glide.Windows.UI.Services;

namespace Glide.Windows.UI.ViewModels;

/// <summary>
/// Self-contained ViewModel for the independent Hotspot Share direct link experience.
/// Owns its own <see cref="DesktopPairingCoordinator"/> completely isolated from the
/// Wi-Fi Router &amp; Ethernet pairing coordinator in <see cref="MainViewModel"/>.
/// </summary>
public sealed class SuperGlideViewModel : ViewModelBase, IDisposable
{
    private readonly DesktopPairingCoordinator _pairing;
    private readonly IDesktopHotspotService _hotspotService;
    private readonly Func<DiscoveredPeer, TrustedDeviceViewModel?> _findTrustedPeer;
    private readonly Action<DiscoveredPeer> _onSendToPeer;
    private readonly Action _onPeerPaired;
    private readonly Action<Action> _runOnUi;
    private readonly Func<(string Ssid, string Passphrase, string Security)?>? _hostedCredentialsProvider;

    private string _renderedOwnQrUri = string.Empty;
    private string _effectiveOwnQrUri = string.Empty;
    private ImageSource? _ownPairQrImage;
    private HotspotPeerRowViewModel? _activeInlinePairingRow;
    private WifiCapabilityProfile? _localCapability;
    private HotspotActiveLinkTelemetry? _activeTelemetry;
    private WifiLinkAssessment? _activeAssessment;
    private bool _isFirewallWarningVisible;
    private string _firewallWarningText = string.Empty;
    private string _statusBannerText = "Connect phones and laptops directly at high speed — no router or cable needed.";
    private bool _isActive;
    private bool _autoKeepQrAliveWhileHosting;
    private bool _disposed;

    public DesktopPairingCoordinator PairingCoordinator => _pairing;

    public ObservableCollection<HotspotPeerRowViewModel> SuperGlidePeers { get; } = [];
    public ObservableCollection<GlideQuickConnectTargetViewModel> GlideHotspots { get; } = [];
    public ObservableCollection<DiscoveredHotspotViewModel> VisibleNetworks { get; } = [];

    public bool HasGlideHotspots => GlideHotspots.Count > 0;
    public bool HasNoGlideHotspots => GlideHotspots.Count == 0;
    public bool HasManualNetworks => VisibleNetworks.Count > 0;

    public RelayCommand ShowOwnSuperGlideCodeCommand { get; }
    public RelayCommand RefreshOwnSuperGlideCodeCommand { get; }
    public RelayCommand CancelOwnSuperGlideCodeCommand { get; }
    public RelayCommand CopyOwnSuperGlideLinkCommand { get; }
    public RelayCommand ApproveSuperGlidePairCommand { get; }
    public RelayCommand DeclineSuperGlidePairCommand { get; }
    public RelayCommand DismissOwnPairingResultCommand { get; }

    public SuperGlideViewModel(
        DesktopPersistentTrustManager? trustManager,
        DesktopInvitationManager invitationManager,
        MdnsDiscoveryService mdnsService,
        IDesktopHotspotService hotspotService,
        Func<CancellationToken, Task<TlsSocketListener>> ensureListenerAsync,
        Action releaseListener,
        Func<bool> isTransferBusy,
        Func<DiscoveredPeer, TrustedDeviceViewModel?> findTrustedPeer,
        Action<DiscoveredPeer> onSendToPeer,
        Action onPeerPaired,
        Action<Action> runOnUi,
        Func<(string Ssid, string Passphrase, string Security)?>? hostedCredentialsProvider = null)
    {
        _hotspotService = hotspotService ?? throw new ArgumentNullException(nameof(hotspotService));
        _findTrustedPeer = findTrustedPeer ?? throw new ArgumentNullException(nameof(findTrustedPeer));
        _onSendToPeer = onSendToPeer ?? throw new ArgumentNullException(nameof(onSendToPeer));
        _onPeerPaired = onPeerPaired ?? throw new ArgumentNullException(nameof(onPeerPaired));
        _runOnUi = runOnUi ?? throw new ArgumentNullException(nameof(runOnUi));
        _hostedCredentialsProvider = hostedCredentialsProvider;

        _pairing = new DesktopPairingCoordinator(
            trustManager,
            invitationManager,
            mdnsService,
            () => Environment.MachineName,
            ensureListenerAsync,
            releaseListener,
            isTransferBusy);

        _pairing.Changed += snapshot => _runOnUi(() => ApplyPairingSnapshot(snapshot));
        _pairing.PeerPaired += peer => _runOnUi(() =>
        {
            _activeInlinePairingRow?.MarkPaired();
            _activeInlinePairingRow = null;
            _onPeerPaired();
        });

        ShowOwnSuperGlideCodeCommand = new RelayCommand(() => _ = StartHostedQrAsync());
        RefreshOwnSuperGlideCodeCommand = new RelayCommand(() => _ = StartHostedQrAsync());
        CancelOwnSuperGlideCodeCommand = new RelayCommand(() =>
        {
            _autoKeepQrAliveWhileHosting = false;
            _activeInlinePairingRow = null;
            _pairing.Cancel();
        });
        CopyOwnSuperGlideLinkCommand = new RelayCommand(() =>
        {
            string uri = !string.IsNullOrWhiteSpace(_effectiveOwnQrUri)
                ? _effectiveOwnQrUri
                : _pairing.Snapshot.QrUri;
            if (!string.IsNullOrWhiteSpace(uri))
            {
                Clipboard.SetText(uri);
                StatusBannerText = "Hotspot Share link copied.";
            }
        });
        ApproveSuperGlidePairCommand = new RelayCommand(() => _pairing.Approve());
        DeclineSuperGlidePairCommand = new RelayCommand(() => _pairing.DeclineApproval());
        DismissOwnPairingResultCommand = new RelayCommand(() => _pairing.Cancel());

        RefreshLocalCapability();
    }

    public bool IsPairingSessionBusy =>
        _pairing.IsBusy || _pairing.IsReadyWindowActive || _activeInlinePairingRow != null;

    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }

    public string StatusBannerText
    {
        get => _statusBannerText;
        set => SetProperty(ref _statusBannerText, value);
    }

    /// <summary>
    /// Canonical QR payload rendered for Hotspot Share: wraps <c>glide://pair/v2#</c> inside
    /// <c>glide://hotspot/v1#</c> (with SSID and WPA2 passphrase) whenever this PC is hosting Hotspot Share.
    /// </summary>
    public string EffectiveOwnQrUri => _effectiveOwnQrUri;

    public bool HasHostedCredentialsInQr =>
        !string.IsNullOrWhiteSpace(_effectiveOwnQrUri) &&
        _effectiveOwnQrUri.StartsWith(HotspotInvitationCodec.Prefix, StringComparison.Ordinal);

    public string OwnQrHeaderText => HasHostedCredentialsInQr
        ? "Scan this QR code in Glide on your phone — joins Wi-Fi & connects automatically"
        : "Scan this QR code or enter the 6-digit code inside Hotspot Share on the other device";

    public bool IsShowingOwnPairCode => _pairing.Snapshot.Phase == DesktopPairingPhase.TargetReady;
    public bool HasPendingApproval => _pairing.Snapshot.Phase == DesktopPairingPhase.TargetApproval;
    public bool IsOwnPairVerifying => _pairing.Snapshot.Phase == DesktopPairingPhase.Verifying && _activeInlinePairingRow == null;
    public string OwnPairVerifyingMessage =>
        string.IsNullOrWhiteSpace(_pairing.Snapshot.PeerName)
            ? "Connecting and verifying on Hotspot Share…"
            : $"Waiting for approval on {_pairing.Snapshot.PeerName}…";
    public bool IsOwnPairResultVisible => _pairing.Snapshot.Phase is DesktopPairingPhase.Success or DesktopPairingPhase.Failed && _activeInlinePairingRow == null;
    public string OwnPairCode => _pairing.Snapshot.Code;
    public string OwnPairCodeExpiryText => _pairing.Snapshot.ExpiryText;
    public string OwnPairResultMessage => _pairing.Snapshot.Message;
    public string PendingApprovalPeerName => _pairing.Snapshot.PeerName;

    public ImageSource? OwnPairQrImage
    {
        get => _ownPairQrImage;
        private set
        {
            if (SetProperty(ref _ownPairQrImage, value))
            {
                OnPropertyChanged(nameof(IsOwnPairQrVisible));
            }
        }
    }

    public bool IsOwnPairQrVisible => IsShowingOwnPairCode && OwnPairQrImage != null;

    public WifiCapabilityProfile? LocalCapability
    {
        get => _localCapability;
        private set
        {
            if (SetProperty(ref _localCapability, value))
            {
                OnPropertyChanged(nameof(LocalWifiCapabilityText));
                RecomputeAssessment();
            }
        }
    }

    public string LocalWifiCapabilityText =>
        $"This PC: {WifiTechnologyAdvisor.FormatCapabilityLabel(_localCapability)}";

    public string ActiveWifiLinkSummaryText
    {
        get
        {
            if (_activeTelemetry == null)
            {
                return "No active wireless link telemetry yet.";
            }
            int linkRate = Math.Max(_activeTelemetry.RxRateMbps, _activeTelemetry.TxRateMbps);
            return _activeAssessment?.FormatCompactSummary(_activeTelemetry.Band, linkRate)
                   ?? _activeTelemetry.Band;
        }
    }

    public string ActiveWifiSuitabilityBadge => _activeAssessment?.SuitabilityBadge ?? string.Empty;
    public string ActiveWifiGuidanceText => _activeAssessment?.SuitabilityGuidance ?? string.Empty;
    public bool HasActiveWifiSuitability => !string.IsNullOrWhiteSpace(ActiveWifiSuitabilityBadge);
    public bool IsPeerTierLimited => _activeAssessment?.IsPeerTierLimited == true;
    public bool IsWifiNotRecommended => _activeAssessment?.Suitability == LinkSuitability.NotRecommended;

    public bool IsFirewallWarningVisible
    {
        get => _isFirewallWarningVisible;
        private set => SetProperty(ref _isFirewallWarningVisible, value);
    }

    public string FirewallWarningText
    {
        get => _firewallWarningText;
        private set => SetProperty(ref _firewallWarningText, value);
    }

    public async Task StartHostedQrAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        _autoKeepQrAliveWhileHosting = _hostedCredentialsProvider?.Invoke() is not null;
        await _pairing.StartReadyAsync(cancellationToken).ConfigureAwait(false);
    }

    public void NotifyHostedHotspotUpdated()
    {
        if (_disposed) return;
        if (_pairing.Snapshot.Phase == DesktopPairingPhase.TargetReady)
        {
            UpdateRenderedQr(_pairing.Snapshot.QrUri);
        }
    }

    public void NotifyHostedHotspotStopped()
    {
        _autoKeepQrAliveWhileHosting = false;
        if (_pairing.Snapshot.Phase == DesktopPairingPhase.TargetReady)
        {
            _pairing.Cancel();
        }
    }

    public void RefreshLocalCapability()
    {
        try
        {
            WifiCapabilityProfile? cap = _hotspotService.GetLocalWifiCapability();
            if (cap != null)
            {
                LocalCapability = cap;
            }
        }
        catch { }
    }

    public void UpdateLinkTelemetry(HotspotActiveLinkTelemetry? telemetry)
    {
        _activeTelemetry = telemetry;
        RecomputeAssessment();
    }

    public void UpdateFirewallStatus(BridgeFirewallStatus? status)
    {
        if (status is { IsReady: false })
        {
            IsFirewallWarningVisible = true;
            FirewallWarningText = status.Detail;
        }
        else
        {
            IsFirewallWarningVisible = false;
            FirewallWarningText = string.Empty;
        }
    }

    public void RebuildPeers(IEnumerable<DiscoveredPeer> peers)
    {
        // Preserve in-progress inline PIN input per endpoint across background refreshes.
        var previousPins = new Dictionary<string, (string Pin, bool Busy, string Status)>(StringComparer.OrdinalIgnoreCase);
        foreach (HotspotPeerRowViewModel existing in SuperGlidePeers)
        {
            previousPins[existing.EndpointText] = (existing.InlinePinInput, existing.IsPairingInProgress, existing.InlineStatusText);
        }

        SuperGlidePeers.Clear();
        foreach (DiscoveredPeer peer in peers)
        {
            bool isTrusted = _findTrustedPeer(peer) is not null;
            var row = new HotspotPeerRowViewModel(
                peer,
                isTrusted,
                onPairInline: r => _ = PairPeerInlineAsync(r),
                onSendInline: r => _onSendToPeer(r.Peer));

            if (!isTrusted && previousPins.TryGetValue(row.EndpointText, out var prev))
            {
                row.InlinePinInput = prev.Pin;
                row.IsPairingInProgress = prev.Busy;
                row.InlineStatusText = prev.Status;
            }
            SuperGlidePeers.Add(row);
        }
    }

    public void RebuildVisibleNetworks(IReadOnlyList<DiscoveredHotspotNetwork> networks, bool showAllWifi) =>
        RebuildHotspotCatalog(networks, Array.Empty<DiscoveredBleGlideHotspot>(), showAllWifi);

    public void RebuildHotspotCatalog(
        IReadOnlyList<DiscoveredHotspotNetwork> wifiNetworks,
        IReadOnlyList<DiscoveredBleGlideHotspot> bleHosts,
        bool showAllWifi)
    {
        bool hasStrong5Ghz = wifiNetworks.Any(static n =>
            WifiTechnologyAdvisor.IsHighFrequencyBand(n.Band) && n.SignalPercent >= 56);

        var matchedBleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalizedBleHosts = DeduplicateBleHosts(bleHosts);

        // Column 1: Application-originated hotspots (GLIDE-BR1-*, DIRECT-GL-*, GLIDE-*, AndroidShare_*, BLE hosts).
        GlideHotspots.Clear();
        List<DiscoveredHotspotNetwork> appHotspotNetworks = wifiNetworks.Where(static n => n.IsGlideHotspot).ToList();
        List<DiscoveredHotspotNetwork> nonAndroidShareAppNetworks = appHotspotNetworks
            .Where(static n => n.Kind != DiscoveredHotspotKind.AndroidLocalHotspot)
            .ToList();
        List<DiscoveredHotspotNetwork> androidShareNetworks = appHotspotNetworks
            .Where(static n => n.Kind == DiscoveredHotspotKind.AndroidLocalHotspot)
            .ToList();

        foreach (DiscoveredHotspotNetwork net in nonAndroidShareAppNetworks)
        {
            DiscoveredBleGlideHotspot? matchingBle = normalizedBleHosts.FirstOrDefault(b =>
                !matchedBleIds.Contains(b.Id) &&
                BleHostMatchesWifiNetwork(b, net));
            if (matchingBle != null)
            {
                matchedBleIds.Add(matchingBle.Id);
            }
            GlideHotspots.Add(new GlideQuickConnectTargetViewModel(net, matchingBle, _localCapability));
        }

        List<DiscoveredBleGlideHotspot> unmatchedBlePhoneGatt = normalizedBleHosts
            .Where(b => !matchedBleIds.Contains(b.Id) &&
                        b.HostPlatform == GlideBridgeHostPlatform.Phone &&
                        b.HasGattInvitation)
            .ToList();

        if (androidShareNetworks.Count == 1 && unmatchedBlePhoneGatt.Count == 1)
        {
            DiscoveredBleGlideHotspot mergedBle = unmatchedBlePhoneGatt[0];
            matchedBleIds.Add(mergedBle.Id);
            GlideHotspots.Add(new GlideQuickConnectTargetViewModel(androidShareNetworks[0], mergedBle, _localCapability));
        }
        else
        {
            foreach (DiscoveredHotspotNetwork androidNet in androidShareNetworks)
            {
                GlideHotspots.Add(new GlideQuickConnectTargetViewModel(androidNet, bleHost: null, _localCapability));
            }
        }

        foreach (DiscoveredBleGlideHotspot ble in normalizedBleHosts)
        {
            if (matchedBleIds.Contains(ble.Id)) continue;
            if (!ble.HasGattInvitation && string.IsNullOrWhiteSpace(ble.BridgeSsid)) continue;
            GlideHotspots.Add(new GlideQuickConnectTargetViewModel(wifiNetwork: null, ble, _localCapability));
        }

        // Column 2: User-initiated hotspots & other Wi-Fi networks (strictly disjoint from Column 1).
        VisibleNetworks.Clear();
        IEnumerable<DiscoveredHotspotNetwork> manualCandidates = wifiNetworks.Where(static n => !n.IsGlideHotspot);
        IEnumerable<DiscoveredHotspotNetwork> filtered = showAllWifi
            ? manualCandidates
            : manualCandidates.Where(static n => n.IsConnected || n.IsPhoneHotspot);
        foreach (DiscoveredHotspotNetwork item in filtered)
        {
            VisibleNetworks.Add(new DiscoveredHotspotViewModel(item, hasStrong5Ghz, _localCapability));
        }

        OnPropertyChanged(nameof(HasGlideHotspots));
        OnPropertyChanged(nameof(HasNoGlideHotspots));
        OnPropertyChanged(nameof(HasManualNetworks));
    }

    public async Task PairPeerInlineAsync(HotspotPeerRowViewModel row)
    {
        if (row == null || row.IsTrustedPeer || row.IsPairingInProgress) return;
        string pin = row.InlinePinInput.Trim();
        if (pin.Length != 6)
        {
            row.InlineStatusText = "Enter the 6-digit code shown on the other device.";
            return;
        }

        _activeInlinePairingRow = row;
        row.IsPairingInProgress = true;
        row.InlineStatusText = $"Verifying code with {row.DeviceName}...";
        StatusBannerText = $"Verifying Hotspot Share pairing with {row.DeviceName}...";

        try
        {
            _pairing.SelectPeer(row.Peer);
            await _pairing.PairWithSelectedPeerAsync(pin);
        }
        catch (Exception ex)
        {
            row.IsPairingInProgress = false;
            row.InlineStatusText = ex.Message;
            _activeInlinePairingRow = null;
        }
    }

    private string BuildEffectiveQrUri(string rawQrUri)
    {
        if (string.IsNullOrWhiteSpace(rawQrUri))
        {
            return string.Empty;
        }

        (string Ssid, string Passphrase, string Security)? hosted = _hostedCredentialsProvider?.Invoke();
        if (hosted is { } creds &&
            !string.IsNullOrWhiteSpace(creds.Ssid) &&
            rawQrUri.StartsWith(InvitationCodec.UriPrefixV2, StringComparison.Ordinal))
        {
            try
            {
                LanPairV2Invitation pairV2 = InvitationCodec.DecodePairV2(rawQrUri);
                return HotspotInvitationCodec.Encode(
                    HotspotInvitation.ForPairOnly(creds.Ssid, creds.Passphrase, pairV2, creds.Security));
            }
            catch
            {
                return rawQrUri;
            }
        }

        return rawQrUri;
    }

    private void UpdateRenderedQr(string rawQrUri)
    {
        string effective = BuildEffectiveQrUri(rawQrUri);
        if (!string.Equals(_renderedOwnQrUri, effective, StringComparison.Ordinal))
        {
            _renderedOwnQrUri = effective;
            _effectiveOwnQrUri = effective;
            OwnPairQrImage = string.IsNullOrWhiteSpace(effective)
                ? null
                : QrImageHelper.GenerateQrImageSource(effective);
            OnPropertyChanged(nameof(EffectiveOwnQrUri));
            OnPropertyChanged(nameof(HasHostedCredentialsInQr));
            OnPropertyChanged(nameof(OwnQrHeaderText));
        }
    }

    private void ApplyPairingSnapshot(DesktopPairingSnapshot snapshot)
    {
        // Auto-rotate an expired Hotspot Share QR window while this PC is actively hosting Hotspot Share
        // so the user never picks up their phone to find an expired QR screen.
        if (_autoKeepQrAliveWhileHosting &&
            !_disposed &&
            _activeInlinePairingRow == null &&
            snapshot.Phase == DesktopPairingPhase.Failed &&
            snapshot.Message.Contains("expired", StringComparison.OrdinalIgnoreCase) &&
            _hostedCredentialsProvider?.Invoke() is not null)
        {
            _ = _pairing.StartReadyAsync();
            return;
        }

        UpdateRenderedQr(snapshot.QrUri);

        if (_activeInlinePairingRow != null)
        {
            if (snapshot.Phase == DesktopPairingPhase.Success)
            {
                _activeInlinePairingRow.MarkPaired();
                StatusBannerText = snapshot.Message;
                _activeInlinePairingRow = null;
            }
            else if (snapshot.Phase is DesktopPairingPhase.Failed or DesktopPairingPhase.InitiatorPinEntry &&
                     !string.IsNullOrWhiteSpace(snapshot.Message))
            {
                _activeInlinePairingRow.IsPairingInProgress = false;
                _activeInlinePairingRow.InlineStatusText = snapshot.Message;
                StatusBannerText = snapshot.Message;
                _activeInlinePairingRow = null;
            }
        }
        else if (snapshot.Phase is DesktopPairingPhase.Success or DesktopPairingPhase.Failed)
        {
            StatusBannerText = snapshot.Message;
        }

        OnPropertyChanged(nameof(IsShowingOwnPairCode));
        OnPropertyChanged(nameof(HasPendingApproval));
        OnPropertyChanged(nameof(IsOwnPairVerifying));
        OnPropertyChanged(nameof(OwnPairVerifyingMessage));
        OnPropertyChanged(nameof(IsOwnPairResultVisible));
        OnPropertyChanged(nameof(OwnPairCode));
        OnPropertyChanged(nameof(OwnPairCodeExpiryText));
        OnPropertyChanged(nameof(OwnPairResultMessage));
        OnPropertyChanged(nameof(PendingApprovalPeerName));
        OnPropertyChanged(nameof(IsOwnPairQrVisible));
    }

    private static List<DiscoveredBleGlideHotspot> DeduplicateBleHosts(IReadOnlyList<DiscoveredBleGlideHotspot> raw)
    {
        if (raw.Count <= 1) return raw.ToList();
        return raw
            .OrderByDescending(static b => b.HasGattInvitation)
            .ThenByDescending(static b => b.LastSeenUtc)
            .ThenByDescending(static b => b.Rssi)
            .Aggregate(new List<DiscoveredBleGlideHotspot>(), static (acc, item) =>
            {
                string itemSlug = GlideHotspotBridgeCodec.SanitizeHostSlug(item.DisplayName, "Phone");
                int dupIndex = acc.FindIndex(e =>
                    (item.BluetoothAddress is { } addr && addr != 0 && e.BluetoothAddress == addr) ||
                    (!string.IsNullOrWhiteSpace(itemSlug) &&
                     !string.Equals(itemSlug, "Phone", StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(itemSlug, "Glide-Phone", StringComparison.OrdinalIgnoreCase) &&
                     ((!string.IsNullOrWhiteSpace(item.BridgeSsid) &&
                       string.Equals(e.BridgeSsid, item.BridgeSsid, StringComparison.OrdinalIgnoreCase)) ||
                      (string.Equals(
                           GlideHotspotBridgeCodec.SanitizeHostSlug(e.DisplayName, "Phone"),
                           itemSlug,
                           StringComparison.OrdinalIgnoreCase) &&
                       e.HostPlatform == item.HostPlatform))));
                if (dupIndex < 0)
                {
                    acc.Add(item);
                }
                else
                {
                    DiscoveredBleGlideHotspot existing = acc[dupIndex];
                    acc[dupIndex] = existing with
                    {
                        HasGattInvitation = existing.HasGattInvitation || item.HasGattInvitation,
                        BridgeSsid = !string.IsNullOrWhiteSpace(existing.BridgeSsid) ? existing.BridgeSsid : item.BridgeSsid,
                        HasHotspotCredentials = existing.HasHotspotCredentials || item.HasHotspotCredentials
                    };
                }
                return acc;
            });
    }

    private static bool BleHostMatchesWifiNetwork(DiscoveredBleGlideHotspot ble, DiscoveredHotspotNetwork net)
    {
        if (!string.IsNullOrWhiteSpace(ble.BridgeSsid) &&
            string.Equals(ble.BridgeSsid, net.Ssid, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (string.Equals(ble.DisplayName, net.DisplayLabel, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string bleSlug = GlideHotspotBridgeCodec.SanitizeHostSlug(ble.DisplayName, "Phone");
        string wifiSlug = net.DisplayLabel.Trim();
        if (string.IsNullOrWhiteSpace(bleSlug) || string.IsNullOrWhiteSpace(wifiSlug))
        {
            return false;
        }
        if (string.Equals(bleSlug, wifiSlug, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return (bleSlug.Length >= 4 && wifiSlug.StartsWith(bleSlug, StringComparison.OrdinalIgnoreCase)) ||
               (wifiSlug.Length >= 4 && bleSlug.StartsWith(wifiSlug, StringComparison.OrdinalIgnoreCase));
    }

    private void RecomputeAssessment()
    {
        _activeAssessment = _activeTelemetry != null
            ? HotspotBandScorer.AssessLink(_activeTelemetry, _localCapability)
            : null;
        OnPropertyChanged(nameof(ActiveWifiLinkSummaryText));
        OnPropertyChanged(nameof(ActiveWifiSuitabilityBadge));
        OnPropertyChanged(nameof(ActiveWifiGuidanceText));
        OnPropertyChanged(nameof(HasActiveWifiSuitability));
        OnPropertyChanged(nameof(IsPeerTierLimited));
        OnPropertyChanged(nameof(IsWifiNotRecommended));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pairing.Dispose();
    }
}
