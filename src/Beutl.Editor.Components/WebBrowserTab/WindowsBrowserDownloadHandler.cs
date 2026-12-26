using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Avalonia.Platform;
using Avalonia.Threading;
using static Beutl.Editor.Components.WebBrowserTab.WebView2Vtable;

namespace Beutl.Editor.Components.WebBrowserTab;

// WebView2 keeps the response and its POST/redirect context. Hold its download
// event until the user chooses a destination, then save that same transfer.
internal sealed partial class WindowsBrowserDownloadHandler : IDisposable
{
    private readonly Action<Uri, string, IBrowserDownloadSource> _onDownload;
    private readonly Action<Uri?, string, IBrowserDownloadSource, Uri?> _onGeneratedDownload;
    private readonly DownloadStartingHandler _handler;
    private readonly HashSet<NativeDownload> _downloads = [];
    private (Uri Uri, string? Method)? _downloadResponse;
    private nint _webView;
    private long _token,
        _permissionToken;
    private bool _subscribed,
        _answersPermissions;

    internal WindowsBrowserFrames? Frames { get; }

    // The policy that the committed document's response header set, or null when no response was seen for it.
    // history.pushState can change the document's address but not its origin.
    internal BrowserReferrerPolicy? DocumentReferrerPolicy =>
        _committedDocument is { Policy: { } policy } document
        && GetDocument() is { } current
        && BrowserMediaDownload.IsSameOrigin(document.Address, current)
            ? policy
            : null;

