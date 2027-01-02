using Glide.Core.Pairing;
using Glide.Desktop.Network;
using Windows.Devices.WiFi;
using Windows.Networking.Connectivity;
using Windows.Security.Credentials;

namespace Glide.Windows.UI.Services;

/// <summary>
/// Locale-independent native WinRT <see cref="WiFiAdapter"/> scanner and joiner.
/// Reads SSID, BSSID, RSSI dBm, and channel frequency directly from Windows (no English <c>netsh</c>
/// parsing) and binds IPv4/gateway resolution strictly to the adapter that actually joined.
/// </summary>
public sealed class WindowsWiFiAdapterJoinEngine
{
    public static (string Band, int Channel) FrequencyKhzToBandAndChannel(int freqKhz)
    {
        int mhz = freqKhz / 1000;
        if (mhz == 2484) return ("2.4 GHz", 14);
        if (mhz is >= 2412 and <= 2472) return ("2.4 GHz", ((mhz - 2412) / 5) + 1);
        if (mhz is >= 5035 and <= 5895) return ("5 GHz", (mhz - 5000) / 5);
        if (mhz is >= 5955 and <= 7115) return ("6 GHz", ((mhz - 5955) / 5) + 1);
        return ("Auto", 0);
    }

    public static DirectBridgeFailure MapWifiConnectionStatus(string statusName, string ssid) => statusName switch
    {
        nameof(WiFiConnectionStatus.InvalidCredential) => new(
            DirectBridgeFailureCode.WrongCredential,
            "Wi-Fi password rejected",
            $"Could not authenticate to '{ssid}'. Verify the host is still running Glide Hotspot Share.",
            DirectBridgeFixAction.Retry,
            $"WiFiConnectionStatus={statusName}"),
        nameof(WiFiConnectionStatus.NetworkNotAvailable) => new(
            DirectBridgeFailureCode.BridgeNotFound,
            "Hotspot Share disappeared",
            $"'{ssid}' is no longer in range. Make sure the host laptop is still hosting Hotspot Share.",
            DirectBridgeFixAction.Retry,
            $"WiFiConnectionStatus={statusName}"),
        nameof(WiFiConnectionStatus.Timeout) => new(
            DirectBridgeFailureCode.AssociationTimeout,
            "Wi-Fi connection timed out",
            $"Connecting to '{ssid}' timed out. Move closer to the other laptop and retry.",
            DirectBridgeFixAction.Retry,
            $"WiFiConnectionStatus={statusName}"),
        nameof(WiFiConnectionStatus.AccessRevoked) => new(
            DirectBridgeFailureCode.LocationConsentRequired,
            "Wi-Fi permission denied",
            "Windows revoked Wi-Fi / Location access for Glide. Allow Location access for desktop apps in Settings.",
            DirectBridgeFixAction.OpenLocationPrivacy,
            $"WiFiConnectionStatus={statusName}"),
        nameof(WiFiConnectionStatus.UnsupportedAuthenticationProtocol) => new(
            DirectBridgeFailureCode.WrongCredential,
            "Unsupported Wi-Fi security mode",
            $"This adapter could not negotiate the security protocol advertised by '{ssid}'.",
            DirectBridgeFixAction.Retry,
            $"WiFiConnectionStatus={statusName}"),
        _ => new(
            DirectBridgeFailureCode.AssociationTimeout,
            "Could not connect to Hotspot Share",
            $"Windows failed to join '{ssid}' ({statusName}).",
            DirectBridgeFixAction.Retry,
            $"WiFiConnectionStatus={statusName}")
    };

    public static int RssiDbmToPercent(double rssiDbm) =>
        Math.Clamp((int)Math.Round(2.0 * (rssiDbm + 100.0)), 0, 100);

