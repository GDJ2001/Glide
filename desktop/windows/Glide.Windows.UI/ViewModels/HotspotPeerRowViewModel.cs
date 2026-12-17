using Glide.Transport.Discovery;
using Glide.Windows.UI.Common;

namespace Glide.Windows.UI.ViewModels;

public sealed class HotspotPeerRowViewModel : ViewModelBase
{
    public DiscoveredPeer Peer { get; }
    public bool IsTrustedPeer { get; }

    public string DeviceName => Peer.DeviceName;
    public string EndpointText => $"{Peer.Host}:{Peer.Port}";
    public bool IsPairReady => Peer.IsPairReady;

    public string SubtitleText => Peer.IsPairReady
        ? $"{EndpointText} · Ready to pair"
        : IsTrustedPeer
            ? $"{EndpointText} · Paired device"
            : $"{EndpointText} · Available on hotspot";

    public string ActionText => Peer.IsPairReady
        ? "Pair"
        : IsTrustedPeer
            ? "Send"
            : "Open Pair";

    public HotspotPeerRowViewModel(DiscoveredPeer peer, bool isTrustedPeer)
    {
        Peer = peer ?? throw new ArgumentNullException(nameof(peer));
        IsTrustedPeer = isTrustedPeer;
    }
}
