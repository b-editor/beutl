using Avalonia;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Beutl.Controls.Navigation;
using Beutl.Helpers;
using Beutl.Logging;
using Beutl.Pages.SettingsPages;
using Beutl.ViewModels;
using Beutl.ViewModels.SettingsPages;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media.Animation;
using FluentAvalonia.UI.Navigation;
using FluentAvalonia.UI.Windowing;
using Microsoft.Extensions.Logging;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;

namespace Beutl.Pages;

public sealed partial class SettingsDialog : FAAppWindow
{
    private readonly PageResolver _pageResolver;
    private readonly ILogger _logger = Log.CreateLogger<SettingsDialog>();
    private object? _pendingNavigation;
    private SettingsDialogViewModel? _viewModel;
    private SettingsSyncScopeViewModel? _settingsSync;
    private bool _isOpened;

    // The open dialog. The macOS application menu stays reachable behind it, and so do the other main windows, so whoever
    // opens the settings asks TryShowCurrent first.
    internal static SettingsDialog? Current { get; private set; }

    // The size the pages are laid out for. Without it, Windows opens the dialog at its default size, which fills most
    // of the screen.
    private const double DefaultWidth = 1080;
    private const double DefaultHeight = 800;

    // Brings the open dialog to the front, on the page that navigate asks for or on the one it is on. False when none is open.
    internal static bool TryShowCurrent(Action<SettingsDialogViewModel>? navigate = null)
    {
        if (Current is not { } open)
            return false;

        if (open.DataContext is SettingsDialogViewModel viewModel)
            navigate?.Invoke(viewModel);

        MainWindows.BringToFront(open);
        return true;
    }

    // Brings the open dialog to navigate's page, or opens one over owner on it.
    internal static Task ShowAsync(
        Avalonia.Controls.Window owner,
        Func<SettingsDialogViewModel> create,
        Action<SettingsDialogViewModel> navigate
    ) => TryShowCurrent(navigate) ? Task.CompletedTask : ShowNewAsync(owner, create, navigate);

    // Opens a new dialog over owner on the page navigate picks.
    internal static async Task ShowNewAsync(
        Avalonia.Controls.Window owner,
        Func<SettingsDialogViewModel> create,
        Action<SettingsDialogViewModel> navigate
    )
    {
        using SettingsDialogViewModel viewModel = create();
        var dialog = new SettingsDialog { DataContext = viewModel };
        HostServices.CopyFrom(dialog, owner);
        navigate(viewModel);
        await dialog.ShowDialog(owner);
    }

    public SettingsDialog()
    {
        Width = DefaultWidth;
        Height = DefaultHeight;
        InitializeComponent();
        if (OperatingSystem.IsWindows())
        {
            TitleBar.ExtendsContentIntoTitleBar = true;
            TitleBar.Height = 40;
            ExtendClientAreaTitleBarHeightHint = TitleBar.Height;
            // The caption buttons are drawn over the content's top right corner and reach into the right end of the
            // pages' title row. The scope selector sits at the row's bottom there, clear of them, and still ends where
            // the rows end.
            SettingsSyncScopeSelector.SetSitsBelowCaptionButtons(this, true);
            // The navigation and the pages are drawn over the title bar area. These areas leave the empty parts of the
            // title row draggable; page content and the navigation's buttons are drawn above them.
            nav.Classes.Add("has-titlebar-drag-area");
            WindowDecorationProperties.SetElementRole(PaneTitleBarDragArea, WindowDecorationsElementRole.TitleBar);
            WindowDecorationProperties.SetElementRole(ContentTitleBarDragArea, WindowDecorationsElementRole.TitleBar);
        }
        else if (OperatingSystem.IsMacOS())
        {
            nav.Margin = new Thickness(0, 22, 0, 0);
            ExtendClientAreaToDecorationsHint = true;
        }

        _pageResolver = new PageResolver();
        _ = new NavigationProvider(frame, _pageResolver);

        List<FANavigationViewItem> items = GetItems();
        nav.MenuItemsSource = items;
        FANavigationViewItem selected = items[0];

        frame.Navigating += Frame_Navigating;
        frame.Navigated += Frame_Navigated;
        nav.ItemInvoked += Nav_ItemInvoked;
        nav.BackRequested += Nav_BackRequested;

        nav.SelectedItem = selected;
        frame.Loaded += OnFrameLoaded;
        Activated += OnActivated;
        Closed += OnClosed;
    }

