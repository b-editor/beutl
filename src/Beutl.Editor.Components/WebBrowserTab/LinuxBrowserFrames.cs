using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Avalonia.Platform;
using static Beutl.Editor.Components.WebBrowserTab.LinuxWebKit;

namespace Beutl.Editor.Components.WebBrowserTab;

// WebKitGTK runs scripts in the main frame only. So each other frame asks for one: a script in a world of its own, which
// no page can see into, posts a message whose reply is the next script to run, and the next message brings the result.
[SupportedOSPlatform("linux")]
internal sealed partial class LinuxBrowserFrames : IBrowserFrameScripts, IDisposable
{
    private const string Source = """
        (() => {
            if (window === window.top) return;
            const id = Math.random().toString(36).slice(2) + Math.random().toString(36).slice(2);
            const post = message => window.webkit.messageHandlers.beutlFrame.postMessage(JSON.stringify({ id, ...message }));
            let runs = 0;
            async function serve() {
                const run = ++runs;
                let message = {};
                while (true) {
                    let code;
                    try { code = await post(message); } catch { return; }
                    if (run !== runs) return;
                    message = { ran: true };
                    try { message.result = String((0, eval)(code)); } catch { /* reported as a script without a result */ }
                }
            }
            // A page kept for the history answers nothing until it comes back.
            addEventListener('pagehide', () => {
                runs++;
                post({ gone: true }).catch(() => {});
            });
            addEventListener('pageshow', event => {
                if (event.persisted) serve();
            });
            serve();
        })();
        """;

    private readonly Api _api;
    private readonly nint _webView;

    // Written on the GLib thread.
    private readonly Dictionary<string, Frame> _frames = [];
    private GCHandle _self;
    private nuint _signal;
    private nint _script;
    private bool _disposed;

    private LinuxBrowserFrames(Api api, nint webView)
    {
        _api = api;
        _webView = webView;
    }

    internal static LinuxBrowserFrames? TryAttach(IPlatformHandle? handle) =>
        TryGetWebView(handle, out nint webView, out bool wpe)
        && webView != 0
        && (wpe ? Api.Wpe : Api.Gtk).Value is { } api
            ? new LinuxBrowserFrames(api, ObjectRef(webView))
            : null;

