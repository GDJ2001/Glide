using Glide.Desktop.Network;

namespace Glide.Linux.UI.ViewModels;

public sealed class LinuxDirectBridgeCandidateViewModel : ViewModelBase
{
    public DirectBridgeCandidate Candidate { get; }

    public string HostDisplayName => Candidate.HostDisplayName;
    public string Ssid => Candidate.Network.Ssid;
    public string DetailsText { get; }
    public string ActionText => "Bridge";

    public LinuxDirectBridgeCandidateViewModel(DirectBridgeCandidate candidate)
    {
        Candidate = candidate ?? throw new ArgumentNullException(nameof(candidate));
        var parts = new List<string>(3) { "Instant Bridge" };
        if (candidate.Network.SignalPercent > 0) parts.Add($"{candidate.Network.SignalPercent}%");
        if (!string.IsNullOrWhiteSpace(candidate.Network.Band)) parts.Add(candidate.Network.Band);
        DetailsText = string.Join(" · ", parts);
    }
}
