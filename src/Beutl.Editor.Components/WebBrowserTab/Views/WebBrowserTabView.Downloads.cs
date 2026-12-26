using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;

namespace Beutl.Editor.Components.WebBrowserTab.Views;

internal partial class WebBrowserTabView
{
    private const int MaxDeferredNativeDownloads = 32;
    private const int MaxNativeDownloadFailures = 32;

    // The options a page opened that the user canceled in a row before its requests are ignored until it reloads.
    private const int PageDownloadDeclinesBeforeSuppression = 2;
    private CancellationTokenSource? _downloadCancellation;

    // Set while the options popup is hidden only because the tab left the window (see HideDownloadOptionsPopupForDetach).
    private bool _downloadOptionsHiddenByDetach;
    private PageDownloadRequest? _pendingPageDownloadRequest;
    private int _pageDownloadDocumentId;
    private bool _pageDownloadRequestsSuppressed;
    private int _pageDownloadDeclines;

    // Changes with each page that loads, so a decline counts only against the page that opened the options.
    private int _pageDownloadPage;

    // The next queued file goes to the notification because the user declined the one before it, even if it has to
    // wait for a page to load first.
    private bool _deferredOfferAfterDecline;
    private bool _pageDownloadNavigationPending;
    private bool _pageDownloadReferrerUncertain;
    private bool _mediaNavigationIntercepted;
    private Uri? _latestNavigationRequest;
    private readonly List<(Uri? Navigation, Uri Download)> _nativeDownloadFailures = [];
    private readonly LinkedList<DeferredDownload> _deferredNativeDownloads = new();

    // An extension's claim is settled when the file arrives, while the page that offered it is still on display. A
    // file from a frame of a page that is still loading belongs to that page, its LoadingPage: it is claimed when that
    // page finishes loading, and offered without a claim if the page fails to load or never becomes the one shown.
    // A file that ended a navigation keeps its own referrer, BlankPage when the navigation had no document.
    private sealed record DeferredDownload(
        Uri Uri,
        string? SuggestedName,
        IBrowserDownloadSource Source,
        BrowserDownloadHandling? Handling,
        Uri? LoadingPage = null,
        Uri? Referrer = null
    );

    private sealed record PageDownloadRequest(
        Uri Uri,
        string? SuggestedName,
        Uri? Referrer,
        int DocumentId,
        BrowserReferrerPolicy ReferrerPolicy,
        IBrowserDownloadSource? Source,
        BrowserDownloadHandling? Handling
    );

    internal BrowserMediaDownload MediaDownloader { get; set; } = BrowserMediaDownload.Default;

    // A page's download request opens the download options at once, as a click on a download link would. Tests of
    // the notification itself turn this off.
    internal bool OpensPageDownloadOptionsDirectly { get; set; } = true;
    internal Func<Uri, CancellationToken, Task<BrowserDownloadOptions?>>? DownloadOptionsSelector { get; set; }
    internal Func<
        NativeWebView?,
        CancellationToken,
        Task<IReadOnlyList<Cookie>>
    > DownloadCookiesProvider { get; set; } =
        static async (webView, cancellation) =>
        {
            var handle = OperatingSystem.IsLinux() ? webView?.TryGetPlatformHandle() : null;
            // Avalonia's WPE callback can throw on a cookie with an empty name.
            if (LinuxWebKit.TryGetWebView(handle, out _, out _))
                return await LinuxWebKitCookies.GetAllAsync(handle).WaitAsync(cancellation);

            return webView?.TryGetCookieManager() is { } manager
                ? await manager.GetCookiesAsync().WaitAsync(cancellation)
                : [];
        };

    // Sites tie session cookies to the browser that received them, so a download presents the same user agent.
    // The page reports it asynchronously. NativeWebView.UserAgent would wait on WebKitGTK's GLib thread, which may
    // itself be waiting for this UI thread in a navigation policy decision, and WPE's adapter returns null.
    internal Func<NativeWebView?, Task<string?>> DownloadUserAgentProvider { get; set; } =
        static async webView =>
        {
            if (webView == null)
                return null;
            try
            {
                return NormalizePageTitle(await webView.InvokeScript("navigator.userAgent"));
            }
            catch (Exception)
            {
                return null;
            }
        };

    internal sealed record BrowserDownloadOptions(string Directory, bool AddToTimeline)
    {
        // Set when the download button was dragged instead of clicked: the save starts at once, and a drop waits on
        // this task for the saved file.
        internal TaskCompletionSource<string?>? DraggedFile { get; init; }
    }

    internal void OnWindowsNativeDownloadRequested(Uri uri, string suggestedName, IBrowserDownloadSource source) =>
        OnNativeDownloadRequested(
            uri,
            suggestedName,
            source,
            trackNavigationFailure: true,
            BrowserReferrerPolicy.NoReferrer
        );

    internal void OnNativeDownloadRequested(Uri uri, string suggestedName, IBrowserDownloadSource source) =>
        OnNativeDownloadRequested(
            uri,
            suggestedName,
            source,
            trackNavigationFailure: false,
            BrowserReferrerPolicy.NoReferrer
        );

