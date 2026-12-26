using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;

namespace Beutl.Editor.Components.WebBrowserTab.Views;

internal partial class WebBrowserTabView : UserControl, IDisposable, IWebViewReparentingContent
{
    internal static readonly Uri LinuxWebViewSetupGuide = new(
        "https://docs.avaloniaui.net/docs/app-development/embedding-web-content#linux"
    );

    private readonly Func<Uri, NativeWebView> _createWebView;
    private readonly Func<(bool IsAvailable, string? Detail, bool ShowLinuxRuntimeHelp)> _getWebViewAvailability;
    private readonly Func<Uri, Task<bool>>? _launchInDefaultBrowser;
    private readonly Func<NativeWebView, Task<string?>> _getPageTitle;
    private readonly Func<NativeWebView, Task<string?>> _getPageContentType;
    private readonly Func<NativeWebView, bool> _canReparentWebView;
    private readonly Func<NativeWebView, Uri, Uri, bool> _navigateWithReferrer;
    private readonly Func<NativeWebView, IAsyncDisposable> _beginReparenting;
    private readonly bool _navigationStartedIncludesSubframes;
    private readonly bool _handlesMediaResponsesNatively;
    private bool? _generatedDownloadAdoptionOverride;
    private readonly bool? _reportsNavigationCommits;
    private NativeWebView? _webView;
    private BrowserAdBlockSession? _adBlockSession;
    private IDisposable? _nativeBrowserHandler;
    private int _nativeDownloadHandlerVersion;
    private WebBrowserTabViewModel? _viewModel;

    // A tool tab that is not shown is out of the visual tree, where NativeWebView destroys its native web view. The
    // page would then load again, without its state or its referrer, once the tab is shown, so a scope keeps it meanwhile.
    private IAsyncDisposable? _hiddenScope;
    private bool _disposed;

    public WebBrowserTabView()
        : this(
            static uri => new NativeWebView { Source = uri },
            GetWebViewAvailability,
            faviconLoader: BrowserFaviconLoader.Default
        ) { }

    internal WebBrowserTabView(
        Func<Uri, NativeWebView> createWebView,
        Func<(bool IsAvailable, string? Detail, bool ShowLinuxRuntimeHelp)> getWebViewAvailability,
        Func<Uri, Task<bool>>? launchInDefaultBrowser = null,
        Func<NativeWebView, Task<string?>>? getPageTitle = null,
        Func<NativeWebView, bool>? canReparentWebView = null,
        bool? navigationStartedIncludesSubframes = null,
        BrowserFaviconLoader? faviconLoader = null,
        bool? handlesMediaResponsesNatively = null,
        bool? generatedDownloadAdoptionOverride = null,
        Func<NativeWebView, Task<string?>>? getPageContentType = null,
        Func<NativeWebView, Uri, Uri, bool>? navigateWithReferrer = null,
        Func<NativeWebView, IAsyncDisposable>? beginReparenting = null,
        bool? reportsNavigationCommits = null
    )
    {
        _createWebView = createWebView;
        _getWebViewAvailability = getWebViewAvailability;
        _launchInDefaultBrowser = launchInDefaultBrowser;
        _getPageTitle = getPageTitle ?? (static webView => webView.InvokeScript("document.title"));
        _getPageContentType = getPageContentType ?? (static webView => webView.InvokeScript("document.contentType"));
        _canReparentWebView = canReparentWebView ?? (static webView => webView.TryGetPlatformHandle() is not null);
        _navigateWithReferrer = navigateWithReferrer ?? NavigateWithReferrer;
        _beginReparenting = beginReparenting ?? (static webView => webView.BeginReparentingAsync());
        // WKWebView, WebKitGTK and WPE all report subframe navigations through NavigationStarted.
        _navigationStartedIncludesSubframes = navigationStartedIncludesSubframes
            ?? (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux());
        // The macOS and Windows handlers turn a main-frame media response into a download. WebKitGTK shows media
        // itself, so Linux checks the request or the shown page instead.
        _handlesMediaResponsesNatively = handlesMediaResponsesNatively ?? !OperatingSystem.IsLinux();
        _generatedDownloadAdoptionOverride = generatedDownloadAdoptionOverride;
        _reportsNavigationCommits = reportsNavigationCommits;
        FaviconLoader = faviconLoader;
        InitializeComponent();
        foreach (Control banner in new Control[] { ErrorBanner, AgentPanel, DownloadStatusPanel, FindPanel })
            banner.PropertyChanged += OnBannerPropertyChanged;
        PropertyChanged += OnViewPropertyChanged;
        AddressTextBox.SearchSuggestionsChanged += OnSearchSuggestionsChanged;
        AddHandler(KeyDownEvent, OnBrowserKeyDown, RoutingStrategies.Tunnel);
        WebViewHost.AddHandler(KeyDownEvent, OnWebViewKeyDown, RoutingStrategies.Bubble);
        Loaded += OnLoaded;
    }

