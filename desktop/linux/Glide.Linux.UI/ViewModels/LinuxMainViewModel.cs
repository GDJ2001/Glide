using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using Avalonia;
using Avalonia.Threading;
using Avalonia.Media.Imaging;
using Glide.Core.Discovery;
using Glide.Core.Models;
using Glide.Core.Pairing;
using Glide.Core.Security;
using Glide.Core.Storage;
using Glide.Desktop;
using Glide.Desktop.Diagnostics;
using Glide.Desktop.Network;
using Glide.Desktop.Pairing;
using Glide.Desktop.Services;
using Glide.Linux.UI.Services;
using Glide.Transport.Discovery;
using Glide.Transport.Sockets;

namespace Glide.Linux.UI.ViewModels;

public enum LinuxPage
{
    Send,
    Receive,
    SuperGlide,
    Pair,
    Activity,
    Settings
}

public sealed class LinuxSavedDeviceRow(DesktopTrustedPeer peer)
{
    public DesktopTrustedPeer Peer { get; } = peer;
    public string DisplayName => Peer.DisplayName;
    public string LastSeenText => "Last verified " +
        DateTimeOffset.FromUnixTimeMilliseconds(Peer.LastSeenAtUnixMs).ToLocalTime().ToString("g");
    public string IdentityLabel => $"Identity {Peer.FingerprintHex[..Math.Min(8, Peer.FingerprintHex.Length)]}";
    public string ConnectAutomationName => $"Connect to {DisplayName}, identity {Peer.FingerprintHex[..Math.Min(8, Peer.FingerprintHex.Length)]}";
    public string RemoveAutomationName => $"Remove {DisplayName}, identity {Peer.FingerprintHex[..Math.Min(8, Peer.FingerprintHex.Length)]}";
}

public enum SendMethod
{
    QuickShareQr,
    // Retained for settings compatibility; no longer exposed on Send.
    NearbyDevice,
    SavedDevice
}

public enum ActivityFilter
{
    All,
    Sent,
    Received
}

public enum AppThemePreference
{
    System,
    Light,
    Dark
}

public sealed partial class LinuxMainViewModel : ViewModelBase, IDesktopTransferInteraction, IDisposable
{
    private int _disposeState;
    private LinuxPage _activePage = LinuxPage.Send;
    private SendMethod _selectedSendMethod = SendMethod.QuickShareQr;
    private AppThemePreference _currentThemePreference = AppThemePreference.System;

    private string _deviceName = Environment.MachineName;
    private string _downloadDirectory = LinuxEnvironment.ResolveDownloadsDirectory();
    private int _listeningPort = LanDiscoveryConstants.DefaultPort;
    private bool _isListening = false;
    private string _statusMessage = "Turn on receiving to accept files.";

    // Active transfer properties
    private bool _isTransferActive = false;
    private string _transferTitle = "";
    private double _transferProgressFraction = 0;
    private string _transferRateText = "";
    private string _remainingTimeText = "";
    private string _elapsedTimeText = "";
    private string _transferredBytesText = "";
    private string _currentTransferFile = "";
    private CancellationTokenSource? _activeTransferCts;
    private readonly DesktopTransferRateCalculator _rateCalculator = new();
    private Guid _rateCalculatorRunId;
    private DesktopTransferProgress? _coalescedProgress;
    private TransferEvent.ProgressUpdated? _coalescedProgressEvent;

    // SAS Modal
    private bool _isSasModalVisible = false;
    private string _sasPeerName = "";
    private string _sasCode = "";
    private readonly LinuxConsentDecision _sasDecision = new(OnUiAsync);

    // Incoming Offer Modal
    private bool _isOfferModalVisible = false;
    private string _offerPeerName = "";
    private string _offerSummaryText = "";
    private readonly LinuxConsentDecision _offerDecision = new(OnUiAsync);

    // Sender-hosted QR still requires the local user to approve the recipient.
    private bool _isRecipientModalVisible;
    private string _recipientPeerName = "";
    private readonly LinuxConsentDecision _recipientDecision = new(OnUiAsync);

    // Invitation pairing
    private string _invitationInput = "";
    private string _currentInvitationUri = "";
    private Bitmap? _pairingQrImage;
    private bool _isReceiveQrExpanded;
    private DesktopSendRequest? _hostedSendRequest;

    // Services
    private readonly BoundedTransferDiagnosticSink _diagnosticSink;
    private readonly DesktopTransferRuntime _runtime;
    public DesktopTransferPresentation Transfer { get; } = new();
    private readonly MdnsDiscoveryService _mdnsDiscovery = new();
    private readonly DesktopListenerSupervisor _listenerSupervisor = new();
    private DesktopListenerOwnership? _listenerOwner;
    private readonly DesktopInvitationManager _invitationManager;
    private readonly DesktopPairingCoordinator _pairing;
    private readonly DesktopPairingCoordinator _superGlidePairing;
    private LinuxHotspotPeerRowViewModel? _activeSuperGlideInlineRow;
    private WifiLinkAssessment? _superGlideWifiAssessment;
    private readonly IDesktopHotspotService _hotspotService = new LinuxHotspotService();
    private readonly DesktopHotspotDiscoveryService _hotspotDiscovery;
    private readonly DesktopDirectBridgeService _directBridge;
    private HotspotDiscoverySnapshot _hotspotDiscoverySnapshot = HotspotDiscoverySnapshot.Initial;
    private DirectBridgeSnapshot _directBridgeSnapshot = DirectBridgeSnapshot.Initial;
    private bool _showAllWifiHotspots;
    private bool _isHotspotDiscoveryExpanded;
    private bool _showManualHotspotFallback;
    private bool _showHostManualCredentials;
    private LinuxDiscoveredHotspotViewModel? _selectedHotspotForJoin;
    private string _hotspotJoinPassphrase = "";
    private bool _isPcHotspotActive;
    private bool _isPcHotspotBusy;
    private string _pcHotspotSsid = "";
    private string _pcHotspotPassphrase = "";
    private string _pcHotspotStatusText = "Start an offline Wi-Fi hotspot so phones or another laptop can connect without a router or Ethernet.";
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly DesktopStateStore _stateStore;
    private readonly DesktopPersistentTrustManager? _trustManager;

    private DesktopInvitationReadiness _networkReadiness;
    private string _connectionDetailsText = "";
    private long _appliedDiscoveryRevision = -1;
    private LanDiscoveryDiagnostics _discoveryDiagnostics = new(LanDiscoveryDiagnosticStatus.Healthy, Array.Empty<string>());
    private string _lastExportedDiagnosticPath = "";

    public ObservableCollection<LinuxTransferItemViewModel> StagedItems { get; } = [];
    public ObservableCollection<LinuxDiscoveredPeerViewModel> DiscoveredPeers { get; } = [];
    public LinuxActivityHistoryViewModel History { get; } = new();
    public ObservableCollection<LinuxHistoryItemViewModel> HistoryItems => History.Items;
    public ObservableCollection<DesktopTrustedPeer> TrustedPeers { get; } = [];
    public ObservableCollection<LinuxSavedDeviceRow> SavedDeviceRows { get; } = [];
    public ObservableCollection<LinuxDiscoveredHotspotViewModel> GlideHotspots { get; } = [];
    public ObservableCollection<LinuxDiscoveredHotspotViewModel> VisibleHotspots { get; } = [];
    public ObservableCollection<LinuxHotspotPeerRowViewModel> HotspotPeers { get; } = [];
    public ObservableCollection<LinuxDirectBridgeCandidateViewModel> DirectBridgeCandidates { get; } = [];
    public ObservableCollection<LinuxBridgeStepViewModel> DirectBridgeSteps { get; } = [];
    private bool _lastBridgeActionWasHost;

    private LinuxDiscoveredPeerViewModel? _selectedPeer;
    private DesktopTrustedPeer? _selectedTrustedPeer;
    private string _pairPin = "";
    private string _pairAddress = "";
    private string _pairLink = "";
    private Bitmap? _pairQrImage;
    private bool _isPairQrVisible;
    private string _renderedPairQrUri = "";

    public DesktopPairingSnapshot Pairing => _pairing.Snapshot;
    public bool IsPairIdle => Pairing.Phase == DesktopPairingPhase.Idle;
    public bool IsPairEmpty => Pairing.Phase == DesktopPairingPhase.Empty;
    public bool IsPairReady => Pairing.Phase == DesktopPairingPhase.TargetReady;
    public bool IsPairApproval => Pairing.Phase == DesktopPairingPhase.TargetApproval;
    public bool IsPairPinEntry => Pairing.Phase == DesktopPairingPhase.InitiatorPinEntry;
    public bool IsPairManualEntry => Pairing.Phase == DesktopPairingPhase.ManualEntry;
    public bool IsPairLinkEntry => Pairing.Phase == DesktopPairingPhase.UseLink;
    public bool IsPairDiscovery => Pairing.Phase is DesktopPairingPhase.Scanning or DesktopPairingPhase.PeersFound or DesktopPairingPhase.Empty;
    public bool IsPairVerifying => Pairing.Phase == DesktopPairingPhase.Verifying;
    public bool IsPairSuccess => Pairing.Phase == DesktopPairingPhase.Success;
    public bool IsPairFailed => Pairing.Phase == DesktopPairingPhase.Failed;
    public bool IsPairResult => Pairing.Phase is DesktopPairingPhase.Success or DesktopPairingPhase.Failed or DesktopPairingPhase.Verifying;
    public bool IsPairQrVisible { get => _isPairQrVisible; set => SetProperty(ref _isPairQrVisible, value); }
    public bool IsPairQrUnavailable => IsPairReady && PairQrImage is null;
    public string PairPin { get => _pairPin; set => SetProperty(ref _pairPin, value); }
    public string PairAddress { get => _pairAddress; set => SetProperty(ref _pairAddress, value); }
    public string PairLink { get => _pairLink; set => SetProperty(ref _pairLink, value); }
    public Bitmap? PairQrImage { get => _pairQrImage; private set => SetProperty(ref _pairQrImage, value); }

    public LanDiscoveryDiagnostics DiscoveryDiagnostics
    {
        get => _discoveryDiagnostics;
        private set
        {
            if (SetProperty(ref _discoveryDiagnostics, value))
            {
                OnPropertyChanged(nameof(HasDiscoveryDiagnostic));
                OnPropertyChanged(nameof(DiscoveryDiagnosticSummary));
                OnPropertyChanged(nameof(DiscoveryTechnicalDetails));
                OnPropertyChanged(nameof(HasDiscoveryTechnicalDetails));
            }
        }
    }

    public bool HasDiscoveryDiagnostic => !_discoveryDiagnostics.IsHealthy;
    public string DiscoveryDiagnosticSummary => _discoveryDiagnostics.Status switch
    {
        LanDiscoveryDiagnosticStatus.NoEligibleInterfaces =>
            "No eligible local network interface is active. Connect to Wi-Fi or Ethernet, or use Pair by address.",
        LanDiscoveryDiagnosticStatus.MulticastBlocked =>
            "Local multicast discovery is unavailable on this network. You can still pair by address or link.",
        LanDiscoveryDiagnosticStatus.Degraded =>
            "Local network discovery is running in degraded mode. Some interfaces could not join multicast.",
        _ => ""
    };
    public string DiscoveryTechnicalDetails =>
        BoundedTransferDiagnosticSink.SanitizeDiagnosticText(_discoveryDiagnostics.ErrorMessage ?? "");
    public bool HasDiscoveryTechnicalDetails => !string.IsNullOrWhiteSpace(DiscoveryTechnicalDetails);
    public bool CanStartReceivingRecovery => Transfer.CanStartReceiving && !IsListening;
    public string LastExportedDiagnosticPath
    {
        get => _lastExportedDiagnosticPath;
        private set => SetProperty(ref _lastExportedDiagnosticPath, value);
    }

