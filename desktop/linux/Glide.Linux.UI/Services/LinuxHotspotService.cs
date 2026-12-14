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
public sealed class LinuxHotspotService : IDesktopHotspotService
{
    private const string ConnectionProfileName = "glide-hotspot";
    private const string PassphraseAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private DesktopHotspotHostInfo? _activeHost;
    private bool _disposed;

    public bool IsHosting => _activeHost != null;
    public DesktopHotspotHostInfo? ActiveHost => _activeHost;

    public async Task<DesktopHotspotHostInfo> StartHostAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeHost != null) return _activeHost;

            string ssid = $"GLIDE-{Convert.ToHexString(RandomNumberGenerator.GetBytes(2))}";
            string passphrase = GeneratePassphrase();

            await RunNmcliBestEffortAsync(["connection", "delete", ConnectionProfileName], cancellationToken).ConfigureAwait(false);

            (int code, string stdout, string stderr) = await RunNmcliAsync(
                ["device", "wifi", "hotspot", "con-name", ConnectionProfileName, "ssid", ssid, "password", passphrase],
                cancellationToken).ConfigureAwait(false);
            if (code != 0)
            {
                string detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                throw new InvalidOperationException(
                    $"Could not start Linux Wi-Fi Hotspot via nmcli: {detail.Trim()}");
            }

            string? localIp = await WaitForEligibleIpv4Async(cancellationToken).ConfigureAwait(false);
            _activeHost = new DesktopHotspotHostInfo(
                Ssid: ssid,
                Passphrase: passphrase,
                Security: HotspotInvitationCodec.SecurityWpa2,
                IsExternalSystemHotspot: false,
                LocalIpAddress: localIp);
            return _activeHost;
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
            await StopHostLockedAsync().ConfigureAwait(false);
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
        if (string.IsNullOrWhiteSpace(ssid) || ssid.Any(char.IsControl) || Encoding.UTF8.GetByteCount(ssid) > 32)
        {
            throw new ArgumentException("Invalid hotspot SSID.", nameof(ssid));
        }

        string[] args = security == HotspotInvitationCodec.SecurityOpen
            ? ["device", "wifi", "connect", ssid]
            : ["device", "wifi", "connect", ssid, "password", passphrase];

        (int code, string stdout, string stderr) = await RunNmcliAsync(args, cancellationToken).ConfigureAwait(false);
        if (code != 0)
        {
            string detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            return new DesktopHotspotJoinResult(
                Succeeded: false,
                Message: $"Could not connect to hotspot '{ssid}': {detail.Trim()}");
        }

        string? ip = await WaitForEligibleIpv4Async(cancellationToken).ConfigureAwait(false);
        return ip != null
            ? new DesktopHotspotJoinResult(true, $"Connected to '{ssid}' ({ip}).", ip)
            : new DesktopHotspotJoinResult(false, $"Joined '{ssid}', but waiting for an IPv4 address timed out.");
    }

    private static async Task StopHostLockedAsync()
    {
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

    private static async Task<string?> WaitForEligibleIpv4Async(CancellationToken cancellationToken)
    {
        long deadline = Environment.TickCount64 + 12_000;
        while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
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

            await Task.Delay(350, cancellationToken).ConfigureAwait(false);
        }
        return null;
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
        if (_activeHost != null)
        {
            _activeHost = null;
            try { StopHostLockedAsync().GetAwaiter().GetResult(); } catch { }
        }
        _gate.Dispose();
    }
}
