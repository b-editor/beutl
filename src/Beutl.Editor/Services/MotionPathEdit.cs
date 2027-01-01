using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Services;

// A change of one point of the path, by a drag or a command. The caller puts it in the history.
internal sealed class MotionPathEdit
{
    // How far apart, in pixels of the frame, two points are that are one to the eye.
    private const float SamePlace = 0.5f;

    private readonly MotionPath _path;
    private readonly MotionPathKey _pressed;
    private readonly MotionPathKey[] _together;
    private readonly AxisEdit _x;
    private readonly AxisEdit _y;

    public MotionPathEdit(MotionPath path, MotionPathKey pressed, Scene? scene, ILogger logger)
    {
        _path = path;
        _pressed = pressed;
        _together = FindTogether(path, pressed);
        _x = new AxisEdit(path, path.X, path.Y, key => key.X, key => key.Y, key => key.Translation.X, scene, logger);
        _y = new AxisEdit(path, path.Y, path.X, key => key.Y, key => key.X, key => key.Translation.Y, scene, logger);
    }

    // Moves the point by what is a distance in the frame. One with a keyframe of X or Y alone stays on the line of that one until it is
    // reach away from it, where the other gets a keyframe too. Where the object rests, the points of the start and of the end are in the
    // same place, and move together so that it goes on to rest there, unless only the pressed one is to move.
    public void Move(Vector byFrame, float reach, bool onlyPressed)
    {
        Vector alongX = FindDirection(new Vector(1, 0)), alongY = FindDirection(new Vector(0, 1));
        bool movesX = _path.X.CanEdit && (_pressed.X is not null || MeasureFrom(alongY) > reach);
        bool movesY = _path.Y.CanEdit && (_pressed.Y is not null || MeasureFrom(alongX) > reach);
        // On the line of one of them, what the pointer is beside it does not count.
        if (movesX != movesY && (movesX ? alongX : alongY) is var line && line != default)
            byFrame = line * ((byFrame.X * line.X) + (byFrame.Y * line.Y));
        Vector by = Convert(_pressed, byFrame);
        if (!float.IsFinite(by.X) || !float.IsFinite(by.Y)) return;

        MotionPathKey[] moved = onlyPressed ? [_pressed] : _together;
        Dictionary<MotionPathKey, Vector> steps = moved.ToDictionary(key => key, FindStep);
        _x.Apply(movesX ? steps.ToDictionary(step => step.Key, step => step.Value.X) : []);
        _y.Apply(movesY ? steps.ToDictionary(step => step.Key, step => step.Value.Y) : []);

        // Where one that rests with it is scaled to nothing, any place in the frame is out of its reach. It goes on to rest there.
        Vector FindStep(MotionPathKey key)
            => !ReferenceEquals(key, _pressed) && Convert(key, byFrame) is var step && float.IsFinite(step.X) && float.IsFinite(step.Y) ? step : by;

        // Where X or Y takes the object in the frame, as long as one pixel, or nothing when it is seen from the side.
        Vector FindDirection(Vector axis)
        {
            Point along = _pressed.Map(_pressed.Translation + axis);
            var direction = new Vector(along.X - _pressed.Position.X, along.Y - _pressed.Position.Y);
            float length = MathF.Sqrt((direction.X * direction.X) + (direction.Y * direction.Y));
            return length < 1e-6f ? default : direction / length;
        }

        // How far the pointer is from the line in that direction.
        float MeasureFrom(Vector direction)
            => direction == default
                ? MathF.Sqrt((byFrame.X * byFrame.X) + (byFrame.Y * byFrame.Y))
                : MathF.Abs((byFrame.X * direction.Y) - (byFrame.Y * direction.X));
    }

    // Gives the point a keyframe of the one of X and Y that has none there. The object goes on to move as it does.
    public void AddMissing()
    {
        if (_pressed.X is null && _path.X.CanEdit) _x.Apply(new() { [_pressed] = 0 });
        if (_pressed.Y is null && _path.Y.CanEdit) _y.Apply(new() { [_pressed] = 0 });
    }

    public void Remove()
    {
        _x.Remove(_pressed);
        _y.Remove(_pressed);
    }