    public async Task<BridgePreflightReport> CheckPreflightAsync(CancellationToken cancellationToken = default)
    {
        BridgeFirewallStatus fw = WindowsFirewallReadiness.CheckCurrent();
        try
        {
            WiFiAccessStatus access = await WiFiAdapter.RequestAccessAsync().AsTask(cancellationToken).ConfigureAwait(false);
            if (access is WiFiAccessStatus.DeniedByUser or WiFiAccessStatus.DeniedBySystem)
            {
                return new BridgePreflightReport(
                    IsReady: false,
                    BlockingFailure: new DirectBridgeFailure(
                        DirectBridgeFailureCode.LocationConsentRequired,
                        "Location permission required for Wi-Fi scanning",
                        "Windows requires Location access for apps to scan and join nearby Wi-Fi Hotspot Share links.",
                        DirectBridgeFixAction.OpenLocationPrivacy,
                        $"WiFiAdapter.RequestAccessAsync()={access}"),
                    FirewallStatus: fw,
                    Supports5Ghz: false,
                    Supports6Ghz: false,
                    Summary: "Location permission required.");
            }

            IReadOnlyList<WiFiAdapter> adapters = await WiFiAdapter.FindAllAdaptersAsync().AsTask(cancellationToken).ConfigureAwait(false);
            if (adapters.Count == 0)
            {
                return new BridgePreflightReport(
                    IsReady: false,
                    BlockingFailure: new DirectBridgeFailure(
                        DirectBridgeFailureCode.NoWifiAdapter,
                        "No Wi-Fi adapter found",
                        "Hotspot Share requires a Wi-Fi adapter on this laptop.",
                        DirectBridgeFixAction.OpenWifiSettings,
                        "WiFiAdapter.FindAllAdaptersAsync() returned 0 adapters."),
                    FirewallStatus: fw,
                    Supports5Ghz: false,
                    Supports6Ghz: false,
                    Summary: "No Wi-Fi adapter found.");
            }

            return new BridgePreflightReport(
                IsReady: true,
                BlockingFailure: null,
                FirewallStatus: fw,
                Supports5Ghz: true,
                Supports6Ghz: false,
                Summary: fw.IsReady ? "Ready to join Hotspot Share." : fw.Detail);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Non-blocking fallback: netsh scanner remains available if WinRT WiFiAdapter cannot load.
            return new BridgePreflightReport(
                IsReady: true,
                BlockingFailure: null,
                FirewallStatus: fw,
                Supports5Ghz: true,
                Supports6Ghz: false,
                Summary: $"Native Wi-Fi check skipped ({ex.Message}); will use fallback scanner.");
        }
    }

    public Task<IReadOnlyList<DiscoveredHotspotNetwork>?> TryReadCachedNativeAsync(CancellationToken cancellationToken) =>
        ScanNativeCoreAsync(triggerActiveSweep: false, cancellationToken);

    public Task<IReadOnlyList<DiscoveredHotspotNetwork>?> TryScanNativeAsync(CancellationToken cancellationToken) =>
        ScanNativeCoreAsync(triggerActiveSweep: true, cancellationToken);

