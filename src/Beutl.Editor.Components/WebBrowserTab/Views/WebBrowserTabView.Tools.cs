using System.Collections.Specialized;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Services;
using FluentIcons.Avalonia.Fluent;

namespace Beutl.Editor.Components.WebBrowserTab.Views;

internal partial class WebBrowserTabView
{
    private INotificationService Notifications => ControlNotifications.FromDataContextOrDefault(this);

    private Action? _closePanelAction;

    private void OnProfileChanged()
    {
        if (_viewModel is not { } vm)
            return;
        AddressTextBox.CancelSearchSuggestions();
        AddressTextBox.SuggestionsEnabled = vm.Profile.SuggestionsEnabled;
        AddressTextBox.SuggestionProvider = (query, token) =>
            WebSearchSuggestions.Default.GetSuggestionsAsync(query, token, vm.Profile.Engine);
        SearchEngineLabel.Text = vm.Profile.Engine.ToString();
        if (vm.Profile.Error != null)
            ShowToolStatus(string.Format(Strings.BrowserStorageError, vm.Profile.Error));
    }

    private void ShowToolStatus(string message)
    {
        // A page-tool result must not cancel a native response waiting for download confirmation.
        if (_pendingPageDownloadRequest?.Source != null)
            return;
        ClearPageDownloadRequest();
        DownloadStatusPanel.IsVisible = true;
        DownloadStatusText.Text = message;
        ToolTip.SetTip(DownloadStatusText, null);
    }

    private void CheckProfileSave(bool success)
    {
        if (!success)
            ShowToolStatus(string.Format(Strings.BrowserStorageError, _viewModel?.Profile.Error));
    }

    internal void ShowBrowserPanel(string title, Control content, Action? onClose = null)
    {
        CloseBrowserPanel();
        ToolPanelTitle.Text = title;
        ToolPanelContent.Content = content;
        _closePanelAction = onClose;
        BrowserSurface.IsVisible = false;
        ToolPanel.IsVisible = true;
    }

    internal void CloseBrowserPanel()
    {
        // A panel shown in place of the page also dismisses the download options popup that floats over it.
        CloseDownloadOptionsPopup(cancel: true);
        Action? close = _closePanelAction;
        _closePanelAction = null;
        ToolPanel.IsVisible = false;
        ToolPanelContent.Content = null;
        BrowserSurface.IsVisible = true;
        close?.Invoke();
    }

    private void OnCloseBrowserPanelClick(object? sender, RoutedEventArgs e) => CloseBrowserPanel();

