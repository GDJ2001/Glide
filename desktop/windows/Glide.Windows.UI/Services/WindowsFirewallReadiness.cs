using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Glide.Desktop.Network;
using Glide.Transport.Discovery;

namespace Glide.Windows.UI.Services;

public sealed record FirewallRuleSnapshot(
    string Name,
    string? ApplicationName,
    bool Enabled,
    int Direction,
    int Action,
    int Protocol,
    string? LocalPorts,
    int Profiles);

/// <summary>
/// Read-only Windows Firewall inspection via <c>HNetCfg.FwPolicy2</c> COM automation and
/// user-initiated single-UAC repair adding inbound rules for Glide
/// (TCP 42424, UDP 45848, UDP 5353 LocalSubnet-scoped, and UDP 67 for bridge DHCP on Private + Public profiles).
/// </summary>
public static class WindowsFirewallReadiness
{
    public const int DhcpServerPort = HotspotDhcpResponder.DefaultServerPort;
    public const int NetFwRuleDirIn = 1;
    public const int NetFwActionAllow = 1;
    public const int NetFwIpProtocolTcp = 6;
    public const int NetFwIpProtocolUdp = 17;
    public const int NetFwIpProtocolAny = 256;
    public const int NetFwProfile2Private = 2;
    public const int NetFwProfile2Public = 4;
    public const int RequiredProfileMask = NetFwProfile2Private | NetFwProfile2Public; // 6

    private const string RuleTcpName = "Glide Direct Bridge (TCP)";
    private const string RuleUdpBeaconName = "Glide Direct Bridge (UDP Beacon)";
    private const string RuleUdpMdnsName = "Glide Direct Bridge (UDP mDNS)";
    private const string RuleUdpDhcpName = "Glide Direct Bridge (UDP DHCP)";
    private const int ErrorCancelled = 1223;

    public static BridgeFirewallStatus EvaluateRules(
        IReadOnlyList<FirewallRuleSnapshot> rules,
        string executablePath,
        bool isPackagedApp,
        bool requireDhcpServerPort = false,
        int? activeTcpPort = null)
    {
        string normalizedExe = NormalizePath(executablePath);
        int targetTcpPort = activeTcpPort is > 0 and <= 65535 ? activeTcpPort.Value : LanDiscoveryConstants.DefaultPort;
        int tcpProfilesCovered = 0;
        int udpBeaconProfilesCovered = 0;
        int udpDhcpProfilesCovered = 0;

        foreach (FirewallRuleSnapshot rule in rules)
        {
            if (!rule.Enabled) continue;
            if (rule.Direction != NetFwRuleDirIn) continue;
            if (rule.Action != NetFwActionAllow) continue;
            if (!RuleMatchesExecutable(rule, normalizedExe)) continue;

            int profileBits = rule.Profiles == int.MaxValue ? RequiredProfileMask : rule.Profiles;
            bool coversTcp = rule.Protocol is NetFwIpProtocolTcp or NetFwIpProtocolAny &&
                             PortListCovers(rule.LocalPorts, targetTcpPort) &&
                             PortListCovers(rule.LocalPorts, LanDiscoveryConstants.DefaultPort);
            bool coversUdpBeacon = rule.Protocol is NetFwIpProtocolUdp or NetFwIpProtocolAny &&
                                   PortListCovers(rule.LocalPorts, LanSubnetPresenceBeacon.DefaultBeaconPort);
            bool coversUdpDhcp = rule.Protocol is NetFwIpProtocolUdp or NetFwIpProtocolAny &&
                                 PortListCovers(rule.LocalPorts, DhcpServerPort);

            if (coversTcp) tcpProfilesCovered |= profileBits;
            if (coversUdpBeacon) udpBeaconProfilesCovered |= profileBits;
            if (coversUdpDhcp) udpDhcpProfilesCovered |= profileBits;
        }

        bool tcpPrivateAndPublic = (tcpProfilesCovered & RequiredProfileMask) == RequiredProfileMask;
        bool udpPrivateAndPublic = (udpBeaconProfilesCovered & RequiredProfileMask) == RequiredProfileMask;
        bool dhcpPrivateAndPublic = (udpDhcpProfilesCovered & RequiredProfileMask) == RequiredProfileMask;
        bool publicCovered =
            (tcpProfilesCovered & NetFwProfile2Public) != 0 &&
            (udpBeaconProfilesCovered & NetFwProfile2Public) != 0 &&
            (!requireDhcpServerPort || (udpDhcpProfilesCovered & NetFwProfile2Public) != 0);
        bool ready = tcpPrivateAndPublic && udpPrivateAndPublic && (!requireDhcpServerPort || dhcpPrivateAndPublic);

        if (ready)
        {
            return new BridgeFirewallStatus(
                IsReady: true,
                IsPublicProfileCovered: true,
                IsBeaconPortCovered: true,
                IsTransferPortCovered: true,
                CanRepairInApp: !isPackagedApp,
                RepairCommandHint: null,
                Detail: "Windows Firewall allows Hotspot Share on Private and Public networks.",
                IsDhcpPortCovered: dhcpPrivateAndPublic);
        }

        var missing = new List<string>();
        if (!udpPrivateAndPublic) missing.Add($"UDP {LanSubnetPresenceBeacon.DefaultBeaconPort} (discovery)");
        if (!tcpPrivateAndPublic) missing.Add(targetTcpPort == LanDiscoveryConstants.DefaultPort
            ? $"TCP {LanDiscoveryConstants.DefaultPort} (transfer)"
            : $"TCP {LanDiscoveryConstants.DefaultPort}/{targetTcpPort} (transfer)");
        if (requireDhcpServerPort && !dhcpPrivateAndPublic) missing.Add($"UDP {DhcpServerPort} (Hotspot Share DHCP)");
        if (!publicCovered) missing.Add("Public network profile");

        string detail = isPackagedApp
            ? $"Windows Firewall is missing {string.Join(", ", missing)} for this packaged app. Update Glide from the Microsoft Store or click Allow Hotspot Share in Windows Firewall."
            : $"Windows Firewall is missing inbound allow rules for {string.Join(", ", missing)}. Click 'Allow Hotspot Share in Windows Firewall' to enable two-way transfers.";

        return new BridgeFirewallStatus(
            IsReady: false,
            IsPublicProfileCovered: publicCovered,
            IsBeaconPortCovered: udpPrivateAndPublic,
            IsTransferPortCovered: tcpPrivateAndPublic,
            CanRepairInApp: true,
            RepairCommandHint: BuildNetshRepairCommand(executablePath, targetTcpPort),
            Detail: detail,
            IsDhcpPortCovered: dhcpPrivateAndPublic);
    }

