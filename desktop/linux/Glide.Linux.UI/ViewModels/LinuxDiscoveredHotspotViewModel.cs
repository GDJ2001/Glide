using Glide.Core.Discovery;
using Glide.Desktop.Network;

namespace Glide.Linux.UI.ViewModels;

public sealed class LinuxDiscoveredHotspotViewModel : ViewModelBase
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
    public string ActionText => Network.IsConnected ? "Scan devices" : Network.IsDirectBridge ? "Auto-connect" : "Connect";
    public string QuickConnectText => Network.IsConnected ? "Scan devices" : "Quick Connect";
    public string QuickConnectBadgeText => Network.Kind == DiscoveredHotspotKind.GlidePhoneBridge
        ? "Glide Phone Hotspot · Quick Connect"
        : "Glide PC Hotspot · Quick Connect";

    public string DetailsText { get; }
    public string GenerationLabel { get; }
    public string SuitabilityBadge { get; }
    public string SuitabilityGuidance { get; }
    public bool HasSuitabilityBadge => !string.IsNullOrWhiteSpace(SuitabilityBadge);

    public LinuxDiscoveredHotspotViewModel(DiscoveredHotspotNetwork network, bool hasStrong5GhzAlternative = false)
    {
        Network = network ?? throw new ArgumentNullException(nameof(network));
        WifiLinkAssessment assessment = WifiTechnologyAdvisor.AssessCandidate(
            band: network.Band,
            radioType: network.RadioType,
            signalPercent: network.SignalPercent,
            hasStrong5GhzAlternative: hasStrong5GhzAlternative && !WifiTechnologyAdvisor.IsHighFrequencyBand(network.Band));
        GenerationLabel = WifiTechnologyAdvisor.FormatShortGenerationLabel(assessment.ActiveGeneration);
        SuitabilityBadge = assessment.SuitabilityBadge;
        SuitabilityGuidance = assessment.SuitabilityGuidance;

        var parts = new List<string>(4) { $"{network.SignalPercent}%" };
        if (!string.IsNullOrWhiteSpace(network.Band)) parts.Add(network.Band);
        if (!string.IsNullOrWhiteSpace(GenerationLabel)) parts.Add(GenerationLabel);
        parts.Add(network.SecurityLabel);
        DetailsText = string.Join(" · ", parts);
    }
}
