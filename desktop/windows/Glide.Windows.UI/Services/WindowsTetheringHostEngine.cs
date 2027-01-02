using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Glide.Core.Discovery;
using Glide.Core.Pairing;
using Glide.Desktop.Network;
using Windows.Devices.WiFiDirect;
using Windows.Foundation.Metadata;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;
using Windows.Security.Credentials;

namespace Glide.Windows.UI.Services;

/// <summary>
/// Pure native in-process WinRT hotspot host engine for Hotspot Share on Windows.
/// Eliminates PowerShell subprocesses, temp scripts, and reflection-based <c>AsTask</c> calls,
/// producing typed <see cref="DirectBridgeFailure"/> diagnostics for every capability/operation status.
/// </summary>
public sealed class WindowsTetheringHostEngine : IDisposable
{
    private readonly List<WiFiDirectDevice> _wfdDevices = [];
    private readonly Lock _wfdLock = new();
    private readonly Lock _dhcpLock = new();
    private readonly WindowsBleBridgeAdvertiser _bleAdvertiser = new();
    private readonly WindowsHotspotApBackupStore _apBackupStore;
    private WiFiDirectAdvertisementPublisher? _publisher;
    private WiFiDirectConnectionListener? _listener;
    private NetworkOperatorTetheringManager? _tetherManager;
    private HotspotDhcpResponder? _dhcpResponder;
    private Timer? _dhcpWatchdog;
    private IPAddress? _activeHostIp;
    private bool _startedTether;
    private bool _restoreOriginalConfig;
    private string? _origSsid;
    private string? _origPassphrase;
    private TetheringWiFiBand? _origBand;
    private bool? _sixGhzCache;
    private bool _disposed;

    public WindowsTetheringHostEngine() : this(new WindowsHotspotApBackupStore())
    {
    }

    internal WindowsTetheringHostEngine(WindowsHotspotApBackupStore apBackupStore)
    {
        _apBackupStore = apBackupStore ?? throw new ArgumentNullException(nameof(apBackupStore));
    }

    public bool IsActive => _startedTether || _publisher != null;

    public static DirectBridgeFailure MapTetheringCapability(string capabilityName) => capabilityName switch
    {
        nameof(TetheringCapability.DisabledByGroupPolicy) => new(
            DirectBridgeFailureCode.HotspotDisabledByPolicy,
            "Mobile Hotspot blocked by policy",
            "Your organization's group policy disables Windows Mobile Hotspot on this PC.",
            DirectBridgeFixAction.OpenMobileHotspotSettings,
            $"TetheringCapability={capabilityName}"),
        nameof(TetheringCapability.DisabledByHardwareLimitation) => new(
            DirectBridgeFailureCode.HotspotUnsupportedByHardware,
            "Wi-Fi adapter cannot host a hotspot",
            "This PC's Wi-Fi hardware or driver does not support hosting an offline hotspot.",
            DirectBridgeFixAction.OpenMobileHotspotSettings,
            $"TetheringCapability={capabilityName}"),
        nameof(TetheringCapability.DisabledByOperator) => new(
            DirectBridgeFailureCode.HotspotDisabledByPolicy,
            "Mobile Hotspot disabled by carrier",
            "Mobile operator settings block hotspot sharing on this connection profile.",
            DirectBridgeFixAction.OpenMobileHotspotSettings,
            $"TetheringCapability={capabilityName}"),
        nameof(TetheringCapability.DisabledBySku) => new(
            DirectBridgeFailureCode.HotspotUnsupportedByHardware,
            "Mobile Hotspot unavailable on this Windows edition",
            "This edition of Windows does not allow hosting a Mobile Hotspot.",
            DirectBridgeFixAction.OpenMobileHotspotSettings,
            $"TetheringCapability={capabilityName}"),
        nameof(TetheringCapability.DisabledByRequiredAppNotInstalled) => new(
            DirectBridgeFailureCode.HelperUnavailable,
            "Hotspot component missing",
            "A required Windows hotspot component is missing or disabled.",
            DirectBridgeFixAction.OpenMobileHotspotSettings,
            $"TetheringCapability={capabilityName}"),
        _ => new(
            DirectBridgeFailureCode.HotspotNoShareableConnection,
            "No hotspot-capable connection profile",
            "Turn on Wi-Fi (or check Mobile Hotspot settings) and try hosting again.",
            DirectBridgeFixAction.OpenMobileHotspotSettings,
            $"TetheringCapability={capabilityName}")
    };

