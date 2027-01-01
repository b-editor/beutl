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
        Avalonia.Controls.Window owner, Func<SettingsDialogViewModel> create, Action<SettingsDialogViewModel> navigate)
        => TryShowCurrent(navigate) ? Task.CompletedTask : ShowNewAsync(owner, create, navigate);

    // Opens a new dialog over owner on the page navigate picks.
    internal static async Task ShowNewAsync(
        Avalonia.Controls.Window owner, Func<SettingsDialogViewModel> create, Action<SettingsDialogViewModel> navigate)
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
        InitializeSearch();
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
        StopSearch();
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

        ResetSearch();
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

    // Each settings page with the type of its view model and its place in the navigation pane; pages that
    // share an order select the same item. A sub page is opened from another page.
    private record SettingsPageEntry(Type PageType, Type ContextType, int Order);

    // A page of the pane itself, with the title and the icon of its item and the view model to open it with.
    private sealed record SettingsPaneEntry(
        Type PageType,
        Type ContextType,
        int Order,
        Func<string> GetTitle,
        Func<FAIconSource> CreateIcon,
        Func<SettingsDialogViewModel, object?> GetContext) : SettingsPageEntry(PageType, ContextType, Order);

    private static readonly SettingsPageEntry[] s_pages =
    [
        new SettingsPaneEntry(typeof(AccountSettingsPage), typeof(AccountSettingsPageViewModel), 0,
            () => SettingsStrings.Account, () => new FluentIconSource { Icon = FluentIcons.Common.Icon.People },
            settings => settings.Account),
        new SettingsPaneEntry(typeof(ViewSettingsPage), typeof(ViewSettingsPageViewModel), 1,
            () => Strings.View, () => new FluentIconSource { Icon = FluentIcons.Common.Icon.Eye },
            settings => settings.View),
        new SettingsPaneEntry(typeof(EditorSettingsPage), typeof(EditorSettingsPageViewModel), 2,
            () => Strings.Editor, () => new FluentIconSource { Icon = FluentIcons.Common.Icon.Edit },
            settings => settings.Editor),
        new SettingsPaneEntry(typeof(PreviewSettingsPage), typeof(PreviewSettingsPageViewModel), 3,
            () => Strings.Preview, () => new FluentIconSource { Icon = FluentIcons.Common.Icon.Video },
            settings => settings.Preview),
        new SettingsPaneEntry(typeof(PerformanceSettingsPage), typeof(PerformanceSettingsPageViewModel), 4,
            () => SettingsStrings.Performance, () => new FluentIconSource { Icon = FluentIcons.Common.Icon.TopSpeed },
            settings => settings.Performance),
        new SettingsPaneEntry(typeof(VersionControlSettingsPage), typeof(VersionControlSettingsPageViewModel), 5,
            () => Strings.VersionControl, () => new FluentIconSource { Icon = FluentIcons.Common.Icon.BranchFork },
            settings => settings.VersionControl),
        new SettingsPaneEntry(typeof(KeyMapSettingsPage), typeof(KeyMapSettingsPageViewModel), 6,
            () => SettingsStrings.Keymap, () => new FluentIconSource { Icon = FluentIcons.Common.Icon.Keyboard },
            settings => settings.KeyMap),
        new SettingsPaneEntry(typeof(FontSettingsPage), typeof(FontSettingsPageViewModel), 7,
            () => SettingsStrings.Font, () => new FluentIconSource { Icon = FluentIcons.Common.Icon.TextFont },
            settings => settings.Font),
        new SettingsPaneEntry(typeof(ExtensionsSettingsPage), typeof(ExtensionsSettingsPageViewModel), 8,
            () => Strings.Extensions, () => new FluentIconSource { Icon = FluentIcons.Common.Icon.PuzzlePiece },
            settings => settings.ExtensionsPage),
        new(typeof(EditorExtensionPriorityPage), typeof(EditorExtensionPriorityPageViewModel), 8),
        new(typeof(DecoderPriorityPage), typeof(DecoderPriorityPageViewModel), 4),
        new(typeof(AnExtensionSettingsPage), typeof(AnExtensionSettingsPageViewModel), 8),
        new SettingsPaneEntry(typeof(ComponentsSettingsPage), typeof(ComponentsSettingsPageViewModel), 9,
            () => ComponentStrings.Title, () => new FluentIconSource { Icon = FluentIcons.Common.Icon.AppsAddIn },
            settings => settings.Components),
        new SettingsPaneEntry(typeof(AiAgentSettingsPage), typeof(AiAgentSettingsPageViewModel), 10,
            () => SettingsStrings.AiAgents, () => new FluentIcons.Avalonia.Fluent.SymbolIconSource { Symbol = FluentIcons.Common.Symbol.Chat },
            settings => settings.AiAgent),
        new SettingsPaneEntry(typeof(BrowserSettingsPage), typeof(BrowserSettingsPageViewModel), 11,
            () => Strings.WebBrowser, () => new FluentIconSource { Icon = FluentIcons.Common.Icon.Globe },
            settings => settings.Browser),
        new SettingsPaneEntry(typeof(TerminalSettingsPage), typeof(TerminalSettingsPageViewModel), 12,
            () => Strings.Terminal, () => new FluentIconSource { Icon = FluentIcons.Common.Icon.WindowConsole },
            settings => settings.Terminal),
        new SettingsPaneEntry(typeof(PrivacySettingsPage), typeof(PrivacySettingsPageViewModel), 13,
            () => SettingsStrings.Privacy, () => new FluentIconSource { Icon = FluentIcons.Common.Icon.LockClosed },
            settings => settings.Privacy),
        new SettingsPaneEntry(typeof(InformationPage), typeof(InformationPageViewModel), 14,
            () => Strings.Info, () => new FluentIconSource { Icon = FluentIcons.Common.Icon.Info },
            settings => settings.Information),
    ];

    private static List<FANavigationViewItem> GetItems()
        =>
        [
            .. s_pages.OfType<SettingsPaneEntry>().Select(page => new FANavigationViewItem
            {
                Content = page.GetTitle(), Tag = page.PageType, IconSource = page.CreateIcon(),
            }),
        ];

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
        if (nvi.Tag is Type typ
            && DataContext is SettingsDialogViewModel settingsPage)
        {
            FANavigationTransitionInfo transitionInfo = SharedNavigationTransitionInfo.Instance;
            object? parameter = s_pages.OfType<SettingsPaneEntry>().FirstOrDefault(page => page.PageType == typ)
                ?.GetContext(settingsPage);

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
        if (FindPaneEntry(shown) is { } entry)
            frame.Navigate(entry.PageType, entry.GetContext(viewModel), new FASuppressNavigationTransitionInfo());

        UpdateSearch();
    }

    // The page of the pane that a page belongs to: itself, or the one a sub page is opened from.
    private static SettingsPaneEntry? FindPaneEntry(Type? pageType)
        => s_pages.FirstOrDefault(page => page.PageType == pageType) is { } entry
            ? s_pages.OfType<SettingsPaneEntry>().FirstOrDefault(page => page.Order == entry.Order)
            : null;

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

        if (!_isOpeningSearchResult)
        {
            _openedSearchItem = null;
            SelectShownResult();
        }
    }

    private sealed class PageResolver : IPageResolver
    {
        public int GetDepth(Type pagetype)
        {
            return IsSubPage(pagetype) ? 1 : 0;
        }

        private static bool IsSubPage(Type pagetype)
            => s_pages.Any(page => page is not SettingsPaneEntry && page.PageType == pagetype);

        // The first navigation has no current page, so pagetype can be null; it counts as order 0.
        public int GetOrder(Type pagetype)
            => s_pages.FirstOrDefault(page => page.PageType.Name == pagetype?.Name)?.Order ?? 0;

        public Type GetPageType(Type contextType)
            => s_pages.FirstOrDefault(page => page.ContextType == contextType)?.PageType
               ?? typeof(InformationPage);
    }
}
