using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.SubjectFraming;

// How the picture of a video or an image covers the frame, and along which of its sides it can be moved without leaving a part of the frame
// bare. It is moved by the X or the Y of its position.
internal sealed class PictureFraming
{
    // A picture that is hardly larger than the frame has nothing to choose from.
    private const double LeastRatio = 1.01;
    // The edge of the picture stays this far outside the frame, as positions are rounded.
    private const double EdgePixels = 1;
    // How often the position is written while the scale eases and the picture moves too.
    private const double StepSeconds = 0.2;

    private readonly Element _element;
    private readonly Drawable _drawable;
    private readonly IExpressionProperty<FrameFit> _fit;
    private readonly FrameFit _fitToUse;
    private readonly PixelSize _picture;
    private readonly PixelSize _frame;
    // What changes the scale of the picture, with times from the start of the element.
    private readonly KeyFrameAnimation<float>[] _scales;

    private PictureFraming(
        Element element, Drawable drawable, IExpressionProperty<FrameFit> fit, FrameFit fitToUse, PixelSize picture, PixelSize frame, KeyFrameAnimation<float>[] scales)
    {
        (_element, _drawable, _fit, _fitToUse, _picture, _frame, _scales) = (element, drawable, fit, fitToUse, picture, frame, scales);
        double across = FindLeastRatio(isVertical: false);
        double down = FindLeastRatio(isVertical: true);
        IsVertical = down > across;
        Window = 1 / Math.Max(across, down);
        Covers = Math.Min(across, down) > 1 / LeastRatio && Math.Max(across, down) > LeastRatio;
    }

    // Whether the picture moves up and down.
    public bool IsVertical { get; }

    // How much of the picture the frame shows on that side, at the smallest scale that the picture has.
    public double Window { get; }

    private bool Covers { get; }

    // Null for a picture that cannot be moved, as it has the shape of the frame, or leaves some of it bare, or is turned.
    public static PictureFraming? Create(Element element, Drawable drawable, IExpressionProperty<FrameFit> fit, PixelSize picture, PixelSize frame)
    {
        if (picture.Width <= 0 || picture.Height <= 0 || frame.Width <= 0 || frame.Height <= 0
            || fit.HasExpression || drawable.Transform.HasExpression
            || FindScales(drawable.Transform.Value) is not { } scales)
        {
            return null;
        }

        // Who has sized the picture by hand keeps that. Otherwise it fills the frame.
        return new[] { fit.Value, FrameFit.Fill }.Distinct()
            .Select(used => new PictureFraming(element, drawable, fit, used, picture, frame, scales))
            .FirstOrDefault(static framing => framing.Covers);
    }

    // From fractions of the picture to the pixels of the frame, at a time from the start of the element.
    public Matrix GetPlacement(MediaTime time)
    {
        CompositionContext context = CreateContext(time);
        (double left, double width) = Measure(context, isVertical: false);
        (double top, double height) = Measure(context, isVertical: true);
        TranslateTransform? translate = CanonicalTransformLayout.FindCanonicalTransforms(_drawable.Transform.Value).Translate;
        float x = translate == null ? 0 : context.Get(translate.X);
        float y = translate == null ? 0 : context.Get(translate.Y);
        return new Matrix((float)width, 0, 0, (float)height, (float)left + x, (float)top + y);
    }

