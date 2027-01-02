using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Glide.Core.Discovery;
using Glide.Core.Pairing;
using Glide.Core.Security;
using Glide.Core.Storage;
using Glide.Desktop;
using Glide.Desktop.Network;
using Glide.Desktop.Pairing;
using Glide.Desktop.Services;
using Glide.Transport.Framing;
using Glide.Transport.Discovery;
using Glide.Transport.Sockets;
using Glide.Windows.UI.Common;
using Glide.Windows.UI.Services;
using Microsoft.Win32;

namespace Glide.Windows.UI.ViewModels;

public enum SendMethodChoice { None, QuickQr, Nearby, Trusted }
public enum PairDirectionChoice { UseInvitation, ShowThisPcQr }

public partial class MainViewModel : ViewModelBase, IDesktopTransferInteraction, IDisposable
{
    private string _currentTab = "Send";
    private readonly WindowsUiPreferencesStore _uiPreferences = new();
    private string _appearanceMode = "System";
    private string _peerHost = "127.0.0.1";
    private int _peerPort = LanDiscoveryConstants.DefaultPort;
    private bool _isListening;
    private int _listeningPort;
    private string _statusMessage = "Ready to share nearby.";
    private string _localIpText = "";

    private DesktopPersistentTrustManager? _trustManager;
    private string _localIdentityFingerprint = "Unavailable";
    private int _trustedDeviceCount;

    private bool _isTransferActive;
    private string _transferTitle = "";
    private double _totalProgress;
    private string _transferRateText = "";
    private string _remainingTimeText = "";
    private string _elapsedTimeText = "";
    private string _transferredBytesText = "";
    private string _currentFileName = "";
    private CancellationTokenSource? _activeTransferCts;
    private readonly DesktopTransferRuntime _transferRuntime = new();
    private bool _pendingTrustedSend;
    private TransferEvent.ProgressUpdated? _coalescedProgressEvent;
    private DesktopTransferProgress? _coalescedProgress;
    public DesktopTransferPresentation Transfer { get; } = new();
    private readonly DesktopStateStore _stateStore = new();
    private readonly Stopwatch _transferStopwatch = new();
    private readonly DesktopTransferRateCalculator _transferRateCalculator = new();
    private Guid _rateCalculatorRunId;
    private string _receiveDirectory = "";
    private int _listenerPortPreference = LanDiscoveryConstants.DefaultPort;

    private TlsSocketListener? _listener;
    private CancellationTokenSource? _invitationRotationCts;

    private readonly MdnsDiscoveryService _mdnsService = new();
    private readonly DesktopInvitationManager _pairInvitationManager = new();
    private readonly DesktopInvitationManager _superGlideInvitationManager = new();
    private readonly DesktopPairingCoordinator _pairing;
    public SuperGlideViewModel SuperGlide { get; }
    private readonly IDesktopHotspotService _hotspotService = new WindowsHotspotService();
    private readonly WindowsBleHotspotWatcher _bleHotspotWatcher = new();
    private readonly DesktopHotspotDiscoveryService _hotspotDiscovery;
    private readonly DesktopDirectBridgeService _directBridge;
    private HotspotDiscoverySnapshot _hotspotDiscoverySnapshot = HotspotDiscoverySnapshot.Initial;
    private DirectBridgeSnapshot _directBridgeSnapshot = DirectBridgeSnapshot.Initial;
    private CancellationTokenSource? _bleQuickConnectCts;
    private bool _isBleQuickConnecting;
    private bool _autoConnectOnBleDiscoveryPending;
    private long _autoConnectBleDeadlineTickMs;
    private const long AutoConnectBleWindowMs = 6_000;
    private bool _showAllWifiHotspots;
    private bool _isHotspotDiscoveryExpanded;
    private bool _showManualHotspotFallback;
    private bool _showHostManualCredentials;
    private DiscoveredHotspotViewModel? _selectedHotspotForJoin;
    private string _hotspotJoinPassphrase = "";
    private string _manualPasswordPromptSubtitle = "Enter the hotspot password to connect.";
    private bool _isPcHotspotActive;
    private bool _isPcHotspotBusy;
    private string _pcHotspotSsid = "";
    private string _pcHotspotPassphrase = "";
    private string _pcHotspotStatusText = "Start Hotspot Share so phones or another laptop can connect directly without a router or cable.";
    private int _disposed;
    private int _firewallRefreshInFlight;
    private string _pairPin = "";
    private string _pairAddress = "";
    private string _pairOnlyLink = "";
    private ImageSource? _pairOnlyQrImage;
    private string _renderedPairOnlyQrUri = "";
    private bool _isPairQrVisible;

    public DesktopPairingSnapshot Pairing => _pairing.Snapshot;
    public bool IsPairDiscovery => Pairing.Phase is DesktopPairingPhase.Scanning or DesktopPairingPhase.PeersFound or DesktopPairingPhase.Empty;
    public bool IsPairEmpty => Pairing.Phase == DesktopPairingPhase.Empty;
    public bool IsPairReady => Pairing.Phase == DesktopPairingPhase.TargetReady;
    public bool IsPairPinEntry => Pairing.Phase == DesktopPairingPhase.InitiatorPinEntry;
    public bool IsPairManualEntry => Pairing.Phase == DesktopPairingPhase.ManualEntry;
    public bool IsPairLinkEntry => Pairing.Phase == DesktopPairingPhase.UseLink;
    public bool IsPairApproval => Pairing.Phase == DesktopPairingPhase.TargetApproval;
    public bool IsPairVerifying => Pairing.Phase == DesktopPairingPhase.Verifying;
    public bool IsPairSuccess => Pairing.Phase == DesktopPairingPhase.Success;
    public bool IsPairFailed => Pairing.Phase == DesktopPairingPhase.Failed;
    public bool IsPairResult => Pairing.Phase is DesktopPairingPhase.Success or DesktopPairingPhase.Failed or DesktopPairingPhase.Verifying;
    public bool HasPairDiagnostic => !string.IsNullOrWhiteSpace(Pairing.Diagnostic);
    public bool IsPairQrUnavailable => IsPairReady && PairOnlyQrImage is null;
    public bool IsPairQrVisible { get => _isPairQrVisible; set => SetProperty(ref _isPairQrVisible, value); }
    public string PairPin { get => _pairPin; set => SetProperty(ref _pairPin, value); }
    public string PairAddress { get => _pairAddress; set => SetProperty(ref _pairAddress, value); }
    public string PairOnlyLink { get => _pairOnlyLink; set => SetProperty(ref _pairOnlyLink, value); }
    public ImageSource? PairOnlyQrImage { get => _pairOnlyQrImage; private set => SetProperty(ref _pairOnlyQrImage, value); }
    public ObservableCollection<DiscoveredPeerViewModel> DiscoveredPeers { get; } = [];

    private bool _isPairModalVisible;
    private string _pairInputUri = "";
    private string _activeInvitationUri = "";
    private LanInvitation? _activeInvitation;
    private LanInvitation? _pairedInvitation;
    private readonly DispatcherTimer _pairingExpiryTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DesktopSendRequest? _hostedSendRequest;
    private DiscoveredPeerViewModel? _selectedPeer;
    private TrustedDeviceViewModel? _selectedTrustedDevice;
    private SendMethodChoice _sendMethod;
    private PairDirectionChoice _pairDirection = PairDirectionChoice.UseInvitation;
    private bool _isTrustedDevicePickerVisible;
    private string _pairingStatusText = "Paste a current invitation, or choose a nearby device below.";
    private readonly LanInvitationAuthority _invitationAuthority = new();
    private CancellationTokenSource? _prewarmCts;
    private ImageSource? _pairingQrImage;
    private bool _isQrZoomModalVisible;

    public bool IsQrZoomModalVisible
    {
        get => _isQrZoomModalVisible;
        set => SetProperty(ref _isQrZoomModalVisible, value);
    }

    public ImageSource? PairingQrImage
    {
        get => _pairingQrImage;
        set => SetProperty(ref _pairingQrImage, value);
    }

    public ObservableCollection<TransferItemViewModel> SelectedFiles { get; } = [];
    public ActivityHistoryViewModel Activity { get; } = new();
    public DesktopConsentViewModel Consent { get; } = new(RunOnUi);
    public ObservableCollection<TrustedDeviceViewModel> TrustedDevices { get; } = [];
    public IReadOnlyList<string> AppearanceOptions { get; } = ["System", "Light", "Dark"];

    public RelayCommand SwitchTabCommand { get; }
    public RelayCommand AddFilesCommand { get; }
    public RelayCommand AddFolderCommand { get; }
    public RelayCommand RemoveFileCommand { get; }
    public RelayCommand ClearFilesCommand { get; }
    public RelayCommand SendFilesCommand { get; }
    public RelayCommand ToggleListenerCommand { get; }
    public RelayCommand BrowseReceiveFolderCommand { get; }
    public RelayCommand ToggleStopResumeTransferCommand { get; }
    public RelayCommand CancelTransferCommand { get; }
    public RelayCommand RetryTransferCommand { get; }
    public RelayCommand OpenTransferFolderCommand { get; }
    public RelayCommand OpenDownloadsCommand { get; }
    public RelayCommand ClearHistoryCommand { get; }
    public RelayCommand SelectActivityFilterCommand { get; }
    public RelayCommand OpenHistoryItemCommand { get; }
    public RelayCommand RevokeTrustedDeviceCommand { get; }
    public RelayCommand ShowPairModalCommand { get; }
    public RelayCommand CancelPairModalCommand { get; }
    public RelayCommand SubmitPairModalCommand { get; }
    public RelayCommand OpenReceiveFromInvitationCommand { get; }
    public RelayCommand PastePairingLinkCommand { get; }
    public RelayCommand ClearPairingCommand { get; }
    public RelayCommand SelectPeerCommand { get; }
    public RelayCommand SelectSendMethodCommand { get; }
    public RelayCommand ShowTrustedDevicePickerCommand { get; }
    public RelayCommand CloseTrustedDevicePickerCommand { get; }
    public RelayCommand SelectTrustedDeviceCommand { get; }
    public RelayCommand SendToTrustedDeviceCommand { get; }
    public RelayCommand ConnectSavedDeviceCommand { get; }
    public RelayCommand CloseSavedDeviceConnectCommand { get; }
    public RelayCommand ShowSavedDeviceQrCommand { get; }
    public RelayCommand ShowQuickShareQrCommand { get; }
    public RelayCommand SelectPairDirectionCommand { get; }
    public RelayCommand RefreshPeersCommand { get; }
    public RelayCommand RefreshQrCommand { get; }
    public RelayCommand ToggleQrZoomCommand { get; }
    public RelayCommand CopyPairingLinkCommand { get; }
    public RelayCommand FindPairDevicesCommand { get; }
    public RelayCommand ReadyToPairCommand { get; }
    public RelayCommand CancelPairCommand { get; }
    public RelayCommand SelectPairPeerCommand { get; }
    public RelayCommand SubmitPairPinCommand { get; }
    public RelayCommand ShowPairAddressCommand { get; }
    public RelayCommand SubmitPairAddressCommand { get; }
    public RelayCommand ShowPairLinkCommand { get; }
    public RelayCommand SubmitPairLinkCommand { get; }
    public RelayCommand CopyPairOnlyLinkCommand { get; }
    public RelayCommand PairRecoveryCommand { get; }
    public RelayCommand ApprovePairCommand { get; }
    public RelayCommand DeclinePairCommand { get; }
    public RelayCommand TogglePcHotspotCommand { get; }
    public RelayCommand CopyPcHotspotCredentialsCommand { get; }
    public RelayCommand ScanHotspotsCommand { get; }
    public RelayCommand JoinHotspotAutoFinderCommand { get; }
    public RelayCommand QuickConnectGlideHotspotCommand { get; }
    public RelayCommand OpenHotspotDiscoveryCommand { get; }
    public RelayCommand SelectHotspotToJoinCommand { get; }
    public RelayCommand ConfirmJoinHotspotCommand { get; }
    public RelayCommand CancelJoinHotspotCommand { get; }
    public RelayCommand RefreshHotspotPeersCommand { get; }
    public RelayCommand ConnectHotspotPeerCommand { get; }
    public RelayCommand ToggleDirectBridgeHostCommand { get; }
    public RelayCommand JoinDirectBridgeCommand { get; }
    public RelayCommand ConnectDirectBridgeCandidateCommand { get; }
    public RelayCommand DisconnectDirectBridgeCommand { get; }
    public RelayCommand StartBridgePairReadyCommand { get; }
    public RelayCommand ToggleManualHotspotFallbackCommand { get; }
    public RelayCommand ExecuteDirectBridgeFixCommand { get; }
    public RelayCommand CopyDirectBridgeDiagnosticsCommand { get; }
    public RelayCommand OpenDirectBridgeCommand { get; }
    public RelayCommand SelectBridgedTrustedPeerCommand { get; }

    public ObservableCollection<DiscoveredHotspotViewModel> VisibleHotspots { get; } = [];
    public ObservableCollection<HotspotPeerRowViewModel> HotspotPeers { get; } = [];
    public ObservableCollection<DirectBridgeCandidateViewModel> DirectBridgeCandidates { get; } = [];
    public ObservableCollection<BridgeStepViewModel> DirectBridgeSteps { get; } = [];
    private bool _lastBridgeActionWasHost;

    public bool ShowManualHotspotFallback
    {
        get => _showManualHotspotFallback;
        set
        {
            if (SetProperty(ref _showManualHotspotFallback, value) &&
                value &&
                VisibleHotspots.Count == 0 &&
                !IsHotspotScanning)
            {
                IsHotspotDiscoveryExpanded = true;
                _ = ScanHotspotsSafelyAsync();
            }
        }
    }

    public bool ShowHostManualCredentials
    {
        get => _showHostManualCredentials;
        set => SetProperty(ref _showHostManualCredentials, value);
    }

    private HotspotBandPreference _selectedBridgeBandMode = HotspotBandPreference.SmartAuto5GhzPriority;
    public ObservableCollection<BridgeBandOption> BridgeBandOptions { get; } =
    [
        new(HotspotBandPreference.SmartAuto5GhzPriority, "Smart Auto (5 GHz Priority)"),
        new(HotspotBandPreference.FiveGhzHighSpeed, "5 GHz High-Speed"),
        new(HotspotBandPreference.TwoPointFourGhzLongRange, "2.4 GHz Long-Range")
    ];

    public HotspotBandPreference SelectedBridgeBandMode
    {
        get => _selectedBridgeBandMode;
        set
        {
            if (SetProperty(ref _selectedBridgeBandMode, value))
            {
                _directBridge.BandPreference = value;
                if (IsDirectBridgeHosting && !IsTransferActive && !IsDirectBridgeBusy)
                {
                    _ = RehostBridgeForBandChangeAsync(value);
                }
            }
        }
    }

    public bool HasActiveBridgeLinkScore =>
        _directBridgeSnapshot.ActiveLinkScore is not null ||
        (_directBridgeSnapshot.IsActive && !string.IsNullOrWhiteSpace(_directBridgeSnapshot.ActiveBand));

    public string BridgeActiveBandLabel => _directBridgeSnapshot.ActiveBand ?? string.Empty;

    public string BridgeLinkScoreBadgeText
    {
        get
        {
            HotspotBandScoreResult? score = _directBridgeSnapshot.ActiveLinkScore;
            if (score == null)
            {
                return string.IsNullOrWhiteSpace(_directBridgeSnapshot.ActiveBand)
                    ? string.Empty
                    : $"Active Band: {_directBridgeSnapshot.ActiveBand}";
            }

            string rateText = score.EstimatedGoodputMbps > 0
                ? $" · ~{Math.Round(score.EstimatedGoodputMbps)} Mbps"
                : string.Empty;
            string rssiText = _directBridgeSnapshot.ActiveLinkTelemetry is { RssiDbm: < 0 } t
                ? $" · {t.RssiDbm} dBm"
                : string.Empty;
            return $"{score.BandSummaryLabel}{rssiText}{rateText} · Score {score.Score}/100 ({score.QualityRating})";
        }
    }

