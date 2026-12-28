using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

// One frame at which X, Y or both have a keyframe. Position is where the object is then, and Map where it would be with another
// translation.
internal sealed record MotionPathKey(
    MediaTime Time, Point Position, Vector Translation, Func<Vector, Point> Map, KeyFrame<float>? X, KeyFrame<float>? Y);

// The way that an object takes through the frame by the keyframes of its position. All that moves it besides is in it too: the rest
// of its transform, and the groups that it is in. Points are those of the frame.
internal sealed class MotionPath
{
    // A way that takes long has a point for every few frames.
    private const int MaxFrames = 1000;

    private MotionPath(
        MotionPathAxis x, MotionPathAxis y, IReadOnlyList<Point> line, IReadOnlyList<Point> frames, int frameStep,
        IReadOnlyList<MotionPathKey> allKeys, IReadOnlyList<MotionPathKey> keys)
    {
        X = x;
        Y = y;
        Line = line;
        Frames = frames;
        FrameStep = frameStep;
        AllKeys = allKeys;
        Keys = keys;
    }

    public MotionPathAxis X { get; }

    public MotionPathAxis Y { get; }

    // Through the keyframes, which can be between two frames.
    public IReadOnlyList<Point> Line { get; }

    // Where the object is every FrameStep frames, so that a wide gap is a fast movement.
    public IReadOnlyList<Point> Frames { get; }

    public int FrameStep { get; }

    // In the order of their times, also those that the element has been trimmed to end before.
    public IReadOnlyList<MotionPathKey> AllKeys { get; }

    public IReadOnlyList<MotionPathKey> Keys { get; }

    public bool CanMove(MotionPathKey key) => (key.X is not null && X.CanEdit) || (key.Y is not null && Y.CanEdit);

    // Null for an object whose position does not move by keyframes. shown is when the object is there, and drawn what the renderer drew
    // it under last, which can be behind the keyframes while they are dragged.
    public static MotionPath? Create(
        Drawable drawable, TimeRange shown, Rational rate, IReadOnlyList<DrawnTransform> drawn, MediaTime now)
    {
        var context = new CompositionContext(now);
        if (FindAxes(drawable, context) is not var (x, y) || MotionPlacement.Create(drawable, drawn, context) is not { } placement)
        {
            return null;
        }

        var times = new SortedDictionary<MediaTime, (MediaTime Time, KeyFrame<float>? X, KeyFrame<float>? Y)>();
        foreach ((MediaTime time, KeyFrame<float> key) in x.ReadKeys())
            times.TryAdd(ToFrame(time), (time, key, null));
        foreach ((MediaTime time, KeyFrame<float> key) in y.ReadKeys())
        {
            MediaTime frame = ToFrame(time);
            if (!times.TryGetValue(frame, out var point)) times.Add(frame, (time, null, key));
            else if (point.Y is null) times[frame] = point with { Y = key };
        }

        // One keyframe moves nothing.
        if (times.Count < 2) return null;

        MotionPathKey[] allKeys = [.. times.Values.Select(point => placement.CreateKey(point.Time, point.X, point.Y))];
        MotionPathKey[] keys = [.. allKeys.Where(key => key.Time >= shown.Start && key.Time <= shown.End)];
        // An expression, or a group that it is in, can go on moving it before and after the keyframes.
        bool goesOn = x.HasExpression || y.HasExpression || placement.IsMovedByOthers;
        MediaTime from = goesOn ? shown.Start : Max(shown.Start, allKeys[0].Time);
        MediaTime to = goesOn ? shown.End : Min(shown.End, allKeys[^1].Time);
        if (from > to) return null;

        x.Check();
        y.Check();
        long first = from.ToFrame(rate, MidpointRounding.ToPositiveInfinity);
        long last = to.ToFrame(rate, MidpointRounding.ToNegativeInfinity);
        int step = (int)Math.Max(1, (last - first + MaxFrames) / MaxFrames);
        var frames = new List<Point>();
        var line = new List<(MediaTime Time, Point Point)> { (from, placement.Find(from)), (to, placement.Find(to)) };
        line.AddRange(keys.Select(key => (key.Time, key.Position)));
        for (long frame = first; frame <= last; frame += step)
        {
            var time = MediaTime.FromFrames(frame, rate);
            Point point = placement.Find(time);
            frames.Add(point);
            line.Add((time, point));
        }

        return new MotionPath(
            x, y,
            [.. line.OrderBy(item => item.Time).Select(item => item.Point).Where(IsFinite)],
            [.. frames.Where(IsFinite)], step, allKeys, keys);

        MediaTime ToFrame(MediaTime time) => time.RoundToFrame(rate, MidpointRounding.AwayFromZero);
    }

