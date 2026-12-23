using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security;
using System.Text;
using Glide.Core.Pairing;
using Glide.Desktop.Network;
using Windows.Networking.Connectivity;

namespace Glide.Windows.UI.Services;

/// <summary>
/// Manages offline PC Wi-Fi Hotspot hosting and joining on Windows without PowerShell subprocesses.
/// Delegates hosting to <see cref="WindowsTetheringHostEngine"/>, locale-independent scanning/joining
/// to <see cref="WindowsWiFiAdapterJoinEngine"/>, profile capture/restore/cleanup to
/// <see cref="WindowsWlanProfileManager"/>, and firewall checks/repair to
/// <see cref="WindowsFirewallReadiness"/>. Retains <c>netsh</c> strictly as a fallback.
/// </summary>
public sealed class WindowsHotspotService : IDesktopHotspotService, IDesktopHotspotScanner, IBridgeNetworkEvents
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly WindowsTetheringHostEngine _hostEngine = new();
    private readonly WindowsWiFiAdapterJoinEngine _joinEngine = new();
    private DesktopHotspotHostInfo? _activeHost;
    private Guid? _activeJoinAdapterId;
    private bool _networkSubscribed;
    private bool _disposed;

    public event Action? NetworkLinkChanged;

    public WindowsHotspotService()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                NetworkInformation.NetworkStatusChanged += OnNetworkStatusChanged;
                _networkSubscribed = true;
            }
            catch { }
        }
    }

    public bool IsHosting => _activeHost != null && (_activeHost.IsExternalSystemHotspot || _hostEngine.IsActive);
    public DesktopHotspotHostInfo? ActiveHost => IsHosting ? _activeHost : null;

    public Task<DesktopHotspotHostInfo> StartHostAsync(CancellationToken cancellationToken = default)
    {
        GlideBridgeCredentials credentials = GlideHotspotBridgeCodec.CreateSessionCredentials(Environment.MachineName);
        return StartBridgeHostAsync(credentials.Ssid, credentials.Passphrase, HotspotBandPreference.SmartAuto5GhzPriority, cancellationToken);
    }

    public Task<DesktopHotspotHostInfo> StartBridgeHostAsync(
        string preferredSsid,
        string preferredPassphrase,
        CancellationToken cancellationToken = default) =>
        StartBridgeHostAsync(preferredSsid, preferredPassphrase, HotspotBandPreference.SmartAuto5GhzPriority, cancellationToken);

    public async Task<DesktopHotspotHostInfo> StartBridgeHostAsync(
        string preferredSsid,
        string preferredPassphrase,
        HotspotBandPreference bandPreference,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateCredentials(preferredSsid, preferredPassphrase, HotspotInvitationCodec.SecurityWpa2);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DesktopHotspotHostInfo info = await _hostEngine
                .StartAsync(preferredSsid, preferredPassphrase, bandPreference, cancellationToken)
                .ConfigureAwait(false);

            _activeHost = info.Failure == null ? info : null;
            return info;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopHostAsync()
    {
        if (_disposed) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _activeHost = null;
            await _hostEngine.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<BridgePreflightReport> CheckPreflightAsync(bool forHosting, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return forHosting
            ? _hostEngine.CheckPreflightAsync(cancellationToken)
            : _joinEngine.CheckPreflightAsync(cancellationToken);
    }

    public Task<BridgeFirewallStatus> CheckFirewallReadinessAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.FromResult(WindowsFirewallReadiness.CheckCurrent(requireDhcpServerPort: IsHosting));
    }

    public Task<(bool Succeeded, string Message)> RepairFirewallAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return WindowsFirewallReadiness.RepairAsync(cancellationToken: cancellationToken);
    }

    public Task<PreviousNetworkSnapshot?> CapturePreviousNetworkAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.FromResult(WindowsWlanProfileManager.CaptureConnectedProfile(_activeJoinAdapterId));
    }

    public Task<(bool Succeeded, string Message)> RestorePreviousNetworkAsync(
        PreviousNetworkSnapshot previous,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.FromResult(WindowsWlanProfileManager.ReconnectProfile(previous));
    }

    public async Task<IReadOnlyList<DiscoveredHotspotNetwork>> ScanNetworksAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        IReadOnlyList<DiscoveredHotspotNetwork>? native = await _joinEngine
            .TryScanNativeAsync(cancellationToken)
            .ConfigureAwait(false);

        IReadOnlyList<DiscoveredHotspotNetwork> parsed;
        if (native != null)
        {
            parsed = native;
        }
        else
        {
            await WindowsWlanNativeScanner.TriggerHardwareRescanAsync(cancellationToken).ConfigureAwait(false);
            (int code, string stdout, _) = await RunNetshAsync(
                ["wlan", "show", "networks", "mode=bssid"],
                cancellationToken).ConfigureAwait(false);
            if (code != 0)
            {
                throw new InvalidOperationException(
                    "Wi-Fi scanning is unavailable. Turn on Wi-Fi and allow Location access for desktop apps in Windows Settings.");
            }
            parsed = HotspotScanParsers.ParseNetshNetworksOutput(stdout);
        }

        string? connectedSsid = await GetConnectedSsidAsync(cancellationToken).ConfigureAwait(false);
        HashSet<string> savedProfiles = await GetSavedProfilesAsync(cancellationToken).ConfigureAwait(false);

        return DesktopHotspotDiscoveryClassifier.NormalizeAndRank(
            parsed,
            ownHostedSsid: ActiveHost?.Ssid,
            connectedSsid: connectedSsid,
            savedProfiles: savedProfiles);
    }

    public async Task<string?> GetConnectedSsidAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return null;

        try
        {
            PreviousNetworkSnapshot? connected = WindowsWlanProfileManager.CaptureConnectedProfile(_activeJoinAdapterId);
            if (connected != null && !string.IsNullOrWhiteSpace(connected.Ssid))
            {
                return connected.Ssid;
            }
        }
        catch { }

        try
        {
            (int code, string stdout, _) = await RunNetshAsync(
                ["wlan", "show", "interfaces"],
                cancellationToken).ConfigureAwait(false);
            return code == 0 ? HotspotScanParsers.ParseConnectedSsidFromInterfaces(stdout) : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<HashSet<string>> GetSavedProfilesAsync(CancellationToken cancellationToken)
    {
        try
        {
            (int code, string stdout, _) = await RunNetshAsync(
                ["wlan", "show", "profiles"],
                cancellationToken).ConfigureAwait(false);
            return code == 0
                ? HotspotScanParsers.ParseSavedProfileNames(stdout)
                : new HashSet<string>(StringComparer.Ordinal);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    public Task<DesktopHotspotJoinResult> JoinHotspotAsync(
        string ssid,
        string passphrase,
        string security,
        CancellationToken cancellationToken = default) =>
        JoinHotspotOnInterfaceAsync(ssid, passphrase, security, interfaceName: null, cancellationToken);

    public async Task<DesktopHotspotJoinResult> JoinHotspotOnInterfaceAsync(
        string ssid,
        string passphrase,
        string security,
        string? interfaceName,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateSsid(ssid);

        string? connectedSsid = await GetConnectedSsidAsync(cancellationToken).ConfigureAwait(false);
        (string? previousIp, string? previousGw) = WindowsWlanProfileManager.ResolveAdapterIpv4AndGateway(_activeJoinAdapterId);
        if (!string.IsNullOrEmpty(connectedSsid) &&
            string.Equals(connectedSsid, ssid, StringComparison.Ordinal))
        {
            return previousIp != null
                ? new DesktopHotspotJoinResult(true, $"Already connected to '{ssid}' ({previousIp}).", previousIp, _activeJoinAdapterId?.ToString(), previousGw)
                : new DesktopHotspotJoinResult(false, $"Connected to '{ssid}', but no IPv4 address is assigned yet.");
        }

        if (string.IsNullOrEmpty(passphrase) &&
            GlideHotspotBridgeCodec.TryParseBridgeSsid(ssid, out _))
        {
            passphrase = GlideHotspotBridgeCodec.DeriveBridgePassphrase(ssid);
            security = HotspotInvitationCodec.SecurityWpa2;
        }

        if (string.IsNullOrEmpty(passphrase) && security != HotspotInvitationCodec.SecurityOpen)
        {
            HashSet<string> saved = await GetSavedProfilesAsync(cancellationToken).ConfigureAwait(false);
            if (saved.Contains(ssid))
            {
                string[] savedArgs = string.IsNullOrWhiteSpace(interfaceName)
                    ? ["wlan", "connect", $"name={ssid}", $"ssid={ssid}"]
                    : ["wlan", "connect", $"name={ssid}", $"ssid={ssid}", $"interface={interfaceName}"];
                (int savedConnCode, string savedConnOut, string savedConnErr) = await RunNetshAsync(
                    savedArgs,
                    cancellationToken).ConfigureAwait(false);
                if (savedConnCode != 0)
                {
                    string reason = string.IsNullOrWhiteSpace(savedConnErr) ? savedConnOut : savedConnErr;
                    return new DesktopHotspotJoinResult(
                        Succeeded: false,
                        Message: $"Could not connect to saved hotspot '{ssid}': {reason.Trim()}");
                }

                string? savedIp = await WaitForClientWifiIpOnSsidAsync(ssid, connectedSsid, previousIp, cancellationToken)
                    .ConfigureAwait(false);
                (_, string? savedGw) = WindowsWlanProfileManager.ResolveAdapterIpv4AndGateway(null);
                return savedIp != null
                    ? new DesktopHotspotJoinResult(true, $"Connected to hotspot '{ssid}' ({savedIp}).", savedIp, null, savedGw)
                    : new DesktopHotspotJoinResult(false, $"Joined '{ssid}', but waiting for an IPv4 address timed out.");
            }
        }

        ValidateCredentials(ssid, passphrase, security);

        // Primary path: native WinRT WiFiAdapter (locale-independent, typed errors, exact adapter GUID).
        DesktopHotspotJoinResult? nativeResult = await _joinEngine
            .TryJoinNativeAsync(ssid, passphrase, security, interfaceName, cancellationToken)
            .ConfigureAwait(false);
        if (nativeResult != null)
        {
            if (Guid.TryParse(nativeResult.BridgeInterfaceId, out Guid joinedGuid))
            {
                _activeJoinAdapterId = joinedGuid;
            }
            return nativeResult;
        }

        // Fallback path: temporary XML WLAN profile + netsh.
        DesktopHotspotJoinResult firstAttempt = await JoinWithTempProfileAsync(
            ssid, passphrase, security, connectedSsid, previousIp, interfaceName, cancellationToken).ConfigureAwait(false);
        if (!firstAttempt.Succeeded &&
            string.Equals(security, HotspotInvitationCodec.SecurityWpa3, StringComparison.Ordinal))
        {
            return await JoinWithTempProfileAsync(
                ssid, passphrase, HotspotInvitationCodec.SecurityWpa2, connectedSsid, previousIp, interfaceName, cancellationToken)
                .ConfigureAwait(false);
        }

        return firstAttempt;
    }

    public async Task<HotspotActiveLinkTelemetry?> GetActiveLinkTelemetryAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return null;
        try
        {
            int wifiCount = CountUpWifiAdapters();
            if (IsHosting && ActiveHost is { } host)
            {
                return new HotspotActiveLinkTelemetry(
                    Ssid: host.Ssid,
                    Band: string.IsNullOrWhiteSpace(host.ActiveBand) ? "Auto" : host.ActiveBand,
                    Channel: 0,
                    RadioType: "802.11ax",
                    SignalPercent: 100,
                    RssiDbm: -45,
                    RxRateMbps: 0,
                    TxRateMbps: 0,
                    IsMloOrDualLink: host.ActiveBand.Contains("+", StringComparison.Ordinal),
                    ActiveWifiAdapterCount: Math.Max(1, wifiCount),
                    SecondaryBand: null);
            }

            HotspotActiveLinkTelemetry? nativeTelemetry = await _joinEngine
                .TryGetNativeTelemetryAsync(_activeJoinAdapterId, cancellationToken)
                .ConfigureAwait(false);

            HotspotActiveLinkTelemetry? netshTelemetry = null;
            try
            {
                (int code, string stdout, _) = await RunNetshAsync(["wlan", "show", "interfaces"], cancellationToken)
                    .ConfigureAwait(false);
                if (code == 0)
                {
                    netshTelemetry = HotspotScanParsers.ParseNetshActiveLinkTelemetry(stdout);
                }
            }
            catch { }

            if (nativeTelemetry != null)
            {
                return nativeTelemetry with
                {
                    RxRateMbps = netshTelemetry?.RxRateMbps ?? 0,
                    TxRateMbps = netshTelemetry?.TxRateMbps ?? 0,
                    ActiveWifiAdapterCount = Math.Max(nativeTelemetry.ActiveWifiAdapterCount, wifiCount)
                };
            }

            return netshTelemetry != null
                ? netshTelemetry with { ActiveWifiAdapterCount = Math.Max(netshTelemetry.ActiveWifiAdapterCount, wifiCount) }
                : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public Task<bool> IsSixGigahertzSupportedAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(OperatingSystem.IsWindows() && _hostEngine.IsSixGigahertzSupported());

    public async Task CleanupEphemeralProfileAsync(string ssid, CancellationToken cancellationToken = default)
    {
        if (_disposed || !GlideHotspotBridgeCodec.TryParseBridgeSsid(ssid, out _))
        {
            return;
        }

        Guid? adapterId = _activeJoinAdapterId;
        _activeJoinAdapterId = null;

        try
        {
            if (WindowsWlanProfileManager.DeleteProfile(ssid, adapterId))
            {
                return;
            }
        }
        catch { }

        try
        {
            _ = await RunNetshAsync(["wlan", "delete", "profile", $"name={ssid}"], cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cleanup of ephemeral Direct Bridge profile.
        }
    }

    private void OnNetworkStatusChanged(object? sender)
    {
        try { NetworkLinkChanged?.Invoke(); }
        catch { }
    }

    private static int CountUpWifiAdapters()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Count(static ni =>
                ni.OperationalStatus == OperationalStatus.Up &&
                ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 &&
                !ni.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return 1;
        }
    }

    private async Task<DesktopHotspotJoinResult> JoinWithTempProfileAsync(
        string ssid,
        string passphrase,
        string security,
        string? previousSsid,
        string? previousIp,
        string? interfaceName,
        CancellationToken cancellationToken)
    {
        string tempProfile = Path.Combine(Path.GetTempPath(), $"glide-wlan-{Guid.NewGuid():N}.xml");
        try
        {
            string xml = BuildWlanProfileXml(ssid, passphrase, security);
            await File.WriteAllTextAsync(tempProfile, xml, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

            string[] addArgs = string.IsNullOrWhiteSpace(interfaceName)
                ? ["wlan", "add", "profile", $"filename={tempProfile}", "user=current"]
                : ["wlan", "add", "profile", $"filename={tempProfile}", $"interface={interfaceName}", "user=current"];
            (int addCode, string addOut, string addErr) = await RunNetshAsync(
                addArgs,
                cancellationToken).ConfigureAwait(false);
            if (addCode != 0)
            {
                string reason = string.IsNullOrWhiteSpace(addErr) ? addOut : addErr;
                return new DesktopHotspotJoinResult(
                    Succeeded: false,
                    Message: $"Could not add Wi-Fi profile for '{ssid}': {reason.Trim()}");
            }

            string[] connArgs = string.IsNullOrWhiteSpace(interfaceName)
                ? ["wlan", "connect", $"name={ssid}", $"ssid={ssid}"]
                : ["wlan", "connect", $"name={ssid}", $"ssid={ssid}", $"interface={interfaceName}"];
            (int connCode, string connOut, string connErr) = await RunNetshAsync(
                connArgs,
                cancellationToken).ConfigureAwait(false);
            if (connCode != 0)
            {
                string reason = string.IsNullOrWhiteSpace(connErr) ? connOut : connErr;
                return new DesktopHotspotJoinResult(
                    Succeeded: false,
                    Message: $"Could not connect to hotspot '{ssid}': {reason.Trim()}");
            }

            string? localIp = await WaitForClientWifiIpOnSsidAsync(ssid, previousSsid, previousIp, cancellationToken)
                .ConfigureAwait(false);
            (_, string? gwIp) = WindowsWlanProfileManager.ResolveAdapterIpv4AndGateway(null);
            return localIp != null
                ? new DesktopHotspotJoinResult(true, $"Connected to hotspot '{ssid}' ({localIp}).", localIp, null, gwIp)
                : new DesktopHotspotJoinResult(false, $"Joined '{ssid}', but waiting for an IPv4 address timed out.");
        }
        finally
        {
            try { if (File.Exists(tempProfile)) File.Delete(tempProfile); } catch { }
        }
    }

    public static bool TryParseReadyLine(
        string? line,
        string defaultSsid,
        string defaultPassphrase,
        out string ssid,
        out string passphrase,
        out string mode) =>
        TryParseReadyLine(line, defaultSsid, defaultPassphrase, out ssid, out passphrase, out mode, out _);

    public static bool TryParseReadyLine(
        string? line,
        string defaultSsid,
        string defaultPassphrase,
        out string ssid,
        out string passphrase,
        out string mode,
        out string? activeBand)
    {
        ssid = defaultSsid;
        passphrase = defaultPassphrase;
        mode = "WFD";
        activeBand = null;

        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        string trimmed = line.Trim();
        if (string.Equals(trimmed, "READY", StringComparison.Ordinal))
        {
            return true;
        }

        string[] parts = trimmed.Split('|');
        if (parts.Length is not (4 or 5) ||
            !string.Equals(parts[0], "READY", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(parts[1]))
        {
            return false;
        }

        try
        {
            string decodedSsid = Encoding.UTF8.GetString(Convert.FromBase64String(parts[2]));
            string decodedPassphrase = Encoding.UTF8.GetString(Convert.FromBase64String(parts[3]));
            if (string.IsNullOrWhiteSpace(decodedSsid))
            {
                return false;
            }
            ssid = decodedSsid;
            passphrase = decodedPassphrase;
            mode = parts[1];
            activeBand = parts.Length == 5 && !string.IsNullOrWhiteSpace(parts[4]) ? parts[4].Trim() : null;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunNetshAsync(
        string[] arguments,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "netsh",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };
        process.Start();
        Task<string> outTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> errTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return (process.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
    }

    private async Task<string?> WaitForClientWifiIpOnSsidAsync(
        string expectedSsid,
        string? previousSsid,
        string? previousIp,
        CancellationToken cancellationToken)
    {
        long deadline = Environment.TickCount64 + 18_000;
        bool switchedFromOldSsid = string.IsNullOrEmpty(previousSsid) ||
                                   string.Equals(previousSsid, expectedSsid, StringComparison.Ordinal);
        bool sawTransition = switchedFromOldSsid;

        while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
        {
            string? activeSsid = await GetConnectedSsidAsync(cancellationToken).ConfigureAwait(false);
            if (!sawTransition && !string.Equals(activeSsid, previousSsid, StringComparison.Ordinal))
            {
                sawTransition = true;
            }

            if (string.Equals(activeSsid, expectedSsid, StringComparison.Ordinal))
            {
                (string? ip, _) = WindowsWlanProfileManager.ResolveAdapterIpv4AndGateway(null);
                if (ip != null &&
                    (switchedFromOldSsid || sawTransition || !string.Equals(ip, previousIp, StringComparison.Ordinal)))
                {
                    return ip;
                }
            }

            await Task.Delay(350, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(await GetConnectedSsidAsync(cancellationToken).ConfigureAwait(false), expectedSsid, StringComparison.Ordinal))
        {
            return WindowsWlanProfileManager.ResolveAdapterIpv4AndGateway(null).LocalIp;
        }
        return null;
    }

    public static string? FindActiveWindowsHotspotIp()
    {
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                bool isHotspot =
                    ni.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) ||
                    ni.Description.Contains("Hosted Network", StringComparison.OrdinalIgnoreCase) ||
                    ni.Name.Contains("Local Area Connection*", StringComparison.OrdinalIgnoreCase);
                if (!isHotspot) continue;

                foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    byte[] b = ua.Address.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254) continue;
                    if (IPAddress.IsLoopback(ua.Address)) continue;
                    return ua.Address.ToString();
                }
            }
        }
        catch { }

        return null;
    }

    public static string BuildWlanProfileXml(string ssid, string passphrase, string security)
    {
        string escapedSsid = SecurityElement.Escape(ssid) ?? ssid;
        string hexSsid = Convert.ToHexString(Encoding.UTF8.GetBytes(ssid));
        string authBlock = security switch
        {
            HotspotInvitationCodec.SecurityOpen => """
              <authentication>open</authentication>
              <encryption>none</encryption>
              """,
            HotspotInvitationCodec.SecurityWpa3 => """
              <authentication>WPA3SAE</authentication>
              <encryption>AES</encryption>
              <useOneX>false</useOneX>
              """,
            _ => """
              <authentication>WPA2PSK</authentication>
              <encryption>AES</encryption>
              <useOneX>false</useOneX>
              """
        };
        string keyBlock = security == HotspotInvitationCodec.SecurityOpen
            ? string.Empty
            : $"""
              <sharedKey>
                <keyType>passPhrase</keyType>
                <protected>false</protected>
                <keyMaterial>{SecurityElement.Escape(passphrase)}</keyMaterial>
              </sharedKey>
              """;

        return $"""
            <?xml version="1.0"?>
            <WLANProfile xmlns="http://www.microsoft.com/networking/WLAN/profile/v1">
              <name>{escapedSsid}</name>
              <SSIDConfig>
                <SSID>
                  <hex>{hexSsid}</hex>
                  <name>{escapedSsid}</name>
                </SSID>
              </SSIDConfig>
              <connectionType>ESS</connectionType>
              <connectionMode>manual</connectionMode>
              <MSM>
                <security>
                  <authEncryption>
                    {authBlock}
                  </authEncryption>
                  {keyBlock}
                </security>
              </MSM>
            </WLANProfile>
            """;
    }

    private static void ValidateSsid(string ssid)
    {
        if (string.IsNullOrWhiteSpace(ssid) || ssid.Any(char.IsControl) || Encoding.UTF8.GetByteCount(ssid) > 32)
        {
            throw new ArgumentException("Invalid hotspot SSID.", nameof(ssid));
        }
    }

    private static void ValidateCredentials(string ssid, string passphrase, string security)
    {
        ValidateSsid(ssid);
        if (security != HotspotInvitationCodec.SecurityOpen &&
            (string.IsNullOrEmpty(passphrase) || passphrase.Length is < 8 or > 63 || passphrase.Any(static c => c is < ' ' or > '~')))
        {
            throw new ArgumentException("Invalid hotspot passphrase.", nameof(passphrase));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _activeHost = null;
        if (_networkSubscribed)
        {
            _networkSubscribed = false;
            try { NetworkInformation.NetworkStatusChanged -= OnNetworkStatusChanged; } catch { }
        }
        _hostEngine.Dispose();
        _gate.Dispose();
    }
}
