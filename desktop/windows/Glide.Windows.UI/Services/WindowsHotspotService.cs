using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security;
using System.Text;
using Glide.Core.Discovery;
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
public sealed class WindowsHotspotService : IDesktopHotspotService, IProgressiveHotspotScanner, IBridgeNetworkEvents
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _ephemeralLock = new();
    private readonly HashSet<string> _joinedEphemeralSsids = new(StringComparer.OrdinalIgnoreCase);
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

    public int? ActiveTcpPort { get; set; }

    public Task<BridgeFirewallStatus> CheckFirewallReadinessAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.FromResult(WindowsFirewallReadiness.CheckCurrent(requireDhcpServerPort: IsHosting, activeTcpPort: ActiveTcpPort));
    }

    public Task<(bool Succeeded, string Message)> RepairFirewallAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return WindowsFirewallReadiness.RepairAsync(cancellationToken: cancellationToken, activeTcpPort: ActiveTcpPort);
    }

    public WifiCapabilityProfile? GetLocalWifiCapability() =>
        OperatingSystem.IsWindows()
            ? WindowsWlanLinkInspector.InspectLocalCapability(_hostEngine.IsSixGigahertzSupported())
            : null;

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

    public async Task<IReadOnlyList<DiscoveredHotspotNetwork>?> TryReadCachedNetworksAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        IReadOnlyList<DiscoveredHotspotNetwork>? cached = await _joinEngine
            .TryReadCachedNativeAsync(cancellationToken)
            .ConfigureAwait(false);
        if (cached is null || cached.Count == 0)
        {
            return null;
        }

        string? connectedSsid = WindowsWlanProfileManager.TryCaptureConnectedProfileNative(out PreviousNetworkSnapshot? connected, _activeJoinAdapterId)
            ? connected?.Ssid
            : null;
        HashSet<string> savedProfiles = WindowsWlanProfileManager.TryListSavedProfileSsidsNative(out HashSet<string> nativeProfiles)
            ? nativeProfiles
            : new HashSet<string>(StringComparer.Ordinal);

        return DesktopHotspotDiscoveryClassifier.NormalizeAndRank(
            cached,
            ownHostedSsid: ActiveHost?.Ssid,
            connectedSsid: connectedSsid,
            savedProfiles: savedProfiles);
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

        if (WindowsWlanProfileManager.TryCaptureConnectedProfileNative(out PreviousNetworkSnapshot? connected, _activeJoinAdapterId))
        {
            return string.IsNullOrWhiteSpace(connected?.Ssid) ? null : connected.Ssid;
        }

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
        if (WindowsWlanProfileManager.TryListSavedProfileSsidsNative(out HashSet<string> nativeProfiles))
        {
            return nativeProfiles;
        }

        var combined = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            (int code, string stdout, _) = await RunNetshAsync(
                ["wlan", "show", "profiles"],
                cancellationToken).ConfigureAwait(false);
            if (code == 0)
            {
                foreach (string name in HotspotScanParsers.ParseSavedProfileNames(stdout))
                {
                    combined.Add(name);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch { }

        return combined;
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

        bool isEphemeral = GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(ssid);
        if (isEphemeral)
        {
            lock (_ephemeralLock) _joinedEphemeralSsids.Add(ssid);
        }

        try
        {
            DesktopHotspotJoinResult result = await JoinHotspotOnInterfaceCoreAsync(
                ssid, passphrase, security, interfaceName, cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded && isEphemeral)
            {
                await CleanupEphemeralIfDisconnectedAsync(ssid).ConfigureAwait(false);
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            if (isEphemeral)
            {
                await CleanupEphemeralIfDisconnectedAsync(ssid).ConfigureAwait(false);
            }
            throw;
        }
    }

    private async Task<DesktopHotspotJoinResult> JoinHotspotOnInterfaceCoreAsync(
        string ssid,
        string passphrase,
        string security,
        string? interfaceName,
        CancellationToken cancellationToken)
    {

        string? connectedSsid = await GetConnectedSsidAsync(cancellationToken).ConfigureAwait(false);
        (string? previousIp, string? previousGw) = WindowsWlanProfileManager.ResolveAdapterIpv4AndGateway(_activeJoinAdapterId);
        if (previousIp == null)
        {
            (previousIp, previousGw) = WindowsWlanProfileManager.ResolveAdapterIpv4AndGateway(null);
        }
        if (!string.IsNullOrEmpty(connectedSsid) &&
            string.Equals(connectedSsid, ssid, StringComparison.Ordinal))
        {
            if (previousIp != null)
            {
                return new DesktopHotspotJoinResult(true, $"Already connected to '{ssid}' ({previousIp}).", previousIp, _activeJoinAdapterId?.ToString(), previousGw);
            }
            (string? settledIp, string? settledGw, _) = await WaitForClientWifiIpOnSsidAsync(
                ssid, connectedSsid, previousIp: null, previousGateway: null, cancellationToken)
                .ConfigureAwait(false);
            if (settledGw == null) (_, settledGw) = WindowsWlanProfileManager.ResolveAdapterIpv4AndGateway(_activeJoinAdapterId);
            if (settledGw == null) (_, settledGw) = WindowsWlanProfileManager.ResolveAdapterIpv4AndGateway(null);
            return settledIp != null
                ? new DesktopHotspotJoinResult(true, $"Already connected to '{ssid}' ({settledIp}).", settledIp, _activeJoinAdapterId?.ToString(), settledGw)
                : new DesktopHotspotJoinResult(false, $"Connected to '{ssid}', but no IPv4 address is assigned yet.");
        }

        if (string.IsNullOrEmpty(passphrase) &&
            GlideHotspotBridgeCodec.TryParseBridgeSsid(ssid, out _))
        {
            passphrase = GlideHotspotBridgeCodec.DeriveBridgePassphrase(ssid);
            security = HotspotInvitationCodec.SecurityWpa2;
        }

        string? friendlyInterface = WindowsWlanProfileManager.ResolveFriendlyInterfaceName(interfaceName);

        if (string.IsNullOrEmpty(passphrase) && security != HotspotInvitationCodec.SecurityOpen)
        {
            // 1. Prefer native WinRT saved-profile connect (works even when profile name != SSID).
            DesktopHotspotJoinResult? savedNative = await _joinEngine
                .TryJoinNativeAsync(ssid, string.Empty, security, interfaceName, cancellationToken)
                .ConfigureAwait(false);
            if (savedNative != null)
            {
                if (savedNative.Succeeded && Guid.TryParse(savedNative.BridgeInterfaceId, out Guid savedGuid))
                {
                    _activeJoinAdapterId = savedGuid;
                }
                if (savedNative.Succeeded || savedNative.RequiresPasswordRetry ||
                    savedNative.Failure?.Code == DirectBridgeFailureCode.LocationConsentRequired)
                {
                    return savedNative;
                }
            }

            // 2. Native wlanapi.dll XML SSID lookup + WlanConnect (handles renamed profiles like "Phone 2").
            Guid? preferredGuid = Guid.TryParse(interfaceName, out Guid parsedIface) ? parsedIface : null;
            (bool wlanOk, _, Guid? connectedGuid) = WindowsWlanProfileManager.TryConnectSavedProfileForSsid(ssid, preferredGuid);
            if (wlanOk)
            {
                (string? savedIp, string? savedGw, _) = await WaitForClientWifiIpOnSsidAsync(
                    ssid, connectedSsid, previousIp, previousGw, cancellationToken)
                    .ConfigureAwait(false);
                if (connectedGuid.HasValue) _activeJoinAdapterId = connectedGuid.Value;
                if (savedGw == null) (_, savedGw) = WindowsWlanProfileManager.ResolveAdapterIpv4AndGateway(connectedGuid);
                if (savedGw == null) (_, savedGw) = WindowsWlanProfileManager.ResolveAdapterIpv4AndGateway(null);
                return savedIp != null
                    ? new DesktopHotspotJoinResult(true, $"Connected to hotspot '{ssid}' ({savedIp}).", savedIp, connectedGuid?.ToString(), savedGw)
                    : new DesktopHotspotJoinResult(false, $"Joined '{ssid}', but waiting for an IPv4 address timed out.");
            }

            // 3. Fallback: netsh saved profile by exact name (never pass a raw GUID to interface=).
            HashSet<string> saved = await GetSavedProfilesAsync(cancellationToken).ConfigureAwait(false);
            if (saved.Contains(ssid))
            {
                string[] savedArgs = string.IsNullOrWhiteSpace(friendlyInterface)
                    ? ["wlan", "connect", $"name={ssid}", $"ssid={ssid}"]
                    : ["wlan", "connect", $"name={ssid}", $"ssid={ssid}", $"interface={friendlyInterface}"];
                (int savedConnCode, string savedConnOut, string savedConnErr) = await RunNetshAsync(
                    savedArgs,
                    cancellationToken).ConfigureAwait(false);
                if (savedConnCode == 0)
                {
                    (string? savedIp, string? savedGw, _) = await WaitForClientWifiIpOnSsidAsync(
                        ssid, connectedSsid, previousIp, previousGw, cancellationToken)
                        .ConfigureAwait(false);
                    if (savedGw == null) (_, savedGw) = WindowsWlanProfileManager.ResolveAdapterIpv4AndGateway(null);
                    return savedIp != null
                        ? new DesktopHotspotJoinResult(true, $"Connected to hotspot '{ssid}' ({savedIp}).", savedIp, null, savedGw)
                        : new DesktopHotspotJoinResult(false, $"Joined '{ssid}', but waiting for an IPv4 address timed out.");
                }

                string reason = string.IsNullOrWhiteSpace(savedConnErr) ? savedConnOut : savedConnErr;
                return new DesktopHotspotJoinResult(
                    Succeeded: false,
                    Message: $"Saved Wi-Fi password did not work for '{ssid}'. Enter the current hotspot password. ({reason.Trim()})",
                    RequiresPasswordRetry: true);
            }

            return new DesktopHotspotJoinResult(
                Succeeded: false,
                Message: $"Enter the Wi-Fi password for '{ssid}'.",
                RequiresPasswordRetry: true);
        }

        ValidateCredentials(ssid, passphrase, security);

        // Primary path: native WinRT WiFiAdapter (locale-independent, typed errors, exact adapter GUID).
        DesktopHotspotJoinResult? nativeResult = await _joinEngine
            .TryJoinNativeAsync(ssid, passphrase, security, interfaceName, cancellationToken)
            .ConfigureAwait(false);
        if (nativeResult != null)
        {
            if (nativeResult.Succeeded)
            {
                if (Guid.TryParse(nativeResult.BridgeInterfaceId, out Guid joinedGuid))
                {
                    _activeJoinAdapterId = joinedGuid;
                }
                return nativeResult;
            }

            bool allowWpaProfileFallback =
                GlideHotspotBridgeCodec.TryParseBridgeSsid(ssid, out _) ||
                ssid.StartsWith("AndroidShare_", StringComparison.OrdinalIgnoreCase);
            bool isHardStop =
                nativeResult.Failure?.Code == DirectBridgeFailureCode.LocationConsentRequired ||
                (!allowWpaProfileFallback &&
                 nativeResult.Failure?.Code == DirectBridgeFailureCode.WrongCredential &&
                 nativeResult.Failure.TechnicalDetail?.Contains("InvalidCredential", StringComparison.OrdinalIgnoreCase) == true);
            if (isHardStop)
            {
                return nativeResult;
            }
        }

        // Fallback path: temporary XML WLAN profile + netsh (fixes Android 13-17 WPA2/WPA3 Transition SoftAPs).
        DesktopHotspotJoinResult firstAttempt = await JoinWithTempProfileAsync(
            ssid, passphrase, security, connectedSsid, previousIp, previousGw, friendlyInterface, cancellationToken).ConfigureAwait(false);
        if (firstAttempt.Succeeded)
        {
            return firstAttempt;
        }

        if (security != HotspotInvitationCodec.SecurityOpen)
        {
            string alternateSecurity = string.Equals(security, HotspotInvitationCodec.SecurityWpa3, StringComparison.Ordinal)
                ? HotspotInvitationCodec.SecurityWpa2
                : HotspotInvitationCodec.SecurityWpa3;
            DesktopHotspotJoinResult secondAttempt = await JoinWithTempProfileAsync(
                ssid, passphrase, alternateSecurity, connectedSsid, previousIp, previousGw, friendlyInterface, cancellationToken)
                .ConfigureAwait(false);
            if (secondAttempt.Succeeded)
            {
                return secondAttempt;
            }
        }

        return nativeResult is { Failure: not null } && string.IsNullOrWhiteSpace(firstAttempt.Message)
            ? nativeResult
            : firstAttempt;
    }

    public async Task<HotspotActiveLinkTelemetry?> GetActiveLinkTelemetryAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return null;
        try
        {
            bool supports6Ghz = _hostEngine.IsSixGigahertzSupported();
            (HotspotActiveLinkTelemetry? wlanTelemetry, WifiCapabilityProfile cap) =
                WindowsWlanLinkInspector.TryInspectActiveLink(_activeJoinAdapterId, supports6Ghz);

            if (IsHosting && ActiveHost is { } host)
            {
                return WindowsWlanLinkInspector.TryInspectHostedHotspotAdapter(
                    host.Ssid,
                    host.ActiveBand,
                    cap);
            }

            if (wlanTelemetry != null)
            {
                return wlanTelemetry;
            }

            HotspotActiveLinkTelemetry? nativeTelemetry = await _joinEngine
                .TryGetNativeTelemetryAsync(_activeJoinAdapterId, cancellationToken)
                .ConfigureAwait(false);
            if (nativeTelemetry != null)
            {
                return nativeTelemetry with
                {
                    ActiveWifiAdapterCount = Math.Max(nativeTelemetry.ActiveWifiAdapterCount, CountUpWifiAdapters())
                };
            }

            return null;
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
        if (!GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(ssid))
        {
            return;
        }

        lock (_ephemeralLock) _joinedEphemeralSsids.Remove(ssid);
        _activeJoinAdapterId = null;

        try
        {
            _ = WindowsWlanProfileManager.DeleteProfile(ssid, adapterId: null);
        }
        catch { }

        try
        {
            HashSet<string> remaining = WindowsWlanProfileManager.ListSavedProfileSsids();
            if (remaining.Contains(ssid, StringComparer.OrdinalIgnoreCase))
            {
                _ = await RunNetshAsync(["wlan", "delete", "profile", $"name={ssid}"], CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort cleanup of ephemeral Hotspot Share profile.
        }
    }

    public async Task RecoverOrphanedHotspotStateAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || !OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            await _hostEngine.RecoverOrphanedHotspotConfigAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch { }

        try
        {
            _ = WindowsWlanProfileManager.DeleteAllDisconnectedEphemeralProfiles(
                GlideHotspotBridgeCodec.IsEphemeralHotspotSsid);
        }
        catch { }

        try
        {
            string? connectedSsid = WindowsWlanProfileManager.TryCaptureConnectedProfileNative(out PreviousNetworkSnapshot? connected)
                ? connected?.Ssid
                : null;
            foreach (string profileName in WindowsWlanProfileManager.ListSavedProfileSsids())
            {
                if (!GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(profileName)) continue;
                if (!string.IsNullOrWhiteSpace(connectedSsid) &&
                    string.Equals(profileName, connectedSsid, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                _ = await RunNetshAsync(["wlan", "delete", "profile", $"name={profileName}"], CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch { }
    }

    private async Task CleanupEphemeralIfDisconnectedAsync(string ssid)
    {
        try
        {
            string? connectedSsid = WindowsWlanProfileManager.TryCaptureConnectedProfileNative(out PreviousNetworkSnapshot? connected)
                ? connected?.Ssid
                : null;
            if (!string.IsNullOrWhiteSpace(connectedSsid) &&
                string.Equals(connectedSsid, ssid, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            await CleanupEphemeralProfileAsync(ssid, CancellationToken.None).ConfigureAwait(false);
        }
        catch { }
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
        string? previousGateway,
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

            (string? localIp, string? gwIp, bool everAssociated) = await WaitForClientWifiIpOnSsidAsync(
                ssid, previousSsid, previousIp, previousGateway, cancellationToken)
                .ConfigureAwait(false);
            if (gwIp == null && localIp != null)
            {
                (_, gwIp) = WindowsWlanProfileManager.ResolveAdapterIpv4AndGateway(null);
            }
            if (localIp != null)
            {
                return new DesktopHotspotJoinResult(true, $"Connected to hotspot '{ssid}' ({localIp}).", localIp, null, gwIp);
            }
            return everAssociated
                ? new DesktopHotspotJoinResult(false, $"Joined '{ssid}', but waiting for an IPv4 address timed out.")
                : new DesktopHotspotJoinResult(false, $"Could not connect to '{ssid}'. Make sure Hotspot Share is still open on the other device and in range.");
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

    private async Task<(string? LocalIp, string? GatewayIp, bool EverAssociated)> WaitForClientWifiIpOnSsidAsync(
        string expectedSsid,
        string? previousSsid,
        string? previousIp,
        string? previousGateway,
        CancellationToken cancellationToken)
    {
        const int staleLeaseGraceMs = 3_500;
        const int gatewayGraceMs = 1_200;

        long startTick = Environment.TickCount64;
        long deadline = startTick + 18_000;
        long associateDeadline = startTick + 6_000;
        bool switchingSsid = !string.Equals(previousSsid, expectedSsid, StringComparison.Ordinal);
        bool sawIpCleared = false;
        long? firstUnchangedSeenAt = null;
        long? firstMissingGwSeenAt = null;
        bool everAssociated = false;

        while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
        {
            long now = Environment.TickCount64;
            string? activeSsid = await GetConnectedSsidAsync(cancellationToken).ConfigureAwait(false);
            (string? ip, string? gw) = WindowsWlanProfileManager.ResolveAdapterIpv4AndGateway(null);
            if (string.IsNullOrWhiteSpace(ip))
            {
                sawIpCleared = true;
                firstUnchangedSeenAt = null;
                firstMissingGwSeenAt = null;
            }

            if (string.Equals(activeSsid, expectedSsid, StringComparison.Ordinal))
            {
                everAssociated = true;
                if (!string.IsNullOrWhiteSpace(ip))
                {
                    bool ipChanged = !string.Equals(ip, previousIp, StringComparison.Ordinal);
                    bool gwChanged = !string.IsNullOrWhiteSpace(gw) &&
                                     !string.Equals(gw, previousGateway, StringComparison.Ordinal);
                    bool looksStale = switchingSsid &&
                                      !string.IsNullOrWhiteSpace(previousIp) &&
                                      !sawIpCleared &&
                                      !ipChanged &&
                                      !gwChanged;
                    if (looksStale)
                    {
                        firstUnchangedSeenAt ??= now;
                        if (now - firstUnchangedSeenAt.Value < staleLeaseGraceMs)
                        {
                            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                            continue;
                        }
                    }

                    if (string.IsNullOrWhiteSpace(gw))
                    {
                        firstMissingGwSeenAt ??= now;
                        if (now - firstMissingGwSeenAt.Value < gatewayGraceMs)
                        {
                            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                            continue;
                        }
                    }

                    return (ip, gw, true);
                }
            }
            else if (!everAssociated && now >= associateDeadline)
            {
                return (null, null, false);
            }

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(await GetConnectedSsidAsync(cancellationToken).ConfigureAwait(false), expectedSsid, StringComparison.Ordinal))
        {
            (string? finalIp, string? finalGw) = WindowsWlanProfileManager.ResolveAdapterIpv4AndGateway(null);
            bool finalStale = switchingSsid &&
                              !string.IsNullOrWhiteSpace(previousIp) &&
                              !sawIpCleared &&
                              string.Equals(finalIp, previousIp, StringComparison.Ordinal) &&
                              string.Equals(finalGw, previousGateway, StringComparison.Ordinal);
            if (finalStale && (firstUnchangedSeenAt == null || Environment.TickCount64 - firstUnchangedSeenAt.Value < staleLeaseGraceMs))
            {
                return (null, null, true);
            }
            return (finalIp, finalGw, true);
        }
        return (null, null, everAssociated);
    }

    public const string DefaultWindowsIcsHostIp = "192.168.137.1";

    public static string? FindActiveWindowsHotspotIp() =>
        FindWindowsHotspotIpCore(requireOperationalUp: true);

    public static string? FindDormantWindowsHotspotIp() =>
        FindWindowsHotspotIpCore(requireOperationalUp: false);

    /// <summary>
    /// Resolves the Windows Mobile Hotspot host IPv4 address even before the first Wi-Fi station
    /// associates (when <c>Microsoft Wi-Fi Direct Virtual Adapter</c> may still report
    /// <see cref="OperationalStatus.Down"/>). Reads live adapter state first, then dormant virtual
    /// adapter static IPv4, then Windows ICS <c>SharedAccess\Parameters\ScopeAddress</c>, falling
    /// back to <c>192.168.137.1</c>.
    /// </summary>
    public static string ResolveWindowsHotspotHostIpOrDefault()
    {
        string? live = FindActiveWindowsHotspotIp();
        if (!string.IsNullOrWhiteSpace(live)) return live;

        string? dormant = FindDormantWindowsHotspotIp();
        if (!string.IsNullOrWhiteSpace(dormant)) return dormant;

        if (OperatingSystem.IsWindows())
        {
            try
            {
                string? scope = Microsoft.Win32.Registry.GetValue(
                    @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters",
                    "ScopeAddress",
                    null) as string;
                if (!string.IsNullOrWhiteSpace(scope) &&
                    IPAddress.TryParse(scope.Trim(), out IPAddress? parsed) &&
                    parsed.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(parsed) &&
                    !parsed.Equals(IPAddress.Any))
                {
                    byte[] b = parsed.GetAddressBytes();
                    if (!(b[0] == 169 && b[1] == 254))
                    {
                        return parsed.ToString();
                    }
                }
            }
            catch { }
        }

        return DefaultWindowsIcsHostIp;
    }

    private static string? FindWindowsHotspotIpCore(bool requireOperationalUp)
    {
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (requireOperationalUp && ni.OperationalStatus != OperationalStatus.Up) continue;
                bool isHotspot =
                    ni.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) ||
                    ni.Description.Contains("Hosted Network", StringComparison.OrdinalIgnoreCase) ||
                    ni.Name.Contains("Local Area Connection*", StringComparison.OrdinalIgnoreCase);
                if (!isHotspot) continue;

                foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(ua.Address) || ua.Address.Equals(IPAddress.Any)) continue;
                    byte[] b = ua.Address.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254) continue;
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
        string[] ephemeralToClean;
        lock (_ephemeralLock)
        {
            ephemeralToClean = _joinedEphemeralSsids.ToArray();
            _joinedEphemeralSsids.Clear();
        }
        if (_networkSubscribed)
        {
            _networkSubscribed = false;
            try { NetworkInformation.NetworkStatusChanged -= OnNetworkStatusChanged; } catch { }
        }
        _hostEngine.Dispose();
        foreach (string ssid in ephemeralToClean)
        {
            try { _ = WindowsWlanProfileManager.DeleteProfile(ssid, adapterId: null); } catch { }
        }
        _gate.Dispose();
    }
}
