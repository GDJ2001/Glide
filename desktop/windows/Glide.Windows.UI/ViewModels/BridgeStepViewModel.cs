using Glide.Core.Pairing;
using Glide.Windows.UI.Common;

namespace Glide.Windows.UI.ViewModels;

public sealed class BridgeStepViewModel : ViewModelBase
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

    public BridgeStepViewModel(BridgeStep step)
    {
        Step = step ?? throw new ArgumentNullException(nameof(step));
    }
}
