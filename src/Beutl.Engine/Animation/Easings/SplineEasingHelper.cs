using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Beutl.Animation.Easings;

public static class SplineEasingHelper
{
    private const float Eps = 1e-9f;

    private static (float x, float y) Lerp((float x, float y) a, (float x, float y) b, float t)
        => (a.x + (b.x - a.x) * t, a.y + (b.y - a.y) * t);

    private static float Bezier(float t, float p0, float p1, float p2, float p3)
    {
        float u = 1 - t;
        return u * u * u * p0 + 3 * u * u * t * p1 + 3 * u * t * t * p2 + t * t * t * p3;
    }

    public static (SplineEasing Left, SplineEasing Right) SplitByT(SplineEasing src, float t)
    {
        t = Math.Clamp(t, 0.0f, 1.0f);
        var start = (x: src.X1, y: src.Y1);
        var end = (x: src.X2, y: src.Y2);
        SplitControls split = GetSplit(start, end, t);
        if (!split.IsRepresentable)
        {
            // A monotone subcurve can still have a handle outside its time interval.
            // Shorten the original handles along their tangents, retaining the best
            // representable split found between a linear curve and the original.
            var origin = (x: 0f, y: 0f);
            var destination = (x: 1f, y: 1f);
            split = new SplitControls(origin, destination, origin, destination);
            float originalValue = src.Ease(t);
            float lower = 0f, upper = 1f;
            for (int i = 0; i < 12; i++)
            {
                float scale = (lower + upper) * 0.5f;
                SplitControls candidate = GetSplit(
                    Lerp(origin, start, scale), Lerp(destination, end, scale), t, originalValue);
                if (candidate.IsRepresentable)
                {
                    split = candidate;
                    lower = scale;
                }
                else
                {
                    upper = scale;
                }
            }
        }

        return (new SplineEasing(split.LeftFirst.x, split.LeftFirst.y, split.LeftSecond.x, split.LeftSecond.y),
                new SplineEasing(split.RightFirst.x, split.RightFirst.y, split.RightSecond.x, split.RightSecond.y));
    }

    private readonly record struct SplitControls(
        (float x, float y) LeftFirst, (float x, float y) LeftSecond,
        (float x, float y) RightFirst, (float x, float y) RightSecond)
    {
        public bool IsRepresentable =>
            IsValidX(LeftFirst.x) && IsValidX(LeftSecond.x)
            && IsValidX(RightFirst.x) && IsValidX(RightSecond.x);

        private static bool IsValidX(float x) => x is >= 0f and <= 1f;
    }

    private static SplitControls GetSplit(
        (float x, float y) first, (float x, float y) second, float t, float? originalValue = null)
    {
        // Find the Bezier parameter at the requested time.
        float s0 = 0, s1 = 1;
        float s = 0.5f;
        for (int i = 0; i < 40; i++)
        {
            s = 0.5f * (s0 + s1);
            float x = Bezier(s, 0, first.x, second.x, 1);
            if (x < t) s0 = s;
            else s1 = s;
        }

        var p0 = (x: 0f, y: 0f);
        var p3 = (x: 1f, y: 1f);

        // de Casteljau
        var p01 = Lerp(p0, first, s);
        var p12 = Lerp(first, second, s);
        var p23 = Lerp(second, p3, s);
        var p012 = Lerp(p01, p12, s);
        var p123 = Lerp(p12, p23, s);
        var (xs, ys) = Lerp(p012, p123, s);

        float sxL = Math.Abs(xs) < Eps ? 1f : 1f / xs;
        float dxR = 1f - xs;
        float dyR = 1f - ys;
        float sxR = Math.Abs(dxR) < Eps ? 1f : 1f / dxR;
        float? originalRightSpan = 1f - originalValue;

        return new SplitControls(
            NormalizeControl(p01.x * sxL, p01.y, ys, originalValue, 1f / 3f),
            NormalizeControl(p012.x * sxL, p012.y, ys, originalValue, 2f / 3f),
            NormalizeControl((p123.x - xs) * sxR, p123.y - ys, dyR, originalRightSpan, 1f / 3f),
            NormalizeControl((p23.x - xs) * sxR, p23.y - ys, dyR, originalRightSpan, 2f / 3f));
    }

    private static (float x, float y) NormalizeControl(
        float x, float y, float span, float? originalSpan, float parameter)
    {
        if (originalSpan is float target)
        {
            // Move the candidate endpoint to the inserted keyframe's value with a
            // correction linear in the Bezier parameter, then normalize by that
            // original span. A flat segment cannot express the correction.
            y = MathF.Abs(target) < Eps
                ? x
                : parameter + (y - parameter * span) / target;
        }
        else
        {
            y *= MathF.Abs(span) < Eps ? 1f : 1f / span;
        }

        return (CleanCoordinate(x), CleanCoordinate(y));
    }

