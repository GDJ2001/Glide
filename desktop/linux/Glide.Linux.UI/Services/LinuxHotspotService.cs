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
public sealed class LinuxHotspotService : IDesktopHotspotService, IDesktopHotspotScanner, IBridgeNetworkEvents
{
    private const string ConnectionProfileName = "glide-hotspot";
    private const string SecondaryConnectionProfileName = "glide-hotspot-2g";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private DesktopHotspotHostInfo? _activeHost;
    private Process? _monitorProcess;
    private CancellationTokenSource? _monitorCts;
    private bool _disposed;

    public event Action? NetworkLinkChanged;

    public LinuxHotspotService()
    {
        if (OperatingSystem.IsLinux())
        {
            StartNmcliMonitor();
        }
    }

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
            string? existingGw = TryGetCurrentWifiGatewayIp();
            return previousIp != null
                ? new DesktopHotspotJoinResult(true, $"Already connected to '{ssid}' ({previousIp}).", previousIp, interfaceName, existingGw)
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
            (int upCode, string upOut, string upErr) = await RunNmcliAsync(["connection", "up", ssid], cancellationToken).ConfigureAwait(false);
            if (upCode == 0)
            {
                string? upIp = await WaitForWifiIpOnSsidAsync(ssid, connectedSsid, previousIp, cancellationToken)
                    .ConfigureAwait(false);
                string? upGw = TryGetCurrentWifiGatewayIp();
                return upIp != null
                    ? new DesktopHotspotJoinResult(true, $"Connected to '{ssid}' ({upIp}).", upIp, interfaceName, upGw)
                    : new DesktopHotspotJoinResult(false, $"Joined '{ssid}', but waiting for an IPv4 address timed out.");
            }

            string upDetail = string.IsNullOrWhiteSpace(upErr) ? upOut : upErr;
            if (upDetail.Contains("secrets", StringComparison.OrdinalIgnoreCase) ||
                upDetail.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                upDetail.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
                upDetail.Contains("unknown connection", StringComparison.OrdinalIgnoreCase))
            {
                return new DesktopHotspotJoinResult(
                    Succeeded: false,
                    Message: $"Saved Wi-Fi password did not work for '{ssid}'. Enter the current hotspot password.",
                    RequiresPasswordRetry: true);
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
        string? gw = TryGetCurrentWifiGatewayIp();
        return ip != null
            ? new DesktopHotspotJoinResult(true, $"Connected to '{ssid}' ({ip}).", ip, interfaceName, gw)
            : new DesktopHotspotJoinResult(false, $"Joined '{ssid}', but waiting for an IPv4 address timed out.");
    }

