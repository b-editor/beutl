using System.Numerics;
using Beutl.Composition;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;
using Bitmap = Beutl.Media.Bitmap;

namespace Beutl.ViewModels;

// One of the two pictures that are beside each other.
internal sealed class ColorMatchSide
{
    public required Element Element { get; init; }

    public required Drawable Drawable { get; init; }

    // In the scene, at the start of a frame.
    public required MediaTime Time { get; set; }

    // What is shown, or null while it is drawn for the first time, or where the element draws nothing.
    public Ref<Bitmap>? Picture { get; set; }

    // When the picture is from, which is behind Time while the next one is drawn.
    public MediaTime PictureTime { get; set; }
}

// A place that was clicked, as fractions of the picture, and its color without the correction.
internal sealed record ColorMatchPoint(Vector2 Place, MediaTime Time, Vector3 Color);

// Matches the colors of elements with those of another one. The cast is corrected by itself, and how light the picture is by
// clicks on the same thing in both pictures. It runs on the UI thread and draws on the render thread. Nothing is written to the
// project before Apply.
internal sealed class ColorMatchSession : IDisposable
{
    // The longer side of a picture, in pixels.
    private const float MaxPictureSize = 1280;

    // The effects of an element can change what a correction ahead of them does, so that is looked at as often as this.
    private const int MaxRounds = 6;

    // What is closer by less than this is as good as before, as where the effects leave no color that could change.
    private const double MinProgress = 0.01;

    private readonly ILogger _logger;
    private FilterEffectGroup _effects;
    private ColorGrading? _earlier;
    private readonly SceneCompositor _compositor;
    private readonly List<(ColorMatchPoint Reference, ColorMatchPoint Target)> _pairs = [];
    private (bool IsReference, ColorMatchPoint Point)? _half;
    private ColorCorrection _cast = ColorCorrection.None;
    // What the picture of the target has been drawn with.
    private ColorCorrection _shown = ColorCorrection.None;
    private Work _work = Work.Reference | Work.Target | Work.Cast;
    private bool _isDisposed;

    public ColorMatchSession(
        Scene scene, SceneRenderServices services, Element reference, IReadOnlyList<Element> targets, MediaTime playhead, ILogger logger)
    {
        Scene = scene;
        Targets = targets;
        _logger = logger;
        Reference = CreateSide(reference, playhead);
        Target = CreateSide(targets[0], playhead);
        _effects = ColorMatchEdits.FindEffects(targets[0])!;
        _earlier = ColorMatchEdits.FindEarlierMatch(_effects);
        _compositor = new SceneCompositor(scene, services) { DisableResourceShare = true };
    }

    [Flags]
    private enum Work
    {
        None = 0,
        Reference = 1,
        Target = 2,
        // The whole pictures are compared anew.
        Cast = 4,
        // The clicks are.
        Points = 8,
    }

    public Scene Scene { get; }

    public IReadOnlyList<Element> Targets { get; }

    public ColorMatchSide Reference { get; private set; }

    public ColorMatchSide Target { get; }

    public ColorCorrection Correction { get; private set; } = ColorCorrection.None;

    public bool CanUndo => _half is not null || _pairs.Count > 0;

    public bool CanApply => Target.Picture is not null;

    public string Message => _half switch
    {
        { IsReference: true } => Strings.ColorMatch_PickRight,
        { IsReference: false } => Strings.ColorMatch_PickLeft,
        null => _pairs.Count > 0 ? Strings.ColorMatch_PickMore : Strings.ColorMatch_PickBoth,
    };

    // The pictures, the clicks or the message have changed.
    public event Action? Changed;

    public event Action<Exception>? Failed;

    // Done once everything that was asked for is shown, for tests. It does not fail.
    internal Task Updating { get; private set; } = Task.CompletedTask;

    public void Start() => Update(_work);

