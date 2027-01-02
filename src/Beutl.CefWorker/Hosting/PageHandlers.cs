using Beutl.CefWorker.Interop;

namespace Beutl.CefWorker.Hosting;

/// <summary>What CEF tells the worker about one page.</summary>
internal interface IPageEvents
{
    cef_rect_t ViewRect { get; }

    float DeviceScaleFactor { get; }

    PageFiles Files { get; }

    /// <summary>The picture that the host handed this render as what is behind the clips, while the render lasts; null otherwise.</summary>
    PageBackdrop? ActiveBackdrop { get; }

    unsafe void OnPaint(void* buffer, int width, int height);

    /// <summary>A frame as a texture of the GPU, which is valid only until this returns.</summary>
    unsafe void OnAcceleratedPaint(void* info);

    void OnAfterCreated();

    void OnBeforeClose();

    void OnLoadingStateChange(bool isLoading);

    void OnLoadError(bool isMainFrame, int errorCode, string? errorText, string? failedUrl);

    void OnConsoleMessage(int level, string? message, string? source, int line);

    void OnRenderProcessTerminated(int status, int errorCode, string? errorText);

    void OnDevToolsMessage(ReadOnlySpan<byte> message);

    void OnBlockedRequest(string? url);
}

/// <summary>The <c>cef_client_t</c> of one page, which hands CEF the handlers below.</summary>
internal sealed unsafe class PageClient : CefHandler<cef_client_t>
{
    private readonly RenderHandler _render;
    private readonly LifeSpanHandler _lifeSpan;
    private readonly LoadHandler _load;
    private readonly DisplayHandler _display;
    private readonly RequestHandler _request;
    private readonly PermissionHandler _permission = new();
    private readonly JsDialogHandler _jsDialog = new();
    private readonly DownloadHandler _download = new();
    private readonly ContextMenuHandler _contextMenu = new();

    public PageClient(IPageEvents events)
    {
        _render = new RenderHandler(events);
        _lifeSpan = new LifeSpanHandler(events);
        _load = new LoadHandler(events);
        _display = new DisplayHandler(events);
        _request = new RequestHandler(events);
    }

    protected override void Fill(cef_client_t* native)
    {
        native->get_render_handler = &GetRenderHandler;
        native->get_life_span_handler = &GetLifeSpanHandler;
        native->get_load_handler = &GetLoadHandler;
        native->get_display_handler = &GetDisplayHandler;
        native->get_request_handler = &GetRequestHandler;
        native->get_permission_handler = &GetPermissionHandler;
        native->get_jsdialog_handler = &GetJsDialogHandler;
        native->get_download_handler = &GetDownloadHandler;
        native->get_context_menu_handler = &GetContextMenuHandler;
    }

