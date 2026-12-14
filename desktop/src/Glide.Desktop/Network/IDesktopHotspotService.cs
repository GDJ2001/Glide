namespace Glide.Desktop.Network;

public sealed record DesktopHotspotHostInfo(
    string Ssid,
    string Passphrase,
    string Security,
    bool IsExternalSystemHotspot,
    string? LocalIpAddress);

public sealed record DesktopHotspotJoinResult(
    bool Succeeded,
    string Message,
    string? LocalIpAddress = null);

public interface IDesktopHotspotService : IDisposable
{
    bool IsHosting { get; }
    DesktopHotspotHostInfo? ActiveHost { get; }
    Task<DesktopHotspotHostInfo> StartHostAsync(CancellationToken cancellationToken = default);
    Task StopHostAsync();
    Task<DesktopHotspotJoinResult> JoinHotspotAsync(
        string ssid,
        string passphrase,
        string security,
        CancellationToken cancellationToken = default);
}
