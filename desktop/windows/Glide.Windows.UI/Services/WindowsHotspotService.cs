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
public sealed class WindowsHotspotService : IDesktopHotspotService
{
    private const string PassphraseAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _hostProcess;
    private DesktopHotspotHostInfo? _activeHost;
    private bool _disposed;

    public bool IsHosting => _activeHost != null && (_activeHost.IsExternalSystemHotspot || (_hostProcess is { HasExited: false }));
    public DesktopHotspotHostInfo? ActiveHost => IsHosting ? _activeHost : null;

    public async Task<DesktopHotspotHostInfo> StartHostAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsHosting && _activeHost != null)
            {
                return _activeHost;
            }

            // If Windows OS Mobile Hotspot is already turned on, reuse its IP cleanly.
            string? existingHotspotIp = FindActiveWindowsHotspotIp();
            if (existingHotspotIp != null)
            {
                _activeHost = new DesktopHotspotHostInfo(
                    Ssid: "Windows Mobile Hotspot",
                    Passphrase: string.Empty,
                    Security: HotspotInvitationCodec.SecurityWpa2,
                    IsExternalSystemHotspot: true,
                    LocalIpAddress: existingHotspotIp);
                return _activeHost;
            }

            await StopHostProcessLockedAsync().ConfigureAwait(false);

            string ssid = GenerateSsid();
            string passphrase = GeneratePassphrase();

            string script = """
                $ErrorActionPreference = 'Stop'
                $readyLine = $null
                $publisher = $null
                $tetherMgr = $null
                $startedTether = $false
                try {
                    try {
                        [Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisher, Windows.Devices.WiFiDirect, ContentType=WindowsRuntime] | Out-Null
                        [Windows.Devices.WiFiDirect.WiFiDirectConnectionListener, Windows.Devices.WiFiDirect, ContentType=WindowsRuntime] | Out-Null
                        [Windows.Devices.WiFiDirect.WiFiDirectAdvertisementListenStateDiscoverability, Windows.Devices.WiFiDirect, ContentType=WindowsRuntime] | Out-Null
                        $publisher = New-Object Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisher
                        $listener = New-Object Windows.Devices.WiFiDirect.WiFiDirectConnectionListener
                        $publisher.Advertisement.IsAutonomousGroupOwnerEnabled = $true
                        $publisher.Advertisement.ListenStateDiscoverability = [Windows.Devices.WiFiDirect.WiFiDirectAdvertisementListenStateDiscoverability]::Normal
                        $publisher.Advertisement.LegacySettings.IsEnabled = $true
                        $publisher.Advertisement.LegacySettings.Ssid = $env:GLIDE_HS_SSID
                        $publisher.Advertisement.LegacySettings.Passphrase.Password = $env:GLIDE_HS_PSK
                        $publisher.Start()
                        Start-Sleep -Milliseconds 350
                        if ($publisher.Status -ne 'Aborted') {
                            $bSsid = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($env:GLIDE_HS_SSID))
                            $bPsk = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($env:GLIDE_HS_PSK))
                            $readyLine = "READY|WFD|$bSsid|$bPsk"
                        } else {
                            try { $publisher.Stop() } catch {}
                            $publisher = $null
                        }
                    } catch {
                        if ($null -ne $publisher) { try { $publisher.Stop() } catch {} }
                        $publisher = $null
                    }

                    if ($null -eq $readyLine) {
                        Add-Type -AssemblyName System.Runtime.WindowsRuntime
                        $asTaskOp = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.IsGenericMethod -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
                        $asTaskAct = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and -not $_.IsGenericMethod -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncAction' })[0]
                        [Windows.Networking.Connectivity.NetworkInformation, Windows.Networking.Connectivity, ContentType=WindowsRuntime] | Out-Null
                        [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager, Windows.Networking.NetworkOperators, ContentType=WindowsRuntime] | Out-Null
                        [Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult, Windows.Networking.NetworkOperators, ContentType=WindowsRuntime] | Out-Null
                        $opResType = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult]

                        $candidates = New-Object System.Collections.Generic.List[object]
                        $seenIds = New-Object 'System.Collections.Generic.HashSet[string]'
                        $inet = $null
                        try { $inet = [Windows.Networking.Connectivity.NetworkInformation]::GetInternetConnectionProfile() } catch {}
                        if ($null -ne $inet) {
                            $candidates.Add($inet)
                            if ($null -ne $inet.NetworkAdapter) { $null = $seenIds.Add($inet.NetworkAdapter.NetworkAdapterId.ToString()) }
                        }
                        $allProfiles = @([Windows.Networking.Connectivity.NetworkInformation]::GetConnectionProfiles())
                        foreach ($p in ($allProfiles | Where-Object { try { $_.GetNetworkConnectivityLevel() -ne 'None' } catch { $false } })) {
                            $nid = if ($null -ne $p.NetworkAdapter) { $p.NetworkAdapter.NetworkAdapterId.ToString() } else { $p.ProfileName }
                            if ($seenIds.Add($nid)) { $candidates.Add($p) }
                        }
                        foreach ($p in $allProfiles) {
                            $nid = if ($null -ne $p.NetworkAdapter) { $p.NetworkAdapter.NetworkAdapterId.ToString() } else { $p.ProfileName }
                            if ($seenIds.Add($nid)) { $candidates.Add($p) }
                        }

                        foreach ($cp in $candidates) {
                            try {
                                $cap = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::GetTetheringCapabilityFromConnectionProfile($cp)
                                if ($cap -eq 'Enabled') {
                                    $tetherMgr = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::CreateFromConnectionProfile($cp)
                                    break
                                }
                            } catch {}
                        }
                        if ($null -eq $tetherMgr) {
                            throw 'Windows Mobile Hotspot / Wi-Fi Direct Access Point is unavailable on this adapter. Turn on Wi-Fi or Windows Mobile Hotspot.'
                        }

                        $cfg = $tetherMgr.GetCurrentAccessPointConfiguration()
                        $actualSsid = $cfg.Ssid
                        $actualPsk = $cfg.Passphrase
                        if ([string]::IsNullOrWhiteSpace($actualSsid) -or [string]::IsNullOrEmpty($actualPsk) -or $actualPsk.Length -lt 8) {
                            $cfg.Ssid = $env:GLIDE_HS_SSID
                            $cfg.Passphrase = $env:GLIDE_HS_PSK
                            $cfgOp = $tetherMgr.ConfigureAccessPointAsync($cfg)
                            $asTaskAct.Invoke($null, @($cfgOp)).GetAwaiter().GetResult() | Out-Null
                            $actualSsid = $env:GLIDE_HS_SSID
                            $actualPsk = $env:GLIDE_HS_PSK
                        }

                        if ($tetherMgr.TetheringOperationalState -ne 'On') {
                            $startOp = $tetherMgr.StartTetheringAsync()
                            $res = $asTaskOp.MakeGenericMethod($opResType).Invoke($null, @($startOp)).GetAwaiter().GetResult()
                            if ($res.Status -ne 'Success') {
                                throw ("Windows Mobile Hotspot start failed: " + $res.Status + " " + $res.AdditionalErrorMessage)
                            }
                            $startedTether = $true
                        }

                        $bSsid = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($actualSsid))
                        $bPsk = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($actualPsk))
                        $readyLine = "READY|TETHER|$bSsid|$bPsk"
                    }

                    [Console]::Out.WriteLine($readyLine)
                    [Console]::Out.Flush()
                    while ($null -ne ($line = [Console]::In.ReadLine())) {
                        if ($line -eq 'QUIT') { break }
                    }
                } finally {
                    if ($null -ne $publisher) { try { $publisher.Stop() } catch {} }
                    if ($startedTether -and $null -ne $tetherMgr) {
                        try {
                            $stopOp = $tetherMgr.StopTetheringAsync()
                            $asTaskOp.MakeGenericMethod($opResType).Invoke($null, @($stopOp)).GetAwaiter().GetResult() | Out-Null
                        } catch {}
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

            if (!TryParseReadyLine(readyLine, ssid, passphrase, out string actualSsid, out string actualPassphrase, out _))
            {
                string err = await ReadErrorSafelyAsync(process).ConfigureAwait(false);
                await StopHostProcessLockedAsync().ConfigureAwait(false);
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(err)
                    ? "Windows Wi-Fi Direct Hotspot is unavailable on this adapter."
                    : err.Trim());
            }

            string? ip = await WaitForHotspotIpAsync(cancellationToken).ConfigureAwait(false);
            var info = new DesktopHotspotHostInfo(
                Ssid: actualSsid,
                Passphrase: actualPassphrase,
                Security: HotspotInvitationCodec.SecurityWpa2,
                IsExternalSystemHotspot: false,
                LocalIpAddress: ip);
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

    public async Task<DesktopHotspotJoinResult> JoinHotspotAsync(
        string ssid,
        string passphrase,
        string security,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateCredentials(ssid, passphrase, security);

        string tempProfile = Path.Combine(Path.GetTempPath(), $"glide-wlan-{Guid.NewGuid():N}.xml");
        try
        {
            string xml = BuildWlanProfileXml(ssid, passphrase, security);
            await File.WriteAllTextAsync(tempProfile, xml, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

            (int addCode, string addOut, string addErr) = await RunNetshAsync(
                ["wlan", "add", "profile", $"filename={tempProfile}", "user=current"],
                cancellationToken).ConfigureAwait(false);
            if (addCode != 0)
            {
                string reason = string.IsNullOrWhiteSpace(addErr) ? addOut : addErr;
                return new DesktopHotspotJoinResult(
                    Succeeded: false,
                    Message: $"Could not add Wi-Fi profile for '{ssid}': {reason.Trim()}");
            }

            (int connCode, string connOut, string connErr) = await RunNetshAsync(
                ["wlan", "connect", $"name={ssid}", $"ssid={ssid}"],
                cancellationToken).ConfigureAwait(false);
            if (connCode != 0)
            {
                string reason = string.IsNullOrWhiteSpace(connErr) ? connOut : connErr;
                return new DesktopHotspotJoinResult(
                    Succeeded: false,
                    Message: $"Could not connect to hotspot '{ssid}': {reason.Trim()}");
            }

            string? localIp = await WaitForClientWifiIpAsync(cancellationToken).ConfigureAwait(false);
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
        out string mode)
    {
        ssid = defaultSsid;
        passphrase = defaultPassphrase;
        mode = "WFD";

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
        if (parts.Length != 4 || !string.Equals(parts[0], "READY", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(parts[1]))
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

    private static async Task<string?> WaitForClientWifiIpAsync(CancellationToken cancellationToken)
    {
        long deadline = Environment.TickCount64 + 15_000;
        while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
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

            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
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

    private static string BuildWlanProfileXml(string ssid, string passphrase, string security)
    {
        string escapedSsid = SecurityElement.Escape(ssid) ?? ssid;
        string hexSsid = Convert.ToHexString(Encoding.UTF8.GetBytes(ssid));
        string authBlock = security == HotspotInvitationCodec.SecurityOpen
            ? """
              <authentication>open</authentication>
              <encryption>none</encryption>
              """
            : $"""
              <authentication>WPA2PSK</authentication>
              <encryption>AES</encryption>
              <useOneX>false</useOneX>
              """;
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

    private static void ValidateCredentials(string ssid, string passphrase, string security)
    {
        if (string.IsNullOrWhiteSpace(ssid) || ssid.Any(char.IsControl) || Encoding.UTF8.GetByteCount(ssid) > 32)
        {
            throw new ArgumentException("Invalid hotspot SSID.", nameof(ssid));
        }
        if (security != HotspotInvitationCodec.SecurityOpen &&
            (string.IsNullOrEmpty(passphrase) || passphrase.Length is < 8 or > 63 || passphrase.Any(static c => c is < ' ' or > '~')))
        {
            throw new ArgumentException("Invalid hotspot passphrase.", nameof(passphrase));
        }
    }

    private static string GenerateSsid()
    {
        byte[] suffix = RandomNumberGenerator.GetBytes(2);
        return $"GLIDE-{Convert.ToHexString(suffix)}";
    }

    private static string GeneratePassphrase()
    {
        Span<char> chars = stackalloc char[12];
        for (int i = 0; i < chars.Length; i++)
        {
            chars[i] = PassphraseAlphabet[RandomNumberGenerator.GetInt32(PassphraseAlphabet.Length)];
        }
        return new string(chars);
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
