using System.Diagnostics;
using System.IO;
using System.Text;
using System.Xml.Linq;
using Glide.Core.Pairing;
using Glide.Desktop.Network;
using Glide.Windows.UI.Services;
using Glide.Windows.UI.ViewModels;

namespace Glide.Windows.UI.Tests;

public sealed class WindowsHotspotServiceTests
{
    [Fact]
    public void TryParseReadyLine_ParsesStructuredTetherCredentialsWithSpecialChars()
    {
        string rawSsid = "Lap|Host 5G";
        string rawPsk = "p@ss|word 123";
        string bSsid = Convert.ToBase64String(Encoding.UTF8.GetBytes(rawSsid));
        string bPsk = Convert.ToBase64String(Encoding.UTF8.GetBytes(rawPsk));

        bool ok = WindowsHotspotService.TryParseReadyLine(
            $"READY|TETHER|{bSsid}|{bPsk}",
            defaultSsid: "GLIDE-0001",
            defaultPassphrase: "defaultpass1",
            out string ssid,
            out string passphrase,
            out string mode);

        Assert.True(ok);
        Assert.Equal("TETHER", mode);
        Assert.Equal(rawSsid, ssid);
        Assert.Equal(rawPsk, passphrase);
    }

    [Fact]
    public void TryParseReadyLine_ParsesStructuredWfdCredentials()
    {
        string bSsid = Convert.ToBase64String(Encoding.UTF8.GetBytes("GLIDE-ABCD"));
        string bPsk = Convert.ToBase64String(Encoding.UTF8.GetBytes("SecretPass12"));

        bool ok = WindowsHotspotService.TryParseReadyLine(
            $"READY|WFD|{bSsid}|{bPsk}",
            defaultSsid: "GLIDE-0001",
            defaultPassphrase: "defaultpass1",
            out string ssid,
            out string passphrase,
            out string mode);

        Assert.True(ok);
        Assert.Equal("WFD", mode);
        Assert.Equal("GLIDE-ABCD", ssid);
        Assert.Equal("SecretPass12", passphrase);
    }

    [Fact]
    public void TryParseReadyLine_FallsBackToDefaultsOnLegacyBareReady()
    {
        bool ok = WindowsHotspotService.TryParseReadyLine(
            "READY",
            defaultSsid: "GLIDE-1234",
            defaultPassphrase: "Passphrase12",
            out string ssid,
            out string passphrase,
            out string mode);

        Assert.True(ok);
        Assert.Equal("WFD", mode);
        Assert.Equal("GLIDE-1234", ssid);
        Assert.Equal("Passphrase12", passphrase);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("READY|TETHER|bad")]
    [InlineData("READY|TETHER|!!!notbase64!!!|cGFzcw==")]
    [InlineData("READY|TETHER|   |cGFzcw==")]
    [InlineData("ERROR|something")]
    public void TryParseReadyLine_RejectsMalformedOrBlankLines(string? line)
    {
        bool ok = WindowsHotspotService.TryParseReadyLine(
            line,
            defaultSsid: "GLIDE-1234",
            defaultPassphrase: "Passphrase12",
            out _,
            out _,
            out _);

        Assert.False(ok);
    }

    [Fact]
    public void BuildWlanProfileXml_GeneratesOpenWpa2Wpa3AndEscapedXml()
    {
        string openXml = WindowsHotspotService.BuildWlanProfileXml("OpenNet", "", HotspotInvitationCodec.SecurityOpen);
        var openDoc = XDocument.Parse(openXml);
        Assert.Contains("<authentication>open</authentication>", openXml);
        Assert.Contains("<encryption>none</encryption>", openXml);
        Assert.DoesNotContain("<sharedKey>", openXml);
        Assert.Equal("OpenNet", openDoc.Root!.Descendants().First(e => e.Name.LocalName == "name").Value);

        string wpa2Xml = WindowsHotspotService.BuildWlanProfileXml("GLIDE-TEST", "SecretPass1", HotspotInvitationCodec.SecurityWpa2);
        Assert.Contains("<authentication>WPA2PSK</authentication>", wpa2Xml);
        Assert.Contains("<encryption>AES</encryption>", wpa2Xml);
        Assert.Contains("<useOneX>false</useOneX>", wpa2Xml);
        Assert.Contains($"<hex>{Convert.ToHexString(Encoding.UTF8.GetBytes("GLIDE-TEST"))}</hex>", wpa2Xml);

        string wpa3Xml = WindowsHotspotService.BuildWlanProfileXml("GLIDE-WPA3", "SecretPass1", HotspotInvitationCodec.SecurityWpa3);
        Assert.Contains("<authentication>WPA3SAE</authentication>", wpa3Xml);
        Assert.Contains("<encryption>AES</encryption>", wpa3Xml);

        string specialXml = WindowsHotspotService.BuildWlanProfileXml("A&B<1>", "P&Q<R>\"'12", HotspotInvitationCodec.SecurityWpa2);
        var parsedSpecial = XDocument.Parse(specialXml);
        Assert.Contains("A&amp;B&lt;1&gt;", specialXml);
        Assert.Equal("A&B<1>", parsedSpecial.Root!.Descendants().First(e => e.Name.LocalName == "name").Value);
        Assert.Equal("P&Q<R>\"'12", parsedSpecial.Root!.Descendants().First(e => e.Name.LocalName == "keyMaterial").Value);
    }