    // The Linux handler kept the previous page in place of a main-frame file WebKitGTK cannot show, and dropped
    // the response. The file is offered to the downloader as if the page had linked to it.
    internal void OnNavigationResponseNotShown(Uri uri, string? suggestedName) =>
        OnNativeDownloadRequested(
            uri,
            suggestedName,
            null,
            trackNavigationFailure: false,
            BrowserReferrerPolicy.Origin
        );

    // Only WebView2 downloads track navigation failures, and each of them comes with its source.
    private void OnNativeDownloadRequested(
        Uri uri,
        string? suggestedName,
        IBrowserDownloadSource? source,
        bool trackNavigationFailure,
        BrowserReferrerPolicy referrerPolicy
    )
    {
        if (_disposed || _viewModel == null)
        {
            source?.Dispose();
            return;
        }
        bool mainFrameDownload =
            trackNavigationFailure && _pageDownloadNavigationPending && _latestNavigationRequest == uri;
        // A response the engine already holds waits while another file's options are open or it is being saved, from
        // any engine; a WebView2 one also waits behind an offered file. One that ends a navigation settles it first.
        if (
            source != null
            && !_pageDownloadNavigationPending
            && (_downloadCancellation != null || trackNavigationFailure && _pendingPageDownloadRequest?.Source != null)
        )
        {
            DeferNativeDownload(uri, suggestedName, source);
            return;
        }
        if (trackNavigationFailure && _pageDownloadNavigationPending && !mainFrameDownload)
        {
            // An iframe's response belongs to the page that is still loading. Offer it after that page commits.
            DeferLoadingPageDownload(uri, suggestedName, source!);
            return;
        }
        if (mainFrameDownload)
        {
            // WebView2 forwards a canceled main-frame download navigation as a failure.
            // Redirects also raise NavigationStarting, so the final download URI must match
            // the active main-frame request. An iframe download cannot borrow another URI's marker.
            _nativeDownloadFailures.Add((_latestNavigationRequest, uri));
            if (_nativeDownloadFailures.Count > MaxNativeDownloadFailures)
                _nativeDownloadFailures.RemoveAt(0);
        }
        _latestNavigationRequest = null;
        bool endsNavigation = _pageDownloadNavigationPending;
        if (endsNavigation)
            SettleAbortedPageNavigation();
        else
            InvalidatePageDownloadRequests();
        _viewModel.RestoreCommittedPage();
        UpdateBlankPageState();
        // Keep history retries conservative; the current transfer retains the browser's original response. A file
        // that ended a navigation has no document of its own, so its metadata must not name the page it left.
        Uri? referrer = endsNavigation ? WebBrowserTabViewModel.BlankPage : null;
        if (source != null && _downloadCancellation != null)
            DeferNativeDownload(uri, suggestedName, source, referrer: referrer);
        else
            QueuePageDownloadRequest(uri, suggestedName, referrerPolicy, source, referrer: referrer);
        // The queued request keeps its conservative metadata; later links belong to the restored document.
        _pageDownloadReferrerUncertain = !BrowserMediaDownload.IsHttpUri(_viewModel.CurrentUri);
    }

    // A page script generated the file, and the engine holds it. No navigation took place, so the page and its loading
    // state stay as they are. The file is credited to the document on display, even while another one loads, unless
    // the engine names a creator from another site: an embedded document must not pass its file off as the page's.
    // A handler names the document when the committed page can lag behind it, as WebView2's does.
    internal void OnGeneratedDownloadRequested(
        Uri? creator,
        string suggestedName,
        IBrowserDownloadSource source,
        Uri? document = null
    )
    {
        if (_disposed || _viewModel is not { } vm)
        {
            source.Dispose();
            return;
        }
        Uri page = document ?? vm.CommittedUri;
        Uri credited = creator == null || BrowserMediaDownload.IsSameOrigin(creator, page) ? page : creator;
        if (IsPageDownloadOfferBlocked)
            DeferNativeDownload(credited, suggestedName, source, page);
        else
            QueuePageDownloadRequest(credited, suggestedName, BrowserReferrerPolicy.NoReferrer, source, page);
    }

    // One offer at a time, and none while a page loads, a download runs or the user dismissed this page's offers.
    private bool IsPageDownloadOfferBlocked =>
        _disposed
        || _viewModel == null
        || _pageDownloadRequestsSuppressed
        || _pageDownloadNavigationPending
        || _pendingPageDownloadRequest != null
        || _downloadCancellation != null;

    // The page on display offered the file unless the caller knows the document that did.
    private BrowserDownloadHandling? ClaimDownload(
        Uri uri,
        string? suggestedName,
        IBrowserDownloadSource? source,
        Uri? page
    )
    {
        if (_viewModel is not { } vm)
            return null;
        // Without a source, the browser requests the address itself with a GET.
        var offer = new BrowserDownloadOffer(uri, page ?? vm.CommittedUri, suggestedName, source?.IsGenerated == true)
        {
            RequestMethod = source == null ? "GET" : source.RequestMethod,
        };
        return vm.ClaimDownload(offer, RunPageScriptAsync);
    }

