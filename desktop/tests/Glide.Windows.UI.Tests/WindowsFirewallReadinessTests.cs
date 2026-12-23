using Glide.Core.Pairing;
using Glide.Desktop.Network;
using Glide.Windows.UI.Services;

namespace Glide.Windows.UI.Tests;

public sealed class WindowsFirewallReadinessTests
{
    private const string Exe = @"C:\Program Files\Glide\Glide.exe";

    [Fact]
    public void EvaluateRules_MissingPublicProfileOrBeaconPort_ReportsNotReady()
    {
        FirewallRuleSnapshot[] rules =
        [
            new("Glide TCP", Exe, true, WindowsFirewallReadiness.NetFwRuleDirIn, WindowsFirewallReadiness.NetFwActionAllow, WindowsFirewallReadiness.NetFwIpProtocolTcp, "42424", WindowsFirewallReadiness.NetFwProfile2Private),
            new("Glide mDNS", Exe, true, WindowsFirewallReadiness.NetFwRuleDirIn, WindowsFirewallReadiness.NetFwActionAllow, WindowsFirewallReadiness.NetFwIpProtocolUdp, "5353", WindowsFirewallReadiness.NetFwProfile2Private)
        ];

        BridgeFirewallStatus status = WindowsFirewallReadiness.EvaluateRules(rules, Exe, isPackagedApp: false);
        Assert.False(status.IsReady);
        Assert.False(status.IsPublicProfileCovered);
        Assert.False(status.IsBeaconPortCovered);
        Assert.False(status.IsTransferPortCovered);
        Assert.True(status.CanRepairInApp);
    }

    [Fact]
    public void EvaluateRules_ValidPrivateAndPublicRules_ReportsReady()
    {
        FirewallRuleSnapshot[] rules =
        [
            new("Glide TCP", Exe, true, WindowsFirewallReadiness.NetFwRuleDirIn, WindowsFirewallReadiness.NetFwActionAllow, WindowsFirewallReadiness.NetFwIpProtocolTcp, "42424", WindowsFirewallReadiness.RequiredProfileMask),
            new("Glide Beacon", Exe, true, WindowsFirewallReadiness.NetFwRuleDirIn, WindowsFirewallReadiness.NetFwActionAllow, WindowsFirewallReadiness.NetFwIpProtocolUdp, "45848", WindowsFirewallReadiness.RequiredProfileMask),
            // Disabled rule for wrong exe must not interfere.
            new("Other", @"C:\Other\App.exe", false, WindowsFirewallReadiness.NetFwRuleDirIn, WindowsFirewallReadiness.NetFwActionAllow, WindowsFirewallReadiness.NetFwIpProtocolAny, "*", WindowsFirewallReadiness.RequiredProfileMask)
        ];

        BridgeFirewallStatus status = WindowsFirewallReadiness.EvaluateRules(rules, Exe, isPackagedApp: false);
        Assert.True(status.IsReady);
        Assert.True(status.IsPublicProfileCovered);
        Assert.True(status.IsBeaconPortCovered);
        Assert.True(status.IsTransferPortCovered);
    }

    [Theory]
    [InlineData(2412000, "2.4 GHz", 1)]
    [InlineData(2437000, "2.4 GHz", 6)]
    [InlineData(2484000, "2.4 GHz", 14)]
    [InlineData(5180000, "5 GHz", 36)]
    [InlineData(5745000, "5 GHz", 149)]
    [InlineData(5955000, "6 GHz", 1)]
    public void FrequencyKhzToBandAndChannel_MapsStandardWifiChannels(int freqKhz, string expectedBand, int expectedChannel)
    {
        (string band, int ch) = WindowsWiFiAdapterJoinEngine.FrequencyKhzToBandAndChannel(freqKhz);
        Assert.Equal(expectedBand, band);
        Assert.Equal(expectedChannel, ch);
    }

    [Theory]
    [InlineData("DisabledByGroupPolicy", DirectBridgeFailureCode.HotspotDisabledByPolicy)]
    [InlineData("DisabledByHardwareLimitation", DirectBridgeFailureCode.HotspotUnsupportedByHardware)]
    [InlineData("DisabledByOperator", DirectBridgeFailureCode.HotspotDisabledByPolicy)]
    [InlineData("DisabledByRequiredAppNotInstalled", DirectBridgeFailureCode.HelperUnavailable)]
    public void MapTetheringCapability_ReturnsTypedFailure(string cap, DirectBridgeFailureCode expectedCode)
    {
        DirectBridgeFailure fail = WindowsTetheringHostEngine.MapTetheringCapability(cap);
        Assert.Equal(expectedCode, fail.Code);
        Assert.NotNull(fail.Fix);
    }

    [Theory]
    [InlineData("WiFiDeviceOff", DirectBridgeFailureCode.WifiRadioOff)]
    [InlineData("BandInterference", DirectBridgeFailureCode.BandUnsupported)]
    [InlineData("EntitlementCheckFailure", DirectBridgeFailureCode.HotspotDisabledByPolicy)]
    public void MapTetheringOperationResult_ReturnsTypedFailure(string status, DirectBridgeFailureCode expectedCode)
    {
        DirectBridgeFailure fail = WindowsTetheringHostEngine.MapTetheringOperationResult(status, "detail");
        Assert.Equal(expectedCode, fail.Code);
    }

    [Theory]
    [InlineData("InvalidCredential", DirectBridgeFailureCode.WrongCredential)]
    [InlineData("NetworkNotAvailable", DirectBridgeFailureCode.BridgeNotFound)]
    [InlineData("Timeout", DirectBridgeFailureCode.AssociationTimeout)]
    [InlineData("AccessRevoked", DirectBridgeFailureCode.LocationConsentRequired)]
    public void MapWifiConnectionStatus_ReturnsTypedFailure(string status, DirectBridgeFailureCode expectedCode)
    {
        DirectBridgeFailure fail = WindowsWiFiAdapterJoinEngine.MapWifiConnectionStatus(status, "GLIDE-BR1-1234-HOST");
        Assert.Equal(expectedCode, fail.Code);
    }
}