    private void OnFrameLoaded(object? sender, RoutedEventArgs e)
    {
        // Avalonia 12 attaches the window from its base constructor, before InitializeComponent.
        // Navigation also needs the frame's template, so wait for the frame to finish loading.
        if (_pendingNavigation is { } parameter)
        {
            _pendingNavigation = null;
            OnNavigateRequested(parameter);
        }
        else if (frame.Content is null && nav.SelectedItem is FANavigationViewItem selected)
        {
            OnItemInvoked(selected);
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        WindowPlacement.FitToWorkingArea(this);
        Current = this;
        _isOpened = true;
        _settingsSync?.Open();
    }

    // Edits made here follow this dialog's selector.
    private void OnActivated(object? sender, EventArgs e) => _settingsSync?.Activate();

    private void OnClosed(object? sender, EventArgs e)
    {
        if (Current == this)
            Current = null;
        _isOpened = false;
        // What the pages write while they are taken down is no edit of another environment.
        _settingsSync?.StopRecording();
        // The view model's owner disposes it once the dialog has closed, which puts the edit scope back after whatever the
        // closing dialog still writes. This covers an owner that does not.
        if (_settingsSync is { } settingsSync)
            Dispatcher.UIThread.Post(settingsSync.Close, DispatcherPriority.Background);
        frame.Loaded -= OnFrameLoaded;
        _pendingNavigation = null;
        frame.SetNavigationState("|\n0\n0");
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
            _viewModel.SyncedPagesReplaced -= OnSyncedPagesReplaced;

        _viewModel = DataContext as SettingsDialogViewModel;
        if (_viewModel is { } settingsPage)
        {
            settingsPage.NavigateRequested.Subscribe(OnNavigateRequested);
            settingsPage.SyncedPagesReplaced += OnSyncedPagesReplaced;
        }

        SettingsSyncScopeViewModel? settingsSync = _viewModel?.SettingsSync;
        if (!ReferenceEquals(_settingsSync, settingsSync))
        {
            _settingsSync?.Close();
            _settingsSync = settingsSync;
            SettingsSyncRow.SetSource(this, settingsSync);
            if (_isOpened)
                settingsSync?.Open();
        }
    }

    private void OnNavigateRequested(object obj)
    {
        // App requests the initial page before calling ShowDialog. Keep the latest request
        // without creating an invisible page or an extra entry in the back stack.
        if (!frame.IsLoaded)
        {
            _pendingNavigation = obj;
            return;
        }

        Type pageType = _pageResolver.GetPageType(obj.GetType());

        FANavigationTransitionInfo transitionInfo = SharedNavigationTransitionInfo.Instance;
        frame.Navigate(pageType, obj, transitionInfo);
    }

    // Each settings page with the type name of its view model and its place in the navigation pane; pages that
    // share an order select the same item. A sub page is opened from another page. The pane's own pages also
    // have the item to show and the view model to open them with.
    private sealed record SettingsPageEntry(
        Type PageType,
        string ContextTypeName,
        int Order,
        bool IsSubPage = false,
        Func<FANavigationViewItem>? CreateItem = null,
        Func<SettingsDialogViewModel, object?>? GetContext = null
    );

    private static readonly SettingsPageEntry[] s_pages =
    [
        new(
            typeof(AccountSettingsPage),
            "AccountSettingsPageViewModel",
            0,
            CreateItem: () =>
                NavigationItem(
                    SettingsStrings.Account,
                    typeof(AccountSettingsPage),
                    new FluentIconSource { Icon = FluentIcons.Common.Icon.People }
                ),
            GetContext: settings => settings.Account
        ),
        new(
            typeof(ViewSettingsPage),
            "ViewSettingsPageViewModel",
            1,
            CreateItem: () =>
                NavigationItem(
                    Strings.View,
                    typeof(ViewSettingsPage),
                    new FluentIconSource { Icon = FluentIcons.Common.Icon.Eye }
                ),
            GetContext: settings => settings.View
        ),
        new(
            typeof(EditorSettingsPage),
            nameof(EditorSettingsPageViewModel),
            2,
            CreateItem: () =>
                NavigationItem(
                    Strings.Editor,
                    typeof(EditorSettingsPage),
                    new FluentIconSource { Icon = FluentIcons.Common.Icon.Edit }
                ),
            GetContext: settings => settings.Editor
        ),
        new(
            typeof(PreviewSettingsPage),
            nameof(PreviewSettingsPageViewModel),
            3,
            CreateItem: () =>
                NavigationItem(
                    Strings.Preview,
                    typeof(PreviewSettingsPage),
                    new FluentIconSource { Icon = FluentIcons.Common.Icon.Video }
                ),
            GetContext: settings => settings.Preview
        ),
        new(
            typeof(PerformanceSettingsPage),
            nameof(PerformanceSettingsPageViewModel),
            4,
            CreateItem: () =>
                NavigationItem(
                    SettingsStrings.Performance,
                    typeof(PerformanceSettingsPage),
                    new FluentIconSource { Icon = FluentIcons.Common.Icon.TopSpeed }
                ),
            GetContext: settings => settings.Performance
        ),
        new(
            typeof(VersionControlSettingsPage),
            nameof(VersionControlSettingsPageViewModel),
            5,
            CreateItem: () =>
                NavigationItem(
                    Strings.VersionControl,
                    typeof(VersionControlSettingsPage),
                    new FluentIconSource { Icon = FluentIcons.Common.Icon.BranchFork }
                ),
            GetContext: settings => settings.VersionControl
        ),
        new(
            typeof(KeyMapSettingsPage),
            "KeyMapSettingsPageViewModel",
            6,
            CreateItem: () =>
                NavigationItem(
                    SettingsStrings.Keymap,
                    typeof(KeyMapSettingsPage),
                    new FluentIconSource { Icon = FluentIcons.Common.Icon.Keyboard }
                ),
            GetContext: settings => settings.KeyMap
        ),
        new(
            typeof(FontSettingsPage),
            "FontSettingsPageViewModel",
            7,
            CreateItem: () =>
                NavigationItem(
                    SettingsStrings.Font,
                    typeof(FontSettingsPage),
                    new FluentIconSource { Icon = FluentIcons.Common.Icon.TextFont }
                ),
            GetContext: settings => settings.Font
        ),
        new(
            typeof(ExtensionsSettingsPage),
            "ExtensionsSettingsPageViewModel",
            8,
            CreateItem: () =>
                NavigationItem(
                    Strings.Extensions,
                    typeof(ExtensionsSettingsPage),
                    new FluentIconSource { Icon = FluentIcons.Common.Icon.PuzzlePiece }
                ),
            GetContext: settings => settings.ExtensionsPage
        ),
        new(typeof(EditorExtensionPriorityPage), "EditorExtensionPriorityPageViewModel", 8, IsSubPage: true),
        new(typeof(DecoderPriorityPage), "DecoderPriorityPageViewModel", 8, IsSubPage: true),
        new(typeof(AnExtensionSettingsPage), "AnExtensionSettingsPageViewModel", 8, IsSubPage: true),
        new(
            typeof(ComponentsSettingsPage),
            nameof(ComponentsSettingsPageViewModel),
            9,
            CreateItem: () =>
                NavigationItem(
                    ComponentStrings.Title,
                    typeof(ComponentsSettingsPage),
                    new FluentIconSource { Icon = FluentIcons.Common.Icon.AppsAddIn }
                ),
            GetContext: settings => settings.Components
        ),
        new(
            typeof(AiAgentSettingsPage),
            "AiAgentSettingsPageViewModel",
            10,
            CreateItem: () =>
                NavigationItem(
                    SettingsStrings.AiAgents,
                    typeof(AiAgentSettingsPage),
                    new FluentIcons.Avalonia.Fluent.SymbolIconSource { Symbol = FluentIcons.Common.Symbol.Chat }
                ),
            GetContext: settings => settings.AiAgent
        ),
        new(
            typeof(BrowserSettingsPage),
            "BrowserSettingsPageViewModel",
            11,
            CreateItem: () =>
                NavigationItem(
                    Strings.WebBrowser,
                    typeof(BrowserSettingsPage),
                    new FluentIconSource { Icon = FluentIcons.Common.Icon.Globe }
                ),
            GetContext: settings => settings.Browser
        ),
        new(
            typeof(TerminalSettingsPage),
            nameof(TerminalSettingsPageViewModel),
            12,
            CreateItem: () =>
                NavigationItem(
                    Strings.Terminal,
                    typeof(TerminalSettingsPage),
                    new FluentIconSource { Icon = FluentIcons.Common.Icon.WindowConsole }
                ),
            GetContext: settings => settings.Terminal
        ),
        new(
            typeof(PrivacySettingsPage),
            nameof(PrivacySettingsPageViewModel),
            13,
            CreateItem: () =>
                NavigationItem(
                    SettingsStrings.Privacy,
                    typeof(PrivacySettingsPage),
                    new FluentIconSource { Icon = FluentIcons.Common.Icon.LockClosed }
                ),
            GetContext: settings => settings.Privacy
        ),
        new(
            typeof(InformationPage),
            "InformationPageViewModel",
            14,
            CreateItem: () =>
                NavigationItem(
                    Strings.Info,
                    typeof(InformationPage),
                    new FluentIconSource { Icon = FluentIcons.Common.Icon.Info }
                ),
            GetContext: settings => settings.Information
        ),
    ];

    private static FANavigationViewItem NavigationItem(string content, Type pageType, FAIconSource icon) =>
        new()
        {
            Content = content,
            Tag = pageType,
            IconSource = icon,
        };

    private static List<FANavigationViewItem> GetItems() =>
        [.. s_pages.Where(page => page.CreateItem is not null).Select(page => page.CreateItem!())];

    private void Nav_BackRequested(object? sender, FANavigationViewBackRequestedEventArgs e)
    {
        frame.GoBack();
    }

    private void Nav_ItemInvoked(object? sender, FANavigationViewItemInvokedEventArgs e)
    {
        if (e.InvokedItemContainer is FANavigationViewItem nvi)
        {
            OnItemInvoked(nvi);
        }
    }

    private void OnItemInvoked(FANavigationViewItem nvi)
    {
        if (nvi.Tag is Type typ && DataContext is SettingsDialogViewModel settingsPage)
        {
            FANavigationTransitionInfo transitionInfo = SharedNavigationTransitionInfo.Instance;
            object? parameter = s_pages
                .FirstOrDefault(page => page.PageType.Name == typ.Name)
                ?.GetContext?.Invoke(settingsPage);

            frame.Navigate(typ, parameter, transitionInfo);
        }
    }

    // A page writes settings while it is created, loaded and left, without the user's doing: a box puts a number back
    // into its range, a list that lacks the value clears its selection. Over another environment's configuration none
    // of that is an edit, so nothing is recorded for it until what the navigation started has run.
    private void Frame_Navigating(object sender, FANavigatingCancelEventArgs e)
    {
        if (_settingsSync is not { IsEditingOtherEnvironment: true } settingsSync)
            return;

        IDisposable suspension = settingsSync.SuspendRecording();
        Dispatcher.UIThread.Post(suspension.Dispose, DispatcherPriority.Background);
    }

    // The scope selector now names another environment, or this PC again. The frame keeps one page of each kind and
    // shows it again when asked for that kind, and each of those pages showed, or could go back to, a view model that
    // was just replaced. Handing a shown page another view model would have its boxes write into both while they move
    // from one to the other. So the pages go, with the way back to them, and the page shown is built again over its new
    // view model, without a transition, since it is the same page.
    private void OnSyncedPagesReplaced(object? sender, EventArgs e)
    {
        if (!_isOpened || sender is not SettingsDialogViewModel viewModel || !ReferenceEquals(viewModel, DataContext))
            return;

        Type? shown = frame.Content?.GetType();
        frame.SetNavigationState("|\n0\n0");
        // A sub page was opened from a page that was replaced, so its place is taken by that page.
        SettingsPageEntry? entry = s_pages.FirstOrDefault(page => page.PageType == shown);
        if (entry is { IsSubPage: true })
            entry = s_pages.FirstOrDefault(page => page.Order == entry.Order && page.GetContext is not null);

        if (entry is { GetContext: { } getContext })
            frame.Navigate(entry.PageType, getContext(viewModel), new FASuppressNavigationTransitionInfo());
    }

    private void Frame_Navigated(object sender, FANavigationEventArgs e)
    {
        _logger.LogInformation("Navigate to '{PageName}'.", e.SourcePageType.Name);

        foreach (FANavigationViewItem nvi in nav.MenuItemsSource)
        {
            if (nvi.Tag is Type tag)
            {
                int order1 = _pageResolver.GetOrder(tag);
                int order2 = _pageResolver.GetOrder(e.SourcePageType);

                if (order1 == order2)
                {
                    nav.SelectedItem = nvi;
                    break;
                }
            }
        }
    }

    private sealed class PageResolver : IPageResolver
    {
        public int GetDepth(Type pagetype)
        {
            return IsSubPage(pagetype) ? 1 : 0;
        }

        private static bool IsSubPage(Type pagetype) =>
            s_pages.Any(page => page.IsSubPage && page.PageType == pagetype);

        // The first navigation has no current page, so pagetype can be null; it counts as order 0.
        public int GetOrder(Type pagetype) =>
            s_pages.FirstOrDefault(page => page.PageType.Name == pagetype?.Name)?.Order ?? 0;

        public Type GetPageType(Type contextType) =>
            s_pages.FirstOrDefault(page => page.ContextTypeName == contextType?.Name)?.PageType
            ?? typeof(InformationPage);
    }
}