    private async Task<IReadOnlyList<DiscoveredHotspotNetwork>?> ScanNativeCoreAsync(
        bool triggerActiveSweep,
        CancellationToken cancellationToken)
    {
        try
        {
            WiFiAccessStatus access = await WiFiAdapter.RequestAccessAsync().AsTask(cancellationToken).ConfigureAwait(false);
            if (access != WiFiAccessStatus.Allowed)
            {
                return null;
            }

            IReadOnlyList<WiFiAdapter> adapters = await WiFiAdapter.FindAllAdaptersAsync().AsTask(cancellationToken).ConfigureAwait(false);
            if (adapters.Count == 0)
            {
                return null;
            }

            var results = new List<DiscoveredHotspotNetwork>();
            foreach (WiFiAdapter adapter in adapters)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (triggerActiveSweep)
                {
                    try
                    {
                        using var sweepTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        sweepTimeoutCts.CancelAfter(2200);
                        await adapter.ScanAsync().AsTask(sweepTimeoutCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Soft timeout or throttled sweep: fall through to latest NetworkReport.
                    }
                }

                foreach (WiFiAvailableNetwork net in adapter.NetworkReport.AvailableNetworks)
                {
                    if (string.IsNullOrWhiteSpace(net.Ssid)) continue;
                    (string band, int channel) = FrequencyKhzToBandAndChannel(net.ChannelCenterFrequencyInKilohertz);
                    string security = MapSecurity(net.SecuritySettings.NetworkAuthenticationType);
                    int signalPct = RssiDbmToPercent(net.NetworkRssiInDecibelMilliwatts);
                    string radio = MapPhyKind(net.PhyKind);

                    results.Add(new DiscoveredHotspotNetwork(
                        Ssid: net.Ssid,
                        Security: security,
                        SignalPercent: signalPct,
                        Band: band,
                        Channel: channel,
                        RadioType: radio));
                }
            }

            return results;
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

    public async Task<DesktopHotspotJoinResult?> TryJoinNativeAsync(
        string ssid,
        string passphrase,
        string security,
        string? interfaceName,
        CancellationToken cancellationToken)
    {
        try
        {
            WiFiAccessStatus access = await WiFiAdapter.RequestAccessAsync().AsTask(cancellationToken).ConfigureAwait(false);
            if (access is WiFiAccessStatus.DeniedByUser or WiFiAccessStatus.DeniedBySystem)
            {
                DirectBridgeFailure fail = new(
                    DirectBridgeFailureCode.LocationConsentRequired,
                    "Location permission required",
                    "Allow Location access for desktop apps in Windows Settings to join a Hotspot Share link.",
                    DirectBridgeFixAction.OpenLocationPrivacy,
                    $"WiFiAdapter.RequestAccessAsync()={access}");
                return new DesktopHotspotJoinResult(false, fail.Explanation, Failure: fail);
            }

            IReadOnlyList<WiFiAdapter> adapters = await WiFiAdapter.FindAllAdaptersAsync().AsTask(cancellationToken).ConfigureAwait(false);
            if (adapters.Count == 0)
            {
                return null;
            }

            WiFiAdapter? matchedAdapter = null;
            WiFiAvailableNetwork? matchedNetwork = null;

            foreach (WiFiAdapter adapter in adapters)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(interfaceName) &&
                    !string.Equals(adapter.NetworkAdapter.NetworkAdapterId.ToString(), interfaceName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                WiFiAvailableNetwork? candidate = adapter.NetworkReport.AvailableNetworks
                    .Where(n => string.Equals(n.Ssid, ssid, StringComparison.Ordinal))
                    .OrderByDescending(static n => n.ChannelCenterFrequencyInKilohertz)
                    .ThenByDescending(static n => n.NetworkRssiInDecibelMilliwatts)
                    .FirstOrDefault();

                if (candidate == null)
                {
                    try { await adapter.ScanAsync().AsTask(cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch { }

                    candidate = adapter.NetworkReport.AvailableNetworks
                        .Where(n => string.Equals(n.Ssid, ssid, StringComparison.Ordinal))
                        .OrderByDescending(static n => n.ChannelCenterFrequencyInKilohertz)
                        .ThenByDescending(static n => n.NetworkRssiInDecibelMilliwatts)
                        .FirstOrDefault();
                }

                if (candidate != null)
                {
                    matchedAdapter = adapter;
                    matchedNetwork = candidate;
                    break;
                }
            }

            if (matchedAdapter == null || matchedNetwork == null)
            {
                // Return null so facade can try netsh fallback for hidden/cached SSIDs if needed.
                return null;
            }

            Guid adapterGuid = matchedAdapter.NetworkAdapter.NetworkAdapterId;
            string? priorSsid = WindowsWlanProfileManager.TryCaptureConnectedProfileNative(out PreviousNetworkSnapshot? priorSnap, adapterGuid)
                ? priorSnap?.Ssid
                : null;
            (string? priorIp, string? priorGw) = WindowsWlanProfileManager.ResolveAdapterIpv4AndGateway(adapterGuid);

            WiFiConnectionResult connResult;
            bool usedSavedProfile = string.IsNullOrEmpty(passphrase) && security != HotspotInvitationCodec.SecurityOpen;
            if (security == HotspotInvitationCodec.SecurityOpen || usedSavedProfile)
            {
                connResult = await matchedAdapter
                    .ConnectAsync(matchedNetwork, WiFiReconnectionKind.Manual)
                    .AsTask(cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                var cred = new PasswordCredential { Password = passphrase };
                connResult = await matchedAdapter
                    .ConnectAsync(matchedNetwork, WiFiReconnectionKind.Manual, cred)
                    .AsTask(cancellationToken)
                    .ConfigureAwait(false);
            }

            if (connResult.ConnectionStatus != WiFiConnectionStatus.Success)
            {
                DirectBridgeFailure fail = MapWifiConnectionStatus(connResult.ConnectionStatus.ToString(), ssid);
                bool requiresPasswordRetry = usedSavedProfile &&
                    connResult.ConnectionStatus is WiFiConnectionStatus.InvalidCredential or
                        WiFiConnectionStatus.UnsupportedAuthenticationProtocol or
                        WiFiConnectionStatus.UnspecifiedFailure;
                if (requiresPasswordRetry)
                {
                    fail = new DirectBridgeFailure(
                        DirectBridgeFailureCode.WrongCredential,
                        "Saved password did not work",
                        $"Saved Wi-Fi password did not work for '{ssid}'. Enter the current hotspot password.",
                        DirectBridgeFixAction.Retry,
                        $"WiFiConnectionStatus={connResult.ConnectionStatus} (saved profile)");
                }
                return new DesktopHotspotJoinResult(
                    Succeeded: false,
                    Message: fail.Explanation,
                    BridgeInterfaceId: matchedAdapter.NetworkAdapter.NetworkAdapterId.ToString(),
                    Failure: fail,
                    RequiresPasswordRetry: requiresPasswordRetry);
            }

            (string? localIp, string? gatewayIp) = await WaitForSettledAdapterIpv4Async(
                priorSsid,
                priorIp,
                priorGw,
                ssid,
                () => WindowsWlanProfileManager.ResolveAdapterIpv4AndGateway(adapterGuid),
                cancellationToken)
                .ConfigureAwait(false);
            if (localIp == null)
            {
                var noIpFail = new DirectBridgeFailure(
                    DirectBridgeFailureCode.NoIpAddress,
                    "Connected to Wi-Fi, waiting for IP address",
                    $"Joined '{ssid}', but the host laptop did not assign an IPv4 address in time. Make sure Glide is up to date (and firewall rules are allowed) on the host laptop, then retry.",
                    DirectBridgeFixAction.Retry,
                    $"Adapter={adapterGuid}; DHCP timeout after 16s.");
                return new DesktopHotspotJoinResult(
                    Succeeded: false,
                    Message: noIpFail.Explanation,
                    BridgeInterfaceId: adapterGuid.ToString(),
                    Failure: noIpFail);
            }

            return new DesktopHotspotJoinResult(
                Succeeded: true,
                Message: $"Connected to hotspot '{ssid}' ({localIp}).",
                LocalIpAddress: localIp,
                BridgeInterfaceId: adapterGuid.ToString(),
                GatewayIpAddress: gatewayIp);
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

    public async Task<HotspotActiveLinkTelemetry?> TryGetNativeTelemetryAsync(
        Guid? adapterId,
        CancellationToken cancellationToken)
    {
        try
        {
            WiFiAccessStatus access = await WiFiAdapter.RequestAccessAsync().AsTask(cancellationToken).ConfigureAwait(false);
            if (access != WiFiAccessStatus.Allowed) return null;

            IReadOnlyList<WiFiAdapter> adapters = await WiFiAdapter.FindAllAdaptersAsync().AsTask(cancellationToken).ConfigureAwait(false);
            foreach (WiFiAdapter adapter in adapters)
            {
                if (adapterId.HasValue && adapter.NetworkAdapter.NetworkAdapterId != adapterId.Value) continue;
                ConnectionProfile? profile = await adapter.NetworkAdapter.GetConnectedProfileAsync().AsTask(cancellationToken).ConfigureAwait(false);
                if (profile == null) continue;
                string ssid = profile.WlanConnectionProfileDetails?.GetConnectedSsid() ?? profile.ProfileName;
                WiFiAvailableNetwork? active = adapter.NetworkReport.AvailableNetworks
                    .FirstOrDefault(n => string.Equals(n.Ssid, ssid, StringComparison.Ordinal));
                if (active == null) continue;

                (string band, int channel) = FrequencyKhzToBandAndChannel(active.ChannelCenterFrequencyInKilohertz);
                int rssi = (int)Math.Round(active.NetworkRssiInDecibelMilliwatts);
                return new HotspotActiveLinkTelemetry(
                    Ssid: ssid,
                    Band: band,
                    Channel: channel,
                    RadioType: MapPhyKind(active.PhyKind),
                    SignalPercent: RssiDbmToPercent(active.NetworkRssiInDecibelMilliwatts),
                    RssiDbm: rssi,
                    RxRateMbps: 0,
                    TxRateMbps: 0,
                    IsMloOrDualLink: false,
                    ActiveWifiAdapterCount: adapters.Count,
                    SecondaryBand: null);
            }
        }
        catch { }
        return null;
    }

    public static async Task<(string? LocalIp, string? GatewayIp)> WaitForSettledAdapterIpv4Async(
        string? previousSsid,
        string? previousIp,
        string? previousGateway,
        string targetSsid,
        Func<(string? LocalIp, string? GatewayIp)> resolveIpAndGateway,
        CancellationToken cancellationToken,
        int timeoutMs = 16_000,
        int staleLeaseGraceMs = 3_500,
        int gatewayGraceMs = 1_200,
        int pollIntervalMs = 200)
    {
        ArgumentNullException.ThrowIfNull(resolveIpAndGateway);

        bool switchingSsid = !string.Equals(previousSsid, targetSsid, StringComparison.Ordinal);
        bool sawIpCleared = false;
        long? firstUnchangedSeenAt = null;
        long? firstMissingGwSeenAt = null;
        long deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);

        while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
        {
            long now = Environment.TickCount64;
            (string? ip, string? gw) = resolveIpAndGateway();
            if (string.IsNullOrWhiteSpace(ip))
            {
                sawIpCleared = true;
                firstUnchangedSeenAt = null;
                firstMissingGwSeenAt = null;
                await Task.Delay(pollIntervalMs, cancellationToken).ConfigureAwait(false);
                continue;
            }

            bool ipChanged = !string.Equals(ip, previousIp, StringComparison.Ordinal);
            bool gwChanged = !string.IsNullOrWhiteSpace(gw) &&
                             !string.Equals(gw, previousGateway, StringComparison.Ordinal);
            if (switchingSsid &&
                !string.IsNullOrWhiteSpace(previousIp) &&
                !sawIpCleared &&
                !ipChanged &&
                !gwChanged)
            {
                firstUnchangedSeenAt ??= now;
                if (now - firstUnchangedSeenAt.Value < staleLeaseGraceMs)
                {
                    await Task.Delay(pollIntervalMs, cancellationToken).ConfigureAwait(false);
                    continue;
                }
            }

            if (string.IsNullOrWhiteSpace(gw))
            {
                firstMissingGwSeenAt ??= now;
                if (now - firstMissingGwSeenAt.Value < gatewayGraceMs)
                {
                    await Task.Delay(pollIntervalMs, cancellationToken).ConfigureAwait(false);
                    continue;
                }
            }

            return (ip, gw);
        }

        (string? finalIp, string? finalGw) = resolveIpAndGateway();
        if (switchingSsid &&
            !string.IsNullOrWhiteSpace(previousIp) &&
            !sawIpCleared &&
            string.Equals(finalIp, previousIp, StringComparison.Ordinal) &&
            string.Equals(finalGw, previousGateway, StringComparison.Ordinal))
        {
            return firstUnchangedSeenAt.HasValue &&
                   Environment.TickCount64 - firstUnchangedSeenAt.Value >= staleLeaseGraceMs
                ? (finalIp, finalGw)
                : (null, null);
        }
        return (finalIp, finalGw);
    }

    private static string MapSecurity(NetworkAuthenticationType auth) => auth.ToString() switch
    {
        nameof(NetworkAuthenticationType.Open80211) => HotspotInvitationCodec.SecurityOpen,
        nameof(NetworkAuthenticationType.Wpa3) or nameof(NetworkAuthenticationType.Wpa3Sae) or "Wpa3Enterprise" or "Wpa3Enterprise192Bits" => HotspotInvitationCodec.SecurityWpa3,
        _ => HotspotInvitationCodec.SecurityWpa2
    };

    private static string MapPhyKind(WiFiPhyKind kind) => kind switch
    {
        WiFiPhyKind.Eht => "802.11be",
        WiFiPhyKind.HE => "802.11ax",
        WiFiPhyKind.Vht => "802.11ac",
        WiFiPhyKind.HT => "802.11n",
        WiFiPhyKind.Ofdm => "802.11a",
        WiFiPhyKind.Erp => "802.11g",
        WiFiPhyKind.Dsss or WiFiPhyKind.Hrdsss => "802.11b",
        _ => string.Empty
    };
}
