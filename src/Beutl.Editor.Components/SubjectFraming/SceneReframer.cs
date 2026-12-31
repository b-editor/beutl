using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor.Components.PreviewSettingsTab.Models;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Logging;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.SubjectFraming;

// Lays a scene out anew for a frame of another shape. What fills the frame goes on to fill it, texts go to where no app covers an upright
// video, and everything else keeps its place in proportion to the frame. Things that lie on each other stay together.
internal sealed class SceneReframer
{
    // Of the frame. Less than that may be missing where something is as wide or as high as it.
    private const double Whole = 0.98;
    // Of the width of the frame, for the lines of a text where nothing covers the frame.
    private const double TextWidth = 0.88;
    // Of its height: this near to each other, lines belong together.
    private const double Beside = 0.5;
    private static readonly ILogger s_logger = Log.CreateLogger<SceneReframer>();

    private readonly SceneRenderServices _services;
    private readonly PixelSize _from;
    private readonly PixelSize _to;
    private readonly Rect _frame;
    private readonly bool _isUpright;
    private readonly Rect _textArea;

    private SceneReframer(SceneRenderServices services, PixelSize from, PixelSize to)
    {
        _services = services;
        _from = from;
        _to = to;
        _frame = new Rect(to.ToSize(1));
        _isUpright = AppSafeArea.Fits(to.Width, to.Height);
        _textArea = _isUpright ? FindFreeArea(to) : _frame;
    }

    // Something that is seen, and where it was in the old frame.
    private sealed record Item(Drawable Drawable, TimeRange Range, Rect Box)
    {
        public MediaTime Middle => Range.Start + new MediaTime(Range.Duration.Flicks / 2);

        public bool HasText => Drawable is TextBlock || (Drawable is DrawableGroup group && group.Children.Any(static child => child is TextBlock));
    }

    // Changes the frame of the scene, which nobody shows yet, so any thread can do it. Returns the elements whose picture fills the frame and
    // stands still in it: what they show of it can follow a person.
    public static IReadOnlyList<Element> Reframe(Scene scene, PixelSize frame, SceneRenderServices services)
    {
        var reframer = new SceneReframer(services, scene.FrameSize.Value, frame);
        var filling = new List<Element>();
        var items = new List<Item>();
        // Measured before the frame changes, as some sizes follow it.
        foreach (Element element in scene.Children)
        {
            foreach (Drawable drawable in FindDrawables(element.Objects.OfType<Drawable>()))
            {
                if (reframer.TryFill(drawable, element.Range, out bool isStill))
                {
                    if (isStill && !filling.Contains(element)) filling.Add(element);
                }
                else if (reframer.Measure(drawable, reframer._from, new Item(drawable, element.Range, default).Middle) is { Width: > 0, Height: > 0 } box)
                {
                    items.Add(new Item(drawable, element.Range, box));
                }
            }
        }

        scene.FrameSize.Value = frame;
        foreach (List<Item> cluster in FindClusters(items)) reframer.Place(cluster);
        return filling;
    }

    // A group that is not moved itself is only what is in it.
    private static IEnumerable<Drawable> FindDrawables(IEnumerable<Drawable> drawables)
        => drawables.SelectMany(static drawable => drawable is DrawableGroup { Children.Count: > 0 } group && IsAtRest(group)
            ? FindDrawables(group.Children)
            : [drawable]);

    // Whether what fills the old frame was made to fill the new one.
    private bool TryFill(Drawable drawable, TimeRange range, out bool isStill)
    {
        isStill = false;
        IExpressionProperty<FrameFit>? fit = drawable.Properties.OfType<IExpressionProperty<FrameFit>>().FirstOrDefault();
        MediaTime time = new Item(drawable, range, default).Middle;
        bool isAtRest = IsAtRest(drawable);
        if (fit is { HasExpression: false, Value: not FrameFit.None } && isAtRest)
        {
            fit.Value = FrameFit.Fill;
            isStill = true;
            return true;
        }

        Rect before = Measure(drawable, _from, time);
        bool isWide = before.Width >= Whole * _from.Width;
        bool isHigh = before.Height >= Whole * _from.Height;
        // The bars at the sides of a picture are a part of how it fills the frame, and those of a shape are not.
        if (fit != null ? !(isWide || isHigh) : !(isWide && isHigh)) return false;

        if (fit is { HasExpression: false, Value: FrameFit.Fit }) fit.Value = FrameFit.Fill;
        Rect now = Measure(drawable, _to, time);
        double missing = now.Width <= 0 || now.Height <= 0 ? 1 : Math.Max(_to.Width / now.Width, _to.Height / now.Height);
        if (missing > 1) MultiplyScale(drawable, missing, isWidthOnly: false);
        // What was in the middle of the frame stays there.
        if (!isAtRest && now.Width > 0 && before.Width > 0)
        {
            TranslateTransform translate = GetLayout(drawable, time).Translate;
            double ratio = now.Width * Math.Max(1, missing) / before.Width;
            Change(translate.X, value => value * ratio);
            Change(translate.Y, value => value * ratio);
        }

        isStill = fit != null && !IsMoved(drawable);
        return true;
    }

