using Glide.Desktop.Network;
using Glide.Windows.UI.Common;

namespace Glide.Windows.UI.ViewModels;

public sealed class DiscoveredHotspotViewModel : ViewModelBase
{
    public DiscoveredHotspotNetwork Network { get; }

    public string Ssid => Network.Ssid;
    public string DisplayName => Network.DisplayLabel;
    public string BadgeText => Network.BadgeText;
    public bool IsDirectBridge => Network.IsDirectBridge;
    public bool IsGlideHotspot => Network.IsGlideHotspot;
    public bool IsConnected => Network.IsConnected;
    public bool RequiresPassphrase => Network.RequiresPassphrase;
    public string StatusTag => Network.IsConnected ? "Connected" : Network.HasSavedProfile ? "Saved" : string.Empty;
    public bool HasStatusTag => !string.IsNullOrEmpty(StatusTag);
    public string ActionText => Network.IsConnected ? "Scan devices" : Network.IsDirectBridge ? "Bridge" : "Connect";

    public string DetailsText { get; }

    public DiscoveredHotspotViewModel(DiscoveredHotspotNetwork network)
    {
        Network = network ?? throw new ArgumentNullException(nameof(network));
        var parts = new List<string>(3) { $"{network.SignalPercent}%" };
        if (!string.IsNullOrWhiteSpace(network.Band)) parts.Add(network.Band);
        parts.Add(network.SecurityLabel);
        DetailsText = string.Join(" · ", parts);
    }
}