    private static float CleanCoordinate(float value)
        => float.IsNaN(value) || MathF.Abs(value) < Eps ? 0f : value;

    class InterpolationInfo<T>
        where T : struct, INumber<T>
    {
        public bool Decrease;
        public float Height;
        public float Width;
        public (float X, float Y) P1;
        public (float X, float Y) CP1;
        public (float X, float Y) CP2;
        public (float X, float Y) P2;
        public SplineEasing Easing;

        public InterpolationInfo(SplineEasing easing, KeyFrame<T> keyframe, KeyFrame<T> prevKeyFrame)
        {
            Update(keyframe, prevKeyFrame);

            CP1 = (X: easing.X1 * Width, Y: Decrease ? (1 - easing.Y1) * Height : easing.Y1 * Height);
            CP2 = (X: easing.X2 * Width, Y: Decrease ? (1 - easing.Y2) * Height : easing.Y2 * Height);
            Easing = easing;
        }

        public void Update(KeyFrame<T> keyframe, KeyFrame<T> prevKeyFrame)
        {
            Decrease = keyframe.Value.Value < prevKeyFrame.Value.Value;
            Height = float.CreateChecked(T.Abs(keyframe.Value.Value - prevKeyFrame.Value.Value));
            Width = (float)(keyframe.KeyTime.Value - prevKeyFrame.KeyTime.Value).ToSeconds();
            P1 = (X: 0f, Y: Decrease ? Height : 0f);
            P2 = (X: Width, Y: Decrease ? 0f : Height);
        }

        // CP1からP1へのベクトル
        public (float X, float Y) ControlPoint1Vector()
        {
            return (X: P1.X - CP1.X, Y: P1.Y - CP1.Y);
        }

        // CP2からP2へのベクトル
        public (float X, float Y) ControlPoint2Vector()
        {
            return (X: P2.X - CP2.X, Y: P2.Y - CP2.Y);
        }

        public void MakeControlPoint1Symmetry(InterpolationInfo<T> prevInfo)
        {
            var newPoint = ToEasingControlPoint(prevInfo.ControlPoint2Vector(), P1, 0);

            Easing.X1 = newPoint.X;
            Easing.Y1 = newPoint.Y;
        }

        public void MakeControlPoint2Symmetry(InterpolationInfo<T> nextInfo)
        {
            var newPoint = ToEasingControlPoint(nextInfo.ControlPoint1Vector(), P2, 1);

            Easing.X2 = newPoint.X;
            Easing.Y2 = newPoint.Y;
        }

        public void UpdateControlPoint1((float X, float Y) vector)
        {
            var newPoint = ToEasingControlPoint((-vector.X, -vector.Y), P1, 0);

            Easing.X1 = newPoint.X;
            Easing.Y1 = newPoint.Y;
        }

        public void UpdateControlPoint2((float X, float Y) vector)
        {
            var newPoint = ToEasingControlPoint((-vector.X, -vector.Y), P2, 1);

            Easing.X2 = newPoint.X;
            Easing.Y2 = newPoint.Y;
        }

        // Places a handle at anchor + vector (X in seconds, Y in value units) and normalizes it into this
        // segment's easing space. A degenerate segment makes the division non-finite, so the coordinate falls
        // back to the linear easing's value for that control point.
        private (float X, float Y) ToEasingControlPoint(
            (float X, float Y) vector, (float X, float Y) anchor, float fallback)
        {
            var newPoint = (X: vector.X + anchor.X, Y: vector.Y + anchor.Y);

            newPoint.X = Math.Clamp(newPoint.X / Width, 0, 1);
            if (Decrease)
            {
                newPoint.Y = 1 - (newPoint.Y / Height);
            }
            else
            {
                newPoint.Y = newPoint.Y / Height;
            }

            if (!double.IsFinite(newPoint.X)) newPoint.X = fallback;
            if (!double.IsFinite(newPoint.Y)) newPoint.Y = fallback;

            return newPoint;
        }

        // X1 > X2になる場合調整を行う
        public void PostProcess()
        {
            if (Easing.X1 > Easing.X2)
            {
                // X1が0.5より大きい場合、方向ベクトルを維持したまま短くする
                if (Easing.X1 > 0.5f)
                {
                    float deltaX = Easing.X1 - 0.5f;
                    float deltaY = (Easing.Y1 - (Decrease ? 1 : 0)) * (deltaX / (Easing.X1 - 0));
                    Easing.X1 = 0.5f;
                    Easing.Y1 -= deltaY;
                }

                if (Easing.X2 < 0.5f) // X2が0.5未満の場合、方向ベクトルを維持したまま短くする
                {
                    float deltaX = 0.5f - Easing.X2;
                    float deltaY = (Easing.Y2 - (Decrease ? 0 : 1)) * (deltaX / (1 - Easing.X2));
                    Easing.X2 = 0.5f;
                    Easing.Y2 -= deltaY;
                }
            }
        }
    }