    // After the user declines a file, the next one waiting is offered in the notification, so a page that queued
    // several files cannot keep opening the options each time the user cancels them.
    private void OfferNextDeferredNativeDownload(bool afterDecline = false)
    {
        _deferredOfferAfterDecline |= afterDecline;
        if (_deferredNativeDownloads.Count == 0)
        {
            _deferredOfferAfterDecline = false;
            return;
        }
        if (IsPageDownloadOfferBlocked)
            return;
        afterDecline = _deferredOfferAfterDecline;
        _deferredOfferAfterDecline = false;
        var deferred = _deferredNativeDownloads.First!.Value;
        _deferredNativeDownloads.RemoveFirst();
        // A file whose page never finished loading holds no claim, so it is offered without one.
        OfferPageDownload(
            deferred.Uri,
            deferred.SuggestedName,
            BrowserReferrerPolicy.NoReferrer,
            deferred.Source,
            deferred.Handling,
            openOptions: !afterDecline,
            referrer: deferred.Referrer
        );
    }

    // The files that frames of the page offered while it loaded are claimed as soon as it is the page on display, even
    // while their prompts wait behind an earlier one, so their scripts read the page that produced them.
    private void SettleLoadingPageClaims(Uri page, bool committed)
    {
        for (LinkedListNode<DeferredDownload>? node = _deferredNativeDownloads.First; node != null; node = node.Next)
        {
            if (node.Value is not { LoadingPage: { } loading } deferred || loading != page)
                continue;
            BrowserDownloadHandling? handling =
                committed && loading == _viewModel?.CommittedUri
                    ? ClaimDownload(deferred.Uri, deferred.SuggestedName, deferred.Source, loading)
                    : null;
            node.Value = deferred with { Handling = handling, LoadingPage = null };
        }
    }

    // A file waits unless this page's offers were dismissed or the queue is full; one that cannot wait is dropped.
    private bool CanDefer(IBrowserDownloadSource source)
    {
        if (!_pageDownloadRequestsSuppressed && _deferredNativeDownloads.Count < MaxDeferredNativeDownloads)
            return true;
        source.Dispose();
        return false;
    }

    private void DeferNativeDownload(
        Uri uri,
        string? suggestedName,
        IBrowserDownloadSource source,
        Uri? page = null,
        Uri? referrer = null
    )
    {
        if (!CanDefer(source))
            return;
        _deferredNativeDownloads.AddLast(
            new DeferredDownload(
                uri,
                suggestedName,
                source,
                ClaimDownload(uri, suggestedName, source, page),
                Referrer: referrer
            )
        );
    }

    // The page a frame's file belongs to is the main-frame request still loading, if the engine reported one.
    private void DeferLoadingPageDownload(Uri uri, string? suggestedName, IBrowserDownloadSource source)
    {
        if (!CanDefer(source))
            return;
        _deferredNativeDownloads.AddLast(
            new DeferredDownload(uri, suggestedName, source, null, LoadingPage: _latestNavigationRequest)
        );
    }

    private void PreservePendingNativeDownload()
    {
        if (_pendingPageDownloadRequest is not { Source: { } source } pending)
            return;
        ClearPageDownloadRequest(disposeSource: false);
        if (_deferredNativeDownloads.Count >= MaxDeferredNativeDownloads)
        {
            _deferredNativeDownloads.Last!.Value.Source.Dispose();
            _deferredNativeDownloads.RemoveLast();
        }
        _deferredNativeDownloads.AddFirst(
            new DeferredDownload(
                pending.Uri,
                pending.SuggestedName,
                source,
                pending.Handling,
                Referrer: pending.Referrer
            )
        );
        // It was waiting in the notification, and returns there rather than opening the options.
        _deferredOfferAfterDecline = true;
    }

    private void ClearDeferredNativeDownloads()
    {
        foreach (var deferred in _deferredNativeDownloads)
            deferred.Source.Dispose();
        _deferredNativeDownloads.Clear();
    }

    private bool ConsumeNativeDownloadFailure(Uri? request, Uri fallback)
    {
        int index = _nativeDownloadFailures.FindIndex(item =>
            request != null ? request == item.Navigation || request == item.Download : fallback == item.Download
        );
        if (index < 0 && request == null && _latestNavigationRequest == null && _nativeDownloadFailures.Count > 0)
            index = 0;
        if (index < 0)
            return false;
        _nativeDownloadFailures.RemoveAt(index);
        return true;
    }