    // Whether the position of the object has keyframes at all, which takes no answer of the renderer.
    public static bool HasKeys(Drawable drawable, MediaTime time)
        => FindAxes(drawable, new CompositionContext(time)) is var (x, y) && (x.Animation ?? y.Animation) is not null;

    private static (MotionPathAxis X, MotionPathAxis Y)? FindAxes(Drawable drawable, CompositionContext context)
    {
        if (CanonicalTransformLayout.FindCanonicalTransforms(drawable.Transform.Evaluate(context)).Translate is not { } translate) return null;

        var x = PropertyLinks.FindEdited(translate.X) as IProperty<float>;
        var y = PropertyLinks.FindEdited(translate.Y) as IProperty<float>;
        // Of two that follow the same property, each would take back what the other does.
        bool isShared = x is not null && ReferenceEquals(x, y);
        return (new MotionPathAxis(translate.X, x, !isShared), new MotionPathAxis(translate.Y, y, !isShared));
    }

    private static bool IsFinite(Point point) => float.IsFinite(point.X) && float.IsFinite(point.Y);

    private static MediaTime Max(MediaTime a, MediaTime b) => a > b ? a : b;

    private static MediaTime Min(MediaTime a, MediaTime b) => a < b ? a : b;

    // Where the object is at any time. The last frame says what its transform and those of the groups are within.
    private sealed class MotionPlacement(
        Transform[] after, TranslateTransform translate, Transform[] before, HeldObject own, IReadOnlyList<HoldingGroup> groups)
    {
        public static MotionPlacement? Create(Drawable drawable, IReadOnlyList<DrawnTransform> drawn, CompositionContext context)
        {
            Transform? transform = drawable.Transform.Evaluate(context);
            if (drawn is not [.., var own] || !ReferenceEquals(own.Owner, drawable) || transform?.IsEnabled.Value != true
                || CanonicalTransformLayout.FindCanonicalTransforms(transform).Translate is not { } translate
                || HeldObject.Create(own) is not { Owner: not null } held)
            {
                return null;
            }

            // The first of a group comes last.
            Transform[] parts = transform is TransformGroup group ? [.. group.Children.Where(child => child.IsEnabled.Value)] : [translate];
            int index = Array.IndexOf(parts, translate);
            // A group that only moves what is in it does so whatever its bounds are, which then matter to no group within it either.
            var groups = new HoldingGroup[drawn.Count - 1];
            bool needsBounds = false;
            for (int i = 0; i < groups.Length; i++)
            {
                needsBounds |= HoldingGroup.TurnsOrScales(drawn[i]);
                Drawable? inside = drawn.Skip(i + 1).Select(item => item.Owner).FirstOrDefault(owner => owner is not null);
                groups[^(i + 1)] = new HoldingGroup(drawn[i], inside, needsBounds);
            }

            var drawnParts = new List<Rect> { own.Bounds.TransformToAABB(own.Matrix) };
            foreach (HoldingGroup outer in groups) outer.Calibrate(drawnParts);
            return new MotionPlacement(parts[..index], translate, parts[(index + 1)..], held, groups);
        }

        // Whether more than the position takes the object somewhere else.
        public bool IsMovedByOthers => after.Any(IsMoving) || groups.Any(group => group.IsMoving);

        public MotionPathKey CreateKey(MediaTime time, KeyFrame<float>? x, KeyFrame<float>? y)
        {
            var context = new CompositionContext(time);
            Vector translation = ReadTranslation(context);
            return new MotionPathKey(time, Find(context, translation), translation, other => Find(context, other), x, y);
        }

        public Point Find(MediaTime time)
        {
            var context = new CompositionContext(time);
            return Find(context, ReadTranslation(context));
        }

        private Vector ReadTranslation(CompositionContext context) => new(translate.X.Evaluate(context), translate.Y.Evaluate(context));

        private Point Find(CompositionContext context, Vector translation)
        {
            Matrix first = Combine(before, context);
            Matrix toFrame = Combine(after, context) * own.AfterTransform;
            if (groups.Count > 0)
            {
                Matrix place = Matrix.CreateTranslation(-own.Origin.X, -own.Origin.Y) * first * Matrix.CreateTranslation(translation) * toFrame;
                var parts = new List<Rect> { own.Bounds.TransformToAABB(place) };
                foreach (HoldingGroup group in groups) toFrame *= group.FindMatrix(context, parts);
            }

            return toFrame.Transform(first.Transform(default(Point)) + translation);
        }

        private static Matrix Combine(Transform[] transforms, CompositionContext context)
            => transforms.Aggregate(Matrix.Identity, (matrix, transform) => transform.CreateMatrix(context) * matrix);
    }

