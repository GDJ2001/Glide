using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using Glide.Core.Pairing;
using Glide.Desktop.Network;

namespace Glide.Windows.UI.Services;

/// <summary>
/// Manages offline PC Wi-Fi Hotspot hosting (via Windows Wi-Fi Direct Legacy Access Point AP)
/// and joining a peer's Mobile Hotspot or Laptop Hotspot on Windows without requiring RJ45 or internet.
/// </summary>
public sealed class WindowsHotspotService : IDesktopHotspotService, IDesktopHotspotScanner
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _hostProcess;
    private DesktopHotspotHostInfo? _activeHost;
    private bool? _sixGhzSupportedCache;
    private bool _disposed;

    public bool IsHosting => _activeHost != null && (_activeHost.IsExternalSystemHotspot || (_hostProcess is { HasExited: false }));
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
            if (IsHosting &&
                _activeHost != null &&
                string.Equals(_activeHost.Ssid, preferredSsid, StringComparison.Ordinal))
            {
                return _activeHost;
            }

            await StopHostProcessLockedAsync().ConfigureAwait(false);

            string ssid = preferredSsid;
            string passphrase = preferredPassphrase;
            string bandPrefEnv = bandPreference switch
            {
                HotspotBandPreference.FiveGhzHighSpeed => "5G_ONLY",
                HotspotBandPreference.TwoPointFourGhzLongRange => "2G_RANGE",
                HotspotBandPreference.SixGhzUltra => "6G_ULTRA",
                _ => "AUTO_5G"
            };

            string script = """
                $ErrorActionPreference = 'Stop'
                $readyLine = $null
                $publisher = $null
                $listener = $null
                $tetherMgr = $null
                $startedTether = $false
                $restoreOrigCfg = $false
                $origSsid = $null
                $origPsk = $null
                $origBand = $null
                $wfdDevices = New-Object System.Collections.Generic.List[object]
                function Format-BandLabel($bandName) {
                    switch ($bandName) {
                        'FiveGigahertz' { return '5 GHz' }
                        'SixGigahertz' { return '6 GHz' }
                        'TwoPointFourGigahertz' { return '2.4 GHz' }
                        default { return 'Auto' }
                    }
                }
                try {
                    Add-Type -AssemblyName System.Runtime.WindowsRuntime
                    $asTaskOp = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.IsGenericMethod -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
                    $asTaskAct = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and -not $_.IsGenericMethod -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncAction' })[0]
                    [Windows.Networking.Connectivity.NetworkInformation, Windows.Networking.Connectivity, ContentType=WindowsRuntime] | Out-Null
                    [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager, Windows.Networking.NetworkOperators, ContentType=WindowsRuntime] | Out-Null
                    [Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult, Windows.Networking.NetworkOperators, ContentType=WindowsRuntime] | Out-Null
                    [Windows.Networking.NetworkOperators.TetheringWiFiBand, Windows.Networking.NetworkOperators, ContentType=WindowsRuntime] | Out-Null
                    $opResType = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult]

                    $bandOrder = switch ($env:GLIDE_HS_BAND_PREF) {
                        '5G_ONLY' { @('FiveGigahertz') }
                        '2G_RANGE' { @('TwoPointFourGigahertz') }
                        '6G_ULTRA' { @('SixGigahertz', 'FiveGigahertz', 'Auto') }
                        default { @('FiveGigahertz', 'Auto', 'TwoPointFourGigahertz') }
                    }

                    $candidates = New-Object System.Collections.Generic.List[object]
                    $seenIds = New-Object 'System.Collections.Generic.HashSet[string]'
                    $allProfiles = @([Windows.Networking.Connectivity.NetworkInformation]::GetConnectionProfiles())
                    foreach ($targetLevel in @('LocalAccess', 'InternetAccess', 'ConstrainedInternetAccess', 'None')) {
                        foreach ($p in $allProfiles) {
                            $lvl = try { $p.GetNetworkConnectivityLevel().ToString() } catch { '' }
                            if ($lvl -ne $targetLevel) { continue }
                            $nid = if ($null -ne $p.NetworkAdapter) { $p.NetworkAdapter.NetworkAdapterId.ToString() } else { $p.ProfileName }
                            if ($seenIds.Add($nid)) { $candidates.Add($p) }
                        }
                    }

                    $sessionCfgType = $null
                    try {
                        [Windows.Networking.NetworkOperators.NetworkOperatorTetheringSessionAccessPointConfiguration, Windows.Networking.NetworkOperators, ContentType=WindowsRuntime] | Out-Null
                        $sessionCfgType = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringSessionAccessPointConfiguration]
                    } catch {}
                    $perfPriorityType = $null
                    try {
                        [Windows.Networking.NetworkOperators.TetheringWiFiPerformancePriority, Windows.Networking.NetworkOperators, ContentType=WindowsRuntime] | Out-Null
                        $perfPriorityType = [Windows.Networking.NetworkOperators.TetheringWiFiPerformancePriority]
                    } catch {}

                    foreach ($cp in $candidates) {
                        $candMgr = $null
                        try {
                            $cap = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::GetTetheringCapabilityFromConnectionProfile($cp)
                            if ($cap -ne 'Enabled') { continue }
                            $candMgr = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::CreateFromConnectionProfile($cp)
                        } catch { continue }

                        try {
                            if ($candMgr.TetheringOperationalState -eq 'On') {
                                $stopPrev = $candMgr.StopTetheringAsync()
                                $null = $asTaskOp.MakeGenericMethod($opResType).Invoke($null, @($stopPrev)).GetAwaiter().GetResult()
                                Start-Sleep -Milliseconds 350
                            }

                            $tetherSucceeded = $false
                            $startedBandLabel = 'Auto'
                            if ($null -ne $sessionCfgType) {
                                foreach ($bandName in $bandOrder) {
                                    try {
                                        $bandEnum = [Windows.Networking.NetworkOperators.TetheringWiFiBand]::$bandName
                                        $sessionCfg = New-Object Windows.Networking.NetworkOperators.NetworkOperatorTetheringSessionAccessPointConfiguration
                                        if (-not $sessionCfg.IsBandSupported($bandEnum)) { continue }
                                        $sessionCfg.Ssid = $env:GLIDE_HS_SSID
                                        $sessionCfg.Passphrase = $env:GLIDE_HS_PSK
                                        $sessionCfg.Band = $bandEnum
                                        if ($null -ne $perfPriorityType) {
                                            try {
                                                $sessionCfg.PerformancePriority = [Windows.Networking.NetworkOperators.TetheringWiFiPerformancePriority]::TetheringOverStation
                                            } catch {}
                                        }
                                        $startSessionOp = $candMgr.StartTetheringAsync($sessionCfg)
                                        $res = $asTaskOp.MakeGenericMethod($opResType).Invoke($null, @($startSessionOp)).GetAwaiter().GetResult()
                                        if ($res.Status -eq 'Success') {
                                            $tetherSucceeded = $true
                                            $startedBandLabel = Format-BandLabel $bandName
                                            break
                                        }
                                    } catch {}
                                }
                            }

                            if (-not $tetherSucceeded) {
                                $cfg = $candMgr.GetCurrentAccessPointConfiguration()
                                $prevSsid = $cfg.Ssid
                                $prevPsk = $cfg.Passphrase
                                $prevBand = $cfg.Band
                                foreach ($bandName in $bandOrder) {
                                    try {
                                        $bandEnum = [Windows.Networking.NetworkOperators.TetheringWiFiBand]::$bandName
                                        if (-not $cfg.IsBandSupported($bandEnum)) { continue }
                                        $cfg.Ssid = $env:GLIDE_HS_SSID
                                        $cfg.Passphrase = $env:GLIDE_HS_PSK
                                        $cfg.Band = $bandEnum
                                        $cfgOp = $candMgr.ConfigureAccessPointAsync($cfg)
                                        $null = $asTaskAct.Invoke($null, @($cfgOp)).GetAwaiter().GetResult()

                                        $startOp = $candMgr.StartTetheringAsync()
                                        $res = $asTaskOp.MakeGenericMethod($opResType).Invoke($null, @($startOp)).GetAwaiter().GetResult()
                                        if ($res.Status -eq 'Success') {
                                            $tetherSucceeded = $true
                                            $startedBandLabel = Format-BandLabel $bandName
                                            $restoreOrigCfg = $true
                                            $origSsid = $prevSsid
                                            $origPsk = $prevPsk
                                            $origBand = $prevBand
                                            break
                                        }
                                    } catch {}
                                }
                                if (-not $tetherSucceeded -and -not [string]::IsNullOrWhiteSpace($prevSsid) -and -not [string]::IsNullOrEmpty($prevPsk) -and $prevPsk.Length -ge 8) {
                                    try {
                                        $cfg.Ssid = $prevSsid
                                        $cfg.Passphrase = $prevPsk
                                        $cfg.Band = $prevBand
                                        $rc = $candMgr.ConfigureAccessPointAsync($cfg)
                                        $null = $asTaskAct.Invoke($null, @($rc)).GetAwaiter().GetResult()
                                    } catch {}
                                }
                            }

                            if ($tetherSucceeded) {
                                $tetherMgr = $candMgr
                                $startedTether = $true
                                $bSsid = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($env:GLIDE_HS_SSID))
                                $bPsk = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($env:GLIDE_HS_PSK))
                                $readyLine = "READY|TETHER|$bSsid|$bPsk|$startedBandLabel"
                                break
                            }
                        } catch {}
                    }

                    if ($null -eq $readyLine -and $env:GLIDE_HS_BAND_PREF -ne '5G_ONLY') {
                        try {
                            [Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisher, Windows.Devices.WiFiDirect, ContentType=WindowsRuntime] | Out-Null
                            [Windows.Devices.WiFiDirect.WiFiDirectConnectionListener, Windows.Devices.WiFiDirect, ContentType=WindowsRuntime] | Out-Null
                            [Windows.Devices.WiFiDirect.WiFiDirectAdvertisementListenStateDiscoverability, Windows.Devices.WiFiDirect, ContentType=WindowsRuntime] | Out-Null
                            [Windows.Devices.WiFiDirect.WiFiDirectDevice, Windows.Devices.WiFiDirect, ContentType=WindowsRuntime] | Out-Null
                            [Windows.Security.Credentials.PasswordCredential, Windows.Security.Credentials, ContentType=WindowsRuntime] | Out-Null

                            $publisher = New-Object Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisher
                            $listener = New-Object Windows.Devices.WiFiDirect.WiFiDirectConnectionListener
                            Register-ObjectEvent -InputObject $listener -EventName 'ConnectionRequested' -SourceIdentifier 'GlideWfdConn' | Out-Null

                            $publisher.Advertisement.IsAutonomousGroupOwnerEnabled = $true
                            $publisher.Advertisement.ListenStateDiscoverability = [Windows.Devices.WiFiDirect.WiFiDirectAdvertisementListenStateDiscoverability]::Normal
                            $publisher.Advertisement.LegacySettings.IsEnabled = $true
                            $publisher.Advertisement.LegacySettings.Ssid = $env:GLIDE_HS_SSID
                            $cred = New-Object Windows.Security.Credentials.PasswordCredential
                            $cred.Password = $env:GLIDE_HS_PSK
                            $publisher.Advertisement.LegacySettings.Passphrase = $cred
                            $publisher.Start()
                            Start-Sleep -Milliseconds 350
                            if ($publisher.Status -ne 'Aborted') {
                                $bSsid = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($env:GLIDE_HS_SSID))
                                $bPsk = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($env:GLIDE_HS_PSK))
                                $readyLine = "READY|WFD|$bSsid|$bPsk|2.4 GHz"
                            } else {
                                try { $publisher.Stop() } catch {}
                                $publisher = $null
                            }
                        } catch {
                            if ($null -ne $publisher) { try { $publisher.Stop() } catch {} }
                            $publisher = $null
                        }
                    }

                    if ($null -eq $readyLine) {
                        throw 'Windows Mobile Hotspot / Wi-Fi Direct Access Point is unavailable on this adapter for the selected band.'
                    }

                    [Console]::Out.WriteLine($readyLine)
                    [Console]::Out.Flush()

                    $readTask = [Console]::In.ReadLineAsync()
                    $wfdDevType = $null
                    try { $wfdDevType = [Windows.Devices.WiFiDirect.WiFiDirectDevice] } catch {}

                    while (-not $readTask.IsCompleted) {
                        foreach ($evt in @(Get-Event -SourceIdentifier 'GlideWfdConn' -ErrorAction SilentlyContinue)) {
                            try {
                                $req = $evt.SourceEventArgs.GetConnectionRequest()
                                if ($null -ne $req -and $null -ne $wfdDevType) {
                                    $devOp = $wfdDevType::FromIdAsync($req.DeviceInformation.Id)
                                    $dev = $asTaskOp.MakeGenericMethod($wfdDevType).Invoke($null, @($devOp)).GetAwaiter().GetResult()
                                    if ($null -ne $dev) { $wfdDevices.Add($dev) }
                                }
                            } catch {}
                            Remove-Event -EventIdentifier $evt.EventIdentifier -ErrorAction SilentlyContinue
                        }
                        if ($readTask.Wait(150)) {
                            if ($readTask.Result -eq 'QUIT') { break }
                            if ($null -eq $readTask.Result) { break }
                            $readTask = [Console]::In.ReadLineAsync()
                        }
                    }
                } finally {
                    Unregister-Event -SourceIdentifier 'GlideWfdConn' -ErrorAction SilentlyContinue
                    foreach ($d in $wfdDevices) { try { $d.Dispose() } catch {} }
                    if ($null -ne $publisher) { try { $publisher.Stop() } catch {} }
                    if ($startedTether -and $null -ne $tetherMgr) {
                        try {
                            $stopOp = $tetherMgr.StopTetheringAsync()
                            $null = $asTaskOp.MakeGenericMethod($opResType).Invoke($null, @($stopOp)).GetAwaiter().GetResult()
                        } catch {}
                        if ($restoreOrigCfg -and -not [string]::IsNullOrWhiteSpace($origSsid) -and -not [string]::IsNullOrEmpty($origPsk) -and $origPsk.Length -ge 8) {
                            try {
                                $restoreCfg = $tetherMgr.GetCurrentAccessPointConfiguration()
                                $restoreCfg.Ssid = $origSsid
                                $restoreCfg.Passphrase = $origPsk
                                if ($null -ne $origBand) { $restoreCfg.Band = $origBand }
                                $rcOp = $tetherMgr.ConfigureAccessPointAsync($restoreCfg)
                                $null = $asTaskAct.Invoke($null, @($rcOp)).GetAwaiter().GetResult()
                            } catch {}
                        }
                    }
                }
                """;

            string encodedScript = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-EncodedCommand");
            psi.ArgumentList.Add(encodedScript);
            psi.Environment["GLIDE_HS_SSID"] = ssid;
            psi.Environment["GLIDE_HS_PSK"] = passphrase;
            psi.Environment["GLIDE_HS_BAND_PREF"] = bandPrefEnv;

            var process = new Process { StartInfo = psi };
            if (!process.Start())
            {
                throw new InvalidOperationException("Could not start the Windows Wi-Fi Direct hotspot helper.");
            }

            _hostProcess = process;

            using var readyCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readyCts.CancelAfter(TimeSpan.FromSeconds(15));

            string? readyLine;
            try
            {
                readyLine = await process.StandardOutput.ReadLineAsync(readyCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                string err = await ReadErrorSafelyAsync(process).ConfigureAwait(false);
                await StopHostProcessLockedAsync().ConfigureAwait(false);
                throw new TimeoutException(string.IsNullOrWhiteSpace(err)
                    ? "Timed out starting Windows Wi-Fi Direct Hotspot."
                    : err);
            }

            if (!TryParseReadyLine(readyLine, ssid, passphrase, out string actualSsid, out string actualPassphrase, out _, out string? actualBand))
            {
                string err = await ReadErrorSafelyAsync(process).ConfigureAwait(false);
                await StopHostProcessLockedAsync().ConfigureAwait(false);
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(err)
                    ? "Windows Wi-Fi Direct Hotspot is unavailable on this adapter."
                    : err.Trim());
            }

            string effectiveBand = string.IsNullOrWhiteSpace(actualBand) ? "Auto" : actualBand;
            string? fallbackReason =
                bandPreference == HotspotBandPreference.SmartAuto5GhzPriority &&
                string.Equals(effectiveBand, "2.4 GHz", StringComparison.OrdinalIgnoreCase)
                    ? "5 GHz hotspot unavailable offline; fell back to 2.4 GHz."
                    : null;

            string? ip = await WaitForHotspotIpAsync(cancellationToken).ConfigureAwait(false);
            var info = new DesktopHotspotHostInfo(
                Ssid: actualSsid,
                Passphrase: actualPassphrase,
                Security: HotspotInvitationCodec.SecurityWpa2,
                IsExternalSystemHotspot: false,
                LocalIpAddress: ip,
                ActiveBand: effectiveBand,
                FallbackReason: fallbackReason);
            _activeHost = info;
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
            await StopHostProcessLockedAsync().ConfigureAwait(false);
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

        await WindowsWlanNativeScanner.TriggerHardwareRescanAsync(cancellationToken).ConfigureAwait(false);

        (int code, string stdout, _) = await RunNetshAsync(
            ["wlan", "show", "networks", "mode=bssid"],
            cancellationToken).ConfigureAwait(false);
        if (code != 0)
        {
            throw new InvalidOperationException(
                "Wi-Fi scanning is unavailable. Turn on Wi-Fi and allow Location access for desktop apps in Windows Settings.");
        }

        IReadOnlyList<DiscoveredHotspotNetwork> parsed = HotspotScanParsers.ParseNetshNetworksOutput(stdout);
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
        string? previousIp = TryGetCurrentClientWifiIp();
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
                return savedIp != null
                    ? new DesktopHotspotJoinResult(true, $"Connected to hotspot '{ssid}' ({savedIp}).", savedIp)
                    : new DesktopHotspotJoinResult(false, $"Joined '{ssid}', but waiting for an IPv4 address timed out.");
            }
        }

        ValidateCredentials(ssid, passphrase, security);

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
            (int code, string stdout, _) = await RunNetshAsync(["wlan", "show", "interfaces"], cancellationToken)
                .ConfigureAwait(false);
            HotspotActiveLinkTelemetry? parsed = code == 0
                ? HotspotScanParsers.ParseNetshActiveLinkTelemetry(stdout)
                : null;

            int wifiCount = CountUpWifiAdapters();
            if (IsHosting && ActiveHost is { } host)
            {
                if (parsed == null || (!string.Equals(parsed.Ssid, host.Ssid, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(host.ActiveBand)))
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
            }

            return parsed != null
                ? parsed with { ActiveWifiAdapterCount = Math.Max(parsed.ActiveWifiAdapterCount, wifiCount) }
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

    public async Task<bool> IsSixGigahertzSupportedAsync(CancellationToken cancellationToken = default)
    {
        if (_sixGhzSupportedCache.HasValue) return _sixGhzSupportedCache.Value;
        if (!OperatingSystem.IsWindows())
        {
            _sixGhzSupportedCache = false;
            return false;
        }

        try
        {
            const string script = """
                try {
                    [Windows.Networking.NetworkOperators.NetworkOperatorTetheringSessionAccessPointConfiguration, Windows.Networking.NetworkOperators, ContentType=WindowsRuntime] | Out-Null
                    [Windows.Networking.NetworkOperators.TetheringWiFiBand, Windows.Networking.NetworkOperators, ContentType=WindowsRuntime] | Out-Null
                    $cfg = New-Object Windows.Networking.NetworkOperators.NetworkOperatorTetheringSessionAccessPointConfiguration
                    if ($cfg.IsBandSupported([Windows.Networking.NetworkOperators.TetheringWiFiBand]::SixGigahertz)) { 'TRUE' } else { 'FALSE' }
                } catch { 'FALSE' }
                """;
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-EncodedCommand");
            psi.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            string output = (await proc.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false)).Trim();
            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            bool supported = string.Equals(output, "TRUE", StringComparison.OrdinalIgnoreCase);
            _sixGhzSupportedCache = supported;
            return supported;
        }
        catch
        {
            _sixGhzSupportedCache = false;
            return false;
        }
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

    public async Task CleanupEphemeralProfileAsync(string ssid, CancellationToken cancellationToken = default)
    {
        if (_disposed || !GlideHotspotBridgeCodec.TryParseBridgeSsid(ssid, out _))
        {
            return;
        }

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
            return localIp != null
                ? new DesktopHotspotJoinResult(true, $"Connected to hotspot '{ssid}' ({localIp}).", localIp)
                : new DesktopHotspotJoinResult(false, $"Joined '{ssid}', but waiting for an IPv4 address timed out.");
        }
        finally
        {
            try { if (File.Exists(tempProfile)) File.Delete(tempProfile); } catch { }
        }
    }

    private async Task StopHostProcessLockedAsync()
    {
        Process? proc = _hostProcess;
        _hostProcess = null;
        if (proc == null) return;

        try
        {
            if (!proc.HasExited)
            {
                try
                {
                    await proc.StandardInput.WriteLineAsync("QUIT").ConfigureAwait(false);
                    await proc.StandardInput.FlushAsync().ConfigureAwait(false);
                    proc.StandardInput.Close();
                }
                catch { }

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                try { await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
                catch { }

                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
        }
        catch { }
        finally
        {
            proc.Dispose();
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

    private static async Task<string> ReadErrorSafelyAsync(Process process)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            return await process.StandardError.ReadToEndAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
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

    private static async Task<string?> WaitForHotspotIpAsync(CancellationToken cancellationToken)
    {
        long deadline = Environment.TickCount64 + 8_000;
        while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
        {
            string? ip = FindActiveWindowsHotspotIp();
            if (ip != null) return ip;
            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        }
        return null;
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
                string? ip = TryGetCurrentClientWifiIp();
                if (ip != null &&
                    (switchedFromOldSsid || sawTransition || !string.Equals(ip, previousIp, StringComparison.Ordinal)))
                {
                    return ip;
                }
            }

            await Task.Delay(350, cancellationToken).ConfigureAwait(false);
        }

        // Last check in case DHCP settled synchronously right at deadline.
        if (string.Equals(await GetConnectedSsidAsync(cancellationToken).ConfigureAwait(false), expectedSsid, StringComparison.Ordinal))
        {
            return TryGetCurrentClientWifiIp();
        }
        return null;
    }

    private static string? TryGetCurrentClientWifiIp()
    {
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType != NetworkInterfaceType.Wireless80211) continue;
                if (ni.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase)) continue;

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
        try { StopHostProcessLockedAsync().GetAwaiter().GetResult(); } catch { }
        _gate.Dispose();
    }
}
