using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Glide.Core.Pairing;
using Glide.Desktop.Network;

namespace Glide.Linux.UI.Services;

/// <summary>
/// Manages offline Laptop Hotspot hosting and joining on Linux via <c>nmcli</c> (NetworkManager),
/// with clear manual SSID/passphrase guidance if NetworkManager or Wi-Fi AP mode is unavailable.
/// </summary>
public sealed class LinuxHotspotService : IDesktopHotspotService, IDesktopHotspotScanner
{
    private const string ConnectionProfileName = "glide-hotspot";
    private const string SecondaryConnectionProfileName = "glide-hotspot-2g";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private DesktopHotspotHostInfo? _activeHost;
    private bool _disposed;

    public bool IsHosting => _activeHost != null;
    public DesktopHotspotHostInfo? ActiveHost => _activeHost;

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
        if (string.IsNullOrWhiteSpace(preferredSsid) || preferredSsid.Any(char.IsControl) || Encoding.UTF8.GetByteCount(preferredSsid) > 32)
        {
            throw new ArgumentException("Invalid hotspot SSID.", nameof(preferredSsid));
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeHost != null && string.Equals(_activeHost.Ssid, preferredSsid, StringComparison.Ordinal))
            {
                return _activeHost;
            }

            if (_activeHost != null)
            {
                _activeHost = null;
                await StopHostLockedAsync().ConfigureAwait(false);
            }

            string ssid = preferredSsid;
            string passphrase = preferredPassphrase;

            await RunNmcliBestEffortAsync(["connection", "delete", ConnectionProfileName], cancellationToken).ConfigureAwait(false);
            await RunNmcliBestEffortAsync(["connection", "delete", SecondaryConnectionProfileName], cancellationToken).ConfigureAwait(false);

            List<string> wifiDevices = await ListWifiDeviceNamesAsync(cancellationToken).ConfigureAwait(false);
            string? primaryIface = wifiDevices.Count > 0 ? wifiDevices[0] : null;
            string? secondaryIface = wifiDevices.Count > 1 ? wifiDevices[1] : null;

            string activeBand = "2.4 GHz";
            string? fallbackReason = null;
            bool started = false;
            string lastError = string.Empty;

            if (bandPreference is HotspotBandPreference.SmartAuto5GhzPriority or HotspotBandPreference.FiveGhzHighSpeed or HotspotBandPreference.SixGhzUltra)
            {
                foreach (int channel in new[] { 36, 149 })
                {
                    (int code5, string out5, string err5) = await RunNmcliAsync(
                        BuildHotspotArgs(ConnectionProfileName, primaryIface, ssid, passphrase, "a", channel),
                        cancellationToken).ConfigureAwait(false);
                    if (code5 == 0)
                    {
                        started = true;
                        activeBand = "5 GHz";
                        break;
                    }
                    lastError = string.IsNullOrWhiteSpace(err5) ? out5 : err5;
                    await RunNmcliBestEffortAsync(["connection", "delete", ConnectionProfileName], cancellationToken).ConfigureAwait(false);
                }

                if (!started && bandPreference == HotspotBandPreference.FiveGhzHighSpeed)
                {
                    throw new InvalidOperationException($"Could not start 5 GHz Linux Wi-Fi Hotspot via nmcli: {lastError.Trim()}");
                }

                if (!started)
                {
                    fallbackReason = "5 GHz AP channel rejected by regulatory domain; fell back to 2.4 GHz.";
                }
            }

            if (!started)
            {
                (int code2, string out2, string err2) = await RunNmcliAsync(
                    BuildHotspotArgs(ConnectionProfileName, primaryIface, ssid, passphrase, "bg", null),
                    cancellationToken).ConfigureAwait(false);
                if (code2 != 0)
                {
                    string detail = string.IsNullOrWhiteSpace(err2) ? out2 : err2;
                    throw new InvalidOperationException(
                        $"Could not start Linux Wi-Fi Hotspot via nmcli: {detail.Trim()}");
                }
                activeBand = "2.4 GHz";
            }