    // Capture explicit download links as well as media links added dynamically by the page.
    internal const string DownloadLinkScript = """
        (() => {
            if (window.__beutlDownloadsInstalled) return;
            window.__beutlDownloadsInstalled = true;
            document.addEventListener('click', event => {
                if (!event.isTrusted || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
                const link = event.target.closest?.('a[href]');
                if (!link) return;
                // A media link opening a new tab receives the native window request's referrer policy.
                const target = link.getAttribute('target') ?? document.querySelector('base[target]')?.target;
                if (!link.hasAttribute('download') && target?.toLowerCase() === '_blank') return;
                const url = new URL(link.href, document.baseURI);
                if (!['http:', 'https:'].includes(url.protocol)) return;
                if (!link.hasAttribute('download') && !/\.(mp4|webm|mov|mkv|avi|mpeg|mp3|m4a|wav|flac|ogg|opus|aac|jpg|jpeg|png|gif|webp|bmp|svg)$/i.test(url.pathname)) return;
                if (typeof window.invokeCSharpAction !== 'function') return;
                let policy = link.referrerPolicy;
                if (!policy && typeof window.__beutlReferrerPolicy === 'function') {
                    policy = window.__beutlReferrerPolicy();
                } else if (!policy) {
                    const policies = ['no-referrer','no-referrer-when-downgrade','origin','origin-when-cross-origin',
                        'same-origin','strict-origin','strict-origin-when-cross-origin','unsafe-url'];
                    for (const meta of document.querySelectorAll('meta[name],meta[http-equiv]')) {
                        if (meta.name.toLowerCase() !== 'referrer' && meta.httpEquiv.toLowerCase() !== 'referrer-policy') continue;
                        const candidate = meta.content.trim().toLowerCase();
                        if (policies.includes(candidate)) policy = candidate;
                    }
                }
                if (!policy && typeof window.__beutlDocumentReferrerPolicy === 'string') {
                    policy = window.__beutlDocumentReferrerPolicy;
                }
                const noReferrer = link.rel.toLowerCase().split(/\s+/).includes('noreferrer') || policy === 'no-referrer';
                const referrerPolicy = noReferrer ? 'no-referrer' : policy === 'same-origin' ? 'same-origin' : policy ? 'origin' : 'document';
                event.preventDefault();
                event.stopImmediatePropagation();
                window.invokeCSharpAction(JSON.stringify({kind:'beutl-download',url:url.href,name:link.getAttribute('download'),referrerPolicy}));
            }, true);
        })()
        """;

    private async Task InstallDownloadLinkHandlerAsync(NativeWebView webView)
    {
        try
        {
            await webView.InvokeScript(DownloadLinkScript);
        }
        catch
        {
            // A navigation can dispose the old document before script installation completes.
        }
    }

