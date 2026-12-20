using System.Globalization;
using System.Text.RegularExpressions;

namespace Glide.Desktop.Network;

/// <summary>
/// Pure parsers for OS Wi-Fi scan and profile outputs (<c>netsh wlan</c> on Windows,
/// <c>nmcli -t</c> on Linux). Shared across Desktop UI and unit tests.
/// </summary>
public static partial class HotspotScanParsers
{
    public static IReadOnlyList<DiscoveredHotspotNetwork> ParseNetshNetworksOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return Array.Empty<DiscoveredHotspotNetwork>();

        var results = new List<DiscoveredHotspotNetwork>();
        string? currentSsid = null;
        string currentSecurity = "wpa2";
        int? currentSignal = null;
        string currentBand = string.Empty;
        string currentRadioType = string.Empty;
        int currentChannel = 0;
        bool hasBssidData = false;

        void FlushCurrent()
        {
            if (string.IsNullOrWhiteSpace(currentSsid)) return;
            results.Add(new DiscoveredHotspotNetwork(
                Ssid: currentSsid,
                Security: DesktopHotspotDiscoveryClassifier.NormalizeSecurity(currentSecurity),
                SignalPercent: Math.Clamp(currentSignal ?? 0, 0, 100),
                Band: currentBand,
                IsConnected: false,
                HasSavedProfile: false,
                Kind: DesktopHotspotDiscoveryClassifier.ClassifySsid(currentSsid),
                RadioType: currentRadioType,
                Channel: currentChannel));
        }

        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            string trimmedStart = line.TrimStart();

            if (SsidHeaderRegex().IsMatch(trimmedStart))
            {
                FlushCurrent();
                currentSsid = ExtractAfterFirstColonPreservingSsid(trimmedStart);
                currentSecurity = "wpa2";
                currentSignal = null;
                currentBand = string.Empty;
                currentRadioType = string.Empty;
                currentChannel = 0;
                hasBssidData = false;
                continue;
            }

            if (currentSsid == null) continue;

            if (BssidHeaderRegex().IsMatch(trimmedStart))
            {
                if (hasBssidData)
                {
                    FlushCurrent();
                    currentSignal = null;
                    currentBand = string.Empty;
                    currentRadioType = string.Empty;
                    currentChannel = 0;
                }
                hasBssidData = true;
                continue;
            }