    public static DirectBridgeFailure MapTetheringOperationResult(string statusName, string? additionalMessage)
    {
        string detail = string.IsNullOrWhiteSpace(additionalMessage)
            ? $"TetheringOperationStatus={statusName}"
            : $"TetheringOperationStatus={statusName}; {additionalMessage.Trim()}";

        return statusName switch
        {
            nameof(TetheringOperationStatus.WiFiDeviceOff) => new(
                DirectBridgeFailureCode.WifiRadioOff,
                "Wi-Fi is turned off",
                "Turn on Wi-Fi to host Hotspot Share.",
                DirectBridgeFixAction.OpenWifiSettings,
                detail),
            nameof(TetheringOperationStatus.BandInterference) or nameof(TetheringOperationStatus.OperationInProgress) => new(
                DirectBridgeFailureCode.BandUnsupported,
                "Requested Wi-Fi band is unavailable",
                "Your Wi-Fi adapter is busy or cannot host on this band right now. Try 2.4 GHz Long-Range or retry.",
                DirectBridgeFixAction.SwitchTo24Ghz,
                detail),
            nameof(TetheringOperationStatus.EntitlementCheckFailure) => new(
                DirectBridgeFailureCode.HotspotDisabledByPolicy,
                "Hotspot entitlement check failed",
                "Windows could not authorize Mobile Hotspot on this connection profile.",
                DirectBridgeFixAction.OpenMobileHotspotSettings,
                detail),
            nameof(TetheringOperationStatus.BluetoothDeviceOff) => new(
                DirectBridgeFailureCode.WifiRadioOff,
                "Wireless radio is turned off",
                "Enable Wi-Fi on this PC and try again.",
                DirectBridgeFixAction.OpenWifiSettings,
                detail),
            _ => new(
                DirectBridgeFailureCode.HotspotUnsupportedByHardware,
                "Could not start hotspot",
                string.IsNullOrWhiteSpace(additionalMessage)
                    ? "Windows could not start the offline Wi-Fi hotspot on this adapter."
                    : additionalMessage.Trim(),
                DirectBridgeFixAction.OpenMobileHotspotSettings,
                detail)
        };
    }

