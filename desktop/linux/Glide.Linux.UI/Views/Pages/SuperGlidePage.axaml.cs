using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Glide.Linux.UI.ViewModels;

namespace Glide.Linux.UI.Views.Pages;

public partial class SuperGlidePage : UserControl
{
    public SuperGlidePage()
    {
        InitializeComponent();
        var copyHotspotBtn = this.FindControl<Button>("CopyHotspotLinkButton");
        if (copyHotspotBtn != null) copyHotspotBtn.Click += OnCopyHotspotClicked;

        var copyBridgeDiagBtn = this.FindControl<Button>("CopyBridgeDiagnosticsButton");
        if (copyBridgeDiagBtn != null) copyBridgeDiagBtn.Click += OnCopyBridgeDiagnosticsClicked;
    }

    private async void OnCopyHotspotClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LinuxMainViewModel vm || !vm.IsPcHotspotActive) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(vm.BuildPcHotspotClipboardPayload());
            vm.StatusMessage = "Hotspot Share credentials copied to clipboard.";
        }
    }

    private async void OnCopyBridgeDiagnosticsClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LinuxMainViewModel vm) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(vm.ExportDirectBridgeDiagnostics());
            vm.StatusMessage = "Hotspot Share diagnostics copied to clipboard.";
        }
    }
}