    internal void OnWebMessageReceived(object? sender, WebMessageReceivedEventArgs e)
    {
        if (IsPageDownloadOfferBlocked)
            return;
        if (e.Body is not { Length: > 0 and < 16384 } body)
            return;
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            if (TryReadDownloadMessage(root, out Uri? uri, out string? name))
                QueuePageDownloadRequest(uri, name, ReadReferrerPolicy(root));
        }
        catch (JsonException)
        {
            // Ignore messages from pages that use their own bridge protocol.
        }
    }

    // The message DownloadLinkScript posts for a captured link.
    private static bool TryReadDownloadMessage(JsonElement root, [NotNullWhen(true)] out Uri? uri, out string? name)
    {
        uri = null;
        name = null;
        if (
            root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("kind", out var kind)
            && kind.ValueKind == JsonValueKind.String
            && kind.GetString() == "beutl-download"
            && root.TryGetProperty("url", out var url)
            && url.ValueKind == JsonValueKind.String
            && Uri.TryCreate(url.GetString(), UriKind.Absolute, out uri)
            && BrowserMediaDownload.IsHttpUri(uri)
        )
        {
            name =
                root.TryGetProperty("name", out var fileName) && fileName.ValueKind == JsonValueKind.String
                    ? fileName.GetString()
                    : null;
            return true;
        }

        return false;
    }

    private BrowserReferrerPolicy DocumentReferrerPolicy =>
        (_nativeBrowserHandler as WindowsBrowserDownloadHandler)?.DocumentReferrerPolicy
        ?? BrowserReferrerPolicy.Origin;

    private BrowserReferrerPolicy ReadReferrerPolicy(JsonElement root)
    {
        BrowserReferrerPolicy policy = BrowserReferrerPolicy.Origin;
        if (root.TryGetProperty("referrerPolicy", out var policyNode))
        {
            policy =
                policyNode.ValueKind == JsonValueKind.String
                    ? policyNode.GetString() switch
                    {
                        "origin" => BrowserReferrerPolicy.Origin,
                        "same-origin" => BrowserReferrerPolicy.SameOrigin,
                        "document" => DocumentReferrerPolicy,
                        _ => BrowserReferrerPolicy.NoReferrer,
                    }
                    : BrowserReferrerPolicy.NoReferrer;
        }

        return policy;
    }

    private void QueuePageDownloadRequest(
        Uri uri,
        string? suggestedName,
        BrowserReferrerPolicy referrerPolicy = BrowserReferrerPolicy.Origin,
        IBrowserDownloadSource? downloadSource = null,
        Uri? page = null,
        Uri? referrer = null
    )
    {
        if (IsPageDownloadOfferBlocked)
        {
            downloadSource?.Dispose();
            return;
        }
        OfferPageDownload(
            uri,
            suggestedName,
            referrerPolicy,
            downloadSource,
            ClaimDownload(uri, suggestedName, downloadSource, page),
            referrer: referrer
        );
    }

    private void OfferPageDownload(
        Uri uri,
        string? suggestedName,
        BrowserReferrerPolicy referrerPolicy,
        IBrowserDownloadSource? downloadSource,
        BrowserDownloadHandling? handling,
        bool openOptions = true,
        Uri? referrer = null
    )
    {
        if (IsPageDownloadOfferBlocked)
        {
            downloadSource?.Dispose();
            return;
        }
        var owner = _viewModel;
        var source = _webView;
        int documentId = _pageDownloadDocumentId;
        // BlankPage deliberately prevents the downloader's direct-navigation fallback from
        // using destination cookies when the surviving document's origin is unknown.
        referrer ??= DocumentReferrer;
        var request = new PageDownloadRequest(
            uri,
            suggestedName,
            referrer,
            documentId,
            referrerPolicy,
            downloadSource,
            handling
        );
        // A generated file's address is the site credited with it, which says less than the file's name.
        string shown =
            downloadSource?.IsGenerated == true && !string.IsNullOrEmpty(suggestedName)
                ? suggestedName
                : uri.AbsoluteUri;
        // An extension that takes the file over says what confirming does; the name stays in the tooltip.
        string detail = string.IsNullOrWhiteSpace(handling?.Description) ? shown : handling.Description;
        _pendingPageDownloadRequest = request;
        Dispatcher.UIThread.Post(() =>
        {
            if (
                _disposed
                || owner == null
                || !ReferenceEquals(owner, _viewModel)
                || !ReferenceEquals(source, _webView)
                || documentId != _pageDownloadDocumentId
                || _pageDownloadRequestsSuppressed
                || _pageDownloadNavigationPending
                || !ReferenceEquals(_pendingPageDownloadRequest, request)
                || _downloadCancellation != null
            )
                return;

            // The options open in place of the page, never in place of a panel the user has open. A file an extension
            // takes over is saved without the options, so it waits in the notification for the user to confirm what
            // the extension says it will do.
            if (
                IsAgentWaitingForDownload
                || (openOptions && OpensPageDownloadOptionsDirectly && handling == null && !ToolPanel.IsVisible)
            )
            {
                _ = StartPageDownloadAsync(request);
                return;
            }

            SetDownloadRunning(false);
            DownloadStatusText.MaxLines = 1;
            DownloadStatusText.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
            DownloadStatusText.Text = Strings.BrowserPageDownloadRequest;
            DownloadProgressText.Text = detail;
            DownloadProgressText.IsVisible = true;
            ToolTip.SetTip(DownloadStatusText, uri.AbsoluteUri);
            ToolTip.SetTip(DownloadProgressText, shown);
            ToolTip.SetTip(DismissDownloadStatusButton, Strings.BrowserIgnorePageDownloads);
            Avalonia.Automation.AutomationProperties.SetName(
                DismissDownloadStatusButton,
                Strings.BrowserIgnorePageDownloads
            );
            ConfirmPageDownloadButton.IsVisible = true;
            DownloadStatusPanel.IsVisible = true;
        });
    }

    private void ClearPageDownloadRequest(bool disposeSource = true)
    {
        PageDownloadRequest? request = _pendingPageDownloadRequest;
        _pendingPageDownloadRequest = null;
        if (request != null && ConfirmPageDownloadButton.IsVisible)
        {
            DownloadStatusPanel.IsVisible = false;
            DownloadProgressText.IsVisible = false;
            DownloadProgressText.Text = string.Empty;
            ToolTip.SetTip(DownloadProgressText, null);
        }
        ConfirmPageDownloadButton.IsVisible = false;
        DownloadStatusText.MaxLines = 0;
        DownloadStatusText.TextTrimming = Avalonia.Media.TextTrimming.None;
        ToolTip.SetTip(DismissDownloadStatusButton, Strings.Close);
        Avalonia.Automation.AutomationProperties.SetName(DismissDownloadStatusButton, Strings.Close);
        if (disposeSource)
            request?.Source?.Dispose();
    }

    // While a page's requests are ignored, the notification says so until the page reloads or the user closes it.
    private void ShowPageDownloadsIgnored()
    {
        SetDownloadRunning(false);
        DownloadStatusText.Text = Strings.BrowserPageDownloadsIgnored;
        ToolTip.SetTip(DownloadStatusText, null);
        DownloadStatusPanel.IsVisible = true;
    }

    private void ResetPageDownloadRequests()
    {
        if (_pageDownloadRequestsSuppressed && DownloadStatusText.Text == Strings.BrowserPageDownloadsIgnored)
        {
            DownloadStatusPanel.IsVisible = false;
        }
        InvalidatePageDownloadRequests();
        _pageDownloadRequestsSuppressed = false;
        _pageDownloadDeclines = 0;
        _pageDownloadPage++;
        _pageDownloadNavigationPending = false;
        _pageDownloadReferrerUncertain = false;
        _mediaNavigationIntercepted = false;
    }

    private void SettleAbortedPageNavigation()
    {
        InvalidatePageDownloadRequests();
        _pageDownloadNavigationPending = false;
        _pageDownloadReferrerUncertain = true;
    }

    private void InvalidatePageDownloadRequests(bool navigationStarted = false)
    {
        _pageDownloadDocumentId++;
        if (navigationStarted)
        {
            _pageDownloadNavigationPending = true;
            _mediaNavigationIntercepted = false;
        }
        ClearPageDownloadRequest();
    }

    private async void OnConfirmPageDownloadClick(object? sender, RoutedEventArgs e)
    {
        if (
            _pageDownloadNavigationPending
            || !ConfirmPageDownloadButton.IsVisible
            || _pendingPageDownloadRequest is not { } request
        )
            return;
        await StartPageDownloadAsync(request);
    }

    private async Task StartPageDownloadAsync(PageDownloadRequest request)
    {
        ClearPageDownloadRequest(disposeSource: false);
        if (_disposed || request.DocumentId != _pageDownloadDocumentId)
        {
            request.Source?.Dispose();
            return;
        }
        await DownloadMediaAsync(
            request.Uri,
            request.SuggestedName,
            request.Referrer,
            request.ReferrerPolicy,
            request.Source,
            request.Handling,
            fromPage: true
        );
    }

    // Canceling the options a page opened several times in a row ignores the page's requests until it reloads, along
    // with the files it already queued, so a page cannot keep opening the options.
    private void CountPageDownloadDecline()
    {
        if (++_pageDownloadDeclines < PageDownloadDeclinesBeforeSuppression)
            return;
        _pageDownloadRequestsSuppressed = true;
        ShowPageDownloadsIgnored();
        for (LinkedListNode<DeferredDownload>? node = _deferredNativeDownloads.First; node != null; )
        {
            LinkedListNode<DeferredDownload>? next = node.Next;
            // A file from a frame of the next page, still loading, belongs to that page.
            if (node.Value.LoadingPage == null)
            {
                node.Value.Source.Dispose();
                _deferredNativeDownloads.Remove(node);
            }
            node = next;
        }
    }

    private void OnDownloadMediaClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is { } vm && BrowserMediaDownload.IsHttpUri(vm.CurrentUri))
        {
            _ = DownloadMediaAsync(vm.CurrentUri, null, vm.CurrentUri, fromMenu: true);
        }
    }

    private async Task<Uri?> ReadMediaPageAsync(CancellationToken cancellationToken)
    {
        // A single-page player can change videos via pushState without a navigation event.
        // A document showing a file, such as a PDF, keeps the browser's usual download flow.
        const string script =
            "['text/html','application/xhtml+xml'].includes(document.contentType) ? location.href : ''";
        string? address = null;
        try
        {
            address = NormalizePageTitle(
                await RunPageScriptAsync(script).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
            );
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The native view can disappear while the menu is open.
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Uri.TryCreate(address, UriKind.Absolute, out Uri? page) && BrowserMediaDownload.IsHttpUri(page)
            ? page
            : null;
    }

    private void OnDismissDownloadStatusClick(object? sender, RoutedEventArgs e)
    {
        bool offerNext = _pendingPageDownloadRequest?.Source != null && _deferredNativeDownloads.Count > 0;
        bool suppress = _pendingPageDownloadRequest != null && !offerNext;
        if (suppress)
            _pageDownloadRequestsSuppressed = true;
        ClearPageDownloadRequest();
        DownloadStatusPanel.IsVisible = false;
        if (suppress)
            ShowPageDownloadsIgnored();
        if (offerNext)
            OfferNextDeferredNativeDownload(afterDecline: true);
    }

    private void SetDownloadRunning(bool running)
    {
        DownloadCancelButton.IsVisible = running;
        DismissDownloadStatusButton.IsVisible = !running;
        DownloadProgressBar.IsVisible = running;
        DownloadProgressText.IsVisible = running;
        DownloadProgressBar.IsIndeterminate = running;
        DownloadProgressBar.Value = 0;
        DownloadProgressText.Text = string.Empty;
    }

    private void OnCancelDownloadClick(object? sender, RoutedEventArgs e) => _downloadCancellation?.Cancel();

    internal async Task<BrowserDownloadOptions?> ChooseDownloadOptionsAsync(
        Uri uri,
        CancellationToken cancellation,
        string? suggestedName = null
    )
    {
        if (_disposed || _viewModel is not { } vm || cancellation.IsCancellationRequested)
            return null;
        string fileName = string.IsNullOrWhiteSpace(suggestedName)
            ? Uri.UnescapeDataString(uri.AbsolutePath)
            : suggestedName;
        var content = new BrowserDownloadOptionsView(
            uri,
            vm.ProjectDownloadDirectory,
            BeutlEnvironment.GetMaterialsDirectoryPath(),
            vm.CanAddDownloadedFile(fileName),
            suggestedName
        );
        var completion = new TaskCompletionSource<BrowserDownloadOptions?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        content.DragDataFactory = directory =>
        {
            var dragged = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (
                !completion.TrySetResult(
                    new BrowserDownloadOptions(directory, AddToTimeline: false) { DraggedFile = dragged }
                )
            )
                return null;
            return new BrowserDownloadDragData(content.FileName, content.SourceUrl, dragged.Task);
        };
        // The options confirm only with a folder picked, so a custom destination is never null here; the check
        // keeps that guarantee at this boundary instead of passing a null directory into the download.
        content.Confirmed += () =>
        {
            if (content.SelectedDirectory is { } directory)
                completion.TrySetResult(new BrowserDownloadOptions(directory, content.AddToTimeline));
        };
        content.Canceled += () => completion.TrySetResult(null);
        // The folder picker belongs to the window the tab is in, not to the popup the options now live in.
        content.FolderPicker = () => BrowserDownloadOptionsView.PickFolderAsync(this);
        // The options float over the page in a popup below the address bar instead of replacing it, so the
        // download button stays directly under the choices however tall the tab is. A panel the user has open
        // (the download history) is closed first, as the options took its place before.
        CloseBrowserPanel();
        int generation = ++_downloadOptionsGeneration;
        DownloadOptionsContent.Content = content;
        _openDownloadOptions = (NameDownload(uri, suggestedName), options => completion.TrySetResult(options));
        _cancelOpenDownloadOptions = () => completion.TrySetResult(null);
        SyncPopupSizes();
        DownloadOptionsPopup.IsOpen = !_disposed;
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!_disposed && ReferenceEquals(DownloadOptionsContent.Content, content))
                    DownloadOptionsCard.Focus();
            },
            DispatcherPriority.Loaded
        );
        try
        {
            using var registration = cancellation.Register(() => completion.TrySetResult(null));
            return await completion.Task;
        }
        finally
        {
            // A request replaced by a newer one finishes here after the newer popup is already up: only the
            // request that still owns the popup may clear the shared state.
            if (generation == _downloadOptionsGeneration)
            {
                _openDownloadOptions = null;
                _cancelOpenDownloadOptions = null;
                if (ReferenceEquals(DownloadOptionsContent.Content, content))
                    CloseDownloadOptionsPopup(cancel: false);
            }
        }
    }

    // Like the command palette (OverlayMotion), the popup fades in while its card grows slightly into place.
    private void OnDownloadOptionsPopupOpened(object? sender, EventArgs e) =>
        UiMotion.Pop(DownloadOptionsCard, UiMotion.Normal, PopupStartScale);

    // The tab left the window while the options are open: hide the popup without declining the choice, so
    // it can be restored on return, as the panel that hosted the options before stayed with the tab.
    internal void HideDownloadOptionsPopupForDetach()
    {
        if (DownloadOptionsContent.Content is null)
            return;
        _downloadOptionsHiddenByDetach = true;
        DownloadOptionsPopup.IsOpen = false;
    }

    internal void RestoreDownloadOptionsPopup()
    {
        if (_disposed || DownloadOptionsContent.Content is null)
            return;
        _downloadOptionsHiddenByDetach = false;
        SyncPopupSizes();
        DownloadOptionsPopup.IsOpen = true;
    }

    // Closes the options popup and forgets its content. With cancel, a still-pending choice is declined, as
    // closing the panel that used to host the options declined it.
    private void CloseDownloadOptionsPopup(bool cancel)
    {
        Action? cancelAction = _cancelOpenDownloadOptions;
        _cancelOpenDownloadOptions = null;
        _downloadOptionsHiddenByDetach = false;
        DownloadOptionsPopup.IsOpen = false;
        DownloadOptionsContent.Content = null;
        SettleDownloadOptionsCard();
        if (cancel)
            cancelAction?.Invoke();
    }

    // The popup closed without an answer (a click outside it or explicit dismissal): decline it. A hide for
    // a tab switch keeps the choice and its content for the restore on return. The decision is deferred by
    // one dispatcher pass: detaching the tab closes the popup through its target going away, which is only
    // distinguishable from a dismissal once the detachment has settled.
    private void OnDownloadOptionsPopupClosed(object? sender, EventArgs e)
    {
        SettleDownloadOptionsCard();
        if (_downloadOptionsHiddenByDetach)
        {
            _downloadOptionsHiddenByDetach = false;
            return;
        }
        int generation = _downloadOptionsGeneration;
        Dispatcher.UIThread.Post(
            () =>
            {
                if (_disposed || generation != _downloadOptionsGeneration || DownloadOptionsPopup.IsOpen)
                    return;
                if (!this.IsAttachedToVisualTree() || !this.IsEffectivelyVisible)
                    return;
                CloseDownloadOptionsPopup(cancel: true);
            },
            DispatcherPriority.Loaded
        );
    }

    // Hiding is at once, as with the command palette: settle a show animation still running.
    private void SettleDownloadOptionsCard()
    {
        UiMotion.Cancel(DownloadOptionsCard);
        DownloadOptionsCard.Opacity = 1;
    }

    private void OnDownloadOptionsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;
        e.Handled = true;
        CloseDownloadOptionsPopup(cancel: true);
    }

    private void ShowDownloadRunning(Uri uri)
    {
        DownloadStatusPanel.IsVisible = true;
        SetDownloadRunning(true);
        ToolTip.SetTip(DownloadStatusText, uri.AbsoluteUri);
        DownloadStatusText.Text = Strings.WebDownloadMedia;
    }

    // Reports only while this download is still the current one.
    private Progress<(long Received, long? Total)> CreateDownloadProgress(CancellationTokenSource cancellation)
    {
        return new Progress<(long Received, long? Total)>(value =>
        {
            if (
                !_disposed
                && ReferenceEquals(_downloadCancellation, cancellation)
                && !cancellation.IsCancellationRequested
            )
            {
                DownloadProgressBar.IsIndeterminate = value.Total is not > 0;
                DownloadProgressBar.Value = value.Total is > 0
                    ? Math.Clamp(value.Received * 100.0 / value.Total.Value, 0, 100)
                    : 0;
                DownloadProgressText.Text = value.Total is > 0
                    ? $"{DownloadProgressBar.Value:0}%"
                    : $"{value.Received / 1024:N0} KB";
            }
        });
    }

    internal async Task DownloadMediaAsync(
        Uri uri,
        string? suggestedName,
        Uri? referrer = null,
        BrowserReferrerPolicy referrerPolicy = BrowserReferrerPolicy.Origin,
        IBrowserDownloadSource? source = null,
        BrowserDownloadHandling? handling = null,
        bool fromPage = false,
        bool fromMenu = false
    )
    {
        if (_disposed || _downloadCancellation != null || _viewModel is not { } vm)
        {
            source?.Dispose();
            return;
        }
        ClearPageDownloadRequest();
        NativeWebView? initiatingWebView = _webView;
        // Options canceled after the page that opened them was left say nothing about the page now shown.
        int page = _pageDownloadPage;
        bool saved = false;
        BrowserDownloadOptions? options = null;
        TaskCompletionSource<string?>? draggedFile = null;
        using var cancellation = new CancellationTokenSource();
        using IDisposable? activity = vm.BeginDownloadActivity();
        _downloadCancellation = cancellation;
        BrowserAgentDownload? agent = TakeAgentDownload(uri, suggestedName, cancellation);
        try
        {
            if (fromMenu && await ReadMediaPageAsync(cancellation.Token) is { } mediaPage)
            {
                ShowDownloadRunning(mediaPage);
                bool handled = await vm.TryDownloadPageAsync(mediaPage, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                DownloadStatusPanel.IsVisible = false;
                if (handled)
                    return;
                uri = mediaPage;
                referrer = mediaPage;
            }

            // A claimed file goes into the project without asking where, as long as the editor can still take it.
            string? claimedDirectory = handling != null && agent == null ? vm.ClaimedDownloadDirectory : null;
            if (claimedDirectory == null)
                handling = null;
            options =
                agent != null ? new BrowserDownloadOptions(agent.Directory, AddToTimeline: false)
                : claimedDirectory != null ? new BrowserDownloadOptions(claimedDirectory, AddToTimeline: true)
                : DownloadOptionsSelector is { } selector ? await selector(uri, cancellation.Token)
                : await ChooseDownloadOptionsAsync(uri, cancellation.Token, suggestedName);
            draggedFile = options?.DraggedFile;
            // An agent can take a file while its options are open.
            if (options != null)
                agent ??= TakeAgentDownload(uri, suggestedName, cancellation);
            bool samePage = fromPage && !_disposed && ReferenceEquals(_viewModel, vm) && page == _pageDownloadPage;
            if (options == null && samePage)
                CountPageDownloadDecline();
            if (options == null || cancellation.IsCancellationRequested)
                return;
            if (samePage)
                _pageDownloadDeclines = 0;
            ShowDownloadRunning(uri);
            Progress<(long Received, long? Total)> progress = CreateDownloadProgress(cancellation);
            if (agent != null)
                progress.ProgressChanged += (_, value) => agent.Progress = value;
            string file;
            if (source != null)
            {
                file = await source.SaveAsync(options.Directory, progress, cancellation.Token);
            }
            else
            {
                IReadOnlyList<Cookie> cookies =
                    referrer != null && !BrowserMediaDownload.IsHttpUri(referrer)
                        ? []
                        : await DownloadCookiesProvider(initiatingWebView, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                file = await MediaDownloader.DownloadAsync(
                    uri,
                    options.Directory,
                    suggestedName,
                    progress,
                    cancellation.Token,
                    referrer,
                    cookies,
                    referrerPolicy,
                    await DownloadUserAgentProvider(initiatingWebView).WaitAsync(cancellation.Token)
                );
            }
            saved = true;
            agent?.Complete(file);
            // A drop on the timeline adds the saved file where it landed; the browser does not import it as well.
            // Complete it before the view checks below, which can return after the file is already saved.
            draggedFile?.TrySetResult(file);
            if (_disposed || !ReferenceEquals(_viewModel, vm))
                return;
            DownloadStatusText.Text = string.Format(Strings.WebDownloadComplete, Path.GetFileName(file));
            ToolTip.SetTip(DownloadStatusText, file);
            CheckProfileSave(
                vm.Profile.AddDownload(
                    uri,
                    file,
                    referrer,
                    referrerPolicy,
                    source?.IsGenerated == true,
                    source?.RequestMethod
                )
            );
            if (options.AddToTimeline && (handling != null || vm.CanAddDownloadedFile(file)))
            {
                try
                {
                    bool imported =
                        handling != null && await vm.ImportClaimedDownloadAsync(handling, file, cancellation.Token);
                    if (!imported && vm.CanAddDownloadedFile(file))
                        await vm.AddDownloadedMediaAsync(file, cancellation.Token);
                }
                // The user canceling in the prompt, possibly while the extension asks something, is not a failure;
                // the saved file stays either way.
                catch (Exception ex)
                    when (ex is not OperationCanceledException || !cancellation.IsCancellationRequested)
                {
                    if (!_disposed && ReferenceEquals(_viewModel, vm))
                        DownloadStatusText.Text = string.Format(
                            Strings.WebDownloadImportFailed,
                            Path.GetFileName(file),
                            ex.Message
                        );
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (!_disposed)
                DownloadStatusText.Text = Strings.WebDownloadCanceled;
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                DownloadStatusPanel.IsVisible = true;
                DownloadStatusText.Text = string.Format(Strings.WebDownloadFailed, ex.Message);
            }

            agent?.Fail(ex.Message);
        }
        finally
        {
            draggedFile?.TrySetResult(null);
            agent?.Fail(Strings.WebDownloadCanceled);
            source?.Dispose();
            _downloadCancellation = null;
            if (!_disposed)
                SetDownloadRunning(false);
            OfferNextDeferredNativeDownload(afterDecline: !saved);
        }
    }
}