    public bool IsDirectBridgeHosting => _directBridgeSnapshot.IsHosting;
    public bool IsDirectBridgeBusy => _directBridgeSnapshot.IsBusy || IsPcHotspotBusy;
    public bool IsBleQuickConnecting
    {
        get => _isBleQuickConnecting;
        private set
        {
            if (SetProperty(ref _isBleQuickConnecting, value))
            {
                OnPropertyChanged(nameof(IsDirectBridgeCancelVisible));
                OnPropertyChanged(nameof(IsDirectBridgeIdleActionsVisible));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }
    public bool IsDirectBridgeActive => _directBridgeSnapshot.IsActive;
    public bool IsPhoneHotspotConnected => !IsDirectBridgeActive && _hotspotDiscoverySnapshot.IsConnectedToHotspot;
    public bool IsOfflineHotspotActive => IsDirectBridgeActive || IsPhoneHotspotConnected;
    public bool IsDirectBridgeIdleActionsVisible => !IsOfflineHotspotActive && !IsDirectBridgeBusy && !IsHotspotJoining && !IsBleQuickConnecting;
    public bool IsDirectBridgeCancelVisible => (IsDirectBridgeBusy || IsHotspotJoining || IsHotspotScanning || IsBleQuickConnecting) && !IsOfflineHotspotActive;
    public bool IsDirectBridgeConnectedBarVisible =>
        (_directBridgeSnapshot.IsHosting &&
         _directBridgeSnapshot.Phase is DirectBridgePhase.HostingWaitingForPeer or DirectBridgePhase.Bridged) ||
        IsDirectBridgeClientConnected;
    public bool IsDirectBridgeClientConnected =>
        (!_directBridgeSnapshot.IsHosting &&
         _directBridgeSnapshot.Phase is DirectBridgePhase.Bridged
             or DirectBridgePhase.BridgedWaitingForGlide
             or DirectBridgePhase.FirewallSuspected
             or DirectBridgePhase.Recovering) ||
        IsPhoneHotspotConnected;
    public bool HasDirectBridgeCandidates => DirectBridgeCandidates.Count > 0;
    public bool HasDirectBridgeSteps => DirectBridgeSteps.Count > 0;
    public bool IsDirectBridgeStepsVisible => HasDirectBridgeSteps && _directBridgeSnapshot.Phase != DirectBridgePhase.Bridged;
    public string DirectBridgeConnectedTitle
    {
        get
        {
            if (IsPhoneHotspotConnected)
            {
                return _hotspotDiscoverySnapshot.HotspotPeers.Count > 0
                    ? $"Connected to {FriendlyPeerNameFormatter.FormatDisplayName(_hotspotDiscoverySnapshot.HotspotPeers[0].DeviceName)}"
                    : $"Connected to {_hotspotDiscoverySnapshot.ConnectedSsid}";
            }
            if (_directBridgeSnapshot.Phase == DirectBridgePhase.Bridged && _directBridgeSnapshot.BridgedPeers.Count > 0)
            {
                return $"Connected to {FriendlyPeerNameFormatter.FormatDisplayName(_directBridgeSnapshot.BridgedPeers[0].DeviceName)}";
            }
            if (IsDirectBridgeHosting)
            {
                return "Hotspot Share active";
            }
            if (!IsDirectBridgeHosting &&
                _directBridgeSnapshot.Phase != DirectBridgePhase.StartingHost &&
                !string.IsNullOrWhiteSpace(_directBridgeSnapshot.ActiveHostDisplayName))
            {
                return $"Connected to {_directBridgeSnapshot.ActiveHostDisplayName}";
            }
            return "Hotspot Share active";
        }
    }
    public string DirectBridgeConnectedMetaText
    {
        get
        {
            if (IsPhoneHotspotConnected)
            {
                var phoneParts = new List<string>(3);
                if (!string.IsNullOrWhiteSpace(_hotspotDiscoverySnapshot.ConnectedSsid))
                    phoneParts.Add(_hotspotDiscoverySnapshot.ConnectedSsid);
                if (!string.IsNullOrWhiteSpace(_hotspotDiscoverySnapshot.ConnectedLocalIp))
                    phoneParts.Add(_hotspotDiscoverySnapshot.ConnectedLocalIp);
                if (_hotspotDiscoverySnapshot.HotspotPeers.Count == 0)
                    phoneParts.Add("Searching for Glide...");
                return phoneParts.Count > 0 ? string.Join(" · ", phoneParts) : HotspotDiscoveryStatusText;
            }
            var parts = new List<string>(3);
            string? band = !string.IsNullOrWhiteSpace(_directBridgeSnapshot.ActiveBand) &&
                           !string.Equals(_directBridgeSnapshot.ActiveBand, "Auto", StringComparison.OrdinalIgnoreCase)
                ? _directBridgeSnapshot.ActiveBand
                : _directBridgeSnapshot.ActiveLinkScore?.BandSummaryLabel;
            if (!string.IsNullOrWhiteSpace(band))
            {
                parts.Add(band);
            }

            string? ip = _directBridgeSnapshot.Phase == DirectBridgePhase.Bridged && _directBridgeSnapshot.BridgedPeers.Count > 0
                ? _directBridgeSnapshot.BridgedPeers[0].Host
                : _directBridgeSnapshot.ActiveLocalIp;
            if (!string.IsNullOrWhiteSpace(ip))
            {
                parts.Add(ip);
            }

            if (_directBridgeSnapshot.ActiveLinkScore is { EstimatedGoodputMbps: > 0 } score)
            {
                parts.Add($"~{Math.Round(score.EstimatedGoodputMbps)} Mbps");
            }

            return parts.Count > 0 ? string.Join(" · ", parts) : DirectBridgeStatusText;
        }
    }
    public bool HasBridgedTrustedSendShortcut => IsOfflineHotspotActive && FindPrimaryBridgedTrustedPeer() is not null;
    public string PrimaryBridgedTrustedPeerName => FindPrimaryBridgedTrustedPeer()?.DisplayName ?? string.Empty;
    public bool IsPrimaryBridgedTrustedPeerSelected =>
        FindPrimaryBridgedTrustedPeer() is { } p &&
        _selectedTrustedDevice?.FingerprintHex == p.FingerprintHex &&
        SendMethod == SendMethodChoice.Trusted;
    public string PrimaryBridgedTrustedPeerActionText => IsPrimaryBridgedTrustedPeerSelected ? "Selected" : "Select";
    public bool HasDirectBridgeFailure => _directBridgeSnapshot.Failure is not null;
    public string DirectBridgeFailureTitle => _directBridgeSnapshot.Failure?.Title ?? string.Empty;
    public string DirectBridgeFailureExplanation => _directBridgeSnapshot.Failure?.Explanation ?? string.Empty;
    public bool HasDirectBridgeFixAction => _directBridgeSnapshot.Failure?.Fix is not null;
    public string DirectBridgeFixButtonText => _directBridgeSnapshot.Failure?.Fix switch
    {
        DirectBridgeFixAction.OpenWifiSettings => "Open Wi-Fi Settings",
        DirectBridgeFixAction.OpenMobileHotspotSettings => "Open Mobile Hotspot Settings",
        DirectBridgeFixAction.OpenLocationPrivacy => "Open Location Settings",
        DirectBridgeFixAction.RepairFirewall => "Repair firewall",
        DirectBridgeFixAction.SwitchTo24Ghz => "Switch to 2.4 GHz",
        DirectBridgeFixAction.Retry => "Retry",
        _ => "Retry"
    };
    public string DirectBridgeStatusText =>
        _directBridgeSnapshot.Phase == DirectBridgePhase.Idle
            ? "Connect phones and laptops directly at high speed — no router or cable needed."
            : _directBridgeSnapshot.StatusMessage;
    public string DirectBridgeHostButtonText => IsDirectBridgeHosting ? "Stop Hotspot Share" : "Start Hotspot Share on this PC";

    public bool ShowAllWifiHotspots
    {
        get => _showAllWifiHotspots;
        set
        {
            if (SetProperty(ref _showAllWifiHotspots, value))
            {
                RebuildVisibleHotspots();
            }
        }
    }

    public bool IsHotspotDiscoveryExpanded
    {
        get => _isHotspotDiscoveryExpanded;
        set => SetProperty(ref _isHotspotDiscoveryExpanded, value);
    }

    public bool IsHotspotScanning => _hotspotDiscoverySnapshot.Phase == HotspotDiscoveryPhase.ScanningNetworks;
    public bool IsHotspotJoining => _hotspotDiscoverySnapshot.Phase == HotspotDiscoveryPhase.JoiningHotspot;
    public string HotspotDiscoveryStatusText => _hotspotDiscoverySnapshot.StatusMessage;
    public string UserHotspotsStatusText =>
        _hotspotDiscoverySnapshot.Phase == HotspotDiscoveryPhase.Error &&
        !string.IsNullOrWhiteSpace(_hotspotDiscoverySnapshot.StatusMessage) &&
        (_hotspotDiscoverySnapshot.StatusMessage.Contains("GLIDE-", StringComparison.OrdinalIgnoreCase) ||
         _hotspotDiscoverySnapshot.StatusMessage.Contains("DIRECT-GL-", StringComparison.OrdinalIgnoreCase) ||
         _hotspotDiscoverySnapshot.StatusMessage.Contains("AndroidShare_", StringComparison.OrdinalIgnoreCase))
            ? "Select a phone hotspot or Wi-Fi network below."
            : _hotspotDiscoverySnapshot.StatusMessage;

    public DiscoveredHotspotViewModel? SelectedHotspotForJoin
    {
        get => _selectedHotspotForJoin;
        private set
        {
            if (SetProperty(ref _selectedHotspotForJoin, value))
            {
                OnPropertyChanged(nameof(IsHotspotPassphrasePromptVisible));
            }
        }
    }

    public string HotspotJoinPassphrase
    {
        get => _hotspotJoinPassphrase;
        set
        {
            if (SetProperty(ref _hotspotJoinPassphrase, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string ManualPasswordPromptSubtitle
    {
        get => _manualPasswordPromptSubtitle;
        private set => SetProperty(ref _manualPasswordPromptSubtitle, value);
    }

    public bool IsHotspotPassphrasePromptVisible => SelectedHotspotForJoin is not null;
    public bool HasVisibleHotspots => VisibleHotspots.Count > 0;
    public bool HasHotspotPeers => HotspotPeers.Count > 0;
    public bool HasNoHotspotPeers => HotspotPeers.Count == 0;
    public bool HasConnectedOrHostedHotspot =>
        IsPcHotspotActive ||
        _directBridgeSnapshot.IsActive ||
        !string.IsNullOrWhiteSpace(_hotspotDiscoverySnapshot.ConnectedLocalIp) ||
        HotspotPeers.Count > 0 ||
        _hotspotDiscoverySnapshot.Phase is HotspotDiscoveryPhase.DiscoveringPeers
            or HotspotDiscoveryPhase.PeerReady
            or HotspotDiscoveryPhase.NoPeersFound ||
        _hotspotDiscoverySnapshot.Networks.Any(static n => n.IsConnected && n.IsGlideHotspot);

    public bool IsPcHotspotActive
    {
        get => _isPcHotspotActive;
        private set
        {
            if (SetProperty(ref _isPcHotspotActive, value))
            {
                OnPropertyChanged(nameof(PcHotspotButtonText));
                OnPropertyChanged(nameof(HasPcHotspotCredentials));
            }
        }
    }

    public bool IsPcHotspotBusy
    {
        get => _isPcHotspotBusy;
        private set
        {
            if (SetProperty(ref _isPcHotspotBusy, value))
            {
                OnPropertyChanged(nameof(IsDirectBridgeBusy));
                OnPropertyChanged(nameof(IsDirectBridgeIdleActionsVisible));
                OnPropertyChanged(nameof(IsDirectBridgeCancelVisible));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string PcHotspotSsid
    {
        get => _pcHotspotSsid;
        private set => SetProperty(ref _pcHotspotSsid, value);
    }

    public string PcHotspotPassphrase
    {
        get => _pcHotspotPassphrase;
        private set
        {
            if (SetProperty(ref _pcHotspotPassphrase, value))
            {
                OnPropertyChanged(nameof(HasPcHotspotCredentials));
            }
        }
    }

    public string PcHotspotStatusText
    {
        get => _pcHotspotStatusText;
        private set => SetProperty(ref _pcHotspotStatusText, value);
    }

    public string PcHotspotButtonText => IsPcHotspotActive ? "Stop PC Hotspot" : "Start PC Hotspot";
    public bool HasPcHotspotCredentials => IsPcHotspotActive && !string.IsNullOrWhiteSpace(PcHotspotPassphrase);

    public MainViewModel()
    {
        ResumeInterruptedTransferCommand = new RelayCommand(async value => await UseResumeEntryAsync(value, discard: false));
        DiscardInterruptedTransferCommand = new RelayCommand(async value => await UseResumeEntryAsync(value, discard: true));
        _transferRuntime.SnapshotChanged += (_, snapshot) =>
        {
            if (!snapshot.IsActive)
            {
                Interlocked.Exchange(ref _coalescedProgressEvent, null);
                Interlocked.Exchange(ref _coalescedProgress, null);
            }
            RunOnUi(() =>
            {
                bool trustedSend = _pendingTrustedSend && snapshot.Direction == DesktopTransferDirection.Send;
                if (Transfer.ApplySnapshot(snapshot, navigateOnPreparation: trustedSend)) CurrentTab = "Activity";
                RemoveResumeEntryImmediate(Transfer.ActiveOrPausedSessionId);
                OnPropertyChanged(nameof(IsTransferBannerVisible));
                if (snapshot.Phase == DesktopTransferPhase.Paused) EnsureTrustedResumeListener();
            });
            if (snapshot.ResumableSessionId != null ||
                snapshot.Phase is DesktopTransferPhase.Preparing or DesktopTransferPhase.Transferring
                    or DesktopTransferPhase.Paused or DesktopTransferPhase.Completed
                    or DesktopTransferPhase.Cancelled or DesktopTransferPhase.Failed)
            {
                _ = RefreshResumeEntriesAsync();
            }
        };
        _transferRuntime.EventOccurred += (_, ev) =>
        {
            if (ev is TransferEvent.ProgressUpdated progressEvent)
            {
                if (Interlocked.Exchange(ref _coalescedProgressEvent, progressEvent) == null)
                {
                    RunOnUiNonBlocking(() =>
                    {
                        var latest = Interlocked.Exchange(ref _coalescedProgressEvent, null);
                        if (latest != null && Transfer.IsActive)
                        {
                            Transfer.ApplyEvent(latest);
                        }
                    });
                }
                return;
            }

            if (ev is TransferEvent.Completed or TransferEvent.Failed)
            {
                Interlocked.Exchange(ref _coalescedProgressEvent, null);
                Interlocked.Exchange(ref _coalescedProgress, null);
            }
            RunOnUi(() => Transfer.ApplyEvent(ev));
        };
        _appearanceMode = _uiPreferences.Load().AppearanceMode;
        ApplyAppearance();
        try
        {
            DesktopPersistentState persisted = _stateStore.Load();
            _receiveDirectory = persisted.Settings.ReceiveDirectory;
            _listenerPortPreference = persisted.Settings.ListenerPort;
            foreach (DesktopHistoryEntry entry in persisted.History)
            {
                Activity.Entries.Add(ToHistoryViewModel(entry));
            }
        }
        catch
        {
            _receiveDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads",
                "Glide");
            _listenerPortPreference = LanDiscoveryConstants.DefaultPort;
        }

        if (string.IsNullOrWhiteSpace(_receiveDirectory))
        {
            _receiveDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads",
                "Glide");
        }

        try
        {
            Directory.CreateDirectory(_receiveDirectory);
        }
        catch
        {
            // Ignore directory creation error until transfer
        }

        InitializePersistentTrust();
        RefreshTrustedDevices();
        _superGlideInvitationManager.HostedHotspotAddressProvider = ResolveHostedHotspotIpForQr;
        _superGlideInvitationManager.PreferHostedHotspotOnly = true;
        _superGlideInvitationManager.PreserveOnNetworkChangePredicate = () =>
            IsPcHotspotActive || IsOfflineHotspotActive || SuperGlide?.IsActive == true || SuperGlide?.IsPairingSessionBusy == true;
        _pairing = new DesktopPairingCoordinator(
            _trustManager, _pairInvitationManager, _mdnsService,
            () => Environment.MachineName, EnsurePairListenerAsync, ReleasePairListener,
            () => IsTransferActive || _transferRuntime.IsBusy || Transfer.IsPaused);
        SuperGlide = new SuperGlideViewModel(
            _trustManager,
            _superGlideInvitationManager,
            _mdnsService,
            _hotspotService,
            EnsurePairListenerAsync,
            ReleasePairListener,
            () => IsTransferActive || _transferRuntime.IsBusy || Transfer.IsPaused,
            FindTrustedDeviceForPeer,
            peer => _ = SendToSuperGlidePeerDirectlyAsync(peer),
            () =>
            {
                RefreshTrustedDevices();
                RefreshSuperGlideFirewallStatus();
                string? pairedName = SuperGlide?.PairingCoordinator.Snapshot.PeerName;
                if (!string.IsNullOrWhiteSpace(pairedName))
                {
                    StatusMessage = $"Paired with {pairedName}.";
                }
            },
            RunOnUi,
            hostedCredentialsProvider: () =>
                IsPcHotspotActive && !string.IsNullOrWhiteSpace(PcHotspotSsid) && !string.IsNullOrWhiteSpace(PcHotspotPassphrase)
                    ? (PcHotspotSsid, PcHotspotPassphrase, HotspotInvitationCodec.SecurityWpa2)
                    : null);
        _pairing.Changed += snapshot => RunOnUi(() =>
        {
            if (snapshot.Phase is DesktopPairingPhase.Idle or DesktopPairingPhase.Success or DesktopPairingPhase.Failed)
                PairPin = "";
            if (!string.Equals(_renderedPairOnlyQrUri, snapshot.QrUri, StringComparison.Ordinal))
            {
                _renderedPairOnlyQrUri = snapshot.QrUri;
                PairOnlyQrImage = string.IsNullOrWhiteSpace(snapshot.QrUri)
                    ? null : QrImageHelper.GenerateQrImageSource(snapshot.QrUri);
            }
            IsPairQrVisible = snapshot.Phase == DesktopPairingPhase.TargetReady && PairOnlyQrImage is not null;
            OnPropertyChanged(nameof(Pairing));
            OnPropertyChanged(nameof(IsPairDiscovery));
            OnPropertyChanged(nameof(IsPairEmpty));
            OnPropertyChanged(nameof(IsPairReady));
            OnPropertyChanged(nameof(IsPairQrUnavailable));
            OnPropertyChanged(nameof(IsPairPinEntry));
            OnPropertyChanged(nameof(IsPairManualEntry));
            OnPropertyChanged(nameof(IsPairLinkEntry));
            OnPropertyChanged(nameof(IsPairApproval));
            OnPropertyChanged(nameof(IsPairVerifying));
            OnPropertyChanged(nameof(IsPairSuccess));
            OnPropertyChanged(nameof(IsPairFailed));
            OnPropertyChanged(nameof(IsPairResult));
            OnPropertyChanged(nameof(HasPairDiagnostic));
        });
        _pairing.PeerPaired += peer => RunOnUi(() =>
        {
            RefreshTrustedDevices();
            StatusMessage = $"Paired with {peer.DisplayName}.";
        });
        _hotspotDiscovery = new DesktopHotspotDiscoveryService(
            _hotspotService,
            (IDesktopHotspotScanner)_hotspotService,
            (localIp, timeout, ct) => _mdnsService.RefreshSubnetPeersAsync(localIp, timeout, ct),
            () => _mdnsService.Snapshot.Peers,
            probeUnicastPeerAsync: (localIp, targetIp, timeout, interval, ct) =>
                _mdnsService.ProbeUnicastPeerAsync(localIp, targetIp, timeout, interval, ct),
            isRadioQuietRequired: () => IsTransferActive || _transferRuntime.IsBusy || Transfer.IsPaused || _pairing.IsBusy || SuperGlide.IsPairingSessionBusy);
        _hotspotDiscovery.SnapshotChanged += snapshot => RunOnUi(() => ApplyHotspotDiscoverySnapshot(snapshot));
        _directBridge = new DesktopDirectBridgeService(
            _hotspotService,
            (IDesktopHotspotScanner)_hotspotService,
            (localIp, timeout, ct) => _mdnsService.RefreshSubnetPeersAsync(localIp, timeout, ct),
            () => _mdnsService.Snapshot.Peers,
            isTransferBusy: () => IsTransferActive || _transferRuntime.IsBusy || Transfer.IsPaused,
            probeUnicastPeerAsync: (localIp, targetIp, timeout, interval, ct) =>
                _mdnsService.ProbeUnicastPeerAsync(localIp, targetIp, timeout, interval, ct),
            onBridgeSessionTagChanged: tag => _mdnsService.SetBridgeSessionTag(tag),
            isNeighborReachable: LanSubnetPresenceBeacon.IsNeighborInArpTable,
            isRadioQuietRequired: () => IsTransferActive || _transferRuntime.IsBusy || Transfer.IsPaused || _pairing.IsBusy || SuperGlide.IsPairingSessionBusy);
        _directBridge.SnapshotChanged += snapshot => RunOnUi(() => ApplyDirectBridgeSnapshot(snapshot));
        _ = Task.Run(async () =>
        {
            bool sixGhz = await _hotspotService.IsSixGigahertzSupportedAsync();
            if (sixGhz)
            {
                RunOnUi(() =>
                {
                    if (!BridgeBandOptions.Any(o => o.Preference == HotspotBandPreference.SixGhzUltra))
                    {
                        BridgeBandOptions.Add(new BridgeBandOption(HotspotBandPreference.SixGhzUltra, "6 GHz Ultra"));
                    }
                });
            }
        });
        TogglePcHotspotCommand = new RelayCommand(() => _ = ToggleDirectBridgeHostAsync(), () => !IsDirectBridgeBusy);
        ToggleDirectBridgeHostCommand = new RelayCommand(() => _ = ToggleDirectBridgeHostAsync(), () => !IsDirectBridgeBusy);
        JoinDirectBridgeCommand = new RelayCommand(() => _ = JoinDirectBridgeSafelyAsync(), () => !IsDirectBridgeBusy && !IsDirectBridgeHosting);
        ConnectDirectBridgeCandidateCommand = new RelayCommand(param =>
        {
            if (param is DirectBridgeCandidateViewModel row && !IsDirectBridgeBusy)
            {
                _ = ConnectDirectBridgeCandidateSafelyAsync(row.Candidate);
            }
        });
        DisconnectDirectBridgeCommand = new RelayCommand(() => _ = DisconnectDirectBridgeSafelyAsync());
        StartBridgePairReadyCommand = new RelayCommand(() =>
        {
            CurrentTab = "Hotspot Share";
            _ = SuperGlide.StartHostedQrAsync();
        });
        ToggleManualHotspotFallbackCommand = new RelayCommand(() => ShowManualHotspotFallback = !ShowManualHotspotFallback);
        ExecuteDirectBridgeFixCommand = new RelayCommand(() => _ = ExecuteDirectBridgeFixSafelyAsync());
        CopyDirectBridgeDiagnosticsCommand = new RelayCommand(() =>
        {
            try
            {
                Clipboard.SetText(_directBridge.ExportDiagnostics());
                StatusMessage = "Hotspot Share diagnostics copied to clipboard.";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Could not copy diagnostics: {ex.Message}";
            }
        });
        _bleHotspotWatcher.Changed += () => RunOnUi(RebuildVisibleHotspots);
        ScanHotspotsCommand = new RelayCommand(() =>
        {
            ShowManualHotspotFallback = true;
            IsHotspotDiscoveryExpanded = true;
            _bleHotspotWatcher.Start();
            _ = ScanHotspotsSafelyAsync(autoConnectSingleGlide: false);
        }, () => !IsHotspotScanning && !IsHotspotJoining && !IsBleQuickConnecting);
        JoinHotspotAutoFinderCommand = new RelayCommand(() =>
        {
            SelectedHotspotForJoin = null;
            HotspotJoinPassphrase = string.Empty;
            ShowManualHotspotFallback = false;
            IsHotspotDiscoveryExpanded = false;
            _bleHotspotWatcher.Start();
            RebuildVisibleHotspots();
            if (!IsOfflineHotspotActive &&
                !IsDirectBridgeBusy &&
                !IsHotspotJoining &&
                !IsBleQuickConnecting &&
                SuperGlide.GlideHotspots.Count == 1)
            {
                _autoConnectOnBleDiscoveryPending = false;
                _ = QuickConnectGlideHotspotSafelyAsync(SuperGlide.GlideHotspots[0]);
                return;
            }
            _autoConnectOnBleDiscoveryPending = true;
            _autoConnectBleDeadlineTickMs = Environment.TickCount64 + AutoConnectBleWindowMs;
            _ = ScanHotspotsSafelyAsync(autoConnectSingleGlide: true);
        }, () => !IsHotspotScanning && !IsHotspotJoining && !IsBleQuickConnecting);
        QuickConnectGlideHotspotCommand = new RelayCommand(param =>
        {
            if (param is not GlideQuickConnectTargetViewModel target) return;
            _ = QuickConnectGlideHotspotSafelyAsync(target);
        }, _ => !IsHotspotJoining && !IsDirectBridgeBusy && !IsBleQuickConnecting);
        OpenDirectBridgeCommand = new RelayCommand(() => CurrentTab = "Hotspot Share");
        SelectBridgedTrustedPeerCommand = new RelayCommand(() =>
        {
            TrustedDeviceViewModel? trusted = FindPrimaryBridgedTrustedPeer();
            if (trusted is null) return;
            SendToTrustedDeviceCommand?.Execute(trusted);
        });
        OpenHotspotDiscoveryCommand = new RelayCommand(() => CurrentTab = "Hotspot Share");
        SelectHotspotToJoinCommand = new RelayCommand(param =>
        {
            if (param is not DiscoveredHotspotViewModel row || IsHotspotScanning || IsHotspotJoining) return;
            if (row.IsConnected)
            {
                HotspotJoinPassphrase = string.Empty;
                SelectedHotspotForJoin = null;
                _ = JoinHotspotSafelyAsync(row.Network, string.Empty);
                return;
            }

            if (row.RequiresPassphrase)
            {
                ManualPasswordPromptSubtitle = "Enter the hotspot password to connect.";
                SelectedHotspotForJoin = row;
                HotspotJoinPassphrase = string.Empty;
                return;
            }

            HotspotJoinPassphrase = string.Empty;
            SelectedHotspotForJoin = null;
            _ = JoinHotspotSafelyAsync(row.Network, string.Empty);
        });
        ConfirmJoinHotspotCommand = new RelayCommand(() =>
        {
            DiscoveredHotspotViewModel? target = SelectedHotspotForJoin;
            if (target is null) return;
            string passphrase = HotspotJoinPassphrase;
            if (!string.Equals(target.Network.Security, HotspotInvitationCodec.SecurityOpen, StringComparison.Ordinal) &&
                (passphrase.Length is < 8 or > 63 || passphrase.Any(static c => c is < ' ' or > '~')))
            {
                ManualPasswordPromptSubtitle = "Wi-Fi passwords must be 8 to 63 characters.";
                StatusMessage = ManualPasswordPromptSubtitle;
                return;
            }
            HotspotJoinPassphrase = string.Empty;
            SelectedHotspotForJoin = null;
            _ = JoinHotspotSafelyAsync(target.Network, passphrase);
        }, () => SelectedHotspotForJoin is not null && !IsHotspotScanning && !IsHotspotJoining && !string.IsNullOrWhiteSpace(HotspotJoinPassphrase));
        CancelJoinHotspotCommand = new RelayCommand(() =>
        {
            HotspotJoinPassphrase = string.Empty;
            SelectedHotspotForJoin = null;
        });
        RefreshHotspotPeersCommand = new RelayCommand(() =>
        {
            if (_directBridgeSnapshot.IsActive) _ = _directBridge.ProbeBridgedPeersAsync();
            _ = _hotspotDiscovery.ProbeConnectedHotspotPeersAsync();
        });
        ConnectHotspotPeerCommand = new RelayCommand(param =>
        {
            if (param is not HotspotPeerRowViewModel row) return;
            if (!row.IsTrustedPeer)
            {
                _ = SuperGlide.PairPeerInlineAsync(row);
                return;
            }
            _ = SendToSuperGlidePeerDirectlyAsync(row.Peer);
        });
        CopyPcHotspotCredentialsCommand = new RelayCommand(() =>
        {
            if (!IsPcHotspotActive) return;
            string payload = !string.IsNullOrWhiteSpace(PcHotspotSsid) &&
                             !string.IsNullOrWhiteSpace(PcHotspotPassphrase) &&
                             _activeInvitation != null
                ? HotspotInvitationCodec.Encode(new HotspotInvitation(
                    PcHotspotSsid,
                    PcHotspotPassphrase,
                    _activeInvitation,
                    _hostedSendRequest != null ? HotspotInvitationCodec.RoleSender : HotspotInvitationCodec.RoleReceiver))
                : $"SSID: {PcHotspotSsid}\nPassword: {PcHotspotPassphrase}";
            Clipboard.SetText(payload);
            StatusMessage = "Hotspot Share credentials copied to clipboard.";
        }, () => IsPcHotspotActive);
        _pairInvitationManager.SnapshotProvider.NetworkAddressChanged += (_, _) =>
        {
            _mdnsService.NotifyNetworkInterfacesChanged();
            RunOnUi(() =>
            {
                // Keep active pairing windows alive when a peer joins Hotspot Share and triggers DHCP/adapter events.
                if (IsOfflineHotspotActive || SuperGlide.IsActive || SuperGlide.IsPairingSessionBusy)
                {
                    RefreshNetworkInfo();
                    return;
                }
                var readiness = DesktopInvitationManager.EvaluateReadiness(
                    SystemNetworkSnapshotProvider.Instance.GetSnapshot());
                if (readiness.CandidateAddresses.Count == 0 && _pairing.IsReadyWindowActive)
                {
                    _pairing.Cancel();
                }
            });
        };

        SwitchTabCommand = new RelayCommand(param => CurrentTab = param?.ToString() ?? "Send");
        FindPairDevicesCommand = new RelayCommand(() => _pairing.BeginFindDevices());
        ReadyToPairCommand = new RelayCommand(() => _ = _pairing.StartReadyAsync());
        CancelPairCommand = new RelayCommand(() => _pairing.Cancel());
        SelectPairPeerCommand = new RelayCommand(param =>
        {
            if (param is DiscoveredPeerViewModel peer && peer.IsPairReady)
                _pairing.SelectPeer(peer.Peer);
        });
        SubmitPairPinCommand = new RelayCommand(() => _ = _pairing.PairWithSelectedPeerAsync(PairPin));
        ShowPairAddressCommand = new RelayCommand(() => _pairing.ShowManualEntry());
        SubmitPairAddressCommand = new RelayCommand(() => _ = _pairing.PairWithAddressAsync(PairAddress, PairPin));
        ShowPairLinkCommand = new RelayCommand(() => _pairing.ShowLinkEntry());
        SubmitPairLinkCommand = new RelayCommand(() => _ = _pairing.PairWithLinkAsync(PairOnlyLink));
        CopyPairOnlyLinkCommand = new RelayCommand(() =>
        {
            if (!string.IsNullOrWhiteSpace(Pairing.QrUri)) Clipboard.SetText(Pairing.QrUri);
        });
        PairRecoveryCommand = new RelayCommand(() =>
        {
            if (string.Equals(Pairing.RecoveryAction, "Get a new code", StringComparison.Ordinal))
                _ = _pairing.StartReadyAsync();
            else
                _pairing.BeginFindDevices();
        });
        ApprovePairCommand = new RelayCommand(() => _pairing.Approve());
        DeclinePairCommand = new RelayCommand(() => _pairing.DeclineApproval());
        AddFilesCommand = new RelayCommand(ExecuteAddFiles);
        AddFolderCommand = new RelayCommand(ExecuteAddFolder);
        RemoveFileCommand = new RelayCommand(param =>
        {
            if (param is not TransferItemViewModel item || !SelectedFiles.Remove(item)) return;
            if (SelectedFiles.Count == 0)
            {
                ResetSendSelection();
                if (!IsTransferActive) StatusMessage = "Add files or a folder to get started.";
            }
            else if (!IsTransferActive)
            {
                StatusMessage = SelectedFiles.Count == 1
                    ? "1 file ready. Choose how to send it."
                    : $"{SelectedFiles.Count} files ready. Choose how to send them.";
            }
        });
        ClearFilesCommand = new RelayCommand(() =>
        {
            SelectedFiles.Clear();
            ResetSendSelection();
            if (!IsTransferActive) StatusMessage = "Add files or a folder to get started.";
        }, () => SelectedFiles.Count > 0);
        SendFilesCommand = new RelayCommand(
            () => _ = ExecuteSendFilesSafelyAsync(),
            () => IsSendActionVisible);
        ToggleListenerCommand = new RelayCommand(async () => await ToggleListenerAsync());
        BrowseReceiveFolderCommand = new RelayCommand(ExecuteBrowseReceiveFolder);
        ToggleStopResumeTransferCommand = new RelayCommand(() =>
        {
            if (Transfer.IsPaused && !string.IsNullOrWhiteSpace(Transfer.PausedSessionId))
            {
                _ = ResumeBatchBySessionIdAsync(Transfer.PausedSessionId);
                return;
            }
            if (Transfer.CanStop)
            {
                _transferRuntime.StopActiveTransferForResume();
            }
        });
        CancelTransferCommand = new RelayCommand(() =>
        {
            if (Transfer.IsPaused && !string.IsNullOrWhiteSpace(Transfer.PausedSessionId))
            {
                _ = CancelPausedTransferAsync(Transfer.PausedSessionId);
                return;
            }
            _transferRuntime.CancelActiveTransfer();
            _activeTransferCts?.Cancel();
        });
        RetryTransferCommand = new RelayCommand(() =>
        {
            if (SelectedFiles.Count == 0) return;
            if (_sendMethod == SendMethodChoice.Trusted && _selectedTrustedDevice is not null)
                _ = ExecuteTrustedSendAsync();
            else
                _ = StartQuickShareSafelyAsync();
        });
        OpenTransferFolderCommand = new RelayCommand(() =>
        {
            if (!string.IsNullOrWhiteSpace(Transfer.ReceivedFolder))
                Process.Start(new ProcessStartInfo("explorer.exe", Transfer.ReceivedFolder) { UseShellExecute = true });
        });
        OpenDownloadsCommand = new RelayCommand(ExecuteOpenDownloads);
        ClearHistoryCommand = new RelayCommand(() =>
        {
            _stateStore.ClearHistory();
            Activity.Entries.Clear();
        });
        SelectActivityFilterCommand = new RelayCommand(value =>
        {
            if (value is string filter && Activity.FilterOptions.Contains(filter))
                Activity.Filter = filter;
        });
        OpenHistoryItemCommand = new RelayCommand(ExecuteOpenHistoryItem);
        RevokeTrustedDeviceCommand = new RelayCommand(ExecuteRevokeTrustedDevice);
        ShowPairModalCommand = new RelayCommand(() =>
        {
            IsTrustedDevicePickerVisible = false;
            SelectPairDirection(PairDirectionChoice.UseInvitation);
            CurrentTab = "Pair devices";
        });
        CancelPairModalCommand = new RelayCommand(() =>
        {
            bool wasShowingOutgoingQr = _hostedSendRequest != null;
            _hostedSendRequest = null;
            IsPairModalVisible = false;
            PairInputUri = "";
            if (wasShowingOutgoingQr && IsListening && _listener != null)
            {
                _invitationAuthority.RevokeActive();
                RefreshReceiverInvitation();
            }
            OnPropertyChanged(nameof(IsHostedSendQrVisible));
            OnPropertyChanged(nameof(PairingSheetTitle));
            OnPropertyChanged(nameof(PairingSheetInstruction));
            StatusMessage = SelectedFiles.Count > 0
                ? "Send paused. Your selected files are still ready."
                : "Pairing cancelled.";
        });
        SubmitPairModalCommand = new RelayCommand(ExecuteSubmitPairModal);
        OpenReceiveFromInvitationCommand = new RelayCommand(() =>
        {
            SelectPairDirection(PairDirectionChoice.UseInvitation);
            IsPairModalVisible = true;
        });
        PastePairingLinkCommand = new RelayCommand(() =>
        {
            if (TryReadPairingLinkFromClipboard(out string invitationUri))
            {
                PairInputUri = invitationUri;
                PairingStatusText = "Link pasted. Choose Use invitation to continue.";
            }
            else
            {
                PairingStatusText = "Copy a Glide pairing link first, then choose Paste link.";
            }
        });
        ClearPairingCommand = new RelayCommand(() =>
        {
            _pairedInvitation = null;
            _selectedPeer = null;
            _selectedTrustedDevice = null;
            IsSavedDeviceConnectVisible = false;
            PairingStatusText = "Paste a current invitation, or choose a nearby device below.";
            OnPropertyChanged(nameof(PairingSheetTitle));
            OnPropertyChanged(nameof(PairingSheetInstruction));
            NotifySendState();
            StatusMessage = "Pairing cleared. Choose a nearby device when you are ready.";
        });
        SelectSendMethodCommand = new RelayCommand(param =>
        {
            if (!Enum.TryParse(param?.ToString(), out SendMethodChoice method) ||
                method == SendMethodChoice.None)
            {
                return;
            }
            SelectSendMethod(method);
            if (method == SendMethodChoice.QuickQr)
            {
                _ = StartQuickShareSafelyAsync();
            }
            else if (method == SendMethodChoice.Nearby)
            {
                SelectPairDirection(PairDirectionChoice.UseInvitation);
                CurrentTab = "Pair devices";
                try { _mdnsService.QueryPeers(); }
                catch (Exception ex) { StatusMessage = $"Discovery is unavailable: {ex.Message}"; }
            }
            else
            {
                IsTrustedDevicePickerVisible = true;
            }
        });
        ShowQuickShareQrCommand = new RelayCommand(
            () => _ = StartQuickShareSafelyAsync(),
            () => SelectedFiles.Count > 0 && !IsTransferActive);
        SelectPairDirectionCommand = new RelayCommand(param =>
        {
            if (Enum.TryParse(param?.ToString(), out PairDirectionChoice direction))
                SelectPairDirection(direction);
        });
        ShowTrustedDevicePickerCommand = new RelayCommand(() =>
        {
            SelectSendMethod(SendMethodChoice.Trusted);
            IsTrustedDevicePickerVisible = true;
        });
        CloseTrustedDevicePickerCommand = new RelayCommand(() => IsTrustedDevicePickerVisible = false);
        SelectTrustedDeviceCommand = new RelayCommand(param =>
        {
            if (param is not TrustedDeviceViewModel device) return;
            SelectSendMethod(SendMethodChoice.Trusted);
            // Choosing a saved identity must never reuse another device's one-use invitation.
            _pairedInvitation = null;
            _selectedPeer = null;
            _selectedTrustedDevice = device;
            IsTrustedDevicePickerVisible = false;
            PairInputUri = string.Empty;
            PairingStatusText = $"{device.DisplayName} selected. Glide will verify its saved identity before sending.";
            StatusMessage = PairingStatusText;
            NotifySendState();
            OnPropertyChanged(nameof(SelectedTrustedDeviceName));
            OnPropertyChanged(nameof(PairingSheetTitle));
            OnPropertyChanged(nameof(PairingSheetInstruction));
            IsSavedDeviceConnectVisible = false;
        });
        SendToTrustedDeviceCommand = new RelayCommand(param =>
        {
            if (param is not TrustedDeviceViewModel device) return;
            _ = SendToTrustedDeviceDirectlyAsync(device);
        });
        ConnectSavedDeviceCommand = new RelayCommand(() =>
        {
            if (_selectedTrustedDevice is null || SelectedFiles.Count == 0 || IsTransferActive)
                return;
            IsSavedDeviceConnectVisible = false;
            PairInputUri = string.Empty;
            _ = ExecuteSendFilesSafelyAsync();
        });
        CloseSavedDeviceConnectCommand = new RelayCommand(() => IsSavedDeviceConnectVisible = false);
        ShowSavedDeviceQrCommand = new RelayCommand(() => _ = StartSavedDeviceQrSafelyAsync());
        SelectPeerCommand = new RelayCommand(param =>
        {
            if (param is DiscoveredPeerViewModel peer)
            {
                SelectSendMethod(SendMethodChoice.Nearby);
                _selectedPeer = peer;
                OnPropertyChanged(nameof(PairingSheetTitle));
                OnPropertyChanged(nameof(PairingSheetInstruction));
                PeerHost = peer.Host;
                PeerPort = peer.Port;
                _pairedInvitation = null;
                PairingStatusText = $"{peer.DeviceName} selected. Paste its current Glide invitation to continue.";
                StatusMessage = PairingStatusText;
                NotifySendState();
                SelectPairDirection(PairDirectionChoice.UseInvitation);
                CurrentTab = "Pair devices";
            }
        });
        RefreshPeersCommand = new RelayCommand(() =>
        {
            try
            {
                _mdnsService.QueryPeers();
                StatusMessage = "Scanning for nearby Glide devices...";
            }
            catch (Exception ex)
            {
                StatusMessage = $"Discovery scan warning: {ex.Message}";
            }
        });
        RefreshQrCommand = new RelayCommand(() =>
        {
            if (IsListening && _listener != null)
            {
                _invitationAuthority.RevokeActive();
                RefreshReceiverInvitation();
                if (_hostedSendRequest != null && _activeInvitation != null)
                {
                    _hostedSendRequest = _hostedSendRequest with
                    {
                        Invitation = _activeInvitation,
                        HostedInvitationAuthority = _invitationAuthority
                    };
                }
                StatusMessage = "Pairing QR code refreshed.";
            }
        });
        ToggleQrZoomCommand = new RelayCommand(() =>
        {
            if (!string.IsNullOrEmpty(ActiveInvitationUri))
            {
                IsQrZoomModalVisible = !IsQrZoomModalVisible;
            }
        });
        CopyPairingLinkCommand = new RelayCommand(() =>
        {
            if (!string.IsNullOrEmpty(ActiveInvitationUri))
            {
                Clipboard.SetText(ActiveInvitationUri);
                StatusMessage = "Pairing link copied to clipboard!";
            }
        });

        SelectedFiles.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(SelectedFilesSummary));
            NotifySendState();
            ScheduleSelectionSnapshotPrewarm();
        };
        DiscoveredPeers.CollectionChanged += (_, _) =>
            OnPropertyChanged(nameof(HasDiscoveredPeers));
        _pairingExpiryTimer.Tick += (_, _) =>
        {
            if (_pairedInvitation is null)
            {
                _pairingExpiryTimer.Stop();
            }
            else if (_pairedInvitation.IsExpired())
            {
                _pairedInvitation = null;
                _pairingExpiryTimer.Stop();
                PairingStatusText = "The invitation expired. Get a fresh code from the receiving device.";
                StatusMessage = PairingStatusText;
                NotifySendState();
            }
        };

        _mdnsService.SnapshotChanged += snapshot =>
        {
            RunOnUi(() => ApplyDiscoverySnapshot(snapshot));
        };
        ApplyDiscoverySnapshot(_mdnsService.Snapshot);

        try
        {
            _mdnsService.Start(enableBrowsing: true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"mDNS startup non-fatal warning: {ex.Message}");
        }

        RefreshNetworkInfo();
        _ = ToggleListenerAsync();
        _ = RefreshResumeEntriesAsync();
    }

    private long _appliedDiscoveryRevision = -1;

    private void ApplyDiscoverySnapshot(DiscoverySnapshot snapshot)
    {
        if (snapshot.Revision < _appliedDiscoveryRevision)
        {
            return;
        }

        _appliedDiscoveryRevision = snapshot.Revision;
        string? selectedPresence = _selectedPeer?.PresenceId;
        string? selectedHost = _selectedPeer?.Host;
        int? selectedPort = _selectedPeer?.Port;

        DiscoveredPeers.Clear();
        DiscoveredPeerViewModel? retainedSelection = null;
        foreach (DiscoveredPeer peer in snapshot.Peers)
        {
            var vm = new DiscoveredPeerViewModel(peer);
            DiscoveredPeers.Add(vm);
            if (selectedPresence != null &&
                string.Equals(peer.PresenceId, selectedPresence, StringComparison.Ordinal) &&
                string.Equals(peer.Host, selectedHost, StringComparison.Ordinal) &&
                peer.Port == selectedPort)
            {
                retainedSelection = vm;
            }
        }

        if (!ReferenceEquals(_selectedPeer, retainedSelection))
        {
            _selectedPeer = retainedSelection;
        }

        _pairing.NotifyPeerCount(DiscoveredPeers.Count(p => p.IsPairReady));
        _hotspotDiscovery.NotifyDiscoverySnapshot(snapshot);
        _directBridge.NotifyDiscoverySnapshot(snapshot);
        UpdateTrustedDevicesReachability();
    }

    public string CurrentTab
    {
        get => _currentTab;
        set
        {
            if (SetProperty(ref _currentTab, value))
            {
                OnPropertyChanged(nameof(IsSendSelected));
                OnPropertyChanged(nameof(IsReceiveSelected));
                OnPropertyChanged(nameof(IsSuperGlideSelected));
                OnPropertyChanged(nameof(IsActivitySelected));
                OnPropertyChanged(nameof(IsSettingsSelected));
                OnPropertyChanged(nameof(IsPairDevicesSelected));
                OnPropertyChanged(nameof(IsTransferBannerVisible));
                if (value != "Pair devices") _pairing.OnPageLeft();
                if (value is "Activity" or "Send") _ = RefreshResumeEntriesAsync();
                if (value != "Hotspot Share")
                {
                    _bleHotspotWatcher.Stop();
                }
                if (value is "Hotspot Share" or "Pair devices" or "Send")
                {
                    SuperGlide.RefreshLocalCapability();
                    RefreshSuperGlideFirewallStatus();
                    _ = RefreshSuperGlideTelemetrySafelyAsync();
                    if (!IsOfflineHotspotActive && !IsDirectBridgeBusy)
                        _ = DetectAlreadyConnectedHotspotSafelyAsync();
                }
                if (value == "Hotspot Share" && !IsOfflineHotspotActive && !IsDirectBridgeBusy)
                {
                    _bleHotspotWatcher.Start();
                    RebuildVisibleHotspots();
                    if (!IsHotspotScanning && !IsHotspotJoining && !IsBleQuickConnecting &&
                        SuperGlide.GlideHotspots.Count == 0 && VisibleHotspots.Count == 0)
                    {
                        _ = ScanHotspotsSafelyAsync(autoConnectSingleGlide: false);
                    }
                }
            }
        }
    }

    public bool IsSendSelected => CurrentTab == "Send";
    public bool IsReceiveSelected => CurrentTab == "Receive";
    public bool IsSuperGlideSelected => CurrentTab == "Hotspot Share";
    public bool IsActivitySelected => CurrentTab == "Activity";
    public bool IsTransferBannerVisible => Transfer.IsActiveOrPaused && !IsActivitySelected;
    public bool IsSettingsSelected => CurrentTab == "Settings";
    public bool IsPairDevicesSelected => CurrentTab == "Pair devices";
    public bool IsUseInvitationSelected => _pairDirection == PairDirectionChoice.UseInvitation;
    public bool IsShowThisPcQrSelected => _pairDirection == PairDirectionChoice.ShowThisPcQr;

    public SendMethodChoice SendMethod => _sendMethod;
    public bool IsQuickQrSelected => SendMethod == SendMethodChoice.QuickQr;
    public bool IsNearbySelected => SendMethod == SendMethodChoice.Nearby;
    public bool IsTrustedSelected => SendMethod == SendMethodChoice.Trusted;
    public bool HasSelectedFiles => SelectedFiles.Count > 0;
    public bool HasDiscoveredPeers => DiscoveredPeers.Count > 0;
    public bool HasTrustedDevices => TrustedDevices.Count > 0;
    public bool IsSendActionVisible =>
        !IsTransferActive && HasSelectedFiles &&
        ((SendMethod == SendMethodChoice.Trusted && _selectedTrustedDevice is not null) ||
         (SendMethod == SendMethodChoice.Nearby && _pairedInvitation is not null && !_pairedInvitation.IsExpired()));
    public string SelectedSendMethodText => SendMethod switch
    {
        SendMethodChoice.Nearby when _pairedInvitation is not null =>
            $"{_pairedInvitation.Name} is ready. Its identity will be checked when you send.",
        SendMethodChoice.Nearby when _selectedPeer is not null =>
            $"Selected {_selectedPeer.DeviceName}. Complete pairing to enable Send.",
        SendMethodChoice.Nearby => "Find a nearby device, then use its current invitation.",
        SendMethodChoice.Trusted when _selectedTrustedDevice is not null =>
            $"Selected {_selectedTrustedDevice.DisplayName}. Glide will verify its identity before sending.",
        _ => string.Empty
    };
    public bool HasSelectedSendMethodText => !string.IsNullOrWhiteSpace(SelectedSendMethodText);
    public bool IsTrustedDevicePickerVisible
    {
        get => _isTrustedDevicePickerVisible;
        set => SetProperty(ref _isTrustedDevicePickerVisible, value);
    }

    public bool IsSavedDeviceConnectVisible
    {
        get => false;
        set { }
    }

    public string SelectedTrustedDeviceName => _selectedTrustedDevice?.DisplayName ?? "saved device";

    public string AppVersionText => typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "1.1.0";

    public string AppearanceMode
    {
        get => _appearanceMode;
        set
        {
            if (SetProperty(ref _appearanceMode, value))
            {
                _uiPreferences.Save(new WindowsUiPreferences(value));
                ApplyAppearance();
            }
        }
    }

    public string PeerHost
    {
        get => _peerHost;
        set => SetProperty(ref _peerHost, value);
    }

    public int PeerPort
    {
        get => _peerPort;
        set => SetProperty(ref _peerPort, value);
    }

    public bool IsListening
    {
        get => _isListening;
        set
        {
            if (SetProperty(ref _isListening, value))
            {
                OnPropertyChanged(nameof(ReceiveStatusTitle));
                OnPropertyChanged(nameof(ReceiveActionText));
            }
        }
    }

    public string ReceiveStatusTitle => IsListening ? "Ready to receive" : "Receiving is off";
    public string ReceiveActionText => IsListening ? "Stop receiving" : "Start receiving";

    public int ListeningPort
    {
        get => _listeningPort;
        set => SetProperty(ref _listeningPort, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public string LocalIpText
    {
        get => _localIpText;
        set => SetProperty(ref _localIpText, value);
    }

    public string LocalIdentityFingerprint
    {
        get => _localIdentityFingerprint;
        set => SetProperty(ref _localIdentityFingerprint, value);
    }

    public int TrustedDeviceCount
    {
        get => _trustedDeviceCount;
        set
        {
            if (SetProperty(ref _trustedDeviceCount, value))
            {
                OnPropertyChanged(nameof(TrustedDevicesSummary));
                OnPropertyChanged(nameof(HasTrustedDevices));
            }
        }
    }

    public string TrustedDevicesSummary => TrustedDeviceCount switch
    {
        0 => "No trusted devices yet. You can approve one after connecting.",
        1 => "1 device trusted for future connections.",
        _ => $"{TrustedDeviceCount} devices trusted for future connections."
    };

    public string ReceiveDirectory
    {
        get => _receiveDirectory;
        set
        {
            if (SetProperty(ref _receiveDirectory, value))
            {
                PersistDesktopSettings();
            }
        }
    }

    public int ListenerPortPreference
    {
        get => _listenerPortPreference;
        set
        {
            if (value is < 1 or > 65535)
            {
                return;
            }

            if (SetProperty(ref _listenerPortPreference, value))
            {
                PersistDesktopSettings();
            }
        }
    }

    public bool IsPairModalVisible
    {
        get => _isPairModalVisible;
        set => SetProperty(ref _isPairModalVisible, value);
    }

    public string PairInputUri
    {
        get => _pairInputUri;
        set => SetProperty(ref _pairInputUri, value);
    }

    public string PairingStatusText
    {
        get => _pairingStatusText;
        private set => SetProperty(ref _pairingStatusText, value);
    }

    public string PairingSheetTitle => _selectedPeer is null
        ? IsHostedSendQrVisible
            ? _selectedTrustedDevice is null
                ? "Scan with Glide on your phone"
                : $"Connect {SelectedTrustedDeviceName}"
            : "Connect to the receiving device"
        : $"Pair with {_selectedPeer.DeviceName}";

    public string PairingSheetInstruction => _selectedPeer is null
        ? IsHostedSendQrVisible
            ? _selectedTrustedDevice is null
                ? "On the phone, choose Receive files, then Scan PC QR code. Glide will ask the phone to approve the selected files before anything is sent."
                : $"On {SelectedTrustedDeviceName}, scan this code in Glide. Its saved identity must match before files are sent."
            : "On the receiving device, show its Glide QR code and paste the invite below. Both devices must be on the same local network."
        : $"On {_selectedPeer.DeviceName}, open Receive files > Show QR code > Copy invite. Paste that invite below. Glide checks that it belongs to the nearby device you selected.";

    public bool IsHostedSendQrVisible => _hostedSendRequest != null && PairingQrImage != null;

    public string SendActionText => _selectedTrustedDevice is not null
        ? $"Send to {_selectedTrustedDevice.DisplayName}"
        : _pairedInvitation is not null
            ? $"Send to {_pairedInvitation.Name}"
            : "Send files";

    public string SelectedFilesSummary => SelectedFiles.Count switch
    {
        0 => "Add files above to begin.",
        1 => $"1 file · {TransferItemViewModel.FormatSize(SelectedFiles[0].SizeBytes)}",
        _ => $"{SelectedFiles.Count} files · {TransferItemViewModel.FormatSize(SelectedFiles.Sum(item => item.SizeBytes))}"
    };

    public string ActiveInvitationUri
    {
        get => _activeInvitationUri;
        set
        {
            if (SetProperty(ref _activeInvitationUri, value))
            {
                PairingQrImage = QrImageHelper.GenerateQrImageSource(value);
            }
        }
    }

    public bool IsTransferActive
    {
        get => _isTransferActive;
        set
        {
            SetProperty(ref _isTransferActive, value);
            NotifySendState();
        }
    }

    public string TransferTitle
    {
        get => _transferTitle;
        set => SetProperty(ref _transferTitle, value);
    }

    public double TotalProgress
    {
        get => _totalProgress;
        set => SetProperty(ref _totalProgress, value);
    }

    public string TransferRateText
    {
        get => _transferRateText;
        set => SetProperty(ref _transferRateText, value);
    }

    public string RemainingTimeText
    {
        get => _remainingTimeText;
        set => SetProperty(ref _remainingTimeText, value);
    }

    public string ElapsedTimeText
    {
        get => _elapsedTimeText;
        set => SetProperty(ref _elapsedTimeText, value);
    }

    public string TransferredBytesText
    {
        get => _transferredBytesText;
        set => SetProperty(ref _transferredBytesText, value);
    }

    public string CurrentFileName
    {
        get => _currentFileName;
        set => SetProperty(ref _currentFileName, value);
    }

    public void AddDroppedFiles(string[] filePaths)
    {
        DesktopTransferSelectionResult selection =
            DesktopTransferSelection.Expand(filePaths);

        foreach (DesktopTransferFile file in selection.Files)
        {
            if (!SelectedFiles.Any(f => f.FilePath.Equals(file.FilePath, StringComparison.OrdinalIgnoreCase)))
            {
                SelectedFiles.Add(new TransferItemViewModel(file.FilePath, file.TransferRelativePath));
            }
        }

        if (selection.Skipped.Count > 0)
        {
            StatusMessage = $"Added {selection.Files.Count} item(s). Skipped {selection.Skipped.Count}: {selection.Skipped[0].Reason}";
        }
        else if (selection.Files.Count > 0)
        {
            StatusMessage = SelectedFiles.Count == 1
                ? "1 file ready. Choose how to send it."
                : $"{SelectedFiles.Count} files ready. Choose how to send them.";
        }
        CommandManager.InvalidateRequerySuggested();
    }

    private void SelectSendMethod(SendMethodChoice method)
    {
        if (_sendMethod == method) return;

        _sendMethod = method;
        _pairedInvitation = null;
        _selectedPeer = null;
        _selectedTrustedDevice = null;
        IsSavedDeviceConnectVisible = false;
        PairInputUri = string.Empty;
        PairingStatusText = "Paste a current invitation, or choose a nearby device below.";
        NotifySendState();
    }

    private void SelectPairDirection(PairDirectionChoice direction)
    {
        if (_pairDirection == direction) return;
        _pairDirection = direction;
        OnPropertyChanged(nameof(IsUseInvitationSelected));
        OnPropertyChanged(nameof(IsShowThisPcQrSelected));
    }

    private void ResetSendSelection()
    {
        _sendMethod = SendMethodChoice.None;
        _pairedInvitation = null;
        _selectedPeer = null;
        _selectedTrustedDevice = null;
        IsSavedDeviceConnectVisible = false;
        PairInputUri = string.Empty;
        PairingStatusText = "Paste a current invitation, or choose a nearby device below.";
        NotifySendState();
    }

    private void NotifySendState()
    {
        OnPropertyChanged(nameof(HasSelectedFiles));
        OnPropertyChanged(nameof(IsQuickQrSelected));
        OnPropertyChanged(nameof(IsNearbySelected));
        OnPropertyChanged(nameof(IsTrustedSelected));
        OnPropertyChanged(nameof(IsSendActionVisible));
        OnPropertyChanged(nameof(SelectedSendMethodText));
        OnPropertyChanged(nameof(HasSelectedSendMethodText));
        OnPropertyChanged(nameof(SendActionText));
        OnPropertyChanged(nameof(IsPrimaryBridgedTrustedPeerSelected));
        OnPropertyChanged(nameof(PrimaryBridgedTrustedPeerActionText));
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task StartQuickShareSafelyAsync()
    {
        if (SelectedFiles.Count == 0 || IsTransferActive) return;
        if (_sendMethod != SendMethodChoice.QuickQr)
            SelectSendMethod(SendMethodChoice.QuickQr);
        if (IsPairModalVisible && _hostedSendRequest != null) return;

        try
        {
            await StartHostedSendPairingAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not show the QR code: {ex.Message}";
        }
    }

    private async Task StartSavedDeviceQrSafelyAsync()
    {
        if (_selectedTrustedDevice is null || SelectedFiles.Count == 0 || IsTransferActive)
            return;
        try
        {
            await StartHostedSendPairingAsync();
            if (IsPairModalVisible)
                IsSavedDeviceConnectVisible = false;
        }
        catch (Exception ex)
        {
            PairingStatusText = $"Could not show the QR code: {ex.Message}";
        }
    }

    private void ExecuteAddFiles()
    {
        var dlg = new OpenFileDialog
        {
            Multiselect = true,
            Title = "Select files to send with Glide"
        };
        if (dlg.ShowDialog() == true)
        {
            AddDroppedFiles(dlg.FileNames);
        }
    }

    private void RefreshNetworkInfo()
    {
        try
        {
            var readiness = DesktopInvitationManager.EvaluateReadiness(
                SystemNetworkSnapshotProvider.Instance.GetSnapshot());
            LocalIpText = readiness.CandidateAddresses.Count > 0
                ? string.Join(", ", readiness.CandidateAddresses)
                : "127.0.0.1";
        }
        catch
        {
            LocalIpText = "127.0.0.1";
        }
    }

    private static bool TryReadPairingLinkFromClipboard(out string invitationUri)
    {
        invitationUri = string.Empty;
        try
        {
            if (!Clipboard.ContainsText())
            {
                return false;
            }

            string candidate = Clipboard.GetText().Trim();
            if (candidate.StartsWith(HotspotInvitationCodec.Prefix, StringComparison.OrdinalIgnoreCase))
            {
                _ = HotspotInvitationCodec.Decode(candidate);
                invitationUri = candidate;
                return true;
            }
            if (!candidate.StartsWith("glide://pair/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Decode now so opening the sheet never turns an arbitrary clipboard value into a
            // pairing attempt. Detailed errors remain available when the user submits manually.
            _ = InvitationCodec.Decode(candidate);
            invitationUri = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ExecuteAddFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select a folder to send with Glide"
        };

        if (dialog.ShowDialog() == true)
        {
            AddDroppedFiles([dialog.FolderName]);
        }
    }

    private void ExecuteSubmitPairModal()
    {
        SelectPairDirection(PairDirectionChoice.UseInvitation);
        if (string.IsNullOrWhiteSpace(PairInputUri))
        {
            StatusMessage = "Scan a Glide QR code or paste a pairing code to continue.";
            return;
        }

        string trimmedUri = PairInputUri.Trim();
        if (TryApplyPairingInvitation(trimmedUri, showErrors: true))
        {
            IsPairModalVisible = false;
            PairInputUri = "";
            if (SelectedFiles.Count == 0 || string.Equals(CurrentTab, "Receive", StringComparison.OrdinalIgnoreCase))
            {
                if (_pairedInvitation != null)
                {
                    _ = ExecuteReceiveFromInvitationSafelyAsync(_pairedInvitation);
                }
            }
            else
            {
                CurrentTab = "Send";
                NotifySendState();
            }
        }
    }

    private async Task ExecuteReceiveFromInvitationSafelyAsync(
        LanInvitation invitation,
        string? preferredGatewayAddress = null)
    {
        if (IsTransferActive) return;

        _activeTransferCts?.Dispose();
        _activeTransferCts = new CancellationTokenSource();
        var cancellationToken = _activeTransferCts.Token;

        try
        {
            RunOnUi(() =>
            {
                CurrentTab = "Receive";
                IsTransferActive = true;
                TransferTitle = $"Connecting to {invitation.Name}...";
                TotalProgress = 0;
                _transferStopwatch.Restart();
            });

            var request = new DesktopReceiveRequest(
                StagingStore: new QuarantineStagingStore(destinationRoot: ReceiveDirectory),
                LocalDeviceName: Environment.MachineName,
                TrustManager: _trustManager,
                Invitation: invitation,
                ResumeStore: _resumeStore,
                PreferredGatewayAddress: preferredGatewayAddress);

            DesktopTransferResult result = await _transferRuntime.ReceiveFromInvitationAsync(
                request,
                this,
                cancellationToken);

            RunOnUi(() => StatusMessage = result.Message);
        }
        catch (OperationCanceledException)
        {
            RunOnUi(() => StatusMessage = "Receive cancelled.");
        }
        catch (Exception ex)
        {
            RunOnUi(() => StatusMessage = $"Receive failed: {ex.Message}");
        }
        finally
        {
            RunOnUi(() =>
            {
                _transferStopwatch.Stop();
                IsTransferActive = false;
                Consent.IsOfferModalVisible = false;
                _pairedInvitation = null;
            });
        }
    }

    private bool TryApplyPairingInvitation(string invitationUri, bool showErrors)
    {
        try
        {
            if (invitationUri.StartsWith(HotspotInvitationCodec.Prefix, StringComparison.OrdinalIgnoreCase))
            {
                HotspotInvitation hotspot = HotspotInvitationCodec.Decode(invitationUri);
                _ = ExecuteJoinHotspotInvitationAsync(hotspot);
                return false;
            }

            LanInvitation invitation = InvitationCodec.Decode(invitationUri);
            if (invitation.IsExpired())
            {
                if (showErrors)
                {
                    MessageBox.Show(
                        "This pairing code has expired. Ask the receiving device to show a fresh QR code.",
                        "Pairing code expired",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
                return false;
            }

            if (_selectedPeer is not null &&
                !string.Equals(invitation.Presence, _selectedPeer.PresenceId, StringComparison.Ordinal))
            {
                if (showErrors)
                {
                    MessageBox.Show(
                        $"This pairing code does not belong to {_selectedPeer.DeviceName}. Select the device that displayed this code, or use its current QR code.",
                        "Different device selected",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
                return false;
            }

            LanEndpoint? targetEndpoint = invitation.Endpoints.FirstOrDefault();
            if (targetEndpoint is null)
            {
                throw new InvalidDataException("The pairing code did not include a reachable device address.");
            }

            PeerHost = targetEndpoint.Address;
            PeerPort = targetEndpoint.Port;
            if (SendMethod is SendMethodChoice.None or SendMethodChoice.QuickQr)
                SelectSendMethod(SendMethodChoice.Nearby);
            _pairedInvitation = invitation;
            _pairingExpiryTimer.Start();
            PairingStatusText = $"Invitation ready for {invitation.Name}. Glide will verify the device before sending.";
            StatusMessage = PairingStatusText;
            NotifySendState();
            return true;
        }
        catch (Exception ex)
        {
            if (showErrors)
            {
                MessageBox.Show(
                    $"That pairing code could not be used:\n\n{ex.Message}",
                    "Pairing failed",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            return false;
        }
    }

    private bool ShouldKeepSharedListenerAlive() =>
        _pairing.IsReadyWindowActive ||
        SuperGlide.PairingCoordinator.IsReadyWindowActive ||
        HasRetainedResumeWork ||
        TrustedDevices.Count > 0 ||
        SuperGlide.IsActive ||
        IsPcHotspotActive ||
        IsOfflineHotspotActive;

    private async Task ToggleListenerAsync()
    {
        if (IsListening)
        {
            _invitationRotationCts?.Cancel();
            _invitationRotationCts?.Dispose();
            _invitationRotationCts = null;
            _invitationAuthority.RevokeActive();
            ActiveInvitationUri = "";
            _activeInvitation = null;
            if (!ShouldKeepSharedListenerAlive())
            {
                _mdnsService.StopAdvertising();
                TlsSocketListener? oldListener = _listener;
                _listener = null;
                oldListener?.Dispose();
            }
            else if (ListeningPort > 0)
            {
                _mdnsService.StartAdvertising(
                    deviceName: Environment.MachineName,
                    port: ListeningPort,
                    presenceId: SuperGlide.PairingCoordinator.ActiveWindowPresenceId ?? _pairing.ActiveWindowPresenceId ?? _backgroundResumePresenceId,
                    pairReady: _pairing.IsReadyWindowActive || SuperGlide.PairingCoordinator.IsReadyWindowActive,
                    trustedReconnectSupported: true);
            }
            IsListening = false;
            StatusMessage = "Receiving is off. Turn it on in Receive when you are ready.";
            return;
        }

        // Scan only a bounded portion of the configured destination, off the UI
        // thread. Old verified commit copies can remain after an interrupted run.
        try
        {
            await Task.Run(() =>
            {
                var store = new QuarantineStagingStore(destinationRoot: ReceiveDirectory);
                store.PurgeAbandonedCommitFiles();
                store.PurgeAbandonedQuarantineSessions();
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = "The receiving folder is unavailable. Choose a safe folder in Settings and try again.";
            return;
        }

        bool wasPairListener = _listener != null;
        if (_listener == null)
        {
            try { _listener = new TlsSocketListener(ListenerPortPreference); }
            catch { _listener = new TlsSocketListener(0); }
        }

        ListeningPort = _listener.BoundPort;
        if (_hotspotService is WindowsHotspotService whs) whs.ActiveTcpPort = ListeningPort;
        IsListening = true;
        RefreshSuperGlideFirewallStatus();

        RefreshReceiverInvitation();
        _invitationRotationCts?.Dispose();
        _invitationRotationCts =
            new CancellationTokenSource();

        StatusMessage = "Ready to share on this network.";
        _ = Task.Run(
            async () =>
                await RunInvitationRotationLoopAsync(
                    _invitationRotationCts.Token));
        if (!wasPairListener) _ = Task.Run(RunListenerLoopAsync);
    }

    private async Task RunInvitationRotationLoopAsync(
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(
                    TimeSpan.FromSeconds(100),
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            RunOnUi(() =>
            {
                if (IsListening &&
                    _listener != null &&
                    !IsTransferActive &&
                    _hostedSendRequest == null &&
                    !_pairing.IsReadyWindowActive)
                {
                    _invitationAuthority.RevokeActive();
                    RefreshReceiverInvitation();
                    StatusMessage = "Ready to share on this network.";
                }
            });
        }
    }

    private async Task RunListenerLoopAsync()
    {
        while (true)
        {
            TlsSocketListener? activeListener = _listener;
            if (activeListener == null)
            {
                break;
            }
            try
            {
                var conn = await activeListener.AcceptConnectionAsync();
                LanSessionDispatchKind kind = await LanSessionPreambleInspector.InspectAndPrepareAsync(conn);
                if (kind == LanSessionDispatchKind.Profile2Gld2)
                {
                    DesktopPairingCoordinator targetPairing = SuperGlide.PairingCoordinator.IsReadyWindowActive
                        ? SuperGlide.PairingCoordinator
                        : _pairing;
                    bool acceptTrusted = _trustManager != null && (IsListening || TrustedDevices.Count > 0 || SuperGlide.IsActive || IsPcHotspotActive || IsOfflineHotspotActive);
                    await DesktopProfile2Router.RouteAsync(
                        conn, targetPairing, acceptTrusted ? HandleTrustedIncomingAsync : null,
                        openDeadline: null, CancellationToken.None, HandleResumeConnectionAsync);
                }
                else if (kind == LanSessionDispatchKind.Profile1LanRecord &&
                         (IsListening || _hostedSendRequest != null))
                {
                    await HandleInboundTransferAsync(conn);
                }
                else
                {
                    await conn.DisposeAsync();
                }
            }
            catch (Exception ex)
            {
                if (_listener == null || !ReferenceEquals(_listener, activeListener))
                {
                    break;
                }
                RunOnUi(() => StatusMessage = $"Inbound connection failed: {ex.Message}. Listening on port {ListeningPort}...");
            }
        }
    }

    private Task<TlsSocketListener> EnsurePairListenerAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_listener is { } existing) return Task.FromResult(existing);
        try { _listener = new TlsSocketListener(ListenerPortPreference); }
        catch { _listener = new TlsSocketListener(0); }
        ListeningPort = _listener.BoundPort;
        if (_hotspotService is WindowsHotspotService whs) whs.ActiveTcpPort = ListeningPort;
        _ = Task.Run(RunListenerLoopAsync);
        return Task.FromResult(_listener);
    }

    private void ReleasePairListener()
    {
        if (IsListening)
        {
            RunOnUi(RefreshReceiverInvitation);
            return;
        }
        if (ShouldKeepSharedListenerAlive() && ListeningPort > 0)
        {
            _mdnsService.StartAdvertising(
                deviceName: Environment.MachineName,
                port: ListeningPort,
                presenceId: SuperGlide.PairingCoordinator.ActiveWindowPresenceId ?? _pairing.ActiveWindowPresenceId ?? _backgroundResumePresenceId,
                pairReady: _pairing.IsReadyWindowActive || SuperGlide.PairingCoordinator.IsReadyWindowActive,
                trustedReconnectSupported: true);
            return;
        }
        _mdnsService.StopAdvertising();
        TlsSocketListener? oldListener = _listener;
        _listener = null;
        oldListener?.Dispose();
    }

    private async Task HandleTrustedIncomingAsync(
        TlsSocketConnection connection,
        Profile2Message.SessionOpen open,
        CancellationToken cancellationToken)
    {
        await using (connection)
        {
            _activeTransferCts?.Dispose();
            _activeTransferCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var linkedToken = _activeTransferCts.Token;

            RunOnUi(() =>
            {
                CurrentTab = "Receive";
                IsTransferActive = true;
                TransferTitle = "Receiving from paired device…";
                TotalProgress = 0;
                _transferStopwatch.Restart();
            });
            try
            {
                var request = new DesktopReceiveRequest(
                    new QuarantineStagingStore(destinationRoot: ReceiveDirectory),
                    LocalDeviceName: Environment.MachineName,
                    TrustManager: _trustManager, ResumeStore: _resumeStore);
                DesktopTransferResult result = await _transferRuntime.ReceiveTrustedAsync(
                    connection, open, request, this, linkedToken);
                RunOnUi(() => StatusMessage = result.Message);
                await RefreshResumeEntriesAsync();
            }
            finally
            {
                RunOnUi(() =>
                {
                    _transferStopwatch.Stop();
                    IsTransferActive = _transferRuntime.Snapshot.IsActive;
                    Consent.IsOfferModalVisible = false;
                    RefreshTrustedDevices();
                });
            }
        }
    }

    private async Task HandleInboundTransferAsync(TlsSocketConnection conn)
    {
        await using (conn)
        {
            _activeTransferCts?.Dispose();
            _activeTransferCts = new CancellationTokenSource();
            var cancellationToken = _activeTransferCts.Token;

            try
            {
                DesktopSendRequest? hostedRequest = _hostedSendRequest;
                RunOnUi(() =>
                {
                    IsQrZoomModalVisible = false;
                    CurrentTab = hostedRequest == null ? "Receive" : "Send";
                    IsTransferActive = true;
                    TransferTitle = hostedRequest == null
                        ? "Incoming connection..."
                        : "Phone connected. Preparing transfer...";
                    TotalProgress = 0;
                    _transferStopwatch.Restart();
                });

                DesktopTransferResult result;
                if (hostedRequest != null)
                {
                    result = await _transferRuntime.SendHostedAsync(
                        conn,
                        hostedRequest with { HostedInvitationAuthority = _invitationAuthority, ResumeStore = _resumeStore },
                        this,
                        cancellationToken);
                }
                else
                {
                    result = await _transferRuntime.ReceiveAsync(
                        conn,
                        new DesktopReceiveRequest(
                            new QuarantineStagingStore(
                                destinationRoot: ReceiveDirectory),
                            _invitationAuthority,
                            LocalDeviceName: Environment.MachineName,
                            TrustManager: _trustManager,
                            ResumeStore: _resumeStore),
                        this,
                        cancellationToken);
                }

                RunOnUi(() => StatusMessage = result.Message);
            }
            finally
            {
                RunOnUi(() =>
                {
                    _transferStopwatch.Stop();
                    IsTransferActive = false;
                    Consent.IsOfferModalVisible = false;
                    _hostedSendRequest = null;
                    IsPairModalVisible = false;
                    OnPropertyChanged(nameof(IsHostedSendQrVisible));
                    OnPropertyChanged(nameof(PairingSheetTitle));
                    OnPropertyChanged(nameof(PairingSheetInstruction));
                    if (IsListening && _listener != null)
                    {
                        RefreshReceiverInvitation();
                    }
                });
            }
        }
    }

    private async Task ExecuteSendFilesAsync()
    {
        if (SelectedFiles.Count == 0) return;
        if (SendMethod == SendMethodChoice.Trusted)
        {
            await ExecuteTrustedSendAsync();
            return;
        }
        if (SendMethod is not (SendMethodChoice.Nearby or SendMethodChoice.Trusted) ||
            _pairedInvitation == null ||
            (SendMethod == SendMethodChoice.Trusted && _selectedTrustedDevice is null))
        {
            StatusMessage = "Choose a sending method and complete pairing before sending.";
            return;
        }
        if (_pairedInvitation.IsExpired())
        {
            _pairedInvitation = null;
            NotifySendState();
            StatusMessage = "That invitation expired. Ask the receiving device for a fresh one.";
            return;
        }

        _activeTransferCts?.Dispose();
        _activeTransferCts = new CancellationTokenSource();
        var cancellationToken = _activeTransferCts.Token;

        try
        {
            IsTransferActive = true;
            TransferTitle = $"Connecting to {PeerHost}:{PeerPort}...";
            TotalProgress = 0;
            _transferStopwatch.Restart();

            var files = SelectedFiles
                .Select(item => new DesktopTransferFile(item.FilePath, item.Name))
                .ToList();

            var result = await _transferRuntime.SendAsync(
                new DesktopSendRequest(
                    PeerHost,
                    PeerPort,
                    files,
                    _pairedInvitation,
                    Environment.MachineName,
                    TrustManager: _trustManager,
                    ExpectedPeerFingerprintHex: _selectedTrustedDevice?.FingerprintHex,
                    ResumeStore: _resumeStore),
                this,
                cancellationToken);

            StatusMessage = result.Message;
        }
        finally
        {
            _transferStopwatch.Stop();
            IsTransferActive = false;
            Consent.IsOfferModalVisible = false;
            // LAN invitations are short-lived bearer credentials and are consumed by a
            // connection attempt. Never present a stale invitation as ready for another send.
            _pairedInvitation = null;
            PairingStatusText = "Transfer finished. Use a fresh invitation to send again.";
            NotifySendState();
        }
    }

    private async Task ExecuteTrustedSendAsync()
    {
        TrustedDeviceViewModel? peer = _selectedTrustedDevice;
        if (peer == null || _trustManager == null)
        {
            StatusMessage = "Choose a paired device to send to.";
            return;
        }

        _activeTransferCts?.Dispose();
        _activeTransferCts = new CancellationTokenSource();
        try
        {
            IsTransferActive = true;
            TransferTitle = $"Connecting to {peer.DisplayName}…";
            TotalProgress = 0;
            _transferStopwatch.Restart();

            var trustedPeerModel = _trustManager.GetTrustedPeers()
                .FirstOrDefault(p => string.Equals(p.FingerprintHex, peer.FingerprintHex, StringComparison.OrdinalIgnoreCase))
                ?? new DesktopTrustedPeer(
                    peer.FingerprintHex,
                    string.Empty,
                    peer.DisplayName,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Platform: peer.Platform,
                    LastKnownHost: peer.LastKnownHost,
                    LastKnownPort: peer.LastKnownPort);
            IReadOnlyList<TrustedEndpointCandidate> candidates =
                MergeWithLiveBridgeCandidates(
                    trustedPeerModel,
                    await TrustedEndpointResolver.ResolveCandidatesFastAsync(
                        _mdnsService,
                        trustedPeerModel,
                        maxWaitMs: 350,
                        cancellationToken: _activeTransferCts.Token));
            var files = SelectedFiles
                .Select(item => new DesktopTransferFile(item.FilePath, item.Name))
                .ToList();
            var request = new DesktopSendRequest(
                Host: peer.LastKnownHost ?? "",
                Port: peer.LastKnownPort ?? 0,
                Files: files,
                LocalDeviceName: Environment.MachineName,
                TrustManager: _trustManager,
                ExpectedPeerFingerprintHex: peer.FingerprintHex,
                CandidateDetails: candidates.Count > 0 ? candidates : null,
                RefreshCandidatesAsync: async ct =>
                    MergeWithLiveBridgeCandidates(
                        trustedPeerModel,
                        await TrustedEndpointResolver.ResolveCandidatesFastAsync(
                            _mdnsService,
                            trustedPeerModel,
                            maxWaitMs: 450,
                            cancellationToken: ct)),
                ResumeStore: _resumeStore);
            _pendingTrustedSend = true;
            DesktopTransferResult result = await _transferRuntime.SendTrustedAsync(
                request, this, _activeTransferCts.Token);
            StatusMessage = result.Message;
            await RefreshResumeEntriesAsync();
            if (result.Success) RefreshTrustedDevices();
        }
        finally
        {
            _pendingTrustedSend = false;
            _transferStopwatch.Stop();
            IsTransferActive = false;
            Consent.IsOfferModalVisible = false;
            _activeTransferCts?.Dispose();
            _activeTransferCts = null;
            NotifySendState();
        }
    }

    private async Task ExecuteSendFilesSafelyAsync()
    {
        try
        {
            await ExecuteSendFilesAsync();
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Transfer cancelled. Your selected files remain in the queue.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Send failed: {ex.Message}";
            MessageBox.Show(
                $"Glide could not send the selected files.\n\n{ex.Message}",
                "Send failed",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private async Task StartHostedSendPairingAsync()
    {
        if (!IsListening || _listener == null)
        {
            await ToggleListenerAsync();
        }

        if (!IsListening || _listener == null)
        {
            StatusMessage = "Glide could not start local receiving. Check the network and try again.";
            return;
        }

        var files = SelectedFiles
            .Select(item => new DesktopTransferFile(item.FilePath, item.Name))
            .ToList();
        if (files.Count == 0)
        {
            StatusMessage = "Select at least one file before showing a QR code.";
            return;
        }

        _invitationAuthority.RevokeActive();
        RefreshReceiverInvitation(overrideHostRole: HotspotInvitationCodec.RoleSender);
        if (_activeInvitation == null)
        {
            StatusMessage = "Glide could not create a pairing QR code. Try again.";
            return;
        }

        _hostedSendRequest = new DesktopSendRequest(
            Host: string.Empty,
            Port: 0,
            Files: files,
            Invitation: _activeInvitation,
            LocalDeviceName: Environment.MachineName,
            TrustManager: _trustManager,
            ExpectedPeerFingerprintHex: _selectedTrustedDevice?.FingerprintHex,
            HostedInvitationAuthority: _invitationAuthority,
            ResumeStore: _resumeStore);
        PairInputUri = string.Empty;
        IsPairModalVisible = true;
        OnPropertyChanged(nameof(IsHostedSendQrVisible));
        OnPropertyChanged(nameof(PairingSheetTitle));
        OnPropertyChanged(nameof(PairingSheetInstruction));
        StatusMessage = _selectedTrustedDevice is null
            ? "Scan the QR code with Glide on the receiving phone."
            : $"Waiting for {SelectedTrustedDeviceName} to scan the QR code.";
    }

    public async Task<bool> ConfirmOfferAsync(
        DesktopOffer offer,
        CancellationToken cancellationToken)
    {
        RunOnUi(() => TransferTitle = $"Incoming transfer from {offer.PeerName}");
        return await Consent.ConfirmOfferAsync(offer, cancellationToken);
    }

    public async Task<bool> ConfirmRecipientAsync(
        string peerName,
        CancellationToken cancellationToken)
    {
        RunOnUi(() =>
        {
            // The pairing sheet must not cover the next identity-enrolment
            // prompt. Leaving it open made a successful QR connection look
            // like an automatic cancellation: identity verification waited
            // for a confirmation that the user could not see.
            IsPairModalVisible = false;
            StatusMessage = $"{peerName} connected. Confirm the device, then choose whether to remember it.";
        });
        return await Consent.ConfirmRecipientAsync(peerName, cancellationToken);
    }

    public async Task<bool> ConfirmPeerEnrollmentAsync(
        VerifiedDesktopPeerIdentity peer,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_trustManager == null)
        {
            return false;
        }

        RunOnUi(() => TransferTitle = $"Verify identity for {peer.DisplayName}");
        return await Consent.ConfirmTrustEnrollmentAsync(peer.DisplayName,
            FormatFingerprint(peer.FingerprintHex), cancellationToken);
    }

    public void OnInvitationConsumed(DesktopTransferDirection direction)
    {
        RunOnUi(() =>
        {
            if (direction == DesktopTransferDirection.Send)
            {
                _pairedInvitation = null;
                NotifySendState();
            }
            else
            {
                _activeInvitation = null;
                _mdnsService.StopAdvertising();
                ActiveInvitationUri = "";
            }
        });
    }

    public void OnPeerIdentified(
        DesktopTransferDirection direction,
        string peerName)
    {
        RunOnUi(() =>
        {
            TransferTitle =
                direction == DesktopTransferDirection.Receive
                    ? $"Receiving from {peerName}"
                    : $"Sending to {peerName}";
        });
    }

    public void OnStatus(
        DesktopTransferDirection direction,
        string message)
    {
        if (message.Contains(
                "Trusted identity authenticated",
                StringComparison.OrdinalIgnoreCase))
        {
            RefreshTrustSummary();
        }

        RunOnUi(() =>
        {
            StatusMessage = message;
            if (message.Contains(
                "Waiting for peer approval",
                StringComparison.OrdinalIgnoreCase))
            {
                TransferTitle = message;
            }
        });
    }

    public void OnProgress(DesktopTransferProgress progress)
    {
        if (Interlocked.Exchange(ref _coalescedProgress, progress) != null)
        {
            return;
        }

        RunOnUiNonBlocking(() =>
        {
            var latest = Interlocked.Exchange(ref _coalescedProgress, null);
            if (latest == null || !IsTransferActive)
            {
                return;
            }

            if (_rateCalculatorRunId != _transferRuntime.Snapshot.RunId)
            {
                _rateCalculatorRunId = _transferRuntime.Snapshot.RunId;
                _transferRateCalculator.Reset(latest.TransferredBytes);
            }

            CurrentFileName = latest.ItemName;
            TotalProgress = latest.Fraction * 100.0;

            var rateSnapshot = _transferRateCalculator.UpdateSnapshot(
                latest.TransferredBytes,
                latest.TotalBytes);

            bool isTransferring = _transferRuntime.Snapshot.Phase == DesktopTransferPhase.Transferring;
            TransferRateText = isTransferring ? rateSnapshot.RateText : "";
            RemainingTimeText = isTransferring ? rateSnapshot.RemainingTimeText : "";
            ElapsedTimeText = rateSnapshot.ElapsedTimeText;
            TransferredBytesText =
                $"{TransferItemViewModel.FormatSize(latest.TransferredBytes)} / " +
                $"{TransferItemViewModel.FormatSize(latest.TotalBytes)}";
        });
    }

    public void OnItemStatus(
        DesktopTransferDirection direction,
        string itemName,
        string status)
    {
        RunOnUi(() =>
        {
            CurrentFileName = itemName;
            if (direction == DesktopTransferDirection.Send)
            {
                var selected = SelectedFiles.FirstOrDefault(
                    item => string.Equals(
                        item.Name,
                        itemName,
                        StringComparison.Ordinal));
                if (selected != null)
                {
                    selected.Status = status;
                }
            }
        });
    }

    public void OnItemStatusBatch(
        DesktopTransferDirection direction,
        IReadOnlyList<string> itemNames,
        string status)
    {
        if (itemNames.Count == 0) return;
        RunOnUi(() =>
        {
            CurrentFileName = itemNames[^1];
            if (direction == DesktopTransferDirection.Send)
            {
                var nameSet = new HashSet<string>(itemNames, StringComparer.Ordinal);
                foreach (var item in SelectedFiles)
                {
                    if (nameSet.Contains(item.Name))
                    {
                        item.Status = status;
                    }
                }
            }
        });
    }

    public void OnHistory(DesktopHistoryEntry entry)
    {
        try
        {
            _stateStore.AppendVerifiedHistory(entry);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(
                $"Failed to persist transfer history: {ex.Message}");
        }

        RunOnUi(() =>
        {
            Transfer.RecordVerifiedFile(entry);
            Activity.Entries.Insert(
                0,
                ToHistoryViewModel(entry));
        });
    }

    public void OnHistoryBatch(IReadOnlyList<DesktopHistoryEntry> entries)
    {
        if (entries.Count == 0) return;

        try
        {
            _stateStore.AppendVerifiedHistoryBatch(entries);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(
                $"Failed to persist transfer history batch: {ex.Message}");
        }

        RunOnUi(() =>
        {
            foreach (DesktopHistoryEntry entry in entries)
            {
                Transfer.RecordVerifiedFile(entry);
                Activity.Entries.Insert(
                    0,
                    ToHistoryViewModel(entry));
            }
        });
    }

    private IReadOnlyList<TrustedEndpointCandidate> MergeWithLiveBridgeCandidates(
        DesktopTrustedPeer peer,
        IReadOnlyList<TrustedEndpointCandidate> resolved)
    {
        var livePeers = _directBridgeSnapshot.BridgedPeers
            .Concat(_hotspotDiscoverySnapshot.HotspotPeers)
            .ToArray();
        if (livePeers.Length == 0) return resolved;

        IReadOnlyList<TrustedEndpointCandidate> bridgeCandidates =
            TrustedEndpointResolver.ResolveCandidates(peer, livePeers)
                .Where(static c => !c.IsSavedEndpoint)
                .ToArray();
        if (bridgeCandidates.Count == 0) return resolved;

        var merged = new List<TrustedEndpointCandidate>(TrustedEndpointResolver.DefaultMaxCandidates);
        var seen = new HashSet<(string Host, int Port)>();
        foreach (TrustedEndpointCandidate candidate in bridgeCandidates.Concat(resolved))
        {
            var key = (candidate.Endpoint.Address, candidate.Endpoint.Port);
            if (seen.Add(key))
            {
                merged.Add(candidate);
                if (merged.Count >= TrustedEndpointResolver.DefaultMaxCandidates) break;
            }
        }
        return merged;
    }

    private void InitializePersistentTrust()
    {
        try
        {
            _trustManager =
                new DesktopPersistentTrustManager(
                    new DesktopPersistentIdentityStore(),
                    new DesktopTrustStore());

            DesktopTrustInitialization initialization =
                _trustManager.Initialize();

            LocalIdentityFingerprint =
                FormatFingerprint(
                    initialization.LocalFingerprintHex);
            TrustedDeviceCount =
                _trustManager
                    .GetTrustedPeers()
                    .Count;

            if (initialization
                .ResetAfterIdentityLossOrChange)
            {
                StatusMessage =
                    $"Persistent identity changed or was restored without its protected key. " +
                    $"{initialization.RevokedPeerCount} trusted device(s) were revoked.";
            }
        }
        catch (Exception ex)
        {
            _trustManager = null;
            LocalIdentityFingerprint =
                "Unavailable";
            TrustedDeviceCount = 0;
            StatusMessage =
                "Persistent identity is unavailable. " +
                "One-use invitation pairing remains available, but trusted-device mode is disabled. " +
                ex.Message;
        }
    }

    private void RefreshTrustSummary()
    {
        DesktopPersistentTrustManager? manager =
            _trustManager;
        if (manager == null)
        {
            return;
        }

        try
        {
            string fingerprint =
                FormatFingerprint(
                    manager.LocalFingerprintHex());
            int count =
                manager.GetTrustedPeers().Count;

            RunOnUi(() =>
            {
                LocalIdentityFingerprint =
                    fingerprint;
                TrustedDeviceCount =
                    count;
                RefreshTrustedDevices();
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine(
                $"Failed to refresh persistent trust summary: {ex.Message}");
        }
    }

    private void RefreshTrustedDevices()
    {
        DesktopPersistentTrustManager? manager = _trustManager;
        if (manager == null)
        {
            return;
        }

        try
        {
            IReadOnlyList<DesktopTrustedPeer> peers = manager.GetTrustedPeers();
            RunOnUi(() =>
            {
                TrustedDevices.Clear();
                foreach (DesktopTrustedPeer peer in peers.OrderBy(peer => peer.DisplayName))
                {
                    TrustedDevices.Add(new TrustedDeviceViewModel(peer));
                }

                TrustedDeviceCount = TrustedDevices.Count;
                if (_selectedTrustedDevice is not null &&
                    !TrustedDevices.Any(device => device.FingerprintHex == _selectedTrustedDevice.FingerprintHex))
                {
                    _selectedTrustedDevice = null;
                    _pairedInvitation = null;
                    NotifySendState();
                }

                RebuildHotspotPeers();
                UpdateTrustedDevicesReachability();
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to read trusted devices: {ex.Message}");
        }
    }

    private void ExecuteRevokeTrustedDevice(object? parameter)
    {
        if (parameter is not TrustedDeviceViewModel device || _trustManager == null)
        {
            return;
        }

        try
        {
            if (_trustManager.RevokePeer(device.FingerprintHex))
            {
                _ = RemoveResumeAuthorityAsync(device.FingerprintHex);
                StatusMessage = $"Removed {device.DisplayName} from trusted devices.";
                RefreshTrustedDevices();
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not remove trusted device: {ex.Message}";
        }
    }

    private void ApplyAppearance()
    {
        if (SystemParameters.HighContrast)
        {
            SetBrush("AppBackgroundBrush", SystemColors.WindowColor);
            SetBrush("SidebarBrush", SystemColors.WindowColor);
            SetBrush("SurfaceBrush", SystemColors.WindowColor);
            SetBrush("SurfaceRaisedBrush", SystemColors.ControlColor);
            SetBrush("SurfaceSelectedBrush", SystemColors.HighlightColor);
            SetBrush("PrimaryBrush", SystemColors.HighlightColor);
            SetBrush("PrimaryHoverBrush", SystemColors.HighlightColor);
            SetBrush("TextPrimaryBrush", SystemColors.WindowTextColor);
            SetBrush("TextSecondaryBrush", SystemColors.WindowTextColor);
            SetBrush("BorderBrush", SystemColors.WindowTextColor);
            SetBrush("FocusBrush", SystemColors.HighlightColor);
            return;
        }

        bool dark = AppearanceMode == "Dark" ||
            (AppearanceMode == "System" && IsSystemDark());
        if (dark)
        {
            SetBrush("AppBackgroundBrush", ColorFrom("0F172A"));
            SetBrush("SidebarBrush", ColorFrom("111C31"));
            SetBrush("SurfaceBrush", ColorFrom("16233A"));
            SetBrush("SurfaceRaisedBrush", ColorFrom("1D2D47"));
            SetBrush("SurfaceSelectedBrush", ColorFrom("173B7D"));
            SetBrush("PrimaryBrush", ColorFrom("6D98FF"));
            SetBrush("PrimaryHoverBrush", ColorFrom("8AADFF"));
            SetBrush("TextPrimaryBrush", ColorFrom("F3F7FF"));
            SetBrush("TextSecondaryBrush", ColorFrom("B7C3D8"));
            SetBrush("BorderBrush", ColorFrom("2A3B57"));
            SetBrush("SuccessBrush", ColorFrom("63D7A8"));
            SetBrush("SuccessSurfaceBrush", ColorFrom("123B32"));
            SetBrush("WarningBrush", ColorFrom("FFD184"));
            SetBrush("WarningSurfaceBrush", ColorFrom("493315"));
            SetBrush("ErrorBrush", ColorFrom("FF9EAA"));
            SetBrush("ErrorSurfaceBrush", ColorFrom("4D202A"));
            SetBrush("FocusBrush", ColorFrom("9EBAFF"));
        }
        else
        {
            SetBrush("AppBackgroundBrush", ColorFrom("F6F8FC"));
            SetBrush("SidebarBrush", Colors.White);
            SetBrush("SurfaceBrush", Colors.White);
            SetBrush("SurfaceRaisedBrush", ColorFrom("F1F5FB"));
            SetBrush("SurfaceSelectedBrush", ColorFrom("E8F0FF"));
            SetBrush("PrimaryBrush", ColorFrom("2457E6"));
            SetBrush("PrimaryHoverBrush", ColorFrom("1D46BF"));
            SetBrush("TextPrimaryBrush", ColorFrom("14213D"));
            SetBrush("TextSecondaryBrush", ColorFrom("55627A"));
            SetBrush("BorderBrush", ColorFrom("DCE4F2"));
            SetBrush("SuccessBrush", ColorFrom("087E5B"));
            SetBrush("SuccessSurfaceBrush", ColorFrom("E7F7F0"));
            SetBrush("WarningBrush", ColorFrom("A15C00"));
            SetBrush("WarningSurfaceBrush", ColorFrom("FFF4DE"));
            SetBrush("ErrorBrush", ColorFrom("C42B3A"));
            SetBrush("ErrorSurfaceBrush", ColorFrom("FDECEE"));
            SetBrush("FocusBrush", ColorFrom("2457E6"));
        }
    }

    private static bool IsSystemDark()
    {
        try
        {
            object? value = Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme",
                1);
            return value is int setting && setting == 0;
        }
        catch
        {
            return false;
        }
    }

    private static Color ColorFrom(string hex) =>
        (Color)ColorConverter.ConvertFromString($"#{hex}");

    private static void SetBrush(string key, Color color)
    {
        if (Application.Current is not null)
        {
            Application.Current.Resources[key] = new SolidColorBrush(color);
        }
    }

    private static string FormatFingerprint(
        string fingerprintHex)
    {
        if (string.IsNullOrWhiteSpace(
                fingerprintHex))
        {
            return "Unavailable";
        }

        return string.Join(
            " ",
            Enumerable.Range(
                    0,
                    (fingerprintHex.Length + 7) / 8)
                .Select(index =>
                {
                    int start =
                        index * 8;
                    int length =
                        Math.Min(
                            8,
                            fingerprintHex.Length -
                                start);
                    return fingerprintHex.Substring(
                        start,
                        length);
                }));
    }

    private static HistoryItemViewModel ToHistoryViewModel(
        DesktopHistoryEntry entry) =>
        new()
        {
            Direction =
                entry.Direction == DesktopTransferDirection.Send
                    ? "Sent"
                    : "Received",
            ItemName = entry.ItemName,
            FormattedSize =
                TransferItemViewModel.FormatSize(entry.SizeBytes),
            TargetPath = entry.Path,
            PeerName = entry.PeerName,
            Timestamp = entry.Timestamp.LocalDateTime
        };

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.Invoke(action);
    }

    private static void RunOnUiNonBlocking(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        _ = dispatcher.BeginInvoke(DispatcherPriority.Background, action);
    }

    private async void ExecuteBrowseReceiveFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose Glide receive folder",
            InitialDirectory =
                Directory.Exists(ReceiveDirectory)
                    ? ReceiveDirectory
                    : Environment.GetFolderPath(
                        Environment.SpecialFolder.UserProfile)
        };

        if (dialog.ShowDialog() == true)
        {
            try
            {
                await new QuarantineStagingStore(destinationRoot: dialog.FolderName)
                    .VerifyDestinationWritableAsync();
                ReceiveDirectory = dialog.FolderName;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                StatusMessage = "That folder cannot receive files. Choose a writable folder.";
            }
        }
    }

    private void PersistDesktopSettings()
    {
        if (string.IsNullOrWhiteSpace(ReceiveDirectory) ||
            ListenerPortPreference is < 1 or > 65535)
        {
            return;
        }

        try
        {
            _stateStore.SaveSettings(
                new DesktopSettings(
                    ReceiveDirectory,
                    ListenerPortPreference));
        }
        catch (Exception ex)
        {
            Debug.WriteLine(
                $"Failed to persist desktop settings: {ex.Message}");
        }
    }

    private string? ResolveHostedHotspotIpForQr()
    {
        if (!IsPcHotspotActive && !IsDirectBridgeHosting)
        {
            return null;
        }

        string? activeIp = _hotspotService.ActiveHost?.LocalIpAddress ?? _directBridgeSnapshot.ActiveLocalIp;
        if (!string.IsNullOrWhiteSpace(activeIp))
        {
            return activeIp.Trim();
        }

        return WindowsHotspotService.ResolveWindowsHotspotHostIpOrDefault();
    }

    private void RefreshReceiverInvitation() => RefreshReceiverInvitation(overrideHostRole: null);

    private void RefreshReceiverInvitation(string? overrideHostRole)
    {
        if (_listener == null || !IsListening)
        {
            return;
        }

        string presence =
            LanDiscoveryConstants.GeneratePresenceId();
        byte[] tokenBytes =
            RandomNumberGenerator.GetBytes(32);
        string token =
            Convert.ToBase64String(tokenBytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        byte[] spkiHashBytes =
            SHA256.HashData(
                _listener.ServerCertificate
                    .PublicKey
                    .ExportSubjectPublicKeyInfo());
        string spkiSha256 =
            Convert.ToHexString(
                    spkiHashBytes)
                .ToLowerInvariant();
        long expiresAt =
            DateTimeOffset.UtcNow
                .ToUnixTimeSeconds() + 120;

        bool wrapHotspotQr = IsPcHotspotActive &&
                             !string.IsNullOrWhiteSpace(PcHotspotSsid) &&
                             !string.IsNullOrWhiteSpace(PcHotspotPassphrase);
        string? exclusiveHotspotIp = wrapHotspotQr ? ResolveHostedHotspotIpForQr() : null;

        List<string> preferredLanIps = !string.IsNullOrWhiteSpace(exclusiveHotspotIp)
            ? new List<string> { exclusiveHotspotIp }
            : _pairInvitationManager
                .AssessReadiness()
                .CandidateAddresses
                .ToList();

        if (preferredLanIps.Count == 0)
        {
            preferredLanIps = Dns.GetHostAddresses(Dns.GetHostName())
                .Where(ip =>
                    ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(ip))
                .Select(ip => ip.ToString())
                .Where(ip => !ip.StartsWith("169.254.", StringComparison.Ordinal))
                .OrderBy(ip =>
                    ip.StartsWith("192.168.137.", StringComparison.Ordinal) ? 0 :
                    ip.StartsWith("192.168.", StringComparison.Ordinal) ? 1 :
                    ip.StartsWith("10.", StringComparison.Ordinal) ? 2 : 3)
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        var endpoints =
            preferredLanIps
                .Take(LanInvitation.MaxEndpoints)
                .Select(ip =>
                    new LanEndpoint(
                        ip,
                        ListeningPort))
                .ToList();
        if (endpoints.Count == 0)
        {
            endpoints.Add(
                new LanEndpoint(
                    "127.0.0.1",
                    ListeningPort));
        }

        var invitation =
            new LanInvitation(
                invitationId:
                    Guid.NewGuid()
                        .ToString("D")
                        .ToLowerInvariant(),
                presence: presence,
                name: Environment.MachineName,
                platform: "windows",
                endpoints: endpoints,
                spkiSha256: spkiSha256,
                token: token,
                expiresAt: expiresAt.ToString(),
                ttlSeconds: 120);

        LanInvitation canonicalInvitation =
            _invitationAuthority.Publish(
                invitation);
        _activeInvitation =
            canonicalInvitation;

        string encodedUri = InvitationCodec.Encode(canonicalInvitation);
        if (wrapHotspotQr)
        {
            try
            {
                string hostRole = overrideHostRole ??
                                  (_hostedSendRequest != null
                                      ? HotspotInvitationCodec.RoleSender
                                      : HotspotInvitationCodec.RoleReceiver);
                encodedUri = HotspotInvitationCodec.Encode(
                    new HotspotInvitation(
                        PcHotspotSsid,
                        PcHotspotPassphrase,
                        canonicalInvitation,
                        hostRole,
                        HotspotInvitationCodec.SecurityWpa2));
            }
            catch
            {
                // Fall back to standard LAN URI if custom SSID/passphrase exceeds hotspot codec bounds.
            }
        }

        ActiveInvitationUri = encodedUri;

        _mdnsService.StartAdvertising(
            deviceName:
                Environment.MachineName,
            port: ListeningPort,
            presenceId:
                SuperGlide.PairingCoordinator.ActiveWindowPresenceId ?? _pairing.ActiveWindowPresenceId ?? canonicalInvitation.Presence,
            pairReady: _pairing.IsReadyWindowActive || SuperGlide.PairingCoordinator.IsReadyWindowActive,
            trustedReconnectSupported: true);
    }

    private void ScheduleSelectionSnapshotPrewarm()
    {
        _prewarmCts?.Cancel();
        _prewarmCts?.Dispose();
        _prewarmCts = null;

        if (SelectedFiles.Count == 0 || _trustManager == null || TrustedDeviceCount <= 0)
        {
            return;
        }

        string[] paths = SelectedFiles
            .Select(static item => item.FilePath)
            .ToArray();
        var cts = new CancellationTokenSource();
        _prewarmCts = cts;
        _ = Task.Run(
            () => DesktopResumeSnapshotCache.Shared.PrewarmAsync(paths, cancellationToken: cts.Token),
            CancellationToken.None);
    }

    private void ExecuteOpenDownloads()
    {
        string targetFolder = !string.IsNullOrWhiteSpace(ReceiveDirectory)
            ? ReceiveDirectory
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Glide");

        try
        {
            Directory.CreateDirectory(targetFolder);
            Process.Start(new ProcessStartInfo
            {
                FileName = targetFolder,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not open folder: {ex.Message}";
        }
    }

    private void ExecuteOpenHistoryItem(object? parameter)
    {
        if (parameter is not HistoryItemViewModel entry)
        {
            return;
        }

        string target = entry.Direction == "Received" && !string.IsNullOrWhiteSpace(entry.TargetPath)
            ? Path.GetDirectoryName(entry.TargetPath) ?? ReceiveDirectory
            : ReceiveDirectory;

        try
        {
            if (!Directory.Exists(target))
            {
                StatusMessage = "That folder is no longer available.";
                return;
            }

            Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not open folder: {ex.Message}";
        }
    }

    private async Task ToggleDirectBridgeHostAsync()
    {
        if (IsDirectBridgeBusy) return;
        IsPcHotspotBusy = true;
        try
        {
            if (IsDirectBridgeHosting || IsPcHotspotActive)
            {
                await DisconnectDirectBridgeSafelyAsync();
                return;
            }

            _lastBridgeActionWasHost = true;
            PcHotspotStatusText = "Starting Hotspot Share...";
            DesktopHotspotHostInfo? info = await _directBridge.StartHostingBridgeAsync(Environment.MachineName);
            if (info == null)
            {
                IsPcHotspotActive = false;
                PcHotspotStatusText = DirectBridgeStatusText;
                OnPropertyChanged(nameof(HasConnectedOrHostedHotspot));
                return;
            }

            PcHotspotSsid = info.Ssid;
            PcHotspotPassphrase = info.Passphrase;
            IsPcHotspotActive = true;
            PcHotspotStatusText = string.IsNullOrWhiteSpace(info.LocalIpAddress)
                ? $"Hotspot Share '{info.Ssid}' active. Waiting for the other device."
                : $"Hotspot Share '{info.Ssid}' active on {info.LocalIpAddress}.";
            OnPropertyChanged(nameof(HasConnectedOrHostedHotspot));
            _mdnsService.NotifyNetworkInterfacesChanged();
            RefreshNetworkInfo();
            if (!IsListening)
            {
                await ToggleListenerAsync();
            }
            else
            {
                RefreshReceiverInvitation();
            }
            await SuperGlide.StartHostedQrAsync();
        }
        catch (Exception ex)
        {
            IsPcHotspotActive = false;
            PcHotspotStatusText = $"Could not start Hotspot Share: {ex.Message}";
            OnPropertyChanged(nameof(HasConnectedOrHostedHotspot));
            StatusMessage = PcHotspotStatusText;
        }
        finally
        {
            IsPcHotspotBusy = false;
            OnPropertyChanged(nameof(IsDirectBridgeBusy));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private async Task EnsureListenerReadyForBridgeAsync(bool probeDirectBridge)
    {
        _mdnsService.NotifyNetworkInterfacesChanged();
        RefreshNetworkInfo();
        if (!IsListening)
        {
            await ToggleListenerAsync();
        }
        else
        {
            RefreshReceiverInvitation();
        }
        if (probeDirectBridge)
        {
            _ = _directBridge.ProbeBridgedPeersAsync();
        }
        else
        {
            _ = _hotspotDiscovery.ProbeConnectedHotspotPeersAsync();
        }
    }

    private async Task JoinDirectBridgeSafelyAsync()
    {
        try
        {
            _lastBridgeActionWasHost = false;
            bool bridged = await _directBridge.FindAndAutoBridgeAsync(autoConnectSingleBridge: true);
            if (bridged)
            {
                await EnsureListenerReadyForBridgeAsync(probeDirectBridge: true);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Hotspot Share error: {ex.Message}";
        }
    }

    private async Task ConnectDirectBridgeCandidateSafelyAsync(DirectBridgeCandidate candidate)
    {
        try
        {
            bool bridged = await _directBridge.ConnectToBridgeAsync(candidate);
            if (bridged)
            {
                await EnsureListenerReadyForBridgeAsync(probeDirectBridge: true);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Hotspot Share error: {ex.Message}";
        }
    }

    private async Task DetectAlreadyConnectedHotspotSafelyAsync()
    {
        try
        {
            if (_hotspotService is not IDesktopHotspotScanner scanner) return;
            string? ssid = await scanner.GetConnectedSsidAsync();
            if (string.IsNullOrWhiteSpace(ssid)) return;
            (string? localIp, string? gatewayIp) = WindowsWlanProfileManager.ResolveAdapterIpv4AndGateway(null);
            if (string.IsNullOrWhiteSpace(localIp)) return;
            await _hotspotDiscovery.DetectAlreadyConnectedHotspotAsync(localIp, gatewayIp, ssid);
            await RefreshSuperGlideTelemetrySafelyAsync();
        }
        catch { }
    }

    private async Task RefreshSuperGlideTelemetrySafelyAsync()
    {
        try
        {
            HotspotActiveLinkTelemetry? telemetry = await _hotspotService.GetActiveLinkTelemetryAsync();
            SuperGlide.UpdateLinkTelemetry(telemetry);
        }
        catch { }
    }

    private async Task DisconnectDirectBridgeSafelyAsync()
    {
        try
        {
            // Immediate UI-thread cancellation (< 50 ms) before awaiting any OS driver teardown.
            CancellationTokenSource? bleCts = Interlocked.Exchange(ref _bleQuickConnectCts, null);
            try { bleCts?.Cancel(); } catch { }
            bleCts?.Dispose();
            _autoConnectOnBleDiscoveryPending = false;
            IsBleQuickConnecting = false;
            SelectedHotspotForJoin = null;
            HotspotJoinPassphrase = string.Empty;
            IsPcHotspotBusy = false;
            _hotspotDiscovery.CancelActiveOperation("Connection cancelled.");
            OnPropertyChanged(nameof(IsDirectBridgeCancelVisible));
            OnPropertyChanged(nameof(IsDirectBridgeIdleActionsVisible));
            OnPropertyChanged(nameof(IsHotspotJoining));
            OnPropertyChanged(nameof(IsHotspotScanning));
            CommandManager.InvalidateRequerySuggested();

            if (IsPhoneHotspotConnected)
            {
                await _hotspotDiscovery.DisconnectHotspotAsync();
                PcHotspotStatusText = _hotspotDiscovery.Snapshot.RestoredNetworkMessage ?? "Disconnected from hotspot.";
                OnPropertyChanged(nameof(IsPhoneHotspotConnected));
                OnPropertyChanged(nameof(IsOfflineHotspotActive));
                OnPropertyChanged(nameof(IsDirectBridgeIdleActionsVisible));
                OnPropertyChanged(nameof(IsDirectBridgeConnectedBarVisible));
                OnPropertyChanged(nameof(IsDirectBridgeClientConnected));
                OnPropertyChanged(nameof(HasConnectedOrHostedHotspot));
                OnPropertyChanged(nameof(HasBridgedTrustedSendShortcut));
                RebuildHotspotPeers();
                _mdnsService.NotifyNetworkInterfacesChanged();
                RefreshNetworkInfo();
                if (IsListening) RefreshReceiverInvitation();
                return;
            }
            _hotspotDiscovery.StopBackgroundHostPeerWatch();
            SuperGlide.NotifyHostedHotspotStopped();
            await _directBridge.DisconnectBridgeAsync();
            IsPcHotspotActive = false;
            ShowHostManualCredentials = false;
            PcHotspotSsid = "";
            PcHotspotPassphrase = "";
            PcHotspotStatusText = _directBridge.Snapshot.RestoredNetworkMessage ?? "Hotspot Share stopped.";
            OnPropertyChanged(nameof(HasConnectedOrHostedHotspot));
            RebuildHotspotPeers();
            _transferRuntime.UpdateAdaptiveIoOptions(DesktopTransferIoOptions.Default);
            if (_listener != null) _listener.SocketBufferBytes = DesktopTransferIoOptions.DefaultSocketBufferBytes;
            _mdnsService.NotifyNetworkInterfacesChanged();
            RefreshNetworkInfo();
            if (IsListening) RefreshReceiverInvitation();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not disconnect bridge: {ex.Message}";
        }
    }

    private async Task RehostBridgeForBandChangeAsync(HotspotBandPreference newMode)
    {
        try
        {
            DesktopHotspotHostInfo? info = await _directBridge.StartHostingBridgeAsync(Environment.MachineName, newMode);
            if (info != null)
            {
                PcHotspotSsid = info.Ssid;
                PcHotspotPassphrase = info.Passphrase;
                IsPcHotspotActive = true;
                PcHotspotStatusText = string.IsNullOrWhiteSpace(info.LocalIpAddress)
                    ? $"Hotspot Share '{info.Ssid}' ({info.ActiveBand}) active."
                    : $"Hotspot Share '{info.Ssid}' ({info.ActiveBand}) active on {info.LocalIpAddress}.";
                _mdnsService.NotifyNetworkInterfacesChanged();
                RefreshNetworkInfo();
                if (IsListening) RefreshReceiverInvitation();
                await SuperGlide.StartHostedQrAsync();
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not switch bridge band: {ex.Message}";
        }
    }

    private async Task ExecuteDirectBridgeFixSafelyAsync()
    {
        DirectBridgeFixAction? fix = _directBridgeSnapshot.Failure?.Fix;
        try
        {
            switch (fix)
            {
                case DirectBridgeFixAction.OpenWifiSettings:
                    Process.Start(new ProcessStartInfo("ms-settings:network-wifi") { UseShellExecute = true });
                    break;
                case DirectBridgeFixAction.OpenMobileHotspotSettings:
                    Process.Start(new ProcessStartInfo("ms-settings:network-mobilehotspot") { UseShellExecute = true });
                    break;
                case DirectBridgeFixAction.OpenLocationPrivacy:
                    Process.Start(new ProcessStartInfo("ms-settings:privacy-location") { UseShellExecute = true });
                    break;
                case DirectBridgeFixAction.RepairFirewall:
                    (bool ok, string msg) = await _hotspotService.RepairFirewallAsync();
                    StatusMessage = msg;
                    if (ok)
                    {
                        if (_directBridgeSnapshot.IsActive)
                        {
                            await _directBridge.ProbeBridgedPeersAsync();
                        }
                        else if (_lastBridgeActionWasHost)
                        {
                            await ToggleDirectBridgeHostAsync();
                        }
                        else
                        {
                            await JoinDirectBridgeSafelyAsync();
                        }
                    }
                    break;
                case DirectBridgeFixAction.SwitchTo24Ghz:
                    SelectedBridgeBandMode = HotspotBandPreference.TwoPointFourGhzLongRange;
                    if (!IsDirectBridgeHosting)
                    {
                        await ToggleDirectBridgeHostAsync();
                    }
                    break;
                case DirectBridgeFixAction.Retry:
                default:
                    if (_directBridgeSnapshot.IsActive && !_directBridgeSnapshot.IsHosting)
                    {
                        await _directBridge.ProbeBridgedPeersAsync();
                    }
                    else if (_lastBridgeActionWasHost)
                    {
                        await ToggleDirectBridgeHostAsync();
                    }
                    else
                    {
                        await JoinDirectBridgeSafelyAsync();
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not apply fix: {ex.Message}";
        }
    }

    private void ApplyDirectBridgeSnapshot(DirectBridgeSnapshot snapshot)
    {
        _directBridgeSnapshot = snapshot;
        OnPropertyChanged(nameof(IsDirectBridgeHosting));
        OnPropertyChanged(nameof(IsDirectBridgeBusy));
        OnPropertyChanged(nameof(IsDirectBridgeActive));
        OnPropertyChanged(nameof(IsPhoneHotspotConnected));
        OnPropertyChanged(nameof(IsOfflineHotspotActive));
        OnPropertyChanged(nameof(IsDirectBridgeIdleActionsVisible));
        OnPropertyChanged(nameof(IsDirectBridgeCancelVisible));
        OnPropertyChanged(nameof(IsDirectBridgeConnectedBarVisible));
        OnPropertyChanged(nameof(IsDirectBridgeClientConnected));
        OnPropertyChanged(nameof(DirectBridgeConnectedTitle));
        OnPropertyChanged(nameof(DirectBridgeConnectedMetaText));
        OnPropertyChanged(nameof(DirectBridgeStatusText));
        OnPropertyChanged(nameof(DirectBridgeHostButtonText));
        OnPropertyChanged(nameof(HasConnectedOrHostedHotspot));
        OnPropertyChanged(nameof(HasActiveBridgeLinkScore));
        OnPropertyChanged(nameof(BridgeActiveBandLabel));
        OnPropertyChanged(nameof(BridgeLinkScoreBadgeText));
        OnPropertyChanged(nameof(HasDirectBridgeFailure));
        OnPropertyChanged(nameof(DirectBridgeFailureTitle));
        OnPropertyChanged(nameof(DirectBridgeFailureExplanation));
        OnPropertyChanged(nameof(HasDirectBridgeFixAction));
        OnPropertyChanged(nameof(DirectBridgeFixButtonText));

        DirectBridgeSteps.Clear();
        if (snapshot.Steps != null)
        {
            foreach (BridgeStep step in snapshot.Steps)
            {
                DirectBridgeSteps.Add(new BridgeStepViewModel(step));
            }
        }
        OnPropertyChanged(nameof(HasDirectBridgeSteps));
        OnPropertyChanged(nameof(IsDirectBridgeStepsVisible));

        SuperGlide.IsActive = snapshot.IsActive || IsPhoneHotspotConnected;
        SuperGlide.UpdateLinkTelemetry(snapshot.ActiveLinkTelemetry);
        SuperGlide.UpdateFirewallStatus(
            snapshot.Failure?.Code == DirectBridgeFailureCode.FirewallBlockedLocal
                ? new BridgeFirewallStatus(false, false, false, false, true, snapshot.Failure.TechnicalDetail, snapshot.Failure.Explanation)
                : null);

        DesktopTransferIoOptions tuned = snapshot.IsActive
            ? AdaptiveLinkTransportTuner.CreateIoOptions(snapshot.ActiveLinkScore, telemetry: snapshot.ActiveLinkTelemetry)
            : DesktopTransferIoOptions.Default;
        _transferRuntime.UpdateAdaptiveIoOptions(tuned);
        if (_listener != null)
        {
            _listener.SocketBufferBytes = tuned.SocketBufferBytes;
        }

        DirectBridgeCandidates.Clear();
        foreach (DirectBridgeCandidate candidate in snapshot.Candidates)
        {
            DirectBridgeCandidates.Add(new DirectBridgeCandidateViewModel(candidate));
        }
        OnPropertyChanged(nameof(HasDirectBridgeCandidates));

        RebuildHotspotPeers();
        SuperGlide.RebuildVisibleNetworks(_hotspotDiscoverySnapshot.Networks, ShowAllWifiHotspots);
        SuperGlide.IsActive = IsDirectBridgeActive || _hotspotDiscoverySnapshot.IsConnectedToHotspot;
        UpdateTrustedDevicesReachability();
        CommandManager.InvalidateRequerySuggested();
    }

    private Task TogglePcHotspotAsync() => ToggleDirectBridgeHostAsync();

    private Task ScanHotspotsSafelyAsync(bool autoConnectSingleGlide = false) =>
        ScanHotspotsInternalAsync(autoConnectSingleGlide);

    private async Task ScanHotspotsInternalAsync(bool autoConnectSingleGlide)
    {
        try
        {
            await _hotspotDiscovery.ScanHotspotsAsync();
            RebuildVisibleHotspots();
            if (autoConnectSingleGlide &&
                !IsOfflineHotspotActive &&
                !IsDirectBridgeBusy &&
                !IsHotspotJoining &&
                !IsBleQuickConnecting &&
                SuperGlide.GlideHotspots.Count == 0)
            {
                // Allow a brief window for BLE scan responses to arrive alongside Wi-Fi results.
                long waitUntil = Environment.TickCount64 + 1_200;
                while (Environment.TickCount64 < waitUntil &&
                       _autoConnectOnBleDiscoveryPending &&
                       SuperGlide.GlideHotspots.Count == 0 &&
                       !IsOfflineHotspotActive &&
                       !IsDirectBridgeBusy &&
                       !IsHotspotJoining &&
                       !IsBleQuickConnecting)
                {
                    await Task.Delay(150);
                    RebuildVisibleHotspots();
                }
            }

            if (autoConnectSingleGlide &&
                !IsOfflineHotspotActive &&
                !IsDirectBridgeBusy &&
                !IsHotspotJoining &&
                !IsBleQuickConnecting)
            {
                if (SuperGlide.GlideHotspots.Count == 1)
                {
                    _autoConnectOnBleDiscoveryPending = false;
                    await QuickConnectGlideHotspotSafelyAsync(SuperGlide.GlideHotspots[0]);
                }
                else if (SuperGlide.GlideHotspots.Count == 0)
                {
                    _autoConnectOnBleDiscoveryPending = false;
                    SetProperty(ref _showManualHotspotFallback, true, nameof(ShowManualHotspotFallback));
                    IsHotspotDiscoveryExpanded = true;
                    StatusMessage = "No Glide hotspots found automatically. Pick a hotspot under User Hotspots & Wi-Fi on the right, or start Hotspot Share on the other device.";
                }
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Hotspot scan warning: {ex.Message}";
        }
    }

    private async Task QuickConnectGlideHotspotSafelyAsync(GlideQuickConnectTargetViewModel target)
    {
        if (target.IsConnected)
        {
            await EnsureListenerReadyForBridgeAsync(probeDirectBridge: true);
            return;
        }

        // Prefer BLE GATT invitation when available (supports OS-randomized AndroidShare_XXXX LOHS
        // and delivers single-use TLS SPKI pairing credentials without any camera/QR or password).
        bool bleHandled = false;
        if (target.BleHost is { HasGattInvitation: true, BluetoothAddress: { } btAddr })
        {
            CancellationTokenSource? prev = Interlocked.Exchange(ref _bleQuickConnectCts, new CancellationTokenSource());
            try { prev?.Cancel(); } catch { }
            prev?.Dispose();
            CancellationTokenSource cts = _bleQuickConnectCts!;

            IsBleQuickConnecting = true;
            StatusMessage = $"Auto-connecting to '{target.DisplayName}'...";
            try
            {
                string? rawUri = await _bleHotspotWatcher.FetchInvitationUriAsync(btAddr, target.BleHost.AddressType, cts.Token);
                if (cts.IsCancellationRequested)
                {
                    return;
                }
                if (!string.IsNullOrWhiteSpace(rawUri) &&
                    rawUri.StartsWith(HotspotInvitationCodec.Prefix, StringComparison.OrdinalIgnoreCase))
                {
                    HotspotInvitation invitation = HotspotInvitationCodec.Decode(rawUri, clockSkewGraceSeconds: 300);
                    bleHandled = await ExecuteJoinHotspotInvitationAsync(invitation, cts.Token);
                    if (bleHandled || cts.IsCancellationRequested || IsHotspotPassphrasePromptVisible)
                    {
                        return;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(rawUri) &&
                         rawUri.StartsWith(InvitationCodec.UriPrefixV2, StringComparison.OrdinalIgnoreCase))
                {
                    await SuperGlide.PairingCoordinator.PairWithLinkAsync(rawUri);
                    if (SuperGlide.PairingCoordinator.Snapshot.Phase == DesktopPairingPhase.Success)
                    {
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // Fall through to deterministic Wi-Fi Quick Connect or manual password fallback.
            }
            finally
            {
                if (ReferenceEquals(_bleQuickConnectCts, cts))
                {
                    _bleQuickConnectCts = null;
                    cts.Dispose();
                    IsBleQuickConnecting = false;
                }
            }
        }

        // Deterministic Wi-Fi Quick Connect for GLIDE-BR1-* PCs and DIRECT-GL-* Android phones.
        DiscoveredHotspotNetwork? wifiNet = target.WifiNetwork;
        if (wifiNet == null &&
            !string.IsNullOrWhiteSpace(target.BleHost?.BridgeSsid) &&
            GlideHotspotBridgeCodec.TryParseBridgeSsid(target.BleHost.BridgeSsid, out GlideBridgeBeaconInfo bleBeacon))
        {
            wifiNet = new DiscoveredHotspotNetwork(
                Ssid: bleBeacon.Ssid,
                Security: HotspotInvitationCodec.SecurityWpa2,
                SignalPercent: target.SignalPercent,
                Kind: bleBeacon.HostPlatform == GlideBridgeHostPlatform.Phone
                    ? DiscoveredHotspotKind.GlidePhoneBridge
                    : DiscoveredHotspotKind.GlideDirectBridge);
        }

        if (wifiNet != null && GlideHotspotBridgeCodec.TryParseBridgeSsid(wifiNet.Ssid, out GlideBridgeBeaconInfo beaconInfo))
        {
            bool bridged = await _directBridge.ConnectToBridgeAsync(new DirectBridgeCandidate(
                Network: wifiNet,
                HostDisplayName: target.DisplayName,
                SessionNonce: beaconInfo.SessionNonce));
            if (bridged)
            {
                await EnsureListenerReadyForBridgeAsync(probeDirectBridge: true);
                return;
            }
            StatusMessage = _directBridgeSnapshot.StatusMessage;
        }

        // Automatic manual-password fallback whenever auto-connect could not complete.
        DiscoveredHotspotNetwork? fallbackNet = target.WifiNetwork;
        if (fallbackNet == null && !string.IsNullOrWhiteSpace(target.BleHost?.BridgeSsid))
        {
            string bleSsid = target.BleHost.BridgeSsid;
            fallbackNet = _hotspotDiscoverySnapshot.Networks.FirstOrDefault(n =>
                string.Equals(n.Ssid, bleSsid, StringComparison.OrdinalIgnoreCase))
                ?? new DiscoveredHotspotNetwork(
                    Ssid: bleSsid,
                    Security: HotspotInvitationCodec.SecurityWpa2,
                    SignalPercent: target.SignalPercent,
                    Kind: target.HostPlatform == GlideBridgeHostPlatform.Phone
                        ? DiscoveredHotspotKind.GlidePhoneBridge
                        : DiscoveredHotspotKind.GlideDirectBridge);
        }

        if (fallbackNet != null)
        {
            PromptManualHotspotPassword(fallbackNet, target.DisplayName, isAutoConnectFallback: true);
        }
        else
        {
            SetProperty(ref _showManualHotspotFallback, true, nameof(ShowManualHotspotFallback));
            IsHotspotDiscoveryExpanded = true;
            StatusMessage = $"Auto-connect to '{target.DisplayName}' didn't complete. Choose the network under User Hotspots & Wi-Fi on the right to enter its password, or scan a QR code.";
            _ = ScanHotspotsSafelyAsync(autoConnectSingleGlide: false);
        }
    }

    private async Task JoinHotspotSafelyAsync(DiscoveredHotspotNetwork network, string passphrase)
    {
        try
        {
            bool joined = await _hotspotDiscovery.JoinAndDiscoverAsync(network, passphrase);
            if (joined)
            {
                await EnsureListenerReadyForBridgeAsync(probeDirectBridge: false);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not join hotspot: {ex.Message}";
        }
    }

    private void ApplyHotspotDiscoverySnapshot(HotspotDiscoverySnapshot snapshot)
    {
        _hotspotDiscoverySnapshot = snapshot;
        OnPropertyChanged(nameof(IsHotspotScanning));
        OnPropertyChanged(nameof(IsHotspotJoining));
        OnPropertyChanged(nameof(HotspotDiscoveryStatusText));
        OnPropertyChanged(nameof(UserHotspotsStatusText));
        OnPropertyChanged(nameof(IsPhoneHotspotConnected));
        OnPropertyChanged(nameof(IsOfflineHotspotActive));
        OnPropertyChanged(nameof(IsDirectBridgeIdleActionsVisible));
        OnPropertyChanged(nameof(IsDirectBridgeCancelVisible));
        OnPropertyChanged(nameof(IsDirectBridgeConnectedBarVisible));
        OnPropertyChanged(nameof(IsDirectBridgeClientConnected));
        OnPropertyChanged(nameof(DirectBridgeConnectedTitle));
        OnPropertyChanged(nameof(DirectBridgeConnectedMetaText));
        OnPropertyChanged(nameof(HasConnectedOrHostedHotspot));
        RebuildVisibleHotspots();
        RebuildHotspotPeers();
        _ = RefreshSuperGlideTelemetrySafelyAsync();

        if (snapshot.RequiresPasswordRetry && !string.IsNullOrWhiteSpace(snapshot.PasswordRetrySsid))
        {
            DiscoveredHotspotViewModel? match = VisibleHotspots.FirstOrDefault(h =>
                string.Equals(h.Ssid, snapshot.PasswordRetrySsid, StringComparison.Ordinal));
            if (match == null)
            {
                DiscoveredHotspotNetwork? rawMatch = _hotspotDiscoverySnapshot.Networks.FirstOrDefault(n =>
                    string.Equals(n.Ssid, snapshot.PasswordRetrySsid, StringComparison.Ordinal));
                if (rawMatch != null)
                {
                    match = new DiscoveredHotspotViewModel(rawMatch);
                }
            }
            if (match != null)
            {
                ManualPasswordPromptSubtitle = $"Saved password did not work for '{match.DisplayName}'. Enter the current hotspot password.";
                SelectedHotspotForJoin = match;
                HotspotJoinPassphrase = string.Empty;
                StatusMessage = ManualPasswordPromptSubtitle;
            }
        }
        CommandManager.InvalidateRequerySuggested();
    }

    private void RebuildVisibleHotspots()
    {
        IReadOnlyList<DiscoveredBleGlideHotspot> bleHosts = _bleHotspotWatcher.GetCurrentHosts();
        SuperGlide.RebuildHotspotCatalog(_hotspotDiscoverySnapshot.Networks, bleHosts, ShowAllWifiHotspots);

        VisibleHotspots.Clear();
        foreach (DiscoveredHotspotViewModel item in SuperGlide.VisibleNetworks)
        {
            VisibleHotspots.Add(item);
        }

        OnPropertyChanged(nameof(HasVisibleHotspots));

        if (_autoConnectOnBleDiscoveryPending)
        {
            if (Environment.TickCount64 > _autoConnectBleDeadlineTickMs)
            {
                _autoConnectOnBleDiscoveryPending = false;
            }
            else if (!IsOfflineHotspotActive &&
                     !IsDirectBridgeBusy &&
                     !IsHotspotJoining &&
                     !IsBleQuickConnecting &&
                     SuperGlide.GlideHotspots.Count == 1)
            {
                _autoConnectOnBleDiscoveryPending = false;
                _ = QuickConnectGlideHotspotSafelyAsync(SuperGlide.GlideHotspots[0]);
            }
        }
    }

    private void RebuildHotspotPeers()
    {
        HotspotPeers.Clear();
        if (!IsPcHotspotActive && !_directBridgeSnapshot.IsActive && !IsPhoneHotspotConnected)
        {
            SuperGlide.RebuildPeers(Array.Empty<DiscoveredPeer>());
            UpdateTrustedDevicesReachability();
            OnPropertyChanged(nameof(HasHotspotPeers));
            OnPropertyChanged(nameof(HasNoHotspotPeers));
            OnPropertyChanged(nameof(HasConnectedOrHostedHotspot));
            OnPropertyChanged(nameof(DirectBridgeConnectedTitle));
            OnPropertyChanged(nameof(DirectBridgeConnectedMetaText));
            OnPropertyChanged(nameof(HasBridgedTrustedSendShortcut));
            OnPropertyChanged(nameof(PrimaryBridgedTrustedPeerName));
            OnPropertyChanged(nameof(IsPrimaryBridgedTrustedPeerSelected));
            OnPropertyChanged(nameof(PrimaryBridgedTrustedPeerActionText));
            return;
        }

        var merged = new Dictionary<string, DiscoveredPeer>(StringComparer.OrdinalIgnoreCase);
        foreach (DiscoveredPeer peer in _directBridgeSnapshot.BridgedPeers)
        {
            string key = HotspotPeerDedupeKey(peer);
            merged[key] = peer;
        }
        foreach (DiscoveredPeer peer in _hotspotDiscoverySnapshot.HotspotPeers)
        {
            string key = HotspotPeerDedupeKey(peer);
            merged.TryAdd(key, peer);
        }

        foreach (DiscoveredPeer peer in merged.Values)
        {
            bool isTrusted = FindTrustedDeviceForPeer(peer) is not null;
            HotspotPeers.Add(new HotspotPeerRowViewModel(peer, isTrusted));
        }

        SuperGlide.RebuildPeers(merged.Values);
        UpdateTrustedDevicesReachability();

        OnPropertyChanged(nameof(HasHotspotPeers));
        OnPropertyChanged(nameof(HasNoHotspotPeers));
        OnPropertyChanged(nameof(HasConnectedOrHostedHotspot));
        OnPropertyChanged(nameof(DirectBridgeConnectedTitle));
        OnPropertyChanged(nameof(DirectBridgeConnectedMetaText));
        OnPropertyChanged(nameof(HasBridgedTrustedSendShortcut));
        OnPropertyChanged(nameof(PrimaryBridgedTrustedPeerName));
        OnPropertyChanged(nameof(IsPrimaryBridgedTrustedPeerSelected));
        OnPropertyChanged(nameof(PrimaryBridgedTrustedPeerActionText));
    }

    private string HotspotPeerDedupeKey(DiscoveredPeer peer)
    {
        TrustedDeviceViewModel? trusted = FindTrustedDeviceForPeer(peer);
        if (trusted is not null && !string.IsNullOrWhiteSpace(trusted.FingerprintHex))
        {
            return $"fp:{trusted.FingerprintHex}";
        }
        return $"host:{peer.Host}";
    }

    private TrustedDeviceViewModel? FindPrimaryBridgedTrustedPeer()
    {
        foreach (DiscoveredPeer peer in _directBridgeSnapshot.BridgedPeers)
        {
            TrustedDeviceViewModel? trusted = FindTrustedDeviceForPeer(peer);
            if (trusted is not null) return trusted;
        }
        foreach (HotspotPeerRowViewModel row in HotspotPeers)
        {
            TrustedDeviceViewModel? trusted = FindTrustedDeviceForPeer(row.Peer);
            if (trusted is not null) return trusted;
        }
        return null;
    }

    private TrustedDeviceViewModel? FindTrustedDeviceForPeer(DiscoveredPeer peer)
    {
        string peerFriendly = FriendlyPeerNameFormatter.FormatDisplayName(peer.DeviceName);

        // 1. Exact raw or normalized friendly display name match.
        List<TrustedDeviceViewModel> nameMatches = TrustedDevices
            .Where(device =>
                string.Equals(device.DisplayName, peer.DeviceName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(FriendlyPeerNameFormatter.FormatDisplayName(device.DisplayName), peerFriendly, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (nameMatches.Count == 1) return nameMatches[0];

        // 2. Last known IP match on the active subnet (handles renamed devices).
        List<TrustedDeviceViewModel> hostMatches = TrustedDevices
            .Where(device =>
                !string.IsNullOrWhiteSpace(device.LastKnownHost) &&
                string.Equals(device.LastKnownHost.Trim(), peer.Host.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (hostMatches.Count == 1) return hostMatches[0];

        // 3. Single paired device affinity on an active Hotspot Share peer list when trusted reconnect is advertised.
        if (peer.SupportsTrustedReconnect && TrustedDevices.Count == 1 && IsOfflineHotspotActive)
        {
            return TrustedDevices[0];
        }

        return null;
    }

    private void UpdateTrustedDevicesReachability()
    {
        foreach (TrustedDeviceViewModel trusted in TrustedDevices)
        {
            bool onSuperGlide = HotspotPeers.Any(row =>
            {
                TrustedDeviceViewModel? matched = FindTrustedDeviceForPeer(row.Peer);
                return matched != null && string.Equals(matched.FingerprintHex, trusted.FingerprintHex, StringComparison.OrdinalIgnoreCase);
            });
            if (onSuperGlide)
            {
                trusted.UpdateReachability(true, "Online · Hotspot Share");
                continue;
            }

            bool onLan = DiscoveredPeers.Any(row =>
            {
                TrustedDeviceViewModel? matched = FindTrustedDeviceForPeer(row.Peer);
                return matched != null && string.Equals(matched.FingerprintHex, trusted.FingerprintHex, StringComparison.OrdinalIgnoreCase);
            });
            trusted.UpdateReachability(onLan, onLan ? "Online · Wi-Fi / Ethernet" : null);
        }
    }

    private async Task SendToSuperGlidePeerDirectlyAsync(DiscoveredPeer peer)
    {
        TrustedDeviceViewModel? trusted = FindTrustedDeviceForPeer(peer);
        if (trusted == null)
        {
            StatusMessage = $"Pair with {FriendlyPeerNameFormatter.FormatDisplayName(peer.DeviceName)} first using the 6-digit code.";
            return;
        }
        await SendToTrustedDeviceDirectlyAsync(trusted);
    }

    private async Task SendToTrustedDeviceDirectlyAsync(TrustedDeviceViewModel device)
    {
        if (IsTransferActive) return;
        SelectSendMethod(SendMethodChoice.Trusted);
        _pairedInvitation = null;
        _selectedPeer = null;
        _selectedTrustedDevice = device;
        NotifySendState();
        OnPropertyChanged(nameof(SelectedTrustedDeviceName));

        if (SelectedFiles.Count == 0)
        {
            ExecuteAddFiles();
            if (SelectedFiles.Count == 0)
            {
                CurrentTab = "Send";
                StatusMessage = $"Add files to send to {device.DisplayName}.";
                return;
            }
        }

        CurrentTab = "Send";
        await ExecuteSendFilesSafelyAsync();
    }

    private void RefreshSuperGlideFirewallStatus()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.CompareExchange(ref _firewallRefreshInFlight, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                BridgeFirewallStatus fw = await _hotspotService.CheckFirewallReadinessAsync();
                if (Volatile.Read(ref _disposed) != 0) return;
                RunOnUi(() => SuperGlide.UpdateFirewallStatus(fw));
            }
            catch { }
            finally
            {
                Volatile.Write(ref _firewallRefreshInFlight, 0);
            }
        });
    }

    private void PromptManualHotspotPassword(DiscoveredHotspotNetwork network, string displayName, bool isAutoConnectFallback)
    {
        ManualPasswordPromptSubtitle = isAutoConnectFallback
            ? $"Auto-connect to '{displayName}' didn't finish. Enter the Wi-Fi password shown on the other device to connect manually."
            : "Enter the hotspot password to connect.";
        SelectedHotspotForJoin = new DiscoveredHotspotViewModel(network);
        HotspotJoinPassphrase = string.Empty;
        SetProperty(ref _showManualHotspotFallback, true, nameof(ShowManualHotspotFallback));
        IsHotspotDiscoveryExpanded = true;
        StatusMessage = ManualPasswordPromptSubtitle;
    }

    private async Task<bool> ExecuteJoinHotspotInvitationAsync(HotspotInvitation hotspot, CancellationToken cancellationToken = default)
    {
        IsPairModalVisible = false;
        PairInputUri = "";
        StatusMessage = $"Auto-connecting to hotspot {hotspot.Ssid}...";
        PreviousNetworkSnapshot? previousNet = null;
        try
        {
            previousNet = await _hotspotService.CapturePreviousNetworkAsync(cancellationToken);
        }
        catch { }
        DesktopHotspotJoinResult joinResult = await _hotspotService.JoinHotspotAsync(
            hotspot.Ssid, hotspot.Passphrase, hotspot.Security, cancellationToken);
        if (cancellationToken.IsCancellationRequested)
        {
            StatusMessage = "Connection cancelled.";
            return false;
        }
        if (!joinResult.Succeeded)
        {
            DiscoveredHotspotNetwork fallbackNet = _hotspotDiscoverySnapshot.Networks.FirstOrDefault(n =>
                string.Equals(n.Ssid, hotspot.Ssid, StringComparison.OrdinalIgnoreCase))
                ?? new DiscoveredHotspotNetwork(
                    Ssid: hotspot.Ssid,
                    Security: hotspot.Security,
                    SignalPercent: 80,
                    Kind: DesktopHotspotDiscoveryClassifier.ClassifySsid(hotspot.Ssid));
            string hostLabel = hotspot.PairOnlyPairing?.Name ?? hotspot.Pairing.Name;
            PromptManualHotspotPassword(fallbackNet, hostLabel, isAutoConnectFallback: true);
            return false;
        }

        _mdnsService.NotifyNetworkInterfacesChanged();
        RefreshNetworkInfo();
        string peerName = hotspot.PairOnlyPairing?.Name ?? hotspot.Pairing.Name;
        string? preferredGw = joinResult.GatewayIpAddress;
        StatusMessage = hotspot.IsPairOnly
            ? $"Joined {hotspot.Ssid}. Approving pairing with {peerName}..."
            : $"Joined {hotspot.Ssid}. Handshaking with {peerName}...";
        _ = RefreshSuperGlideTelemetrySafelyAsync();

        if (hotspot.IsPairOnly && hotspot.PairOnlyPairing is not null)
        {
            CurrentTab = "Hotspot Share";
            // Run TLS + Profile 2 handshake immediately without stalling on UDP subnet probe first.
            await SuperGlide.PairingCoordinator.PairWithInvitationAsync(
                hotspot.PairOnlyPairing,
                preferredGatewayAddress: preferredGw,
                cancellationToken: cancellationToken);
            await _hotspotDiscovery.AdoptJoinedHotspotAsync(
                hotspot.Ssid,
                localIp: joinResult.LocalIpAddress,
                gatewayIp: preferredGw,
                statusMessage: StatusMessage,
                cancellationToken: cancellationToken,
                previousNetwork: previousNet);
            DesktopPairingSnapshot pairResult = SuperGlide.PairingCoordinator.Snapshot;
            if (pairResult.Phase == DesktopPairingPhase.Success)
            {
                RefreshTrustedDevices();
                await EnsureListenerReadyForBridgeAsync(probeDirectBridge: false);
                for (int attempt = 0; attempt < 5 && HotspotPeers.Count == 0 && !cancellationToken.IsCancellationRequested; attempt++)
                {
                    await _hotspotDiscovery.ProbeConnectedHotspotPeersAsync(joinResult.LocalIpAddress, cancellationToken);
                    if (HotspotPeers.Count > 0) break;
                    await Task.Delay(600, cancellationToken);
                }
                await RefreshSuperGlideTelemetrySafelyAsync();
                StatusMessage = $"Connected & paired with {pairResult.PeerName} on {hotspot.Ssid}.";
            }
            else if (pairResult.Phase == DesktopPairingPhase.Failed)
            {
                SetProperty(ref _showManualHotspotFallback, true, nameof(ShowManualHotspotFallback));
                StatusMessage = pairResult.Message;
            }
            return true;
        }

        await _hotspotDiscovery.AdoptJoinedHotspotAsync(
            hotspot.Ssid,
            localIp: joinResult.LocalIpAddress,
            gatewayIp: preferredGw,
            statusMessage: StatusMessage,
            cancellationToken: cancellationToken,
            previousNetwork: previousNet);
        _pairedInvitation = hotspot.Pairing;
        if (string.Equals(hotspot.HostRole, HotspotInvitationCodec.RoleSender, StringComparison.Ordinal))
        {
            await ExecuteReceiveFromInvitationSafelyAsync(hotspot.Pairing, preferredGatewayAddress: preferredGw);
        }
        else
        {
            CurrentTab = "Send";
            SelectSendMethod(SendMethodChoice.Nearby);
            NotifySendState();
            StatusMessage = SelectedFiles.Count > 0
                ? $"Connected to {peerName} — click Send to transfer files."
                : $"Connected to {peerName} — add files to send.";
        }
        return true;
    }

    public Task RecoverOrphanedHotspotStateAsync(CancellationToken cancellationToken = default) =>
        _hotspotService.RecoverOrphanedHotspotStateAsync(cancellationToken);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _activeTransferCts?.Cancel();
        _activeTransferCts?.Dispose();
        _invitationRotationCts?.Cancel();
        _invitationRotationCts?.Dispose();
        _prewarmCts?.Cancel();
        _prewarmCts?.Dispose();
        CancellationTokenSource? bleCts = Interlocked.Exchange(ref _bleQuickConnectCts, null);
        try { bleCts?.Cancel(); } catch { }
        bleCts?.Dispose();
        _bleHotspotWatcher.Dispose();
        HotspotJoinPassphrase = string.Empty;
        SuperGlide.Dispose();
        _directBridge.Dispose();
        _hotspotDiscovery.Dispose();
        _pairing.Dispose();
        _mdnsService.Dispose();
        _listener?.Dispose();
        _hotspotService.Dispose();
    }

}
