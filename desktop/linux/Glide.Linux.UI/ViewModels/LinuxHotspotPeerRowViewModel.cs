using Glide.Transport.Discovery;

namespace Glide.Linux.UI.ViewModels;

public sealed class LinuxHotspotPeerRowViewModel : ViewModelBase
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

    public LinuxHotspotPeerRowViewModel(DiscoveredPeer peer, bool isTrustedPeer)
    {
        Peer = peer ?? throw new ArgumentNullException(nameof(peer));
        IsTrustedPeer = isTrustedPeer;
    }
}