    // The places that were clicked on the frame that one side shows, with their numbers.
    public IEnumerable<(int Number, Vector2 Place)> FindDots(ColorMatchSide side)
    {
        bool isReference = side == Reference;
        for (int i = 0; i < _pairs.Count; i++)
        {
            ColorMatchPoint point = isReference ? _pairs[i].Reference : _pairs[i].Target;
            if (point.Time == side.PictureTime) yield return (i + 1, point.Place);
        }

        if (_half is var (ofReference, half) && ofReference == isReference && half.Time == side.PictureTime)
            yield return (_pairs.Count + 1, half.Place);
    }

    // A click on a picture, at fractions of it. One where it is transparent picks nothing.
    public void Click(ColorMatchSide side, Vector2 place)
    {
        if (_isDisposed || side.Picture is not { } picture || PictureColors.ReadAt(picture.Value, place) is not { } color) return;

        bool isReference = side == Reference;
        if (!isReference) color /= _shown.Multiplier;
        var point = new ColorMatchPoint(place, side.PictureTime, color);
        if (_half is var (ofReference, other) && ofReference != isReference)
        {
            _half = null;
            _pairs.Add(isReference ? (point, other) : (other, point));
            Update(Work.Points);
        }
        else
        {
            // Another click on the same side takes the place of the first.
            _half = (isReference, point);
        }

        Changed?.Invoke();
    }

    // Takes back the last click.
    public bool UndoClick()
    {
        if (_half is not null)
        {
            _half = null;
        }
        else if (_pairs.Count > 0)
        {
            _pairs.RemoveAt(_pairs.Count - 1);
            Update(Work.Points);
        }
        else
        {
            return false;
        }

        Changed?.Invoke();
        return true;
    }

    public void Seek(ColorMatchSide side, MediaTime time)
    {
        time = ClampToElement(side.Element, time);
        if (time == side.Time) return;

        side.Time = time;
        // With clicks, they say what the colors are, and not the frame that is looked at.
        Update((side == Reference ? Work.Reference : Work.Target) | (_pairs.Count == 0 ? Work.Cast : Work.None));
    }

    // The clicks were on another picture, so they go.
    public void ChangeReference(Element element, MediaTime playhead)
    {
        if (element == Reference.Element || Targets.Contains(element) || ColorMatchEdits.FindPicture(element) is null) return;

        ColorMatchSide previous = Reference;
        Reference = CreateSide(element, playhead);
        previous.Picture?.Dispose();
        _pairs.Clear();
        _half = null;
        Update(Work.Reference | Work.Cast);
        Changed?.Invoke();
    }

    // What the scene has for the elements has changed.
    public void Refresh()
    {
        Reference.Time = ClampToElement(Reference.Element, Reference.Time);
        Target.Time = ClampToElement(Target.Element, Target.Time);
        // An earlier match that was changed is no longer one that this match replaces.
        _effects = ColorMatchEdits.FindEffects(Target.Element) ?? _effects;
        _earlier = ColorMatchEdits.FindEarlierMatch(_effects);
        Update(Work.Reference | (_pairs.Count == 0 ? Work.Cast : Work.Points));
    }

    public void Apply(HistoryManager history) => ColorMatchEdits.Apply(Targets, Correction, history);

    public void Dispose()
    {
        if (_isDisposed) return;

        _isDisposed = true;
        Reference.Picture?.Dispose();
        Target.Picture?.Dispose();
        Reference.Picture = Target.Picture = null;
        RenderThread.Dispatcher.Dispatch(_compositor.Dispose);
    }

    private static ColorMatchSide CreateSide(Element element, MediaTime playhead) => new()
    {
        Element = element,
        Drawable = ColorMatchEdits.FindPicture(element)!,
        Time = element.Range.Contains(playhead)
            ? ClampToElement(element, playhead)
            : ClampToElement(element, element.Start.Value + new MediaTime(element.Length.Value.Flicks / 2)),
    };

