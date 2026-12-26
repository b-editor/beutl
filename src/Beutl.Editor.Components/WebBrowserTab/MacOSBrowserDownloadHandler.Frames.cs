using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static Beutl.Controls.ObjCRuntime;
using static Beutl.Editor.Components.WebBrowserTab.MacOSBlock;

namespace Beutl.Editor.Components.WebBrowserTab;

// WebKit names a frame when it asks whether the frame may open an address, and runs scripts in the frame by that name,
// also after the frame has gone to another address or its page has come back from the history.
internal sealed partial class MacOSBrowserDownloadHandler : IBrowserFrameScripts
{
    // Advertisements go on opening addresses for as long as a page is shown.
    private const int MaxFrames = 200;
    private readonly List<(int Id, nint Frame)> _frames = [];

    public IReadOnlyList<BrowserFrameScript> Frames =>
        _frames
            .Select(frame => new BrowserFrameScript(frame.Id, script => RunInFrameAsync(frame.Id, script)))
            .ToArray();

    private void RecordFrame(nint frame)
    {
        _frames.Add((BrowserFrameScript.NextId(), Send(frame, Selector("retain"))));
        if (_frames.Count <= MaxFrames)
            return;
        SendVoid(_frames[0].Frame, Selector("release"));
        _frames.RemoveAt(0);
    }

    private void ReleaseFrames()
    {
        foreach ((_, nint frame) in _frames)
            SendVoid(frame, Selector("release"));
        _frames.Clear();
    }

    private unsafe Task<string?> RunInFrameAsync(int id, string script)
    {
        nint frame = _frames.Find(known => known.Id == id).Frame;
        if (_webView == 0 || frame == 0)
            return Task.FromResult<string?>(null);
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        nint block = CreateBlock(
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&OnFrameScriptCompleted,
            GCHandle.ToIntPtr(GCHandle.Alloc(completion))
        );
        nint source = NewString(script);
        try
        {
            SendVoid(
                _webView,
                Selector("evaluateJavaScript:inFrame:inContentWorld:completionHandler:"),
                source,
                frame,
                Send(GetClass("WKContentWorld"), Selector("pageWorld")),
                block
            );
        }
        finally
        {
            SendVoid(source, Selector("release"));
            BlockRelease(block);
        }

        return completion.Task;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnFrameScriptCompleted(nint block, nint result, nint error)
    {
        GCHandle state = GCHandle.FromIntPtr(GetState(block));
        var completion = (TaskCompletionSource<string?>)state.Target!;
        state.Free();
        try
        {
            completion.TrySetResult(result == 0 ? null : ToManagedString(Send(result, Selector("description"))));
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }
}
