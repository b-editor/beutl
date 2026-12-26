using System.Runtime.CompilerServices;
using Beutl.Engine;
using Beutl.Media;

namespace Beutl.Animation;

public sealed class AnimationSampler
{
    // An expression runs a script, far too slow to evaluate for every sample, so it is evaluated on a grid of this
    // many flicks, 100 times a second whatever the sample rate, and interpolated in between.
    private const long ExpressionInterval = MediaTime.FlicksPerSecond / 100;

    internal MediaTime PreviewStartDelta { get; init; }

    internal MediaTime PreviewDurationDelta { get; init; }

    // Whether property changes over time, through keyframes or an expression, so that a node samples it.
    internal static bool IsAnimated(IProperty property)
        => property is IExpressionProperty { HasExpression: true } || property.GetKeyFrameAnimation() is not null;

    internal static bool RequiresPreviewResampling(IProperty property, bool? keyFrameGlobalClock)
        => property is IExpressionProperty { HasExpression: true }
            || keyFrameGlobalClock is { } clock
                && property.GetKeyFrameAnimation() is { KeyFrames.Count: > 0 } animation
                && animation.UseGlobalClock.Value == clock;

    public void SampleBuffer<T>(
        IProperty<T> property,
        TimeRange range,
        int sampleRate,
        Span<T> output)
        where T : struct
    {
        ArgumentNullException.ThrowIfNull(property);

        if (property is IExpressionProperty<T> { HasExpression: true } expressionProperty)
        {
            // An expression is evaluated at the global time, as keyframes are below.
            SampleExpression(expressionProperty, GetAbsoluteOwnerStart(property) + range.Start, sampleRate, output);
            return;
        }

        var animation = property.GetPropertyAnimation();
        if (animation is KeyFrameAnimation<T> keyFrameAnimation)
        {
            SampleKeyFrameAnimation(keyFrameAnimation, property, range, sampleRate, output);
        }
        else if (animation is IPropertyAnimation<T> propertyAnimation)
        {
            // 音声グラフでは ClipNode で時刻が要素ローカルに変換されているため、
            // GetAnimatedValue が期待するグローバル時刻へ戻すために owner.TimeRange.Start を加算する。
            // (UseGlobalClock=false なら GetAnimatedValue が再度引き、結果としてローカルで補間される)
            var ownerStart = animation is IKeyFrameAnimation { UseGlobalClock.Value: true }
                ? GetAbsoluteOwnerStart(property)
                : GetOwnerStart(property);
            for (int i = 0; i < output.Length; i++)
            {
                output[i] = propertyAnimation.EvaluateAt(
                    ownerStart + range.Start + MediaTime.FromSeconds(i / (double)sampleRate));
            }
        }
        else
        {
            output.Fill(property.Value);
        }
    }

    private void SampleKeyFrameAnimation<T>(
        KeyFrameAnimation<T> animation,
        IProperty<T> property,
        TimeRange range,
        int sampleRate,
        Span<T> output)
        where T : struct
    {
        if (output.IsEmpty)
            return;

        var keyFrames = animation.KeyFrames;
        int count = keyFrames.Count;
        if (count == 0)
        {
            output.Fill(KeyFrame<T>.s_animator.DefaultValue()!);
            return;
        }

        MediaTime ownerStart = animation.UseGlobalClock.Value
            ? GetAbsoluteOwnerStart(property)
            : GetOwnerStart(property);
        MediaTime baseLocalTime = animation.ToLocal(ownerStart + range.Start);
        double invSampleRate = 1.0 / sampleRate;

        int nextIdx = keyFrames.IndexAtOrCount(baseLocalTime);
        if (nextIdx >= count)
        {
            T tailValue = keyFrames[count - 1] is KeyFrame<T> lastKf
                ? lastKf.Value.Value!
                : KeyFrame<T>.s_animator.DefaultValue()!;
            output.Fill(tailValue);
            return;
        }

        bool isCustomInterpolator = animation.HierarchicalParent is IComponentInterpolator<T>;
        bool isBuiltinFloatAnimator = !isCustomInterpolator
            && typeof(T) == typeof(float)
            && KeyFrame<T>.s_animator is Animators.FloatAnimator;
        int bracketIdx = -1;
        MediaTime prevTime = default;
        MediaTime nextTime = default;
        double invDuration = 0;
        T prevValue = default;
        T nextValue = default;
        bool hasNextTyped = false;
        bool isConstantSegment = false;
        Easings.Easing? easing = null;

        for (int i = 0; i < output.Length; i++)
        {
            MediaTime localTime = baseLocalTime + MediaTime.FromSeconds(i * invSampleRate);
            while (nextIdx < count && localTime > keyFrames[nextIdx].KeyTime.Value)
            {
                nextIdx++;
            }

            if (nextIdx >= count)
            {
                T tailValue = keyFrames[count - 1] is KeyFrame<T> lastKf
                    ? lastKf.Value.Value!
                    : KeyFrame<T>.s_animator.DefaultValue()!;
                output[i..].Fill(tailValue);
                return;
            }

            if (bracketIdx != nextIdx)
            {
                bracketIdx = nextIdx;
                IKeyFrame? prev = nextIdx > 0 ? keyFrames[nextIdx - 1] : null;
                IKeyFrame next = keyFrames[nextIdx];
                if (next is KeyFrame<T> next2)
                {
                    hasNextTyped = true;
                    nextValue = next2.Value.Value!;
                    prevValue = prev is KeyFrame<T> prev2 ? prev2.Value.Value! : nextValue;
                    prevTime = prev?.KeyTime.Value ?? MediaTime.Zero;
                    nextTime = next.KeyTime.Value;
                    long spanFlicks = (nextTime - prevTime).Flicks;
                    invDuration = spanFlicks != 0 ? 1.0 / spanFlicks : 0;
                    easing = next.Easing.Value;
                    isConstantSegment = spanFlicks == 0
                        || (isBuiltinFloatAnimator && EqualityComparer<T>.Default.Equals(prevValue, nextValue));
                }
                else
                {
                    hasNextTyped = false;
                    prevValue = prev is KeyFrame<T> prev2
                        ? prev2.Value.Value!
                        : KeyFrame<T>.s_animator.DefaultValue()!;
                    nextTime = next.KeyTime.Value;
                    isConstantSegment = true;
                }
            }

            if (!hasNextTyped)
            {
                output[i] = prevValue;
                continue;
            }

            if (isConstantSegment)
            {
                // Fill the contiguous portion of this chunk that stays within the same constant bracket.
                int j = i + 1;
                if (j < output.Length
                    && baseLocalTime + MediaTime.FromSeconds((output.Length - 1) * invSampleRate) <= nextTime)
                {
                    output[i..].Fill(nextValue);
                    return;
                }

                output[i] = nextValue;
                continue;
            }

            float progress = (float)((localTime - prevTime).Flicks * invDuration);
            float ease = easing!.Ease(progress);
            if (isBuiltinFloatAnimator)
            {
                float p = Unsafe.As<T, float>(ref prevValue);
                float n = Unsafe.As<T, float>(ref nextValue);
                float interpolated = ((n - p) * ease) + p;
                output[i] = Unsafe.As<float, T>(ref interpolated);
            }
            else
            {
                output[i] = animation.InterpolateValues(ease, prevValue, nextValue, prevTime, nextTime, localTime);
            }
        }
    }

