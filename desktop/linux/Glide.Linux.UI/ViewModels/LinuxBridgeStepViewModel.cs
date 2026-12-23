using Glide.Core.Pairing;

namespace Glide.Linux.UI.ViewModels;

public sealed class LinuxBridgeStepViewModel : ViewModelBase
{
    public BridgeStep Step { get; }

    public string Label => Step.Label;
    public string Detail => Step.Detail ?? string.Empty;
    public bool HasDetail => !string.IsNullOrWhiteSpace(Step.Detail);
    public bool IsCompleted => Step.State == BridgeStepState.Completed;
    public bool IsActive => Step.State == BridgeStepState.Active;
    public bool IsWarning => Step.State == BridgeStepState.Warning;
    public bool IsFailed => Step.State == BridgeStepState.Failed;
    public bool IsPending => Step.State == BridgeStepState.Pending;

    public string MarkerText => Step.State switch
    {
        BridgeStepState.Completed => "✓",
        BridgeStepState.Active => "●",
        BridgeStepState.Warning => "!",
        BridgeStepState.Failed => "✕",
        _ => "○"
    };

    public LinuxBridgeStepViewModel(BridgeStep step)
    {
        Step = step ?? throw new ArgumentNullException(nameof(step));
    }
}