    private void Place(List<Item> cluster)
    {
        // A band from one side of the frame to the other goes on to reach both, and follows what lies on it.
        Item[] bands = [.. cluster.Where(item => !item.HasText && IsBand(item.Box))];
        Item[] core = [.. cluster.Except(bands)];
        if (core.Length == 0) core = bands;

        Rect before = Union(core.Select(static item => item.Box));
        bool hasText = core.Any(static item => item.HasText);
        Rect area = hasText ? _textArea : _frame;
        double limit = hasText && !_isUpright ? TextWidth * _to.Width : area.Width;
        double scale = 1;
        if (cluster.TrueForAll(static item => item.Drawable is TextBlock))
        {
            foreach (Item item in core) Wrap((TextBlock)item.Drawable, item, limit, area.Height);
        }
        else if (core != bands)
        {
            // What is wider than the frame now takes as much of it as before, and what a text lies on becomes smaller with the text.
            if (before.Width > limit) scale = hasText ? limit / before.Width : _to.Width / (double)_from.Width;
            if (before.Height * scale > area.Height) scale = hasText ? area.Height / before.Height : Math.Min(scale, _to.Height / (double)_from.Height);
            foreach (Item item in core) MultiplyScale(item.Drawable, scale, isWidthOnly: false);
        }

        Rect[] boxes = Arrange(core, before, scale);
        Rect after = Union(boxes);
        double x = area.X + (Share(before.X, _from.Width - before.Width) * (area.Width - after.Width));
        double y = hasText && _isUpright
            ? Math.Max(area.Top, Math.Min(area.Bottom - after.Height, (before.Center.Y / _from.Height * _to.Height) - (after.Height / 2)))
            : area.Y + (Share(before.Y, _from.Height - before.Height) * (area.Height - after.Height));
        for (int i = 0; i < core.Length; i++)
            MoveTo(core[i], new Point((float)(x + boxes[i].X - after.X), (float)(y + boxes[i].Y - after.Y)));

        if (core == bands)
        {
            foreach (Item band in bands) Stretch(band);
            return;
        }

        double moved = y + (after.Height / 2) - before.Center.Y;
        foreach (Item band in bands)
        {
            Stretch(band);
            Rect now = Measure(band.Drawable, _to, band.Middle);
            bool isWide = band.Box.Width >= Whole * _from.Width;
            MoveTo(band, isWide
                ? new Point((_to.Width - now.Width) / 2, (float)(band.Box.Center.Y + moved - (now.Height / 2)))
                : new Point((float)(x + (after.Width / 2) + band.Box.Center.X - before.Center.X - (now.Width / 2)), (_to.Height - now.Height) / 2));
        }

        static double Share(double start, double free) => free <= 0 ? 0.5 : Math.Clamp(start / free, 0, 1);
    }

    private bool IsBand(Rect box) => box.Width >= Whole * _from.Width || box.Height >= Whole * _from.Height;

    private void Stretch(Item band)
    {
        Rect now = Measure(band.Drawable, _to, band.Middle);
        if (band.Box.Width >= Whole * _from.Width)
        {
            if (now.Width > 0 && now.Width < _to.Width) MultiplyScale(band.Drawable, _to.Width / now.Width, isWidthOnly: true);
        }
        else if (now.Height > 0 && now.Height < _to.Height)
        {
            Change(GetLayout(band.Drawable, band.Middle).Scale.ScaleY, value => value * _to.Height / now.Height);
        }
    }

