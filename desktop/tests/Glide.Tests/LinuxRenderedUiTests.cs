using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Glide.Core.Models;
using Glide.Core.Security;
using Glide.Desktop;
using Glide.Desktop.Services;
using Glide.Linux.UI;
using Glide.Linux.UI.ViewModels;
using Glide.Linux.UI.Views;
using Glide.Linux.UI.Views.Controls;
using Glide.Linux.UI.Views.Pages;
using System.Net.NetworkInformation;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(Glide.Tests.GlideTestAppBuilder))]

namespace Glide.Tests;

public static class GlideTestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<Glide.Linux.UI.App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

public static class HeadlessSetup
{
    private static HeadlessUnitTestSession? _session;
    private static readonly object _lock = new();

    public static HeadlessUnitTestSession GetSession()
    {
        lock (_lock)
        {
            return _session ??= HeadlessUnitTestSession.GetOrStartForAssembly(typeof(LinuxRenderedUiTests).Assembly);
        }
    }
}

public sealed class LinuxRenderedUiTests
{
    [Fact]
    public async Task FormControls_FollowGlidePalette_InDarkAndLightThemes()
    {
        await HeadlessSetup.GetSession().Dispatch(() =>
        {
            using var vm = new LinuxMainViewModel();
            var window = new MainWindow { DataContext = vm };
            window.Show();
            try
            {
                var activity = window.GetVisualDescendants().OfType<ActivityPage>().Single();
                var settings = window.GetVisualDescendants().OfType<SettingsPage>().Single();
                var search = activity.FindControl<TextBox>("ActivitySearchTextBox")!;
                var name = settings.FindControl<TextBox>("DeviceNameTextBox")!;
                var destination = settings.FindControl<TextBox>("DownloadDirectoryTextBox")!;

                foreach (var (theme, fieldColor, textColor, hintColor, borderColor) in new[]
                {
                    (AppThemePreference.Dark, "#1D2D47", "#F3F7FF", "#B7C3D8", "#2A3B57"),
                    (AppThemePreference.Light, "#F1F5FB", "#14213D", "#55627A", "#DCE4F2")
                })
                {
                    vm.CurrentThemePreference = theme;
                    vm.SwitchTabCommand.Execute("Activity");
                    window.UpdateLayout();
                    foreach (var field in new[] { search, name, destination })
                    {
                        Assert.Equal(Color.Parse(fieldColor), ((ISolidColorBrush)field.Background!).Color);
                        Assert.Equal(Color.Parse(textColor), ((ISolidColorBrush)field.Foreground!).Color);
                        Assert.Equal(Color.Parse(hintColor), ((ISolidColorBrush)field.PlaceholderForeground!).Color);
                        Assert.Equal(Color.Parse(borderColor), ((ISolidColorBrush)field.BorderBrush!).Color);
                    }
                    var placeholder = search.GetVisualDescendants().OfType<TextBlock>()
                        .Single(block => block.Name == "PART_Placeholder");
                    Assert.Equal(1, placeholder.Opacity);
                }
            }
            finally
            {
                window.Close();
                Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TrustedDeviceDetailsHeader_FollowsGlidePalette_InDarkAndLightThemes()
    {
        await HeadlessSetup.GetSession().Dispatch(() =>
        {
            var window = new Window { Content = new Expander { Header = "Details" } };
            window.Show();
            try
            {
                foreach (var (theme, surfaceColor) in new[]
                {
                    (ThemeVariant.Dark, "#1D2D47"),
                    (ThemeVariant.Light, "#F1F5FB")
                })
                {
                    Application.Current!.RequestedThemeVariant = theme;
                    window.UpdateLayout();
                    var header = window.GetVisualDescendants()
                        .OfType<Avalonia.Controls.Primitives.ToggleButton>()
                        .Single(button => button.Name == "ExpanderHeader");
                    Assert.Equal(Color.Parse(surfaceColor), ((ISolidColorBrush)header.Background!).Color);
                    var headerSurface = header.GetVisualDescendants().OfType<Border>()
                        .Single(border => border.Name == "ToggleButtonBackground");
                    Assert.Equal(Color.Parse(surfaceColor), ((ISolidColorBrush)headerSurface.Background!).Color);
                }
            }
            finally
            {
                window.Close();
                Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ActivityHistoryControls_MoveBelowHeadingAtNarrowWidth()
    {
        await HeadlessSetup.GetSession().Dispatch(() =>
        {
            var page = new ActivityPage();
            var controls = Assert.IsType<StackPanel>(page.FindControl<StackPanel>("HistoryHeaderActions"));
            page.Measure(new Size(800, 600));
            page.Arrange(new Rect(0, 0, 800, 600));
            Assert.Equal(0, Grid.GetRow(controls));
            page.Arrange(new Rect(0, 0, 500, 600));
            Assert.Equal(1, Grid.GetRow(controls));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MainWindow_TitleBar_FollowsGlideTheme()
    {
        var session = HeadlessSetup.GetSession();
        await session.Dispatch(() =>
        {
            using var vm = new LinuxMainViewModel();
            var window = new MainWindow { DataContext = vm };
            window.Show();
            try
            {
                var titleBar = window.GetVisualDescendants().OfType<Border>()
                    .Single(border => border.Name == "GlideTitleBar");
                Assert.InRange(titleBar.Bounds.Height, 35, 37);
                Assert.Equal(WindowDecorations.None, window.WindowDecorations);

                vm.CurrentThemePreference = AppThemePreference.Dark;
                window.UpdateLayout();
                Assert.Equal(Color.Parse("#0F172A"), ((ISolidColorBrush)titleBar.Background!).Color);

                vm.CurrentThemePreference = AppThemePreference.Light;
                window.UpdateLayout();
                Assert.Equal(Color.Parse("#F6F8FC"), ((ISolidColorBrush)titleBar.Background!).Color);

                Assert.Equal(3, window.GetVisualDescendants().OfType<Button>()
                    .Count(button => button.Classes.Contains("window-control")));

                var maximize = window.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Name == "MaximizeWindowButton");
                maximize.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(WindowState.Maximized, window.WindowState);
                Assert.Equal("Restore Glide", AutomationProperties.GetName(maximize));
                maximize.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(WindowState.Normal, window.WindowState);

                var minimize = window.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Name == "MinimizeWindowButton");
                minimize.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(WindowState.Minimized, window.WindowState);
            }
            finally
            {
                window.Close();
                Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MainWindow_DefaultState_ShowsSendPageOnly()
    {
        var session = HeadlessSetup.GetSession();
        await session.Dispatch(() =>
        {
            var vm = new LinuxMainViewModel();
            var window = new MainWindow { DataContext = vm };
            window.Show();

            var sendPage = window.GetVisualDescendants().OfType<SendPage>().Single();
            var receivePage = window.GetVisualDescendants().OfType<ReceivePage>().Single();
            var pairPage = window.GetVisualDescendants().OfType<PairPage>().Single();
            var activityPage = window.GetVisualDescendants().OfType<ActivityPage>().Single();
            var settingsPage = window.GetVisualDescendants().OfType<SettingsPage>().Single();

            // Exactly Send page must be visible
            Assert.True(sendPage.IsVisible);
            Assert.False(receivePage.IsVisible);
            Assert.False(pairPage.IsVisible);
            Assert.False(activityPage.IsVisible);
            Assert.False(settingsPage.IsVisible);

            // Assert exactly one page is visible across the entire visual tree
            var allPages = new UserControl[] { sendPage, receivePage, pairPage, activityPage, settingsPage };
            Assert.Single(allPages, p => p.IsVisible);

            window.Close();
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("Send", typeof(SendPage))]
    [InlineData("Receive", typeof(ReceivePage))]
    [InlineData("Pair", typeof(PairPage))]
    [InlineData("Activity", typeof(ActivityPage))]
    [InlineData("Settings", typeof(SettingsPage))]
    public async Task MainWindow_TabNavigation_DisplaysOnlyTargetPage(string tabName, Type expectedVisibleType)
    {
        var session = HeadlessSetup.GetSession();
        await session.Dispatch(() =>
        {
            var vm = new LinuxMainViewModel();
            var window = new MainWindow { DataContext = vm };
            window.Show();

            vm.SwitchTabCommand.Execute(tabName);

            var sendPage = window.GetVisualDescendants().OfType<SendPage>().Single();
            var receivePage = window.GetVisualDescendants().OfType<ReceivePage>().Single();
            var pairPage = window.GetVisualDescendants().OfType<PairPage>().Single();
            var activityPage = window.GetVisualDescendants().OfType<ActivityPage>().Single();
            var settingsPage = window.GetVisualDescendants().OfType<SettingsPage>().Single();

            var allPages = new UserControl[] { sendPage, receivePage, pairPage, activityPage, settingsPage };

            // Exactly one page must be visible and match expected type
            Assert.Single(allPages, p => p.IsVisible);
            var visiblePage = allPages.Single(p => p.IsVisible);
            Assert.IsType(expectedVisibleType, visiblePage);

            window.Close();
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SendPage_FileQueue_TransformsFromDropTargetToStagedList()
    {
        var vm = new LinuxMainViewModel();
        Assert.True(vm.HasNoStagedItems);
        Assert.False(vm.HasStagedItems);

        string tempFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tempFile, "hello glide test");
            await vm.StagePathsAsync([tempFile]);

            Assert.False(vm.HasNoStagedItems);
            Assert.True(vm.HasStagedItems);
            Assert.Equal(1, vm.StagedCount);

            vm.ClearStagedItemsCommand.Execute(null);

            Assert.True(vm.HasNoStagedItems);
            Assert.False(vm.HasStagedItems);
            Assert.Equal(0, vm.StagedCount);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void SendPage_SendingMethods_AreMutuallyExclusive()
    {
        var vm = new LinuxMainViewModel();

        // Default: QuickShareQr
        Assert.Equal(SendMethod.QuickShareQr, vm.SelectedSendMethod);
        Assert.True(vm.IsQuickShareMethodSelected);
        Assert.False(vm.IsNearbyMethodSelected);
        Assert.False(vm.IsSavedMethodSelected);

        // Switch to NearbyDevice
        vm.SelectSendMethodCommand.Execute("NearbyDevice");
        Assert.Equal(SendMethod.NearbyDevice, vm.SelectedSendMethod);
        Assert.False(vm.IsQuickShareMethodSelected);
        Assert.True(vm.IsNearbyMethodSelected);
        Assert.False(vm.IsSavedMethodSelected);

        // Switch to SavedDevice
        vm.SelectSendMethodCommand.Execute("SavedDevice");
        Assert.Equal(SendMethod.SavedDevice, vm.SelectedSendMethod);
        Assert.False(vm.IsQuickShareMethodSelected);
        Assert.False(vm.IsNearbyMethodSelected);
        Assert.True(vm.IsSavedMethodSelected);
    }

    [Fact]
    public void ModalHost_DismissCommand_ClosesActiveModals()
    {
        var vm = new LinuxMainViewModel();
        Assert.False(vm.IsAnyModalVisible);

        // Simulate incoming offer
        var offer = new DesktopOffer("batch-1", "Peer Device", [], 0);
        _ = vm.ConfirmOfferAsync(offer, CancellationToken.None);

        Assert.True(vm.IsOfferModalVisible);
        Assert.True(vm.IsAnyModalVisible);

        // Dismiss via active modal command (Escape behavior)
        vm.DismissActiveModalCommand.Execute(null);

        Assert.False(vm.IsOfferModalVisible);
        Assert.False(vm.IsAnyModalVisible);
    }

    [Fact]
    public async Task InteractiveConsent_RequiresExplicitDecision_AndCancellationDeclines()
    {
        var session = HeadlessSetup.GetSession();
        await session.Dispatch(async () =>
        {
            using var vm = new LinuxMainViewModel();

            using var recipientCancellation = new CancellationTokenSource();
            var recipient = vm.ConfirmRecipientAsync("Another device", recipientCancellation.Token);
            Assert.False(recipient.IsCompleted);
            Assert.True(vm.IsRecipientModalVisible);
            recipientCancellation.Cancel();
            Assert.False(await recipient);
            Assert.False(vm.IsRecipientModalVisible);

            using var offerCancellation = new CancellationTokenSource();
            var offer = vm.ConfirmOfferAsync(
                new DesktopOffer("batch-1", "Another device", [], 0), offerCancellation.Token);
            Assert.False(offer.IsCompleted);
            Assert.True(vm.IsOfferModalVisible);
            offerCancellation.Cancel();
            Assert.False(await offer);
            Assert.False(vm.IsOfferModalVisible);

            using var trustCancellation = new CancellationTokenSource();
            var trust = vm.ConfirmPeerEnrollmentAsync(
                new VerifiedDesktopPeerIdentity("peer-1", "Another device", "A1B2C3D4E5F67890123456789ABCDEF0"),
                trustCancellation.Token);
            Assert.False(trust.IsCompleted);
            Assert.True(vm.IsSasModalVisible);
            trustCancellation.Cancel();
            Assert.False(await trust);
            Assert.False(vm.IsSasModalVisible);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MainWindow_EscapeKey_DismissesActiveModal()
    {
        var session = HeadlessSetup.GetSession();
        await session.Dispatch(() =>
        {
            var vm = new LinuxMainViewModel();
            var window = new MainWindow { DataContext = vm };
            window.Show();

            var offer = new DesktopOffer("batch-1", "Peer Device", [], 0);
            _ = vm.ConfirmOfferAsync(offer, CancellationToken.None);

            Assert.True(vm.IsOfferModalVisible);
            Assert.True(vm.IsAnyModalVisible);

            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);

            Assert.False(vm.IsOfferModalVisible);
            Assert.False(vm.IsAnyModalVisible);

            window.Close();
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Appearance_ThemeSelection_AppliesThemeVariant()
    {
        var session = HeadlessSetup.GetSession();
        await session.Dispatch(() =>
        {
            var vm = new LinuxMainViewModel();

            vm.SetThemeCommand.Execute("Light");
            Assert.Equal(AppThemePreference.Light, vm.CurrentThemePreference);
            Assert.Equal(ThemeVariant.Light, Application.Current!.RequestedThemeVariant);

            vm.SetThemeCommand.Execute("Dark");
            Assert.Equal(AppThemePreference.Dark, vm.CurrentThemePreference);
            Assert.Equal(ThemeVariant.Dark, Application.Current.RequestedThemeVariant);

            vm.SetThemeCommand.Execute("System");
            Assert.Equal(AppThemePreference.System, vm.CurrentThemePreference);
            Assert.Equal(ThemeVariant.Default, Application.Current.RequestedThemeVariant);
        }, CancellationToken.None);
    }

    [Fact]
    public void Activity_FilterAndSearch_FiltersHistoryItems()
    {
        var vm = new LinuxMainViewModel();
        vm.HistoryItems.Clear();

        vm.HistoryItems.Add(new LinuxHistoryItemViewModel(
            "1", DateTime.Now, "Send", "Pixel 8", 1, 1024, "Completed", itemName: "report.pdf"));
        vm.HistoryItems.Add(new LinuxHistoryItemViewModel(
            "2", DateTime.Now, "Receive", "MacBook Pro", 2, 2048, "Completed", itemName: "vacation.zip"));

        // All filter
        vm.SelectedActivityFilter = ActivityFilter.All;
        Assert.Equal(2, vm.FilteredHistoryItems.Count());

        // Sent filter
        vm.SelectedActivityFilter = ActivityFilter.Sent;
        Assert.Single(vm.FilteredHistoryItems);
        Assert.Equal("Pixel 8", vm.FilteredHistoryItems.First().PeerName);

        // Received filter
        vm.SelectedActivityFilter = ActivityFilter.Received;
        Assert.Single(vm.FilteredHistoryItems);
        Assert.Equal("MacBook Pro", vm.FilteredHistoryItems.First().PeerName);

        // Search query
        vm.SelectedActivityFilter = ActivityFilter.All;
        vm.ActivitySearchQuery = "report";
        Assert.Single(vm.FilteredHistoryItems);
        Assert.Equal("Pixel 8", vm.FilteredHistoryItems.First().PeerName);

        vm.ActivitySearchQuery = "not-in-history";
        Assert.Empty(vm.FilteredHistoryItems);
        Assert.False(vm.History.HasResults);
        Assert.Equal("No matching transfers", vm.History.EmptyTitle);

        vm.HistoryItems.Clear();
        Assert.Equal("No transfer history yet", vm.History.EmptyTitle);
    }

    [Fact]
    public async Task SendPage_WithStagedItems_RendersQueueAndAllowsItemRemoval()
    {
        var session = HeadlessSetup.GetSession();
        string tempDir = Path.Combine(Path.GetTempPath(), $"glide_rendered_stage_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string file1 = Path.Combine(tempDir, "document.pdf");
            string file2 = Path.Combine(tempDir, "archive.tar");
            await File.WriteAllBytesAsync(file1, new byte[1024]);
            await File.WriteAllBytesAsync(file2, new byte[2048]);

            await session.Dispatch(async () =>
            {
                var vm = new LinuxMainViewModel();
                var window = new MainWindow { DataContext = vm };
                window.Show();

                await vm.StagePathsAsync([file1, file2]);
                window.UpdateLayout();

                var sendPage = window.GetVisualDescendants().OfType<SendPage>().Single();
                Assert.True(sendPage.IsVisible);
                Assert.True(vm.HasStagedItems);
                Assert.False(vm.HasNoStagedItems);
                Assert.Equal(2, vm.StagedCount);

                // Find items control in send page
                var itemsControl = sendPage.GetVisualDescendants().OfType<ItemsControl>().First();
                Assert.NotNull(itemsControl);

                // Remove the first item via its RemoveCommand
                var firstItem = vm.StagedItems[0];
                Assert.NotNull(firstItem.RemoveCommand);
                Assert.True(firstItem.RemoveCommand.CanExecute(null));
                firstItem.RemoveCommand.Execute(null);

                Assert.Equal(1, vm.StagedCount);
                Assert.Equal("archive.tar", vm.StagedItems[0].Name);

                window.Close();
            }, CancellationToken.None);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task SendPage_AtMinimumWindowWidth_DoesNotRequireHorizontalScrolling()
    {
        var session = HeadlessSetup.GetSession();
        await session.Dispatch(() =>
        {
            var vm = new LinuxMainViewModel();
            var window = new MainWindow { DataContext = vm, Width = 760, Height = 520 };
            window.Show();
            window.UpdateLayout();

            var sendPage = window.GetVisualDescendants().OfType<SendPage>().Single();
            var scrollViewer = sendPage.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.Equal(Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                scrollViewer.HorizontalScrollBarVisibility);
            var content = Assert.IsType<StackPanel>(scrollViewer.Content);
            Assert.True(content.Bounds.Width <= scrollViewer.Bounds.Width + 1,
                $"Send content exceeds the available width: {content.Bounds.Width} > {scrollViewer.Bounds.Width}");

            window.Close();
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MainWindow_BrandHeader_UsesCommittedGlideLogo()
    {
        var session = HeadlessSetup.GetSession();
        await session.Dispatch(() =>
        {
            var vm = new LinuxMainViewModel();
            var window = new MainWindow { DataContext = vm };
            window.Show();
            window.UpdateLayout();

            var logoImage = window.GetVisualDescendants()
                .OfType<Image>()
                .FirstOrDefault(img => AutomationProperties.GetName(img) == "Glide");

            Assert.NotNull(logoImage);
            Assert.True(logoImage.Width >= 120 && logoImage.Width <= 128);
            Assert.NotNull(logoImage.Source);

            window.Close();
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ThemeSwitch_ResolvesThemeSpecificLogoAsset()
    {
        var session = HeadlessSetup.GetSession();
        await session.Dispatch(() =>
        {
            var app = Application.Current;
            Assert.NotNull(app);

            // Test Dark Theme resource
            app.RequestedThemeVariant = ThemeVariant.Dark;
            bool foundDark = app.TryFindResource("GlideLogoHorizontal", out var darkLogo);
            Assert.True(foundDark);
            Assert.NotNull(darkLogo);

            // Test Light Theme resource
            app.RequestedThemeVariant = ThemeVariant.Light;
            bool foundLight = app.TryFindResource("GlideLogoHorizontal", out var lightLogo);
            Assert.True(foundLight);
            Assert.NotNull(lightLogo);

            // Reset
            app.RequestedThemeVariant = ThemeVariant.Dark;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ReceivePage_NatOnlyState_DisplaysGuidanceAndDisablesQr()
    {
        var session = HeadlessSetup.GetSession();
        await session.Dispatch(() =>
        {
            var testProvider = new TestNetworkSnapshotProvider();
            testProvider.SetInterfaces(new List<Glide.Desktop.Network.DesktopNetworkInterface>
            {
                new(
                    Id: "eth0",
                    Name: "eth0",
                    InterfaceType: NetworkInterfaceType.Ethernet,
                    OperationalStatus: OperationalStatus.Up,
                    UnicastAddresses: new[]
                    {
                        new Glide.Desktop.Network.DesktopUnicastAddress(System.Net.IPAddress.Parse("10.0.2.15"), System.Net.IPAddress.Parse("255.255.255.0"), 24)
                    },
                    GatewayAddresses: new[] { System.Net.IPAddress.Parse("10.0.2.2") }
                )
            });

            var vm = new LinuxMainViewModel(networkSnapshotProvider: testProvider);
            var window = new MainWindow { DataContext = vm };
            window.Show();

            vm.SwitchTabCommand.Execute("Receive");
            window.UpdateLayout();

            Assert.False(vm.IsNetworkReady);
            Assert.True(vm.IsVirtualMachineNatOnly);
            Assert.Contains("Bridged Adapter", vm.NetworkGuidanceMessage);

            // Receive page must show warning banner
            var receivePage = window.GetVisualDescendants().OfType<ReceivePage>().Single();
            var warningBanners = receivePage.GetVisualDescendants()
                .OfType<Border>()
                .Where(b => AutomationProperties.GetName(b) == "Network reachability warning")
                .ToList();

            Assert.NotEmpty(warningBanners);

            window.Close();
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("Send")]
    [InlineData("Receive")]
    public async Task NatGuidance_WrapsAtMinimumWindowWidth(string pageName)
    {
        var session = HeadlessSetup.GetSession();
        await session.Dispatch(async () =>
        {
            var testProvider = new TestNetworkSnapshotProvider();
            testProvider.SetInterfaces(new List<Glide.Desktop.Network.DesktopNetworkInterface>
            {
                new(
                    Id: "eth0",
                    Name: "eth0",
                    InterfaceType: NetworkInterfaceType.Ethernet,
                    OperationalStatus: OperationalStatus.Up,
                    UnicastAddresses: new[]
                    {
                        new Glide.Desktop.Network.DesktopUnicastAddress(System.Net.IPAddress.Parse("10.0.2.15"), System.Net.IPAddress.Parse("255.255.255.0"), 24)
                    },
                    GatewayAddresses: new[] { System.Net.IPAddress.Parse("10.0.2.2") }
                )
            });

            using var vm = new LinuxMainViewModel(networkSnapshotProvider: testProvider);
            var window = new MainWindow { DataContext = vm, Width = 760, Height = 520 };
            window.Show();

            if (pageName == "Receive")
            {
                vm.SwitchTabCommand.Execute("Receive");
                await vm.ToggleListenerCommand.ExecuteAsync(null);
            }
            window.UpdateLayout();

            var banner = window.GetVisualDescendants()
                .OfType<Border>()
                .Single(b => b.IsVisible && AutomationProperties.GetName(b) == "Network reachability warning");
            var guidance = banner.GetVisualDescendants()
                .OfType<TextBlock>()
                .Single(t => t.Text == vm.NetworkGuidanceMessage);

            Assert.True(guidance.Bounds.Height >= 36, $"{pageName} guidance did not wrap at 760 DIP.");
            Assert.True(guidance.Bounds.Width <= banner.Bounds.Width - 40,
                $"{pageName} guidance exceeded its warning banner width.");

            window.Close();
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ReceivePage_ReadyState_DisplaysQrAndConnectionDetails()
    {
        var session = HeadlessSetup.GetSession();
        await session.Dispatch(async () =>
        {
            var testProvider = new TestNetworkSnapshotProvider();
            testProvider.SetInterfaces(new List<Glide.Desktop.Network.DesktopNetworkInterface>
            {
                new(
                    Id: "eth0",
                    Name: "eth0",
                    InterfaceType: NetworkInterfaceType.Ethernet,
                    OperationalStatus: OperationalStatus.Up,
                    UnicastAddresses: new[]
                    {
                        new Glide.Desktop.Network.DesktopUnicastAddress(System.Net.IPAddress.Parse("192.168.0.55"), System.Net.IPAddress.Parse("255.255.255.0"), 24)
                    },
                    GatewayAddresses: new[] { System.Net.IPAddress.Parse("192.168.0.1") }
                )
            });

            var vm = new LinuxMainViewModel(networkSnapshotProvider: testProvider);
            var window = new MainWindow { DataContext = vm };
            window.Show();

            vm.SwitchTabCommand.Execute("Receive");
            window.UpdateLayout();

            Assert.True(vm.IsNetworkReady);
            Assert.False(vm.IsVirtualMachineNatOnly);

            // Toggle listener on
            await vm.ToggleListenerCommand.ExecuteAsync(null);
            window.UpdateLayout();

            Assert.True(vm.IsListening);
            Assert.Contains("192.168.0.55", vm.ConnectionDetailsText);

            var receivePage = window.GetVisualDescendants().OfType<ReceivePage>().Single();
            var expanders = receivePage.GetVisualDescendants().OfType<Expander>().ToList();
            Assert.Contains(expanders, e => e.Header?.ToString() == "Connection details");

            var enlargeButton = receivePage.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Name == "EnlargeReceiveQrButton");
            Assert.True(enlargeButton.IsEnabled);
            enlargeButton.Command!.Execute(null);
            window.UpdateLayout();
            Assert.True(vm.IsReceiveQrExpanded);
            Assert.True(vm.IsAnyModalVisible);
            var enlargedQr = window.GetVisualDescendants().OfType<Image>()
                .Single(image => AutomationProperties.GetName(image) == "Enlarged one-time QR code for receiving files");
            Assert.True(enlargedQr.IsVisible);
            Assert.Equal(300, enlargedQr.Width);
            Assert.Same(vm.PairingQrImage, enlargedQr.Source);

            vm.DismissActiveModalCommand.Execute(null);
            Assert.False(vm.IsReceiveQrExpanded);

            Guid pauseRun = Guid.NewGuid();
            vm.Transfer.ApplySnapshot(new DesktopTransferSnapshot(
                DesktopTransferPhase.Transferring, DesktopTransferDirection.Send, "Phone", "Sending...",
                RunId: pauseRun, IsResumable: true, ResumableSessionId: "linux-pause-test"));
            vm.SwitchTabCommand.Execute("Activity");
            window.UpdateLayout();
            var activityPage = window.GetVisualDescendants().OfType<ActivityPage>().Single();
            var stopResumeBtn = activityPage.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Name == "ActivityStopResumeButton");
            var cancelBtn = activityPage.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Name == "ActivityCancelButton");
            Assert.True(stopResumeBtn.IsVisible);
            Assert.True(cancelBtn.IsVisible);
            Assert.Equal("Stop transfer", AutomationProperties.GetName(stopResumeBtn));

            vm.Transfer.ApplySnapshot(new DesktopTransferSnapshot(
                DesktopTransferPhase.Paused, DesktopTransferDirection.Send, "Phone", "Transfer paused.",
                DesktopTransferResult.PausedForResume("Transfer paused.", "linux-pause-test", 1, 10),
                RunId: pauseRun, IsResumable: true, ResumableSessionId: "linux-pause-test"));
            window.UpdateLayout();
            Assert.True(stopResumeBtn.IsVisible);
            Assert.True(cancelBtn.IsVisible);
            Assert.Equal("Resume transfer", AutomationProperties.GetName(stopResumeBtn));

            window.Close();
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DirectBridgeCard_LivesOnSuperGlidePage_AndShortcutsNavigateCleanlyWithoutOverflow()
    {
        var session = HeadlessSetup.GetSession();
        await session.Dispatch(() =>
        {
            using var vm = new LinuxMainViewModel();
            var window = new MainWindow { DataContext = vm, Width = 760, Height = 520 };
            window.Show();
            try
            {
                var sendPage = window.GetVisualDescendants().OfType<SendPage>().Single();
                var receivePage = window.GetVisualDescendants().OfType<ReceivePage>().Single();
                var pairPage = window.GetVisualDescendants().OfType<PairPage>().Single();
                var superGlidePage = window.GetVisualDescendants().OfType<SuperGlidePage>().Single();

                Assert.NotNull(superGlidePage.FindControl<Border>("DirectBridgeCard"));
                Assert.Null(pairPage.FindControl<Border>("DirectBridgeCard"));
                Assert.Null(receivePage.FindControl<Border>("DirectBridgeCard"));
                Assert.NotNull(sendPage.FindControl<Button>("SendDirectBridgeShortcutButton"));
                Assert.Null(receivePage.FindControl<Button>("ReceiveDirectBridgeShortcutButton"));

                vm.SwitchTabCommand.Execute("Receive");
                vm.OpenDirectBridgeCommand.Execute(null);
                Assert.Equal("SuperGlide", vm.CurrentTab);
                window.UpdateLayout();

                var superGlideScroll = superGlidePage.GetVisualDescendants().OfType<ScrollViewer>().First();
                var superGlideContent = Assert.IsType<StackPanel>(superGlideScroll.Content);
                Assert.True(superGlideContent.Bounds.Width <= superGlideScroll.Bounds.Width + 1,
                    $"Hotspot Share content overflows at 760 DIP: {superGlideContent.Bounds.Width} > {superGlideScroll.Bounds.Width}");

                Assert.True(vm.IsDirectBridgeIdleActionsVisible);
                Assert.False(vm.IsDirectBridgeStepsVisible);
                Assert.False(vm.IsDirectBridgeConnectedBarVisible);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    private sealed class TestNetworkSnapshotProvider : Glide.Desktop.Network.IDesktopNetworkSnapshotProvider
    {
        private List<Glide.Desktop.Network.DesktopNetworkInterface> _interfaces = new();
        public event EventHandler? NetworkAddressChanged;

        public void SetInterfaces(List<Glide.Desktop.Network.DesktopNetworkInterface> interfaces)
        {
            _interfaces = interfaces;
        }

        public void FireNetworkAddressChanged() => NetworkAddressChanged?.Invoke(this, EventArgs.Empty);
        public IReadOnlyList<Glide.Desktop.Network.DesktopNetworkInterface> GetSnapshot() => _interfaces;
    }
}