    public Task<BridgePreflightReport> CheckPreflightAsync(CancellationToken cancellationToken = default)
    {
        BridgeFirewallStatus fw = WindowsFirewallReadiness.CheckCurrent(requireDhcpServerPort: true);
        bool supports6Ghz = IsSixGigahertzSupported();
        bool supports5Ghz = true;

        try
        {
            IReadOnlyList<ConnectionProfile> profiles = OrderCandidateProfiles();
            if (profiles.Count == 0)
            {
                return Task.FromResult(new BridgePreflightReport(
                    IsReady: false,
                    BlockingFailure: new DirectBridgeFailure(
                        DirectBridgeFailureCode.HotspotNoShareableConnection,
                        "No network profiles found",
                        "Turn on Wi-Fi or connect a network adapter to host Hotspot Share.",
                        DirectBridgeFixAction.OpenWifiSettings,
                        "NetworkInformation.GetConnectionProfiles() returned 0 entries."),
                    FirewallStatus: fw,
                    Supports5Ghz: false,
                    Supports6Ghz: false,
                    Summary: "No network profiles found."));
            }

            bool anyEnabled = false;
            TetheringCapability? lastDenied = null;
            foreach (ConnectionProfile profile in profiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    TetheringCapability cap = NetworkOperatorTetheringManager.GetTetheringCapabilityFromConnectionProfile(profile);
                    if (cap == TetheringCapability.Enabled)
                    {
                        anyEnabled = true;
                        supports5Ghz = CheckFiveGigahertzSupportedSafe(profile);
                        break;
                    }
                    lastDenied ??= cap;
                }
                catch { }
            }

            if (!anyEnabled)
            {
                // Still allow Wi-Fi Direct fallback if a Wi-Fi adapter exists; surface capability detail in summary.
                DirectBridgeFailure failure = MapTetheringCapability((lastDenied ?? TetheringCapability.DisabledDueToUnknownCause).ToString());
                return Task.FromResult(new BridgePreflightReport(
                    IsReady: true,
                    BlockingFailure: null,
                    FirewallStatus: fw,
                    Supports5Ghz: false,
                    Supports6Ghz: false,
                    Summary: $"Mobile Hotspot reported {failure.Code}; will attempt Wi-Fi Direct legacy AP fallback."));
            }

            string summary = fw.IsReady
                ? "Ready to host Hotspot Share."
                : fw.Detail;
            return Task.FromResult(new BridgePreflightReport(
                IsReady: true,
                BlockingFailure: null,
                FirewallStatus: fw,
                Supports5Ghz: supports5Ghz,
                Supports6Ghz: supports6Ghz,
                Summary: summary));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Task.FromResult(new BridgePreflightReport(
                IsReady: true,
                BlockingFailure: null,
                FirewallStatus: fw,
                Supports5Ghz: supports5Ghz,
                Supports6Ghz: supports6Ghz,
                Summary: $"Preflight warning: {ex.Message}"));
        }
    }

    public async Task<DesktopHotspotHostInfo> StartAsync(
        string ssid,
        string passphrase,
        HotspotBandPreference bandPreference,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await StopAsync().ConfigureAwait(false);

        TetheringWiFiBand[] bandOrder = BuildBandOrder(bandPreference);

        // When offline and preferring 5 GHz, trigger a single bounded Wi-Fi scan before
        // StartTetheringAsync so Windows populates 802.11d regulatory 5 GHz channels.
        if (bandPreference is HotspotBandPreference.SmartAuto5GhzPriority or HotspotBandPreference.FiveGhzHighSpeed)
        {
            await EnsureRegulatoryChannelsPopulatedAsync(cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<ConnectionProfile> profiles = OrderCandidateProfiles();
        DirectBridgeFailure? lastFailure = null;
        string activeBandLabel = "Auto";
        bool tetherStarted = false;
        string? bridgeInterfaceId = null;

        foreach (ConnectionProfile profile in profiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            NetworkOperatorTetheringManager? mgr;
            try
            {
                TetheringCapability cap = NetworkOperatorTetheringManager.GetTetheringCapabilityFromConnectionProfile(profile);
                if (cap != TetheringCapability.Enabled)
                {
                    lastFailure ??= MapTetheringCapability(cap.ToString());
                    continue;
                }
                mgr = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
            }
            catch (Exception ex)
            {
                lastFailure ??= new DirectBridgeFailure(
                    DirectBridgeFailureCode.HotspotUnsupportedByHardware,
                    "Could not create hotspot manager",
                    ex.Message,
                    DirectBridgeFixAction.OpenMobileHotspotSettings,
                    ex.ToString());
                continue;
            }

            try
            {
                if (mgr.TetheringOperationalState == TetheringOperationalState.On)
                {
                    _ = await mgr.StopTetheringAsync().AsTask(cancellationToken).ConfigureAwait(false);
                    await Task.Delay(350, cancellationToken).ConfigureAwait(false);
                }

                // Capture and persist the user's pre-Glide AP config before either session-scoped
                // or legacy tethering starts, so shutdown or crash recovery always restores it.
                CaptureOriginalApConfig(mgr);

                // Prefer Windows 11 session-scoped AP config (never overwrites user's saved Mobile Hotspot SSID/PSK).
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) && IsSessionAccessPointConfigSupported())
                {
                    (bool ok, string bandLabel, DirectBridgeFailure? fail) =
                        await TryStartWithSessionConfigAsync(mgr, ssid, passphrase, bandOrder, cancellationToken)
                            .ConfigureAwait(false);
                    if (ok)
                    {
                        _tetherManager = mgr;
                        _startedTether = true;
                        _restoreOriginalConfig = true;
                        activeBandLabel = bandLabel;
                        tetherStarted = true;
                        bridgeInterfaceId = profile.NetworkAdapter?.NetworkAdapterId.ToString();
                        break;
                    }
                    lastFailure = fail ?? lastFailure;
                }

                if (!tetherStarted)
                {
                    (bool ok, string bandLabel, DirectBridgeFailure? fail) =
                        await TryStartWithLegacyConfigAsync(mgr, ssid, passphrase, bandOrder, cancellationToken)
                            .ConfigureAwait(false);
                    if (ok)
                    {
                        _tetherManager = mgr;
                        _startedTether = true;
                        activeBandLabel = bandLabel;
                        tetherStarted = true;
                        bridgeInterfaceId = profile.NetworkAdapter?.NetworkAdapterId.ToString();
                        break;
                    }
                    lastFailure = fail ?? lastFailure;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastFailure = new DirectBridgeFailure(
                    DirectBridgeFailureCode.Unknown,
                    "Hotspot start error",
                    ex.Message,
                    DirectBridgeFixAction.OpenMobileHotspotSettings,
                    ex.ToString());
            }
        }

        // Fallback to in-process Wi-Fi Direct Legacy Access Point (2.4 GHz) unless user pinned 5 GHz only.
        string effectiveSsid = ssid;
        string effectivePassphrase = passphrase;
        if (!tetherStarted && bandPreference != HotspotBandPreference.FiveGhzHighSpeed)
        {
            string wfdSsid = ssid;
            string wfdPassphrase = passphrase;
            if (!wfdSsid.StartsWith(GlideHotspotBridgeCodec.PhoneDirectSsidPrefix, StringComparison.Ordinal) &&
                GlideHotspotBridgeCodec.TryParseBridgeSsid(ssid, out GlideBridgeBeaconInfo parsedBridge))
            {
                GlideBridgeCredentials wfdCreds = GlideHotspotBridgeCodec.CreatePhoneDirectSessionCredentials(
                    parsedBridge.HostDisplayName,
                    parsedBridge.SessionNonce);
                wfdSsid = wfdCreds.Ssid;
                wfdPassphrase = wfdCreds.Passphrase;
            }

            (bool wfdOk, DirectBridgeFailure? wfdFail) = await TryStartWifiDirectLegacyApAsync(wfdSsid, wfdPassphrase, cancellationToken)
                .ConfigureAwait(false);
            if (wfdOk)
            {
                tetherStarted = true;
                activeBandLabel = "2.4 GHz";
                effectiveSsid = wfdSsid;
                effectivePassphrase = wfdPassphrase;
            }
            else
            {
                lastFailure ??= wfdFail;
            }
        }

        if (!tetherStarted)
        {
            DirectBridgeFailure finalFailure = lastFailure ?? new DirectBridgeFailure(
                DirectBridgeFailureCode.HotspotUnsupportedByHardware,
                "Hotspot Share unavailable",
                "Windows Mobile Hotspot and Wi-Fi Direct Access Point are unavailable on this adapter for the selected band.",
                bandPreference == HotspotBandPreference.FiveGhzHighSpeed
                    ? DirectBridgeFixAction.SwitchTo24Ghz
                    : DirectBridgeFixAction.OpenMobileHotspotSettings,
                $"Tried {profiles.Count} connection profile(s) with preference {bandPreference}.");
            return new DesktopHotspotHostInfo(
                Ssid: ssid,
                Passphrase: passphrase,
                Security: HotspotInvitationCodec.SecurityWpa2,
                IsExternalSystemHotspot: false,
                LocalIpAddress: null,
                ActiveBand: "Auto",
                FallbackReason: null,
                BridgeInterfaceId: null,
                Failure: finalFailure);
        }

        string? ip = await WaitForHotspotIpAsync(_startedTether, cancellationToken).ConfigureAwait(false);
        if (IPAddress.TryParse(ip, out IPAddress? hostIp))
        {
            lock (_dhcpLock)
            {
                _activeHostIp = hostIp;
            }

            // Try binding the embedded DHCPv4 responder immediately if the virtual adapter is already Up;
            // otherwise the background watchdog binds within 1.5s as soon as the first station brings it Up
            // without stalling Hotspot Share startup or QR rendering.
            _ = TryEnsureDhcpResponder(hostIp);

            lock (_dhcpLock)
            {
                _dhcpWatchdog?.Dispose();
                _dhcpWatchdog = new Timer(
                    _ => EnsureDhcpWatchdogTick(),
                    null,
                    TimeSpan.FromMilliseconds(1500),
                    TimeSpan.FromMilliseconds(1500));
            }
        }

        // Always inspect the real hosted adapter band so Intel/OEM drivers that silently
        // fall back from 5 GHz to 2.4 GHz report the true hardware band before a peer joins.
        WifiCapabilityProfile hostedCap = WindowsWlanLinkInspector.InspectLocalCapability(IsSixGigahertzSupported());
        HotspotActiveLinkTelemetry? hostedTel = WindowsWlanLinkInspector.TryInspectHostedHotspotAdapter(effectiveSsid, activeBandLabel, hostedCap);
        if (hostedTel != null && !string.Equals(hostedTel.Band, "Auto", StringComparison.OrdinalIgnoreCase))
        {
            activeBandLabel = hostedTel.Band;
        }

        bool bleStarted = _bleAdvertiser.TryStart(effectiveSsid);

        var notes = new List<string>(2);
        if (bandPreference == HotspotBandPreference.SmartAuto5GhzPriority &&
            string.Equals(activeBandLabel, "2.4 GHz", StringComparison.OrdinalIgnoreCase))
        {
            notes.Add("Windows restricted PC-hosted 5 GHz offline — start Hotspot Share on your 5 GHz phone and join from this PC for maximum Wi-Fi 6 speed.");
        }
        if (!bleStarted)
        {
            notes.Add("Bluetooth is off on this PC — turn on Bluetooth for automatic phone discovery, or connect in Wi-Fi settings.");
        }
        string? fallbackReason = notes.Count > 0 ? string.Join(" ", notes) : null;

        return new DesktopHotspotHostInfo(
            Ssid: effectiveSsid,
            Passphrase: effectivePassphrase,
            Security: HotspotInvitationCodec.SecurityWpa2,
            IsExternalSystemHotspot: false,
            LocalIpAddress: ip,
            ActiveBand: activeBandLabel,
            FallbackReason: fallbackReason,
            BridgeInterfaceId: bridgeInterfaceId);
    }

    public async Task StopAsync()
    {
        _bleAdvertiser.Stop();

        HotspotDhcpResponder? dhcp;
        Timer? watchdog;
        lock (_dhcpLock)
        {
            _activeHostIp = null;
            watchdog = _dhcpWatchdog;
            _dhcpWatchdog = null;
            dhcp = _dhcpResponder;
            _dhcpResponder = null;
        }
        try { watchdog?.Dispose(); } catch { }
        try { dhcp?.Dispose(); } catch { }

        List<WiFiDirectDevice> toDispose;
        lock (_wfdLock)
        {
            toDispose = [.. _wfdDevices];
            _wfdDevices.Clear();
        }
        foreach (WiFiDirectDevice dev in toDispose)
        {
            try { dev.Dispose(); } catch { }
        }

        WiFiDirectConnectionListener? listener = _listener;
        _listener = null;
        if (listener != null)
        {
            try { listener.ConnectionRequested -= OnWiFiDirectConnectionRequested; } catch { }
        }

        WiFiDirectAdvertisementPublisher? publisher = _publisher;
        _publisher = null;
        if (publisher != null)
        {
            try { publisher.Stop(); } catch { }
        }

        NetworkOperatorTetheringManager? mgr = _tetherManager;
        bool started = _startedTether;
        bool restore = _restoreOriginalConfig;
        string? origSsid = _origSsid;
        string? origPsk = _origPassphrase;
        TetheringWiFiBand? origBand = _origBand;

        _tetherManager = null;
        _startedTether = false;
        _restoreOriginalConfig = false;
        _origSsid = null;
        _origPassphrase = null;
        _origBand = null;

        if (started && mgr != null)
        {
            try
            {
                _ = await mgr.StopTetheringAsync().AsTask().ConfigureAwait(false);
            }
            catch { }

            if (restore)
            {
                _ = await RestoreAccessPointConfigAsync(mgr, origSsid, origPsk, origBand, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
    }

    public async Task<bool> RecoverOrphanedHotspotConfigAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || IsActive || !OperatingSystem.IsWindows())
        {
            return false;
        }

        WindowsHotspotApBackup? backup = _apBackupStore.TryLoad();
        foreach (ConnectionProfile profile in OrderCandidateProfiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            NetworkOperatorTetheringManager mgr;
            try
            {
                if (NetworkOperatorTetheringManager.GetTetheringCapabilityFromConnectionProfile(profile) != TetheringCapability.Enabled)
                {
                    continue;
                }
                mgr = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
            }
            catch
            {
                continue;
            }

            try
            {
                if (mgr.TetheringOperationalState == TetheringOperationalState.On)
                {
                    return false;
                }

                NetworkOperatorTetheringAccessPointConfiguration current = mgr.GetCurrentAccessPointConfiguration();
                bool isStuckOnEphemeral = GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(current.Ssid);
                if (backup == null && !isStuckOnEphemeral)
                {
                    return false;
                }

                return await RestoreAccessPointConfigAsync(
                    mgr,
                    backup?.Ssid,
                    backup?.Passphrase,
                    ParseBandOrNull(backup?.BandName),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    internal static string BuildFallbackDefaultHotspotSsid(string? machineName)
    {
        if (string.IsNullOrWhiteSpace(machineName))
        {
            return "Windows";
        }

        var sb = new StringBuilder(Math.Min(32, machineName.Length));
        foreach (char ch in machineName.Trim())
        {
            if (!char.IsControl(ch))
            {
                sb.Append(ch);
            }
        }

        string sanitized = sb.ToString().Trim();
        while (sanitized.Length > 0 && Encoding.UTF8.GetByteCount(sanitized) > 32)
        {
            sanitized = sanitized[..^1].TrimEnd();
        }

        if (string.IsNullOrWhiteSpace(sanitized) || GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(sanitized))
        {
            return "Windows";
        }

        return sanitized;
    }

    private void CaptureOriginalApConfig(NetworkOperatorTetheringManager mgr)
    {
        try
        {
            NetworkOperatorTetheringAccessPointConfiguration current = mgr.GetCurrentAccessPointConfiguration();
            if (!string.IsNullOrWhiteSpace(current.Ssid) &&
                !GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(current.Ssid) &&
                !string.IsNullOrEmpty(current.Passphrase) &&
                current.Passphrase.Length >= 8)
            {
                _apBackupStore.SaveIfNotPresent(current.Ssid, current.Passphrase, current.Band.ToString());
                _origSsid = current.Ssid;
                _origPassphrase = current.Passphrase;
                _origBand = current.Band;
                return;
            }
        }
        catch { }

        WindowsHotspotApBackup? saved = _apBackupStore.TryLoad();
        if (saved != null)
        {
            _origSsid = saved.Ssid;
            _origPassphrase = saved.Passphrase;
            _origBand = ParseBandOrNull(saved.BandName);
        }
    }

    private async Task<bool> RestoreAccessPointConfigAsync(
        NetworkOperatorTetheringManager mgr,
        string? origSsid,
        string? origPsk,
        TetheringWiFiBand? origBand,
        CancellationToken cancellationToken)
    {
        NetworkOperatorTetheringAccessPointConfiguration current;
        try
        {
            current = mgr.GetCurrentAccessPointConfiguration();
        }
        catch
        {
            return false;
        }

        string? targetSsid = null;
        string? targetPsk = null;
        TetheringWiFiBand? targetBand = null;

        if (!string.IsNullOrWhiteSpace(origSsid) &&
            !GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(origSsid) &&
            !string.IsNullOrEmpty(origPsk) &&
            origPsk.Length >= 8)
        {
            targetSsid = origSsid;
            targetPsk = origPsk;
            targetBand = origBand;
        }
        else if (_apBackupStore.TryLoad() is { } saved)
        {
            targetSsid = saved.Ssid;
            targetPsk = saved.Passphrase;
            targetBand = ParseBandOrNull(saved.BandName);
        }
        else if (GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(current.Ssid))
        {
            targetSsid = BuildFallbackDefaultHotspotSsid(Environment.MachineName);
            targetPsk = !string.IsNullOrEmpty(current.Passphrase) && current.Passphrase.Length >= 8
                ? current.Passphrase
                : CreateFallbackPassphrase();
            targetBand = TetheringWiFiBand.Auto;
        }

        if (string.IsNullOrWhiteSpace(targetSsid) || string.IsNullOrEmpty(targetPsk) || targetPsk.Length < 8)
        {
            if (!GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(current.Ssid))
            {
                _apBackupStore.Clear();
                return true;
            }
            return false;
        }

        if (string.Equals(current.Ssid, targetSsid, StringComparison.Ordinal) &&
            !GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(current.Ssid))
        {
            _apBackupStore.Clear();
            return true;
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                NetworkOperatorTetheringAccessPointConfiguration cfg = mgr.GetCurrentAccessPointConfiguration();
                cfg.Ssid = targetSsid;
                cfg.Passphrase = targetPsk;
                if (targetBand.HasValue && cfg.IsBandSupported(targetBand.Value))
                {
                    cfg.Band = targetBand.Value;
                }
                else
                {
                    cfg.Band = TetheringWiFiBand.Auto;
                }

                await mgr.ConfigureAccessPointAsync(cfg).AsTask(cancellationToken).ConfigureAwait(false);

                NetworkOperatorTetheringAccessPointConfiguration verify = mgr.GetCurrentAccessPointConfiguration();
                if (string.Equals(verify.Ssid, targetSsid, StringComparison.Ordinal) &&
                    !GlideHotspotBridgeCodec.IsEphemeralHotspotSsid(verify.Ssid))
                {
                    _apBackupStore.Clear();
                    return true;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Retry after short settle delay for icssvc.
            }

            if (attempt < 2)
            {
                try { await Task.Delay(250, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch { }
            }
        }

        return false;
    }

    private static TetheringWiFiBand? ParseBandOrNull(string? bandName) =>
        !string.IsNullOrWhiteSpace(bandName) && Enum.TryParse(bandName, ignoreCase: true, out TetheringWiFiBand parsed)
            ? parsed
            : null;

    private static string CreateFallbackPassphrase()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        Span<char> chars = stackalloc char[12];
        for (int i = 0; i < chars.Length; i++)
        {
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }
        return new string(chars);
    }

    public bool IsSixGigahertzSupported()
    {
        if (_sixGhzCache.HasValue) return _sixGhzCache.Value;
        try
        {
            bool supported =
                OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) &&
                IsSessionAccessPointConfigSupported() &&
                ApiInformation.IsEnumNamedValuePresent(
                    "Windows.Networking.NetworkOperators.TetheringWiFiBand",
                    "SixGigahertz") &&
                CheckSixGigahertzSupportedCore();
            _sixGhzCache = supported;
            return supported;
        }
        catch
        {
            _sixGhzCache = false;
            return false;
        }
    }

    [SupportedOSPlatform("windows10.0.26100.0")]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool CheckSixGigahertzSupportedCore()
    {
        var cfg = new NetworkOperatorTetheringSessionAccessPointConfiguration();
        return cfg.IsBandSupported(TetheringWiFiBand.SixGigahertz);
    }

    private static bool CheckFiveGigahertzSupportedSafe(ConnectionProfile profile)
    {
        try
        {
            NetworkOperatorTetheringManager mgr = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
            NetworkOperatorTetheringAccessPointConfiguration cfg = mgr.GetCurrentAccessPointConfiguration();
            return cfg.IsBandSupported(TetheringWiFiBand.FiveGigahertz);
        }
        catch
        {
            return true;
        }
    }

    private static bool IsSessionAccessPointConfigSupported()
    {
        try
        {
            return ApiInformation.IsTypePresent(
                "Windows.Networking.NetworkOperators.NetworkOperatorTetheringSessionAccessPointConfiguration");
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows10.0.26100.0")]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(bool Ok, string BandLabel, DirectBridgeFailure? Failure)> TryStartWithSessionConfigAsync(
        NetworkOperatorTetheringManager mgr,
        string ssid,
        string passphrase,
        TetheringWiFiBand[] bandOrder,
        CancellationToken cancellationToken)
    {
        bool hasPerfPriority = ApiInformation.IsTypePresent(
            "Windows.Networking.NetworkOperators.TetheringWiFiPerformancePriority");
        DirectBridgeFailure? lastFail = null;

        foreach (TetheringWiFiBand band in bandOrder)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var sessionCfg = new NetworkOperatorTetheringSessionAccessPointConfiguration();
                if (!sessionCfg.IsBandSupported(band)) continue;

                sessionCfg.Ssid = ssid;
                sessionCfg.Passphrase = passphrase;
                sessionCfg.Band = band;
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) && hasPerfPriority)
                {
                    TryApplyPerformancePriority(sessionCfg);
                }

                NetworkOperatorTetheringOperationResult result = await mgr
                    .StartTetheringAsync(sessionCfg)
                    .AsTask(cancellationToken)
                    .ConfigureAwait(false);
                if (result.Status == TetheringOperationStatus.Success)
                {
                    return (true, FormatBandLabel(band), null);
                }

                lastFail = MapTetheringOperationResult(result.Status.ToString(), result.AdditionalErrorMessage);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastFail = new DirectBridgeFailure(
                    DirectBridgeFailureCode.Unknown,
                    "Could not start hotspot session",
                    ex.Message,
                    DirectBridgeFixAction.OpenMobileHotspotSettings,
                    ex.ToString());
            }
        }

        return (false, "Auto", lastFail);
    }

    [SupportedOSPlatform("windows10.0.26100.0")]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TryApplyPerformancePriority(NetworkOperatorTetheringSessionAccessPointConfiguration cfg)
    {
        try
        {
            cfg.PerformancePriority = TetheringWiFiPerformancePriority.TetheringOverStation;
        }
        catch { }
    }

    private async Task<(bool Ok, string BandLabel, DirectBridgeFailure? Failure)> TryStartWithLegacyConfigAsync(
        NetworkOperatorTetheringManager mgr,
        string ssid,
        string passphrase,
        TetheringWiFiBand[] bandOrder,
        CancellationToken cancellationToken)
    {
        NetworkOperatorTetheringAccessPointConfiguration cfg = mgr.GetCurrentAccessPointConfiguration();
        string? prevSsid = _origSsid ?? cfg.Ssid;
        string? prevPsk = _origPassphrase ?? cfg.Passphrase;
        TetheringWiFiBand? prevBand = _origBand ?? cfg.Band;
        DirectBridgeFailure? lastFail = null;
        bool configMutated = false;
        bool succeeded = false;

        try
        {
            foreach (TetheringWiFiBand band in bandOrder)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (!cfg.IsBandSupported(band)) continue;
                    cfg.Ssid = ssid;
                    cfg.Passphrase = passphrase;
                    cfg.Band = band;
                    configMutated = true;
                    await mgr.ConfigureAccessPointAsync(cfg).AsTask(cancellationToken).ConfigureAwait(false);

                    NetworkOperatorTetheringOperationResult res = await mgr
                        .StartTetheringAsync()
                        .AsTask(cancellationToken)
                        .ConfigureAwait(false);
                    if (res.Status == TetheringOperationStatus.Success)
                    {
                        _restoreOriginalConfig = true;
                        _origSsid = prevSsid;
                        _origPassphrase = prevPsk;
                        _origBand = prevBand;
                        succeeded = true;
                        return (true, FormatBandLabel(band), null);
                    }

                    lastFail = MapTetheringOperationResult(res.Status.ToString(), res.AdditionalErrorMessage);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastFail = new DirectBridgeFailure(
                        DirectBridgeFailureCode.Unknown,
                        "Could not configure hotspot",
                        ex.Message,
                        DirectBridgeFixAction.OpenMobileHotspotSettings,
                        ex.ToString());
                }
            }
        }
        finally
        {
            if (!succeeded && configMutated)
            {
                _ = await RestoreAccessPointConfigAsync(mgr, prevSsid, prevPsk, prevBand, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }

        return (false, "Auto", lastFail);
    }

    private async Task<(bool Ok, DirectBridgeFailure? Failure)> TryStartWifiDirectLegacyApAsync(
        string ssid,
        string passphrase,
        CancellationToken cancellationToken)
    {
        WiFiDirectAdvertisementPublisher? publisher = null;
        WiFiDirectConnectionListener? listener = null;
        try
        {
            publisher = new WiFiDirectAdvertisementPublisher();
            listener = new WiFiDirectConnectionListener();
            listener.ConnectionRequested += OnWiFiDirectConnectionRequested;

            publisher.Advertisement.IsAutonomousGroupOwnerEnabled = true;
            publisher.Advertisement.ListenStateDiscoverability = WiFiDirectAdvertisementListenStateDiscoverability.Normal;
            publisher.Advertisement.LegacySettings.IsEnabled = true;
            publisher.Advertisement.LegacySettings.Ssid = ssid;
            publisher.Advertisement.LegacySettings.Passphrase = new PasswordCredential { Password = passphrase };
            publisher.Start();

            await Task.Delay(350, cancellationToken).ConfigureAwait(false);
            if (publisher.Status != WiFiDirectAdvertisementPublisherStatus.Aborted)
            {
                _publisher = publisher;
                _listener = listener;
                return (true, null);
            }

            listener.ConnectionRequested -= OnWiFiDirectConnectionRequested;
            try { publisher.Stop(); } catch { }
            return (false, new DirectBridgeFailure(
                DirectBridgeFailureCode.HotspotUnsupportedByHardware,
                "Wi-Fi Direct Access Point aborted",
                "This Wi-Fi driver aborted starting a Wi-Fi Direct legacy hotspot.",
                DirectBridgeFixAction.OpenMobileHotspotSettings,
                $"WiFiDirectAdvertisementPublisher.Status={publisher.Status}"));
        }
        catch (OperationCanceledException)
        {
            if (listener != null)
            {
                try { listener.ConnectionRequested -= OnWiFiDirectConnectionRequested; } catch { }
            }
            if (publisher != null)
            {
                try { publisher.Stop(); } catch { }
            }
            throw;
        }
        catch (Exception ex)
        {
            if (listener != null)
            {
                try { listener.ConnectionRequested -= OnWiFiDirectConnectionRequested; } catch { }
            }
            if (publisher != null)
            {
                try { publisher.Stop(); } catch { }
            }
            return (false, new DirectBridgeFailure(
                DirectBridgeFailureCode.HotspotUnsupportedByHardware,
                "Wi-Fi Direct Access Point unavailable",
                ex.Message,
                DirectBridgeFixAction.OpenMobileHotspotSettings,
                ex.ToString()));
        }
    }

    private void OnWiFiDirectConnectionRequested(
        WiFiDirectConnectionListener sender,
        WiFiDirectConnectionRequestedEventArgs args)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                WiFiDirectConnectionRequest? req = args.GetConnectionRequest();
                if (req == null) return;
                WiFiDirectDevice? dev = await WiFiDirectDevice
                    .FromIdAsync(req.DeviceInformation.Id)
                    .AsTask()
                    .ConfigureAwait(false);
                if (dev == null) return;
                lock (_wfdLock)
                {
                    if (_disposed || _publisher == null)
                    {
                        dev.Dispose();
                        return;
                    }
                    _wfdDevices.Add(dev);
                }
            }
            catch { }
        });
    }

    private static IReadOnlyList<ConnectionProfile> OrderCandidateProfiles()
    {
        var candidates = new List<ConnectionProfile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<ConnectionProfile> all = NetworkInformation.GetConnectionProfiles();
        NetworkConnectivityLevel[] order =
        [
            NetworkConnectivityLevel.InternetAccess,
            NetworkConnectivityLevel.LocalAccess,
            NetworkConnectivityLevel.ConstrainedInternetAccess,
            NetworkConnectivityLevel.None
        ];

        foreach (NetworkConnectivityLevel target in order)
        {
            foreach (ConnectionProfile profile in all)
            {
                NetworkConnectivityLevel lvl;
                try { lvl = profile.GetNetworkConnectivityLevel(); }
                catch { continue; }
                if (lvl != target) continue;
                string key = profile.NetworkAdapter != null
                    ? profile.NetworkAdapter.NetworkAdapterId.ToString()
                    : profile.ProfileName;
                if (seen.Add(key))
                {
                    candidates.Add(profile);
                }
            }
        }
        return candidates;
    }

    private static TetheringWiFiBand[] BuildBandOrder(HotspotBandPreference pref) => pref switch
    {
        HotspotBandPreference.FiveGhzHighSpeed => [TetheringWiFiBand.FiveGigahertz],
        HotspotBandPreference.TwoPointFourGhzLongRange => [TetheringWiFiBand.TwoPointFourGigahertz],
        HotspotBandPreference.SixGhzUltra =>
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) &&
            ApiInformation.IsEnumNamedValuePresent("Windows.Networking.NetworkOperators.TetheringWiFiBand", "SixGigahertz")
                ? BuildSixGhzBandOrder()
                : [TetheringWiFiBand.FiveGigahertz, TetheringWiFiBand.Auto],
        _ => [TetheringWiFiBand.FiveGigahertz, TetheringWiFiBand.Auto, TetheringWiFiBand.TwoPointFourGigahertz]
    };

    [SupportedOSPlatform("windows10.0.26100.0")]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static TetheringWiFiBand[] BuildSixGhzBandOrder() =>
        [TetheringWiFiBand.SixGigahertz, TetheringWiFiBand.FiveGigahertz, TetheringWiFiBand.Auto];

    private static string FormatBandLabel(TetheringWiFiBand band) => band.ToString() switch
    {
        nameof(TetheringWiFiBand.FiveGigahertz) => "5 GHz",
        nameof(TetheringWiFiBand.TwoPointFourGigahertz) => "2.4 GHz",
        "SixGigahertz" => "6 GHz",
        _ => "Auto"
    };

    private static async Task EnsureRegulatoryChannelsPopulatedAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Skip scan if already linked on 5 GHz or 6 GHz (regulatory country IE already active).
            (HotspotActiveLinkTelemetry? active, _) = WindowsWlanLinkInspector.TryInspectActiveLink();
            if (active != null && HotspotBandScorer.IsHighFrequencyBand(active.Band))
            {
                return;
            }

            using var scanCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            scanCts.CancelAfter(TimeSpan.FromMilliseconds(2500));

            global::Windows.Devices.WiFi.WiFiAccessStatus access = await global::Windows.Devices.WiFi.WiFiAdapter
                .RequestAccessAsync()
                .AsTask(scanCts.Token)
                .ConfigureAwait(false);
            if (access != global::Windows.Devices.WiFi.WiFiAccessStatus.Allowed)
            {
                return;
            }

            IReadOnlyList<global::Windows.Devices.WiFi.WiFiAdapter> adapters = await global::Windows.Devices.WiFi.WiFiAdapter
                .FindAllAdaptersAsync()
                .AsTask(scanCts.Token)
                .ConfigureAwait(false);
            if (adapters.Count > 0)
            {
                await adapters[0].ScanAsync().AsTask(scanCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Bounded regulatory pre-scan timed out; continue hosting attempt immediately.
        }
        catch
        {
            // Never block hosting on optional regulatory scan.
        }
    }

    private static async Task<string?> WaitForHotspotIpAsync(bool startedTether, CancellationToken cancellationToken)
    {
        // Poll briefly (750 ms) in case the virtual adapter is already OperationalStatus.Up;
        // when 0 clients are connected yet, many Windows drivers keep Microsoft Wi-Fi Direct Virtual Adapter
        // Down until the first station associates, so return the deterministic Windows ICS host IP immediately.
        long deadline = Environment.TickCount64 + 750;
        while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
        {
            string? ip = WindowsHotspotService.FindActiveWindowsHotspotIp();
            if (ip != null) return ip;
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        string? liveIp = WindowsHotspotService.FindActiveWindowsHotspotIp();
        if (liveIp != null) return liveIp;

        return startedTether
            ? WindowsHotspotService.ResolveWindowsHotspotHostIpOrDefault()
            : WindowsHotspotService.FindDormantWindowsHotspotIp();
    }

    private bool TryEnsureDhcpResponder(IPAddress hostIp)
    {
        lock (_dhcpLock)
        {
            if (_disposed || _activeHostIp == null || !_activeHostIp.Equals(hostIp))
            {
                return true;
            }
            if (_dhcpResponder != null)
            {
                return true;
            }
            if (HotspotDhcpResponder.IsSystemDhcpListeningOn(hostIp))
            {
                return true;
            }
            _dhcpResponder = HotspotDhcpResponder.TryStart(hostIp);
            return _dhcpResponder != null;
        }
    }

    private void EnsureDhcpWatchdogTick()
    {
        IPAddress? hostIp;
        lock (_dhcpLock)
        {
            if (_disposed || _dhcpResponder != null || _activeHostIp == null)
            {
                return;
            }
            hostIp = _activeHostIp;
        }
        _ = TryEnsureDhcpResponder(hostIp);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (IsActive || _tetherManager != null)
        {
            try { _ = Task.Run(StopAsync).Wait(TimeSpan.FromSeconds(4)); } catch { }
        }
        _bleAdvertiser.Dispose();
    }
}