    // The change of the translation that takes the object that far. What a group turns around moves with what is in it, so how far a
    // translation goes can depend on the translation. Each round gets closer by what a step in both directions does there.
    private static Vector Convert(MotionPathKey key, Vector byFrame)
    {
        const int Rounds = 8;
        const float Close = 0.01f;
        Point target = key.Position + byFrame;
        Vector translation = key.Translation;
        for (int i = 0; i < Rounds; i++)
        {
            Point there = key.Map(translation);
            (float x, float y) = (target.X - there.X, target.Y - there.Y);
            if (Math.Abs(x) < Close && Math.Abs(y) < Close) break;

            Point right = key.Map(translation + new Vector(1, 0)), down = key.Map(translation + new Vector(0, 1));
            (float rightX, float rightY, float downX, float downY) = (right.X - there.X, right.Y - there.Y, down.X - there.X, down.Y - there.Y);
            float area = (rightX * downY) - (rightY * downX);
            // Seen from the side, it goes nowhere.
            if (Math.Abs(area) < 1e-6f) return new Vector(float.NaN, float.NaN);

            translation += new Vector(((x * downY) - (y * downX)) / area, ((rightX * y) - (rightY * x)) / area);
        }

        return translation - key.Translation;
    }

    private static MotionPathKey[] FindTogether(MotionPath path, MotionPathKey pressed)
    {
        MotionPathKey[] keys = [.. path.AllKeys];
        int first = Array.IndexOf(keys, pressed);
        int last = first;
        while (first > 0 && IsSame(keys[first - 1])) first--;
        while (last < keys.Length - 1 && IsSame(keys[last + 1])) last++;
        return keys[first..(last + 1)];

        bool IsSame(MotionPathKey key)
            => Math.Abs(key.Position.X - pressed.Position.X) < SamePlace && Math.Abs(key.Position.Y - pressed.Position.Y) < SamePlace
                && Math.Abs(key.Translation.X - pressed.Translation.X) < SamePlace && Math.Abs(key.Translation.Y - pressed.Translation.Y) < SamePlace;
    }

