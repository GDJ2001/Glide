namespace Glide.Core.Discovery;

public enum WifiGeneration
{
    Unknown = 0,
    Legacy = 1,
    Wifi4 = 2,
    Wifi5 = 3,
    Wifi6 = 4,
    Wifi6E = 5,
    Wifi7 = 6
}

public enum LinkSuitability
{
    RecommendedMaxSpeed = 0,
    GoodForLongRange = 1,
    Acceptable = 2,
    NotRecommended = 3
}

public sealed record WifiCapabilityProfile(
    WifiGeneration MaxGeneration,
    bool Supports5Ghz,
    bool Supports6Ghz,
    bool SupportsDualBand);

public sealed record WifiLinkAssessment(
    WifiGeneration ActiveGeneration,
    string ActiveGenerationLabel,
    string AdapterCapabilityLabel,
    LinkSuitability Suitability,
    string SuitabilityBadge,
    string SuitabilityGuidance,
    bool IsPeerTierLimited)
{
    public string FormatCompactSummary(string? band = null, int rateMbps = 0)
    {
        var parts = new List<string>(3);
        if (ActiveGeneration != WifiGeneration.Unknown)
        {
            parts.Add(ActiveGenerationLabel);
        }
        if (!string.IsNullOrWhiteSpace(band) && !string.Equals(band, "Auto", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add(band.Trim());
        }
        if (rateMbps > 0)
        {
            parts.Add($"{rateMbps} Mbps link");
        }
        return parts.Count > 0 ? string.Join(" · ", parts) : AdapterCapabilityLabel;
    }
}

/// <summary>
/// Pure, zero-dependency classifier mapping IEEE 802.11 PHY standards, frequency bands,
/// negotiated link rates, and RSSI into user-facing Wi-Fi generation labels
/// (Wi-Fi 4/5/6/6E/7), peer-tier mismatch explanations, and suitability guidance.
/// </summary>
public static class WifiTechnologyAdvisor
{
    public static WifiGeneration ParseGeneration(string? radioType, string? band = null)
    {
        string radio = radioType?.Trim() ?? string.Empty;
        string normalizedBand = band?.Trim() ?? string.Empty;

        if (radio.Contains("802.11be", StringComparison.OrdinalIgnoreCase) ||
            radio.Contains("EHT", StringComparison.OrdinalIgnoreCase) ||
            radio.Contains("Wi-Fi 7", StringComparison.OrdinalIgnoreCase))
        {
            return WifiGeneration.Wifi7;
        }

        if (radio.Contains("802.11ax", StringComparison.OrdinalIgnoreCase) ||
            radio.Contains("HE", StringComparison.OrdinalIgnoreCase) ||
            radio.Contains("Wi-Fi 6", StringComparison.OrdinalIgnoreCase))
        {
            if (normalizedBand.Contains("6 GHz", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalizedBand, "6", StringComparison.Ordinal) ||
                radio.Contains("6E", StringComparison.OrdinalIgnoreCase))
            {
                return WifiGeneration.Wifi6E;
            }
            return WifiGeneration.Wifi6;
        }

        if (radio.Contains("802.11ac", StringComparison.OrdinalIgnoreCase) ||
            radio.Contains("VHT", StringComparison.OrdinalIgnoreCase) ||
            radio.Contains("Wi-Fi 5", StringComparison.OrdinalIgnoreCase))
        {
            return WifiGeneration.Wifi5;
        }

        if (radio.Contains("802.11n", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(radio, "HT", StringComparison.OrdinalIgnoreCase) ||
            radio.Contains("Wi-Fi 4", StringComparison.OrdinalIgnoreCase))
        {
            return WifiGeneration.Wifi4;
        }

        if (radio.Contains("802.11a", StringComparison.OrdinalIgnoreCase) ||
            radio.Contains("802.11b", StringComparison.OrdinalIgnoreCase) ||
            radio.Contains("802.11g", StringComparison.OrdinalIgnoreCase) ||
            radio.Contains("OFDM", StringComparison.OrdinalIgnoreCase) ||
            radio.Contains("ERP", StringComparison.OrdinalIgnoreCase) ||
            radio.Contains("DSSS", StringComparison.OrdinalIgnoreCase))
        {
            return WifiGeneration.Legacy;
        }

        return WifiGeneration.Unknown;
    }

    public static string FormatGenerationLabel(WifiGeneration generation) => generation switch
    {
        WifiGeneration.Wifi7 => "Wi-Fi 7 (802.11be)",
        WifiGeneration.Wifi6E => "Wi-Fi 6E (6 GHz)",
        WifiGeneration.Wifi6 => "Wi-Fi 6 (802.11ax)",
        WifiGeneration.Wifi5 => "Wi-Fi 5 (802.11ac)",
        WifiGeneration.Wifi4 => "Wi-Fi 4 (802.11n)",
        WifiGeneration.Legacy => "Legacy Wi-Fi (802.11a/b/g)",
        _ => "Wi-Fi"
    };

    public static string FormatShortGenerationLabel(WifiGeneration generation) => generation switch
    {
        WifiGeneration.Wifi7 => "Wi-Fi 7",
        WifiGeneration.Wifi6E => "Wi-Fi 6E",
        WifiGeneration.Wifi6 => "Wi-Fi 6",
        WifiGeneration.Wifi5 => "Wi-Fi 5",
        WifiGeneration.Wifi4 => "Wi-Fi 4",
        WifiGeneration.Legacy => "Legacy",
        _ => string.Empty
    };

    public static string FormatCapabilityLabel(WifiCapabilityProfile? capability)
    {
        if (capability is null || capability.MaxGeneration == WifiGeneration.Unknown)
        {
            return "Wi-Fi capability unavailable";
        }

        var bands = new List<string>(3);
        if (capability.SupportsDualBand || !capability.Supports5Ghz)
        {
            bands.Add("2.4 GHz");
        }
        if (capability.Supports5Ghz)
        {
            bands.Add("5 GHz");
        }
        if (capability.Supports6Ghz)
        {
            bands.Add("6 GHz");
        }

        string gen = FormatGenerationLabel(capability.MaxGeneration);
        return bands.Count > 0 ? $"{gen} · {string.Join(" / ", bands)}" : gen;
    }

    public static WifiLinkAssessment Assess(
        string? band,
        string? radioType,
        int rssiDbm,
        int rxRateMbps,
        int txRateMbps,
        WifiCapabilityProfile? adapterCapability,
        bool hasStrong5GhzAlternative = false)
    {
        WifiGeneration activeGen = ParseGeneration(radioType, band);
        string activeLabel = FormatGenerationLabel(activeGen);
        string capLabel = FormatCapabilityLabel(adapterCapability);
        bool isHighBand = IsHighFrequencyBand(band);
        int effectiveRssi = rssiDbm < 0 ? rssiDbm : -60;
        int linkRateMbps = Math.Max(rxRateMbps, txRateMbps);

        bool isPeerTierLimited = adapterCapability != null &&
                                 adapterCapability.MaxGeneration > WifiGeneration.Unknown &&
                                 activeGen > WifiGeneration.Unknown &&
                                 activeGen < adapterCapability.MaxGeneration;

        (LinkSuitability suitability, string badge, string guidance) = EvaluateSuitability(
            activeGen,
            isHighBand,
            effectiveRssi,
            linkRateMbps,
            hasStrong5GhzAlternative);

        if (isPeerTierLimited && adapterCapability != null)
        {
            string maxShort = FormatShortGenerationLabel(adapterCapability.MaxGeneration);
            string activeShort = FormatShortGenerationLabel(activeGen);
            string rateHint = linkRateMbps > 0 ? $" ({linkRateMbps} Mbps)" : string.Empty;
            string tierNote = $"This device supports {maxShort}, currently linked at {activeShort}{rateHint} — speed is limited by the connected device or router.";
            guidance = string.IsNullOrWhiteSpace(guidance) ? tierNote : $"{tierNote} {guidance}";
        }

        return new WifiLinkAssessment(
            ActiveGeneration: activeGen,
            ActiveGenerationLabel: activeLabel,
            AdapterCapabilityLabel: capLabel,
            Suitability: suitability,
            SuitabilityBadge: badge,
            SuitabilityGuidance: guidance,
            IsPeerTierLimited: isPeerTierLimited);
    }

    public static WifiLinkAssessment AssessCandidate(
        string? band,
        string? radioType,
        int signalPercent,
        bool hasStrong5GhzAlternative,
        WifiCapabilityProfile? adapterCapability = null)
    {
        int rssi = EstimateRssiFromSignal(signalPercent);
        return Assess(
            band: band,
            radioType: radioType,
            rssiDbm: rssi,
            rxRateMbps: 0,
            txRateMbps: 0,
            adapterCapability: adapterCapability,
            hasStrong5GhzAlternative: hasStrong5GhzAlternative);
    }

    public static bool IsHighFrequencyBand(string? band)
    {
        if (string.IsNullOrWhiteSpace(band)) return false;
        return band.Contains("5", StringComparison.Ordinal) ||
               band.Contains("6", StringComparison.Ordinal);
    }

    public static int EstimateRssiFromSignal(int signalPercent) =>
        (int)Math.Round((0.5 * Math.Clamp(signalPercent, 0, 100)) - 100.0);

    private static (LinkSuitability Suitability, string Badge, string Guidance) EvaluateSuitability(
        WifiGeneration activeGen,
        bool isHighBand,
        int rssiDbm,
        int linkRateMbps,
        bool hasStrong5GhzAlternative)
    {
        if (activeGen == WifiGeneration.Legacy)
        {
            return (
                LinkSuitability.NotRecommended,
                "Not recommended · Legacy link",
                "Legacy 802.11a/b/g Wi-Fi is very slow for large transfers. Switch to a Wi-Fi 5/6 5 GHz link.");
        }

        if (rssiDbm < -82)
        {
            return (
                LinkSuitability.NotRecommended,
                "Not recommended · Weak signal",
                "Signal is very weak. Move the devices closer together or use 2.4 GHz for better range through walls.");
        }

        if (isHighBand && activeGen is WifiGeneration.Wifi5 or WifiGeneration.Wifi6 or WifiGeneration.Wifi6E or WifiGeneration.Wifi7 or WifiGeneration.Unknown)
        {
            if (rssiDbm >= -72)
            {
                return (
                    LinkSuitability.RecommendedMaxSpeed,
                    "Recommended · Short-range max speed",
                    linkRateMbps > 0 && linkRateMbps < 150
                        ? "5 GHz band is ideal for short range, though the negotiated link rate is low — move closer or check for interference."
                        : "Best choice for fast, stable transfers when devices are in the same room.");
            }

            if (rssiDbm >= -78)
            {
                return (
                    LinkSuitability.Acceptable,
                    "Acceptable · Moderate 5 GHz signal",
                    "Speeds are good nearby; move closer if you notice fluctuations, or switch to 2.4 GHz through multiple walls.");
            }

            return (
                LinkSuitability.NotRecommended,
                "Not recommended · Weak 5 GHz signal",
                "5 GHz signal is dropping sharply at this distance. Move closer or switch to 2.4 GHz for long-range stability.");
        }

        // 2.4 GHz link
        if (hasStrong5GhzAlternative)
        {
            return (
                LinkSuitability.NotRecommended,
                "Not recommended · Use 5 GHz instead",
                "A strong 5 GHz network is available and is significantly faster and less congested than 2.4 GHz.");
        }

        if (rssiDbm >= -78)
        {
            return (
                LinkSuitability.GoodForLongRange,
                "Good for long range / through walls",
                "2.4 GHz reaches farther through walls, though peak transfer speeds are lower than 5 GHz.");
        }

        return (
            LinkSuitability.NotRecommended,
            "Not recommended · Weak 2.4 GHz signal",
            "Signal is too weak for reliable speed. Bring devices closer together.");
    }
}
