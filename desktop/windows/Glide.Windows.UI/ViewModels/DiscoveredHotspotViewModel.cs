using Glide.Core.Discovery;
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
    public string ActionText => Network.IsConnected ? "Scan devices" : Network.IsDirectBridge ? "Auto-connect" : "Connect";

    public string DetailsText { get; }
    public string GenerationLabel { get; }
    public string SuitabilityBadge { get; }
    public string SuitabilityGuidance { get; }
    public bool HasSuitabilityBadge => !string.IsNullOrWhiteSpace(SuitabilityBadge);
    public bool IsNotRecommended { get; }

    public DiscoveredHotspotViewModel(
        DiscoveredHotspotNetwork network,
        bool hasStrong5GhzAlternative = false,
        WifiCapabilityProfile? adapterCapability = null)
    {
        Network = network ?? throw new ArgumentNullException(nameof(network));
        WifiLinkAssessment assessment = WifiTechnologyAdvisor.AssessCandidate(
            band: network.Band,
            radioType: network.RadioType,
            signalPercent: network.SignalPercent,
            hasStrong5GhzAlternative: hasStrong5GhzAlternative && !WifiTechnologyAdvisor.IsHighFrequencyBand(network.Band),
            adapterCapability: adapterCapability);

        GenerationLabel = WifiTechnologyAdvisor.FormatShortGenerationLabel(assessment.ActiveGeneration);
        SuitabilityBadge = assessment.SuitabilityBadge;
        SuitabilityGuidance = assessment.SuitabilityGuidance;
        IsNotRecommended = assessment.Suitability == LinkSuitability.NotRecommended;

        var parts = new List<string>(4) { $"{network.SignalPercent}%" };
        if (!string.IsNullOrWhiteSpace(network.Band)) parts.Add(network.Band);
        if (!string.IsNullOrWhiteSpace(GenerationLabel)) parts.Add(GenerationLabel);
        parts.Add(network.SecurityLabel);
        DetailsText = string.Join(" · ", parts);
    }
}
