using Glide.Core.Discovery;
using Glide.Transport.Discovery;

namespace Glide.Linux.UI.ViewModels;

public sealed class LinuxHotspotPeerRowViewModel : ViewModelBase
{
    private string _inlinePinInput = string.Empty;
    private bool _isPairingInProgress;
    private string _inlineStatusText = string.Empty;
    private bool _isTrustedPeer;

    public DiscoveredPeer Peer { get; }

    public bool IsTrustedPeer
    {
        get => _isTrustedPeer;
        private set
        {
            if (SetProperty(ref _isTrustedPeer, value))
            {
                OnPropertyChanged(nameof(ShowInlinePinBox));
                OnPropertyChanged(nameof(ShowSendButton));
                OnPropertyChanged(nameof(SubtitleText));
                OnPropertyChanged(nameof(ActionText));
                OnPropertyChanged(nameof(CanPairInline));
            }
        }
    }

    public string DeviceName => FriendlyPeerNameFormatter.FormatDisplayName(Peer.DeviceName);
    public string EndpointText => $"{Peer.Host}:{Peer.Port}";
    public bool IsPairReady => Peer.IsPairReady;

    public bool ShowInlinePinBox => !IsTrustedPeer;
    public bool ShowSendButton => IsTrustedPeer;

    public string SubtitleText => Peer.IsPairReady
        ? $"{EndpointText} · Ready to pair"
        : IsTrustedPeer
            ? $"{EndpointText} · Paired · Ready"
            : $"{EndpointText} · Available on Hotspot Share";

    public string ActionText => IsTrustedPeer ? "Send files" : "Pair";

    public string InlinePinInput
    {
        get => _inlinePinInput;
        set
        {
            string digits = new((value ?? string.Empty).Where(static c => c is >= '0' and <= '9').Take(6).ToArray());
            if (SetProperty(ref _inlinePinInput, digits))
            {
                OnPropertyChanged(nameof(CanPairInline));
                PairInlineCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsPairingInProgress
    {
        get => _isPairingInProgress;
        set
        {
            if (SetProperty(ref _isPairingInProgress, value))
            {
                OnPropertyChanged(nameof(CanPairInline));
                PairInlineCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string InlineStatusText
    {
        get => _inlineStatusText;
        set
        {
            if (SetProperty(ref _inlineStatusText, value))
            {
                OnPropertyChanged(nameof(HasInlineStatus));
            }
        }
    }

    public bool HasInlineStatus => !string.IsNullOrWhiteSpace(InlineStatusText);
    public bool CanPairInline => !IsTrustedPeer && InlinePinInput.Length == 6 && !IsPairingInProgress;

    public RelayCommand PairInlineCommand { get; }
    public RelayCommand SendInlineCommand { get; }

    public LinuxHotspotPeerRowViewModel(
        DiscoveredPeer peer,
        bool isTrustedPeer,
        Action<LinuxHotspotPeerRowViewModel>? onPairInline = null,
        Action<LinuxHotspotPeerRowViewModel>? onSendInline = null)
    {
        Peer = peer ?? throw new ArgumentNullException(nameof(peer));
        _isTrustedPeer = isTrustedPeer;
        PairInlineCommand = new RelayCommand(() => onPairInline?.Invoke(this), () => CanPairInline);
        SendInlineCommand = new RelayCommand(() => onSendInline?.Invoke(this), () => IsTrustedPeer);
    }

    public void MarkPaired()
    {
        IsTrustedPeer = true;
        IsPairingInProgress = false;
        InlinePinInput = string.Empty;
        InlineStatusText = string.Empty;
    }
}
