using Glide.Core.Security;
using Glide.Windows.UI.Common;

namespace Glide.Windows.UI.ViewModels;

public sealed class TrustedDeviceViewModel : ViewModelBase
{
    private bool _isOnline;
    private string _onlineRouteBadge = "Not detected nearby";

    public TrustedDeviceViewModel(DesktopTrustedPeer peer)
    {
        Peer = peer ?? throw new ArgumentNullException(nameof(peer));
        DisplayName = peer.DisplayName;
        FingerprintHex = peer.FingerprintHex;
        LastSeen = DateTimeOffset.FromUnixTimeMilliseconds(peer.LastSeenAtUnixMs).LocalDateTime;
        Platform = peer.Platform;
        LastKnownHost = peer.LastKnownHost;
        LastKnownPort = peer.LastKnownPort;
    }

    public DesktopTrustedPeer Peer { get; }
    public string DisplayName { get; }
    public string FingerprintHex { get; }
    public DateTime LastSeen { get; }
    public string? Platform { get; }
    public string? LastKnownHost { get; }
    public int? LastKnownPort { get; }

    public bool IsOnline
    {
        get => _isOnline;
        private set
        {
            if (SetProperty(ref _isOnline, value))
            {
                OnPropertyChanged(nameof(StatusSubtitle));
                OnPropertyChanged(nameof(PrimaryActionText));
            }
        }
    }

    public string OnlineRouteBadge
    {
        get => _onlineRouteBadge;
        private set
        {
            if (SetProperty(ref _onlineRouteBadge, value))
            {
                OnPropertyChanged(nameof(StatusSubtitle));
            }
        }
    }

    public string StatusSubtitle => IsOnline
        ? OnlineRouteBadge
        : $"Not detected nearby · Last verified {LastSeen:g}";

    public string PrimaryActionText => IsOnline ? "Send files" : "Try sending";

    public string FingerprintShort => FingerprintHex.Length >= 16
        ? $"{FingerprintHex[..8]}…{FingerprintHex[^8..]}"
        : FingerprintHex;
    public string LastSeenText => $"Last verified {LastSeen:g}";
    public string ConnectAutomationName => $"Connect to {DisplayName}, identity {FingerprintShort}";
    public string SendAutomationName => $"Send files to {DisplayName}, identity {FingerprintShort}";

    public void UpdateReachability(bool isOnline, string? routeBadge = null)
    {
        IsOnline = isOnline;
        OnlineRouteBadge = isOnline
            ? (string.IsNullOrWhiteSpace(routeBadge) ? "Online · Ready" : routeBadge)
            : "Not detected nearby";
    }
}