    // Writes one of X and Y. What an earlier step of the drag added is taken back when it is not needed any more.
    private sealed class AxisEdit(
        MotionPath path, MotionPathAxis axis, MotionPathAxis other, Func<MotionPathKey, KeyFrame<float>?> read,
        Func<MotionPathKey, KeyFrame<float>?> readOther, Func<MotionPathKey, float> start, Scene? scene, ILogger logger)
    {
        // X and Y can have their keyframes at two times within one frame, so the value of one is not always that of the point.
        private readonly Dictionary<MotionPathKey, float> _starts = path.AllKeys.Where(key => read(key) is not null)
            .ToDictionary(key => key, key => read(key)!.Value.Value);

        // With the values that they were added with, which are those of their own times.
        private readonly Dictionary<MotionPathKey, (KeyFrame<float> KeyFrame, float Value)> _added = [];
        private readonly HashSet<MotionPathKey> _written = [];
        private bool _createdAnimation;

        private readonly AddedKeyFrames _frames = new();

        // The other axis may already have been fitted by the time the pointer moves far enough to add a key.
        private readonly Dictionary<MotionPathKey, Easing> _easings = path.AllKeys
            .Where(key => read(key) is null && readOther(key) is not null)
            .ToDictionary(key => key, key => readOther(key)!.Easing.Value);

        private void CopyEasing(MotionPathKey key, KeyFrame<float> frame)
        {
            if (!_easings.TryGetValue(key, out Easing? easing)) return;

            // This axis was at rest, so a large share has no overshoot distance to preserve.
            frame.Easing.Value = easing is SplineEasing spline && AddedKeyFrames.NeedsFit(spline)
                ? SplitEasingFit.Fit(spline, [0], [1])
                : easing.Copy();
        }

        public void Apply(Dictionary<MotionPathKey, float> steps)
        {
            MotionPathKey[] missing = [.. steps.Keys.Where(key => read(key) is null)];
            if (!_added.Keys.ToHashSet().SetEquals(missing))
            {
                TakeBack();
                if (missing.Length > 0) Add(missing);
            }

            foreach (MotionPathKey key in _written.Where(key => !steps.ContainsKey(key)).ToArray())
            {
                read(key)!.Value.Value = _starts[key];
                _written.Remove(key);
            }

            // All of them before the first value, as the points moved together can share a part.
            if (axis.Animation is { } animation)
            {
                foreach (MotionPathKey key in steps.Keys)
                {
                    if (read(key) is { } found) _frames.Hold(animation, found);
                }
            }

            foreach ((MotionPathKey key, float step) in steps)
            {
                if ((read(key) ?? _added.GetValueOrDefault(key).KeyFrame) is not { } keyFrame) continue;

                // Without what the calculation leaves behind the comma.
                // One that is only added keeps the value of its own time, which can lie beside that of the point.
                keyFrame.Value.Value = step != 0 ? MathF.Round(_starts.GetValueOrDefault(key, start(key)) + step, 3) + 0f
                    : _added.TryGetValue(key, out var added) ? added.Value
                    : _starts[key];
                if (read(key) is not null) _written.Add(key);
            }

            _frames.FitEasings();
        }

        public void Remove(MotionPathKey key)
        {
            if (axis is not { CanEdit: true, Animation: { } animation } || read(key) is not { } keyFrame) return;

            if (animation.KeyFrames.Count > 1)
            {
                AnimationOperations.RemoveKeyFrame(animation, keyFrame, logger);
                return;
            }

            // Without a keyframe nothing moves, so the property has the value that the last one had.
            axis.Edited!.Value = keyFrame.Value.Value;
            axis.Edited.SetKeyFrameAnimation(null);
        }

        private void Add(MotionPathKey[] missing)
        {
            if (axis.Animation is not { } animation)
            {
                CreateAnimation(missing);
                return;
            }

            // Beyond its keyframes the value rests. The points there keep their place, as the new one moves alone.
            (MediaTime first, MediaTime last) = (animation.ToScene(animation.KeyFrames[0].KeyTime.Value), animation.ToScene(animation.KeyFrames[^1].KeyTime.Value));
            IEnumerable<MotionPathKey> resting = path.AllKeys.Where(key => read(key) is null
                && ((key.Time > last && missing.Any(item => item.Time > last)) || (key.Time < first && missing.Any(item => item.Time < first))));
            foreach (MotionPathKey key in resting.Union(missing))
            {
                bool isBeyond = key.Time < first || key.Time > last;
                // Fitting the previous point can already have placed a key on this frame.
                if ((_frames.Add(animation, key.Time, logger, scene)
                     ?? AnimationOperations.FindKeyFrame(animation, key.Time, logger, fallbackScene: scene)) is not KeyFrame<float> keyFrame)
                    continue;

                if (isBeyond) CopyEasing(key, keyFrame);
                if (missing.Contains(key)) _added.Add(key, (keyFrame, keyFrame.Value.Value));
            }
        }

        // The property had one value. All of the points get a keyframe with it, so that only the new one changes its place.
        private void CreateAnimation(MotionPathKey[] missing)
        {
            var animation = new KeyFrameAnimation<float> { UseGlobalClock = { Value = other.Animation?.UseGlobalClock.Value == true } };
            axis.Edited!.SetKeyFrameAnimation(animation);
            _createdAnimation = true;
            foreach (MotionPathKey key in path.AllKeys)
            {
                var keyFrame = new KeyFrame<float>
                {
                    KeyTime = { Value = animation.ToLocal(key.Time) },
                    Value = { Value = axis.Edited!.Value },
                };
                CopyEasing(key, keyFrame);
                animation.KeyFrames.Add(keyFrame, out _);
                if (missing.Contains(key)) _added.Add(key, (keyFrame, keyFrame.Value.Value));
            }
        }

        private void TakeBack()
        {
            if (_createdAnimation)
            {
                axis.Edited!.SetKeyFrameAnimation(null);
                _createdAnimation = false;
            }

            // Back to what the drag began with first, so that a keyframe added after this splits the easings as they were.
            foreach (MotionPathKey key in _written) read(key)!.Value.Value = _starts[key];
            _written.Clear();
            foreach ((KeyFrame<float> keyFrame, float value) in _added.Values) keyFrame.Value.Value = value;
            _frames.FitEasings();
            _frames.RemoveUnchanged();
            _added.Clear();
        }
    }
}
