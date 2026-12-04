using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

using static Beutl.Editor.Components.WebBrowserTab.WebView2Vtable;

namespace Beutl.Editor.Components.WebBrowserTab;

// WebView2 hands out a frame when it is made, and keeps it when it goes to another address. The frames inside a frame
// are reported by that frame, in a runtime that knows ICoreWebView2Frame7.
internal sealed partial class WindowsBrowserFrames : IBrowserFrameScripts, IDisposable
{
    private readonly List<Frame> _frames = [];
    private nint _webView;
    private readonly long _token;

    // webView is an ICoreWebView2_4.
    internal WindowsBrowserFrames(nint webView)
    {
        Marshal.AddRef(webView);
        _webView = webView;
        // ICoreWebView2_4::add_FrameCreated
        int hr = Subscribe<IFrameCreatedHandler>(webView, 73, new FrameCreatedHandler(this), out _token);
        if (hr >= 0) return;
        Marshal.Release(webView);
        _webView = 0;
        Trace.TraceError("WebView2 does not report its frames: 0x{0:X8}", hr);
    }

    public IReadOnlyList<BrowserFrameScript> Frames
        => _frames.Select(frame => new BrowserFrameScript(frame.Id, frame.RunScriptAsync)).ToArray();

    private void Add(nint args)
    {
        if (_webView == 0) return;
        try { _frames.Add(new Frame(this, GetObject(args, 3))); }
        catch (Exception ex) { Trace.TraceError("WebView2 could not hand out a frame: {0}", ex); }
    }

    public void Dispose()
    {
        if (_webView == 0) return;
        Unsubscribe(_webView, 74, _token);
        foreach (Frame frame in _frames.ToArray()) frame.Dispose();
        Marshal.Release(_webView);
        _webView = 0;
    }

    private sealed partial class Frame : IDisposable
    {
        private readonly WindowsBrowserFrames _owner;
        private readonly long _destroyedToken, _childToken;
        private nint _frame, _scripts, _children;

        internal int Id { get; } = BrowserFrameScript.NextId();

        // Takes over the reference to an ICoreWebView2Frame.
        internal Frame(WindowsBrowserFrames owner, nint frame)
        {
            _owner = owner;
            _frame = frame;
            try
            {
                var scripts = new Guid("7A6A5834-D185-4DBF-B63F-4A9BC43107D4"); // ICoreWebView2Frame2
                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(frame, in scripts, out _scripts));
                Marshal.ThrowExceptionForHR(Subscribe<IFrameDestroyedHandler>(frame, 8, new FrameDestroyedHandler(this), out _destroyedToken));
                var children = new Guid("3598CFA2-D85D-5A9F-9228-4DDE1F59EC64"); // ICoreWebView2Frame7
                if (Marshal.QueryInterface(frame, in children, out nint nested) < 0) return;
                if (Subscribe<IChildFrameCreatedHandler>(nested, 30, new ChildFrameCreatedHandler(owner), out _childToken) >= 0) _children = nested;
                else Marshal.Release(nested);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal unsafe Task<string?> RunScriptAsync(string script)
        {
            if (_scripts == 0) return Task.FromResult<string?>(null);
            var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            void* completed = ComInterfaceMarshaller<IExecuteScriptCompletedHandler>.ConvertToUnmanaged(new ScriptCompletedHandler(completion));
            try
            {
                fixed (char* source = script)
                {
                    // ICoreWebView2Frame2::ExecuteScript
                    Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, char*, void*, int>)Method(_scripts, 19))(
                        _scripts, source, completed));
                }
            }
            catch (Exception ex) { return Task.FromException<string?>(ex); }
            finally { ComInterfaceMarshaller<IExecuteScriptCompletedHandler>.Free(completed); }

            return completion.Task;
        }

        public void Dispose()
        {
            if (_frame == 0) return;
            _owner._frames.Remove(this);
            if (_destroyedToken != 0) Unsubscribe(_frame, 9, _destroyedToken);
            if (_children != 0)
            {
                Unsubscribe(_children, 31, _childToken);
                Marshal.Release(_children);
            }

            if (_scripts != 0) Marshal.Release(_scripts);
            Marshal.Release(_frame);
            _frame = _scripts = _children = 0;
        }
    }

    [GeneratedComClass]
    private sealed partial class FrameCreatedHandler(WindowsBrowserFrames owner) : IFrameCreatedHandler
    {
        public void Invoke(nint sender, nint args) => owner.Add(args);
    }

    [GeneratedComClass]
    private sealed partial class ChildFrameCreatedHandler(WindowsBrowserFrames owner) : IChildFrameCreatedHandler
    {
        public void Invoke(nint sender, nint args) => owner.Add(args);
    }

    [GeneratedComClass]
    private sealed partial class FrameDestroyedHandler(Frame frame) : IFrameDestroyedHandler
    {
        public void Invoke(nint sender, nint args) => frame.Dispose();
    }

    [GeneratedComClass]
    private sealed partial class ScriptCompletedHandler(TaskCompletionSource<string?> completion) : IExecuteScriptCompletedHandler
    {
        public void Invoke(int errorCode, nint resultObjectAsJson)
            => completion.TrySetResult(errorCode < 0 ? null : Marshal.PtrToStringUni(resultObjectAsJson));
    }
}

[GeneratedComInterface(Options = ComInterfaceOptions.ManagedObjectWrapper)]
[Guid("38059770-9BAA-11EB-A8B3-0242AC130003")]
internal partial interface IFrameCreatedHandler
{
    void Invoke(nint sender, nint args);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ManagedObjectWrapper)]
[Guid("569E40E7-46B7-563D-83AE-1073155664D7")]
internal partial interface IChildFrameCreatedHandler
{
    void Invoke(nint sender, nint args);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ManagedObjectWrapper)]
[Guid("59DD7B4C-9BAA-11EB-A8B3-0242AC130003")]
internal partial interface IFrameDestroyedHandler
{
    void Invoke(nint sender, nint args);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ManagedObjectWrapper)]
[Guid("49511172-CC67-4BCA-9923-137112F4C4CC")]
internal partial interface IExecuteScriptCompletedHandler
{
    void Invoke(int errorCode, nint resultObjectAsJson);
}
