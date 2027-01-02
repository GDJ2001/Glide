using System.Net;
using System.Net.Sockets;
using Glide.Core.Discovery;
using Glide.Core.Pairing;
using Glide.Core.Security;
using Glide.Transport.Discovery;

namespace Glide.Desktop.Services;

public enum TrustedResolutionFailureKind
{
    None = 0,
    DeviceUnavailable,
    CouldNotVerifyDevice,
    SavedDeviceIdentityChanged,
    DeviceBusy
}

public sealed record TrustedEndpointCandidate(
    LanEndpoint Endpoint,
    bool IsSavedEndpoint,
    bool DisplayNameMatched,
    string? AdvertisedPresenceId = null,
    string? AdvertisedDeviceName = null);

/// <summary>
/// Resolves, validates, deduplicates, and ranks candidate endpoints for a saved trusted peer.
/// Replaces name-based endpoint selection across Linux and Windows desktop clients.
/// </summary>
public static class TrustedEndpointResolver
{
    public const int DefaultMaxCandidates = 8;

    public const string DeviceUnavailableMessage =
        "Couldn’t reach this device — check the local network";

    public const string CouldNotVerifyDeviceMessage =
        "Could not verify this device — check that Glide is open on the paired device";

    public const string SavedIdentityChangedMessage =
        "Identity changed — pair again";

    public const string DeviceBusyMessage =
        "This device is busy — try again";