    private unsafe WindowsBrowserDownloadHandler(
        IWindowsWebView2PlatformHandle handle,
        Action<Uri, string, IBrowserDownloadSource> onDownload,
        Action<Uri?, string, IBrowserDownloadSource, Uri?> onGeneratedDownload,
        Func<Uri, Uri?, BrowserReferrerPolicy, bool> onWindowOpened,
        Action<Uri, bool> onNavigationCompleted,
        Action<Uri?> onHistoryChanged
    )
    {
        _onDownload = onDownload;
        _onGeneratedDownload = onGeneratedDownload;
        _handler = new DownloadStartingHandler(this);
        // The adapter lends this reference. QueryInterface below owns _webView.
        nint coreWebView = handle.CoreWebView2;
        if (coreWebView == 0)
            throw new InvalidOperationException("WebView2 is not available.");
        try
        {
            var iid = new Guid("20D02D59-6DF2-42DC-BD06-F98A694B1302"); // ICoreWebView2_4
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(coreWebView, in iid, out _webView));
            // ICoreWebView2_4::add_DownloadStarting.
            Marshal.ThrowExceptionForHR(Subscribe<IDownloadStartingHandler>(_webView, 75, _handler, out _token));
            _subscribed = true;
            // ICoreWebView2::add_PermissionRequested.
            _answersPermissions =
                Subscribe<IPermissionRequestedHandler>(
                    _webView,
                    23,
                    new PermissionRequestedHandler(this),
                    out _permissionToken
                ) >= 0;
            Frames = new WindowsBrowserFrames(_webView);
            AttachNewWindowHandlers(onWindowOpened);
            AttachNavigationHandlers(onNavigationCompleted, onHistoryChanged);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static WindowsBrowserDownloadHandler? TryAttach(
        IPlatformHandle? handle,
        Action<Uri, string, IBrowserDownloadSource> onDownload,
        Action<Uri?, string, IBrowserDownloadSource, Uri?> onGeneratedDownload,
        Func<Uri, Uri?, BrowserReferrerPolicy, bool> onWindowOpened,
        Action<Uri, bool> onNavigationCompleted,
        Action<Uri?> onHistoryChanged
    )
    {
        if (handle is not IWindowsWebView2PlatformHandle windows)
            return null;
        try
        {
            return new WindowsBrowserDownloadHandler(
                windows,
                onDownload,
                onGeneratedDownload,
                onWindowOpened,
                onNavigationCompleted,
                onHistoryChanged
            );
        }
        catch (Exception ex)
        {
            Trace.TraceError("WebView2 download handler could not be installed: {0}", ex);
            return null;
        }
    }

    private unsafe void OnDownloadStarting(nint args)
    {
        nint operation = 0;
        nint deferral = 0;
        NativeDownload? source = null;
        try
        {
            operation = GetObject(args, 3);
            string? address = GetString(operation, 9);
            string? mimeType = GetString(operation, 11)?.Split(';')[0].Trim();
            string? suggestedName = Path.GetFileName(GetString(args, 6));
            bool generated = BrowserMediaDownload.IsGeneratedFileAddress(address);
            Uri? uri = null;
            string? name =
                generated ? BrowserMediaDownload.CreateGeneratedFileName(suggestedName, mimeType)
                : Uri.TryCreate(address, UriKind.Absolute, out uri)
                    ? BrowserMediaDownload.GetResponseFileName(uri, suggestedName, mimeType)
                : null;
            if (name == null)
                return;

            deferral = GetObject(args, 10);
            Marshal.AddRef(args);
            Uri? origin = generated ? BrowserMediaDownload.GetGeneratedFileOrigin(address) : uri;
            source = new NativeDownload(this, args, operation, deferral, name, generated, origin);
            if (_downloadResponse is { } response)
                source.SetRequestMethod(response.Uri, response.Method);
            operation = deferral = 0;
            source.HideDefaultDialog();
            _downloads.Add(source);
            // DownloadStarting names no frame, so only a blob: URL tells which document created the file.
            if (generated)
                _onGeneratedDownload(origin, name, source, GetDocument());
            else
                _onDownload(uri!, name, source);
        }
        catch (Exception ex)
        {
            Trace.TraceError("WebView2 download could not be offered: {0}", ex);
            source?.Dispose();
        }
        finally
        {
            if (deferral != 0)
            {
                // Never fall through to the browser's default save path after an error.
                _ = ((delegate* unmanaged[Stdcall]<nint, int, int>)Method(args, 5))(args, 1);
                _ = ((delegate* unmanaged[Stdcall]<nint, int>)Method(deferral, 3))(deferral);
                Marshal.Release(deferral);
            }
            if (operation != 0)
                Marshal.Release(operation);
        }
    }

    // An attachment can finish a navigation without replacing the displayed document.
    internal void BeginDocument(Uri? request)
    {
        _pendingDocument = request == null ? null : new Document(request);
        // A download at the same URL must not inherit the previous navigation's method.
        if (request != null)
            _downloadResponse = null;
    }

    private void RecordDownloadResponse(nint args)
    {
        nint request = 0,
            requestHeaders = 0,
            response = 0;
        try
        {
            request = GetObject(args, 3);
            // Most responses are subresources, so the destination is checked before the URL is copied and parsed.
            requestHeaders = GetObject(request, 9);
            string? destination = GetDestination(requestHeaders);
            if (destination is not ("document" or "iframe" or "frame" or InsecureNavigation))
                return;
            if (
                !Uri.TryCreate(GetString(request, 3), UriKind.Absolute, out Uri? page)
                || !BrowserMediaDownload.IsHttpUri(page)
            )
                return;
            destination = ResolveDestination(destination, page);
            response = GetObject(args, 4);
            int status = GetValue<int>(response, 4);
            string? method = status == 200 ? GetString(request, 5) : null;
            // Frame GETs must not replace a main-frame response awaiting DownloadStarting.
            if (
                destination == "document"
                || method != null && !string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
            )
                RecordDownloadResponse(page, method);
        }
        catch (Exception ex)
        {
            Trace.TraceError("WebView2 could not read a download response's method: {0}", ex.Message);
        }
        finally
        {
            if (response != 0)
                Marshal.Release(response);
            if (requestHeaders != 0)
                Marshal.Release(requestHeaders);
            if (request != 0)
                Marshal.Release(request);
        }
    }

    private const string InsecureNavigation = "navigation";

    // Chromium sends Sec-Fetch-* only to potentially trustworthy URLs. Elsewhere, only navigations ask to upgrade insecure requests.
    private static string? GetDestination(nint requestHeaders) =>
        GetHeader(requestHeaders, "Sec-Fetch-Dest")
        ?? (GetHeader(requestHeaders, "Upgrade-Insecure-Requests") == "1" ? InsecureNavigation : null);

    // NavigationStarting reports each main-frame request, redirects included, so only its address marks the document.
    private string ResolveDestination(string destination, Uri page) =>
        destination != InsecureNavigation ? destination
        : _activeNavigation?.Uri == page ? "document"
        : "frame";

    private void RecordDownloadResponse(Uri uri, string? method)
    {
        _downloadResponse = (uri, method);
        // WebView2 can deliver the response after DownloadStarting; history reads the method after saving.
        foreach (NativeDownload download in _downloads)
            download.SetRequestMethod(uri, method);
    }

    // WebView2 reports a navigation only once its page has loaded, while scripts run from its commit. Its Source
    // (ICoreWebView2::get_Source) changes at the commit, so it names the document on display.
    private Uri? GetDocument()
    {
        try
        {
            return Uri.TryCreate(GetString(_webView, 4), UriKind.Absolute, out Uri? document) ? document : null;
        }
        catch (Exception ex)
        {
            Trace.TraceError("WebView2 could not report its document: {0}", ex);
            return null;
        }
    }

    public void Dispose()
    {
        if (_webView == 0)
            return;
        Frames?.Dispose();
        DetachNavigationHandlers();
        DetachNewWindowHandlers();
        if (_subscribed)
        {
            Unsubscribe(_webView, 76, _token);
            _subscribed = false;
        }
        if (_answersPermissions)
        {
            Unsubscribe(_webView, 24, _permissionToken);
            _answersPermissions = false;
        }
        foreach (NativeDownload download in _downloads.ToArray())
            download.Dispose();
        Marshal.Release(_webView);
        _webView = 0;
    }

    [GeneratedComClass]
    private sealed partial class DownloadStartingHandler(WindowsBrowserDownloadHandler owner) : IDownloadStartingHandler
    {
        public void Invoke(nint sender, nint args) => owner.OnDownloadStarting(args);
    }

    // Whether an agent takes the next file the page starts.
    internal Func<bool>? TakesNextFile { get; set; }

    // WebView2 holds back the second file a page starts without the user's input until they answer a question of its
    // own, and an agent's click is no such input. Only the file the agent asked for may come, and the answer is not
    // kept: WebView2 saves some files itself, such as HTML, which a page could otherwise start without limit.
    private unsafe void AnswerPermission(nint args)
    {
        const int MultipleAutomaticDownloads = 7; // COREWEBVIEW2_PERMISSION_KIND_MULTIPLE_AUTOMATIC_DOWNLOADS
        const int Allow = 1; // COREWEBVIEW2_PERMISSION_STATE_ALLOW
        if (TakesNextFile?.Invoke() != true || GetValue<int>(args, 4) != MultipleAutomaticDownloads)
            return;

        var iid = new Guid("E61670BC-3DCE-4177-86D2-C629AE3CB6AC"); // ICoreWebView2PermissionRequestedEventArgs3
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(args, in iid, out nint request));
        try
        {
            // put_SavesInProfile, then ICoreWebView2PermissionRequestedEventArgs::put_State
            Marshal.ThrowExceptionForHR(
                ((delegate* unmanaged[Stdcall]<nint, int, int>)Method(request, 12))(request, 0)
            );
            Marshal.ThrowExceptionForHR(
                ((delegate* unmanaged[Stdcall]<nint, int, int>)Method(request, 7))(request, Allow)
            );
        }
        finally
        {
            Marshal.Release(request);
        }
    }