    public DesktopTrustedPeer? SelectedTrustedPeer
    {
        get => _selectedTrustedPeer;
        set
        {
            if (SetProperty(ref _selectedTrustedPeer, value))
            {
                OnPropertyChanged(nameof(IsPrimaryBridgedTrustedPeerSelected));
                OnPropertyChanged(nameof(PrimaryBridgedTrustedPeerActionText));
                SendFilesCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public LinuxDiscoveredPeerViewModel? SelectedPeer
    {
        get => _selectedPeer;
        set
        {
            if (SetProperty(ref _selectedPeer, value) && value?.IsPairReady == true && IsPairDiscovery)
                _pairing.SelectPeer(value.Peer);
        }
    }

    public LinuxPage ActivePage
    {
        get => _activePage;
        set
        {
            if (SetProperty(ref _activePage, value))
            {
                OnPropertyChanged(nameof(CurrentTab));
                OnPropertyChanged(nameof(IsSendActive));
                OnPropertyChanged(nameof(IsReceiveActive));
                OnPropertyChanged(nameof(IsSuperGlideActive));
                OnPropertyChanged(nameof(IsPairActive));
                OnPropertyChanged(nameof(IsActivityActive));
                OnPropertyChanged(nameof(IsTransferBannerVisible));
                OnPropertyChanged(nameof(IsSettingsActive));
                if (value != LinuxPage.Pair) _pairing.OnPageLeft();
                if (value is LinuxPage.Activity or LinuxPage.Send) _ = RefreshResumeEntriesAsync();
                if (value is LinuxPage.SuperGlide or LinuxPage.Pair or LinuxPage.Send && !IsOfflineHotspotActive && !IsDirectBridgeBusy)
                    _ = DetectAlreadyConnectedHotspotSafelyAsync();
            }
        }
    }

    public string CurrentTab
    {
        get => _activePage.ToString();
        set
        {
            if (Enum.TryParse<LinuxPage>(value, true, out var page))
            {
                ActivePage = page;
            }
        }
    }

    public bool IsSendActive => _activePage == LinuxPage.Send;
    public bool IsReceiveActive => _activePage == LinuxPage.Receive;
    public bool IsSuperGlideActive => _activePage == LinuxPage.SuperGlide;
    public bool IsPairActive => _activePage == LinuxPage.Pair;
    public bool IsActivityActive => _activePage == LinuxPage.Activity;
    public bool IsTransferBannerVisible => Transfer.IsActiveOrPaused && !IsActivityActive;
    public bool IsSettingsActive => _activePage == LinuxPage.Settings;

    public SendMethod SelectedSendMethod
    {
        get => _selectedSendMethod;
        set
        {
            if (SetProperty(ref _selectedSendMethod, value))
            {
                OnPropertyChanged(nameof(IsQuickShareMethodSelected));
                OnPropertyChanged(nameof(IsNearbyMethodSelected));
                OnPropertyChanged(nameof(IsSavedMethodSelected));
                OnPropertyChanged(nameof(IsPrimaryBridgedTrustedPeerSelected));
                OnPropertyChanged(nameof(PrimaryBridgedTrustedPeerActionText));
                SendFilesCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsQuickShareMethodSelected => _selectedSendMethod == SendMethod.QuickShareQr;
    public bool IsNearbyMethodSelected => _selectedSendMethod == SendMethod.NearbyDevice;
    public bool IsSavedMethodSelected => _selectedSendMethod == SendMethod.SavedDevice;

    public bool HasStagedItems => StagedItems.Count > 0;
    public bool HasNoStagedItems => StagedItems.Count == 0;

    public string DeviceName
    {
        get => _deviceName;
        set => SetProperty(ref _deviceName, value);
    }

    public string DownloadDirectory
    {
        get => _downloadDirectory;
        set
        {
            if (SetProperty(ref _downloadDirectory, value) && !string.IsNullOrWhiteSpace(value))
                _stateStore.SaveSettings(new DesktopSettings(value, ListeningPort));
        }
    }

    public int ListeningPort
    {
        get => _listeningPort;
        set
        {
            if (SetProperty(ref _listeningPort, value) && value is > 0 and <= 65535)
                _stateStore.SaveSettings(new DesktopSettings(DownloadDirectory, value));
        }
    }

    public int BoundListeningPort => _listenerSupervisor.BoundPort;

    public bool IsListening
    {
        get => _isListening;
        set
        {
            if (SetProperty(ref _isListening, value))
            {
                OnPropertyChanged(nameof(ReceivingButtonText));
                OnPropertyChanged(nameof(ReceivingStatusText));
                OnPropertyChanged(nameof(ReceivingStatusDetail));
                OnPropertyChanged(nameof(ReceivingStatusActive));
                OnPropertyChanged(nameof(CanStartReceivingRecovery));
            }
        }
    }

    public string ReceivingButtonText => IsListening ? "Turn off receiving" : "Turn on receiving";
    public string ReceivingStatusText => IsListening ? "Ready to receive" : "Receiving is off";
    public string ReceivingStatusDetail => IsListening
        ? $"Listening on port {BoundListeningPort} as {DeviceName}"
        : "Turn on receiving to accept incoming transfers";
    public bool ReceivingStatusActive => IsListening;

    public AppThemePreference CurrentThemePreference
    {
        get => _currentThemePreference;
        set
        {
            if (SetProperty(ref _currentThemePreference, value))
            {
                ApplyTheme(value);
            }
        }
    }

    private static void ApplyTheme(AppThemePreference preference)
    {
        if (Application.Current == null) return;
        Application.Current.RequestedThemeVariant = preference switch
        {
            AppThemePreference.Light => Avalonia.Styling.ThemeVariant.Light,
            AppThemePreference.Dark => Avalonia.Styling.ThemeVariant.Dark,
            _ => Avalonia.Styling.ThemeVariant.Default
        };
    }

    public ActivityFilter SelectedActivityFilter
    {
        get => History.SelectedFilter;
        set => History.SelectedFilter = value;
    }

    public string ActivitySearchQuery
    {
        get => History.SearchQuery;
        set => History.SearchQuery = value;
    }

    public IEnumerable<LinuxHistoryItemViewModel> FilteredHistoryItems => History.FilteredItems;

    public string AppVersionText => typeof(LinuxMainViewModel).Assembly.GetName().Version?.ToString(3) ?? "1.1.0";

    public bool IsAnyModalVisible => IsSasModalVisible || IsOfferModalVisible || IsRecipientModalVisible || IsQuickShareActive || IsReceiveQrExpanded;

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public bool IsTransferActive
    {
        get => _isTransferActive;
        set
        {
            if (SetProperty(ref _isTransferActive, value))
            {
                SendFilesCommand.RaiseCanExecuteChanged();
                StartQuickShareCommand.RaiseCanExecuteChanged();
                ReceiveFromInvitationCommand.RaiseCanExecuteChanged();
                ConnectSavedDeviceCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public string TransferTitle
    {
        get => _transferTitle;
        set => SetProperty(ref _transferTitle, value);
    }

    public double TransferProgressFraction
    {
        get => _transferProgressFraction;
        set
        {
            if (SetProperty(ref _transferProgressFraction, value))
            {
                OnPropertyChanged(nameof(TransferProgressPercent));
            }
        }
    }

    public int TransferProgressPercent => (int)(_transferProgressFraction * 100);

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

    public string CurrentTransferFile
    {
        get => _currentTransferFile;
        set => SetProperty(ref _currentTransferFile, value);
    }

    public bool IsSasModalVisible
    {
        get => _isSasModalVisible;
        set
        {
            if (SetProperty(ref _isSasModalVisible, value))
                OnPropertyChanged(nameof(IsAnyModalVisible));
        }
    }

    public string SasPeerName
    {
        get => _sasPeerName;
        set => SetProperty(ref _sasPeerName, value);
    }

    public string SasCode
    {
        get => _sasCode;
        set => SetProperty(ref _sasCode, value);
    }

    public bool IsOfferModalVisible
    {
        get => _isOfferModalVisible;
        set
        {
            if (SetProperty(ref _isOfferModalVisible, value))
            {
                if (value) IsReceiveQrExpanded = false;
                OnPropertyChanged(nameof(IsAnyModalVisible));
            }
        }
    }

    public string OfferPeerName
    {
        get => _offerPeerName;
        set => SetProperty(ref _offerPeerName, value);
    }

    public string OfferSummaryText
    {
        get => _offerSummaryText;
        set => SetProperty(ref _offerSummaryText, value);
    }

    public bool IsRecipientModalVisible
    {
        get => _isRecipientModalVisible;
        set
        {
            if (SetProperty(ref _isRecipientModalVisible, value))
                OnPropertyChanged(nameof(IsAnyModalVisible));
        }
    }

    public string RecipientPeerName
    {
        get => _recipientPeerName;
        set => SetProperty(ref _recipientPeerName, value);
    }

    public string InvitationInput
    {
        get => _invitationInput;
        set
        {
            if (SetProperty(ref _invitationInput, value))
            {
                SendFilesCommand.RaiseCanExecuteChanged();
                ReceiveFromInvitationCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string CurrentInvitationUri
    {
        get => _currentInvitationUri;
        set
        {
            if (SetProperty(ref _currentInvitationUri, value))
            {
                PairingQrImage?.Dispose();
                PairingQrImage = string.IsNullOrWhiteSpace(value)
                    ? null : LinuxQrImageHelper.Create(value);
                OnPropertyChanged(nameof(HasActiveInvitation));
                if (!HasActiveInvitation) IsReceiveQrExpanded = false;
            }
        }
    }

    public bool HasActiveInvitation => !string.IsNullOrWhiteSpace(CurrentInvitationUri);

    public bool IsReceiveQrExpanded
    {
        get => _isReceiveQrExpanded;
        set
        {
            if (SetProperty(ref _isReceiveQrExpanded, value))
                OnPropertyChanged(nameof(IsAnyModalVisible));
        }
    }

    public Bitmap? PairingQrImage
    {
        get => _pairingQrImage;
        private set => SetProperty(ref _pairingQrImage, value);
    }

    public bool IsQuickShareActive => _hostedSendRequest != null;

    public DesktopInvitationReadiness NetworkReadiness
    {
        get => _networkReadiness;
        private set
        {
            if (SetProperty(ref _networkReadiness, value))
            {
                OnPropertyChanged(nameof(IsNetworkReady));
                OnPropertyChanged(nameof(IsVirtualMachineNatOnly));
                OnPropertyChanged(nameof(NetworkGuidanceMessage));
                StartQuickShareCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsNetworkReady => _networkReadiness?.IsReady ?? false;
    public bool IsVirtualMachineNatOnly => _networkReadiness?.Status == DesktopInvitationReadinessStatus.VirtualMachineNatOnly;

    public string NetworkGuidanceMessage =>
        _networkReadiness?.Status switch
        {
            DesktopInvitationReadinessStatus.VirtualMachineNatOnly =>
                DesktopInvitationManager.VirtualMachineNatGuidance,
            DesktopInvitationReadinessStatus.NoUsableIpv4 =>
                "No local network connection is available. Connect this computer to Wi-Fi or Ethernet to share files.",
            _ => ""
        };

    public string ConnectionDetailsText
    {
        get => _connectionDetailsText;
        private set => SetProperty(ref _connectionDetailsText, value);
    }

    public int StagedCount => StagedItems.Count;
    public long TotalStagedBytes => StagedItems.Sum(item => item.Size);
    public string FormattedTotalStagedBytes => FormatBytes(TotalStagedBytes);

    // Commands
    public RelayCommand SwitchTabCommand { get; }
    public RelayCommand RemoveStagedItemCommand { get; }
    public RelayCommand ClearStagedItemsCommand { get; }
    public AsyncRelayCommand SendFilesCommand { get; }
    public AsyncRelayCommand ReceiveFromInvitationCommand { get; }
    public AsyncRelayCommand ToggleListenerCommand { get; }
    public RelayCommand ToggleStopResumeTransferCommand { get; }
    public RelayCommand CancelTransferCommand { get; }
    public AsyncRelayCommand RetryTransferCommand { get; }
    public RelayCommand OpenTransferFolderCommand { get; }
    public AsyncRelayCommand ConnectSavedDeviceCommand { get; }
    public RelayCommand AcceptSasCommand { get; }
    public RelayCommand DeclineSasCommand { get; }
    public RelayCommand AcceptOfferCommand { get; }
    public RelayCommand DeclineOfferCommand { get; }
    public RelayCommand AcceptRecipientCommand { get; }
    public RelayCommand DeclineRecipientCommand { get; }
    public RelayCommand RefreshInvitationCommand { get; }
    public RelayCommand OpenReceiveQrCommand { get; }
    public RelayCommand CloseReceiveQrCommand { get; }
    public AsyncRelayCommand StartQuickShareCommand { get; }
    public RelayCommand CancelQuickShareCommand { get; }
    public RelayCommand OpenDownloadsDirectoryCommand { get; }
    public RelayCommand ClearHistoryCommand { get; }
    public RelayCommand RevokeTrustedPeerCommand { get; }
    public RelayCommand DismissActiveModalCommand { get; }
    public RelayCommand SelectSendMethodCommand { get; }
    public RelayCommand SelectActivityFilterCommand { get; }
    public RelayCommand SetThemeCommand { get; }
    public RelayCommand FindPairDevicesCommand { get; }
    public AsyncRelayCommand ReadyToPairCommand { get; }
    public RelayCommand CancelPairCommand { get; }
    public RelayCommand ChoosePairPeerCommand { get; }
    public AsyncRelayCommand SubmitPairPinCommand { get; }
    public RelayCommand ShowPairAddressCommand { get; }
    public AsyncRelayCommand SubmitPairAddressCommand { get; }
    public RelayCommand ShowPairLinkCommand { get; }
    public AsyncRelayCommand SubmitPairLinkCommand { get; }
    public RelayCommand PairRecoveryCommand { get; }
    public RelayCommand ApprovePairCommand { get; }
    public RelayCommand DeclinePairCommand { get; }
    public AsyncRelayCommand StartReceivingRecoveryCommand { get; }
    public RelayCommand OpenPairByAddressRecoveryCommand { get; }
    public RelayCommand OpenSettingsRecoveryCommand { get; }
    public AsyncRelayCommand ExportDiagnosticsCommand { get; }
    public AsyncRelayCommand TogglePcHotspotCommand { get; }
    public AsyncRelayCommand ScanHotspotsCommand { get; }
    public RelayCommand OpenHotspotDiscoveryCommand { get; }
    public AsyncRelayCommand SelectHotspotToJoinCommand { get; }
    public AsyncRelayCommand ConfirmJoinHotspotCommand { get; }
    public RelayCommand CancelJoinHotspotCommand { get; }
    public AsyncRelayCommand RefreshHotspotPeersCommand { get; }
    public RelayCommand ConnectHotspotPeerCommand { get; }
    public AsyncRelayCommand ToggleDirectBridgeHostCommand { get; }
    public AsyncRelayCommand JoinDirectBridgeCommand { get; }
    public AsyncRelayCommand ConnectDirectBridgeCandidateCommand { get; }
    public AsyncRelayCommand DisconnectDirectBridgeCommand { get; }
    public RelayCommand CancelSuperGlidePairCommand { get; }
    public RelayCommand ApproveSuperGlidePairCommand { get; }
    public RelayCommand DeclineSuperGlidePairCommand { get; }
    public bool IsSuperGlideOwnCodeVisible => _superGlidePairing.Snapshot.Phase == DesktopPairingPhase.TargetReady;
    public bool IsSuperGlideApprovalVisible => _superGlidePairing.Snapshot.Phase == DesktopPairingPhase.TargetApproval;
    public string SuperGlideOwnCode => _superGlidePairing.Snapshot.Code;
    public string SuperGlideOwnCodeExpiry => _superGlidePairing.Snapshot.ExpiryText;
    public string SuperGlideApprovalPeerName => _superGlidePairing.Snapshot.PeerName;
    public bool HasSuperGlideSuitability => _superGlideWifiAssessment is not null;
    public string SuperGlideWifiSummaryText =>
        _directBridgeSnapshot.ActiveLinkTelemetry is { } tel && _superGlideWifiAssessment is not null
            ? _superGlideWifiAssessment.FormatCompactSummary(tel.Band, Math.Max(tel.RxRateMbps, tel.TxRateMbps))
            : "Connect via Hotspot Share to inspect active Wi-Fi tier & link rate.";
    public string SuperGlideSuitabilityBadge => _superGlideWifiAssessment?.SuitabilityBadge ?? string.Empty;
    public string SuperGlideSuitabilityGuidance => _superGlideWifiAssessment?.SuitabilityGuidance ?? string.Empty;
    public RelayCommand StartBridgePairReadyCommand { get; }
    public RelayCommand ToggleManualHotspotFallbackCommand { get; }
    public AsyncRelayCommand ExecuteDirectBridgeFixCommand { get; }
    public RelayCommand OpenDirectBridgeCommand { get; }
    public RelayCommand SelectBridgedTrustedPeerCommand { get; }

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

    private BridgeBandOption _selectedBridgeBandOption;
    public ObservableCollection<BridgeBandOption> BridgeBandOptions { get; } =
    [
        new(HotspotBandPreference.SmartAuto5GhzPriority, "Smart Auto (5 GHz Priority)"),
        new(HotspotBandPreference.FiveGhzHighSpeed, "5 GHz High-Speed"),
        new(HotspotBandPreference.TwoPointFourGhzLongRange, "2.4 GHz Long-Range")
    ];

    public BridgeBandOption SelectedBridgeBandOption
    {
        get => _selectedBridgeBandOption;
        set
        {
            if (value != null && SetProperty(ref _selectedBridgeBandOption, value))
            {
                _directBridge.BandPreference = value.Preference;
                OnPropertyChanged(nameof(SelectedBridgeBandMode));
                if (IsDirectBridgeHosting && !IsTransferActive && !IsDirectBridgeBusy)
                {
                    _ = RehostBridgeForBandChangeAsync(value.Preference);
                }
            }
        }
    }

    public HotspotBandPreference SelectedBridgeBandMode
    {
        get => _selectedBridgeBandOption.Preference;
        set
        {
            BridgeBandOption? match = BridgeBandOptions.FirstOrDefault(o => o.Preference == value);
            if (match != null) SelectedBridgeBandOption = match;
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
    public bool IsDirectBridgeActive => _directBridgeSnapshot.IsActive;
    public bool IsPhoneHotspotConnected => !IsDirectBridgeActive && _hotspotDiscoverySnapshot.IsConnectedToHotspot;
    public bool IsOfflineHotspotActive => IsDirectBridgeActive || IsPhoneHotspotConnected;
    public bool IsDirectBridgeIdleActionsVisible => !IsOfflineHotspotActive && !IsDirectBridgeBusy && !IsHotspotJoining;
    public bool IsDirectBridgeCancelVisible => (IsDirectBridgeBusy || IsHotspotJoining || IsHotspotScanning) && !IsOfflineHotspotActive;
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
                return "PC Hotspot active";
            }
            if (!IsDirectBridgeHosting &&
                _directBridgeSnapshot.Phase != DirectBridgePhase.StartingHost &&
                !string.IsNullOrWhiteSpace(_directBridgeSnapshot.ActiveHostDisplayName))
            {
                return $"Connected to {_directBridgeSnapshot.ActiveHostDisplayName}";
            }
            return "Offline hotspot active";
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
        SelectedTrustedPeer?.FingerprintHex == p.FingerprintHex &&
        SelectedSendMethod == SendMethod.SavedDevice;
    public string PrimaryBridgedTrustedPeerActionText => IsPrimaryBridgedTrustedPeerSelected ? "Selected" : "Select";
    public bool HasDirectBridgeFailure => _directBridgeSnapshot.Failure is not null;
    public string DirectBridgeFailureTitle => _directBridgeSnapshot.Failure?.Title ?? string.Empty;
    public string DirectBridgeFailureExplanation => _directBridgeSnapshot.Failure?.Explanation ?? string.Empty;
    public bool HasDirectBridgeFixAction => _directBridgeSnapshot.Failure?.Fix is not null;
    public string DirectBridgeFixButtonText => _directBridgeSnapshot.Failure?.Fix switch
    {
        DirectBridgeFixAction.OpenWifiSettings => "Open Wi-Fi Settings",
        DirectBridgeFixAction.RepairFirewall => "Repair firewall",
        DirectBridgeFixAction.SwitchTo24Ghz => "Switch to 2.4 GHz",
        DirectBridgeFixAction.Retry => "Retry",
        _ => "Retry"
    };
    public string ExportDirectBridgeDiagnostics() => _directBridge.ExportDiagnostics();
    public string DirectBridgeStatusText =>
        _directBridgeSnapshot.Phase == DirectBridgePhase.Idle
            ? "Connect phones and laptops directly over Wi-Fi without a router or Ethernet cable."
            : _directBridgeSnapshot.StatusMessage;
    public string DirectBridgeHostButtonText => IsDirectBridgeHosting ? "Stop PC Hotspot" : "Start PC Hotspot";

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

    public LinuxDiscoveredHotspotViewModel? SelectedHotspotForJoin
    {
        get => _selectedHotspotForJoin;
        private set
        {
            if (SetProperty(ref _selectedHotspotForJoin, value))
            {
                OnPropertyChanged(nameof(IsHotspotPassphrasePromptVisible));
                ConfirmJoinHotspotCommand?.RaiseCanExecuteChanged();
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
                ConfirmJoinHotspotCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsHotspotPassphrasePromptVisible => SelectedHotspotForJoin is not null;
    public bool HasGlideHotspots => GlideHotspots.Count > 0;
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

    public string BuildPcHotspotClipboardPayload()
    {
        var inv = _invitationManager.ActiveInvitation;
        if (!string.IsNullOrWhiteSpace(PcHotspotSsid) &&
            !string.IsNullOrWhiteSpace(PcHotspotPassphrase) &&
            inv != null)
        {
            return HotspotInvitationCodec.Encode(new HotspotInvitation(
                PcHotspotSsid,
                PcHotspotPassphrase,
                inv,
                _hostedSendRequest != null ? HotspotInvitationCodec.RoleSender : HotspotInvitationCodec.RoleReceiver));
        }
        return $"SSID: {PcHotspotSsid}\nPassword: {PcHotspotPassphrase}";
    }

    public LinuxMainViewModel(
        DesktopStateStore? store = null,
        IDesktopNetworkSnapshotProvider? networkSnapshotProvider = null,
        bool autoStartReceiving = false)
    {
        _stateStore = store ?? new DesktopStateStore(Path.Combine(LinuxEnvironment.DataHome, "desktop-state.json"));
        _diagnosticSink = new BoundedTransferDiagnosticSink(
            Path.Combine(LinuxEnvironment.DataHome, "logs", "glide-diagnostics.jsonl"));
        _runtime = new DesktopTransferRuntime(new DesktopTransferEngine(diagnostics: _diagnosticSink));
        _invitationManager = new DesktopInvitationManager(networkSnapshotProvider)
        {
            HostedHotspotAddressProvider = () => _hotspotService.ActiveHost?.LocalIpAddress ?? _directBridgeSnapshot.ActiveLocalIp,
            PreferHostedHotspotOnly = true,
            PreserveOnNetworkChangePredicate = () => IsPcHotspotActive || _directBridgeSnapshot.IsActive || _hotspotDiscoverySnapshot.IsConnectedToHotspot
        };
        _networkReadiness = _invitationManager.AssessReadiness();
        try
        {
            _invitationManager.SnapshotProvider.NetworkAddressChanged += OnNetworkAddressChanged;
        }
        catch
        {
            // Ignore if platform does not support network change events
        }

        DismissActiveModalCommand = new RelayCommand(() =>
        {
            if (IsSasModalVisible) ResolveSas(false);
            else if (IsOfferModalVisible) ResolveOffer(false);
            else if (IsRecipientModalVisible) ResolveRecipient(false);
            else if (IsReceiveQrExpanded) IsReceiveQrExpanded = false;
            else if (IsQuickShareActive)
            {
                _hostedSendRequest = null;
                OnPropertyChanged(nameof(IsQuickShareActive));
                OnPropertyChanged(nameof(IsAnyModalVisible));
                if (IsListening) RefreshInvitation();
            }
        });

        SelectSendMethodCommand = new RelayCommand(p =>
        {
            if (p is SendMethod method) SelectedSendMethod = method;
            else if (p is string s && Enum.TryParse<SendMethod>(s, true, out var parsed))
                SelectedSendMethod = parsed;
        });

        SelectActivityFilterCommand = new RelayCommand(p =>
        {
            if (p is ActivityFilter filter) SelectedActivityFilter = filter;
            else if (p is string s && Enum.TryParse<ActivityFilter>(s, true, out var parsed))
                SelectedActivityFilter = parsed;
        });

        SetThemeCommand = new RelayCommand(p =>
        {
            if (p is AppThemePreference theme) CurrentThemePreference = theme;
            else if (p is string s && Enum.TryParse<AppThemePreference>(s, true, out var parsed))
                CurrentThemePreference = parsed;
        });

        if (OperatingSystem.IsLinux())
        {
            _trustManager = new DesktopPersistentTrustManager(
                new DesktopPersistentIdentityStore(), new DesktopTrustStore());
            _trustManager.Initialize();
            RefreshTrustedPeers();
        }
        _pairing = new DesktopPairingCoordinator(
            _trustManager, _invitationManager, _mdnsDiscovery, () => DeviceName,
            EnsurePairListenerAsync, ReleasePairListener,
            () => IsTransferActive || _runtime.IsBusy || Transfer.IsPaused);
        _pairing.Changed += snapshot => OnUi(() =>
        {
            if (snapshot.Phase is DesktopPairingPhase.Idle or DesktopPairingPhase.Success or DesktopPairingPhase.Failed)
                PairPin = "";
            if (!string.Equals(_renderedPairQrUri, snapshot.QrUri, StringComparison.Ordinal))
            {
                _renderedPairQrUri = snapshot.QrUri;
                PairQrImage?.Dispose();
                PairQrImage = string.IsNullOrWhiteSpace(snapshot.QrUri) ? null : LinuxQrImageHelper.Create(snapshot.QrUri);
            }
            IsPairQrVisible = snapshot.Phase == DesktopPairingPhase.TargetReady && PairQrImage is not null;
            OnPropertyChanged(nameof(Pairing));
            OnPropertyChanged(nameof(IsPairIdle));
            OnPropertyChanged(nameof(IsPairEmpty));
            OnPropertyChanged(nameof(IsPairReady));
            OnPropertyChanged(nameof(IsPairQrUnavailable));
            OnPropertyChanged(nameof(IsPairApproval));
            OnPropertyChanged(nameof(IsPairPinEntry));
            OnPropertyChanged(nameof(IsPairManualEntry));
            OnPropertyChanged(nameof(IsPairLinkEntry));
            OnPropertyChanged(nameof(IsPairDiscovery));
            OnPropertyChanged(nameof(IsPairVerifying));
            OnPropertyChanged(nameof(IsPairSuccess));
            OnPropertyChanged(nameof(IsPairFailed));
            OnPropertyChanged(nameof(IsPairResult));
        });
        _pairing.PeerPaired += peer => OnUi(() =>
        {
            RefreshTrustedPeers();
            StatusMessage = $"Paired with {peer.DisplayName}.";
        });
        _superGlidePairing = new DesktopPairingCoordinator(
            _trustManager, _invitationManager, _mdnsDiscovery, () => DeviceName,
            EnsurePairListenerAsync, ReleasePairListener,
            () => IsTransferActive || _runtime.IsBusy || Transfer.IsPaused);
        _superGlidePairing.Changed += sgSnap => OnUi(() =>
        {
            if (_activeSuperGlideInlineRow != null)
            {
                if (sgSnap.Phase == DesktopPairingPhase.Success)
                {
                    _activeSuperGlideInlineRow.MarkPaired();
                    _activeSuperGlideInlineRow = null;
                    StatusMessage = sgSnap.Message;
                }
                else if (sgSnap.Phase is DesktopPairingPhase.Failed or DesktopPairingPhase.InitiatorPinEntry &&
                         !string.IsNullOrWhiteSpace(sgSnap.Message))
                {
                    _activeSuperGlideInlineRow.IsPairingInProgress = false;
                    _activeSuperGlideInlineRow.InlineStatusText = sgSnap.Message;
                    _activeSuperGlideInlineRow = null;
                    StatusMessage = sgSnap.Message;
                }
            }
            OnPropertyChanged(nameof(IsSuperGlideOwnCodeVisible));
            OnPropertyChanged(nameof(IsSuperGlideApprovalVisible));
            OnPropertyChanged(nameof(SuperGlideOwnCode));
            OnPropertyChanged(nameof(SuperGlideOwnCodeExpiry));
            OnPropertyChanged(nameof(SuperGlideApprovalPeerName));
        });
        _superGlidePairing.PeerPaired += peer => OnUi(() =>
        {
            RefreshTrustedPeers();
            StatusMessage = $"Paired with {peer.DisplayName}.";
        });
        _hotspotDiscovery = new DesktopHotspotDiscoveryService(
            _hotspotService,
            (IDesktopHotspotScanner)_hotspotService,
            (localIp, timeout, ct) => _mdnsDiscovery.RefreshSubnetPeersAsync(localIp, timeout, ct),
            () => _mdnsDiscovery.Snapshot.Peers,
            probeUnicastPeerAsync: (localIp, targetIp, timeout, interval, ct) =>
                _mdnsDiscovery.ProbeUnicastPeerAsync(localIp, targetIp, timeout, interval, ct),
            isRadioQuietRequired: () => IsTransferActive || _runtime.IsBusy || Transfer.IsPaused || _pairing.IsBusy || _superGlidePairing.IsBusy || _superGlidePairing.IsReadyWindowActive);
        _hotspotDiscovery.SnapshotChanged += snapshot => OnUi(() => ApplyHotspotDiscoverySnapshot(snapshot));
        _selectedBridgeBandOption = BridgeBandOptions[0];
        _directBridge = new DesktopDirectBridgeService(
            _hotspotService,
            (IDesktopHotspotScanner)_hotspotService,
            (localIp, timeout, ct) => _mdnsDiscovery.RefreshSubnetPeersAsync(localIp, timeout, ct),
            () => _mdnsDiscovery.Snapshot.Peers,
            isTransferBusy: () => IsTransferActive || _runtime.IsBusy || Transfer.IsPaused,
            probeUnicastPeerAsync: (localIp, targetIp, timeout, interval, ct) =>
                _mdnsDiscovery.ProbeUnicastPeerAsync(localIp, targetIp, timeout, interval, ct),
            onBridgeSessionTagChanged: tag => _mdnsDiscovery.SetBridgeSessionTag(tag),
            isNeighborReachable: LanSubnetPresenceBeacon.IsNeighborInArpTable,
            isRadioQuietRequired: () => IsTransferActive || _runtime.IsBusy || Transfer.IsPaused || _pairing.IsBusy || _superGlidePairing.IsBusy || _superGlidePairing.IsReadyWindowActive);
        _directBridge.SnapshotChanged += snapshot => OnUi(() => ApplyDirectBridgeSnapshot(snapshot));
        DesktopPersistentState persisted = _stateStore.Load();
        _downloadDirectory = persisted.Settings.ReceiveDirectory;
        _listeningPort = persisted.Settings.ListenerPort;
        foreach (DesktopHistoryEntry entry in persisted.History)
            HistoryItems.Add(ToHistoryItem(entry));

        SwitchTabCommand = new RelayCommand(p =>
        {
            if (p is string tab) CurrentTab = tab;
        });
        ResumeInterruptedTransferCommand = new AsyncRelayCommand(value => UseResumeEntryAsync(value, discard: false));
        DiscardInterruptedTransferCommand = new AsyncRelayCommand(value => UseResumeEntryAsync(value, discard: true));
        FindPairDevicesCommand = new RelayCommand(() => _pairing.BeginFindDevices());
        ReadyToPairCommand = new AsyncRelayCommand(() => _pairing.StartReadyAsync(_lifetimeCts.Token));
        CancelPairCommand = new RelayCommand(() => _pairing.Cancel());
        ChoosePairPeerCommand = new RelayCommand(p =>
        {
            if (p is LinuxDiscoveredPeerViewModel peer && peer.IsPairReady)
                _pairing.SelectPeer(peer.Peer);
        });
        SubmitPairPinCommand = new AsyncRelayCommand(() => _pairing.PairWithSelectedPeerAsync(PairPin));
        ShowPairAddressCommand = new RelayCommand(() => _pairing.ShowManualEntry());
        SubmitPairAddressCommand = new AsyncRelayCommand(() => _pairing.PairWithAddressAsync(PairAddress, PairPin));
        ShowPairLinkCommand = new RelayCommand(() => _pairing.ShowLinkEntry());
        SubmitPairLinkCommand = new AsyncRelayCommand(() => _pairing.PairWithLinkAsync(PairLink));
        PairRecoveryCommand = new RelayCommand(() =>
        {
            if (string.Equals(Pairing.RecoveryAction, "Get a new code", StringComparison.Ordinal))
                _ = _pairing.StartReadyAsync(_lifetimeCts.Token);
            else
                _pairing.BeginFindDevices();
        });
        ApprovePairCommand = new RelayCommand(() => _pairing.Approve());
        DeclinePairCommand = new RelayCommand(() => _pairing.DeclineApproval());
        StartReceivingRecoveryCommand = new AsyncRelayCommand(StartReceivingOnLaunchAsync);
        OpenPairByAddressRecoveryCommand = new RelayCommand(() =>
        {
            ActivePage = LinuxPage.Pair;
            _pairing.ShowManualEntry();
        });
        OpenSettingsRecoveryCommand = new RelayCommand(() => ActivePage = LinuxPage.Settings);
        ExportDiagnosticsCommand = new AsyncRelayCommand(ExecuteExportDiagnosticsAsync);
        TogglePcHotspotCommand = new AsyncRelayCommand(ExecuteToggleDirectBridgeHostAsync, () => !IsDirectBridgeBusy);
        ToggleDirectBridgeHostCommand = new AsyncRelayCommand(ExecuteToggleDirectBridgeHostAsync, () => !IsDirectBridgeBusy);
        JoinDirectBridgeCommand = new AsyncRelayCommand(ExecuteJoinDirectBridgeSafelyAsync, () => !IsDirectBridgeBusy && !IsDirectBridgeHosting);
        ConnectDirectBridgeCandidateCommand = new AsyncRelayCommand(async param =>
        {
            if (param is LinuxDirectBridgeCandidateViewModel row && !IsDirectBridgeBusy)
            {
                await ConnectDirectBridgeCandidateSafelyAsync(row.Candidate);
            }
        });
        DisconnectDirectBridgeCommand = new AsyncRelayCommand(DisconnectDirectBridgeSafelyAsync);
        StartBridgePairReadyCommand = new RelayCommand(() =>
        {
            ActivePage = LinuxPage.SuperGlide;
            _ = _superGlidePairing.StartReadyAsync(_lifetimeCts.Token);
        });
        CancelSuperGlidePairCommand = new RelayCommand(() =>
        {
            _activeSuperGlideInlineRow = null;
            _superGlidePairing.Cancel();
        });
        ApproveSuperGlidePairCommand = new RelayCommand(() => _superGlidePairing.Approve());
        DeclineSuperGlidePairCommand = new RelayCommand(() => _superGlidePairing.DeclineApproval());
        ToggleManualHotspotFallbackCommand = new RelayCommand(() => ShowManualHotspotFallback = !ShowManualHotspotFallback);
        ExecuteDirectBridgeFixCommand = new AsyncRelayCommand(ExecuteDirectBridgeFixSafelyAsync);
        ScanHotspotsCommand = new AsyncRelayCommand(async () =>
        {
            ShowManualHotspotFallback = true;
            IsHotspotDiscoveryExpanded = true;
            await ScanHotspotsSafelyAsync();
        }, () => !IsHotspotScanning && !IsHotspotJoining);
        OpenDirectBridgeCommand = new RelayCommand(() => ActivePage = LinuxPage.SuperGlide);
        SelectBridgedTrustedPeerCommand = new RelayCommand(() =>
        {
            DesktopTrustedPeer? trusted = FindPrimaryBridgedTrustedPeer();
            if (trusted is null) return;
            SelectedSendMethod = SendMethod.SavedDevice;
            SelectedTrustedPeer = trusted;
            StatusMessage = StagedItems.Count > 0
                ? $"{trusted.DisplayName} selected on Hotspot Share ({StagedItems.Count} file(s) ready). Click Send."
                : $"{trusted.DisplayName} selected on Hotspot Share. Add files to send.";
        });
        OpenHotspotDiscoveryCommand = new RelayCommand(() => ActivePage = LinuxPage.SuperGlide);
        SelectHotspotToJoinCommand = new AsyncRelayCommand(async param =>
        {
            if (param is not LinuxDiscoveredHotspotViewModel row || IsHotspotScanning || IsHotspotJoining) return;
            if (row.IsConnected)
            {
                HotspotJoinPassphrase = string.Empty;
                SelectedHotspotForJoin = null;
                await JoinHotspotSafelyAsync(row.Network, string.Empty);
                return;
            }

            if (row.RequiresPassphrase)
            {
                SelectedHotspotForJoin = row;
                HotspotJoinPassphrase = string.Empty;
                return;
            }

            HotspotJoinPassphrase = string.Empty;
            SelectedHotspotForJoin = null;
            await JoinHotspotSafelyAsync(row.Network, string.Empty);
        });
        ConfirmJoinHotspotCommand = new AsyncRelayCommand(async () =>
        {
            LinuxDiscoveredHotspotViewModel? target = SelectedHotspotForJoin;
            if (target is null) return;
            string passphrase = HotspotJoinPassphrase;
            HotspotJoinPassphrase = string.Empty;
            SelectedHotspotForJoin = null;
            await JoinHotspotSafelyAsync(target.Network, passphrase);
        }, () => SelectedHotspotForJoin is not null && !IsHotspotScanning && !IsHotspotJoining && !string.IsNullOrWhiteSpace(HotspotJoinPassphrase));
        CancelJoinHotspotCommand = new RelayCommand(() =>
        {
            HotspotJoinPassphrase = string.Empty;
            SelectedHotspotForJoin = null;
        });
        RefreshHotspotPeersCommand = new AsyncRelayCommand(async () =>
        {
            if (_directBridgeSnapshot.IsActive)
            {
                await _directBridge.ProbeBridgedPeersAsync(_lifetimeCts.Token);
            }
            await _hotspotDiscovery.ProbeConnectedHotspotPeersAsync(cancellationToken: _lifetimeCts.Token);
        });
        ConnectHotspotPeerCommand = new RelayCommand(param =>
        {
            if (param is not LinuxHotspotPeerRowViewModel row) return;
            if (!row.IsTrustedPeer)
            {
                _ = PairSuperGlidePeerInlineAsync(row);
                return;
            }
            SendToSuperGlidePeerDirectly(row.Peer);
        });

        RemoveStagedItemCommand = new RelayCommand(p =>
        {
            if (p is LinuxTransferItemViewModel item)
            {
                RemoveStagedItem(item);
            }
        });

        ClearStagedItemsCommand = new RelayCommand(() =>
        {
            StagedItems.Clear();
            NotifyStagingChanged();
        });

        SendFilesCommand = new AsyncRelayCommand(ExecuteSendAsync,
            () => StagedItems.Count > 0 && !IsTransferActive &&
                (SelectedSendMethod == SendMethod.SavedDevice ? SelectedTrustedPeer != null : !string.IsNullOrWhiteSpace(InvitationInput)));
        ReceiveFromInvitationCommand = new AsyncRelayCommand(ExecuteReceiveFromInvitationAsync, () => !string.IsNullOrWhiteSpace(InvitationInput) && !IsTransferActive);
        ToggleListenerCommand = new AsyncRelayCommand(ExecuteToggleListenerAsync);
        ToggleStopResumeTransferCommand = new RelayCommand(() =>
        {
            if (Transfer.IsPaused && !string.IsNullOrWhiteSpace(Transfer.PausedSessionId))
            {
                _ = ResumeBatchBySessionIdAsync(Transfer.PausedSessionId);
                return;
            }
            if (Transfer.CanStop)
            {
                _runtime.StopActiveTransferForResume();
            }
        });
        CancelTransferCommand = new RelayCommand(ExecuteCancelTransfer);
        RetryTransferCommand = new AsyncRelayCommand(async () =>
        {
            if (StagedItems.Count == 0) return;
            if (SelectedSendMethod == SendMethod.SavedDevice && SelectedTrustedPeer != null)
                await ExecuteSendAsync();
            else
                await ExecuteStartQuickShareAsync();
        });
        ConnectSavedDeviceCommand = new AsyncRelayCommand(async value =>
        {
            if (value is not LinuxSavedDeviceRow row || StagedItems.Count == 0 || IsTransferActive) return;
            SelectedSendMethod = SendMethod.SavedDevice;
            SelectedTrustedPeer = row.Peer;
            await ExecuteSendAsync();
        }, value => value is LinuxSavedDeviceRow && StagedItems.Count > 0 && !IsTransferActive);
        OpenTransferFolderCommand = new RelayCommand(() =>
        {
            if (string.IsNullOrWhiteSpace(Transfer.ReceivedFolder)) return;
            try
            {
                Process.Start(new ProcessStartInfo("xdg-open")
                {
                    ArgumentList = { Transfer.ReceivedFolder }, UseShellExecute = true
                });
            }
            catch (Exception error) { StatusMessage = $"Could not open folder: {error.Message}"; }
        });

        AcceptSasCommand = new RelayCommand(() => ResolveSas(true));
        DeclineSasCommand = new RelayCommand(() => ResolveSas(false));
        AcceptOfferCommand = new RelayCommand(() => ResolveOffer(true));
        DeclineOfferCommand = new RelayCommand(() => ResolveOffer(false));
        AcceptRecipientCommand = new RelayCommand(() => ResolveRecipient(true));
        DeclineRecipientCommand = new RelayCommand(() => ResolveRecipient(false));
        RefreshInvitationCommand = new RelayCommand(RefreshInvitation);
        OpenReceiveQrCommand = new RelayCommand(() =>
        {
            if (IsListening && HasActiveInvitation)
                IsReceiveQrExpanded = true;
        });
        CloseReceiveQrCommand = new RelayCommand(() => IsReceiveQrExpanded = false);
        StartQuickShareCommand = new AsyncRelayCommand(ExecuteStartQuickShareAsync,
            () => StagedItems.Count > 0 && !IsTransferActive && IsNetworkReady);
        CancelQuickShareCommand = new RelayCommand(() =>
        {
            _hostedSendRequest = null;
            OnPropertyChanged(nameof(IsQuickShareActive));
            OnPropertyChanged(nameof(IsAnyModalVisible));
            if (IsListening) RefreshInvitation();
        });

        OpenDownloadsDirectoryCommand = new RelayCommand(() =>
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "xdg-open",
                    ArgumentList = { DownloadDirectory },
                    UseShellExecute = true
                });
            }
            catch { }
        });

        ClearHistoryCommand = new RelayCommand(() =>
        {
            _stateStore.ClearHistory();
            HistoryItems.Clear();
        });
        RevokeTrustedPeerCommand = new RelayCommand(parameter =>
        {
            DesktopTrustedPeer? peer = parameter as DesktopTrustedPeer ?? SelectedTrustedPeer;
            if (peer == null || _trustManager == null) return;
            string fingerprint = peer.FingerprintHex;
            if (_trustManager.RevokePeer(fingerprint))
            {
                _ = RemoveResumeAuthorityAsync(fingerprint);
                if (SelectedTrustedPeer?.FingerprintHex == fingerprint)
                    SelectedTrustedPeer = null;
                RefreshTrustedPeers();
                StatusMessage = "Saved device removed. A new authenticated pairing is required.";
            }
        });

        _runtime.SnapshotChanged += (_, snapshot) => OnUi(() =>
        {
            bool trustedSend = snapshot.Direction == DesktopTransferDirection.Send &&
                SelectedSendMethod == SendMethod.SavedDevice;
            if (Transfer.ApplySnapshot(snapshot, navigateOnPreparation: trustedSend))
                ActivePage = LinuxPage.Activity;
            RemoveResumeEntryImmediate(Transfer.ActiveOrPausedSessionId);
            OnPropertyChanged(nameof(IsTransferBannerVisible));
            OnPropertyChanged(nameof(CanStartReceivingRecovery));
            if (snapshot.Phase == DesktopTransferPhase.Paused) EnsureTrustedResumeListener();
            if (snapshot.ResumableSessionId != null ||
                snapshot.Phase is DesktopTransferPhase.Preparing or DesktopTransferPhase.Transferring
                    or DesktopTransferPhase.Paused or DesktopTransferPhase.Completed
                    or DesktopTransferPhase.Cancelled or DesktopTransferPhase.Failed)
                _ = RefreshResumeEntriesAsync();
        });
        _ = RefreshResumeEntriesAsync();
        _runtime.EventOccurred += OnRuntimeEventOccurred;
        _listenerSupervisor.ListenerError += _ => OnUi(() =>
            StatusMessage = "An incoming connection ended unexpectedly. Refresh the link and try again.");
        StartMdnsDiscovery();
        if (autoStartReceiving)
        {
            _ = StartReceivingOnLaunchAsync();
        }
    }

    public void StagePaths(IEnumerable<string> paths) => _ = StagePathsAsync(paths);

    public async Task StagePathsAsync(IEnumerable<string> paths)
    {
        string[] selectedPaths = paths.Take(DesktopBatchPreparer.MaxItems + 1).ToArray();
        if (selectedPaths.Length > DesktopBatchPreparer.MaxItems)
        {
            StatusMessage = $"Choose at most {DesktopBatchPreparer.MaxItems} files or folders at once.";
            return;
        }

        List<LinuxTransferItemViewModel> items;
        int skipped;
        try
        {
            (items, skipped) = await Task.Run(() =>
            {
                var ready = new List<LinuxTransferItemViewModel>();
                int omitted = 0;
                foreach (string path in selectedPaths)
                {
                    _lifetimeCts.Token.ThrowIfCancellationRequested();
                    try
                    {
                        if (File.Exists(path))
                        {
                            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                                throw new IOException("Symbolic-link files cannot be shared.");
                            var file = new FileInfo(path);
                            if (file.Length > Glide.Core.Codec.ProtocolCatalog.MaxItemBytes)
                                throw new IOException("The file exceeds the item limit.");
                            ready.Add(new LinuxTransferItemViewModel(path, file.Name, file.Length, false));
                        }
                        else if (Directory.Exists(path))
                        {
                            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                                throw new IOException("Symbolic-link folders cannot be shared.");
                            var directory = new DirectoryInfo(path);
                            long size = 0;
                            int count = 0;
                            var options = new EnumerationOptions
                            {
                                RecurseSubdirectories = true,
                                IgnoreInaccessible = false,
                                AttributesToSkip = FileAttributes.ReparsePoint
                            };
                            foreach (FileInfo child in directory.EnumerateFiles("*", options))
                            {
                                _lifetimeCts.Token.ThrowIfCancellationRequested();
                                if (++count > DesktopBatchPreparer.MaxItems)
                                    throw new IOException("The folder exceeds the batch item limit.");
                                if (child.Length > Glide.Core.Codec.ProtocolCatalog.MaxItemBytes)
                                    throw new IOException("A file in the folder exceeds the item limit.");
                                size = checked(size + child.Length);
                                if (size > Glide.Core.Codec.ProtocolCatalog.MaxBatchBytes)
                                    throw new IOException("The folder exceeds the batch size limit.");
                            }
                            ready.Add(new LinuxTransferItemViewModel(path, directory.Name, size, true));
                        }
                        else omitted++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
                    {
                        omitted++;
                    }
                }
                return (ready, omitted);
            }, _lifetimeCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await OnUiAsync(() =>
        {
            foreach (var item in items)
            {
                item.RemoveCommand = new RelayCommand(_ => RemoveStagedItem(item));
                StagedItems.Add(item);
            }
            NotifyStagingChanged();
            if (skipped > 0)
                StatusMessage = $"{skipped} selection(s) skipped because they were unavailable, unreadable, or too large.";
        });
    }

    public void RemoveStagedItem(LinuxTransferItemViewModel item)
    {
        StagedItems.Remove(item);
        NotifyStagingChanged();
    }

    private void NotifyStagingChanged()
    {
        OnPropertyChanged(nameof(StagedCount));
        OnPropertyChanged(nameof(TotalStagedBytes));
        OnPropertyChanged(nameof(FormattedTotalStagedBytes));
        OnPropertyChanged(nameof(HasStagedItems));
        OnPropertyChanged(nameof(HasNoStagedItems));
        SendFilesCommand.RaiseCanExecuteChanged();
        StartQuickShareCommand.RaiseCanExecuteChanged();
        ConnectSavedDeviceCommand?.RaiseCanExecuteChanged();
        ScheduleStagingSnapshotPrewarm();
    }

    private CancellationTokenSource? _prewarmCts;

    private void ScheduleStagingSnapshotPrewarm()
    {
        _prewarmCts?.Cancel();
        _prewarmCts?.Dispose();
        _prewarmCts = null;

        if (StagedItems.Count == 0 || _trustManager == null || TrustedPeers.Count <= 0)
        {
            return;
        }

        string[] paths = StagedItems
            .Where(static item => !item.IsDirectory)
            .Select(static item => item.FullPath)
            .ToArray();
        if (paths.Length == 0)
        {
            return;
        }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _prewarmCts = cts;
        _ = Task.Run(
            () => DesktopResumeSnapshotCache.Shared.PrewarmAsync(paths, cancellationToken: cts.Token),
            CancellationToken.None);
    }

    private void StartMdnsDiscovery()
    {
        try
        {
            _mdnsDiscovery.SnapshotChanged += snapshot =>
            {
                OnUi(() => ApplyDiscoverySnapshot(snapshot));
            };
            ApplyDiscoverySnapshot(_mdnsDiscovery.Snapshot);
            _mdnsDiscovery.Start(enableBrowsing: true);
        }
        catch
        {
            // Ignore mDNS discovery failure on constrained environments
        }
    }

    private void ApplyDiscoverySnapshot(DiscoverySnapshot snapshot)
    {
        if (snapshot.Revision < _appliedDiscoveryRevision)
        {
            return;
        }

        _appliedDiscoveryRevision = snapshot.Revision;
        DiscoveryDiagnostics = snapshot.Diagnostics;
        if (!snapshot.Diagnostics.IsHealthy)
        {
            _diagnosticSink.RecordEvent(
                "discovery",
                $"Discovery status: {snapshot.Diagnostics.Status}",
                snapshot.Diagnostics.ErrorMessage);
        }

        string? selectedPresence = _selectedPeer?.PresenceId;
        string? selectedHost = _selectedPeer?.Host;
        int? selectedPort = _selectedPeer?.Port;

        DiscoveredPeers.Clear();
        LinuxDiscoveredPeerViewModel? retainedSelection = null;
        foreach (DiscoveredPeer peer in snapshot.Peers)
        {
            var vm = new LinuxDiscoveredPeerViewModel(peer);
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
            OnPropertyChanged(nameof(SelectedPeer));
        }

        _pairing.NotifyPeerCount(DiscoveredPeers.Count(p => p.IsPairReady));
        _hotspotDiscovery.NotifyDiscoverySnapshot(snapshot);
        _directBridge.NotifyDiscoverySnapshot(snapshot);
    }

    private async Task ExecuteSendAsync()
    {
        if (StagedItems.Count == 0) return;

        var filePaths = StagedItems.Select(i => i.FullPath).ToList();
        BatchPreparationResult prep;
        try
        {
            prep = await Task.Run(() =>
                DesktopBatchPreparer.Prepare(filePaths, _lifetimeCts.Token), _lifetimeCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (!prep.Success)
        {
            StatusMessage = $"Cannot send: {prep.Message}";
            return;
        }

        var destination = SelectedPeer;
        if (SelectedSendMethod == SendMethod.SavedDevice)
        {
            if (SelectedTrustedPeer == null || _trustManager == null)
            {
                StatusMessage = "Choose a paired device to send to.";
                return;
            }

            IsTransferActive = true;
            TransferTitle = $"Connecting to {SelectedTrustedPeer.DisplayName}…";
            TransferProgressFraction = 0;
            _rateCalculator.Reset();
            _activeTransferCts = new CancellationTokenSource();
            try
            {
                var peer = SelectedTrustedPeer;
                var candidateEndpoints = MergeWithLiveBridgeCandidates(
                    peer,
                    await TrustedEndpointResolver.ResolveCandidatesFastAsync(
                        _mdnsDiscovery,
                        peer,
                        maxWaitMs: 350,
                        cancellationToken: _activeTransferCts.Token));
                var request = new DesktopSendRequest(
                    Host: peer.LastKnownHost ?? "",
                    Port: peer.LastKnownPort ?? 0,
                    Files: prep.Files,
                    LocalDeviceName: DeviceName,
                    TrustManager: _trustManager,
                    ExpectedPeerFingerprintHex: peer.FingerprintHex,
                    CandidateDetails: candidateEndpoints.Count > 0 ? candidateEndpoints : null,
                    RefreshCandidatesAsync: async ct =>
                        MergeWithLiveBridgeCandidates(
                            peer,
                            await TrustedEndpointResolver.ResolveCandidatesFastAsync(
                                _mdnsDiscovery,
                                peer,
                                maxWaitMs: 450,
                                cancellationToken: ct)),
                    ResumeStore: _resumeStore);
                DesktopTransferResult result = await _runtime.SendTrustedAsync(request, this, _activeTransferCts.Token);
                StatusMessage = result.Message;
                await RefreshResumeEntriesAsync();
                if (result.Success)
                {
                    StagedItems.Clear();
                    NotifyStagingChanged();
                    RefreshTrustedPeers();
                }
            }
            finally
            {
                IsTransferActive = false;
                _activeTransferCts.Dispose();
                _activeTransferCts = null;
            }
            return;
        }
        if (string.IsNullOrWhiteSpace(InvitationInput))
        {
            StatusMessage = "Open Receive on the other device and paste its current pairing link. Nearby discovery alone does not authenticate a device.";
            return;
        }

        LanInvitation invitation;
        try
        {
            invitation = InvitationCodec.Decode(InvitationInput.Trim());
            if (invitation.IsExpired())
            {
                StatusMessage = "This pairing link expired. Ask the other device for a fresh link.";
                return;
            }
            if (destination != null && !invitation.Endpoints.Any(endpoint =>
                    endpoint.Address == destination.Host && endpoint.Port == destination.Port))
            {
                StatusMessage = "The link does not match the nearby device you selected. Check the device and use its current link.";
                return;
            }
        }
        catch (Exception)
        {
            StatusMessage = "That pairing link is invalid. Copy a fresh Glide link from the receiving device.";
            return;
        }

        IsTransferActive = true;
        TransferTitle = $"Sending {StagedItems.Count} item(s)...";
        TransferProgressFraction = 0;
        _rateCalculator.Reset();
        _activeTransferCts = new CancellationTokenSource();

        try
        {
            var endpoint = invitation.Endpoints[0];

            var sendRequest = new DesktopSendRequest(
                Host: endpoint.Address,
                Port: endpoint.Port,
                Files: prep.Files,
                Invitation: invitation,
                LocalDeviceName: DeviceName,
                TrustManager: _trustManager,
                ExpectedPeerFingerprintHex: SelectedTrustedPeer?.FingerprintHex,
                ResumeStore: _resumeStore);

            var result = await _runtime.SendAsync(sendRequest, this, _activeTransferCts.Token);
            if (result.Success)
            {
                StatusMessage = "Transfer completed successfully.";
                RefreshTrustedPeers();
                StagedItems.Clear();
                NotifyStagingChanged();
            }
            else
            {
                StatusMessage = $"Transfer failed: {result.Message}";
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Transfer cancelled.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error: {ex.Message}";
        }
        finally
        {
            IsTransferActive = false;
            _activeTransferCts?.Dispose();
            _activeTransferCts = null;
        }
    }

    private async Task ExecuteReceiveFromInvitationAsync()
    {
        if (string.IsNullOrWhiteSpace(InvitationInput)) return;

        LanInvitation invitation;
        try
        {
            string trimmed = InvitationInput.Trim();
            if (trimmed.StartsWith(HotspotInvitationCodec.Prefix, StringComparison.OrdinalIgnoreCase))
            {
                HotspotInvitation hotspot = HotspotInvitationCodec.Decode(trimmed);
                StatusMessage = $"Connecting to hotspot {hotspot.Ssid}...";
                DesktopHotspotJoinResult joinResult = await _hotspotService.JoinHotspotAsync(
                    hotspot.Ssid, hotspot.Passphrase, hotspot.Security, _lifetimeCts.Token);
                if (!joinResult.Succeeded)
                {
                    StatusMessage = joinResult.Message;
                    return;
                }
                _mdnsDiscovery.NotifyNetworkInterfacesChanged();
                RefreshNetworkReadiness();
                if (hotspot.IsPairOnly && hotspot.PairOnlyPairing is not null)
                {
                    await _superGlidePairing.PairWithLinkAsync(
                        InvitationCodec.EncodePairV2(hotspot.PairOnlyPairing));
                    return;
                }
                invitation = hotspot.Pairing;
            }
            else
            {
                invitation = InvitationCodec.Decode(trimmed);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Invalid invitation code: {ex.Message}";
            return;
        }

        IsTransferActive = true;
        TransferTitle = "Receiving from invitation...";
        TransferProgressFraction = 0;
        _rateCalculator.Reset();
        _activeTransferCts = new CancellationTokenSource();

        try
        {
            var stagingStore = new QuarantineStagingStore(
                destinationRoot: DownloadDirectory);

            var receiveRequest = new DesktopReceiveRequest(
                StagingStore: stagingStore,
                LocalDeviceName: DeviceName,
                Invitation: invitation,
                TrustManager: _trustManager,
                ResumeStore: _resumeStore);

            var result = await _runtime.ReceiveFromInvitationAsync(receiveRequest, this, _activeTransferCts.Token);
            if (result.Success)
            {
                StatusMessage = "Received files successfully.";
                RefreshTrustedPeers();
            }
            else
            {
                StatusMessage = $"Receive failed: {result.Message}";
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Transfer cancelled.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error: {ex.Message}";
        }
        finally
        {
            IsTransferActive = false;
            _activeTransferCts?.Dispose();
            _activeTransferCts = null;
        }
    }

    private async Task ExecuteStartQuickShareAsync()
    {
        RefreshNetworkReadiness();
        if (!IsNetworkReady)
        {
            StatusMessage = NetworkGuidanceMessage;
            return;
        }

        BatchPreparationResult prep;
        try
        {
            string[] selectedPaths = StagedItems.Select(item => item.FullPath).ToArray();
            prep = await Task.Run(() =>
                DesktopBatchPreparer.Prepare(selectedPaths, _lifetimeCts.Token), _lifetimeCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (!prep.Success)
        {
            StatusMessage = $"Cannot share: {prep.Message}";
            return;
        }

        if (!IsListening) await ExecuteToggleListenerAsync();
        if (!IsListening || _listenerSupervisor.Listener == null) return;

        RefreshInvitation(announceReady: true, overrideHostRole: HotspotInvitationCodec.RoleSender);
        var invitation = _invitationManager.ActiveInvitation;
        if (invitation == null) return;

        _hostedSendRequest = new DesktopSendRequest(
            Host: invitation.Endpoints[0].Address,
            Port: invitation.Endpoints[0].Port,
            Files: prep.Files,
            Invitation: invitation,
            LocalDeviceName: DeviceName,
            TrustManager: _trustManager,
            HostedInvitationAuthority: _invitationManager.Authority,
            ResumeStore: _resumeStore);
        OnPropertyChanged(nameof(IsQuickShareActive));
        OnPropertyChanged(nameof(IsAnyModalVisible));
        StatusMessage = "Scan this one-time QR in Glide on the receiving device. You will confirm the recipient.";
    }

    private bool ShouldKeepSharedListenerAlive() =>
        _pairing.IsReadyWindowActive ||
        _superGlidePairing.IsReadyWindowActive ||
        HasRetainedResumeWork ||
        TrustedPeers.Count > 0 ||
        IsOfflineHotspotActive;

    private async Task ExecuteToggleListenerAsync()
    {
        if (IsListening)
        {
            if (!ShouldKeepSharedListenerAlive())
            {
                await _listenerSupervisor.StopAsync();
                _listenerOwner?.Dispose();
                _listenerOwner = null;
                _mdnsDiscovery.StopAdvertising();
            }
            else if (BoundListeningPort > 0 && IsNetworkReady)
            {
                _mdnsDiscovery.StartAdvertising(
                    DeviceName,
                    BoundListeningPort,
                    _superGlidePairing.ActiveWindowPresenceId ?? _pairing.ActiveWindowPresenceId ?? _backgroundResumePresenceId,
                    pairReady: _pairing.IsReadyWindowActive || _superGlidePairing.IsReadyWindowActive,
                    trustedReconnectSupported: true);
            }
            _invitationManager.RevokeActive();
            CurrentInvitationUri = "";
            ConnectionDetailsText = "";
            IsListening = false;
            StatusMessage = "Listening stopped.";
        }
        else
        {
            RefreshNetworkReadiness();
            if (!IsNetworkReady)
            {
                StatusMessage = NetworkGuidanceMessage;
                return;
            }

            try
            {
                await Task.Run(() =>
                {
                    var store = new QuarantineStagingStore(destinationRoot: DownloadDirectory);
                    store.PurgeAbandonedCommitFiles();
                    store.PurgeAbandonedQuarantineSessions();
                }, _lifetimeCts.Token);
                int boundPort;
                if (_listenerSupervisor.Listener != null)
                {
                    boundPort = _listenerSupervisor.BoundPort;
                }
                else
                {
                    if (OperatingSystem.IsLinux())
                        _listenerOwner = DesktopListenerOwnership.AcquireLinux();
                    boundPort = _listenerSupervisor.Start(ListeningPort);
                    _listenerSupervisor.StartListenerLoop(
                        HandleIncomingConnectionAsync, _lifetimeCts.Token,
                        HandleProfile2ConnectionAsync);
                }
                OnPropertyChanged(nameof(BoundListeningPort));
                OnPropertyChanged(nameof(ReceivingStatusDetail));
                RefreshInvitation();
                _listenerSupervisor.StartInvitationRotation(
                    TimeSpan.FromSeconds(105),
                    _ => Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        // Do not revoke a token during bootstrap or an active
                        // authenticated session. Completion creates a new link.
                        if (!IsTransferActive && !_pairing.IsReadyWindowActive)
                            RefreshInvitation(announceReady: false);
                    }).GetTask(),
                    _lifetimeCts.Token);
                IsListening = true;
                StatusMessage = $"Ready to receive as {DeviceName}. Approve each incoming request.";
            }
            catch (Exception ex)
            {
                _listenerSupervisor.Stop();
                _listenerOwner?.Dispose();
                _listenerOwner = null;
                _mdnsDiscovery.StopAdvertising();
                _invitationManager.RevokeActive();
                CurrentInvitationUri = "";
                ConnectionDetailsText = "";
                StatusMessage = $"Failed to start listener: {ex.Message}";
            }
        }
    }

    private async Task ExecuteToggleDirectBridgeHostAsync()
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
            PcHotspotStatusText = "Starting Direct Bridge host...";
            DesktopHotspotHostInfo? info = await _directBridge.StartHostingBridgeAsync(DeviceName, _lifetimeCts.Token);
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
                ? $"Direct Bridge '{info.Ssid}' active. Waiting for the other laptop."
                : $"Direct Bridge '{info.Ssid}' active on {info.LocalIpAddress}.";
            OnPropertyChanged(nameof(HasConnectedOrHostedHotspot));
            _mdnsDiscovery.NotifyNetworkInterfacesChanged();
            RefreshNetworkReadiness();
            if (!IsListening)
            {
                await ExecuteToggleListenerAsync();
            }
            else
            {
                RefreshInvitation(announceReady: false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            IsPcHotspotActive = false;
            PcHotspotStatusText = $"Could not start Direct Bridge: {ex.Message}";
            OnPropertyChanged(nameof(HasConnectedOrHostedHotspot));
            StatusMessage = PcHotspotStatusText;
        }
        finally
        {
            IsPcHotspotBusy = false;
            OnPropertyChanged(nameof(IsDirectBridgeBusy));
            TogglePcHotspotCommand?.RaiseCanExecuteChanged();
            ToggleDirectBridgeHostCommand?.RaiseCanExecuteChanged();
            JoinDirectBridgeCommand?.RaiseCanExecuteChanged();
        }
    }

    private async Task EnsureListenerReadyForBridgeAsync(bool probeDirectBridge)
    {
        _mdnsDiscovery.NotifyNetworkInterfacesChanged();
        RefreshNetworkReadiness();
        if (!IsListening)
        {
            await ExecuteToggleListenerAsync();
        }
        else
        {
            RefreshInvitation(announceReady: false);
        }
        if (probeDirectBridge)
        {
            _ = _directBridge.ProbeBridgedPeersAsync(_lifetimeCts.Token);
        }
        else
        {
            _ = _hotspotDiscovery.ProbeConnectedHotspotPeersAsync(cancellationToken: _lifetimeCts.Token);
        }
    }

    private async Task ExecuteJoinDirectBridgeSafelyAsync()
    {
        try
        {
            _lastBridgeActionWasHost = false;
            bool bridged = await _directBridge.FindAndAutoBridgeAsync(
                autoConnectSingleBridge: true,
                cancellationToken: _lifetimeCts.Token);
            if (bridged)
            {
                await EnsureListenerReadyForBridgeAsync(probeDirectBridge: true);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusMessage = $"Direct Bridge error: {ex.Message}";
        }
    }

    private async Task ConnectDirectBridgeCandidateSafelyAsync(DirectBridgeCandidate candidate)
    {
        try
        {
            bool bridged = await _directBridge.ConnectToBridgeAsync(candidate, _lifetimeCts.Token);
            if (bridged)
            {
                await EnsureListenerReadyForBridgeAsync(probeDirectBridge: true);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusMessage = $"Direct Bridge error: {ex.Message}";
        }
    }

    private async Task DetectAlreadyConnectedHotspotSafelyAsync()
    {
        try
        {
            if (_hotspotService is not IDesktopHotspotScanner scanner) return;
            string? ssid = await scanner.GetConnectedSsidAsync(_lifetimeCts.Token);
            if (string.IsNullOrWhiteSpace(ssid)) return;
            string? localIp = NetworkReadiness.PrimaryAddress ?? NetworkReadiness.CandidateAddresses.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(localIp)) return;
            await _hotspotDiscovery.DetectAlreadyConnectedHotspotAsync(localIp, null, ssid, _lifetimeCts.Token);
        }
        catch { }
    }

    private async Task DisconnectDirectBridgeSafelyAsync()
    {
        try
        {
            IsPcHotspotBusy = false;
            SelectedHotspotForJoin = null;
            HotspotJoinPassphrase = string.Empty;
            _hotspotDiscovery.CancelActiveOperation("Connection cancelled.");
            OnPropertyChanged(nameof(IsDirectBridgeCancelVisible));
            OnPropertyChanged(nameof(IsDirectBridgeIdleActionsVisible));
            OnPropertyChanged(nameof(IsHotspotJoining));
            OnPropertyChanged(nameof(IsHotspotScanning));

            if (IsPhoneHotspotConnected)
            {
                await _hotspotDiscovery.DisconnectHotspotAsync(_lifetimeCts.Token);
                PcHotspotStatusText = _hotspotDiscovery.Snapshot.RestoredNetworkMessage ?? "Disconnected from hotspot.";
                OnPropertyChanged(nameof(IsPhoneHotspotConnected));
                OnPropertyChanged(nameof(IsOfflineHotspotActive));
                OnPropertyChanged(nameof(IsDirectBridgeIdleActionsVisible));
                OnPropertyChanged(nameof(IsDirectBridgeConnectedBarVisible));
                OnPropertyChanged(nameof(IsDirectBridgeClientConnected));
                OnPropertyChanged(nameof(HasConnectedOrHostedHotspot));
                OnPropertyChanged(nameof(HasBridgedTrustedSendShortcut));
                _mdnsDiscovery.NotifyNetworkInterfacesChanged();
                RefreshNetworkReadiness();
                if (IsListening) RefreshInvitation(announceReady: false);
                return;
            }
            _hotspotDiscovery.StopBackgroundHostPeerWatch();
            await _directBridge.DisconnectBridgeAsync(_lifetimeCts.Token);
            IsPcHotspotActive = false;
            ShowHostManualCredentials = false;
            PcHotspotSsid = "";
            PcHotspotPassphrase = "";
            PcHotspotStatusText = _directBridge.Snapshot.RestoredNetworkMessage ?? "Direct Bridge stopped.";
            OnPropertyChanged(nameof(HasConnectedOrHostedHotspot));
            _runtime.UpdateAdaptiveIoOptions(DesktopTransferIoOptions.Default);
            if (_listenerSupervisor.Listener is { } listener)
            {
                listener.SocketBufferBytes = DesktopTransferIoOptions.DefaultSocketBufferBytes;
            }
            _mdnsDiscovery.NotifyNetworkInterfacesChanged();
            RefreshNetworkReadiness();
            if (IsListening) RefreshInvitation(announceReady: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusMessage = $"Could not disconnect bridge: {ex.Message}";
        }
    }

    private async Task RehostBridgeForBandChangeAsync(HotspotBandPreference newMode)
    {
        try
        {
            DesktopHotspotHostInfo? info = await _directBridge.StartHostingBridgeAsync(DeviceName, newMode, _lifetimeCts.Token);
            if (info != null)
            {
                PcHotspotSsid = info.Ssid;
                PcHotspotPassphrase = info.Passphrase;
                IsPcHotspotActive = true;
                PcHotspotStatusText = string.IsNullOrWhiteSpace(info.LocalIpAddress)
                    ? $"Direct Bridge '{info.Ssid}' ({info.ActiveBand}) active."
                    : $"Direct Bridge '{info.Ssid}' ({info.ActiveBand}) active on {info.LocalIpAddress}.";
                _mdnsDiscovery.NotifyNetworkInterfacesChanged();
                RefreshNetworkReadiness();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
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
                case DirectBridgeFixAction.RepairFirewall:
                    (bool ok, string msg) = await _hotspotService.RepairFirewallAsync(_lifetimeCts.Token);
                    StatusMessage = msg;
                    if (ok && _directBridgeSnapshot.IsActive)
                    {
                        await _directBridge.ProbeBridgedPeersAsync(_lifetimeCts.Token);
                    }
                    break;
                case DirectBridgeFixAction.SwitchTo24Ghz:
                    SelectedBridgeBandMode = HotspotBandPreference.TwoPointFourGhzLongRange;
                    if (!IsDirectBridgeHosting)
                    {
                        await ExecuteToggleDirectBridgeHostAsync();
                    }
                    break;
                case DirectBridgeFixAction.Retry:
                default:
                    if (_directBridgeSnapshot.IsActive && !_directBridgeSnapshot.IsHosting)
                    {
                        await _directBridge.ProbeBridgedPeersAsync(_lifetimeCts.Token);
                    }
                    else if (_lastBridgeActionWasHost)
                    {
                        await ExecuteToggleDirectBridgeHostAsync();
                    }
                    else
                    {
                        await ExecuteJoinDirectBridgeSafelyAsync();
                    }
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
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
                DirectBridgeSteps.Add(new LinuxBridgeStepViewModel(step));
            }
        }
        OnPropertyChanged(nameof(HasDirectBridgeSteps));
        OnPropertyChanged(nameof(IsDirectBridgeStepsVisible));

        _superGlideWifiAssessment = snapshot.ActiveLinkTelemetry is { } activeTel
            ? HotspotBandScorer.AssessLink(activeTel)
            : null;
        OnPropertyChanged(nameof(HasSuperGlideSuitability));
        OnPropertyChanged(nameof(SuperGlideWifiSummaryText));
        OnPropertyChanged(nameof(SuperGlideSuitabilityBadge));
        OnPropertyChanged(nameof(SuperGlideSuitabilityGuidance));

        DesktopTransferIoOptions tuned = snapshot.IsActive
            ? AdaptiveLinkTransportTuner.CreateIoOptions(snapshot.ActiveLinkScore, telemetry: snapshot.ActiveLinkTelemetry)
            : DesktopTransferIoOptions.Default;
        _runtime.UpdateAdaptiveIoOptions(tuned);
        if (_listenerSupervisor.Listener is { } listener)
        {
            listener.SocketBufferBytes = tuned.SocketBufferBytes;
        }

        DirectBridgeCandidates.Clear();
        foreach (DirectBridgeCandidate candidate in snapshot.Candidates)
        {
            DirectBridgeCandidates.Add(new LinuxDirectBridgeCandidateViewModel(candidate));
        }
        OnPropertyChanged(nameof(HasDirectBridgeCandidates));

        RebuildHotspotPeers();
        TogglePcHotspotCommand?.RaiseCanExecuteChanged();
        ToggleDirectBridgeHostCommand?.RaiseCanExecuteChanged();
        JoinDirectBridgeCommand?.RaiseCanExecuteChanged();
    }

    private Task ExecuteTogglePcHotspotAsync() => ExecuteToggleDirectBridgeHostAsync();

    private async Task ScanHotspotsSafelyAsync()
    {
        try
        {
            await _hotspotDiscovery.ScanHotspotsAsync(_lifetimeCts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusMessage = $"Hotspot scan warning: {ex.Message}";
        }
    }

    private async Task JoinHotspotSafelyAsync(DiscoveredHotspotNetwork network, string passphrase)
    {
        try
        {
            bool joined = await _hotspotDiscovery.JoinAndDiscoverAsync(network, passphrase, _lifetimeCts.Token);
            if (joined)
            {
                await EnsureListenerReadyForBridgeAsync(probeDirectBridge: false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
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

        if (snapshot.RequiresPasswordRetry && !string.IsNullOrWhiteSpace(snapshot.PasswordRetrySsid))
        {
            LinuxDiscoveredHotspotViewModel? match = VisibleHotspots.FirstOrDefault(h =>
                string.Equals(h.Ssid, snapshot.PasswordRetrySsid, StringComparison.Ordinal));
            if (match != null)
            {
                SelectedHotspotForJoin = match;
                HotspotJoinPassphrase = string.Empty;
                StatusMessage = $"Saved password did not work for '{match.DisplayName}'. Enter the current hotspot password.";
            }
        }
        ScanHotspotsCommand?.RaiseCanExecuteChanged();
        ConfirmJoinHotspotCommand?.RaiseCanExecuteChanged();
    }

    private void RebuildVisibleHotspots()
    {
        bool hasStrong5Ghz = _hotspotDiscoverySnapshot.Networks.Any(static n =>
            WifiTechnologyAdvisor.IsHighFrequencyBand(n.Band) && n.SignalPercent >= 56);

        GlideHotspots.Clear();
        foreach (DiscoveredHotspotNetwork glideNet in _hotspotDiscoverySnapshot.Networks.Where(static n => n.IsDirectBridge))
        {
            GlideHotspots.Add(new LinuxDiscoveredHotspotViewModel(glideNet, hasStrong5Ghz && !WifiTechnologyAdvisor.IsHighFrequencyBand(glideNet.Band)));
        }

        VisibleHotspots.Clear();
        IEnumerable<DiscoveredHotspotNetwork> manualCandidates = _hotspotDiscoverySnapshot.Networks.Where(static n => !n.IsDirectBridge);
        IEnumerable<DiscoveredHotspotNetwork> items = ShowAllWifiHotspots
            ? manualCandidates
            : manualCandidates.Where(static n =>
                n.IsConnected || n.IsPhoneHotspot || n.Kind is DiscoveredHotspotKind.GlideDesktop or DiscoveredHotspotKind.GlideWifiDirect);
        foreach (DiscoveredHotspotNetwork item in items)
        {
            VisibleHotspots.Add(new LinuxDiscoveredHotspotViewModel(item, hasStrong5Ghz && !WifiTechnologyAdvisor.IsHighFrequencyBand(item.Band)));
        }

        OnPropertyChanged(nameof(HasGlideHotspots));
        OnPropertyChanged(nameof(HasVisibleHotspots));
    }

    private void RebuildHotspotPeers()
    {
        var previousPins = HotspotPeers.ToDictionary(
            static r => r.EndpointText,
            static r => (r.InlinePinInput, r.IsPairingInProgress, r.InlineStatusText),
            StringComparer.OrdinalIgnoreCase);

        HotspotPeers.Clear();
        var merged = new Dictionary<string, DiscoveredPeer>(StringComparer.OrdinalIgnoreCase);
        foreach (DiscoveredPeer peer in _directBridgeSnapshot.BridgedPeers)
        {
            merged[$"{peer.Host}:{peer.Port}"] = peer;
        }
        foreach (DiscoveredPeer peer in _hotspotDiscoverySnapshot.HotspotPeers)
        {
            merged.TryAdd($"{peer.Host}:{peer.Port}", peer);
        }

        foreach (DiscoveredPeer peer in merged.Values)
        {
            bool isTrusted = FindTrustedPeerForHotspotPeer(peer) is not null;
            var row = new LinuxHotspotPeerRowViewModel(
                peer,
                isTrusted,
                onPairInline: r => _ = PairSuperGlidePeerInlineAsync(r),
                onSendInline: r => SendToSuperGlidePeerDirectly(r.Peer));
            if (!isTrusted && previousPins.TryGetValue(row.EndpointText, out var prev))
            {
                row.InlinePinInput = prev.InlinePinInput;
                row.IsPairingInProgress = prev.IsPairingInProgress;
                row.InlineStatusText = prev.InlineStatusText;
            }
            HotspotPeers.Add(row);
        }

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

    private DesktopTrustedPeer? FindPrimaryBridgedTrustedPeer()
    {
        foreach (DiscoveredPeer peer in _directBridgeSnapshot.BridgedPeers)
        {
            DesktopTrustedPeer? trusted = FindTrustedPeerForHotspotPeer(peer);
            if (trusted is not null) return trusted;
        }
        foreach (LinuxHotspotPeerRowViewModel row in HotspotPeers)
        {
            DesktopTrustedPeer? trusted = FindTrustedPeerForHotspotPeer(row.Peer);
            if (trusted is not null) return trusted;
        }
        return null;
    }

    private DesktopTrustedPeer? FindTrustedPeerForHotspotPeer(DiscoveredPeer peer)
    {
        string peerFriendly = FriendlyPeerNameFormatter.FormatDisplayName(peer.DeviceName);
        List<DesktopTrustedPeer> nameMatches = TrustedPeers
            .Where(device =>
                string.Equals(device.DisplayName, peer.DeviceName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(FriendlyPeerNameFormatter.FormatDisplayName(device.DisplayName), peerFriendly, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (nameMatches.Count == 1) return nameMatches[0];

        List<DesktopTrustedPeer> hostMatches = TrustedPeers
            .Where(device =>
                !string.IsNullOrWhiteSpace(device.LastKnownHost) &&
                string.Equals(device.LastKnownHost.Trim(), peer.Host.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (hostMatches.Count == 1) return hostMatches[0];

        if (peer.SupportsTrustedReconnect && TrustedPeers.Count == 1 && IsOfflineHotspotActive)
            return TrustedPeers[0];

        return null;
    }

    private async Task PairSuperGlidePeerInlineAsync(LinuxHotspotPeerRowViewModel row)
    {
        if (row.IsTrustedPeer || row.IsPairingInProgress || row.InlinePinInput.Length != 6)
        {
            row.InlineStatusText = "Enter the 6-digit code shown on the other device.";
            return;
        }
        _activeSuperGlideInlineRow = row;
        row.IsPairingInProgress = true;
        row.InlineStatusText = $"Verifying code with {row.DeviceName}...";
        try
        {
            _superGlidePairing.SelectPeer(row.Peer);
            await _superGlidePairing.PairWithSelectedPeerAsync(row.InlinePinInput);
        }
        catch (Exception ex)
        {
            row.IsPairingInProgress = false;
            row.InlineStatusText = ex.Message;
            _activeSuperGlideInlineRow = null;
        }
    }

    private void SendToSuperGlidePeerDirectly(DiscoveredPeer peer)
    {
        DesktopTrustedPeer? trusted = FindTrustedPeerForHotspotPeer(peer);
        if (trusted == null) return;
        SelectedSendMethod = SendMethod.SavedDevice;
        SelectedTrustedPeer = trusted;
        ActivePage = LinuxPage.Send;
        StatusMessage = StagedItems.Count > 0
            ? $"{trusted.DisplayName} selected on Hotspot Share ({StagedItems.Count} file(s) ready). Click Send."
            : $"{trusted.DisplayName} selected on Hotspot Share. Add files to send.";
    }

    public async Task StartReceivingOnLaunchAsync()
    {
        if (!IsListening)
        {
            await ExecuteToggleListenerAsync();
        }
    }

    public async Task<string?> ExecuteExportDiagnosticsAsync()
    {
        try
        {
            string exportDir = !string.IsNullOrWhiteSpace(DownloadDirectory) && Directory.Exists(DownloadDirectory)
                ? DownloadDirectory
                : LinuxEnvironment.DataHome;
            Directory.CreateDirectory(exportDir);
            string fileName = $"glide-diagnostics-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.jsonl";
            string targetPath = Path.Combine(exportDir, fileName);
            string summary = $"device={DeviceName};listening={IsListening};configuredPort={ListeningPort};boundPort={BoundListeningPort};networkReady={IsNetworkReady};discovery={DiscoveryDiagnostics.Status}";
            string written = await BoundedTransferDiagnosticSink.ExportSanitizedDiagnosticBundleAsync(
                targetPath,
                _diagnosticSink.LogFilePath,
                summary,
                _lifetimeCts.Token);
            LastExportedDiagnosticPath = written;
            StatusMessage = $"Sanitized diagnostic bundle exported to {written}";
            return written;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusMessage = $"Could not export diagnostics: {BoundedTransferDiagnosticSink.SanitizeDiagnosticText(ex.Message)}";
            return null;
        }
    }

    public void RefreshNetworkReadiness()
    {
        NetworkReadiness = _invitationManager.AssessReadiness();
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        _mdnsDiscovery.NotifyNetworkInterfacesChanged();
        OnUi(() =>
        {
            if (!IsOfflineHotspotActive && !_superGlidePairing.IsReadyWindowActive && _pairing.IsReadyWindowActive)
                _pairing.Cancel();
            RefreshNetworkReadiness();
            if (IsListening)
            {
                _invitationManager.RevokeActive();
                if (IsNetworkReady)
                {
                    RefreshInvitation();
                }
                else
                {
                    _mdnsDiscovery.StopAdvertising();
                    CurrentInvitationUri = "";
                    ConnectionDetailsText = "";
                    StatusMessage = NetworkGuidanceMessage;
                }
            }
            if (_hostedSendRequest != null && !IsNetworkReady)
            {
                _hostedSendRequest = null;
                OnPropertyChanged(nameof(IsQuickShareActive));
                OnPropertyChanged(nameof(IsAnyModalVisible));
                StatusMessage = NetworkGuidanceMessage;
            }
        });
    }

    public void RefreshInvitation() => RefreshInvitation(announceReady: true, overrideHostRole: null);

    private void RefreshInvitation(bool announceReady, string? overrideHostRole = null)
    {
        var listener = _listenerSupervisor.Listener;
        if (listener == null) return;

        RefreshNetworkReadiness();
        if (!IsNetworkReady)
        {
            _invitationManager.RevokeActive();
            _mdnsDiscovery.StopAdvertising();
            CurrentInvitationUri = "";
            ConnectionDetailsText = "";
            StatusMessage = NetworkGuidanceMessage;
            return;
        }

        try
        {
            var invitation = _invitationManager.CreateReceiverInvitation(listener, DeviceName, listener.BoundPort);
            string encodedUri = DesktopInvitationManager.EncodeInvitation(invitation);
            if (IsPcHotspotActive &&
                !string.IsNullOrWhiteSpace(PcHotspotSsid) &&
                !string.IsNullOrWhiteSpace(PcHotspotPassphrase))
            {
                try
                {
                    string role = overrideHostRole ??
                                  (_hostedSendRequest != null
                                      ? HotspotInvitationCodec.RoleSender
                                      : HotspotInvitationCodec.RoleReceiver);
                    encodedUri = HotspotInvitationCodec.Encode(
                        new HotspotInvitation(PcHotspotSsid, PcHotspotPassphrase, invitation, role));
                }
                catch { }
            }
            CurrentInvitationUri = encodedUri;
            ConnectionDetailsText = $"Available on {string.Join(", ", invitation.Endpoints.Select(e => $"{e.Address}:{e.Port}"))}";
            _mdnsDiscovery.StartAdvertising(DeviceName, listener.BoundPort, _pairing.ActiveWindowPresenceId ?? invitation.Presence, pairReady: _pairing.IsReadyWindowActive, trustedReconnectSupported: true);
            if (_hostedSendRequest != null)
                _hostedSendRequest = _hostedSendRequest with { Invitation = invitation };
            if (announceReady)
                StatusMessage = "A new one-time receiving link is ready. It expires after two minutes.";
        }
        catch (Exception ex)
        {
            _invitationManager.RevokeActive();
            _mdnsDiscovery.StopAdvertising();
            CurrentInvitationUri = "";
            ConnectionDetailsText = "";
            StatusMessage = !string.IsNullOrWhiteSpace(ex.Message) ? ex.Message : "Could not create a reachable receiving link. Check your local network.";
        }
    }

    private async Task HandleIncomingConnectionAsync(TlsSocketConnection connection, CancellationToken cancellationToken)
    {
        if (!IsListening && _hostedSendRequest == null)
        {
            await connection.DisposeAsync();
            return;
        }
        await using (connection)
        {
            DesktopSendRequest? hosted = _hostedSendRequest;
            DesktopTransferResult result;
            if (hosted != null)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _hostedSendRequest = null;
                    OnPropertyChanged(nameof(IsQuickShareActive));
                    OnPropertyChanged(nameof(IsAnyModalVisible));
                    IsTransferActive = true;
                    TransferTitle = "Sending selected files…";
                });
                result = await _runtime.SendHostedAsync(connection, hosted with { ResumeStore = _resumeStore }, this, cancellationToken);
            }
            else
            {
                var request = new DesktopReceiveRequest(
                    StagingStore: new QuarantineStagingStore(destinationRoot: DownloadDirectory),
                    InvitationAuthority: _invitationManager.Authority,
                    LocalDeviceName: DeviceName,
                    TrustManager: _trustManager,
                    ResumeStore: _resumeStore);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    IsTransferActive = true;
                    TransferTitle = "Receiving files…";
                });
                result = await _runtime.ReceiveAsync(connection, request, this, cancellationToken);
            }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsTransferActive = _runtime.Snapshot.IsActive;
                if (hosted != null)
                {
                    _hostedSendRequest = null;
                    OnPropertyChanged(nameof(IsQuickShareActive));
                    OnPropertyChanged(nameof(IsAnyModalVisible));
                    if (result.Success)
                    {
                        StagedItems.Clear();
                        NotifyStagingChanged();
                    }
                }
                RefreshTrustedPeers();
                // The invitation is single-use, including a declined offer. A fresh link
                // is needed before another device can connect.
                if (IsListening) RefreshInvitation();
                // Keep the session outcome visible after preparing the next invitation.
                // RefreshInvitation updates StatusMessage with link guidance, which used
                // to hide the actual transfer failure before it could be inspected.
                StatusMessage = result.Message;
            });
        }
    }

    private Task<TlsSocketListener> EnsurePairListenerAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_listenerSupervisor.Listener is { } existing) return Task.FromResult(existing);
        if (OperatingSystem.IsLinux()) _listenerOwner = DesktopListenerOwnership.AcquireLinux();
        try
        {
            int boundPort = _listenerSupervisor.Start(ListeningPort);
            OnPropertyChanged(nameof(BoundListeningPort));
            OnPropertyChanged(nameof(ReceivingStatusDetail));
            _listenerSupervisor.StartListenerLoop(
                HandleIncomingConnectionAsync, _lifetimeCts.Token,
                HandleProfile2ConnectionAsync);
            return Task.FromResult(_listenerSupervisor.Listener!);
        }
        catch
        {
            _listenerOwner?.Dispose();
            _listenerOwner = null;
            throw;
        }
    }

    private void ReleasePairListener()
    {
        if (IsListening)
        {
            OnUi(() => RefreshInvitation(announceReady: false));
            return;
        }
        if (ShouldKeepSharedListenerAlive() && BoundListeningPort > 0 && IsNetworkReady)
        {
            _mdnsDiscovery.StartAdvertising(
                DeviceName,
                BoundListeningPort,
                _superGlidePairing.ActiveWindowPresenceId ?? _pairing.ActiveWindowPresenceId ?? _backgroundResumePresenceId,
                pairReady: _pairing.IsReadyWindowActive || _superGlidePairing.IsReadyWindowActive,
                trustedReconnectSupported: true);
            return;
        }
        _listenerSupervisor.Stop();
        _listenerOwner?.Dispose();
        _listenerOwner = null;
        _mdnsDiscovery.StopAdvertising();
    }

    private Task HandleProfile2ConnectionAsync(TlsSocketConnection connection, CancellationToken cancellationToken)
    {
        DesktopPairingCoordinator target = _superGlidePairing.IsReadyWindowActive ? _superGlidePairing : _pairing;
        bool acceptTrusted = _trustManager != null && (IsListening || TrustedPeers.Count > 0 || IsOfflineHotspotActive);
        return DesktopProfile2Router.RouteAsync(connection, target,
            acceptTrusted ? HandleTrustedIncomingAsync : null, openDeadline: null,
            cancellationToken, HandleResumeConnectionAsync);
    }

    private async Task HandleTrustedIncomingAsync(
        TlsSocketConnection connection,
        Profile2Message.SessionOpen open,
        CancellationToken cancellationToken)
    {
        await using (connection)
        {
            var request = new DesktopReceiveRequest(
                new QuarantineStagingStore(destinationRoot: DownloadDirectory),
                LocalDeviceName: DeviceName,
                TrustManager: _trustManager, ResumeStore: _resumeStore);
            await OnUiAsync(() =>
            {
                IsTransferActive = true;
                TransferTitle = "Receiving from paired device…";
            });
            DesktopTransferResult result = await _runtime.ReceiveTrustedAsync(
                connection, open, request, this, cancellationToken);
            await OnUiAsync(() =>
            {
                IsTransferActive = _runtime.Snapshot.IsActive;
                StatusMessage = result.Message;
                RefreshTrustedPeers();
            });
            await RefreshResumeEntriesAsync();
        }
    }

    private void ExecuteCancelTransfer()
    {
        if (Transfer.IsPaused && !string.IsNullOrWhiteSpace(Transfer.PausedSessionId))
        {
            _ = CancelPausedTransferAsync(Transfer.PausedSessionId);
            return;
        }
        _activeTransferCts?.Cancel();
        _runtime.CancelActiveTransfer();
    }

    private void OnRuntimeEventOccurred(object? sender, TransferEvent ev)
    {
        if (ev is TransferEvent.ProgressUpdated progressEvent)
        {
            if (Interlocked.Exchange(ref _coalescedProgressEvent, progressEvent) == null)
            {
                OnUi(() =>
                {
                    var latest = Interlocked.Exchange(ref _coalescedProgressEvent, null);
                    if (latest != null && Transfer.IsActive)
                    {
                        Transfer.ApplyEvent(latest);
                        TransferProgressFraction = latest.Progress.Fraction;
                        TransferredBytesText = latest.TransferredBytesText;
                        TransferRateText = latest.RateText;
                        RemainingTimeText = latest.RemainingTimeText;
                        ElapsedTimeText = latest.ElapsedTimeText;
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

        OnUi(() =>
        {
            Transfer.ApplyEvent(ev);
            if (ev is TransferEvent.ItemStatusChanged item)
            {
                CurrentTransferFile = $"{item.ItemName} ({item.Status})";
            }
        });
    }

    // IDesktopTransferInteraction Implementation
    public Task<bool> ConfirmRecipientAsync(string peerName, CancellationToken cancellationToken) =>
        _recipientDecision.RequestAsync(cancellationToken,
            () => { RecipientPeerName = peerName; IsRecipientModalVisible = true; },
            () => IsRecipientModalVisible = false);

    public Task<bool> ConfirmOfferAsync(DesktopOffer offer, CancellationToken cancellationToken) =>
        _offerDecision.RequestAsync(cancellationToken,
            () =>
            {
                OfferPeerName = offer.PeerName;
                OfferSummaryText = $"{offer.Items.Count} file(s), total {FormatBytes(offer.TotalBytes)}";
                IsOfferModalVisible = true;
            },
            () => IsOfferModalVisible = false);

    public Task<bool> ConfirmPeerEnrollmentAsync(VerifiedDesktopPeerIdentity peer, CancellationToken cancellationToken) =>
        _sasDecision.RequestAsync(cancellationToken,
            () =>
            {
                SasPeerName = peer.DisplayName;
                // This is the verified persistent identity fingerprint, not a
                // session SAS. Never present a six-character hex prefix as a
                // six-digit mutual verification code.
                SasCode = string.Join(" ", Enumerable.Range(0, (peer.FingerprintHex.Length + 7) / 8)
                    .Select(i => peer.FingerprintHex.Substring(i * 8,
                        Math.Min(8, peer.FingerprintHex.Length - i * 8)).ToUpperInvariant()));
                IsSasModalVisible = true;
            },
            () => IsSasModalVisible = false);

    public void OnInvitationConsumed(DesktopTransferDirection direction)
    {
        if (direction != DesktopTransferDirection.Receive) return;
        OnUi(() =>
        {
            CurrentInvitationUri = "";
            StatusMessage = "One-time pairing link used. A new link will be available after this transfer.";
        });
    }

    public void OnPeerIdentified(DesktopTransferDirection direction, string peerName)
    {
        OnUi(() => StatusMessage = $"Connected to peer: {peerName}");
    }

    public void OnStatus(DesktopTransferDirection direction, string message)
    {
        OnUi(() => StatusMessage = message);
    }

    public void OnProgress(DesktopTransferProgress progress)
    {
        if (Interlocked.Exchange(ref _coalescedProgress, progress) != null)
        {
            return;
        }

        OnUi(() =>
        {
            var latest = Interlocked.Exchange(ref _coalescedProgress, null);
            if (latest == null) return;
            if (_rateCalculatorRunId != _runtime.Snapshot.RunId)
            {
                _rateCalculatorRunId = _runtime.Snapshot.RunId;
                _rateCalculator.Reset(latest.TransferredBytes);
            }
            TransferProgressFraction = latest.Fraction;
            var snap = _rateCalculator.UpdateSnapshot(latest.TransferredBytes, latest.TotalBytes);
            TransferredBytesText = snap.TransferredBytesText;
            TransferRateText = snap.RateText;
            RemainingTimeText = snap.RemainingTimeText;
            ElapsedTimeText = snap.ElapsedTimeText;
        });
    }

    public void OnItemStatus(DesktopTransferDirection direction, string itemName, string status)
    {
        OnUi(() => CurrentTransferFile = $"{itemName} ({status})");
    }

    public void OnItemStatusBatch(DesktopTransferDirection direction, IReadOnlyList<string> itemNames, string status)
    {
        if (itemNames.Count == 0) return;
        OnUi(() => CurrentTransferFile = $"{itemNames[^1]} ({status})");
    }

    public void OnHistory(DesktopHistoryEntry entry)
    {
        _stateStore.AppendVerifiedHistory(entry);
        OnUi(() =>
        {
            Transfer.RecordVerifiedFile(entry);
            HistoryItems.Insert(0, ToHistoryItem(entry));
        });
    }

    public void OnHistoryBatch(IReadOnlyList<DesktopHistoryEntry> entries)
    {
        if (entries.Count == 0) return;

        _stateStore.AppendVerifiedHistoryBatch(entries);
        OnUi(() =>
        {
            foreach (DesktopHistoryEntry entry in entries)
            {
                Transfer.RecordVerifiedFile(entry);
                HistoryItems.Insert(0, ToHistoryItem(entry));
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

    private static LinuxHistoryItemViewModel ToHistoryItem(DesktopHistoryEntry entry) =>
        new(Guid.NewGuid().ToString("N"), entry.Timestamp.LocalDateTime,
            entry.Direction.ToString(), entry.PeerName, 1, entry.SizeBytes, "Completed", itemName: entry.ItemName);

    private void RefreshTrustedPeers()
    {
        TrustedPeers.Clear();
        SavedDeviceRows.Clear();
        if (_trustManager == null) return;
        foreach (var peer in _trustManager.GetTrustedPeers())
        {
            TrustedPeers.Add(peer);
            SavedDeviceRows.Add(new LinuxSavedDeviceRow(peer));
        }

        RebuildHotspotPeers();
    }

    private void ResolveSas(bool accepted)
    {
        _sasDecision.Resolve(accepted);
    }

    private void ResolveOffer(bool accepted)
    {
        _offerDecision.Resolve(accepted);
    }

    private void ResolveRecipient(bool accepted)
    {
        _recipientDecision.Resolve(accepted);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:F1} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:F1} MB";
        double gb = mb / 1024.0;
        return $"{gb:F2} GB";
    }

    private static bool IsUiLoopActive =>
        Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;

    private static void OnUi(Action action)
    {
        if (!IsUiLoopActive || Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    private static async Task OnUiAsync(Action action)
    {
        if (!IsUiLoopActive || Dispatcher.UIThread.CheckAccess()) action();
        else await Dispatcher.UIThread.InvokeAsync(action);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;
        OnUi(() =>
        {
            ResolveRecipient(false);
            ResolveOffer(false);
            ResolveSas(false);
        });
        _lifetimeCts.Cancel();
        _prewarmCts?.Cancel();
        _prewarmCts?.Dispose();
        _prewarmCts = null;
        _activeTransferCts?.Cancel();
        _listenerSupervisor.Dispose();
        _superGlidePairing.Dispose();
        _pairing.Dispose();
        PairQrImage?.Dispose();
        _listenerOwner?.Dispose();
        _listenerOwner = null;
        _mdnsDiscovery.StopAdvertising();
        _invitationManager.RevokeActive();
        try
        {
            _invitationManager.SnapshotProvider.NetworkAddressChanged -= OnNetworkAddressChanged;
        }
        catch
        {
            // Ignore
        }
        _mdnsDiscovery.Dispose();
        HotspotJoinPassphrase = string.Empty;
        _directBridge.Dispose();
        _hotspotDiscovery.Dispose();
        _hotspotService.Dispose();
        _diagnosticSink.Dispose();
        _lifetimeCts.Dispose();
    }
}