    /// <summary>
    /// Combines the peer's saved endpoint with eligible current discovery endpoints,
    /// validates local addresses and ports, deduplicates, ranks fresh discovery first,
    /// uses display name only as an ordering hint among discovery candidates, and bounds to at most <paramref name="maxCandidates"/>.
    /// </summary>
    public static IReadOnlyList<TrustedEndpointCandidate> ResolveCandidates(
        DesktopTrustedPeer peer,
        IEnumerable<DiscoveredPeer>? discoveredPeers,
        Func<IPAddress, bool>? addressPolicy = null,
        int maxCandidates = DefaultMaxCandidates,
        IReadOnlyCollection<string>? excludedDistinctPeerNames = null)
    {
        ArgumentNullException.ThrowIfNull(peer);
        int limit = Math.Clamp(maxCandidates, 1, DefaultMaxCandidates);
        var policy = addressPolicy ?? IsValidCandidateAddress;

        var results = new List<TrustedEndpointCandidate>(limit);
        var seen = new HashSet<(string Host, int Port)>();

        if (discoveredPeers != null)
        {
            var excludedSet = excludedDistinctPeerNames is { Count: > 0 }
                ? new HashSet<string>(
                    excludedDistinctPeerNames
                        .Where(static n => !string.IsNullOrWhiteSpace(n))
                        .SelectMany(static n => new[] { n.Trim(), FriendlyPeerNameFormatter.FormatDisplayName(n) }),
                    StringComparer.OrdinalIgnoreCase)
                : null;
            var eligibleDiscovery = new List<(DiscoveredPeer Peer, LanEndpoint Endpoint, int NameRank)>();
            foreach (var discovered in discoveredPeers)
            {
                if (discovered is null || !discovered.SupportsTrustedReconnect)
                {
                    continue;
                }

                if (!TryNormalizeEndpoint(discovered.Host, discovered.Port, policy, out var endpoint))
                {
                    continue;
                }

                string peerFriendly = FriendlyPeerNameFormatter.FormatDisplayName(peer.DisplayName);
                string discoveredFriendly = FriendlyPeerNameFormatter.FormatDisplayName(discovered.DeviceName);
                bool sameSavedHost = !string.IsNullOrWhiteSpace(peer.LastKnownHost) &&
                    string.Equals(discovered.Host, peer.LastKnownHost.Trim(), StringComparison.OrdinalIgnoreCase);

                int nameRank = string.Equals(discovered.DeviceName, peer.DisplayName, StringComparison.Ordinal)
                    ? 0
                    : string.Equals(discovered.DeviceName, peer.DisplayName, StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(discoveredFriendly, peerFriendly, StringComparison.OrdinalIgnoreCase) ||
                      sameSavedHost
                        ? 1
                        : 2;

                if (nameRank == 2 && excludedSet != null &&
                    (excludedSet.Contains(discovered.DeviceName.Trim()) ||
                     excludedSet.Contains(discoveredFriendly)))
                {
                    continue;
                }

                eligibleDiscovery.Add((discovered, endpoint, nameRank));
            }

            foreach (var item in eligibleDiscovery
                .OrderBy(x => x.NameRank))
            {
                if (results.Count >= limit)
                {
                    break;
                }

                if (seen.Add((item.Endpoint.Address, item.Endpoint.Port)))
                {
                    results.Add(new TrustedEndpointCandidate(
                        item.Endpoint,
                        IsSavedEndpoint: false,
                        DisplayNameMatched: item.NameRank <= 1,
                        AdvertisedPresenceId: item.Peer.PresenceId,
                        AdvertisedDeviceName: item.Peer.DeviceName));
                }
            }
        }

        // Only an actual previously authenticated listening endpoint is reusable.
        if (peer.LastKnownPort is > 0 &&
            results.Count < limit &&
            TryNormalizeEndpoint(peer.LastKnownHost, peer.LastKnownPort.Value, policy, out var savedEndpoint) &&
            seen.Add((savedEndpoint.Address, savedEndpoint.Port)))
        {
            results.Add(new TrustedEndpointCandidate(savedEndpoint, true, true));
        }

        return results;
    }

    /// <summary>
    /// Queries mDNS and returns immediately (0 ms wait) when a live discovery candidate is already cached,
    /// or waits event-driven up to <paramref name="maxWaitMs"/> for a discovery snapshot update.
    /// </summary>
    public static async Task<IReadOnlyList<TrustedEndpointCandidate>> ResolveCandidatesFastAsync(
        MdnsDiscoveryService mdnsService,
        DesktopTrustedPeer peer,
        int maxWaitMs = 350,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mdnsService);
        ArgumentNullException.ThrowIfNull(peer);

        IReadOnlyList<TrustedEndpointCandidate> immediate =
            ResolveCandidates(peer, mdnsService.Snapshot.Peers);
        mdnsService.QueryPeers();
        if (immediate.Any(static c => !c.IsSavedEndpoint))
        {
            return immediate;
        }

        var discoverySignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnSnapshotChanged(DiscoverySnapshot snapshot)
        {
            if (ResolveCandidates(peer, snapshot.Peers).Any(static c => !c.IsSavedEndpoint))
            {
                discoverySignal.TrySetResult();
            }
        }

        mdnsService.SnapshotChanged += OnSnapshotChanged;
        try
        {
            IReadOnlyList<TrustedEndpointCandidate> recheck =
                ResolveCandidates(peer, mdnsService.Snapshot.Peers);
            if (recheck.Any(static c => !c.IsSavedEndpoint))
            {
                return recheck;
            }

            if (maxWaitMs > 0)
            {
                await Task.WhenAny(
                    discoverySignal.Task,
                    Task.Delay(maxWaitMs, cancellationToken)).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            mdnsService.SnapshotChanged -= OnSnapshotChanged;
        }

        return ResolveCandidates(peer, mdnsService.Snapshot.Peers);
    }

    /// <summary>
    /// Resolves candidate <see cref="LanEndpoint"/> instances for <see cref="DesktopSendRequest"/>.
    /// </summary>
    public static IReadOnlyList<LanEndpoint> ResolveEndpoints(
        DesktopTrustedPeer peer,
        IEnumerable<DiscoveredPeer>? discoveredPeers,
        Func<IPAddress, bool>? addressPolicy = null,
        int maxCandidates = DefaultMaxCandidates) =>
        ResolveCandidates(peer, discoveredPeers, addressPolicy, maxCandidates)
            .Select(c => c.Endpoint)
            .ToArray();

    /// <summary>
    /// Builds the ordered, deduplicated, validated candidate list for an outgoing <see cref="DesktopSendRequest"/>.
    /// Preserve rich discovered candidates, then a previously authenticated saved endpoint.
    /// </summary>
    public static IReadOnlyList<TrustedEndpointCandidate> BuildSendCandidates(
        DesktopSendRequest request,
        DesktopTrustedPeer enrolledPeer,
        int maxCandidates = DefaultMaxCandidates)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(enrolledPeer);

        int limit = Math.Clamp(maxCandidates, 1, DefaultMaxCandidates);
        var results = new List<TrustedEndpointCandidate>(limit);
        var seen = new HashSet<(string Host, int Port)>();

        LanEndpoint savedEndpoint = null!;
        bool hasSaved = enrolledPeer.LastKnownPort is > 0 && TryNormalizeEndpoint(
            enrolledPeer.LastKnownHost,
            enrolledPeer.LastKnownPort.GetValueOrDefault(),
            IsValidCandidateAddress,
            out savedEndpoint);

        // Rich discovery candidates retain their presence lease through SESSION_OPEN.
        if (request.CandidateDetails != null)
        {
            foreach (var candidate in request.CandidateDetails)
            {
                if (results.Count >= limit) break;
                if (TryNormalizeEndpoint(candidate.Endpoint.Address, candidate.Endpoint.Port,
                        IsValidCandidateAddress, out var normalized) &&
                    seen.Add((normalized.Address, normalized.Port)))
                {
                    results.Add(candidate with { Endpoint = normalized });
                }
            }
        }

        if (hasSaved && results.Count < limit && seen.Add((savedEndpoint.Address, savedEndpoint.Port)))
        {
            results.Add(new TrustedEndpointCandidate(
                savedEndpoint,
                IsSavedEndpoint: true,
                DisplayNameMatched: true));
        }

        int fallbackPort = request.Port > 0 ? request.Port : enrolledPeer.LastKnownPort ?? 0;
        if (results.Count < limit &&
            TryNormalizeEndpoint(request.Host, fallbackPort, IsValidCandidateAddress, out var primaryEndpoint) &&
            seen.Add((primaryEndpoint.Address, primaryEndpoint.Port)))
        {
            bool isPrimarySaved = request.CandidateDetails == null
                ? !hasSaved || request.CandidateEndpoints == null || request.CandidateEndpoints.Count <= 1
                : hasSaved &&
                    string.Equals(primaryEndpoint.Address, savedEndpoint.Address, StringComparison.Ordinal) &&
                    primaryEndpoint.Port == savedEndpoint.Port;
            results.Add(new TrustedEndpointCandidate(
                primaryEndpoint,
                IsSavedEndpoint: isPrimarySaved,
                DisplayNameMatched: true));
        }

        if (request.CandidateEndpoints != null)
        {
            foreach (var candidate in request.CandidateEndpoints)
            {
                if (results.Count >= limit)
                {
                    break;
                }

                if (candidate is null)
                {
                    continue;
                }

                if (TryNormalizeEndpoint(candidate.Address, candidate.Port, IsValidCandidateAddress, out var normalized) &&
                    seen.Add((normalized.Address, normalized.Port)))
                {
                    bool isSavedMatch = hasSaved &&
                        string.Equals(normalized.Address, savedEndpoint.Address, StringComparison.Ordinal) &&
                        normalized.Port == savedEndpoint.Port;
                    results.Add(new TrustedEndpointCandidate(
                        normalized,
                        IsSavedEndpoint: isSavedMatch,
                        DisplayNameMatched: false));
                }
            }
        }

        return results;
    }

