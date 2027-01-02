using Glide.Core.Discovery;
using Glide.Core.Pairing;
using Glide.Desktop.Network;
using Glide.Windows.UI.Common;
using Glide.Windows.UI.Services;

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

/// <summary>
/// Tier-1 Quick Connect entry representing a Glide-created Hotspot Share link
/// (Android <c>DIRECT-GL-*</c>, PC <c>GLIDE-BR1-*</c>, or BLE GATT Glide hotspot host).
/// Always connects without asking for a Wi-Fi password or PC camera.
/// </summary>
public sealed class GlideQuickConnectTargetViewModel : ViewModelBase
{
    public DiscoveredHotspotNetwork? WifiNetwork { get; }
    public DiscoveredBleGlideHotspot? BleHost { get; }

    public string Key { get; }
    public string DisplayName { get; }
    public string BadgeText { get; }
    public string DetailsText { get; }
    public string SuitabilityBadge { get; }
    public string SuitabilityGuidance { get; }
    public bool HasSuitabilityBadge => !string.IsNullOrWhiteSpace(SuitabilityBadge);
    public bool IsConnected { get; }
    public string ActionText => IsConnected ? "Scan devices" : "Auto-connect";
    public GlideBridgeHostPlatform HostPlatform { get; }
    public int SignalPercent { get; }

    public GlideQuickConnectTargetViewModel(
        DiscoveredHotspotNetwork? wifiNetwork,
        DiscoveredBleGlideHotspot? bleHost,
        WifiCapabilityProfile? adapterCapability = null)
    {
        if (wifiNetwork == null && bleHost == null)
        {
            throw new ArgumentException("At least one of wifiNetwork or bleHost must be provided.");
        }

        WifiNetwork = wifiNetwork;
        BleHost = bleHost;
        IsConnected = wifiNetwork?.IsConnected == true;

        HostPlatform = bleHost?.HostPlatform ??
            (wifiNetwork?.Kind is DiscoveredHotspotKind.GlidePhoneBridge
                or DiscoveredHotspotKind.AndroidLocalHotspot
                or DiscoveredHotspotKind.GlideWifiDirect
                ? GlideBridgeHostPlatform.Phone
                : GlideBridgeHostPlatform.Desktop);

        // Prefer the friendly BLE sender name over truncated SSID slugs when available.
        DisplayName = !string.IsNullOrWhiteSpace(bleHost?.DisplayName)
            ? bleHost.DisplayName
            : wifiNetwork!.DisplayLabel;

        Key = wifiNetwork != null
            ? $"wifi:{wifiNetwork.Ssid}"
            : $"ble:{bleHost!.Id}";

        if (wifiNetwork?.Kind == DiscoveredHotspotKind.AndroidLocalHotspot && bleHost == null)
        {
            BadgeText = "Android App Hotspot · Password fallback";
        }
        else
        {
            BadgeText = HostPlatform == GlideBridgeHostPlatform.Phone
                ? "Glide Phone Hotspot · Auto-connect"
                : "Glide PC Hotspot · Auto-connect";
        }

        if (wifiNetwork != null)
        {
            WifiLinkAssessment assessment = WifiTechnologyAdvisor.AssessCandidate(
                band: wifiNetwork.Band,
                radioType: wifiNetwork.RadioType,
                signalPercent: wifiNetwork.SignalPercent,
                hasStrong5GhzAlternative: false,
                adapterCapability: adapterCapability);
            SuitabilityBadge = assessment.SuitabilityBadge;
            SuitabilityGuidance = assessment.SuitabilityGuidance;
            SignalPercent = wifiNetwork.SignalPercent;

            string gen = WifiTechnologyAdvisor.FormatShortGenerationLabel(assessment.ActiveGeneration);
            var parts = new List<string>(5) { $"{wifiNetwork.SignalPercent}%" };
            if (!string.IsNullOrWhiteSpace(wifiNetwork.Band)) parts.Add(wifiNetwork.Band);
            if (!string.IsNullOrWhiteSpace(gen)) parts.Add(gen);
            if (bleHost != null) parts.Add("Instant BLE");
            parts.Add(bleHost == null && !wifiNetwork.IsDirectBridge
                ? "Password fallback if needed"
                : "No password needed");
            DetailsText = string.Join(" · ", parts);
        }
        else
        {
            bool hasValidRssi = bleHost!.Rssi is > -100 and < 0;
            SignalPercent = hasValidRssi ? Math.Clamp((bleHost.Rssi + 100) * 2, 1, 100) : 80;
            string nearbyPrefix = hasValidRssi ? $"Nearby ({SignalPercent}%)" : "Nearby";
            SuitabilityBadge = string.Empty;
            SuitabilityGuidance = string.Empty;
            DetailsText = bleHost.HasGattInvitation
                ? $"{nearbyPrefix} · Instant Bluetooth + Wi-Fi · No password needed"
                : $"{nearbyPrefix} · Auto-connect Wi-Fi · No password needed";
        }
    }
}