    private static Matrix CreateMatrix(Transform transform, CompositionContext context)
        => transform.IsEnabled.Value ? transform.CreateMatrix(context) : Matrix.Identity;

    private static bool IsMoving(Transform transform)
        => transform is TransformGroup group
            ? group.Children.Any(IsMoving)
            : transform.Properties.Any(property => property is IExpressionProperty { HasExpression: true } || property.GetPropertyAnimation() is not null);

    // An object as the frame drew it. AfterTransform puts its origin back in its place, and aligns it.
    private sealed record HeldObject(Drawable? Owner, Rect Bounds, Point Origin, Matrix AfterTransform, Matrix Matrix)
    {
        private readonly bool _isMoving = Owner?.Transform.Value is { } transform && IsMoving(transform);

        // One whose transform cannot be told apart from the rest stays as it was drawn.
        public static HeldObject Create(DrawnTransform drawn)
        {
            Point origin = drawn.FindOrigin(drawn.Bounds);
            return drawn.Owner is not null && (Matrix.CreateTranslation(-origin.X, -origin.Y) * drawn.Transform).TryInvert(out Matrix inverse)
                ? new HeldObject(drawn.Owner, drawn.Bounds, origin, inverse * drawn.Matrix, drawn.Matrix)
                : new HeldObject(null, drawn.Bounds, origin, Matrix.Identity, drawn.Matrix);
        }

        public Rect FindPlace(CompositionContext context)
            => Bounds.TransformToAABB(_isMoving && Owner!.Transform.Evaluate(context) is { } transform
                ? Matrix.CreateTranslation(-Origin.X, -Origin.Y) * CreateMatrix(transform, context) * AfterTransform
                : Matrix);
    }

    // What the object is in. A group turns around a point of its content, which moves with what is in it.
    private sealed class HoldingGroup
    {
        private readonly HeldObject _held;
        private readonly Matrix _alignment;
        private readonly DrawnTransform _drawn;
        private readonly HeldObject[]? _others;

        // What the parts do not tell of the bounds, as effects and strokes reach beyond them.
        private Vector _correction;

        // inside is what is in the group on the way to the object.
        public HoldingGroup(DrawnTransform drawn, Drawable? inside, bool needsBounds)
        {
            _drawn = drawn;
            _held = HeldObject.Create(drawn);
            _alignment = Matrix.CreateTranslation(-_held.Origin.X, -_held.Origin.Y) * _held.AfterTransform;
            HeldObject[] others = [.. drawn.Contents.Where(item => !ReferenceEquals(item.Owner, inside)).Select(HeldObject.Create)];
            if (needsBounds && others.Length < drawn.Contents.Count) _others = others;
        }

