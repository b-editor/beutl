using System.Reactive.Linq;
using Beutl.Graphics.Rendering;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

// Waits for a preview frame that was begun after the call. A render that had already looked at its token for the last
// time when the next frame was asked for still announces its own, so the first frame after subscribing can be an older
// one, which has the handles where they were before the last change.
internal static class NewPreviewFrame
{
    // request stands in for the player's own request for a frame, for a test that has to act first. It runs no UI job.
    public static async Task RenderAsync(PlayerViewModel player, Action? request = null)
    {
        // This cancels the renders that run or wait. The new one is started by a UI job, which cannot run before this
        // method gives up the UI thread.
        (request ?? player.QueuePreviewRender)();

        // An older render that still announces itself does so ahead of this on the render thread.
        RenderThread.Dispatcher.Invoke(static () => { }, TestLimits.Hang);

        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using IDisposable subscription = player.AfterRendered.Take(1).Subscribe(_ => rendered.TrySetResult());
        await rendered.Task.WaitAsync(TestLimits.Hang);
    }
}
