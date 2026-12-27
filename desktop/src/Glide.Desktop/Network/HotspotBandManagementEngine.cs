using Glide.Core.Discovery;
using Glide.Core.Pairing;

namespace Glide.Desktop.Network;

public enum HotspotTransportTier
{
    LongRange24Ghz,
    Standard5Ghz,
    UltraMultiGigOr5Ghz
}

public sealed record HotspotActiveLinkTelemetry(
    string? Ssid,
    string Band,
    int Channel,
    string RadioType,
    int SignalPercent,
    int RssiDbm,
    int RxRateMbps,
    int TxRateMbps,
    bool IsMloOrDualLink = false,
    int ActiveWifiAdapterCount = 1,
    string? SecondaryBand = null);

public sealed record HotspotBandScoreResult(
    int Score,
    double EstimatedGoodputMbps,
    HotspotTransportTier Tier,
    string BandSummaryLabel,
    string QualityRating,
    bool RecommendLongRange24GhzFallback);

public sealed record BridgeBandOption(
    HotspotBandPreference Preference,
    string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// Evaluates RF &amp; PHY link quality on a 0–100 scale to drive 5 GHz-first hotspot selection,
/// multi-link / dual-adapter prioritization, anti-flap long-distance 2.4 GHz fallback,
/// and score-driven TCP/pipeline processor tuning.
/// </summary>
public static class HotspotBandScorer
{
    public const int LongRangeDownshiftScoreThreshold = 24;
    public const int LongRangeRssiThresholdDbm = -83;
    public const int RequiredConsecutiveDegradedSamples = 4;

    public static HotspotBandScoreResult EvaluateScanCandidate(DiscoveredHotspotNetwork network)
    {
        ArgumentNullException.ThrowIfNull(network);

        int signal = Math.Clamp(network.SignalPercent, 0, 100);
        int rssi = EstimateRssiFromSignal(signal);
        string band = NormalizeBand(network.Band, network.Channel);
        string radio = network.RadioType?.Trim() ?? string.Empty;
        bool isMlo = IsWifi7Mlo(radio);
        double capacityMbps = EstimateBaselineCapacityMbps(band, radio);

        return ComputeScore(
            band: band,
            secondaryBand: null,
            channel: network.Channel,
            radioType: radio,
            signalPercent: signal,
            rssiDbm: rssi,
            capacityMbps: capacityMbps,
            isMloOrDualLink: isMlo);
    }

    public static bool HasMeasuredSignal(HotspotActiveLinkTelemetry? telemetry) =>
        telemetry is not null && (telemetry.SignalPercent > 0 || telemetry.RssiDbm < 0);

    public static HotspotBandScoreResult EvaluateActiveLink(HotspotActiveLinkTelemetry telemetry)
    {
        ArgumentNullException.ThrowIfNull(telemetry);

        bool hasMeasuredSignal = HasMeasuredSignal(telemetry);
        int signal = !hasMeasuredSignal
            ? 80
            : telemetry.SignalPercent > 0
                ? Math.Clamp(telemetry.SignalPercent, 0, 100)
                : Math.Clamp(2 * (telemetry.RssiDbm + 100), 0, 100);
        int rssi = !hasMeasuredSignal
            ? -60
            : telemetry.RssiDbm < 0
                ? telemetry.RssiDbm
                : EstimateRssiFromSignal(signal);
        string band = NormalizeBand(telemetry.Band, telemetry.Channel);
        string radio = telemetry.RadioType?.Trim() ?? string.Empty;
        bool isMloOrDual = telemetry.IsMloOrDualLink || IsWifi7Mlo(radio);

        double capacityMbps;
        if (telemetry.RxRateMbps > 0 && telemetry.TxRateMbps > 0)
        {
            int minRate = Math.Min(telemetry.RxRateMbps, telemetry.TxRateMbps);
            int maxRate = Math.Max(telemetry.RxRateMbps, telemetry.TxRateMbps);
            capacityMbps = (0.65 * minRate) + (0.35 * maxRate);
        }
        else if (telemetry.RxRateMbps > 0 || telemetry.TxRateMbps > 0)
        {
            capacityMbps = Math.Max(telemetry.RxRateMbps, telemetry.TxRateMbps);
        }
        else
        {
            capacityMbps = EstimateBaselineCapacityMbps(band, radio);
        }

        return ComputeScore(
            band: band,
            secondaryBand: telemetry.SecondaryBand,
            channel: telemetry.Channel,
            radioType: radio,
            signalPercent: signal,
            rssiDbm: rssi,
            capacityMbps: capacityMbps,
            isMloOrDualLink: isMloOrDual,
            hasMeasuredSignal: hasMeasuredSignal);
    }

    public static DiscoveredHotspotNetwork? CompareAndSelectBestCandidate(
        IEnumerable<DiscoveredHotspotNetwork> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        return candidates
            .Where(static c => c is not null)
            .OrderByDescending(static c => EvaluateScanCandidate(c).Score)
            .ThenByDescending(static c => c.IsDirectBridge)
            .ThenByDescending(static c => c.SignalPercent)
            .ThenBy(static c => c.Ssid, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    public static bool ShouldDownshiftTo24Ghz(
        IReadOnlyList<HotspotBandScoreResult> recentSamples,
        bool isTransferBusy,
        bool alreadyDownshiftedThisSession)
    {
        if (isTransferBusy || alreadyDownshiftedThisSession || recentSamples is null)
        {
            return false;
        }

        if (recentSamples.Count < RequiredConsecutiveDegradedSamples)
        {
            return false;
        }

        int start = recentSamples.Count - RequiredConsecutiveDegradedSamples;
        for (int i = start; i < recentSamples.Count; i++)
        {
            HotspotBandScoreResult sample = recentSamples[i];
            if (!sample.RecommendLongRange24GhzFallback ||
                sample.Score >= LongRangeDownshiftScoreThreshold)
            {
                return false;
            }
        }

        return true;
    }

    public static WifiLinkAssessment AssessLink(
        HotspotActiveLinkTelemetry? telemetry,
        WifiCapabilityProfile? adapterCapability = null)
    {
        if (telemetry is null)
        {
            return new WifiLinkAssessment(
                WifiGeneration.Unknown,
                "Wi-Fi",
                WifiTechnologyAdvisor.FormatCapabilityLabel(adapterCapability),
                LinkSuitability.Acceptable,
                "Checking Wi-Fi link",
                "Connect to a router or start Hotspot Share to inspect your active link speed.",
                IsPeerTierLimited: false);
        }

        return WifiTechnologyAdvisor.Assess(
            band: telemetry.Band,
            radioType: telemetry.RadioType,
            rssiDbm: telemetry.RssiDbm,
            rxRateMbps: telemetry.RxRateMbps,
            txRateMbps: telemetry.TxRateMbps,
            adapterCapability: adapterCapability);
    }

    public static bool IsHighFrequencyBand(string? band)
    {
        if (string.IsNullOrWhiteSpace(band)) return false;
        return band.Contains("5", StringComparison.Ordinal) ||
               band.Contains("6", StringComparison.Ordinal);
    }

    private static HotspotBandScoreResult ComputeScore(
        string band,
        string? secondaryBand,
        int channel,
        string radioType,
        int signalPercent,
        int rssiDbm,
        double capacityMbps,
        bool isMloOrDualLink,
        bool hasMeasuredSignal = true)
    {
        bool isHighBand = IsHighFrequencyBand(band);
        double stability = ComputeStabilityFactor(isHighBand, signalPercent, rssiDbm);
        double estimatedGoodput = Math.Round(capacityMbps * stability, 1);

        int bandBonus = 0;
        if (isMloOrDualLink)
        {
            bandBonus = 16;
        }
        else if (isHighBand && rssiDbm >= -78)
        {
            bandBonus = 10;
        }

        int cliffPenalty = hasMeasuredSignal && !isMloOrDualLink && isHighBand && rssiDbm <= LongRangeRssiThresholdDbm
            ? 22
            : 0;

        double rawScore = (19.0 * Math.Log(1.0 + (estimatedGoodput / 14.0))) + bandBonus - cliffPenalty;
        int score = Math.Clamp((int)Math.Round(rawScore), 0, 100);

        bool recommendFallback = hasMeasuredSignal &&
                                 !isMloOrDualLink &&
                                 isHighBand &&
                                 (score < LongRangeDownshiftScoreThreshold || rssiDbm <= LongRangeRssiThresholdDbm);

        HotspotTransportTier tier = isMloOrDualLink || (!recommendFallback && (score >= 80 || capacityMbps >= 600))
            ? HotspotTransportTier.UltraMultiGigOr5Ghz
            : score >= 50
                ? HotspotTransportTier.Standard5Ghz
                : HotspotTransportTier.LongRange24Ghz;

        string quality = isMloOrDualLink && score >= 85
            ? "Ultra"
            : recommendFallback
                ? "Weak — Fallback Recommended"
                : score >= 80
                    ? "Optimal"
                    : score >= 60
                        ? "Good"
                        : isHighBand
                            ? "Fair"
                            : "Long-Range";

        string summaryLabel = FormatBandSummaryLabel(band, secondaryBand, channel, radioType, isMloOrDualLink);

        return new HotspotBandScoreResult(
            Score: score,
            EstimatedGoodputMbps: estimatedGoodput,
            Tier: tier,
            BandSummaryLabel: summaryLabel,
            QualityRating: quality,
            RecommendLongRange24GhzFallback: recommendFallback);
    }

    private static double ComputeStabilityFactor(bool isHighBand, int signalPercent, int rssiDbm)
    {
        if (isHighBand)
        {
            if (rssiDbm >= -65)
            {
                return 0.90 + (0.10 * Math.Clamp((signalPercent - 70.0) / 30.0, 0.0, 1.0));
            }
            if (rssiDbm >= -75)
            {
                // Keep 5 GHz links at -66..-75 dBm (e.g. -72 dBm) comfortably above downshift
                // threshold (~65-70/100 on Wi-Fi 6) instead of falsely collapsing to 2.4 GHz.
                return 0.65 + (0.25 * Math.Clamp((rssiDbm + 75.0) / 10.0, 0.0, 1.0));
            }
            if (rssiDbm >= -78)
            {
                return 0.50 + (0.15 * Math.Clamp((rssiDbm + 78.0) / 3.0, 0.0, 1.0));
            }
            if (rssiDbm >= LongRangeRssiThresholdDbm)
            {
                return 0.18 + (0.32 * Math.Clamp((rssiDbm - LongRangeRssiThresholdDbm) / (double)(-78 - LongRangeRssiThresholdDbm), 0.0, 1.0));
            }
            return 0.04 + (0.14 * Math.Clamp((signalPercent - 10.0) / 22.0, 0.0, 1.0));
        }

        if (rssiDbm >= -70)
        {
            return 0.80 + (0.15 * Math.Clamp((signalPercent - 60.0) / 40.0, 0.0, 1.0));
        }
        if (rssiDbm >= -85)
        {
            return 0.45 + (0.35 * Math.Clamp((signalPercent - 30.0) / 30.0, 0.0, 1.0));
        }
        return 0.12 + (0.33 * Math.Clamp((signalPercent - 8.0) / 22.0, 0.0, 1.0));
    }

    private static double EstimateBaselineCapacityMbps(string band, string radioType)
    {
        bool isBe = radioType.Contains("802.11be", StringComparison.OrdinalIgnoreCase);
        bool isAx = radioType.Contains("802.11ax", StringComparison.OrdinalIgnoreCase);
        bool isAc = radioType.Contains("802.11ac", StringComparison.OrdinalIgnoreCase);
        bool isN = radioType.Contains("802.11n", StringComparison.OrdinalIgnoreCase);

        if (band.Contains("6", StringComparison.Ordinal))
        {
            return isBe ? 1800 : 1200;
        }
        if (band.Contains("5", StringComparison.Ordinal))
        {
            if (isBe) return 1400;
            if (isAx) return 960;
            if (isAc) return 650;
            if (isN) return 270;
            return 540;
        }

        if (isBe || isAx) return 220;
        return 130;
    }

    private static int EstimateRssiFromSignal(int signalPercent) =>
        (int)Math.Round((0.5 * Math.Clamp(signalPercent, 0, 100)) - 100.0);

    private static bool IsWifi7Mlo(string radioType) =>
        radioType.Contains("802.11be", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeBand(string? band, int channel)
    {
        if (!string.IsNullOrWhiteSpace(band))
        {
            string trimmed = band.Trim();
            if (trimmed.Contains("5", StringComparison.Ordinal) && trimmed.Contains("2.4", StringComparison.Ordinal))
            {
                return "5 GHz + 2.4 GHz";
            }
            if (trimmed.Contains("6", StringComparison.Ordinal)) return "6 GHz";
            if (trimmed.Contains("5", StringComparison.Ordinal)) return "5 GHz";
            if (trimmed.Contains("2.4", StringComparison.Ordinal)) return "2.4 GHz";
            return trimmed;
        }

        if (channel >= 36) return "5 GHz";
        if (channel is >= 1 and <= 14) return "2.4 GHz";
        return "2.4 GHz";
    }

    private static string FormatBandSummaryLabel(
        string band,
        string? secondaryBand,
        int channel,
        string radioType,
        bool isMloOrDualLink)
    {
        if (isMloOrDualLink)
        {
            if (!string.IsNullOrWhiteSpace(secondaryBand))
            {
                return $"Dual-Band Parallel ({band} + {secondaryBand})";
            }
            if (band.Contains("+", StringComparison.Ordinal))
            {
                return $"Dual-Band Parallel ({band})";
            }
            if (IsWifi7Mlo(radioType))
            {
                return "Dual-Band MLO (802.11be)";
            }
            return $"Dual-Band Parallel ({band})";
        }

        var details = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(radioType)) details.Add(radioType);
        if (channel > 0) details.Add($"Ch {channel}");
        return details.Count > 0 ? $"{band} ({string.Join(" · ", details)})" : band;
    }
}