        // parts are the places of what is inside in the frame, as in FindMatrix.
        public void Calibrate(List<Rect> parts)
        {
            if (_others is not null)
            {
                parts.AddRange(_others.Select(other => other.Bounds.TransformToAABB(other.Matrix)));
                _correction = _held.Origin - _drawn.FindOrigin(Unite(parts));
            }

            Move(parts, _drawn.Matrix);
        }

        public bool IsMoving => _drawn.Owner?.Transform.Value is { IsEnabled.Value: true } transform && MotionPath.IsMoving(transform);

        // Whether it matters what the transform turns around.
        public static bool TurnsOrScales(DrawnTransform drawn)
            => drawn.Owner?.Transform.Value is { } transform
                && (!IsTranslation(drawn.Transform)
                    || (transform is TransformGroup group ? group.Children : (IEnumerable<Transform>)[transform])
                        .Any(item => item is not TranslateTransform && IsMoving(item)));

        // parts are the places of what is inside at the time, and then those in what the group is in, as the renderer measures them:
        // each on its own, by a box around the box that it had.
        public Matrix FindMatrix(CompositionContext context, List<Rect> parts)
        {
            Matrix matrix = _drawn.Matrix;
            if (_held.Owner?.Transform.Evaluate(context) is { } transform)
            {
                Point origin = _held.Origin;
                if (_others is not null)
                {
                    parts.AddRange(_others.Select(other => other.FindPlace(context)));
                    origin = _drawn.FindOrigin(Unite(parts)) + _correction;
                }

                matrix = Matrix.CreateTranslation(-origin.X, -origin.Y) * CreateMatrix(transform, context)
                    * Matrix.CreateTranslation(origin.X, origin.Y) * _alignment;
            }

            Move(parts, matrix);
            return matrix;
        }

        private static void Move(List<Rect> parts, Matrix matrix)
        {
            for (int i = 0; i < parts.Count; i++) parts[i] = parts[i].TransformToAABB(matrix);
        }

        private static Rect Unite(List<Rect> parts) => parts.Aggregate(default(Rect), (bounds, part) => bounds.Union(part));

        private static bool IsTranslation(Matrix matrix)
            => matrix == Matrix.CreateTranslation(matrix.M31, matrix.M32);
    }
}

// X or Y of the position, which shown is. Edited is the property that an edit changes, which is another one when it is linked, or
// null when the link leads nowhere.
internal sealed class MotionPathAxis(IExpressionProperty<float> shown, IProperty<float>? edited, bool isAlone)
{
    public IProperty<float>? Edited { get; } = edited;

    public KeyFrameAnimation<float>? Animation { get; } = edited?.GetKeyFrameAnimation() is { KeyFrames.Count: > 0 } animation ? animation : null;

    public bool HasExpression => Edited is IExpressionProperty { HasExpression: true };

    // Not while an expression gives another value than the keyframes have, which would hide the edit.
    public bool CanEdit { get; private set; } = edited is not null && isAlone && edited is not IExpressionProperty { HasExpression: true }
        && IsUnlocked(edited);

    public IEnumerable<(MediaTime Time, KeyFrame<float> Key)> ReadKeys()
        => Animation is { } animation
            ? animation.KeyFrames.OfType<KeyFrame<float>>().Select(key => (animation.ToScene(key.KeyTime.Value), key))
            : [];

    // One that a loop or the like makes goes through its keyframes all the same.
    public void Check()
    {
        if (HasExpression && Animation is not null)
        {
            CanEdit = isAlone && IsUnlocked(Edited!) && ReadKeys().All(item =>
            {
                float value = shown.Evaluate(new CompositionContext(item.Time));
                return Math.Abs(item.Key.Value.Value - value) <= 1e-3f * Math.Max(1, Math.Abs(value));
            });
        }
    }

    private static bool IsUnlocked(IProperty<float> property)
        => ElementEditability.IsEditable((property.GetOwnerObject() as IHierarchical)?.FindHierarchicalParent<Element>(includeSelf: true));
}