    public static TrustedResolutionFailureKind ClassifyExhaustedCandidates(
        bool sawBusyOnSavedOrVerified,
        bool sawSavedEndpointIdentityChanged,
        bool sawUnrelatedCandidateIdentity)
    {
        if (sawBusyOnSavedOrVerified)
        {
            return TrustedResolutionFailureKind.DeviceBusy;
        }

        if (sawSavedEndpointIdentityChanged)
        {
            return TrustedResolutionFailureKind.SavedDeviceIdentityChanged;
        }

        if (sawUnrelatedCandidateIdentity)
        {
            return TrustedResolutionFailureKind.CouldNotVerifyDevice;
        }

        return TrustedResolutionFailureKind.DeviceUnavailable;
    }

    public static DesktopTransferResult CreateFailureResult(TrustedResolutionFailureKind kind) =>
        kind switch
        {
            TrustedResolutionFailureKind.DeviceBusy =>
                DesktopTransferResult.Failed(DeviceBusyMessage, TransferErrorCategory.Protocol),
            TrustedResolutionFailureKind.SavedDeviceIdentityChanged =>
                DesktopTransferResult.Failed(SavedIdentityChangedMessage, TransferErrorCategory.Security),
            TrustedResolutionFailureKind.CouldNotVerifyDevice =>
                DesktopTransferResult.Failed(CouldNotVerifyDeviceMessage, TransferErrorCategory.Security),
            _ =>
                DesktopTransferResult.Failed(DeviceUnavailableMessage, TransferErrorCategory.Network)
        };

    public static bool TryNormalizeEndpoint(
        string? host,
        int port,
        Func<IPAddress, bool>? addressPolicy,
        out LanEndpoint endpoint)
    {
        endpoint = default!;
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535)
        {
            return false;
        }

        string trimmed = host.Trim();
        if (!LanEndpoint.IsValidAddress(trimmed) ||
            !IPAddress.TryParse(trimmed, out IPAddress? ip) ||
            ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var policy = addressPolicy ?? IsValidCandidateAddress;
        if (!policy(ip))
        {
            return false;
        }

        endpoint = new LanEndpoint(ip.ToString(), port);
        return true;
    }

    public static bool IsValidCandidateAddress(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.Broadcast))
        {
            return false;
        }

        if (IPAddress.IsLoopback(ip))
        {
            return true;
        }

        byte[] b = ip.GetAddressBytes();
        // Reject IPv4 link-local 169.254.0.0/16 and multicast 224.0.0.0/4
        if (b[0] == 169 && b[1] == 254) return false;
        if (b[0] is >= 224 and <= 239) return false;

        // Allow RFC 1918 private ranges (10/8, 172.16/12, 192.168/16) and CGNAT/LAN overlay 100.64/10
        if (b[0] == 10) return true;
        if (b[0] == 172 && b[1] is >= 16 and <= 31) return true;
        if (b[0] == 192 && b[1] == 168) return true;
        if (b[0] == 100 && b[1] is >= 64 and <= 127) return true;

        return false;
    }
}