    // The banners float in a popup below the address bar instead of taking a row of the layout, so showing
    // one never resizes the page. Their own IsVisible still decides whether each card is in the stack; this
    // only opens the popup while at least one of them is shown, and only once the view is in a window.
    private void OnBannerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty)
            UpdateBannerPopup();
    }

    internal void UpdateBannerPopup()
    {
        bool show =
            !_disposed
            && this.IsAttachedToVisualTree()
            && (ErrorBanner.IsVisible || AgentPanel.IsVisible || DownloadStatusPanel.IsVisible || FindPanel.IsVisible);
        if (show)
            SyncPopupSizes();
        else
        {
            // Hiding is at once, as with the command palette: settle a show animation still running.
            UiMotion.Cancel(BannerScroll);
            BannerScroll.Opacity = 1;
        }
        if (BannerPopup.IsOpen != show)
            BannerPopup.IsOpen = show;
    }

    // Like the command palette (OverlayMotion), the popup fades in while its card grows slightly into place.
    private void OnBannerPopupOpened(object? sender, EventArgs e) =>
        UiMotion.Pop(BannerScroll, UiMotion.Normal, PopupStartScale);

    private void OnViewPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty)
            SyncPopupSizes();
    }

    // The popups are centered below the address bar at a moderate width, however wide the tab is.
    private const double MaxPopupWidth = 600;

    // The scale a showing popup grows from, as in OverlayMotion.
    private const double PopupStartScale = 0.97;

    // A popup takes the height of its card, but never more than the space below the address bar, so its
    // buttons stay reachable on a short tab and directly under the content on a tall one.
    private void SyncPopupSizes()
    {
        double available = Bounds.Height - AddressBar.Bounds.Height;
        if (available <= 0)
            return;
        // The card margins and the popup offset below the address bar come out of the same space.
        double maxHeight = Math.Max(0, available - 16);
        if (Math.Abs(DownloadOptionsCard.MaxHeight - maxHeight) > 0.5)
            DownloadOptionsCard.MaxHeight = maxHeight;
        if (Math.Abs(BannerScroll.MaxHeight - maxHeight) > 0.5)
            BannerScroll.MaxHeight = maxHeight;
        double width = Math.Min(AddressBar.Bounds.Width, MaxPopupWidth);
        if (width <= 0)
            return;
        // Width starts unset (NaN), which no magnitude comparison would ever replace.
        if (double.IsNaN(BannerPopup.Width) || Math.Abs(BannerPopup.Width - width) > 0.5)
            BannerPopup.Width = width;
        if (double.IsNaN(DownloadOptionsPopup.Width) || Math.Abs(DownloadOptionsPopup.Width - width) > 0.5)
            DownloadOptionsPopup.Width = width;
    }

    private void OnBookmarksChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateBlankPageState();

    private void UpdateBlankPageState()
    {
        bool hasBookmarks = _viewModel?.Bookmarks.Count > 0;
        BrowserEmptyState.IsVisible = !hasBookmarks && !BookmarkEditor.IsVisible;
        BookmarkListPanel.IsVisible = hasBookmarks && !BookmarkEditor.IsVisible;
        BlankPageContent.VerticalAlignment =
            hasBookmarks && !BookmarkEditor.IsVisible
                ? Avalonia.Layout.VerticalAlignment.Top
                : Avalonia.Layout.VerticalAlignment.Center;
    }

    private void OnStartSearchClick(object? sender, RoutedEventArgs e)
    {
        AddressTextBox.Focus();
        AddressTextBox.SelectAll();
    }

    private void OnShowBookmarkEditorClick(object? sender, RoutedEventArgs e)
    {
        BookmarkEditor.IsVisible = true;
        BookmarkEditorError.Text = string.Empty;
        BookmarkEditorError.IsVisible = false;
        UpdateBlankPageState();
        BookmarkUrlInput.Focus();
    }

    private void OnCancelBookmarkEditorClick(object? sender, RoutedEventArgs e)
    {
        BookmarkEditor.IsVisible = false;
        BookmarkUrlInput.Text = string.Empty;
        BookmarkNameInput.Text = string.Empty;
        BookmarkEditorError.Text = string.Empty;
        BookmarkEditorError.IsVisible = false;
        UpdateBlankPageState();
    }

    private void OnSaveBookmarkClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not { } vm)
            return;
        if (
            !ViewModels.WebBrowserTabViewModel.TryNormalizeAddress(BookmarkUrlInput.Text, out Uri uri)
            || !BrowserProfile.IsAllowedUrl(uri.AbsoluteUri)
        )
        {
            ShowBookmarkError(Strings.InvalidWebAddress);
            return;
        }
        if (!vm.Profile.AddBookmark(uri, BookmarkNameInput.Text?.Trim() ?? string.Empty))
        {
            ShowBookmarkError(string.Format(Strings.BrowserStorageError, vm.Profile.Error));
            return;
        }
        OnCancelBookmarkEditorClick(sender, e);
    }

    private void OnBookmarkCurrentPageClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not { HasWebAddress.Value: true } vm)
            return;
        if (!vm.Profile.AddBookmark(vm.CurrentUri, vm.PageTitle ?? string.Empty))
        {
            Notifications.ShowError(
                Strings.BrowserBookmarks,
                string.Format(Strings.BrowserStorageError, vm.Profile.Error)
            );
            return;
        }
        Notifications.ShowSuccess(
            Strings.BrowserBookmarks,
            string.Format(Strings.BrowserBookmarkAdded, vm.Profile.Bookmarks[0].Title)
        );
    }

    private void ShowBookmarkError(string message)
    {
        BookmarkEditorError.Text = message;
        BookmarkEditorError.IsVisible = true;
    }

    private void OnOpenBookmarkClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BrowserBookmark item } && _viewModel is { } vm)
        {
            vm.Address.Value = item.Url;
            NavigateFromAddress();
        }
    }

    private void OnRemoveBookmarkClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BrowserBookmark item } && _viewModel is { } vm)
            CheckProfileSave(vm.Profile.RemoveBookmark(item));
    }

    private ItemsControl? _historyItems;
    private EmptyState? _historyEmpty;
    private TextBlock? _historyFeedback;
    private StackPanel? _historyContent;

    private void OnDownloadHistoryChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        RefreshDownloadHistory();

    private void RefreshDownloadHistory()
    {
        if (_historyItems == null || _viewModel is not { } vm)
            return;
        _historyItems.ItemsSource = vm
            .Profile.Downloads.Select(record => new BrowserDownloadHistoryItem(
                record,
                vm.CanAddDownloadedFile(record.FilePath)
            ))
            .ToArray();
        bool empty = vm.Profile.Downloads.Count == 0;
        _historyEmpty!.IsVisible = empty;
        _historyItems.IsVisible = !empty;
        _historyContent!.VerticalAlignment = empty
            ? Avalonia.Layout.VerticalAlignment.Center
            : Avalonia.Layout.VerticalAlignment.Top;
    }

    private void OnDownloadHistoryClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel == null)
            return;
        var items = new ItemsControl { ItemTemplate = (IDataTemplate)Resources["DownloadHistoryItemTemplate"]! };
        var empty = new EmptyState
        {
            Title = Strings.BrowserHistoryEmpty,
            Description = Strings.BrowserHistoryEmptyHint,
            Margin = new Avalonia.Thickness(12, 16),
            Icon = new FluentIcon { Icon = FluentIcons.Common.Icon.ArrowDownload },
        };
        var feedback = new TextBlock
        {
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            IsVisible = false,
            Classes = { "browserSecondary" },
        };
        var content = new StackPanel
        {
            MaxWidth = 600,
            Margin = new Avalonia.Thickness(12),
            Spacing = 8,
            Children = { feedback, empty, items },
        };
        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = content,
        };
        ShowBrowserPanel(Strings.BrowserDownloads, scroll, () =>
        {
            _historyItems = null;
            _historyEmpty = null;
            _historyFeedback = null;
            _historyContent = null;
        });
        _historyItems = items;
        _historyEmpty = empty;
        _historyFeedback = feedback;
        _historyContent = content;
        RefreshDownloadHistory();
    }

    private void WithHistoryRecord(object? sender, Action<BrowserDownloadRecord> action)
    {
        if (sender is not Button { Tag: BrowserDownloadRecord record })
            return;
        try
        {
            action(record);
        }
        catch (Exception ex)
        {
            ShowHistoryFeedback(ex.Message);
        }
    }

    // The feedback line exists only while the downloads panel is open; otherwise the message is dropped.
    private void ShowHistoryFeedback(string message)
    {
        if (_historyFeedback != null)
        {
            _historyFeedback.Text = message;
            _historyFeedback.IsVisible = true;
        }
    }

    private static void RequireHistoryFile(BrowserDownloadRecord record)
    {
        if (!File.Exists(record.FilePath))
            throw new FileNotFoundException(Strings.BrowserFileMissing, record.FilePath);
    }

    private void OnOpenHistoryFileClick(object? sender, RoutedEventArgs e) => WithHistoryRecord(sender, record =>
        {
            RequireHistoryFile(record);
            // The system runs a downloaded program it is asked to open, so only media is opened; other files have their folder.
            if (!BrowserMediaDownload.IsMediaFile(record.FilePath))
                return;
            Process.Start(new ProcessStartInfo(record.FilePath) { UseShellExecute = true });
        });

    private void OnOpenHistoryFolderClick(object? sender, RoutedEventArgs e) => WithHistoryRecord(sender, record =>
        {
            string directory = Path.GetDirectoryName(record.FilePath)!;
            if (!Directory.Exists(directory))
                throw new DirectoryNotFoundException(Strings.BrowserFileMissing);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        });

    private async void OnImportHistoryClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BrowserDownloadRecord record } || _viewModel is not { } vm)
            return;
        try
        {
            RequireHistoryFile(record);
            await vm.AddDownloadedMediaAsync(record.FilePath, CancellationToken.None);
        }
        catch (Exception ex)
        {
            if (!_disposed && ReferenceEquals(_viewModel, vm))
            {
                ShowHistoryFeedback(ex.Message);
            }
        }
    }

    private void OnRetryHistoryClick(object? sender, RoutedEventArgs e) => WithHistoryRecord(sender, record =>
        {
            // A form's response or a generated file has no address that answers a GET with the same file.
            if (!record.CanRequestAgain)
                return;
            Uri.TryCreate(record.Referrer, UriKind.Absolute, out Uri? referrer);
            _ = DownloadMediaAsync(
                new Uri(record.Url),
                Path.GetFileName(record.FilePath),
                referrer,
                record.ReferrerPolicy
            );
        });

    private void OnRemoveHistoryClick(object? sender, RoutedEventArgs e) => WithHistoryRecord(sender, record =>
        {
            if (_viewModel is { } vm)
                CheckProfileSave(vm.Profile.RemoveDownload(record));
        });

    private async void OnBrowserSettingsClick(object? sender, RoutedEventArgs e)
    {
        if (
            _viewModel?.GetService(typeof(IBrowserSettingsHost)) is not IBrowserSettingsHost host
            || TopLevel.GetTopLevel(this) is not Window owner
        )
        {
            ShowToolStatus(Strings.WebBrowserActionFailed);
            return;
        }

        try
        {
            await host.OpenBrowserSettingsAsync(owner);
        }
        catch (Exception ex)
        {
            if (!_disposed)
                ShowToolStatus(ex.Message);
        }
    }
}
