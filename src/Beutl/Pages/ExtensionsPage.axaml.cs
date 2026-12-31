using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Api.Objects;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Logging;
using Beutl.Pages.ExtensionsPages;
using Beutl.Pages.ExtensionsPages.DiscoverPages;
using Beutl.ViewModels;
using Beutl.ViewModels.ExtensionsPages;
using Beutl.ViewModels.ExtensionsPages.DiscoverPages;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media.Animation;
using FluentAvalonia.UI.Navigation;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;

namespace Beutl.Pages;

public sealed partial class ExtensionsPage : Window
{
    // How far a page slides in horizontally when the store navigates to it.
    private const double EntranceOffset = 28;

    private readonly ILogger _logger = Log.CreateLogger<ExtensionsPage>();
    // The navigation view's items. It gets them through MenuItemsSource, which leaves its MenuItems empty.
    private readonly List<FANavigationViewItem> _navigationItems;
    private PackageDetailsNavigation? _pendingPackage;
    private string? _pendingSearch;

    internal AsyncReactiveCommand? CurrentRefreshCommand
        => frame.Content is Control { DataContext: ISupportRefreshViewModel viewModel } ? viewModel.Refresh : null;

    internal void OpenPackage(Package package, string? version)
    {
        var navigation = new PackageDetailsNavigation(package, version);
        if (IsLoaded)
            frame.Navigate(typeof(PackageDetailsPage), navigation);
        else
            _pendingPackage = navigation;
    }

    // Opens on what the store has for keyword. Call it before the window loads, as OpenLibrary.
    internal void OpenSearch(string keyword)
    {
        searchTextBox.Text = keyword;
        _pendingSearch = keyword;
    }

    // Opens on the library. Call it before the window loads, since OnFirstLoaded is what navigates to the selected
    // item.
    internal void OpenLibrary()
        => nav.SelectedItem = _navigationItems.Single(item => item.Tag as Type == typeof(LibraryPage));

    // Opens on the library and checks its packages for updates. Call it before the window loads, as OpenLibrary.
    internal void OpenLibraryWithUpdates()
    {
        OpenLibrary();
        if (DataContext is ExtensionsPageViewModel viewModel)
        {
            _ = viewModel.Library.CheckUpdateAfterRefreshAsync();
        }
    }

    public ExtensionsPage()
    {
        InitializeComponent();

        _navigationItems = GetItems();
        nav.MenuItemsSource = _navigationItems;
        FANavigationViewItem selected = _navigationItems[0];

        frame.Navigated += Frame_Navigated;
        frame.Navigating += Frame_Navigating;
        nav.ItemInvoked += Nav_ItemInvoked;
        nav.BackRequested += Nav_BackRequested;

        nav.SelectedItem = selected;

        AddHandler(KeyDownEvent, OnStoreKeyDown, RoutingStrategies.Tunnel);
        Loaded += OnFirstLoaded;
    }

    private void OnStoreKeyDown(object? sender, KeyEventArgs e)
    {
        if (!PickerListNavigation.IsSearchShortcut(e)) return;

        searchTextBox.Focus();
        searchTextBox.SelectAll();
        e.Handled = true;
    }

    private void OnFirstLoaded(object? sender, RoutedEventArgs e)
    {
        Loaded -= OnFirstLoaded;
        if (_pendingPackage is { } package)
        {
            _pendingPackage = null;
            frame.Navigate(typeof(PackageDetailsPage), package);
        }
        else if (_pendingSearch is { } keyword)
        {
            _pendingSearch = null;
            frame.Navigate(typeof(SearchPage), keyword);
        }
        else if (nav.SelectedItem is FANavigationViewItem selected)
        {
            OnItemInvoked(selected);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        frame.SetNavigationState("|\n0\n0");
    }

    private void Search_Click(object? sender, RoutedEventArgs e)
    {
        frame.Navigate(typeof(SearchPage), searchTextBox.Text);
    }

    private static List<FANavigationViewItem> GetItems()
    {
        return
        [
            new FANavigationViewItem()
            {
                Content = Strings.Home,
                Tag = typeof(DiscoverPage),
                IconSource = new FluentIconSource
                {
                    Icon = FluentIcons.Common.Icon.Home
                }
            },
            new FANavigationViewItem()
            {
                Content = Strings.Library,
                Tag = typeof(LibraryPage),
                IconSource = new FluentIconSource
                {
                    Icon = FluentIcons.Common.Icon.Library
                }
            },
        ];
    }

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
            && DataContext is ExtensionsPageViewModel viewModel)
        {
            FANavigationTransitionInfo transitionInfo = SharedNavigationTransitionInfo.Instance;
            if (typ == typeof(LibraryPage))
            {
                frame.Navigate(typ, viewModel.Library, transitionInfo);
            }
            else if (typ == typeof(DiscoverPage))
            {
                frame.Navigate(typ, viewModel.Discover, transitionInfo);
            }
        }
    }

    private void Frame_Navigating(object sender, FANavigatingCancelEventArgs e)
    {
        _logger.LogInformation("Navigate to '{PageName}'.", e.SourcePageType.Name);
        Type type1 = frame.CurrentSourcePageType;
        Type type2 = e.SourcePageType;

        if (type1 == type2 && CurrentRefreshCommand is { } refreshCommand && refreshCommand.CanExecute())
        {
            refreshCommand.Execute();
        }

        if (e.NavigationTransitionInfo is FAEntranceNavigationTransitionInfo entrance)
        {
            // Where motion is reduced the page still fades in, in place.
            entrance.FromHorizontalOffset = UiMotion.IsReduced(this)
                ? 0
                : ComputeEntranceOffset(e.NavigationMode, type1, type2);
            entrance.FromVerticalOffset = 0;
        }
    }

    // Slides the new page in from the side it sits on relative to the page it replaces.
    private static double ComputeEntranceOffset(FANavigationMode mode, Type type1, Type type2)
    {
        if (mode is FANavigationMode.Back)
        {
            return -EntranceOffset;
        }
        else if (mode is FANavigationMode.Forward or FANavigationMode.Refresh)
        {
            return EntranceOffset;
        }
        else
        {
            int num1 = ToNumber(type1);
            int num2 = ToNumber(type2);
            if (num1 > num2)
            {
                return -EntranceOffset;
            }
            else
            {
                return EntranceOffset;
            }
        }
    }

    private void Frame_Navigated(object sender, FANavigationEventArgs e)
    {
        foreach (FANavigationViewItem nvi in _navigationItems)
        {
            if (nvi.Tag is Type tag && tag == e.SourcePageType)
            {
                nav.SelectedItem = nvi;
                return;
            }
        }

        foreach (FANavigationViewItem nvi in _navigationItems)
        {
            if (nvi.Tag is Type tag && e.SourcePageType.Namespace?.EndsWith($"{tag.Name}s") == true)
            {
                nav.SelectedItem = nvi;
                return;
            }
        }
    }

    private static int ToNumber(Type type)
    {
        if (type == typeof(DiscoverPage))
        {
            return 0;
        }
        else if (type == typeof(PackageDetailsPage))
        {
            return 1;
        }
        else
        {
            return -1;
        }
    }
}
