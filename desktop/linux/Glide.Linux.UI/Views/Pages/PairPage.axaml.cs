using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Glide.Linux.UI.ViewModels;

namespace Glide.Linux.UI.Views.Pages;

public partial class PairPage : UserControl
{
    public PairPage()
    {
        InitializeComponent();
        var copyButton = this.FindControl<Button>("CopyPairLinkButton");
        if (copyButton != null) copyButton.Click += CopyPairLink;

        var copyHotspotBtn = this.FindControl<Button>("CopyHotspotLinkButton");
        if (copyHotspotBtn != null) copyHotspotBtn.Click += OnCopyHotspotClicked;

        var copyBridgeDiagBtn = this.FindControl<Button>("CopyBridgeDiagnosticsButton");
        if (copyBridgeDiagBtn != null) copyBridgeDiagBtn.Click += OnCopyBridgeDiagnosticsClicked;
    }

    private async void CopyPairLink(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LinuxMainViewModel vm ||
            string.IsNullOrWhiteSpace(vm.Pairing.QrUri)) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(vm.Pairing.QrUri);
    }

    private async void OnCopyHotspotClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LinuxMainViewModel vm || !vm.IsPcHotspotActive) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(vm.BuildPcHotspotClipboardPayload());
            vm.StatusMessage = "Hotspot credentials copied to clipboard.";
        }
    }

    private async void OnCopyBridgeDiagnosticsClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not LinuxMainViewModel vm) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(vm.ExportDirectBridgeDiagnostics());
            vm.StatusMessage = "Direct Bridge diagnostics copied to clipboard.";
        }
    }
}