    private static MediaTime ClampToElement(Element element, MediaTime time)
    {
        Rational rate = element.FindHierarchicalParent<Scene>()?.GetFrameRate() ?? new Rational(30);
        MediaTime last = element.Range.End - MediaTime.FromFrames(1, rate);
        time = time.RoundToFrame(rate, MidpointRounding.AwayFromZero);
        if (time > last) time = last;
        return time < element.Start.Value ? element.Start.Value : time;
    }

    private void Update(Work work)
    {
        _work |= work;
        if (Updating.IsCompleted) Updating = UpdateAsync();
    }

    private async Task UpdateAsync()
    {
        try
        {
            while (_work != Work.None && !_isDisposed)
            {
                Work work = _work;
                _work = Work.None;
                if (work.HasFlag(Work.Reference))
                {
                    ColorMatchSide side = Reference;
                    MediaTime time = side.Time;
                    Ref<Bitmap>? picture = await DrawAsync(side, time, null);
                    if (!Show(side, picture, time)) continue;
                }

                if (work.HasFlag(Work.Cast)) await MatchCastAsync();
                else if (work.HasFlag(Work.Points)) await MatchPointsAsync();
                else if (work.HasFlag(Work.Target)) await DrawTargetAsync(Correction);
                if (_isDisposed) return;

                Changed?.Invoke();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The colors of two elements could not be matched.");
            if (!_isDisposed) Failed?.Invoke(ex);
        }
    }

    // From the whole pictures. Where the effects behind the correction change what it does, the best of a few tries counts.
    private async Task MatchCastAsync()
    {
        if (Reference.Picture is not { } reference)
        {
            await DrawTargetAsync(Correction);
            return;
        }

        Vector3[] wanted = PictureColors.ReadGrid(reference.Value);
        await FindAsync(
            async tried =>
            {
                Vector3[] shown = Target.Picture is { } picture ? PictureColors.ReadGrid(picture.Value) : [];
                ColorCorrection rest = await Task.Run(() => ColorMatching.MatchCast(shown, wanted));
                (_, double red, double blue) = rest.ToRatios();
                return (Math.Abs(red) + Math.Abs(blue), ColorCorrection.FromMultiplier(rest.Gain * tried.Gain) with { Exposure = 0 });
            },
            _cast);
        _cast = Correction;
        // Clicks that came meanwhile.
        if (_pairs.Count > 0) _work |= Work.Points;
    }

    private async Task MatchPointsAsync()
    {
        if (_pairs.Count == 0)
        {
            await DrawTargetAsync(_cast);
            return;
        }

        (ColorMatchPoint Reference, ColorMatchPoint Target)[] pairs = [.. _pairs];
        ColorCorrection cast = _cast;
        await FindAsync(
            tried =>
            {
                // The color that would have to be there for the correction to give what is shown.
                for (int i = 0; HasOtherEffects && i < pairs.Length; i++)
                {
                    if (pairs[i].Target.Time == Target.PictureTime && Target.Picture is { } picture
                        && PictureColors.ReadAt(picture.Value, pairs[i].Target.Place) is { } shown)
                    {
                        pairs[i].Target = pairs[i].Target with { Color = shown / tried.Multiplier };
                    }
                }

                // As fine as the eye sees it, on the scale of the cast.
                float miss = pairs.Max(pair => ColorMatching.Distance(pair.Target.Color * tried.Multiplier, pair.Reference.Color));
                return Task.FromResult(((double)miss * 10, Match()));
            },
            Match());

        ColorCorrection Match()
            => ColorMatching.Match([.. pairs.Select(static pair => (pair.Target.Color, pair.Reference.Color))], cast);
    }

    private bool HasOtherEffects => _effects.Children.Any(effect => effect != _earlier && effect.IsEnabled.Value);

    // Draws the target with a correction, and then with what judge says would be better: how far it is off, and the next one.
    private async Task FindAsync(Func<ColorCorrection, Task<(double Miss, ColorCorrection Next)>> judge, ColorCorrection first)
    {
        ColorCorrection tried = first, best = first;
        double least = double.PositiveInfinity;
        for (int round = 0; !_isDisposed; round++)
        {
            if (!await DrawTargetAsync(tried)) return;

            (double miss, ColorCorrection next) = await judge(tried);
            if (_isDisposed) return;

            if (miss < least - MinProgress) (least, best) = (miss, tried);
            bool isNear = Vector3.Distance(next.Multiplier, tried.Multiplier) < 0.005f * tried.Multiplier.Length();
            if (isNear || round >= MaxRounds) break;

            tried = next;
        }

        if (best != tried) await DrawTargetAsync(best);
    }

    // False where the session has ended or the element draws nothing.
    private async Task<bool> DrawTargetAsync(ColorCorrection correction)
    {
        MediaTime time = Target.Time;
        // The same values as are written at the end.
        var grading = new ColorGrading();
        ColorMatchEdits.Set(grading, correction);
        Ref<Bitmap>? picture = await DrawAsync(Target, time, grading);
        if (!Show(Target, picture, time)) return false;

        Correction = _shown = correction;
        return picture is not null;
    }

    private bool Show(ColorMatchSide side, Ref<Bitmap>? picture, MediaTime time)
    {
        if (_isDisposed || (side != Reference && side != Target))
        {
            picture?.Dispose();
            return false;
        }

        side.Picture?.Dispose();
        side.Picture = picture;
        side.PictureTime = time;
        return true;
    }

    private Task<Ref<Bitmap>?> DrawAsync(ColorMatchSide side, MediaTime time, ColorGrading? correction)
    {
        PixelSize frameSize = Scene.FrameSize.Value;
        (FilterEffectGroup effects, ColorGrading? earlier) = (_effects, _earlier);
        return RenderThread.Dispatcher.InvokeAsync(() =>
        {
            Drawable.Resource? resource = _compositor.EvaluateDrawable(
                side.Element, side.Drawable, time,
                correction is not null && earlier is not null ? new HashSet<EngineObject> { earlier } : null,
                correction is null ? null : new LeadingFilterEffect(effects, correction));
            return resource is null ? null : Draw(resource, frameSize);
        });
    }

    // The part of the frame that the element covers, or the element where it lies beside the frame.
    private static Ref<Bitmap>? Draw(Drawable.Resource resource, PixelSize frameSize)
    {
        var frame = new Rect(default, frameSize.ToSize(1));
        Rect bounds = DrawAt(1, (renderer, request) =>
        {
            Rect measured = renderer.Measure(request with
            {
                TargetDomain = PlayerViewModel.ResolveSelectedDrawableDomain(renderer, request, frame),
            }).OutputBounds;
            Rect shown = measured.Intersect(frame);
            return shown is { Width: >= 1, Height: >= 1 } ? shown : measured;
        });
        if (bounds is not { Width: >= 1, Height: >= 1 } || bounds.IsInvalid) return null;

        float scale = Math.Min(1, MaxPictureSize / Math.Max(bounds.Width, bounds.Height));
        return DrawAt(scale, (renderer, request) =>
        {
            using RenderNodeRasterization rasterization = renderer.Rasterize(request with
            {
                TargetDomain = frame.Union(bounds),
                RequestedRegion = bounds,
            });
            return rasterization.Bitmap is { } bitmap ? Ref<Bitmap>.Create(bitmap.Clone()) : null;
        });

        T DrawAt<T>(float outputScale, Func<RenderNodeRenderer, RenderNodeRenderRequest, T> finish)
        {
            using var root = new DrawableRenderNode(resource);
            using (var context = new GraphicsContext2D(root, frame.Size, outputScale))
                resource.Render(context);

            var request = new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                TargetDomain = frame,
                OutputScale = outputScale,
                MaxWorkingScale = WorkingScaleCeiling.Preview(outputScale),
                CacheOptions = RenderCacheOptions.Disabled,
            };
            using var renderer = new RenderNodeRenderer(root, request);
            return finish(renderer, request);
        }
    }
}
