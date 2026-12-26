using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Beutl.Editor.Components.WebBrowserTab;

internal interface IBrowserAdBlockBackend : IDisposable
{
    Task EnableAsync();
}

internal sealed class BrowserAdBlockSession : IDisposable
{
    private readonly NativeWebView _webView;
    private readonly BrowserProfile _profile;
    private readonly Action<string> _reportError;
    private readonly Action<Uri> _navigate;
    private readonly Func<IPlatformHandle, BrowserAdBlockRules, Task<IBrowserAdBlockBackend>> _createBackend;
    private IBrowserAdBlockBackend? _backend;
    private BrowserAdBlockRules? _activeRules;
    private string[]? _activeUrls;
    private string[] _adBlockListUrls;
    private bool _refreshPending;
    private IPlatformHandle? _handle;
    private Uri? _pendingNavigation;
    private bool _enabled;
    private bool _disposed;
    private int _revision;
    internal bool IsPreparing { get; private set; }

    // navigate starts a deferred navigation; the view gives a tab's first navigation its opener's referrer. getPage
    // names the page a request belongs to, which the view knows while that navigation loads and NativeWebView does not.
    internal BrowserAdBlockSession(
        NativeWebView webView,
        BrowserProfile profile,
        Uri initialUri,
        Action<string> reportError,
        Func<IPlatformHandle, BrowserAdBlockRules, Task<IBrowserAdBlockBackend>>? createBackend = null,
        Action<Uri>? navigate = null,
        Func<Uri>? getPage = null
    )
    {
        _webView = webView;
        _profile = profile;
        _reportError = reportError;
        _navigate = navigate ?? (uri => webView.Source = uri);
        getPage ??= () => webView.Source;
        _createBackend = createBackend
            ?? ((handle, rules) => BrowserAdBlockBackend.CreateAsync(handle, rules, getPage));
        _enabled = profile.BlockAds;
        _adBlockListUrls = profile.AdBlockListUrls;
        IsPreparing = _enabled;
        if (_enabled && BrowserMediaDownload.IsHttpUri(initialUri))
            _pendingNavigation = initialUri;
        webView.AdapterCreated += OnAdapterCreated;
        webView.AdapterDestroyed += OnAdapterDestroyed;
        webView.NavigationStarted += OnNavigationStarted;
        webView.NavigationCompleted += OnNavigationCompleted;
        profile.SettingsChanged += OnSettingsChanged;
        profile.AdBlockFilters.Changed += OnFiltersChanged;
        if (webView.TryGetPlatformHandle() is { } handle)
            Attach(handle);
    }