    // Where the items lie to each other. A text that has more lines now moves what is below it down.
    private Rect[] Arrange(Item[] items, Rect before, double scale)
    {
        Size[] sizes = [.. items.Select(item => Measure(item.Drawable, _to, item.Middle).Size)];
        var boxes = new Rect[items.Length];
        foreach (int i in Enumerable.Range(0, items.Length).OrderBy(i => items[i].Box.Y))
        {
            Rect box = items[i].Box;
            double top = (box.Y - before.Y) * scale;
            foreach (int above in Enumerable.Range(0, items.Length))
            {
                Rect other = items[above].Box;
                if (above == i || boxes[above] == default || other.Bottom > box.Y + (Beside / 2 * box.Height)) continue;
                top = Math.Max(top, boxes[above].Bottom + ((box.Y - other.Bottom) * scale));
            }

            double center = (box.Center.X - before.Center.X) * scale;
            boxes[i] = new Rect((float)(center - (sizes[i].Width / 2)), (float)top, sizes[i].Width, sizes[i].Height);
        }

        return boxes;
    }

    private void Wrap(TextBlock text, Item item, double width, double height)
    {
        bool isVertical = text.WritingMode is { HasExpression: false, Value: WritingMode.VerticalRl };
        IExpressionProperty<float> length = isVertical ? text.BoxHeight : text.BoxWidth;
        double limit = isVertical ? height : width;
        if ((isVertical ? item.Box.Height : item.Box.Width) <= limit || text.Wrapping.HasExpression || length.HasExpression) return;

        if (text.Wrapping.Value == TextWrapping.None)
        {
            text.Wrapping.Value = TextWrapping.Wrap;
            // One line in the middle of the frame is in the middle whatever its alignment is, and several are not.
            if (text.TextAlignment is { HasExpression: false, Value: TextAlignment.Start } alignment && alignment.GetKeyFrameAnimation() == null
                && Math.Abs((item.Box.Center.X / _from.Width) - 0.5) < 0.02)
            {
                alignment.Value = TextAlignment.Center;
            }
        }

        length.SetKeyFrameAnimation(null);
        // The scale of the text applies to its lines too.
        Matrix matrix = GetLayout(text, item.Middle).Scale.CreateMatrix(CreateContext(item.Middle));
        length.Value = MathF.Floor((float)(limit / Math.Max(Math.Abs(isVertical ? matrix.M22 : matrix.M11), 0.01)));
    }

    // What is seen at the same time and lies on each other, or right below.
    private static IEnumerable<List<Item>> FindClusters(List<Item> items)
    {
        var left = new LinkedList<Item>(items);
        while (left.First is { } first)
        {
            left.RemoveFirst();
            var cluster = new List<Item> { first.Value };
            for (int i = 0; i < cluster.Count; i++)
            {
                for (LinkedListNode<Item>? node = left.First; node != null;)
                {
                    LinkedListNode<Item>? next = node.Next;
                    if (BelongTogether(cluster[i], node.Value))
                    {
                        cluster.Add(node.Value);
                        left.Remove(node);
                    }

                    node = next;
                }
            }

            yield return cluster;
        }

        static bool BelongTogether(Item one, Item other)
            => one.Range.Intersects(other.Range)
                && one.Box.Inflate(new Thickness(0, (float)(Beside * Math.Min(one.Box.Height, other.Box.Height)))).Intersects(other.Box);
    }

    private void MoveTo(Item item, Point place)
    {
        Rect now = Measure(item.Drawable, _to, item.Middle);
        if (now.Width <= 0) return;

        CanonicalTransformLayoutResult layout = GetLayout(item.Drawable, item.Middle);
        var step = new Vector(place.X - now.X, place.Y - now.Y);
        // Older projects can have a scale or a rotation after the position.
        if (!layout.PostMatrixOfT.IsIdentity && layout.PostMatrixOfT.TryInvert(out Matrix inverted))
            step = new Point(step.X, step.Y) * inverted - new Point(0, 0) * inverted;
        Change(layout.Translate.X, value => value + step.X);
        Change(layout.Translate.Y, value => value + step.Y);
    }