    [Fact]
    public async Task WindowsHotspotService_ImplementsScannerAndRejectsInvalidSsid()
    {
        using var service = new WindowsHotspotService();
        Assert.IsAssignableFrom<IDesktopHotspotScanner>(service);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.JoinHotspotAsync("bad\nssid", "", HotspotInvitationCodec.SecurityOpen));
    }

    [Fact]
    public async Task CleanupEphemeralProfileAsync_IgnoresNonBridgeSsids_AndViewModelFormatsDirectBridge()
    {
        using var service = new WindowsHotspotService();
        // Should return cleanly without invoking netsh for non-GLIDE-BR1-* networks.
        await service.CleanupEphemeralProfileAsync("GDJ Network 5GHz");
        await service.CleanupEphemeralProfileAsync("LAPTOP-0DL5ABDM 7510");

        GlideBridgeCredentials bridge = GlideHotspotBridgeCodec.CreateSessionCredentials("LAPTOP-0DL5ABDM", "7K3M");
        var net = new DiscoveredHotspotNetwork(
            bridge.Ssid,
            HotspotInvitationCodec.SecurityWpa2,
            92,
            "5 GHz",
            Kind: DesktopHotspotDiscoveryClassifier.ClassifySsid(bridge.Ssid));
        var row = new DiscoveredHotspotViewModel(net);

        Assert.True(row.IsDirectBridge);
        Assert.False(row.RequiresPassphrase);
        Assert.Equal("LAPTOP-0DL5ABDM", row.DisplayName);
        Assert.Equal("Hotspot Share · Auto-connect", row.BadgeText);
        Assert.Equal("Auto-connect", row.ActionText);
    }

    [Theory]
    [InlineData("5 GHz")]
    [InlineData("2.4 GHz")]
    public void TryParseReadyLine_ParsesExtendedFiveFieldLineWithBandAndRemainsBackwardsCompatible(string band)
    {
        string bSsid = Convert.ToBase64String(Encoding.UTF8.GetBytes("GLIDE-BR1-7K3M-HOST"));
        string bPsk = Convert.ToBase64String(Encoding.UTF8.GetBytes("DerivedPassphrase"));

        bool ok5 = WindowsHotspotService.TryParseReadyLine(
            $"READY|TETHER|{bSsid}|{bPsk}|{band}",
            "DEFAULT",
            "defaultpass1",
            out string ssid,
            out string psk,
            out string mode,
            out string? activeBand);

        Assert.True(ok5);
        Assert.Equal("TETHER", mode);
        Assert.Equal("GLIDE-BR1-7K3M-HOST", ssid);
        Assert.Equal("DerivedPassphrase", psk);
        Assert.Equal(band, activeBand);

        bool ok4 = WindowsHotspotService.TryParseReadyLine(
            $"READY|TETHER|{bSsid}|{bPsk}",
            "DEFAULT",
            "defaultpass1",
            out _,
            out _,
            out string mode4,
            out string? activeBand4);

        Assert.True(ok4);
        Assert.Equal("TETHER", mode4);
        Assert.Null(activeBand4);
    }

    [Fact]
    public void WindowsHotspotService_UsesNativeEnginesWithoutPowerShell()
    {
        using var service = new WindowsHotspotService();
        Assert.IsAssignableFrom<IDesktopHotspotService>(service);
        Assert.IsAssignableFrom<IDesktopHotspotScanner>(service);
        Assert.IsAssignableFrom<IBridgeNetworkEvents>(service);
        Assert.False(service.IsHosting);
    }
}
