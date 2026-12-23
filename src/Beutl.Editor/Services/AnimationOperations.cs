using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Reflection;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Engine;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Reactive;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Services;

internal static class AnimationOperations
{
    private static readonly MethodInfo s_insertKeyFrame = typeof(AnimationOperations).GetMethods()
        .Single(m => m.Name == nameof(InsertKeyFrame) && m.IsGenericMethodDefinition);

    private static MediaTime ConvertKeyTime(IKeyFrameAnimation animation, MediaTime globalkeyTime, ILogger logger,
        EngineObject? fallbackOwner = null, Scene? fallbackScene = null)
    {
        Scene? scene = FindScene(animation, fallbackOwner, fallbackScene);
        logger.LogInformation("Converting key time {GlobalKeyTime}", globalkeyTime);
        return ConvertKeyTime(animation, globalkeyTime, scene, fallbackOwner);
    }

    // The scene whose frames an animation's keyframes go on. fallbackScene stands in for one the animation has no path
    // to, as for an editor of a copy that belongs to no scene.
    private static Scene? FindScene(IKeyFrameAnimation animation, EngineObject? fallbackOwner, Scene? fallbackScene)
        => animation.FindHierarchicalParent<Scene>() ?? fallbackOwner?.FindHierarchicalParent<Scene>() ?? fallbackScene;

    // The animation's key time at a time on the timeline, rounded to the frames of the scene.
    internal static MediaTime ConvertKeyTime(IKeyFrameAnimation animation, MediaTime globalkeyTime, Scene? scene,
        EngineObject? fallbackOwner = null)
        => (globalkeyTime - GetTimeOrigin(animation, fallbackOwner)).RoundToFrame(scene.GetFrameRate(), MidpointRounding.AwayFromZero);

    internal static MediaTime GetTimeOrigin(IKeyFrameAnimation animation, EngineObject? fallbackOwner = null)
        => animation.HierarchicalParent == null && !animation.UseGlobalClock.Value
            ? fallbackOwner?.Start ?? MediaTime.Zero
            : animation.ToScene(MediaTime.Zero);

    internal static IObservable<MediaTime> ObserveTimeOrigin(IKeyFrameAnimation animation, EngineObject? fallbackOwner = null)
        => Observable.FromEventPattern<HierarchyAttachmentEventArgs>(
                h => animation.AttachedToHierarchy += h, h => animation.AttachedToHierarchy -= h)
            .Merge(Observable.FromEventPattern<HierarchyAttachmentEventArgs>(
                h => animation.DetachedFromHierarchy += h, h => animation.DetachedFromHierarchy -= h))
            .Select(_ => 0)
            .StartWith(0)
            .Select(_ => (animation.FindHierarchicalParent<EngineObject>() ?? fallbackOwner)?.TimeRange.GetObservable()
                ?? Observable.ReturnThenNever(default(TimeRange)))
            .Switch()
            .CombineLatest(animation.UseGlobalClock.GetObservable())
            .Select(_ => GetTimeOrigin(animation, fallbackOwner))
            .DistinctUntilChanged();

    // The keyframe a property editor edits with the playhead at time: the one on that frame, else the next one, else the
    // last, as the editor's keyframe index points it.
    internal static IKeyFrame? FindEditingKeyFrame(IKeyFrameAnimation animation, MediaTime time, Rational rate)
    {
        IListProperty<IKeyFrame> keyFrames = animation.KeyFrames;
        if (keyFrames.Count == 0) return null;

        MediaTime keyTime = (time - GetTimeOrigin(animation)).RoundToFrame(rate, MidpointRounding.AwayFromZero);
        return keyFrames.FindKeyFrameOnFrame(keyTime, rate)
               ?? keyFrames[Math.Clamp(keyFrames.IndexAtOrCount(keyTime), 0, keyFrames.Count - 1)];
    }