    // Weakly keyed, so that a package's value type does not outlive the package's unload.
    private static readonly ConditionalWeakTable<Type, MethodInfo?> s_cachedRemoveGenericMethods = new();
    private static readonly ConditionalWeakTable<Type, MethodInfo?> s_cachedMoveGenericMethods = new();

    public static void Remove(IKeyFrameAnimation animation, int index)
    {
        var method = GetNumericGenericMethod(
            s_cachedRemoveGenericMethods, animation.ValueType, nameof(RemoveGeneric));
        if (method.HasValue)
        {
            method.Value.Invoke(null, [animation, index]);
        }
        else
        {
            animation.KeyFrames.RemoveAt(index);
        }
    }

    public static void Move(
        IKeyFrameAnimation animation, IKeyFrame keyFrame, MediaTime keyTime)
    {
        var method = GetNumericGenericMethod(
            s_cachedMoveGenericMethods, animation.ValueType, nameof(MoveGeneric));
        if (method.HasValue)
        {
            method.Value.Invoke(null, [animation, keyFrame, keyTime]);
        }
        else
        {
            keyFrame.KeyTime.Value = keyTime;
        }
    }

    // Resolves the INumber<T> instantiation of a generic helper once per value type. A non-numeric type
    // caches an empty result, so later calls go straight to the non-spline fallback.
    private static Optional<MethodInfo> GetNumericGenericMethod(
        ConditionalWeakTable<Type, MethodInfo?> cache, Type type, string name)
    {
        if (!cache.TryGetValue(type, out MethodInfo? method))
        {
            cache.AddOrUpdate(type, null);
            Type[] interfaces = type.GetInterfaces();
            if (type.IsValueType &&
                interfaces.Any(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(INumber<>)))
            {
                Type methodType = typeof(SplineEasingHelper);
                var methodInfo = methodType.GetMethod(name, BindingFlags.Public | BindingFlags.Static);
                if (methodInfo != null)
                {
                    var genericMethod = methodInfo.MakeGenericMethod(type);
                    cache.AddOrUpdate(type, method = genericMethod);
                }
            }
        }

        return method is null ? default(Optional<MethodInfo>) : method;
    }

    public static void RemoveGeneric<T>(KeyFrameAnimation<T> animation, int index)
        where T : struct, INumber<T>
    {
        // 削除するキーフレームの一つ前と後のキーフレームを取得
        if (index >= animation.KeyFrames.Count)
            return;

        if (0 <= index - 1 && index + 1 < animation.KeyFrames.Count
                           && animation.KeyFrames[index + 1] is KeyFrame<T> { Easing.Value: SplineEasing } nextKeyFrame
                           && animation.KeyFrames[index - 1] is KeyFrame<T>
                           {
                               Easing.Value: SplineEasing prevSplineEasing
                           } prevKeyFrame)
        {
            nextKeyFrame.Easing.Value = new SplineEasing();
            var nextSplineEasing = (SplineEasing)nextKeyFrame.Easing.Value;
            var nextInfo = new InterpolationInfo<T>(nextSplineEasing, nextKeyFrame, prevKeyFrame);

            if (0 <= index - 2
                && animation.KeyFrames[index - 2] is KeyFrame<T> prevPrevKeyFrame)
            {
                var prevInfo = new InterpolationInfo<T>(prevSplineEasing, prevKeyFrame, prevPrevKeyFrame);
                nextInfo.MakeControlPoint1Symmetry(prevInfo);
            }

            if (index + 2 < animation.KeyFrames.Count && animation.KeyFrames[index + 2] is KeyFrame<T>
                {
                    Easing.Value: SplineEasing nextNextSplineEasing
                } nextNextKeyFrame)
            {
                var nextNextInfo = new InterpolationInfo<T>(nextNextSplineEasing, nextNextKeyFrame, nextKeyFrame);
                nextInfo.MakeControlPoint2Symmetry(nextNextInfo);
            }

            nextInfo.PostProcess();
        }

        animation.KeyFrames.RemoveAt(index);
    }


