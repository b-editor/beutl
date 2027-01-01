using System.Diagnostics;
using Beutl.Composition;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Media;
using Microsoft.Extensions.Logging;

namespace Beutl.Models;

// Draws the frames of one playback, over all passes of a loop, at the step that PlaybackResolutionSteps decides on. It is used on
// the render thread only, and never touches the renderer of the preview, so that a paused frame and everything else that draws with
// that one is as it was.
internal sealed class PlaybackResolution : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<PlaybackResolution>();

    private readonly long _startTimestamp = Stopwatch.GetTimestamp();
    // Renderers of the steps, for the compositor of _shown.
    private readonly Dictionary<float, SceneRenderer> _renderers = [];
    private SceneRenderer? _shown;
    private PlaybackResolutionSteps? _steps;
    private bool _isDisposed;

    // Takes the place of what a frame took and of the frames that are ready, for tests.
    internal Func<PlaybackResolutionSteps.Step, (TimeSpan Drawn, int ReadyFrames)>? Measured { get; init; }

    public bool IsLowered => LoweredTo is not null;

    // The step of the next frame, or null while it is drawn as the preview is.
    public PlaybackResolutionSteps.Step? LoweredTo => _steps is { IsLowered: true } steps ? steps.Current : null;

    // The renderer of the next frame, which is shown itself while nothing is lowered.
    public SceneRenderer GetRenderer(SceneRenderer shown, Rational rate)
    {
        if (_isDisposed) return shown;
        if (!ReferenceEquals(_shown, shown))
        {
            DisposeRenderers();
            _shown = shown;
            _steps = new PlaybackResolutionSteps(shown.OutputScale, TimeSpan.FromSeconds(1 / rate.ToDouble()));
        }

        return GetRenderer(_steps!.Current);
    }

    public CompositionFrame Evaluate(SceneRenderer renderer, MediaTime time, int htmlPrefetchAhead)
    {
        SceneCompositor compositor = renderer.Compositor;
        (int? samples, float scale) = (compositor.MaxTimeSamples, compositor.OutputScale);
        try
        {
            compositor.MaxTimeSamples = _steps?.Current.MaxTimeSamples;
            // Web pages are asked for ahead at the scale they are drawn at.
            compositor.OutputScale = renderer.OutputScale;
            return compositor.EvaluateGraphics(time, frameRate: null, cancellationToken: default, htmlPrefetchAhead: htmlPrefetchAhead);
        }
        finally
        {
            (compositor.MaxTimeSamples, compositor.OutputScale) = (samples, scale);
        }
    }

    // frame was drawn with the renderer that GetRenderer gave, in the time since startTimestamp.
    public void Report(CompositionFrame frame, long startTimestamp, int readyFrames)
    {
        if (_isDisposed || _steps is not { } steps) return;

        TimeSpan drawn = Stopwatch.GetElapsedTime(startTimestamp);
        if (Measured is { } measured) (drawn, readyFrames) = measured(steps.Current);
        if (steps.Report(Stopwatch.GetElapsedTime(_startTimestamp), drawn, readyFrames))
        {
            KeepNeighbors(steps.Current);
        }
        else if (steps.Upcoming is { } upcoming && !HasRenderer(upcoming))
        {
            // Compiles the shaders and makes the targets while frames that are ready are shown, so that the step does not cost some.
            try
            {
                GetRenderer(upcoming).Render(frame);
            }
            catch (Exception ex)
            {
                // Without room for another renderer, this playback goes on as it is.
                s_logger.LogWarning(ex, "The renderer for a lower preview resolution could not be prepared.");
                _steps = null;
                Dispose();
            }
        }
    }

    public void Dispose()
    {
        _isDisposed = true;
        DisposeRenderers();
        _shown = null;
    }

    private bool HasRenderer(PlaybackResolutionSteps.Step step)
        => step.Scale == _shown!.OutputScale || _renderers.ContainsKey(step.Scale);

    private SceneRenderer GetRenderer(PlaybackResolutionSteps.Step step)
    {
        if (step.Scale == _shown!.OutputScale) return _shown;
        if (!_renderers.TryGetValue(step.Scale, out SceneRenderer? renderer))
        {
            renderer = new SceneRenderer(_shown, step.Scale, WorkingScaleCeiling.Preview(step.Scale));
            _renderers.Add(step.Scale, renderer);
        }

        return renderer;
    }

    // The targets of the other steps are not worth their memory.
    private void KeepNeighbors(PlaybackResolutionSteps.Step step)
    {
        foreach (float scale in _renderers.Keys.Where(scale => scale > step.Scale * 2 || scale < step.Scale / 2).ToArray())
        {
            _renderers.Remove(scale, out SceneRenderer? renderer);
            renderer!.Dispose();
        }
    }

    private void DisposeRenderers()
    {
        foreach (SceneRenderer renderer in _renderers.Values) renderer.Dispose();
        _renderers.Clear();
    }
}