    // One value, for a node that holds it for a frame: an expression is evaluated at time itself, not on the grid.
    internal T SampleAt<T>(IProperty<T> property, MediaTime time, int sampleRate)
        where T : struct
    {
        if (property is IExpressionProperty<T> { HasExpression: true } expressionProperty)
            return EvaluateExpression(expressionProperty, GetAbsoluteOwnerStart(property) + time);

        T value = default;
        SampleBuffer(property, new TimeRange(time, MediaTime.Zero), sampleRate, new Span<T>(ref value));
        return value;
    }

    internal static MediaTime GetOwnerStart(IProperty property)
        => (property.GetOwnerObject() as EngineObject)?.TimeRange.Value.Start ?? MediaTime.Zero;

    internal MediaTime GetAbsoluteOwnerStart(IProperty property) => GetOwnerStart(property) + PreviewStartDelta;

    private void SampleExpression<T>(
        IExpressionProperty<T> property, MediaTime start, int sampleRate, Span<T> output)
        where T : struct
    {
        double flicksPerSample = (double)MediaTime.FlicksPerSecond / sampleRate;
        long cell = long.MinValue;
        T from = default;
        T to = default;
        for (int i = 0; i < output.Length; i++)
        {
            double time = start.Flicks + i * flicksPerSample;
            long index = (long)Math.Floor(time / ExpressionInterval);
            if (index != cell)
            {
                from = index == cell + 1 ? to : EvaluateExpression(property, new MediaTime(index * ExpressionInterval));
                to = EvaluateExpression(property, new MediaTime((index + 1) * ExpressionInterval));
                cell = index;
            }

            output[i] = Interpolate(from, to, (time - (double)index * ExpressionInterval) / ExpressionInterval);
        }
    }

    internal T EvaluateExpression<T>(IExpressionProperty<T> property, MediaTime time)
        where T : struct
    {
        (CoreObject Owner, MediaTime Start, MediaTime Duration)? preview = null;
        if ((PreviewStartDelta != MediaTime.Zero || PreviewDurationDelta != MediaTime.Zero)
            && property.GetOwnerObject() is EngineObject owner)
        {
            preview = (owner, owner.Start + PreviewStartDelta, owner.Duration + PreviewDurationDelta);
        }

        return property.Evaluate(new EvaluationContext(time) { PreviewTimeRange = preview });
    }

    // Linear for a float, which is what the audio graph samples; any other value holds until the next grid point.
    private static T Interpolate<T>(T from, T to, double fraction)
        where T : struct
    {
        if (typeof(T) != typeof(float))
            return from;

        float a = Unsafe.As<T, float>(ref from);
        float b = Unsafe.As<T, float>(ref to);
        float value = (float)(a + (b - a) * fraction);
        return Unsafe.As<float, T>(ref value);
    }
}