    [GeneratedComClass]
    private sealed partial class PermissionRequestedHandler(WindowsBrowserDownloadHandler owner)
        : IPermissionRequestedHandler
    {
        public void Invoke(nint sender, nint args) => owner.AnswerPermission(args);
    }

    private sealed class NativeDownload(
        WindowsBrowserDownloadHandler owner,
        nint args,
        nint operation,
        nint deferral,
        string fileName,
        bool generated,
        Uri? origin
    ) : IBrowserDownloadSource
    {
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private nint _args = args;
        private nint _operation = operation;
        private nint _deferral = deferral;
        private DispatcherTimer? _progressTimer;
        private IProgress<(long Received, long? Total)>? _progress;
        private bool _hasRequestMethod;
        private bool _saving;
        private bool _disposed;

        public bool IsGenerated => generated;

        public string? RequestMethod { get; private set; }

        internal void SetRequestMethod(Uri uri, string? method)
        {
            if (_hasRequestMethod || generated || origin != uri)
                return;
            RequestMethod = method;
            _hasRequestMethod = true;
        }

        internal unsafe void HideDefaultDialog() =>
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, int, int>)Method(_args, 9))(_args, 1));

        public async Task<string> SaveAsync(
            string directory,
            IProgress<(long Received, long? Total)>? progress,
            CancellationToken cancellationToken
        )
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Disposing releases WebView2's file handle, so a canceled or failed transfer can be removed.
            return await BrowserMediaDownload.SaveStagedAsync(
                ref _saving,
                directory,
                async temporaryPath =>
                {
                    _progress = progress;
                    SetResultFilePath(temporaryPath);

                    _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
                    _progressTimer.Tick += OnProgressTick;
                    _progressTimer.Start();
                    CompleteDeferral();
                    await _finished.Task.WaitAsync(cancellationToken);
                    _progressTimer.Stop();
                    return await BrowserMediaDownload.PublishNativeFileAsync(
                        temporaryPath,
                        directory,
                        fileName,
                        generated,
                        null,
                        cancellationToken,
                        origin
                    );
                },
                DisposeOnUIThread,
                Dispose,
                cancellationToken
            );
        }

        private void DisposeOnUIThread()
        {
            if (Dispatcher.UIThread.CheckAccess())
                Dispose();
            else
                Dispatcher.UIThread.Post(Dispose);
        }

        private unsafe void SetResultFilePath(string path)
        {
            fixed (char* value = path)
            {
                // ICoreWebView2DownloadStartingEventArgs::put_ResultFilePath
                Marshal.ThrowExceptionForHR(
                    ((delegate* unmanaged[Stdcall]<nint, char*, int>)Method(_args, 7))(_args, value)
                );
            }
        }

        private void OnProgressTick(object? sender, EventArgs e)
        {
            if (_disposed || _operation == 0)
                return;
            try
            {
                long received = GetValue<long>(_operation, 13);
                long total = GetValue<long>(_operation, 12);
                _progress?.Report((Math.Max(0, received), total >= 0 ? total : null));
                int state = GetValue<int>(_operation, 16);
                if (state == 2)
                    _finished.TrySetResult(); // COREWEBVIEW2_DOWNLOAD_STATE_COMPLETED
                else if (state == 1)
                    _finished.TrySetException(new IOException(Strings.WebDownloadIncomplete));
            }
            catch (Exception ex)
            {
                _finished.TrySetException(ex);
            }
        }

        private unsafe void CompleteDeferral()
        {
            nint deferral = _deferral;
            _deferral = 0;
            try
            {
                Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, int>)Method(deferral, 3))(deferral));
            }
            finally
            {
                Marshal.Release(deferral);
                Marshal.Release(_args);
                _args = 0;
            }
        }

        public unsafe void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _progressTimer?.Stop();
            bool completed = _finished.Task.IsCompletedSuccessfully;
            _finished.TrySetCanceled();
            try
            {
                if (_deferral != 0)
                {
                    try
                    {
                        _ = ((delegate* unmanaged[Stdcall]<nint, int, int>)Method(_args, 5))(_args, 1);
                    }
                    finally
                    {
                        CompleteDeferral();
                    }
                }
                else if (_operation != 0 && !completed)
                {
                    _ = ((delegate* unmanaged[Stdcall]<nint, int>)Method(_operation, 18))(_operation);
                }
            }
            catch (Exception ex)
            {
                Trace.TraceError("WebView2 download could not be canceled: {0}", ex);
            }
            finally
            {
                if (_operation != 0)
                    Marshal.Release(_operation);
                _operation = 0;
                owner._downloads.Remove(this);
            }
        }
    }
}

[GeneratedComInterface(Options = ComInterfaceOptions.ManagedObjectWrapper)]
[Guid("15E1C6A3-C72A-4DF3-91D7-D097FBEC6BFD")]
internal partial interface IPermissionRequestedHandler
{
    void Invoke(nint sender, nint args);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ManagedObjectWrapper)]
[Guid("EFEDC989-C396-41CA-83F7-07F845A55724")]
internal partial interface IDownloadStartingHandler
{
    void Invoke(nint sender, nint args);
}
