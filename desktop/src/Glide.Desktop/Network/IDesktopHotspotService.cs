using Glide.Core.Pairing;

namespace Glide.Desktop.Network;

public sealed record DesktopHotspotHostInfo(
    string Ssid,
    string Passphrase,
    string Security,
    bool IsExternalSystemHotspot,
    string? LocalIpAddress,
    string ActiveBand = "Auto",
    string? FallbackReason = null);

public sealed record DesktopHotspotJoinResult(
    bool Succeeded,
    string Message,
    string? LocalIpAddress = null);

public interface IDesktopHotspotService : IDisposable
{
    bool IsHosting { get; }
    DesktopHotspotHostInfo? ActiveHost { get; }
    Task<DesktopHotspotHostInfo> StartHostAsync(CancellationToken cancellationToken = default);
    Task<DesktopHotspotHostInfo> StartBridgeHostAsync(
        string preferredSsid,
        string preferredPassphrase,
        CancellationToken cancellationToken = default) =>
        StartHostAsync(cancellationToken);
    Task<DesktopHotspotHostInfo> StartBridgeHostAsync(
        string preferredSsid,
        string preferredPassphrase,
        HotspotBandPreference bandPreference,
        CancellationToken cancellationToken = default) =>
        StartBridgeHostAsync(preferredSsid, preferredPassphrase, cancellationToken);
    Task StopHostAsync();
    Task<DesktopHotspotJoinResult> JoinHotspotAsync(
        string ssid,
        string passphrase,
        string security,
        CancellationToken cancellationToken = default);
    Task<DesktopHotspotJoinResult> JoinHotspotOnInterfaceAsync(
        string ssid,
        string passphrase,
        string security,
        string? interfaceName,
        CancellationToken cancellationToken = default) =>
        JoinHotspotAsync(ssid, passphrase, security, cancellationToken);
    Task<HotspotActiveLinkTelemetry?> GetActiveLinkTelemetryAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<HotspotActiveLinkTelemetry?>(null);
    Task<bool> IsSixGigahertzSupportedAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
    Task CleanupEphemeralProfileAsync(string ssid, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