    // Moves the picture along the path. Its times are seconds from the start of the element.
    public IExpressionProperty<float> Write(IReadOnlyList<WindowKnot> path, FramingWay way, Rational rate)
    {
        if (_fit.Value != _fitToUse) _fit.Value = _fitToUse;
        TranslateTransform translate = CanonicalTransformLayout.Ensure(_drawable, CreateContext(MediaTime.Zero)).Translate;
        IExpressionProperty<float> moved = IsVertical ? translate.Y : translate.X;
        KeepCovered(IsVertical ? translate.X : translate.Y);

        var keys = new SortedDictionary<long, (float Value, Easing Easing)>();
        foreach (WindowKnot knot in path)
        {
            Add(MediaTime.FromSeconds(knot.Time), knot.Center, knot.IsJump ? new HoldEasing() : way == FramingWay.Always ? new LinearEasing() : new SineEaseInOut());
        }

        MediaTime[] scaleTimes = [.. FindScaleTimes()];
        foreach ((MediaTime from, MediaTime to) in scaleTimes.Zip(scaleTimes.Skip(1)))
        {
            if (to > MediaTime.Zero && from < _element.Length.Value && Measure(CreateContext(from), IsVertical) != Measure(CreateContext(to), IsVertical))
                FollowScale(from, to);
        }

        if (keys.Values.Select(static key => key.Value).Distinct().Count() == 1)
        {
            moved.SetKeyFrameAnimation(null);
            moved.Value = keys.Values.First().Value;
            return moved;
        }

        var animation = new KeyFrameAnimation<float>();
        foreach ((long frame, (float value, Easing easing)) in keys)
        {
            animation.KeyFrames.Add(new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromFrames(frame, rate) },
                Value = { Value = value },
                Easing = { Value = easing },
            });
        }

        moved.SetKeyFrameAnimation(animation);
        return moved;

        long ToFrame(MediaTime time) => time.ToFrame(rate, MidpointRounding.AwayFromZero);

        void Add(MediaTime time, double center, Easing easing) => keys[ToFrame(time)] = (FindOffset(time, center), easing);

        void AddMissing(long frame)
        {
            MediaTime time = MediaTime.FromFrames(frame, rate);
            if (!keys.ContainsKey(frame)) Add(time, WindowPath.Evaluate(path, time.ToSeconds()), new LinearEasing());
        }

        // While the scale changes, so does the way from the middle of the picture to that of the window. The position has to go along at the
        // same pace, or a place at the edge of the picture leaves a part of the frame bare.
        void FollowScale(MediaTime from, MediaTime to)
        {
            long first = Math.Max(ToFrame(from), 0);
            long last = Math.Min(ToFrame(to), ToFrame(_element.Length.Value));
            if (first >= last) return;

            AddMissing(first);
            Easing? easing = _scales is [var scale] ? scale.KeyFrames.First(key => key.KeyTime.Value == to).Easing.Value : null;
            long[] jumps = [.. keys.Where(key => key.Key > first && key.Key <= last && key.Value.Easing is HoldEasing).Select(static key => key.Key)];
            if (easing != null && from >= MediaTime.Zero && to <= _element.Length.Value && jumps.Length == 0 && !keys.Keys.Any(frame => frame > first && frame < last))
            {
                AddMissing(last);
                keys[last] = (keys[last].Value, easing.Copy());
                return;
            }

            AddMissing(last);
            foreach (long jump in jumps) AddMissing(jump - 1);
            if (easing is not LinearEasing)
            {
                long step = Math.Max(1, ToFrame(MediaTime.FromSeconds(StepSeconds)));
                for (long frame = first + step; frame < last; frame += step) AddMissing(frame);
            }

            foreach (long frame in keys.Keys.Where(frame => frame > first && frame <= last && !jumps.Contains(frame)).ToArray())
                keys[frame] = (keys[frame].Value, new LinearEasing());
        }
    }

    // The position that has a place of the picture in the middle of the frame, or as near to it as the edge of the picture lets it be.
    private float FindOffset(MediaTime time, double center)
    {
        (double start, double length) = Measure(CreateContext(time), IsVertical);
        double shown = Math.Min(1, (Length(_frame, IsVertical) + (2 * EdgePixels)) / Math.Abs(length));
        return MathF.Round((float)((Length(_frame, IsVertical) / 2d) - start - (length * WindowPath.Clamp(center, shown))), 1) + 0f;
    }

    // A position on the other side that was chosen for a smaller picture can leave a part of the frame bare.
    private void KeepCovered(IExpressionProperty<float> other)
    {
        if (other.HasExpression || other.GetKeyFrameAnimation() != null) return;

        double low = double.MinValue;
        double high = double.MaxValue;
        foreach (MediaTime time in FindScaleTimes().Prepend(MediaTime.Zero))
        {
            (double start, double length) = Measure(CreateContext(time), !IsVertical);
            low = Math.Max(low, Length(_frame, !IsVertical) - Math.Max(start, start + length));
            high = Math.Min(high, -Math.Min(start, start + length));
        }

        if (low <= high) other.Value = (float)Math.Clamp(other.Value, low, high);
    }

    private double FindLeastRatio(bool isVertical)
        => FindScaleTimes().Prepend(MediaTime.Zero).Min(time => Math.Abs(Measure(CreateContext(time), isVertical).Length)) / Length(_frame, isVertical);

    private IEnumerable<MediaTime> FindScaleTimes()
        => _scales.SelectMany(static animation => animation.KeyFrames).Select(static key => key.KeyTime.Value).Distinct().Order();

    // Where the picture starts on one side without its position, and how long it is there. Less than 0 for one that is flipped.
    private (double Start, double Length) Measure(CompositionContext context, bool isVertical)
    {
        Size frame = _frame.ToSize(1);
        Size size = _fitToUse.CalculateSize(frame, _picture.ToSize(1));
        Matrix matrix = Matrix.Identity;
        (_, ScaleTransform? scale, _) = CanonicalTransformLayout.FindCanonicalTransforms(_drawable.Transform.Value);
        if (scale != null) matrix = scale.CreateMatrix(context);
        Point origin = context.Get(_drawable.TransformOrigin).ToPixels(size);
        Point aligned = Drawable.CalculateAlignmentTranslate(context.Get(_drawable.AlignmentX), context.Get(_drawable.AlignmentY), size, frame);
        return isVertical
            ? (aligned.Y + origin.Y - (origin.Y * matrix.M22), size.Height * matrix.M22)
            : (aligned.X + origin.X - (origin.X * matrix.M11), size.Width * matrix.M11);
    }

    private CompositionContext CreateContext(MediaTime time) => new(_element.Start.Value + time);

    private static double Length(PixelSize size, bool isVertical) => isVertical ? size.Height : size.Width;

    // Null where the picture is moved by more than a position and a scale, or in another order.
    private static KeyFrameAnimation<float>[]? FindScales(Transform? transform)
    {
        Transform[] applied = transform switch
        {
            null => [],
            TransformGroup { IsEnabled.Value: true } group => [.. group.Children.Where(static child => child.IsEnabled.Value)],
            { IsEnabled.Value: true } => [transform],
            _ => [],
        };
        (RotationTransform? rotation, ScaleTransform? scale, TranslateTransform? translate) = CanonicalTransformLayout.FindCanonicalTransforms(transform);
        if (applied.Any(item => item != rotation && item != scale && item != translate)
            || (translate != null && applied.FirstOrDefault() != translate)
            || (translate != null && (translate.X.HasExpression || translate.Y.HasExpression))
            || (rotation != null && (rotation.Rotation.Value != 0 || AnimationSampler.IsAnimated(rotation.Rotation))))
        {
            return null;
        }

        if (scale == null) return [];

        IExpressionProperty<float>[] scales = [scale.Scale, scale.ScaleX, scale.ScaleY];
        KeyFrameAnimation<float>[] animations = [.. scales.Select(static property => property.GetKeyFrameAnimation()).OfType<KeyFrameAnimation<float>>()];
        return scales.Any(static property => property.HasExpression) || animations.Any(static animation => animation.UseGlobalClock.Value)
            ? null
            : animations;
    }
}
