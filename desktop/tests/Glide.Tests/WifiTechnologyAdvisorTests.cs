using Glide.Core.Discovery;

namespace Glide.Tests;

public sealed class WifiTechnologyAdvisorTests
{
    [Theory]
    [InlineData("802.11be", "5 GHz", WifiGeneration.Wifi7)]
    [InlineData("802.11ax", "6 GHz", WifiGeneration.Wifi6E)]
    [InlineData("802.11ax", "5 GHz", WifiGeneration.Wifi6)]
    [InlineData("802.11ac", "5 GHz", WifiGeneration.Wifi5)]
    [InlineData("802.11n", "2.4 GHz", WifiGeneration.Wifi4)]
    [InlineData("802.11g", "2.4 GHz", WifiGeneration.Legacy)]
    [InlineData("", "5 GHz", WifiGeneration.Unknown)]
    public void ParseGeneration_MapsAllStandardPhyStrings(string radio, string band, WifiGeneration expected)
    {
        Assert.Equal(expected, WifiTechnologyAdvisor.ParseGeneration(radio, band));
    }

    [Fact]
    public void Assess_ExplainsPeerTierMismatchWhenWifi6AdapterLinksAtWifi5()
    {
        var cap = new WifiCapabilityProfile(WifiGeneration.Wifi6, Supports5Ghz: true, Supports6Ghz: false, SupportsDualBand: true);
        WifiLinkAssessment result = WifiTechnologyAdvisor.Assess(
            band: "5 GHz",
            radioType: "802.11ac",
            rssiDbm: -62,
            rxRateMbps: 866,
            txRateMbps: 866,
            adapterCapability: cap);

        Assert.Equal(WifiGeneration.Wifi5, result.ActiveGeneration);
        Assert.True(result.IsPeerTierLimited);
        Assert.Equal(LinkSuitability.RecommendedMaxSpeed, result.Suitability);
        Assert.Equal("Recommended · Short-range max speed", result.SuitabilityBadge);
        Assert.Contains("Wi-Fi 6", result.SuitabilityGuidance);
        Assert.Contains("Wi-Fi 5", result.SuitabilityGuidance);
        Assert.Contains("866 Mbps", result.SuitabilityGuidance);
    }

    [Fact]
    public void AssessCandidate_Flags24GhzNotRecommendedWhenStrong5GhzAvailable()
    {
        WifiLinkAssessment withAlt = WifiTechnologyAdvisor.AssessCandidate(
            band: "2.4 GHz",
            radioType: "802.11ax",
            signalPercent: 86,
            hasStrong5GhzAlternative: true);
        Assert.Equal(LinkSuitability.NotRecommended, withAlt.Suitability);
        Assert.Contains("Use 5 GHz instead", withAlt.SuitabilityBadge);

        WifiLinkAssessment alone = WifiTechnologyAdvisor.AssessCandidate(
            band: "2.4 GHz",
            radioType: "802.11n",
            signalPercent: 68,
            hasStrong5GhzAlternative: false);
        Assert.Equal(LinkSuitability.GoodForLongRange, alone.Suitability);
        Assert.Contains("long range", alone.SuitabilityBadge, StringComparison.OrdinalIgnoreCase);

        WifiLinkAssessment weak = WifiTechnologyAdvisor.AssessCandidate(
            band: "5 GHz",
            radioType: "802.11ax",
            signalPercent: 28,
            hasStrong5GhzAlternative: false);
        Assert.Equal(LinkSuitability.NotRecommended, weak.Suitability);
    }
}