    public static void MoveGeneric<T>(
        KeyFrameAnimation<T> animation, KeyFrame<T> keyFrame, MediaTime keyTime)
        where T : struct, INumber<T>
    {
        int oldIndex = animation.KeyFrames.IndexOf(keyFrame);

        var oldNextKeyFrame = oldIndex + 1 < animation.KeyFrames.Count
            ? (KeyFrame<T>)animation.KeyFrames[oldIndex + 1]
            : null;
        var oldPrevKeyFrame = 0 <= oldIndex - 1 ? (KeyFrame<T>)animation.KeyFrames[oldIndex - 1] : null;
        var oldNextInfo = oldNextKeyFrame?.Easing.Value is SplineEasing oldNextEasing
            ? new InterpolationInfo<T>(oldNextEasing, oldNextKeyFrame, keyFrame)
            : null;
        var currentInfo = keyFrame.Easing.Value is SplineEasing currentEasing && oldPrevKeyFrame != null
            ? new InterpolationInfo<T>(currentEasing, keyFrame, oldPrevKeyFrame)
            : null;
        var oldNextCPV1 = oldNextInfo?.ControlPoint1Vector();
        var oldNextCPV2 = oldNextInfo?.ControlPoint2Vector();
        var currentCPV1 = currentInfo?.ControlPoint1Vector();
        var currentCPV2 = currentInfo?.ControlPoint2Vector();

        var newIndex = animation.KeyFrames.IndexAtOrCount(keyTime);
        // ここで移動前後で区間が変わらないことを確認

        if (oldPrevKeyFrame?.KeyTime.Value < keyTime && oldNextKeyFrame?.KeyTime.Value > keyTime)
        {
            keyFrame.KeyTime.Value = keyTime;

            oldNextInfo?.Update(oldNextKeyFrame, keyFrame);
            currentInfo?.Update(keyFrame, oldPrevKeyFrame);

            if (oldNextCPV1.HasValue) oldNextInfo?.UpdateControlPoint1(oldNextCPV1.Value);
            if (oldNextCPV2.HasValue) oldNextInfo?.UpdateControlPoint2(oldNextCPV2.Value);
            if (currentCPV1.HasValue) currentInfo?.UpdateControlPoint1(currentCPV1.Value);
            if (currentCPV2.HasValue) currentInfo?.UpdateControlPoint2(currentCPV2.Value);
        }
        else
        {
            var newNextKeyFrame = newIndex < animation.KeyFrames.Count
                ? (KeyFrame<T>)animation.KeyFrames[newIndex]
                : null;
            var newPrevKeyFrame = 0 <= newIndex - 1
                ? (KeyFrame<T>)animation.KeyFrames[newIndex - 1]
                : null;
            var newNextInfo = newNextKeyFrame?.Easing.Value is SplineEasing newNextEasing && newPrevKeyFrame != null
                ? new InterpolationInfo<T>(newNextEasing, newNextKeyFrame, newPrevKeyFrame)
                : null;

            var newNextCPV1 = newNextInfo?.ControlPoint1Vector();
            var newNextCPV2 = newNextInfo?.ControlPoint2Vector();

            keyFrame.KeyTime.Value = keyTime;

            if (oldPrevKeyFrame != null)
                oldNextInfo?.Update(oldNextKeyFrame!, oldPrevKeyFrame);
            newNextInfo?.Update(newNextKeyFrame!, keyFrame);
            if (newPrevKeyFrame != null)
                currentInfo?.Update(keyFrame, newPrevKeyFrame);

            if (oldNextCPV2.HasValue && oldPrevKeyFrame != null)
                oldNextInfo?.UpdateControlPoint2(oldNextCPV2.Value);
            if (currentCPV1.HasValue && oldPrevKeyFrame != null)
                oldNextInfo?.UpdateControlPoint1(currentCPV1.Value);
            if (newNextCPV2.HasValue)
                newNextInfo?.UpdateControlPoint2(newNextCPV2.Value);
            if (oldNextCPV1.HasValue)
                newNextInfo?.UpdateControlPoint1(oldNextCPV1.Value);
            if (currentCPV2.HasValue && newPrevKeyFrame != null)
                currentInfo?.UpdateControlPoint2(currentCPV2.Value);
            if (newNextCPV1.HasValue && newPrevKeyFrame != null)
                currentInfo?.UpdateControlPoint1(newNextCPV1.Value);
        }
    }
}
