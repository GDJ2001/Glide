using Glide.Desktop.Network;
using Glide.Windows.UI.Common;

namespace Glide.Windows.UI.ViewModels;

public sealed class DirectBridgeCandidateViewModel : ViewModelBase
{
    public DirectBridgeCandidate Candidate { get; }

    public string HostDisplayName => Candidate.HostDisplayName;
    public string Ssid => Candidate.Network.Ssid;
    public string DetailsText { get; }
    public string ActionText => "Bridge";

    public DirectBridgeCandidateViewModel(DirectBridgeCandidate candidate)
    {
        Candidate = candidate ?? throw new ArgumentNullException(nameof(candidate));
        var parts = new List<string>(3) { "Instant Bridge" };
        if (candidate.Network.SignalPercent > 0) parts.Add($"{candidate.Network.SignalPercent}%");
        if (!string.IsNullOrWhiteSpace(candidate.Network.Band)) parts.Add(candidate.Network.Band);
        DetailsText = string.Join(" · ", parts);
    }
}