    public async Task<BridgePreflightReport> CheckPreflightAsync(bool forHosting, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        BridgeFirewallStatus fw = await CheckFirewallReadinessAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            (int radioCode, string radioOut, _) = await RunNmcliAsync(["radio", "wifi"], cancellationToken).ConfigureAwait(false);
            if (radioCode == 0 && radioOut.Trim().Equals("disabled", StringComparison.OrdinalIgnoreCase))
            {
                return new BridgePreflightReport(
                    IsReady: false,
                    BlockingFailure: new DirectBridgeFailure(
                        DirectBridgeFailureCode.WifiRadioOff,
                        "Wi-Fi is turned off",
                        "Turn on Wi-Fi in system settings or run 'nmcli radio wifi on'.",
                        DirectBridgeFixAction.OpenWifiSettings,
                        "nmcli radio wifi returned 'disabled'."),
                    FirewallStatus: fw,
                    Supports5Ghz: false,
                    Supports6Ghz: false,
                    Summary: "Wi-Fi radio is disabled.");
            }

            List<string> wifiDevices = await ListWifiDeviceNamesAsync(cancellationToken).ConfigureAwait(false);
            if (wifiDevices.Count == 0)
            {
                return new BridgePreflightReport(
                    IsReady: false,
                    BlockingFailure: new DirectBridgeFailure(
                        DirectBridgeFailureCode.NoWifiAdapter,
                        "No Wi-Fi adapter found",
                        "Direct Bridge requires a Wi-Fi adapter managed by NetworkManager.",
                        DirectBridgeFixAction.OpenWifiSettings,
                        "nmcli reported 0 wifi devices."),
                    FirewallStatus: fw,
                    Supports5Ghz: false,
                    Supports6Ghz: false,
                    Summary: "No Wi-Fi adapter found.");
            }

            if (forHosting)
            {
                (int apCode, string apOut, _) = await RunNmcliAsync(
                    ["-t", "-f", "WIFI-PROPERTIES.AP", "device", "show", wifiDevices[0]],
                    cancellationToken).ConfigureAwait(false);
                if (apCode == 0 && apOut.Contains(":no", StringComparison.OrdinalIgnoreCase))
                {
                    return new BridgePreflightReport(
                        IsReady: false,
                        BlockingFailure: new DirectBridgeFailure(
                            DirectBridgeFailureCode.HotspotUnsupportedByHardware,
                            "Wi-Fi adapter does not support hotspot mode",
                            $"Adapter '{wifiDevices[0]}' reports AP mode unsupported. Host the bridge from the other laptop instead.",
                            DirectBridgeFixAction.OpenWifiSettings,
                            $"WIFI-PROPERTIES.AP={apOut.Trim()}"),
                        FirewallStatus: fw,
                        Supports5Ghz: false,
                        Supports6Ghz: false,
                        Summary: "Adapter AP mode unsupported.");
                }
            }

            return new BridgePreflightReport(
                IsReady: true,
                BlockingFailure: null,
                FirewallStatus: fw,
                Supports5Ghz: true,
                Supports6Ghz: false,
                Summary: fw.IsReady ? "Ready for Direct Bridge." : fw.Detail);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new BridgePreflightReport(
                IsReady: true,
                BlockingFailure: null,
                FirewallStatus: fw,
                Supports5Ghz: true,
                Supports6Ghz: false,
                Summary: $"Preflight warning: {ex.Message}");
        }
    }

    public async Task<BridgeFirewallStatus> CheckFirewallReadinessAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            (int fwStateCode, string fwStateOut, _) = await RunCommandAsync("firewall-cmd", ["--state"], cancellationToken).ConfigureAwait(false);
            if (fwStateCode == 0 && fwStateOut.Trim().Equals("running", StringComparison.OrdinalIgnoreCase))
            {
                (int listCode, string portsOut, _) = await RunCommandAsync("firewall-cmd", ["--zone=nm-shared", "--list-ports"], cancellationToken).ConfigureAwait(false);
                return ParseFirewalldZonesAndPorts(listCode == 0 ? portsOut : string.Empty);
            }
        }
        catch { }

        try
        {
            (int ufwCode, string ufwOut, _) = await RunCommandAsync("ufw", ["status"], cancellationToken).ConfigureAwait(false);
            if (ufwCode == 0 && ufwOut.Contains("Status: active", StringComparison.OrdinalIgnoreCase))
            {
                return ParseUfwStatus(ufwOut);
            }
        }
        catch { }

        return new BridgeFirewallStatus(true, true, true, true, false, null, "No blocking Linux firewall detected.");
    }

    public static BridgeFirewallStatus ParseFirewalldZonesAndPorts(string listPortsOutput)
    {
        string text = listPortsOutput ?? string.Empty;
        bool hasTcp = text.Contains("42424/tcp", StringComparison.OrdinalIgnoreCase);
        bool hasUdp = text.Contains("45848/udp", StringComparison.OrdinalIgnoreCase);
        if (hasTcp && hasUdp)
        {
            return new BridgeFirewallStatus(true, true, true, true, false, null, "firewalld nm-shared allows Glide Direct Bridge ports.");
        }

        const string cmd = "pkexec firewall-cmd --zone=nm-shared --add-port=42424/tcp --add-port=45848/udp --permanent && pkexec firewall-cmd --reload";
        return new BridgeFirewallStatus(
            IsReady: false,
            IsPublicProfileCovered: false,
            IsBeaconPortCovered: hasUdp,
            IsTransferPortCovered: hasTcp,
            CanRepairInApp: true,
            RepairCommandHint: cmd,
            Detail: "firewalld zone 'nm-shared' is missing Glide ports (42424/tcp, 45848/udp). Click 'Repair firewall' or run the command.");
    }

    public static BridgeFirewallStatus ParseUfwStatus(string ufwStatusOutput)
    {
        string text = ufwStatusOutput ?? string.Empty;
        bool hasTcp = text.Contains("42424/tcp", StringComparison.OrdinalIgnoreCase) || text.Contains("42424 ", StringComparison.OrdinalIgnoreCase);
        bool hasUdp = text.Contains("45848/udp", StringComparison.OrdinalIgnoreCase) || text.Contains("45848 ", StringComparison.OrdinalIgnoreCase);
        if (hasTcp && hasUdp)
        {
            return new BridgeFirewallStatus(true, true, true, true, false, null, "ufw allows Glide Direct Bridge ports.");
        }

        const string cmd = "pkexec ufw allow 42424/tcp && pkexec ufw allow 45848/udp";
        return new BridgeFirewallStatus(
            IsReady: false,
            IsPublicProfileCovered: false,
            IsBeaconPortCovered: hasUdp,
            IsTransferPortCovered: hasTcp,
            CanRepairInApp: true,
            RepairCommandHint: cmd,
            Detail: "ufw is active and missing allow rules for 42424/tcp and 45848/udp.");
    }

    public async Task<(bool Succeeded, string Message)> RepairFirewallAsync(CancellationToken cancellationToken = default)
    {
        BridgeFirewallStatus status = await CheckFirewallReadinessAsync(cancellationToken).ConfigureAwait(false);
        if (status.IsReady)
        {
            return (true, "Firewall already allows Glide Direct Bridge.");
        }

        if (string.IsNullOrWhiteSpace(status.RepairCommandHint))
        {
            return (false, "No automatic firewall repair command is available.");
        }

        try
        {
            (int code, string stdout, string stderr) = await RunCommandAsync(
                "sh", ["-c", status.RepairCommandHint], cancellationToken).ConfigureAwait(false);
            if (code == 0)
            {
                return (true, "Firewall updated for Glide Direct Bridge.");
            }
            string detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            return (false, $"Firewall repair failed (exit {code}): {detail.Trim()}");
        }
        catch (Exception ex)
        {
            return (false, $"Could not run firewall repair: {ex.Message}");
        }
    }

    public async Task<PreviousNetworkSnapshot?> CapturePreviousNetworkAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            (int code, string stdout, _) = await RunNmcliAsync(
                ["-t", "-f", "UUID,TYPE,NAME", "connection", "show", "--active"],
                cancellationToken).ConfigureAwait(false);
            if (code != 0 || string.IsNullOrWhiteSpace(stdout)) return null;

            foreach (string raw in stdout.Split('\n'))
            {
                List<string> cols = HotspotScanParsers.SplitNmcliTerseLine(raw.TrimEnd('\r'));
                if (cols.Count >= 3 &&
                    cols[1].Trim().Equals("802-11-wireless", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(cols[0]))
                {
                    string uuid = cols[0].Trim();
                    string name = cols[2].Trim();
                    return new PreviousNetworkSnapshot(uuid, name, null);
                }
            }
        }
        catch { }
        return null;
    }

    public async Task<(bool Succeeded, string Message)> RestorePreviousNetworkAsync(
        PreviousNetworkSnapshot previous,
        CancellationToken cancellationToken = default)
    {
        if (previous == null || string.IsNullOrWhiteSpace(previous.ProfileOrUuid))
        {
            return (false, "No previous Wi-Fi connection recorded.");
        }

        try
        {
            (int code, string stdout, string stderr) = await RunNmcliAsync(
                ["connection", "up", "uuid", previous.ProfileOrUuid],
                cancellationToken).ConfigureAwait(false);
            if (code == 0)
            {
                return (true, $"Reconnected to {previous.Ssid ?? previous.ProfileOrUuid}.");
            }
            string detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            return (false, $"Could not reconnect to previous Wi-Fi: {detail.Trim()}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task CleanupEphemeralProfileAsync(string ssid, CancellationToken cancellationToken = default)
    {
        if (_disposed || !GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(ssid))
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

    private static Task<(int ExitCode, string StdOut, string StdErr)> RunNmcliAsync(
        string[] arguments,
        CancellationToken cancellationToken) =>
        RunCommandAsync("nmcli", arguments, cancellationToken);

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCommandAsync(
        string fileName,
        string[] arguments,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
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
        using CancellationTokenRegistration cancelReg = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch { }
        });
        Task<string> outTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> errTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return (process.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
    }

    private void StartNmcliMonitor()
    {
        try
        {
            var cts = new CancellationTokenSource();
            var psi = new ProcessStartInfo
            {
                FileName = "nmcli",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("monitor");
            var proc = Process.Start(psi);
            if (proc == null)
            {
                cts.Dispose();
                return;
            }
            _monitorCts = cts;
            _monitorProcess = proc;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!cts.IsCancellationRequested && !proc.HasExited)
                    {
                        string? line = await proc.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
                        if (line == null) break;
                        if (line.Contains("disconnected", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("unavailable", StringComparison.OrdinalIgnoreCase))
                        {
                            try { NetworkLinkChanged?.Invoke(); } catch { }
                        }
                    }
                }
                catch { }
            }, cts.Token);
        }
        catch { }
    }

    private static string? TryGetCurrentWifiGatewayIp()
    {
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType != NetworkInterfaceType.Wireless80211) continue;
                IPInterfaceProperties props = ni.GetIPProperties();
                foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
                {
                    if (gw?.Address != null &&
                        gw.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(gw.Address) &&
                        !gw.Address.Equals(IPAddress.Any))
                    {
                        return gw.Address.ToString();
                    }
                }
                if (!OperatingSystem.IsMacOS())
                {
                    foreach (IPAddress dhcp in props.DhcpServerAddresses)
                    {
                        if (dhcp.AddressFamily == AddressFamily.InterNetwork &&
                            !IPAddress.IsLoopback(dhcp) &&
                            !dhcp.Equals(IPAddress.Any))
                        {
                            return dhcp.ToString();
                        }
                    }
                }
            }
        }
        catch { }
        return null;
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
        try { _monitorCts?.Cancel(); } catch { }
        try { if (_monitorProcess is { HasExited: false }) _monitorProcess.Kill(entireProcessTree: true); } catch { }
        try { _monitorProcess?.Dispose(); } catch { }
        try { _monitorCts?.Dispose(); } catch { }
        _monitorProcess = null;
        _monitorCts = null;
        if (_activeHost != null)
        {
            _activeHost = null;
            try { StopHostLockedAsync().GetAwaiter().GetResult(); } catch { }
        }
        _gate.Dispose();
    }
}