    internal unsafe Task InstallAsync() =>
        OnGlibAsync(() =>
        {
            if (_disposed)
                return;
            nint manager = _api.GetManager(_webView);
            if (!_api.Register(manager))
                return;
            _self = GCHandle.Alloc(this);
            _signal = SignalConnect(
                manager,
                "script-message-with-reply-received::beutlFrame",
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, int>)&OnMessage,
                GCHandle.ToIntPtr(_self),
                0,
                0
            );
            _script = _api.AddScript(manager);
        });

    public IReadOnlyList<BrowserFrameScript> Frames
    {
        get
        {
            lock (_frames)
            {
                return _frames
                    .Values.OrderBy(frame => frame.Id)
                    .Select(frame => new BrowserFrameScript(frame.Id, script => RunAsync(frame, script)))
                    .ToArray();
            }
        }
    }

    private async Task<string?> RunAsync(Frame frame, string script)
    {
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await OnGlibAsync(() =>
        {
            // A frame that has not answered the script before this one, or is gone.
            if (frame.Reply == 0)
            {
                completion.TrySetResult(null);
                return;
            }

            frame.Running = completion;
            nint reply = frame.Reply;
            frame.Reply = 0;
            _api.Answer(reply, script);
        });
        return await completion.Task;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnMessage(nint manager, nint value, nint reply, nint data)
    {
        const int handled = 1;
        try
        {
            ((LinuxBrowserFrames)GCHandle.FromIntPtr(data).Target!).Receive(value, reply);
        }
        catch
        {
            // Exceptions must not escape a native callback. The frame then is not reached.
        }

        return handled;
    }

    private void Receive(nint value, nint reply)
    {
        using var message = JsonDocument.Parse(_api.ReadString(value) ?? "null");
        string id = message.RootElement.GetProperty("id").GetString()!;
        if (message.RootElement.TryGetProperty("gone", out _))
        {
            Remove(id);
            return;
        }

        Frame? frame;
        lock (_frames)
        {
            if (!_frames.TryGetValue(id, out frame))
                _frames.Add(id, frame = new Frame());
        }

        if (frame.Reply != 0)
            _api.Release(frame.Reply);
        frame.Reply = _api.Retain(reply);
        if (!message.RootElement.TryGetProperty("ran", out _))
            return;
        frame.Running?.TrySetResult(
            message.RootElement.TryGetProperty("result", out JsonElement result) ? result.GetString() : null
        );
        frame.Running = null;
    }

    private void Remove(string id)
    {
        Frame? frame;
        lock (_frames)
        {
            if (!_frames.Remove(id, out frame))
                return;
        }

        if (frame.Reply != 0)
            _api.Release(frame.Reply);
        frame.Reply = 0;
        frame.Running?.TrySetResult(null);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _ = OnGlibAsync(() =>
        {
            if (_self.IsAllocated)
            {
                nint manager = _api.GetManager(_webView);
                SignalHandlerDisconnect(manager, _signal);
                _api.Unregister(manager, _script);
                _self.Free();
            }

            string[] ids;
            lock (_frames)
                ids = [.. _frames.Keys];
            foreach (string id in ids)
                Remove(id);
            ObjectUnref(_webView);
        });
    }

    private sealed class Frame
    {
        internal int Id { get; } = BrowserFrameScript.NextId();

        // These are touched on the GLib thread only.
        internal nint Reply;
        internal TaskCompletionSource<string?>? Running;
    }

    private sealed unsafe partial class Api
    {
        internal static readonly Lazy<Api?> Gtk = new(() => Create(GtkLibraries));
        internal static readonly Lazy<Api?> Wpe = new(() => Create(WpeLibraries));
        private readonly delegate* unmanaged[Cdecl]<nint, nint> _getManager,
            _retainReply,
            _valueToString;
        private readonly delegate* unmanaged[Cdecl]<nint, byte*, byte*, int> _register;
        private readonly delegate* unmanaged[Cdecl]<nint, byte*, byte*, void> _unregister;
        private readonly delegate* unmanaged[Cdecl]<nint, int, int, byte*, nint, nint, nint> _newScript;
        private readonly delegate* unmanaged[Cdecl]<nint, nint, void> _addScript,
            _removeScript,
            _returnValue;
        private readonly delegate* unmanaged[Cdecl]<nint, void> _releaseScript,
            _releaseReply;
        private readonly delegate* unmanaged[Cdecl]<nint, nint, nint> _newString;
        private readonly nint _context;

        private Api(nint webkit)
        {
            nint Export(string name) => NativeLibrary.GetExport(webkit, name);
            _getManager = (delegate* unmanaged[Cdecl]<nint, nint>)Export("webkit_web_view_get_user_content_manager");
            // Since WebKit 2.40.
            _register = (delegate* unmanaged[Cdecl]<nint, byte*, byte*, int>)Export(
                "webkit_user_content_manager_register_script_message_handler_with_reply"
            );
            // WPE 2.0 gave the function for a world the plain name.
            _unregister = (delegate* unmanaged[Cdecl]<nint, byte*, byte*, void>)(
                NativeLibrary.TryGetExport(
                    webkit,
                    "webkit_user_content_manager_unregister_script_message_handler_in_world",
                    out nint inWorld
                )
                    ? inWorld
                    : Export("webkit_user_content_manager_unregister_script_message_handler")
            );
            _newScript = (delegate* unmanaged[Cdecl]<nint, int, int, byte*, nint, nint, nint>)Export(
                "webkit_user_script_new_for_world"
            );
            _addScript = (delegate* unmanaged[Cdecl]<nint, nint, void>)Export("webkit_user_content_manager_add_script");
            _removeScript = (delegate* unmanaged[Cdecl]<nint, nint, void>)Export(
                "webkit_user_content_manager_remove_script"
            );
            _releaseScript = (delegate* unmanaged[Cdecl]<nint, void>)Export("webkit_user_script_unref");
            _returnValue = (delegate* unmanaged[Cdecl]<nint, nint, void>)Export(
                "webkit_script_message_reply_return_value"
            );
            _retainReply = (delegate* unmanaged[Cdecl]<nint, nint>)Export("webkit_script_message_reply_ref");
            _releaseReply = (delegate* unmanaged[Cdecl]<nint, void>)Export("webkit_script_message_reply_unref");
            // From the JavaScriptCore library WebKit links.
            _valueToString = (delegate* unmanaged[Cdecl]<nint, nint>)Export("jsc_value_to_string");
            _newString = (delegate* unmanaged[Cdecl]<nint, nint, nint>)Export("jsc_value_new_string");
            _context = ((delegate* unmanaged[Cdecl]<nint>)Export("jsc_context_new"))();
        }

        private static Api? Create(string[] libraries)
        {
            try
            {
                return new Api(LoadLibrary(libraries));
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return null;
            }
        }

        internal nint GetManager(nint webView) => _getManager(webView);

        internal bool Register(nint manager)
        {
            fixed (byte* name = "beutlFrame"u8)
            fixed (byte* world = "beutl"u8)
                return _register(manager, name, world) != 0;
        }

        internal nint AddScript(nint manager)
        {
            const int allFrames = 0,
                documentStart = 0; // WebKitUserContentInjectedFrames, WebKitUserScriptInjectionTime
            nint source = Marshal.StringToCoTaskMemUTF8(Source);
            nint script;
            try
            {
                fixed (byte* world = "beutl"u8)
                    script = _newScript(source, allFrames, documentStart, world, 0, 0);
            }
            finally
            {
                Marshal.FreeCoTaskMem(source);
            }
            _addScript(manager, script);
            return script;
        }

        internal void Unregister(nint manager, nint script)
        {
            _removeScript(manager, script);
            _releaseScript(script);
            fixed (byte* name = "beutlFrame"u8)
            fixed (byte* world = "beutl"u8)
                _unregister(manager, name, world);
        }

        internal nint Retain(nint reply) => _retainReply(reply);

        internal void Release(nint reply) => _releaseReply(reply);

        // Uses up the reply.
        internal void Answer(nint reply, string text)
        {
            nint source = Marshal.StringToCoTaskMemUTF8(text);
            nint value = 0;
            try
            {
                value = _newString(_context, source);
                _returnValue(reply, value);
            }
            finally
            {
                if (value != 0)
                    ObjectUnref(value);
                Marshal.FreeCoTaskMem(source);
                _releaseReply(reply);
            }
        }

        internal string? ReadString(nint value)
        {
            nint text = _valueToString(value);
            try
            {
                return Marshal.PtrToStringUTF8(text);
            }
            finally
            {
                Free(text);
            }
        }

        [LibraryImport("libglib-2.0.so.0", EntryPoint = "g_free")]
        private static partial void Free(nint memory);
    }
}