    private void MultiplyScale(Drawable drawable, double factor, bool isWidthOnly)
    {
        if (Math.Abs(factor - 1) < 0.001) return;

        ScaleTransform scale = GetLayout(drawable, MediaTime.Zero).Scale;
        Change(isWidthOnly ? scale.ScaleX : scale.Scale, value => value * factor);
    }

    // An expression says itself where it leads.
    private static void Change(IExpressionProperty<float> property, Func<double, double> change)
    {
        if (property.HasExpression) return;

        property.Value = Round(property.Value);
        foreach (KeyFrame<float> key in property.GetKeyFrameAnimation()?.KeyFrames.OfType<KeyFrame<float>>() ?? [])
            key.Value.Value = Round(key.Value.Value);

        float Round(float value) => MathF.Round((float)change(value), 2) + 0f;
    }

    // Where a drawable is in a frame, without what its effects add. Empty for one that is not known without the scene around it.
    private Rect Measure(Drawable drawable, PixelSize frame, MediaTime time)
    {
        try
        {
            using var resource = (Drawable.Resource)drawable.ToResource(CreateContext(time));
            Size size = frame.ToSize(1);
            if (drawable is DrawableGroup group)
            {
                Rect content = Union(group.Children.Select(child => Measure(child, frame, time)).Where(static box => box is { Width: > 0, Height: > 0 }));
                if (content.Width <= 0) return default;
                Point origin = resource.TransformOrigin.ToPixels(content.Size) + content.Position;
                Matrix matrix = resource.Transform?.Matrix ?? Matrix.Identity;
                return content.TransformToAABB(Matrix.CreateTranslation(-origin.X, -origin.Y) * matrix * Matrix.CreateTranslation(origin.X, origin.Y));
            }

            Size measured = resource.Measure(size);
            Rect box = new Rect(measured).TransformToAABB(resource.GetTransformMatrix(size, measured));
            return float.IsFinite(box.Width) && float.IsFinite(box.Height) ? box : default;
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not measure a {Type}", drawable.GetType().Name);
            return default;
        }
    }

    private CompositionContext CreateContext(MediaTime time) => new(time) { Fonts = _services.Fonts, Decoders = _services.Decoders };

    private CanonicalTransformLayoutResult GetLayout(Drawable drawable, MediaTime time) => CanonicalTransformLayout.Ensure(drawable, CreateContext(time));

    // Whether it lies where its alignment puts it, in its own size.
    private static bool IsAtRest(Drawable drawable)
        => !drawable.Transform.HasExpression
            && drawable.Transform.Value is var transform
            && (transform is not TransformGroup group ? transform == null : group.Children.All(IsNothing));

    private static bool IsNothing(Transform transform)
        => !transform.IsEnabled.Value || transform switch
        {
            TranslateTransform move => Is(move.X, 0) && Is(move.Y, 0),
            ScaleTransform scale => Is(scale.Scale, 100) && Is(scale.ScaleX, 100) && Is(scale.ScaleY, 100),
            RotationTransform turn => Is(turn.Rotation, 0),
            _ => false,
        };

    private static bool Is(IExpressionProperty<float> property, float value) => property.Value == value && !AnimationSampler.IsAnimated(property);

    // Whether someone has the picture move already.
    private static bool IsMoved(Drawable drawable)
        => CanonicalTransformLayout.FindCanonicalTransforms(drawable.Transform.Value).Translate is { } translate
            && (AnimationSampler.IsAnimated(translate.X) || AnimationSampler.IsAnimated(translate.Y));

    private static Rect Union(IEnumerable<Rect> boxes) => boxes.Aggregate(Rect.Empty, static (all, box) => all.Union(box));

    // What TikTok, Reels and Shorts all leave free. Of its bands the narrowest gives the sides, so that all texts have the same middle.
    private static Rect FindFreeArea(PixelSize frame)
    {
        IReadOnlyList<SafeBand> bands = AppSafeArea.Intersect(AppSafeArea.All);
        double left = bands.Max(static band => band.Left);
        double right = bands.Min(static band => band.Right);
        double top = bands[0].Top;
        double bottom = bands[^1].Bottom;
        return new Rect(
            (float)(left * frame.Width), (float)(top * frame.Height), (float)((right - left) * frame.Width), (float)((bottom - top) * frame.Height));
    }
}
