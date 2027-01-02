using Glide.Core.Discovery;
using Glide.Core.Pairing;

namespace Glide.Desktop.Network;

public sealed record PreviousNetworkSnapshot(
    string ProfileOrUuid,
    string? Ssid,
    string? InterfaceId);

public sealed record BridgeFirewallStatus(
    bool IsReady,
    bool IsPublicProfileCovered,
    bool IsBeaconPortCovered,
    bool IsTransferPortCovered,
    bool CanRepairInApp,
    string? RepairCommandHint,
    string Detail,
    bool IsDhcpPortCovered = true);

public sealed record BridgePreflightReport(
    bool IsReady,
    DirectBridgeFailure? BlockingFailure,
    BridgeFirewallStatus? FirewallStatus,
    bool Supports5Ghz,
    bool Supports6Ghz,
    string Summary);

public sealed record DesktopHotspotHostInfo(
    string Ssid,
    string Passphrase,
    string Security,
    bool IsExternalSystemHotspot,
    string? LocalIpAddress,
    string ActiveBand = "Auto",
    string? FallbackReason = null,
    string? BridgeInterfaceId = null,
    DirectBridgeFailure? Failure = null);

public sealed record DesktopHotspotJoinResult(
    bool Succeeded,
    string Message,
    string? LocalIpAddress = null,
    string? BridgeInterfaceId = null,
    string? GatewayIpAddress = null,
    DirectBridgeFailure? Failure = null,
    bool RequiresPasswordRetry = false);

public interface IBridgeNetworkEvents
{
    event Action? NetworkLinkChanged;
}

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
    WifiCapabilityProfile? GetLocalWifiCapability() => null;
    Task<bool> IsSixGigahertzSupportedAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
    Task CleanupEphemeralProfileAsync(string ssid, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task RecoverOrphanedHotspotStateAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task<BridgePreflightReport> CheckPreflightAsync(bool forHosting, CancellationToken cancellationToken = default) =>
        Task.FromResult(new BridgePreflightReport(
            IsReady: true,
            BlockingFailure: null,
            FirewallStatus: null,
            Supports5Ghz: true,
            Supports6Ghz: false,
            Summary: "Ready"));
    Task<BridgeFirewallStatus> CheckFirewallReadinessAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new BridgeFirewallStatus(
            IsReady: true,
            IsPublicProfileCovered: true,
            IsBeaconPortCovered: true,
            IsTransferPortCovered: true,
            CanRepairInApp: false,
            RepairCommandHint: null,
            Detail: "Ready"));
    Task<(bool Succeeded, string Message)> RepairFirewallAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult((false, "In-app firewall repair is not supported on this platform."));
    Task<PreviousNetworkSnapshot?> CapturePreviousNetworkAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<PreviousNetworkSnapshot?>(null);
    Task<(bool Succeeded, string Message)> RestorePreviousNetworkAsync(
        PreviousNetworkSnapshot previous,
        CancellationToken cancellationToken = default) =>
        Task.FromResult((false, "Previous network restore is not supported on this platform."));
}