    public BrowserFaviconLoader? FaviconLoader { get; }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        // The popups belong to this tab's window; leaving it must not leave them floating over another tab.
        // The banners reopen on return from their visibility; the download options hide without declining
        // the choice and are restored on attach, as the panel hosting them stayed with the tab before.
        BannerPopup.IsOpen = false;
        HideDownloadOptionsPopupForDetach();
        if (
            !_disposed
            && _hiddenScope == null
            && _webView is { } webView
            && ReferenceEquals(WebViewHost.Content, webView)
            && _canReparentWebView(webView)
        )
        {
            _hiddenScope = _beginReparenting(webView);
        }
    }

    // The web view attaches after this view and takes its native web view back, and the scope ends after that. Avalonia
    // begins no other scope until it has let one go, so a tab hidden again before then keeps this one.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateBannerPopup();
        RestoreDownloadOptionsPopup();
        if (_hiddenScope == null)
            return;
        Dispatcher.UIThread.Post(
            () =>
            {
                if (this.IsAttachedToVisualTree())
                    EndHiddenScope();
            },
            DispatcherPriority.Loaded
        );
    }

    // Ended while the tab is still out of the tree, the scope destroys the native web view.
    private void EndHiddenScope()
    {
        if (_hiddenScope is not { } scope)
            return;
        _hiddenScope = null;
        _ = scope.DisposeAsync().AsTask();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_disposed)
            return;
        var viewModel = DataContext as WebBrowserTabViewModel;
        if (ReferenceEquals(_viewModel, viewModel))
        {
            return;
        }

        WebBrowserTabViewModel? previousViewModel = _viewModel;
        ResetPageStateForRebind();
        UnsubscribeFromViewModel();
        _viewModel = viewModel;
        if (viewModel == null)
        {
            AddressTextBox.SuggestionsEnabled = false;
            AddressTextBox.SuggestionProvider = static (_, _) => Task.FromResult<IReadOnlyList<string>>([]);
            DisposeWebView();
            UpdateBlankPageState();
            OnCancelBookmarkEditorClick(this, new RoutedEventArgs());
            return;
        }
        if (_webView != null && previousViewModel != null && _webView.Source == viewModel.CurrentUri)
        {
            // The document is still displayed, so keep its commit across a context rebind.
            // Source may be a provisional URL; the previous model knows the last loaded page.
            viewModel.AdoptCommittedPage(previousViewModel);
        }
        AttachToViewModel(viewModel);
    }

    // Work, offers and panels that belong to the page the previous context was showing.
    private void ResetPageStateForRebind()
    {
        _adBlockSession?.Dispose();
        _adBlockSession = null;
        _nativeNewWindow = null;
        _openerNavigation = null;
        _downloadCancellation?.Cancel();
        _agentDownload?.Cancel();
        _agentDownload = null;
        ClearDeferredNativeDownloads();
        ResetPageDownloadRequests();
        CloseBrowserPanel();
        BannerPopup.IsOpen = false;
        _pageRevision++;
        _findRequest?.Cancel();
        AddressTextBox.CancelSearchSuggestions();
    }

    private void UnsubscribeFromViewModel()
    {
        if (_viewModel != null)
        {
            DetachAgent(_viewModel);
            _viewModel.Disposing -= Dispose;
            _viewModel.Profile.SettingsChanged -= OnProfileChanged;
            _viewModel.Profile.Bookmarks.CollectionChanged -= OnBookmarksChanged;
            _viewModel.Profile.Downloads.CollectionChanged -= OnDownloadHistoryChanged;
        }
    }

    private void AttachToViewModel(WebBrowserTabViewModel viewModel)
    {
        viewModel.Disposing += Dispose;
        viewModel.Profile.SettingsChanged += OnProfileChanged;
        viewModel.Profile.Bookmarks.CollectionChanged += OnBookmarksChanged;
        viewModel.Profile.Downloads.CollectionChanged += OnDownloadHistoryChanged;
        AttachAgent(viewModel);
        UpdateBlankPageState();
        OnCancelBookmarkEditorClick(this, new RoutedEventArgs());
        OnProfileChanged();
        UpdateBannerPopup();

        if (_webView is { } webView)
        {
            Uri uri = viewModel.CurrentUri;
            _adBlockSession = CreateAdBlockSession(webView, viewModel.Profile, uri);
            bool held = HoldAdapterAddress(uri);
            if (webView.Source != uri)
            {
                InvalidatePageDownloadRequests(navigationStarted: true);
                viewModel.BeginNavigation(uri);
                if (!held)
                    webView.Source = uri;
            }
        }

        EnsureWebView();
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        EnsureWebView();
    }

    private void EnsureWebView()
    {
        if (_disposed || _viewModel == null || _webView != null)
        {
            return;
        }

        (bool isAvailable, string? detail, bool showLinuxRuntimeHelp) = _getWebViewAvailability();
        if (!isAvailable)
        {
            _viewModel.SetWebViewUnavailable(detail, showLinuxRuntimeHelp);
            return;
        }

        Uri initialUri = _viewModel.CurrentUri;
        bool downloadInitialMedia = BrowserMediaDownload.IsMediaLink(initialUri);
        Uri? openerReferrer = _viewModel.TakeOpenerReferrer();
        if (downloadInitialMedia)
            _viewModel.CompleteNavigation(WebBrowserTabViewModel.BlankPage, true, false, false);
        if (initialUri != WebBrowserTabViewModel.BlankPage && !downloadInitialMedia)
            _viewModel.BeginNavigation(initialUri);
        // NativeWebView requests its Source without headers as soon as its adapter exists. A tab a page opened
        // starts blank instead, and its adapter, or ad blocking once its rules are in place, sends the referrer.
        _openerNavigation =
            openerReferrer != null && !downloadInitialMedia && BrowserMediaDownload.IsHttpUri(initialUri)
                ? (initialUri, openerReferrer)
                : null;
        _openerNavigationIssued = false;
        NativeWebView webView = _createWebView(
            downloadInitialMedia || _openerNavigation != null || _viewModel.Profile.BlockAds
                ? WebBrowserTabViewModel.BlankPage
                : initialUri
        );
        _adBlockSession = CreateAdBlockSession(
            webView,
            _viewModel.Profile,
            downloadInitialMedia ? WebBrowserTabViewModel.BlankPage : initialUri
        );
        webView.EnvironmentRequested += OnEnvironmentRequested;
        webView.AdapterCreated += LinuxWebKitCookies.PersistCookies;
        webView.AdapterCreated += OnAdapterCreated;
        webView.AdapterDestroyed += OnAdapterDestroyed;
        webView.NavigationStarted += OnNavigationStarted;
        webView.NavigationCompleted += OnNavigationCompleted;
        webView.NewWindowRequested += OnNewWindowRequested;
        webView.WebMessageReceived += OnWebMessageReceived;
        _webView = webView;
        BrowserWebViewRegistry.Register(webView);
        WebViewHost.Content = webView;
        if (downloadInitialMedia)
        {
            WebBrowserTabViewModel initiatingViewModel = _viewModel;
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_viewModel, initiatingViewModel))
                    _ = DownloadMediaAsync(initialUri, null, openerReferrer);
            });
        }
    }

    private BrowserAdBlockSession CreateAdBlockSession(NativeWebView webView, BrowserProfile profile, Uri initialUri) =>
        new(
            webView,
            profile,
            initialUri,
            ShowToolStatus,
            navigate: uri => ResumeNavigation(webView, uri),
            getPage: () => AdBlockPage(webView)
        );

    // NativeWebView issues its last address before AdapterCreated. Hold the first document until the
    // native handlers can observe its response and install the script that runs at document start.
    private Uri? _pendingAdapterAddress;

    private void OnEnvironmentRequested(object? sender, WebViewEnvironmentRequestedEventArgs e)
    {
        BrowserWebViewEnvironment.Configure(sender, e);
        if (
            sender is NativeWebView webView
            && e
                is WindowsWebView2EnvironmentRequestedEventArgs
                    or AppleWKWebViewEnvironmentRequestedEventArgs
                    or GtkWebViewEnvironmentRequestedEventArgs
                    or LinuxWpeWebViewEnvironmentRequestedEventArgs
        )
            PrepareNativeAdapter(webView);
    }

    private void PrepareNativeAdapter(NativeWebView webView)
    {
        if (_viewModel == null)
            return;
        _pendingAdapterAddress = _viewModel.CurrentUri;
        webView.Navigate(WebBrowserTabViewModel.BlankPage);
    }

    private bool HoldAdapterAddress(Uri uri)
    {
        if (_pendingAdapterAddress == null)
            return false;
        _pendingAdapterAddress = uri;
        return true;
    }

    private void SupersedeHeldAdapterAddress(Uri? request)
    {
        if (_pendingAdapterAddress == null || request == null || !BrowserMediaDownload.IsHttpUri(request))
            return;
        // Keep holding address bar requests until setup finishes, without replaying the previous address.
        _pendingAdapterAddress = WebBrowserTabViewModel.BlankPage;
        _openerNavigation = null;
    }

    internal async void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        if (_disposed || _webView == null)
        {
            return;
        }

        _hasAdapter = true;
        int handlerVersion = InvalidateNativeDownloads();
        UpdateHistoryState();
        IPlatformHandle? handle = e.TryGetPlatformHandle();
        NativeWebView webView = _webView;
        // An agent that opens the tab is active before there is a web view.
        if (_viewModel?.Agent.IsActive.Value == true)
            KeepFocusFromPage(handle, true);
        if (_pendingPageDownloadRequest?.Source != null)
            ClearPageDownloadRequest();
        _nativeBrowserHandler?.Dispose();
        bool IsCurrent() => handlerVersion == _nativeDownloadHandlerVersion && ReferenceEquals(webView, _webView);
        void OnDownload(Uri uri, string name, IBrowserDownloadSource source)
        {
            if (!IsCurrent())
            {
                source.Dispose();
                return;
            }
            if (OperatingSystem.IsWindows())
                OnWindowsNativeDownloadRequested(uri, name, source);
            else
                OnNativeDownloadRequested(uri, name, source);
        }
        void OnWindowOpened(Uri request)
        {
            if (IsCurrent())
                OnNativeWindowOpenRequested(request);
        }
        void OnGeneratedDownload(Uri? creator, string name, IBrowserDownloadSource source, Uri? document)
        {
            if (!IsCurrent())
            {
                source.Dispose();
                return;
            }
            OnGeneratedDownloadRequested(creator, name, source, document);
        }
        if (OperatingSystem.IsMacOS())
        {
            _nativeBrowserHandler = MacOSBrowserDownloadHandler.TryAttach(
                handle,
                OnDownload,
                OnGeneratedDownload,
                OnNativeNavigationCommitted,
                OnNativeNavigationStarted,
                OnNativeNavigationFailed,
                OnNativeHistoryChanged,
                OnNativeNewWindowRequested,
                OnWindowOpened
            );
            _frameScripts = _nativeBrowserHandler as IBrowserFrameScripts;
        }
        else if (OperatingSystem.IsWindows())
        {
            var windows = WindowsBrowserDownloadHandler.TryAttach(
                handle,
                OnDownload,
                OnGeneratedDownload,
                (uri, source, policy) => IsCurrent() && OpenWindow(uri, source, policy),
                (request, success) =>
                {
                    if (IsCurrent())
                        CompleteNavigation(request, success);
                },
                document =>
                {
                    if (IsCurrent())
                        OnNativeHistoryChanged(document);
                }
            );
            _nativeBrowserHandler = windows;
            _frameScripts = windows?.Frames;
            if (windows != null)
                windows.TakesNextFile = () => IsAgentWaitingForDownload;
            if (windows is { HandlesNewWindows: true })
            {
                await windows.InstallNewWindowScriptAsync();
                if (!IsCurrent())
                    return;
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            var pageLoad = LinuxWebKit.ObservePageLoad(handle, loading =>
            {
                if (!IsCurrent() || _adBlockSession?.IsPreparing == true)
                    return;
                if (loading)
                    OnNativeNavigationStarted();
                // A canceled WebKit load can finish without a managed completion. An address the app
                // requested still awaits its own completion (the adapter can start on about:blank).
                else if (_viewModel is { IsLoadingRequestedAddress: false } vm)
                    vm.EndLoading();
            });
            LinuxBrowserDownloadHandler? downloads = LinuxBrowserDownloadHandler.TryAttach(
                handle,
                (uri, name) =>
                {
                    if (IsCurrent())
                        OnNavigationResponseNotShown(uri, name);
                },
                OnGeneratedDownload,
                OnNativeNewWindowRequested,
                OnWindowOpened
            );
            IDisposable? focus = LinuxWebKitFocus.TryAttach(webView, handle, (key, modifiers) =>
            {
                if (IsCurrent())
                    TryHandleBrowserShortcut(key, modifiers);
            });
            LinuxBrowserFrames? frames = LinuxBrowserFrames.TryAttach(handle);
            _frameScripts = frames;
            _nativeBrowserHandler = new CompositeDisposable(
                pageLoad ?? Disposable.Empty,
                (IDisposable?)frames ?? Disposable.Empty,
                (IDisposable?)downloads ?? Disposable.Empty,
                focus ?? Disposable.Empty
            );
            if (downloads != null)
            {
                await downloads.InstallAsync();
                if (!IsCurrent())
                    return;
            }
            if (frames != null)
            {
                await frames.InstallAsync();
                if (!IsCurrent())
                    return;
            }
        }
        // The download handler is in place first, so a response of this navigation can become a download.
        // With ad blocking on, the session starts it once its rules are in place.
        Uri? pending = _pendingAdapterAddress;
        _pendingAdapterAddress = null;
        if (_openerNavigation == null && pending != null && BrowserMediaDownload.IsHttpUri(pending))
        {
            if (_adBlockSession?.IsPreparing == true)
                _adBlockSession.HoldNavigation(pending, replacePending: true);
            else
                webView.Navigate(pending);
        }
        else if (_openerNavigation is { } opener && !_openerNavigationIssued && _adBlockSession?.IsPreparing == true)
            _adBlockSession.HoldNavigation(opener.Uri);
        else
            NavigateFromOpener(webView);
        ScheduleLinuxSizeRefresh(_webView);
    }

    internal void OnAdapterDestroyed(object? sender, WebViewAdapterEventArgs e)
    {
        if (sender is NativeWebView webView && !ReferenceEquals(webView, _webView))
            return;
        _hasAdapter = false;
        _frameScripts = null;
        InvalidateNativeDownloads();
        if (_pendingPageDownloadRequest?.Source != null)
            ClearPageDownloadRequest();
        _nativeBrowserHandler?.Dispose();
        _nativeBrowserHandler = null;
        if (
            !_disposed
            && sender is NativeWebView nativeView
            && e.TryGetPlatformHandle()
                is IWindowsWebView2PlatformHandle
                    or IAppleWKWebViewPlatformHandle
                    or IGtkWebViewPlatformHandle
                    or ILinuxWpePlatformHandle
        )
            PrepareNativeAdapter(nativeView);
        // NativeWebView never saw the first navigation's address, so a new adapter would stay blank without it.
        _openerNavigationIssued = false;
    }

    // A native download callback checks the returned version, so callbacks of the previous adapter or
    // web view are ignored; failures and deferred offers recorded for it are dropped with it.
    private int InvalidateNativeDownloads()
    {
        _nativeDownloadHandlerVersion++;
        _nativeNewWindow = null;
        _nativeDownloadFailures.Clear();
        _latestNavigationRequest = null;
        ClearDeferredNativeDownloads();
        return _nativeDownloadHandlerVersion;
    }

    private void ScheduleLinuxSizeRefresh(NativeWebView webView)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        // The GTK adapter is created after the first layout pass. Toggling visibility on the next
        // background tick makes NativeWebView forward its already-arranged bounds to the native
        // X11 child instead of waiting for a window resize or dock reparent.
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!_disposed && ReferenceEquals(_webView, webView))
                {
                    RefreshWebViewBounds(webView);
                }
            },
            DispatcherPriority.Background
        );
    }

    internal static void RefreshWebViewBounds(NativeWebView webView)
    {
        bool wasVisible = webView.IsVisible;
        webView.IsVisible = !wasVisible;
        webView.IsVisible = wasVisible;
    }

    private async void OnOpenInDefaultBrowserClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not { HasWebAddress.Value: true } viewModel)
        {
            return;
        }

        if (!await TryLaunchInDefaultBrowser(viewModel.CurrentUri))
        {
            viewModel.ReportActionFailure();
        }
    }

    private async void OnOpenLinuxRuntimeHelpClick(object? sender, RoutedEventArgs e)
    {
        if (!await TryLaunchInDefaultBrowser(LinuxWebViewSetupGuide))
        {
            _viewModel?.ReportActionFailure();
        }
    }

    private async Task<bool> TryLaunchInDefaultBrowser(Uri uri)
    {
        try
        {
            if (_launchInDefaultBrowser != null)
            {
                return await _launchInDefaultBrowser(uri);
            }

            return TopLevel.GetTopLevel(this)?.Launcher is { } launcher && await launcher.LaunchUriAsync(uri);
        }
        catch
        {
            return false;
        }
    }

    private void OnPrintClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_webView == null)
            {
                _viewModel?.ReportActionFailure();
                return;
            }

            _webView.ShowPrintUI();
        }
        catch
        {
            _viewModel?.ReportActionFailure();
        }
    }

    IDisposable? IWebViewReparentingContent.BeginReparenting()
    {
        NativeWebView? webView = _webView;
        // A hidden tab's scope already keeps its web view, and reparenting scopes do not nest.
        if (
            _disposed
            || _hiddenScope != null
            || webView == null
            || !ReferenceEquals(WebViewHost.Content, webView)
            || !_canReparentWebView(webView)
        )
        {
            return null;
        }

        IDisposable reparentingScope = webView.BeginReparenting();
        try
        {
            // Dock can present the destination window before the source presenter completes its
            // deferred cleanup. Detach synchronously so the scope captures the current adapter.
            WebViewHost.Content = null;
        }
        catch
        {
            reparentingScope.Dispose();
            throw;
        }

        return Disposable.Create(() =>
        {
            try
            {
                if (!_disposed && ReferenceEquals(_webView, webView) && WebViewHost.Content == null)
                {
                    WebViewHost.Content = webView;
                }
            }
            finally
            {
                reparentingScope.Dispose();
            }
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _generatedDownloadAdoptionOverride = null;
        ResetPageStateForRebind();
        Loaded -= OnLoaded;
        UnsubscribeFromViewModel();
        _viewModel = null;
        BookmarkItems.ItemsSource = null;
        DisposeWebView();
    }

    private void DisposeWebView()
    {
        InvalidateNativeDownloads();
        _adBlockSession?.Dispose();
        _adBlockSession = null;
        if (_webView == null)
        {
            return;
        }

        _pendingAdapterAddress = null;
        _webView.EnvironmentRequested -= OnEnvironmentRequested;
        _webView.AdapterCreated -= LinuxWebKitCookies.PersistCookies;
        _webView.AdapterCreated -= OnAdapterCreated;
        _webView.AdapterDestroyed -= OnAdapterDestroyed;
        _nativeBrowserHandler?.Dispose();
        _nativeBrowserHandler = null;
        _generatedDownloadAdoptionOverride = null;
        _webView.NavigationStarted -= OnNavigationStarted;
        _webView.NavigationCompleted -= OnNavigationCompleted;
        _webView.NewWindowRequested -= OnNewWindowRequested;
        _webView.WebMessageReceived -= OnWebMessageReceived;
        BrowserWebViewRegistry.Unregister(_webView);
        EndHiddenScope();
        WebViewHost.Content = null;
        _webView = null;
        _hasAdapter = false;
    }

    internal static (bool IsAvailable, string? Detail, bool ShowLinuxRuntimeHelp) GetWebViewAvailability()
    {
        WebViewAdapterType[] candidates =
            OperatingSystem.IsWindows() ? [WebViewAdapterType.WebView2, WebViewAdapterType.WebView1]
            : OperatingSystem.IsMacOS() ? [WebViewAdapterType.WkWebView]
            : OperatingSystem.IsLinux() ? [WebViewAdapterType.WpeWebKit, WebViewAdapterType.WebKitGtk]
            : [];

        foreach (WebViewAdapterType candidate in candidates)
        {
            try
            {
                DetailedWebViewAdapterInfo info = WebViewAdapterInfo.GetAdapterInfo(candidate);
                if (IsAdapterAvailable(info))
                {
                    return (true, null, false);
                }
            }
            catch
            {
                // Probe every platform-supported adapter before reporting the runtime unavailable.
            }
        }

        // Inside a Flatpak the libraries come from the runtime, so installing WebKit on the host cannot help.
        bool flatpak = OperatingSystem.IsLinux() && File.Exists("/.flatpak-info");
        string? detail =
            OperatingSystem.IsWindows() ? Strings.WebViewWindowsRuntimeHint
            : flatpak ? Strings.WebViewFlatpakRuntimeHint
            : OperatingSystem.IsLinux() ? Strings.WebViewLinuxRuntimeHint
            : null;
        return (false, detail, OperatingSystem.IsLinux() && !flatpak);
    }

    internal static bool IsAdapterAvailable(DetailedWebViewAdapterInfo info)
    {
        // The Linux adapter info can report NativeDialog even though NativeWebView embeds the view;
        // installation and support are the reliable gate.
        return info.IsSupported && info.IsInstalled;
    }
}