    private void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        if (e.TryGetPlatformHandle() is { } handle)
            Attach(handle);
    }

    internal void Attach(IPlatformHandle handle)
    {
        _handle = handle;
        _ = RefreshAsync();
    }

    private void OnAdapterDestroyed(object? sender, WebViewAdapterEventArgs e)
    {
        _revision++;
        _handle = null;
        _backend?.Dispose();
        _backend = null;
        _activeRules = null;
        _activeUrls = null;
        IsPreparing = _enabled;
        if (_enabled && BrowserMediaDownload.IsHttpUri(_webView.Source))
            _pendingNavigation = _webView.Source;
    }

    private void OnSettingsChanged()
    {
        bool enabledChanged = _enabled != _profile.BlockAds;
        bool urlsChanged = !BrowserAdBlockFilterStore.SourcesMatch(_adBlockListUrls, _profile.AdBlockListUrls);
        if (!enabledChanged && !urlsChanged)
            return;
        _enabled = _profile.BlockAds;
        _adBlockListUrls = _profile.AdBlockListUrls;
        if (enabledChanged)
            _ = RefreshAsync();
        else if (_enabled)
        {
            // A page still being prepared must not open with the old lists. Requesting the new ones supersedes the
            // load its refresh waits on, so that refresh drops the old load's rules or failure and retries with the
            // new lists while the navigation stays held.
            if (IsPreparing)
                _ = _profile.AdBlockFilters.GetAsync(_adBlockListUrls);
            else
                _ = RefreshAsync();
        }
    }

    private void OnFiltersChanged() =>
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || ReferenceEquals(_activeRules, _profile.AdBlockFilters.Current))
                return;
            if (IsPreparing)
                _refreshPending = true;
            else
                _ = RefreshAsync();
        });

    internal async Task RefreshAsync()
    {
        if (_disposed)
            return;
        if (
            _enabled
            && _backend != null
            && ReferenceEquals(_activeRules, _profile.AdBlockFilters.Current)
            && BrowserAdBlockFilterStore.SourcesMatch(_activeUrls, _profile.AdBlockListUrls)
        )
            return;
        int revision = ++_revision;
        if (!_enabled)
        {
            _backend?.Dispose();
            _backend = null;
            _activeRules = null;
            _activeUrls = null;
            IsPreparing = false;
            ResumeNavigation();
            await ApplyCosmeticsAsync();
            return;
        }
        // Only defer an initial/reattached document. macOS reports subframe starts through
        // NavigationStarted, so a background iframe must never become a top-level replay
        // when filters are changed while an existing page is open.
        IsPreparing = _pendingNavigation != null || !BrowserMediaDownload.IsHttpUri(_webView.Source);
        if (_handle == null)
            return;
        IBrowserAdBlockBackend? candidate = null;
        try
        {
            while (true)
            {
                string[] urls = _profile.AdBlockListUrls;
                Task<BrowserAdBlockRules> load = _profile.AdBlockFilters.GetAsync(urls);
                try
                {
                    BrowserAdBlockRules rules = await load;
                    if (!IsCurrent(revision))
                        return;
                    candidate = await _createBackend(_handle, rules);
                    if (!IsCurrent(revision))
                        return;
                    await candidate.EnableAsync();
                    if (!IsCurrent(revision))
                        return;
                    if (_profile.AdBlockFilters.IsSuperseded(load))
                    {
                        candidate.Dispose();
                        candidate = null;
                        continue;
                    }
                    _backend?.Dispose();
                    _backend = candidate;
                    _activeRules = rules;
                    _activeUrls = urls;
                    candidate = null;
                    break;
                }
                catch (Exception) when (IsCurrent(revision) && _profile.AdBlockFilters.IsSuperseded(load))
                {
                    // A newer subscription replaced this load. Keep initial navigation
                    // deferred and join the latest request instead of applying old rules.
                    candidate?.Dispose();
                    candidate = null;
                }
            }
        }
        catch (Exception ex)
        {
            if (IsCurrent(revision))
                _reportError(string.Format(Strings.BrowserAdBlockFailed, ex.Message));
        }
        finally
        {
            candidate?.Dispose();
            if (IsCurrent(revision))
            {
                IsPreparing = false;
                ResumeNavigation();
                if (_refreshPending)
                {
                    _refreshPending = false;
                    _ = RefreshAsync();
                }
            }
        }
        if (IsCurrent(revision))
            await ApplyCosmeticsAsync();
    }

    // Disposal, a lost adapter and every newer refresh bump the revision, so a stale refresh stops applying results.
    private bool IsCurrent(int revision) => !_disposed && revision == _revision;

    // A navigation the view starts itself waits for the rules as a deferred one does.
    internal void HoldNavigation(Uri uri, bool replacePending = false)
    {
        if (!_disposed && IsPreparing && (replacePending || _pendingNavigation == null))
            _pendingNavigation = uri;
    }

    internal void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        if (!_disposed && IsPreparing && e.Request is { } uri && BrowserMediaDownload.IsHttpUri(uri))
        {
            e.Cancel = true;
            _pendingNavigation = uri;
        }
    }

    private void ResumeNavigation()
    {
        Uri? pending = _pendingNavigation;
        _pendingNavigation = null;
        if (pending != null)
            _navigate(pending);
    }

    private void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (e.IsSuccess && !IsPreparing)
            _ = ApplyCosmeticsAsync();
    }

    private async Task ApplyCosmeticsAsync()
    {
        if (
            _disposed
            || (_activeRules ?? _profile.AdBlockFilters.Current) is not { } rules
            || !BrowserMediaDownload.IsHttpUri(_webView.Source)
        )
            return;
        // WebKit installs CSS rules natively, including subframes. WebView2 uses the same
        // parsed selectors in the loaded top-level page; network filtering remains native.
        if (_handle is not IWindowsWebView2PlatformHandle)
            return;
        try
        {
            await _webView.InvokeScript(rules.GetCosmeticScript(_webView.Source, _enabled && _backend != null));
        }
        catch (Exception)
        { /* A page may navigate or close before script evaluation finishes. */
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _revision++;
        _pendingNavigation = null;
        _webView.AdapterCreated -= OnAdapterCreated;
        _webView.AdapterDestroyed -= OnAdapterDestroyed;
        _webView.NavigationStarted -= OnNavigationStarted;
        _webView.NavigationCompleted -= OnNavigationCompleted;
        _profile.SettingsChanged -= OnSettingsChanged;
        _profile.AdBlockFilters.Changed -= OnFiltersChanged;
        _backend?.Dispose();
        _backend = null;
    }
}

internal static class BrowserAdBlockBackend
{
    internal static Task<IBrowserAdBlockBackend> CreateAsync(
        IPlatformHandle handle,
        BrowserAdBlockRules rules,
        Func<Uri> getPage
    ) =>
        handle switch
        {
            IAppleWKWebViewPlatformHandle apple when OperatingSystem.IsMacOS() => MacOSAdBlockBackend.CreateAsync(
                apple,
                rules
            ),
            IWindowsWebView2PlatformHandle windows when OperatingSystem.IsWindows() =>
                Task.FromResult<IBrowserAdBlockBackend>(new WindowsAdBlockBackend(windows, rules, getPage)),
            _ when LinuxWebKit.TryGetWebView(handle, out nint webView, out bool wpe) => LinuxAdBlockBackend.CreateAsync(
                webView,
                wpe,
                rules
            ),
            _ => throw new NotSupportedException(Strings.BrowserAdBlockUnsupported),
        };
}