    // What a drag on the preview edits: the keyframe on the playhead's frame, else the two around it, which it moves by
    // the same amount.
    internal static (KeyFrame<T>? Previous, KeyFrame<T>? Next) FindKeyFramePair<T>(
        KeyFrameAnimation<T> animation, MediaTime time, Rational rate)
    {
        MediaTime keyTime = animation.ToLocal(time).RoundToFrame(rate, MidpointRounding.AwayFromZero);
        if (animation.KeyFrames.FindKeyFrameOnFrame(keyTime, rate) is KeyFrame<T> atFrame)
            return (atFrame, null);

        (IKeyFrame? previous, IKeyFrame? next) = animation.KeyFrames.GetPreviousAndNextKeyFrame(keyTime);
        return (previous as KeyFrame<T>, next as KeyFrame<T>);
    }

    // InsertKeyFrame<T> for an animation whose value type is known only at run time.
    public static IKeyFrame? InsertKeyFrame(IKeyFrameAnimation animation, Easing? easing, MediaTime keyTime, ILogger logger,
        EngineObject? fallbackOwner = null, Scene? fallbackScene = null)
    {
        return (IKeyFrame?)s_insertKeyFrame.MakeGenericMethod(animation.ValueType)
            .Invoke(null, BindingFlags.DoNotWrapExceptions, null, [animation, easing, keyTime, logger, fallbackOwner, fallbackScene], null);
    }

    public static KeyFrame<T>? InsertKeyFrame<T>(KeyFrameAnimation<T> animation, Easing? easing, MediaTime keyTime, ILogger logger,
        EngineObject? fallbackOwner = null, Scene? fallbackScene = null)
    {
        logger.LogInformation("Inserting key frame at {KeyTime}", keyTime);
        bool defaultEasing = easing is null or SplineEasing { X1: 0, Y1: 0, X2: 1, Y2: 1 };
        KeyFrame<T>? createdKeyFrame = null;
        keyTime = ConvertKeyTime(animation, keyTime, logger, fallbackOwner, fallbackScene);

        Scene? scene = FindScene(animation, fallbackOwner, fallbackScene);
        if (animation.KeyFrames.FindKeyFrameOnFrame(keyTime, scene.GetFrameRate()) == null)
        {
            (IKeyFrame? prevIKeyFrame, IKeyFrame? nextIKeyFrame) = animation.GetPreviousAndNextKeyFrame(keyTime);

            (KeyFrame<T> Next, SplineEasing Right)? split = null;
            if (defaultEasing
                && nextIKeyFrame is KeyFrame<T> nextKeyFrame
                && prevIKeyFrame is KeyFrame<T> prevKeyFrame
                && nextKeyFrame.Easing.Value is SplineEasing existingEasing)
            {
                var duration = nextKeyFrame.KeyTime.Value - prevKeyFrame.KeyTime.Value;
                float t = (float)((double)(keyTime - prevKeyFrame.KeyTime.Value).Flicks / duration.Flicks);
                (easing, SplineEasing right) = SplineEasingHelper.SplitByT(existingEasing, t);
                split = (nextKeyFrame, right);
            }
            else
            {
                easing ??= new SplineEasing();
            }

            createdKeyFrame = new KeyFrame<T>
            {
                Value = { Value = animation.Interpolate(keyTime) },
                Easing = { Value = easing },
                KeyTime = { Value = keyTime }
            };

            animation.KeyFrames.Add(createdKeyFrame, out _);
            if (split is { } s)
                s.Next.Easing.Value = s.Right;
        }

        return createdKeyFrame;
    }

    // The keyframe at keyTime, or null when there is none.
    internal static IKeyFrame? FindKeyFrame(IKeyFrameAnimation animation, MediaTime keyTime, ILogger logger,
        EngineObject? fallbackOwner = null, Scene? fallbackScene = null)
    {
        keyTime = ConvertKeyTime(animation, keyTime, logger, fallbackOwner, fallbackScene);
        Scene? scene = FindScene(animation, fallbackOwner, fallbackScene);
        return animation.KeyFrames.FindKeyFrameOnFrame(keyTime, scene.GetFrameRate());
    }

    public static void RemoveKeyFrame(IKeyFrameAnimation animation, IKeyFrame keyframe, ILogger logger)
    {
        logger.LogInformation("Removing key frame at {KeyTime}", keyframe.KeyTime.Value);

        var index = animation.KeyFrames.IndexOf(keyframe);

        SplineEasingHelper.Remove(animation, index);
    }
}
