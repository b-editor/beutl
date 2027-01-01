using Beutl.Graphics.Rendering;
using Beutl.Models;
using Reactive.Bindings;

namespace Beutl.ViewModels;

// With the resolution that is chosen by itself, playback goes to a lower one while drawing does not keep up.
public partial class PlayerViewModel
{
    // What tests put in the place of the time a frame takes and of the frames that are ready.
    internal Func<PlaybackResolutionSteps.Step, (TimeSpan Drawn, int ReadyFrames)>? PlaybackMeasured { get; set; }

    // The step the shown frame was drawn at, or null for one that is drawn as a paused preview.
    internal ReactivePropertySlim<PlaybackResolutionSteps.Step?> LoweredPlaybackStep { get; } = new();

    // Not for the frames that somebody watches in a window of their own, nor for a copy of the scene, whose own renderer is asked
    // where its objects are.
    internal bool CanLowerPlaybackResolution => !_hasPresentation && _sceneCopy is null;

    private PlaybackResolution? CreatePlaybackResolution()
        => EditViewModel.PreviewScale.Value == RenderScale.FitToPreviewer
            ? new PlaybackResolution { Measured = PlaybackMeasured }
            : null;

    private static void ReleasePlaybackResolution(PlaybackResolution? resolution)
    {
        if (resolution is not null) RenderThread.Dispatcher.Dispatch(resolution.Dispose);
    }
}