    public static BridgeFirewallStatus CheckCurrent(bool requireDhcpServerPort = false, int? activeTcpPort = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new BridgeFirewallStatus(true, true, true, true, false, null, "Non-Windows host.", true);
        }

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return new BridgeFirewallStatus(true, true, true, true, false, null, "Executable path unavailable.", true);
        }

        bool isPackaged = PackageIdentityHelper.HasPackageIdentity;
        try
        {
            List<FirewallRuleSnapshot> rules = ReadLiveFirewallRules();
            return EvaluateRules(rules, exePath, isPackaged, requireDhcpServerPort, activeTcpPort);
        }
        catch (Exception ex)
        {
            // Never block hosting/joining purely because COM firewall inspection failed.
            return new BridgeFirewallStatus(
                IsReady: true,
                IsPublicProfileCovered: true,
                IsBeaconPortCovered: true,
                IsTransferPortCovered: true,
                CanRepairInApp: true,
                RepairCommandHint: BuildNetshRepairCommand(exePath, activeTcpPort),
                Detail: $"Could not inspect Windows Firewall rules ({ex.Message}).",
                IsDhcpPortCovered: true);
        }
    }

    public static string BuildNetshRepairCommand(string executablePath, int? activeTcpPort = null)
    {
        string safeExe = executablePath.Replace("\"", string.Empty, StringComparison.Ordinal);
        string tcpLocalPorts = activeTcpPort is > 0 and <= 65535 && activeTcpPort.Value != LanDiscoveryConstants.DefaultPort
            ? $"{LanDiscoveryConstants.DefaultPort},{activeTcpPort.Value}"
            : $"{LanDiscoveryConstants.DefaultPort}";
        // Omit remoteip=localsubnet on the program-scoped TCP rule so Windows ICS (192.168.137.1)
        // virtual adapter timing never silently drops inbound client-to-host TCP packets.
        // Glide still enforces strict TLS 1.3 + SPKI/identity + on-link LanAddressValidator checks in-process.
        return
            $"netsh advfirewall firewall delete rule name=\"{RuleTcpName}\" & " +
            $"netsh advfirewall firewall delete rule name=\"{RuleUdpBeaconName}\" & " +
            $"netsh advfirewall firewall delete rule name=\"{RuleUdpMdnsName}\" & " +
            $"netsh advfirewall firewall delete rule name=\"{RuleUdpDhcpName}\" & " +
            $"netsh advfirewall firewall add rule name=\"{RuleTcpName}\" dir=in action=allow program=\"{safeExe}\" protocol=TCP localport={tcpLocalPorts} profile=private,public & " +
            $"netsh advfirewall firewall add rule name=\"{RuleUdpBeaconName}\" dir=in action=allow program=\"{safeExe}\" protocol=UDP localport={LanSubnetPresenceBeacon.DefaultBeaconPort} remoteip=localsubnet profile=private,public & " +
            $"netsh advfirewall firewall add rule name=\"{RuleUdpMdnsName}\" dir=in action=allow program=\"{safeExe}\" protocol=UDP localport=5353 remoteip=localsubnet profile=private,public & " +
            $"netsh advfirewall firewall add rule name=\"{RuleUdpDhcpName}\" dir=in action=allow program=\"{safeExe}\" protocol=UDP localport={DhcpServerPort} remoteport={HotspotDhcpResponder.DefaultClientPort} profile=private,public";
    }

    public static async Task<(bool Succeeded, string Message)> RepairAsync(
        string? executablePath = null,
        CancellationToken cancellationToken = default,
        int? activeTcpPort = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return (false, "Windows Firewall repair is only available on Windows.");
        }

        string exe = string.IsNullOrWhiteSpace(executablePath)
            ? Environment.ProcessPath ?? string.Empty
            : executablePath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            return (false, "Could not locate Glide.exe to create firewall rules.");
        }

        string cmdBody = BuildNetshRepairCommand(exe, activeTcpPort);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/d /s /c \"{cmdBody}\"",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using Process? proc = Process.Start(psi);
            if (proc == null)
            {
                return (false, "Could not start the elevated firewall repair command.");
            }

            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (proc.ExitCode == 0)
            {
                return (true, "Windows Firewall rules updated for Hotspot Share.");
            }
            return (false, $"Firewall repair exited with code {proc.ExitCode}.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return (false, "Administrator permission was cancelled. Firewall rules were not changed.");
        }
        catch (Exception ex)
        {
            return (false, $"Could not update Windows Firewall: {ex.Message}");
        }
    }

    private static List<FirewallRuleSnapshot> ReadLiveFirewallRules()
    {
        var snapshots = new List<FirewallRuleSnapshot>();
        Type? policyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
        if (policyType == null)
        {
            return snapshots;
        }

        object? policyObj = null;
        try
        {
            policyObj = Activator.CreateInstance(policyType);
            if (policyObj == null) return snapshots;
            dynamic policy = policyObj;
            dynamic rules = policy.Rules;
            foreach (dynamic rule in rules)
            {
                try
                {
                    string name = (string?)rule.Name ?? string.Empty;
                    string? app = (string?)rule.ApplicationName;
                    bool enabled = (bool)rule.Enabled;
                    int direction = Convert.ToInt32(rule.Direction);
                    int action = Convert.ToInt32(rule.Action);
                    int protocol = Convert.ToInt32(rule.Protocol);
                    string? localPorts = (string?)rule.LocalPorts;
                    int profiles = Convert.ToInt32(rule.Profiles);
                    snapshots.Add(new FirewallRuleSnapshot(name, app, enabled, direction, action, protocol, localPorts, profiles));
                }
                catch
                {
                    // Skip unreadable rule entries.
                }
                finally
                {
                    try { Marshal.ReleaseComObject(rule); } catch { }
                }
            }
        }
        finally
        {
            if (policyObj != null)
            {
                try { Marshal.ReleaseComObject(policyObj); } catch { }
            }
        }

        return snapshots;
    }

    private static bool RuleMatchesExecutable(FirewallRuleSnapshot rule, string normalizedExe)
    {
        if (!string.IsNullOrWhiteSpace(rule.ApplicationName))
        {
            string ruleExe = NormalizePath(rule.ApplicationName);
            if (string.Equals(ruleExe, normalizedExe, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool PortListCovers(string? localPorts, int targetPort)
    {
        if (string.IsNullOrWhiteSpace(localPorts)) return true;
        string trimmed = localPorts.Trim();
        if (trimmed is "*" or "Any" or "any") return true;

        string[] parts = trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            int dashIdx = part.IndexOf('-');
            if (dashIdx > 0 &&
                int.TryParse(part[..dashIdx], out int minPort) &&
                int.TryParse(part[(dashIdx + 1)..], out int maxPort))
            {
                if (targetPort >= minPort && targetPort <= maxPort) return true;
            }
            else if (int.TryParse(part, out int exact) && exact == targetPort)
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizePath(string raw)
    {
        try
        {
            string expanded = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
            return Path.GetFullPath(expanded);
        }
        catch
        {
            return raw.Trim().Trim('"');
        }
    }
}