            if (started &&
                string.Equals(activeBand, "5 GHz", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(secondaryIface) &&
                bandPreference == HotspotBandPreference.SmartAuto5GhzPriority)
            {
                GlideBridgeCredentials companion = GlideHotspotBridgeCodec.CreateSessionCredentials(Environment.MachineName);
                try
                {
                    (int secCode, _, _) = await RunNmcliAsync(
                        BuildHotspotArgs(SecondaryConnectionProfileName, secondaryIface, companion.Ssid, companion.Passphrase, "bg", null),
                        cancellationToken).ConfigureAwait(false);
                    if (secCode == 0)
                    {
                        activeBand = "5 GHz + 2.4 GHz";
                    }
                }
                catch { }
            }

            string? localIp = await WaitForEligibleIpv4Async(cancellationToken).ConfigureAwait(false);
            _activeHost = new DesktopHotspotHostInfo(
                Ssid: ssid,
                Passphrase: passphrase,
                Security: HotspotInvitationCodec.SecurityWpa2,
                IsExternalSystemHotspot: false,
                LocalIpAddress: localIp,
                ActiveBand: activeBand,
                FallbackReason: fallbackReason);
            return _activeHost;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string[] BuildHotspotArgs(
        string conName,
        string? ifname,
        string ssid,
        string passphrase,
        string band,
        int? channel)
    {
        var args = new List<string> { "device", "wifi", "hotspot" };
        if (!string.IsNullOrWhiteSpace(ifname))
        {
            args.Add("ifname");
            args.Add(ifname);
        }
        args.Add("con-name");
        args.Add(conName);
        args.Add("ssid");
        args.Add(ssid);
        args.Add("band");
        args.Add(band);
        if (channel.HasValue)
        {
            args.Add("channel");
            args.Add(channel.Value.ToString());
        }
        args.Add("password");
        args.Add(passphrase);
        return [.. args];
    }

    private static async Task<List<string>> ListWifiDeviceNamesAsync(CancellationToken ct)
    {
        var devices = new List<string>();
        try
        {
            (int code, string stdout, _) = await RunNmcliAsync(["-t", "-f", "DEVICE,TYPE", "device"], ct)
                .ConfigureAwait(false);
            if (code != 0 || string.IsNullOrWhiteSpace(stdout)) return devices;
            foreach (string raw in stdout.Split('\n'))
            {
                List<string> cols = HotspotScanParsers.SplitNmcliTerseLine(raw.TrimEnd('\r'));
                if (cols.Count >= 2 &&
                    cols[1].Trim().Equals("wifi", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(cols[0]))
                {
                    devices.Add(cols[0].Trim());
                }
            }
        }
        catch { }
        return devices;
    }

    public async Task StopHostAsync()
    {
        if (_disposed) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _activeHost = null;
            await StopHostLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<DiscoveredHotspotNetwork>> ScanNetworksAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        (int code, string stdout, string stderr) = await RunNmcliAsync(
            ["-t", "-f", "IN-USE,SSID,SIGNAL,SECURITY,FREQ", "device", "wifi", "list", "--rescan", "yes"],
            cancellationToken).ConfigureAwait(false);
        if (code != 0)
        {
            (code, stdout, stderr) = await RunNmcliAsync(
                ["-t", "-f", "IN-USE,SSID,SIGNAL,SECURITY,FREQ", "device", "wifi", "list", "--rescan", "no"],
                cancellationToken).ConfigureAwait(false);
        }
        if (code != 0)
        {
            string detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            throw new InvalidOperationException($"Could not scan Wi-Fi networks via nmcli: {detail.Trim()}");
        }

        IReadOnlyList<DiscoveredHotspotNetwork> parsed = HotspotScanParsers.ParseNmcliWifiListOutput(stdout);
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
            (int code, string stdout, _) = await RunNmcliAsync(
                ["-t", "-f", "ACTIVE,SSID", "dev", "wifi"],
                cancellationToken).ConfigureAwait(false);
            return code == 0 ? HotspotScanParsers.ParseNmcliActiveWifiSsid(stdout) : null;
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
            (int code, string stdout, _) = await RunNmcliAsync(
                ["-t", "-f", "NAME,TYPE", "connection", "show"],
                cancellationToken).ConfigureAwait(false);
            return code == 0
                ? HotspotScanParsers.ParseNmcliSavedWifiProfiles(stdout)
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
        if (string.IsNullOrWhiteSpace(ssid) || ssid.Any(char.IsControl) || Encoding.UTF8.GetByteCount(ssid) > 32)
        {
            throw new ArgumentException("Invalid hotspot SSID.", nameof(ssid));
        }

        string? connectedSsid = await GetConnectedSsidAsync(cancellationToken).ConfigureAwait(false);
        string? previousIp = TryGetCurrentWifiIp();
        if (!string.IsNullOrEmpty(connectedSsid) &&
            string.Equals(connectedSsid, ssid, StringComparison.Ordinal))
        {
            return previousIp != null
                ? new DesktopHotspotJoinResult(true, $"Already connected to '{ssid}' ({previousIp}).", previousIp)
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
            (int upCode, _, _) = await RunNmcliAsync(["connection", "up", ssid], cancellationToken).ConfigureAwait(false);
            if (upCode == 0)
            {
                string? upIp = await WaitForWifiIpOnSsidAsync(ssid, connectedSsid, previousIp, cancellationToken)
                    .ConfigureAwait(false);
                return upIp != null
                    ? new DesktopHotspotJoinResult(true, $"Connected to '{ssid}' ({upIp}).", upIp)
                    : new DesktopHotspotJoinResult(false, $"Joined '{ssid}', but waiting for an IPv4 address timed out.");
            }
        }

        var args = new List<string> { "device", "wifi", "connect", ssid };
        if (security != HotspotInvitationCodec.SecurityOpen)
        {
            args.Add("password");
            args.Add(passphrase);
        }
        if (!string.IsNullOrWhiteSpace(interfaceName))
        {
            args.Add("ifname");
            args.Add(interfaceName);
        }

        (int code, string stdout, string stderr) = await RunNmcliAsync([.. args], cancellationToken).ConfigureAwait(false);
        if (code != 0)
        {
            string detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            return new DesktopHotspotJoinResult(
                Succeeded: false,
                Message: $"Could not connect to hotspot '{ssid}': {detail.Trim()}");
        }

        string? ip = await WaitForWifiIpOnSsidAsync(ssid, connectedSsid, previousIp, cancellationToken)
            .ConfigureAwait(false);
        return ip != null
            ? new DesktopHotspotJoinResult(true, $"Connected to '{ssid}' ({ip}).", ip)
            : new DesktopHotspotJoinResult(false, $"Joined '{ssid}', but waiting for an IPv4 address timed out.");
    }

    public async Task CleanupEphemeralProfileAsync(string ssid, CancellationToken cancellationToken = default)
    {
        if (_disposed || !GlideHotspotBridgeCodec.TryParseBridgeSsid(ssid, out _))
        {
            return;
        }

        await RunNmcliBestEffortAsync(["connection", "delete", ssid], cancellationToken).ConfigureAwait(false);
    }

    public async Task<HotspotActiveLinkTelemetry?> GetActiveLinkTelemetryAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return null;
        try
        {
            (int code, string stdout, _) = await RunNmcliAsync(
                ["-t", "-f", "ACTIVE,SSID,SIGNAL,FREQ,RATE,CHAN", "dev", "wifi"],
                cancellationToken).ConfigureAwait(false);
            HotspotActiveLinkTelemetry? parsed = code == 0
                ? HotspotScanParsers.ParseNmcliActiveLinkTelemetry(stdout)
                : null;
            if (IsHosting && ActiveHost is { } host &&
                (parsed == null || !string.Equals(parsed.Ssid, host.Ssid, StringComparison.Ordinal)))
            {
                return new HotspotActiveLinkTelemetry(
                    Ssid: host.Ssid,
                    Band: string.IsNullOrWhiteSpace(host.ActiveBand) ? "5 GHz" : host.ActiveBand,
                    Channel: string.Equals(host.ActiveBand, "5 GHz", StringComparison.Ordinal) ? 36 : 0,
                    RadioType: string.Empty,
                    SignalPercent: 100,
                    RssiDbm: -45,
                    RxRateMbps: 0,
                    TxRateMbps: 0,
                    IsMloOrDualLink: host.ActiveBand.Contains("+", StringComparison.Ordinal),
                    ActiveWifiAdapterCount: host.ActiveBand.Contains("+", StringComparison.Ordinal) ? 2 : 1,
                    SecondaryBand: host.ActiveBand.Contains("+", StringComparison.Ordinal) ? "2.4 GHz" : null);
            }
            return parsed;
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

    private static async Task StopHostLockedAsync()
    {
        await RunNmcliBestEffortAsync(["connection", "down", SecondaryConnectionProfileName], CancellationToken.None).ConfigureAwait(false);
        await RunNmcliBestEffortAsync(["connection", "delete", SecondaryConnectionProfileName], CancellationToken.None).ConfigureAwait(false);
        await RunNmcliBestEffortAsync(["connection", "down", ConnectionProfileName], CancellationToken.None).ConfigureAwait(false);
        await RunNmcliBestEffortAsync(["connection", "delete", ConnectionProfileName], CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task RunNmcliBestEffortAsync(string[] args, CancellationToken ct)
    {
        try { _ = await RunNmcliAsync(args, ct).ConfigureAwait(false); }
        catch { }
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunNmcliAsync(
        string[] arguments,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "nmcli",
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

    private async Task<string?> WaitForWifiIpOnSsidAsync(
        string expectedSsid,
        string? previousSsid,
        string? previousIp,
        CancellationToken cancellationToken)
    {
        long deadline = Environment.TickCount64 + 15_000;
        bool switchedFromOld = string.IsNullOrEmpty(previousSsid) ||
                               string.Equals(previousSsid, expectedSsid, StringComparison.Ordinal);
        bool sawTransition = switchedFromOld;

        while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
        {
            string? activeSsid = await GetConnectedSsidAsync(cancellationToken).ConfigureAwait(false);
            if (!sawTransition && !string.Equals(activeSsid, previousSsid, StringComparison.Ordinal))
            {
                sawTransition = true;
            }

            if (string.Equals(activeSsid, expectedSsid, StringComparison.Ordinal))
            {
                string? ip = TryGetCurrentWifiIp();
                if (ip != null &&
                    (switchedFromOld || sawTransition || !string.Equals(ip, previousIp, StringComparison.Ordinal)))
                {
                    return ip;
                }
            }

            await Task.Delay(350, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(await GetConnectedSsidAsync(cancellationToken).ConfigureAwait(false), expectedSsid, StringComparison.Ordinal))
        {
            return TryGetCurrentWifiIp();
        }
        return null;
    }

    private static async Task<string?> WaitForEligibleIpv4Async(CancellationToken cancellationToken)
    {
        long deadline = Environment.TickCount64 + 12_000;
        while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
        {
            string? ip = TryGetCurrentWifiIp();
            if (ip != null) return ip;

            await Task.Delay(350, cancellationToken).ConfigureAwait(false);
        }
        return null;
    }

    private static string? TryGetCurrentWifiIp()
    {
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType != NetworkInterfaceType.Wireless80211) continue;
                foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(ua.Address)) continue;
                    byte[] b = ua.Address.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254) continue;
                    return ua.Address.ToString();
                }
            }
        }
        catch { }

        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_activeHost != null)
        {
            _activeHost = null;
            try { StopHostLockedAsync().GetAwaiter().GetResult(); } catch { }
        }
        _gate.Dispose();
    }
}