    /// <summary>Gives up the references this client and its handlers started with, once the browser is closed.</summary>
    public void ReleaseAll()
    {
        _render.Release();
        _lifeSpan.Release();
        _load.Release();
        _display.Release();
        _request.Release();
        _permission.Release();
        _jsDialog.Release();
        _download.Release();
        _contextMenu.Release();
        Release();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_render_handler_t* GetRenderHandler(cef_client_t* self)
    {
        try { return Of<PageClient>(self)._render.Share(); }
        catch (Exception ex) { WorkerLog.Error("CEF PageClient.GetRenderHandler failed.", ex); return null; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_life_span_handler_t* GetLifeSpanHandler(cef_client_t* self)
    {
        try { return Of<PageClient>(self)._lifeSpan.Share(); }
        catch (Exception ex) { WorkerLog.Error("CEF PageClient.GetLifeSpanHandler failed.", ex); return null; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_load_handler_t* GetLoadHandler(cef_client_t* self)
    {
        try { return Of<PageClient>(self)._load.Share(); }
        catch (Exception ex) { WorkerLog.Error("CEF PageClient.GetLoadHandler failed.", ex); return null; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_display_handler_t* GetDisplayHandler(cef_client_t* self)
    {
        try { return Of<PageClient>(self)._display.Share(); }
        catch (Exception ex) { WorkerLog.Error("CEF PageClient.GetDisplayHandler failed.", ex); return null; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_request_handler_t* GetRequestHandler(cef_client_t* self)
    {
        try { return Of<PageClient>(self)._request.Share(); }
        catch (Exception ex) { WorkerLog.Error("CEF PageClient.GetRequestHandler failed.", ex); return null; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_permission_handler_t* GetPermissionHandler(cef_client_t* self)
    {
        try { return Of<PageClient>(self)._permission.Share(); }
        catch (Exception ex) { WorkerLog.Error("CEF PageClient.GetPermissionHandler failed.", ex); return null; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_jsdialog_handler_t* GetJsDialogHandler(cef_client_t* self)
    {
        try { return Of<PageClient>(self)._jsDialog.Share(); }
        catch (Exception ex) { WorkerLog.Error("CEF PageClient.GetJsDialogHandler failed.", ex); return null; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_download_handler_t* GetDownloadHandler(cef_client_t* self)
    {
        try { return Of<PageClient>(self)._download.Share(); }
        catch (Exception ex) { WorkerLog.Error("CEF PageClient.GetDownloadHandler failed.", ex); return null; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_context_menu_handler_t* GetContextMenuHandler(cef_client_t* self)
    {
        try { return Of<PageClient>(self)._contextMenu.Share(); }
        catch (Exception ex) { WorkerLog.Error("CEF PageClient.GetContextMenuHandler failed.", ex); return null; }
    }
}

internal sealed unsafe class RenderHandler : CefHandler<cef_render_handler_t>
{
    private const int PaintElementView = 0;

    private readonly IPageEvents _events;

    public RenderHandler(IPageEvents events)
    {
        _events = events;
    }

    protected override void Fill(cef_render_handler_t* native)
    {
        native->get_root_screen_rect = &GetRootScreenRect;
        native->get_view_rect = &GetViewRect;
        native->get_screen_point = &GetScreenPoint;
        native->get_screen_info = &GetScreenInfo;
        native->on_paint = &OnPaint;
        native->on_accelerated_paint = &OnAcceleratedPaint;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetRootScreenRect(cef_render_handler_t* self, cef_browser_t* browser, cef_rect_t* rect)
    {
        try
        {
            *rect = Of<RenderHandler>(self)._events.ViewRect;
            return 1;
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF RenderHandler.GetRootScreenRect failed.", ex);
            return 0;
        }
        finally
        {
            CefObjects.Release(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void GetViewRect(cef_render_handler_t* self, cef_browser_t* browser, cef_rect_t* rect)
    {
        try
        {
            *rect = Of<RenderHandler>(self)._events.ViewRect;
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF RenderHandler.GetViewRect failed.", ex);
        }
        finally
        {
            CefObjects.Release(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetScreenPoint(cef_render_handler_t* self, cef_browser_t* browser, int viewX, int viewY, int* screenX, int* screenY)
    {
        try
        {
            *screenX = viewX;
            *screenY = viewY;
            return 1;
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF RenderHandler.GetScreenPoint failed.", ex);
            return 0;
        }
        finally
        {
            CefObjects.Release(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetScreenInfo(cef_render_handler_t* self, cef_browser_t* browser, cef_screen_info_t* info)
    {
        try
        {
            IPageEvents events = Of<RenderHandler>(self)._events;
            cef_rect_t rect = events.ViewRect;
            info->device_scale_factor = events.DeviceScaleFactor;
            info->depth = 24;
            info->depth_per_component = 8;
            info->is_monochrome = 0;
            info->rect = rect;
            info->available_rect = rect;
            return 1;
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF RenderHandler.GetScreenInfo failed.", ex);
            return 0;
        }
        finally
        {
            CefObjects.Release(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnPaint(
        cef_render_handler_t* self, cef_browser_t* browser, int type, nuint dirtyRectsCount, cef_rect_t* dirtyRects,
        void* buffer, int width, int height)
    {
        try
        {
            if (type == PaintElementView)
            {
                Of<RenderHandler>(self)._events.OnPaint(buffer, width, height);
            }
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF RenderHandler.OnPaint failed.", ex);
        }
        finally
        {
            CefObjects.Release(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnAcceleratedPaint(
        cef_render_handler_t* self, cef_browser_t* browser, int type, nuint dirtyRectsCount, cef_rect_t* dirtyRects, void* info)
    {
        try
        {
            if (type == PaintElementView)
            {
                Of<RenderHandler>(self)._events.OnAcceleratedPaint(info);
            }
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF RenderHandler.OnAcceleratedPaint failed.", ex);
        }
        finally
        {
            CefObjects.Release(browser);
        }
    }
}

internal sealed unsafe class LifeSpanHandler : CefHandler<cef_life_span_handler_t>
{
    private readonly IPageEvents _events;

    public LifeSpanHandler(IPageEvents events)
    {
        _events = events;
    }

    protected override void Fill(cef_life_span_handler_t* native)
    {
        native->on_before_popup = &OnBeforePopup;
        native->on_after_created = &OnAfterCreated;
        native->do_close = &DoClose;
        native->on_before_close = &OnBeforeClose;
    }

    // A page opens nothing of its own: no popup, no window.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnBeforePopup(
        cef_life_span_handler_t* self, cef_browser_t* browser, cef_frame_t* frame, int popupId, cef_string_t* targetUrl,
        cef_string_t* targetFrameName, int targetDisposition, int userGesture, void* popupFeatures, void* windowInfo,
        cef_client_t** client, cef_browser_settings_t* settings, void** extraInfo, int* noJavascriptAccess)
    {
        try
        {
            Of<LifeSpanHandler>(self)._events.OnBlockedRequest(CefObjects.ToManaged(targetUrl));
            return 1;
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF LifeSpanHandler.OnBeforePopup failed.", ex);
            return 1;
        }
        finally
        {
            CefObjects.Release(frame);
            CefObjects.Release(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnAfterCreated(cef_life_span_handler_t* self, cef_browser_t* browser)
    {
        try
        {
            Of<LifeSpanHandler>(self)._events.OnAfterCreated();
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF LifeSpanHandler.OnAfterCreated failed.", ex);
        }
        finally
        {
            CefObjects.Release(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DoClose(cef_life_span_handler_t* self, cef_browser_t* browser)
    {
        CefObjects.Release(browser);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnBeforeClose(cef_life_span_handler_t* self, cef_browser_t* browser)
    {
        try
        {
            Of<LifeSpanHandler>(self)._events.OnBeforeClose();
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF LifeSpanHandler.OnBeforeClose failed.", ex);
        }
        finally
        {
            CefObjects.Release(browser);
        }
    }

}

internal sealed unsafe class LoadHandler : CefHandler<cef_load_handler_t>
{
    private readonly IPageEvents _events;

    public LoadHandler(IPageEvents events)
    {
        _events = events;
    }

    protected override void Fill(cef_load_handler_t* native)
    {
        native->on_loading_state_change = &OnLoadingStateChange;
        native->on_load_error = &OnLoadError;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnLoadingStateChange(cef_load_handler_t* self, cef_browser_t* browser, int isLoading, int canGoBack, int canGoForward)
    {
        try
        {
            Of<LoadHandler>(self)._events.OnLoadingStateChange(isLoading != 0);
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF LoadHandler.OnLoadingStateChange failed.", ex);
        }
        finally
        {
            CefObjects.Release(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnLoadError(
        cef_load_handler_t* self, cef_browser_t* browser, cef_frame_t* frame, int errorCode, cef_string_t* errorText, cef_string_t* failedUrl)
    {
        try
        {
            Of<LoadHandler>(self)._events.OnLoadError(
                frame->is_main(frame) != 0, errorCode, CefObjects.ToManaged(errorText), CefObjects.ToManaged(failedUrl));
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF LoadHandler.OnLoadError failed.", ex);
        }
        finally
        {
            CefObjects.Release(frame);
            CefObjects.Release(browser);
        }
    }

}

internal sealed unsafe class DisplayHandler : CefHandler<cef_display_handler_t>
{
    private readonly IPageEvents _events;

    public DisplayHandler(IPageEvents events)
    {
        _events = events;
    }

    protected override void Fill(cef_display_handler_t* native)
    {
        native->on_console_message = &OnConsoleMessage;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnConsoleMessage(
        cef_display_handler_t* self, cef_browser_t* browser, int level, cef_string_t* message, cef_string_t* source, int line)
    {
        try
        {
            Of<DisplayHandler>(self)._events.OnConsoleMessage(level, CefObjects.ToManaged(message), CefObjects.ToManaged(source), line);
            return 1;
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF DisplayHandler.OnConsoleMessage failed.", ex);
            return 1;
        }
        finally
        {
            CefObjects.Release(browser);
        }
    }

}

/// <summary>Keeps a page on its own origin: no navigation elsewhere, and every request filtered.</summary>
internal sealed unsafe class RequestHandler : CefHandler<cef_request_handler_t>
{
    private readonly IPageEvents _events;
    private readonly PageResourceRequestHandler _resources;

    public RequestHandler(IPageEvents events)
    {
        _events = events;
        _resources = new PageResourceRequestHandler(events);
    }

    protected override void Fill(cef_request_handler_t* native)
    {
        native->on_before_browse = &OnBeforeBrowse;
        native->on_open_urlfrom_tab = &OnOpenUrlFromTab;
        native->get_resource_request_handler = &GetResourceRequestHandler;
        native->on_render_process_terminated = &OnRenderProcessTerminated;
        native->on_render_process_unresponsive = &OnRenderProcessUnresponsive;
    }

    public new void Release()
    {
        _resources.Release();
        base.Release();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnBeforeBrowse(
        cef_request_handler_t* self, cef_browser_t* browser, cef_frame_t* frame, cef_request_t* request, int userGesture, int isRedirect)
    {
        try
        {
            RequestHandler handler = Of<RequestHandler>(self);
            string? url = CefObjects.Consume(request->get_url(request));
            if (RequestPolicy.AllowsNavigation(url, handler._events.Files))
            {
                return 0;
            }

            handler._events.OnBlockedRequest(url);
            return 1;
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF RequestHandler.OnBeforeBrowse failed.", ex);
            return 1;
        }
        finally
        {
            CefObjects.Release(request);
            CefObjects.Release(frame);
            CefObjects.Release(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnOpenUrlFromTab(
        cef_request_handler_t* self, cef_browser_t* browser, cef_frame_t* frame, cef_string_t* targetUrl, int targetDisposition, int userGesture)
    {
        try
        {
            Of<RequestHandler>(self)._events.OnBlockedRequest(CefObjects.ToManaged(targetUrl));
            return 1;
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF RequestHandler.OnOpenUrlFromTab failed.", ex);
            return 1;
        }
        finally
        {
            CefObjects.Release(frame);
            CefObjects.Release(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_resource_request_handler_t* GetResourceRequestHandler(
        cef_request_handler_t* self, cef_browser_t* browser, cef_frame_t* frame, cef_request_t* request, int isNavigation,
        int isDownload, cef_string_t* requestInitiator, int* disableDefaultHandling)
    {
        try
        {
            return Of<RequestHandler>(self)._resources.Share();
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF RequestHandler.GetResourceRequestHandler failed.", ex);
            return null;
        }
        finally
        {
            CefObjects.Release(request);
            CefObjects.Release(frame);
            CefObjects.Release(browser);
        }
    }

    // A page that stops answering is ended, and the page reports that its process was terminated.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnRenderProcessUnresponsive(
        cef_request_handler_t* self, cef_browser_t* browser, cef_unresponsive_process_callback_t* callback)
    {
        try
        {
            callback->terminate(callback);
            return 1;
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF RequestHandler.OnRenderProcessUnresponsive failed.", ex);
            return 1;
        }
        finally
        {
            CefObjects.Release(callback);
            CefObjects.Release(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnRenderProcessTerminated(
        cef_request_handler_t* self, cef_browser_t* browser, int status, int errorCode, cef_string_t* errorString)
    {
        try
        {
            Of<RequestHandler>(self)._events.OnRenderProcessTerminated(status, errorCode, CefObjects.ToManaged(errorString));
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF RequestHandler.OnRenderProcessTerminated failed.", ex);
        }
        finally
        {
            CefObjects.Release(browser);
        }
    }
}

internal sealed unsafe class PageResourceRequestHandler : CefHandler<cef_resource_request_handler_t>
{
    private const int ReturnCancel = 0;
    private const int ReturnContinue = 1;

    private readonly IPageEvents _events;

    public PageResourceRequestHandler(IPageEvents events)
    {
        _events = events;
    }

    protected override void Fill(cef_resource_request_handler_t* native)
    {
        native->on_before_resource_load = &OnBeforeResourceLoad;
        native->get_resource_handler = &GetResourceHandler;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnBeforeResourceLoad(
        cef_resource_request_handler_t* self, cef_browser_t* browser, cef_frame_t* frame, cef_request_t* request, cef_callback_t* callback)
    {
        try
        {
            IPageEvents events = Of<PageResourceRequestHandler>(self)._events;
            string? url = CefObjects.Consume(request->get_url(request));
            if (RequestPolicy.AllowsRequest(url, events.Files))
            {
                return ReturnContinue;
            }

            events.OnBlockedRequest(url);
            return ReturnCancel;
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF PageResourceRequestHandler.OnBeforeResourceLoad failed.", ex);
            return ReturnCancel;
        }
        finally
        {
            CefObjects.Release(callback);
            CefObjects.Release(request);
            CefObjects.Release(frame);
            CefObjects.Release(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_resource_handler_t* GetResourceHandler(
        cef_resource_request_handler_t* self, cef_browser_t* browser, cef_frame_t* frame, cef_request_t* request)
    {
        try
        {
            IPageEvents events = Of<PageResourceRequestHandler>(self)._events;
            string? url = CefObjects.Consume(request->get_url(request));
            if (!events.Files.IsPageUrl(url))
            {
                return null;
            }

            // What the host put behind the clips for this render is served from where it lies. When no render has one, the name is a 404.
            FileResourceHandler handler;
            if (events.Files.IsBackdropUrl(url))
            {
                handler = events.ActiveBackdrop is { } backdrop ? new FileResourceHandler(backdrop) : new FileResourceHandler((string?)null);
            }
            else
            {
                handler = events.Files.Open(url!);
            }

            // The handler lives as long as CEF keeps its reference; the one it started with is handed over.
            cef_resource_handler_t* native = handler.Native;
            return native;
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF PageResourceRequestHandler.GetResourceHandler failed.", ex);
            return null;
        }
        finally
        {
            CefObjects.Release(request);
            CefObjects.Release(frame);
            CefObjects.Release(browser);
        }
    }
}

/// <summary>What a page may ask for: its own files, and data that it carries itself.</summary>
internal static class RequestPolicy
{
    public static bool AllowsRequest(string? url, PageFiles files)
    {
        if (string.IsNullOrEmpty(url))
        {
            return false;
        }

        if (files.IsPageUrl(url))
        {
            // The URL is checked when the file is served; a path outside the folder is answered with 404.
            return true;
        }

        return url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("blob:" + files.Origin, StringComparison.OrdinalIgnoreCase)
            || string.Equals(url, "about:blank", StringComparison.OrdinalIgnoreCase);
    }

    public static bool AllowsNavigation(string? url, PageFiles files)
        => string.Equals(url, "about:blank", StringComparison.OrdinalIgnoreCase) || files.IsPageUrl(url);
}

internal sealed unsafe class PermissionHandler : CefHandler<cef_permission_handler_t>
{
    private const int ResultDeny = 2;

    protected override void Fill(cef_permission_handler_t* native)
    {
        native->on_request_media_access_permission = &OnRequestMediaAccessPermission;
        native->on_show_permission_prompt = &OnShowPermissionPrompt;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnRequestMediaAccessPermission(
        cef_permission_handler_t* self, cef_browser_t* browser, cef_frame_t* frame, cef_string_t* requestingUrl, uint requestedPermissions,
        cef_media_access_callback_t* callback)
    {
        try
        {
            callback->cancel(callback);
            return 1;
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF PermissionHandler.OnRequestMediaAccessPermission failed.", ex);
            return 1;
        }
        finally
        {
            CefObjects.Release(callback);
            CefObjects.Release(frame);
            CefObjects.Release(browser);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnShowPermissionPrompt(
        cef_permission_handler_t* self, cef_browser_t* browser, ulong promptId, cef_string_t* requestingOrigin, uint requestedPermissions,
        cef_permission_prompt_callback_t* callback)
    {
        try
        {
            callback->cont(callback, ResultDeny);
            return 1;
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF PermissionHandler.OnShowPermissionPrompt failed.", ex);
            return 1;
        }
        finally
        {
            CefObjects.Release(callback);
            CefObjects.Release(browser);
        }
    }
}

internal sealed unsafe class JsDialogHandler : CefHandler<cef_jsdialog_handler_t>
{
    protected override void Fill(cef_jsdialog_handler_t* native)
    {
        native->on_jsdialog = &OnJsDialog;
        native->on_before_unload_dialog = &OnBeforeUnloadDialog;
    }

    // alert(), confirm() and prompt() would wait for a person; the page goes on as if they were dismissed.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnJsDialog(
        cef_jsdialog_handler_t* self, cef_browser_t* browser, cef_string_t* originUrl, int dialogType, cef_string_t* messageText,
        cef_string_t* defaultPromptText, void* callback, int* suppressMessage)
    {
        *suppressMessage = 1;
        // The callback is a reference CEF gave to this call, and is never answered.
        CefObjects.Release(callback);
        CefObjects.Release(browser);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnBeforeUnloadDialog(
        cef_jsdialog_handler_t* self, cef_browser_t* browser, cef_string_t* messageText, int isReload, void* callback)
    {
        CefObjects.Release(callback);
        CefObjects.Release(browser);
        return 0;
    }
}

internal sealed unsafe class DownloadHandler : CefHandler<cef_download_handler_t>
{
    protected override void Fill(cef_download_handler_t* native)
    {
        native->can_download = &CanDownload;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CanDownload(cef_download_handler_t* self, cef_browser_t* browser, cef_string_t* url, cef_string_t* requestMethod)
    {
        CefObjects.Release(browser);
        return 0;
    }
}

internal sealed unsafe class ContextMenuHandler : CefHandler<cef_context_menu_handler_t>
{
    protected override void Fill(cef_context_menu_handler_t* native)
    {
        native->run_context_menu = &RunContextMenu;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RunContextMenu(
        cef_context_menu_handler_t* self, cef_browser_t* browser, cef_frame_t* frame, void* parameters, void* model, void* callback)
    {
        CefObjects.Release(callback);
        CefObjects.Release(model);
        CefObjects.Release(parameters);
        CefObjects.Release(frame);
        CefObjects.Release(browser);
        return 0;
    }
}

/// <summary>Receives the DevTools protocol messages of a page: the answers to its calls, and its events.</summary>
internal sealed unsafe class DevToolsObserver : CefHandler<cef_dev_tools_message_observer_t>
{
    private readonly IPageEvents _events;

    public DevToolsObserver(IPageEvents events)
    {
        _events = events;
    }

    protected override void Fill(cef_dev_tools_message_observer_t* native)
    {
        native->on_dev_tools_message = &OnDevToolsMessage;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnDevToolsMessage(cef_dev_tools_message_observer_t* self, cef_browser_t* browser, void* message, nuint messageSize)
    {
        try
        {
            if (message == null || messageSize > int.MaxValue)
            {
                return 0;
            }

            Of<DevToolsObserver>(self)._events.OnDevToolsMessage(new ReadOnlySpan<byte>(message, (int)messageSize));
            return 1;
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF DevToolsObserver.OnDevToolsMessage failed.", ex);
            return 0;
        }
        finally
        {
            CefObjects.Release(browser);
        }
    }
}
