using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Glide.Linux.UI.ViewModels;

namespace Glide.Linux.UI.Views.Pages;

public partial class ReceivePage : UserControl
{
    public ReceivePage()
    {
        InitializeComponent();

        var copyLinkBtn = this.FindControl<Button>("CopyLinkButton");
        if (copyLinkBtn != null) copyLinkBtn.Click += OnCopyLinkClicked;

        var copyHotspotBtn = this.FindControl<Button>("CopyHotspotLinkButton");
        if (copyHotspotBtn != null) copyHotspotBtn.Click += OnCopyHotspotClicked;

        var copyBridgeDiagBtn = this.FindControl<Button>("CopyBridgeDiagnosticsButton");
        if (copyBridgeDiagBtn != null) copyBridgeDiagBtn.Click += OnCopyBridgeDiagnosticsClicked;
    }

    private async void OnCopyBridgeDiagnosticsClicked(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.Clipboard == null) return;
        if (DataContext is not LinuxMainViewModel vm) return;

        await topLevel.Clipboard.SetTextAsync(vm.ExportDirectBridgeDiagnostics());
        vm.StatusMessage = "Direct Bridge diagnostics copied to clipboard.";
    }

    private async void OnCopyLinkClicked(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.Clipboard == null) return;
        if (DataContext is not LinuxMainViewModel vm || string.IsNullOrWhiteSpace(vm.CurrentInvitationUri)) return;

        await topLevel.Clipboard.SetTextAsync(vm.CurrentInvitationUri);
        vm.StatusMessage = "One-time receiving link copied to clipboard. It expires after two minutes.";
    }

    private async void OnCopyHotspotClicked(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.Clipboard == null) return;
        if (DataContext is not LinuxMainViewModel vm || !vm.IsPcHotspotActive) return;

        await topLevel.Clipboard.SetTextAsync(vm.BuildPcHotspotClipboardPayload());
        vm.StatusMessage = "Hotspot credentials copied to clipboard.";
    }
}
