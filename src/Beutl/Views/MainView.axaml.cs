using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.AgentToolkit.Installation;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Helpers;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Pages;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Services.Tutorials;
using Beutl.Services.WindowCapture;
using Beutl.Threading;
using Beutl.ViewModels;
using Beutl.ViewModels.SettingsPages;
using Beutl.Views.Tutorial;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Windowing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NuGet.Versioning;

namespace Beutl.Views;

public sealed partial class MainView : UserControl
{
    private INotificationService Notifications => (DataContext as MainViewModel)?.AppServices.GetService<INotificationService>()
        ?? Beutl.Controls.ControlNotifications.GetOrDefault(this);

    private readonly ILogger<MainView> _logger = Log.CreateLogger<MainView>();
    private readonly CompositeDisposable _disposables = [];
    private readonly ToolWindowLauncher _toolWindowLauncher = new();
    private WindowCaptureSession? _captureSession;
    private readonly SingleFlightAsyncOperation _captureStop = new();
    private ProjectListViewModel? _projectList;

    // Lets a test lay the title bar out as on macOS on another platform; null follows the platform.
    internal static bool? UseMacOSTitleBarForTesting { get; set; }

    public MainView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, TabSwitcherOverlay.HandleKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, TabSwitcherOverlay.HandleKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, OnProjectListOverlayPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnProjectListOverlayKeyDown, RoutingStrategies.Tunnel);

        ((Avalonia.Controls.Primitives.PopupFlyoutBase)OpenNotificationsButton.Flyout!).Opening += OnNotificationsFlyoutOpening;
        if (UseMacOSTitleBarForTesting ?? OperatingSystem.IsMacOS())
        {
            WindowIcon.IsVisible = false;
            MenuBar.IsVisible = false;
            Titlebar.Height = 40;
            NotificationPanel.Margin = new(0, 40 + 8, 8, 0);

            // Clear of the traffic lights, held by the icon's empty column so whatever comes first keeps clear,
            // the sidebar toggle or, while the start screen hides it, the breadcrumb.
            Titlebar.ColumnDefinitions[0].MinWidth = 80;
            TitleBreadcrumbBar.Margin = new(8, 0, 8, 0);

            Titlebar.PointerPressed += (s, e) =>
            {
                if (e.Source is Visual source
                    && source.FindAncestorOfType<TitleBarBranchView>(
                        includeSelf: true) is not null)
                {
                    return;
                }

                if (TopLevel.GetTopLevel(this) is Window window && window.WindowState != WindowState.FullScreen)
                {
                    if (e.ClickCount == 2)
                    {
                        ToggleZoom();
                    }
                    else
                    {
                        window.BeginMoveDrag(e);
                    }
                }
            };
        }
    }

    // With no notification there is nothing to show, so the bell opens no flyout.
    private void OnNotificationsFlyoutOpening(object? sender, EventArgs e)
    {
        if (HiddenNotificationPanel.Children.Count == 0 && e is System.ComponentModel.CancelEventArgs cancel)
            cancel.Cancel = true;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _disposables.Clear();
        // A list this window lets go of is no longer narrowed or limited by it.
        if (_projectList is not null)
        {
            _projectList.WindowWidth.Value = double.PositiveInfinity;
            _projectList.IsNarrow.Value = false;
        }

        _projectList = (DataContext as MainViewModel)?.ProjectList;
        UpdateNarrow();
        if (DataContext is MainViewModel viewModel)
        {
            InitializeCommands(viewModel);
            MainMenuBuilder.AddMenus(MenuBar, viewModel.MenuItems, _disposables);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty)
            UpdateNarrow();
    }

    // Tells the list whether the window is too narrow to keep the pane beside the editor. Narrow, the pane spans the
    // editor's column too, so it opens over the editor and takes no width of its own. Before the first layout the
    // width is not known yet, and the pane stays as it is.
    private void UpdateNarrow()
    {
        if (_projectList is null || Bounds.Width <= 0)
            return;

        bool narrow = Bounds.Width < ProjectListViewModel.AutoHideWidth;
        // The width first: the pane then opens or closes at the width this window gives it.
        _projectList.WindowWidth.Value = Bounds.Width;
        _projectList.IsNarrow.Value = narrow;
        Grid.SetColumnSpan(ProjectListPane, narrow ? 2 : 1);
        ProjectListPane.Classes.Set("overlay", narrow);
    }

    // A press anywhere but on the overlay or the toggle closes it; the press goes on to what it was meant for.
    private void OnProjectListOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_projectList is not { IsOverlayOpen.Value: true } list || e.Source is not Visual source)
            return;

        // The pane's view is no wider than the pane, and holds the grip that resizes it too.
        if (!Within(ProjectListPane, source) && !Within(ProjectListToggle, source))
            list.IsOverlayOpen.Value = false;

        static bool Within(Visual? container, Visual source)
            => container is not null && (container == source || container.IsVisualAncestorOf(source));
    }

    // Escape closes the topmost thing: while something drawn above the overlay has the focus, such as the command
    // palette, the key is left to it.
    private void OnProjectListOverlayKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape
            && _projectList is { IsOverlayOpen.Value: true } list
            && !IsAboveProjectListPane(e.Source as Visual))
        {
            list.IsOverlayOpen.Value = false;
            e.Handled = true;
        }
    }

    // Whether source lies in a layer of the window's grid drawn above the sidebar pane.
    private bool IsAboveProjectListPane(Visual? source)
    {
        Visual? layer = source;
        while (layer is not null && layer.GetVisualParent() != ProjectListPane.GetVisualParent())
            layer = layer.GetVisualParent();

        return layer is not null && layer.ZIndex > ProjectListPane.ZIndex;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (TopLevel.GetTopLevel(this) is { } b)
        {
            b.Opened += OnParentWindowOpened;
        }
    }

    private async void OnParentWindowOpened(object? sender, EventArgs e)
    {
        var topLevel = (TopLevel)sender!;
        topLevel.Opened -= OnParentWindowOpened;
        var viewModel = DataContext as MainViewModel;
        GlobalConfiguration? configuration = viewModel?.Configuration ?? ControlConfiguration.GetConfiguration(topLevel);
        var cm = viewModel?.ContextCommandManager;
        cm?.Attach(this, MainViewExtension.Instance);

        if (sender is FAAppWindow cw)
        {
            FAAppWindowTitleBar titleBar = cw.TitleBar;
            titleBar.ExtendsContentIntoTitleBar = true;

            // Avalonia 12 draws three 46 DIP caption buttons; reserve their width plus spacing.
            Titlebar.Margin = new Thickness(0, 0, OperatingSystem.IsWindows() ? 140 : 0, 0);
            WindowDecorationProperties.SetElementRole(Titlebar, WindowDecorationsElementRole.TitleBar);
            NotificationPanel.Margin = new(0, titleBar.Height + 8, 8, 0);
        }

        if (configuration != null)
        {
            StartupNotificationService.ShowTelemetryConsent(Notifications, configuration.TelemetryConfig);
            await CheckDifferentVersion(configuration);
            StartupNotificationService.ShowReleaseNotes(Notifications, configuration.LastStartedVersion, BeutlApplication.Version);
            await CheckAgentToolkitUpdateAsync();
        }

        _logger.LogInformation("Window opened.");
    }

    private async Task CheckAgentToolkitUpdateAsync()
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        try
        {
            (AgentToolkitInstallManifest? manifest, IReadOnlyList<AgentToolkitAsset> assets) = await Task.Run(() =>
                (AgentToolkitInstallManifestStore.Load(AgentToolkitInstallManifestStore.GetDefaultPath()),
                    (IReadOnlyList<AgentToolkitAsset>)BundledAgentToolkitAssets.Load()));

            if (!AgentToolkitInstallManifestStore.IsUpdateAvailable(manifest, assets))
            {
                return;
            }

            (string title, string content) = AiAgentSettingsPageViewModel.BuildUpdateNotice(manifest);
            Notifications.ShowInformation(
                title,
                content,
                expiration: TimeSpan.FromSeconds(30),
                actions:
                [
                    new(SettingsStrings.AiAgents_Reinstall,
                        () => _ = ReinstallAgentToolkitAsync(viewModel))
                ]);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Agent toolkit update check failed.");
        }
    }

    private async Task ReinstallAgentToolkitAsync(MainViewModel viewModel)
    {
        try
        {
            using var settingsViewModel = new AiAgentSettingsPageViewModel(viewModel.Configuration.AiAgentConfig);
            await settingsViewModel.InstallAsync();
            // The entry to add by hand, when the agent's MCP configuration has comments Beutl keeps.
            string message = settingsViewModel.ManualMcpSnippet.Value is { Length: > 0 } snippet
                ? settingsViewModel.Status.Value + Environment.NewLine + snippet
                : settingsViewModel.Status.Value;
            Notifications.ShowInformation(SettingsStrings.AiAgents, message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Agent toolkit reinstall failed.");
            Notifications.ShowError(SettingsStrings.AiAgents, ex.Message);
        }
    }

    private async Task CheckDifferentVersion(GlobalConfiguration configuration)
    {
        if (NuGetVersion.TryParse(configuration.LastStartedVersion, out var lastStartedVersion) &&
            NuGetVersion.TryParse(BeutlApplication.Version, out var currentVersion))
        {
            if (lastStartedVersion.IsPrerelease || currentVersion.IsPrerelease)
            {
                if (lastStartedVersion < currentVersion)
                {
                    var dialog = new FAContentDialog
                    {
                        Title = MessageStrings.CheckDifferentVersion_Title,
                        Content = MessageStrings.CheckDifferentVersion_Content,
                        PrimaryButtonText = Strings.Close
                    };
                    await ShowMainDialogAsync(dialog);
                }
            }
        }
    }

    private async void OpenToolWindow(ToolWindowExtension extension)
    {
        await _toolWindowLauncher.OpenAsync(extension, () => TopLevel.GetTopLevel(this) as Window, Notifications);
    }

    private async void GoToInformationPage() => await GoToInformationPageAsync();

    internal Task GoToInformationPageAsync()
    {
        if (SettingsDialog.Current is { DataContext: SettingsDialogViewModel openViewModel } open)
        {
            openViewModel.GoToSettingsPage();
            open.Activate();
            return Task.CompletedTask;
        }

        return ShowSettingsDialogAsync(static dialogViewModel => dialogViewModel.GoToSettingsPage());
    }

    private async Task ShowSettingsDialogAsync(Action<SettingsDialogViewModel> navigate)
    {
        if (DataContext is MainViewModel viewModel && TopLevel.GetTopLevel(this) is Window window)
        {
            using var dialogViewModel = viewModel.CreateSettingsDialog();
            var dialog = new SettingsDialog { DataContext = dialogViewModel };
            HostServices.CopyFrom(dialog, window);
            navigate(dialogViewModel);
            await dialog.ShowDialog(window);
        }
    }

    private void ProjectListToggle_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
            viewModel.ProjectList.Toggle();
    }

    private void OpenFeedbackClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel) return;
        string url = $"https://beutl.beditor.net/feedback?traceId={viewModel.SessionId}";
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    // An open dialog keeps its page.
    private async void OpenSettingsDialog()
    {
        if (SettingsDialog.Current is { } open)
            open.Activate();
        else
            await ShowSettingsDialogAsync(static dialogViewModel => dialogViewModel.GoToAccountSettingsPage());
    }

    private async void OpenTutorialsDialog()
    {
        if (!IsDialogOpen())
            await ShowTutorialsDialogAsync();
    }

    internal async Task ShowTutorialsDialogAsync()
    {
        if (DataContext is not MainViewModel viewModel) return;
        var dialog = new TutorialListDialog(viewModel.AppServices.GetRequiredService<Beutl.Services.Tutorials.ITutorialService>());
        await ShowMainDialogAsync(dialog);
    }

    private Task<FAContentDialogResult> ShowMainDialogAsync(FAContentDialog dialog)
    {
        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is WindowBase window)
            window.Activate();

        return dialog.ShowAsync(topLevel!);
    }

    private bool IsDialogOpen() => TopLevel.GetTopLevel(this) is { } topLevel && FocusedEditCommand.IsDialogOpen(topLevel);

    private void CloseTab(MainViewModel viewModel)
    {
        if (IsDialogOpen())
            return;

        // With nothing left in it to close, a macOS window closes itself. On the other platforms the same key
        // would quit the app, as the main window's close does.
        viewModel.CloseTab(() =>
        {
            if (OperatingSystem.IsMacOS())
                (TopLevel.GetTopLevel(this) as Window)?.Close();
        });

        // The closed tab may have had the focus, and without a focus a key reaches nothing below the window.
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is null)
            Focus();
    }

    private void MinimizeWindow()
    {
        if (TopLevel.GetTopLevel(this) is Window window)
            window.WindowState = WindowState.Minimized;
    }

    private void ToggleZoom()
    {
        if (TopLevel.GetTopLevel(this) is Window window && window.WindowState != WindowState.FullScreen)
        {
            window.WindowState = window.WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }
    }

    private void ToggleFullScreen()
    {
        if (TopLevel.GetTopLevel(this) is Window window)
        {
            window.WindowState = window.WindowState == WindowState.FullScreen
                ? WindowState.Normal
                : WindowState.FullScreen;
        }
    }
}