            if (trimmedStart.StartsWith("Authentication", StringComparison.OrdinalIgnoreCase))
            {
                currentSecurity = DesktopHotspotDiscoveryClassifier.NormalizeSecurity(
                    ExtractAfterFirstColonPreservingSsid(trimmedStart));
            }
            else if (trimmedStart.StartsWith("Signal", StringComparison.OrdinalIgnoreCase))
            {
                Match sigMatch = SignalPercentRegex().Match(trimmedStart);
                if (sigMatch.Success &&
                    int.TryParse(sigMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pct))
                {
                    currentSignal = pct;
                }
                hasBssidData = true;
            }
            else if (trimmedStart.StartsWith("Radio type", StringComparison.OrdinalIgnoreCase))
            {
                string? radioVal = ExtractAfterFirstColonPreservingSsid(trimmedStart)?.Trim();
                if (!string.IsNullOrEmpty(radioVal))
                {
                    currentRadioType = radioVal;
                }
                hasBssidData = true;
            }
            else if (trimmedStart.StartsWith("Band", StringComparison.OrdinalIgnoreCase))
            {
                string? bandVal = ExtractAfterFirstColonPreservingSsid(trimmedStart)?.Trim();
                if (!string.IsNullOrEmpty(bandVal))
                {
                    currentBand = bandVal;
                }
                hasBssidData = true;
            }
            else if (trimmedStart.StartsWith("Channel", StringComparison.OrdinalIgnoreCase))
            {
                Match chMatch = SignalPercentRegex().Match(trimmedStart);
                if (chMatch.Success &&
                    int.TryParse(chMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ch))
                {
                    currentChannel = ch;
                }
                hasBssidData = true;
            }
        }

        FlushCurrent();
        return results;
    }

    public static string? ParseConnectedSsidFromInterfaces(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;

        bool isConnected = false;
        string? ssid = null;

        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r').TrimStart();
            if (line.StartsWith("Name", StringComparison.OrdinalIgnoreCase) && line.Contains(':'))
            {
                if (isConnected && !string.IsNullOrWhiteSpace(ssid))
                {
                    return ssid;
                }
                isConnected = false;
                ssid = null;
                continue;
            }

            if (line.StartsWith("State", StringComparison.OrdinalIgnoreCase))
            {
                string? state = ExtractAfterFirstColonPreservingSsid(line)?.Trim();
                isConnected = string.Equals(state, "connected", StringComparison.OrdinalIgnoreCase);
            }
            else if (line.StartsWith("SSID", StringComparison.OrdinalIgnoreCase) &&
                     !line.StartsWith("BSSID", StringComparison.OrdinalIgnoreCase))
            {
                ssid = ExtractAfterFirstColonPreservingSsid(line);
            }
        }

        return isConnected && !string.IsNullOrWhiteSpace(ssid) ? ssid : null;
    }

    public static HotspotActiveLinkTelemetry? ParseNetshActiveLinkTelemetry(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;

        var connected = new List<HotspotActiveLinkTelemetry>();
        bool hasSection = false;
        bool isConnected = false;
        string? ssid = null;
        string band = string.Empty;
        int channel = 0;
        string radioType = string.Empty;
        int signal = 0;
        int rssi = 0;
        int rxRate = 0;
        int txRate = 0;

        void Flush()
        {
            if (!hasSection || !isConnected) return;
            connected.Add(new HotspotActiveLinkTelemetry(
                Ssid: ssid,
                Band: band,
                Channel: channel,
                RadioType: radioType,
                SignalPercent: signal,
                RssiDbm: rssi,
                RxRateMbps: rxRate,
                TxRateMbps: txRate,
                IsMloOrDualLink: radioType.Contains("802.11be", StringComparison.OrdinalIgnoreCase),
                ActiveWifiAdapterCount: 1,
                SecondaryBand: null));
        }

        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r').TrimStart();
            if (line.StartsWith("Name", StringComparison.OrdinalIgnoreCase) && line.Contains(':'))
            {
                Flush();
                hasSection = true;
                isConnected = false;
                ssid = null;
                band = string.Empty;
                channel = 0;
                radioType = string.Empty;
                signal = 0;
                rssi = 0;
                rxRate = 0;
                txRate = 0;
                continue;
            }

            if (!hasSection) continue;

            if (line.StartsWith("State", StringComparison.OrdinalIgnoreCase))
            {
                string? state = ExtractAfterFirstColonPreservingSsid(line)?.Trim();
                isConnected = string.Equals(state, "connected", StringComparison.OrdinalIgnoreCase);
            }
            else if (line.StartsWith("SSID", StringComparison.OrdinalIgnoreCase) &&
                     !line.StartsWith("BSSID", StringComparison.OrdinalIgnoreCase))
            {
                ssid = ExtractAfterFirstColonPreservingSsid(line)?.Trim();
            }
            else if (line.StartsWith("Band", StringComparison.OrdinalIgnoreCase))
            {
                band = ExtractAfterFirstColonPreservingSsid(line)?.Trim() ?? string.Empty;
            }
            else if (line.StartsWith("Channel", StringComparison.OrdinalIgnoreCase))
            {
                channel = ParseFirstInt(line);
            }
            else if (line.StartsWith("Radio type", StringComparison.OrdinalIgnoreCase))
            {
                radioType = ExtractAfterFirstColonPreservingSsid(line)?.Trim() ?? string.Empty;
            }
            else if (line.StartsWith("Receive rate", StringComparison.OrdinalIgnoreCase))
            {
                rxRate = ParseFirstInt(line);
            }
            else if (line.StartsWith("Transmit rate", StringComparison.OrdinalIgnoreCase))
            {
                txRate = ParseFirstInt(line);
            }
            else if (line.StartsWith("Signal", StringComparison.OrdinalIgnoreCase))
            {
                signal = Math.Clamp(ParseFirstInt(line), 0, 100);
            }
            else if (line.StartsWith("Rssi", StringComparison.OrdinalIgnoreCase))
            {
                Match rm = SignedIntRegex().Match(line);
                if (rm.Success && int.TryParse(rm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int r))
                {
                    rssi = r;
                }
            }
        }

        Flush();
        if (connected.Count == 0) return null;

        HotspotActiveLinkTelemetry primary = connected
            .OrderByDescending(static t => HotspotBandScorer.EvaluateActiveLink(t).Score)
            .First();

        HotspotActiveLinkTelemetry? secondary = connected.FirstOrDefault(t =>
            !ReferenceEquals(t, primary) &&
            !string.IsNullOrWhiteSpace(t.Band) &&
            !string.Equals(t.Band, primary.Band, StringComparison.OrdinalIgnoreCase));

        bool isDual = secondary != null || primary.IsMloOrDualLink;
        int combinedRx = secondary != null ? primary.RxRateMbps + secondary.RxRateMbps : primary.RxRateMbps;
        int combinedTx = secondary != null ? primary.TxRateMbps + secondary.TxRateMbps : primary.TxRateMbps;

        return primary with
        {
            RxRateMbps = combinedRx,
            TxRateMbps = combinedTx,
            IsMloOrDualLink = isDual,
            ActiveWifiAdapterCount = connected.Count,
            SecondaryBand = secondary?.Band
        };
    }

    public static HotspotActiveLinkTelemetry? ParseNmcliActiveLinkTelemetry(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;

        var connected = new List<HotspotActiveLinkTelemetry>();
        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;

            List<string> cols = SplitNmcliTerseLine(line);
            if (cols.Count < 4) continue;
            if (!cols[0].Trim().Equals("yes", StringComparison.OrdinalIgnoreCase)) continue;

            string ssid = cols[1];
            int signal = int.TryParse(cols[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int s)
                ? Math.Clamp(s, 0, 100)
                : 0;
            string band = FormatFrequencyBand(cols[3]);
            int rateMbps = cols.Count >= 5 ? ParseFirstInt(cols[4]) : 0;
            int channel = cols.Count >= 6 ? ParseFirstInt(cols[5]) : 0;
            int estRssi = signal > 0 ? (int)Math.Round((0.5 * signal) - 100.0) : 0;

            connected.Add(new HotspotActiveLinkTelemetry(
                Ssid: ssid,
                Band: band,
                Channel: channel,
                RadioType: string.Empty,
                SignalPercent: signal,
                RssiDbm: estRssi,
                RxRateMbps: rateMbps,
                TxRateMbps: rateMbps,
                IsMloOrDualLink: false,
                ActiveWifiAdapterCount: 1,
                SecondaryBand: null));
        }

        if (connected.Count == 0) return null;

        HotspotActiveLinkTelemetry primary = connected
            .OrderByDescending(static t => HotspotBandScorer.EvaluateActiveLink(t).Score)
            .First();
        HotspotActiveLinkTelemetry? secondary = connected.FirstOrDefault(t =>
            !ReferenceEquals(t, primary) &&
            !string.IsNullOrWhiteSpace(t.Band) &&
            !string.Equals(t.Band, primary.Band, StringComparison.OrdinalIgnoreCase));

        return primary with
        {
            RxRateMbps = secondary != null ? primary.RxRateMbps + secondary.RxRateMbps : primary.RxRateMbps,
            TxRateMbps = secondary != null ? primary.TxRateMbps + secondary.TxRateMbps : primary.TxRateMbps,
            IsMloOrDualLink = secondary != null,
            ActiveWifiAdapterCount = connected.Count,
            SecondaryBand = secondary?.Band
        };
    }

    private static int ParseFirstInt(string text)
    {
        Match m = SignalPercentRegex().Match(text);
        return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int val)
            ? val
            : 0;
    }

    public static HashSet<string> ParseSavedProfileNames(string? output)
    {
        var profiles = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(output)) return profiles;

        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r').TrimStart();
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;

            string key = line[..colon];
            if (!key.Contains("Profile", StringComparison.OrdinalIgnoreCase)) continue;

            string? name = ExtractAfterFirstColonPreservingSsid(line);
            if (!string.IsNullOrWhiteSpace(name))
            {
                profiles.Add(name);
            }
        }

        return profiles;
    }

    public static IReadOnlyList<DiscoveredHotspotNetwork> ParseNmcliWifiListOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return Array.Empty<DiscoveredHotspotNetwork>();

        var results = new List<DiscoveredHotspotNetwork>();
        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;

            List<string> cols = SplitNmcliTerseLine(line);
            if (cols.Count < 4) continue;

            bool isConnected = string.Equals(cols[0].Trim(), "*", StringComparison.Ordinal);
            string ssid = cols[1];
            if (string.IsNullOrWhiteSpace(ssid)) continue;

            int signal = int.TryParse(cols[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int s)
                ? Math.Clamp(s, 0, 100)
                : 0;
            string security = DesktopHotspotDiscoveryClassifier.NormalizeSecurity(cols[3]);
            string band = cols.Count >= 5 ? FormatFrequencyBand(cols[4]) : string.Empty;

            results.Add(new DiscoveredHotspotNetwork(
                Ssid: ssid,
                Security: security,
                SignalPercent: signal,
                Band: band,
                IsConnected: isConnected,
                HasSavedProfile: false,
                Kind: DesktopHotspotDiscoveryClassifier.ClassifySsid(ssid)));
        }

        return results;
    }

    public static HashSet<string> ParseNmcliSavedWifiProfiles(string? output)
    {
        var profiles = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(output)) return profiles;

        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;

            List<string> cols = SplitNmcliTerseLine(line);
            if (cols.Count < 2) continue;

            string name = cols[0];
            string type = cols[^1].Trim();
            if (!string.IsNullOrWhiteSpace(name) &&
                type.Equals("802-11-wireless", StringComparison.OrdinalIgnoreCase))
            {
                profiles.Add(name);
            }
        }

        return profiles;
    }

    public static string? ParseNmcliActiveWifiSsid(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;

        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;

            List<string> cols = SplitNmcliTerseLine(line);
            if (cols.Count < 2) continue;

            if (cols[0].Trim().Equals("yes", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(cols[1]))
            {
                return cols[1];
            }
        }

        return null;
    }

    public static List<string> SplitNmcliTerseLine(string line)
    {
        var fields = new List<string>();
        var current = new System.Text.StringBuilder();
        bool escaping = false;

        foreach (char ch in line)
        {
            if (escaping)
            {
                current.Append(ch);
                escaping = false;
            }
            else if (ch == '\\')
            {
                escaping = true;
            }
            else if (ch == ':')
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        if (escaping)
        {
            current.Append('\\');
        }
        fields.Add(current.ToString());
        return fields;
    }

    private static string? ExtractAfterFirstColonPreservingSsid(string line)
    {
        int idx = line.IndexOf(':');
        if (idx < 0 || idx + 1 >= line.Length) return null;

        string value = line[(idx + 1)..];
        if (value.Length > 0 && value[0] == ' ')
        {
            value = value[1..];
        }
        return value.Length == 0 ? null : value;
    }

    private static string FormatFrequencyBand(string? rawFreq)
    {
        if (string.IsNullOrWhiteSpace(rawFreq)) return string.Empty;
        Match m = SignalPercentRegex().Match(rawFreq);
        if (!m.Success ||
            !int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mhz))
        {
            return string.Empty;
        }

        return mhz switch
        {
            >= 5925 => "6 GHz",
            >= 4900 => "5 GHz",
            >= 2400 => "2.4 GHz",
            _ => string.Empty
        };
    }

    [GeneratedRegex(@"^SSID\s+\d+\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SsidHeaderRegex();

    [GeneratedRegex(@"^BSSID\s+\d+\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BssidHeaderRegex();

    [GeneratedRegex(@"(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex SignalPercentRegex();

    [GeneratedRegex(@"(-?\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex SignedIntRegex();
}
