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

    [Theory]
    [InlineData("GLIDE-BR1-S7GG-LAPTOP-H99OPQFQ", true)]
    [InlineData("DIRECT-GL-KDDV-REDMI-Note-17-5G", true)]
    [InlineData("GLIDE-ABCD", true)]
    [InlineData("AndroidShare_9683", true)]
    [InlineData("DIRECT-12-GLIDE", true)]
    [InlineData("Windows", false)]
    [InlineData("GDJ Hotspot", false)]
    [InlineData("17", false)]
    [InlineData("OPPO Reno7 5G", false)]
    [InlineData("GDJ Network 5GHz", false)]
    [InlineData("LAPTOP-0DL5ABDM 7510", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsEphemeralHotspotSsid_MatchesOnlyGlideAndAndroidShare(string? ssid, bool expected)
    {
        Assert.Equal(expected, GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(ssid));
    }

    [Fact]
    public void WindowsHotspotApBackupStore_ProtectsWithDpapi_GuardsOverwrite_AndRejectsEphemeral()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"glide-ap-backup-test-{Guid.NewGuid():N}");
        string backupPath = Path.Combine(tempDir, "hotspot-ap-backup.bin");
        try
        {
            var store = new WindowsHotspotApBackupStore(backupPath);
            Assert.Null(store.TryLoad());

            // Ephemeral SSID must never be persisted as the user's original hotspot name.
            Assert.False(store.SaveIfNotPresent("GLIDE-BR1-S7GG-LAPTOP-H99OPQFQ", "SecretPass123", "FiveGigahertz"));
            Assert.False(File.Exists(backupPath));

            // Save original config and verify DPAPI ciphertext hides SSID and passphrase.
            Assert.True(store.SaveIfNotPresent("Windows-HomeAP", "TestBackupKey9", "FiveGigahertz"));
            Assert.True(File.Exists(backupPath));
            string rawText = Encoding.UTF8.GetString(File.ReadAllBytes(backupPath));
            Assert.DoesNotContain("Windows-HomeAP", rawText);
            Assert.DoesNotContain("TestBackupKey9", rawText);

            // Second save must NOT overwrite the existing backup.
            Assert.False(store.SaveIfNotPresent("OtherHotspotName", "AnotherKey1234", "Auto"));

            WindowsHotspotApBackup? loaded = store.TryLoad();
            Assert.NotNull(loaded);
            Assert.Equal("Windows-HomeAP", loaded!.Ssid);
            Assert.Equal("TestBackupKey9", loaded.Passphrase);
            Assert.Equal("FiveGigahertz", loaded.BandName);

            store.Clear();
            Assert.Null(store.TryLoad());
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BuildFallbackDefaultHotspotSsid_NeverReturnsEphemeralOrBlank()
    {
        Assert.Equal("LAPTOP-H99OPQFQ", WindowsTetheringHostEngine.BuildFallbackDefaultHotspotSsid("LAPTOP-H99OPQFQ"));
        Assert.Equal("Windows", WindowsTetheringHostEngine.BuildFallbackDefaultHotspotSsid(null));
        Assert.Equal("Windows", WindowsTetheringHostEngine.BuildFallbackDefaultHotspotSsid("   "));
        Assert.Equal("Windows", WindowsTetheringHostEngine.BuildFallbackDefaultHotspotSsid("GLIDE-BR1-ABCD-TEST"));
        string truncated = WindowsTetheringHostEngine.BuildFallbackDefaultHotspotSsid(new string('A', 48));
        Assert.True(Encoding.UTF8.GetByteCount(truncated) <= 32);
        Assert.False(GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(truncated));
    }

    [Fact]
    public async Task CleanupEphemeralProfileAsync_IgnoresWindowsDefaultName()
    {
        using var service = new WindowsHotspotService();
        await service.CleanupEphemeralProfileAsync("Windows");
        await service.CleanupEphemeralProfileAsync("OPPO Reno7 5G");
    }

    [Fact]
    public async Task WaitForSettledAdapterIpv4Async_SkipsStalePreDhcpLeaseAndReturnsNewHotspotSubnet()
    {
        int calls = 0;
        (string? ip, string? gw) = await WindowsWiFiAdapterJoinEngine.WaitForSettledAdapterIpv4Async(
            previousSsid: "OPPO A73 5G",
            previousIp: "192.168.125.226",
            previousGateway: "192.168.125.37",
            targetSsid: "AndroidShare_7350",
            resolveIpAndGateway: () =>
            {
                calls++;
                return calls <= 2
                    ? ("192.168.125.226", "192.168.125.37")
                    : ("10.92.232.226", "10.92.232.53");
            },
            cancellationToken: CancellationToken.None,
            timeoutMs: 3_000,
            staleLeaseGraceMs: 2_000,
            gatewayGraceMs: 300,
            pollIntervalMs: 25);

        Assert.Equal("10.92.232.226", ip);
        Assert.Equal("10.92.232.53", gw);
        Assert.True(calls >= 3);
    }

    [Fact]
    public async Task WaitForSettledAdapterIpv4Async_AcceptsSameIpAfterDropOrGraceWindow()
    {
        // Case 1: IP clears briefly then same IP returns -> accepts immediately.
        int dropCalls = 0;
        (string? droppedIp, string? droppedGw) = await WindowsWiFiAdapterJoinEngine.WaitForSettledAdapterIpv4Async(
            previousSsid: "HotspotA",
            previousIp: "192.168.43.10",
            previousGateway: "192.168.43.1",
            targetSsid: "HotspotB",
            resolveIpAndGateway: () =>
            {
                dropCalls++;
                return dropCalls == 1
                    ? (null, null)
                    : ("192.168.43.10", "192.168.43.1");
            },
            cancellationToken: CancellationToken.None,
            timeoutMs: 2_000,
            staleLeaseGraceMs: 1_500,
            gatewayGraceMs: 200,
            pollIntervalMs: 20);

        Assert.Equal("192.168.43.10", droppedIp);
        Assert.Equal("192.168.43.1", droppedGw);
        Assert.Equal(2, dropCalls);

        // Case 2: Continuous unchanged IP -> waits at least staleLeaseGraceMs, then accepts.
        var sw = Stopwatch.StartNew();
        (string? graceIp, string? graceGw) = await WindowsWiFiAdapterJoinEngine.WaitForSettledAdapterIpv4Async(
            previousSsid: "HotspotA",
            previousIp: "192.168.43.10",
            previousGateway: "192.168.43.1",
            targetSsid: "HotspotB",
            resolveIpAndGateway: static () => ("192.168.43.10", "192.168.43.1"),
            cancellationToken: CancellationToken.None,
            timeoutMs: 2_000,
            staleLeaseGraceMs: 150,
            gatewayGraceMs: 100,
            pollIntervalMs: 20);
        sw.Stop();

        Assert.Equal("192.168.43.10", graceIp);
        Assert.Equal("192.168.43.1", graceGw);
        Assert.True(sw.ElapsedMilliseconds >= 120);
    }
}
