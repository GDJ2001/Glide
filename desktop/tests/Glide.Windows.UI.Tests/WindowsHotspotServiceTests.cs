using System.Text;
using Glide.Windows.UI.Services;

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
}
