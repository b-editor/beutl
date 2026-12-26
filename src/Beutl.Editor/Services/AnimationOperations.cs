using System.Collections.Immutable;
using System.Collections.Specialized;
using System.Reactive;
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
    private static readonly MethodInfo s_insertKeyFrame = typeof(AnimationOperations)
        .GetMethods()
        .Single(m => m.Name == nameof(InsertKeyFrame) && m.IsGenericMethodDefinition);
    private static readonly MethodInfo s_getEditingValue = typeof(AnimationOperations)
        .GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
        .Single(m => m.Name == nameof(GetEditingValue) && m.IsGenericMethodDefinition);

    private static MediaTime ConvertKeyTime(
        IKeyFrameAnimation animation,
        MediaTime globalkeyTime,
        ILogger logger,
        EngineObject? fallbackOwner = null,
        Scene? fallbackScene = null
    )
    {
        Scene? scene = FindScene(animation, fallbackOwner, fallbackScene);
        logger.LogInformation("Converting key time {GlobalKeyTime}", globalkeyTime);
        return ConvertKeyTime(animation, globalkeyTime, scene, fallbackOwner);
    }

    // The scene whose frames an animation's keyframes go on. fallbackScene stands in for one the animation has no path
    // to, as for an editor of a copy that belongs to no scene.
    private static Scene? FindScene(IKeyFrameAnimation animation, EngineObject? fallbackOwner, Scene? fallbackScene) =>
        animation.FindHierarchicalParent<Scene>() ?? fallbackOwner?.FindHierarchicalParent<Scene>() ?? fallbackScene;

    // The animation's key time at a time on the timeline, rounded to the frames of the scene.
    internal static MediaTime ConvertKeyTime(
        IKeyFrameAnimation animation,
        MediaTime globalkeyTime,
        Scene? scene,
        EngineObject? fallbackOwner = null
    ) =>
        (globalkeyTime - GetTimeOrigin(animation, fallbackOwner)).RoundToFrame(
            scene.GetFrameRate(),
            MidpointRounding.AwayFromZero
        );

    internal static MediaTime GetTimeOrigin(IKeyFrameAnimation animation, EngineObject? fallbackOwner = null) =>
        animation.HierarchicalParent == null && !animation.UseGlobalClock.Value
            ? fallbackOwner?.Start ?? MediaTime.Zero
            : animation.ToScene(MediaTime.Zero);

    internal static IObservable<MediaTime> ObserveTimeOrigin(
        IKeyFrameAnimation animation,
        EngineObject? fallbackOwner = null
    ) =>
        ObserveTimeRange(animation, fallbackOwner)
            .CombineLatest(animation.UseGlobalClock.GetObservable())
            .Select(_ => GetTimeOrigin(animation, fallbackOwner))
            .DistinctUntilChanged();

    // The time on the timeline of the object whose property the animation belongs to, now and whenever it changes.
    internal static IObservable<TimeRange> ObserveTimeRange(
        IPropertyAnimation animation,
        EngineObject? fallbackOwner = null
    ) =>
        Observable
            .FromEventPattern<HierarchyAttachmentEventArgs>(
                h => animation.AttachedToHierarchy += h,
                h => animation.AttachedToHierarchy -= h
            )
            .Merge(
                Observable.FromEventPattern<HierarchyAttachmentEventArgs>(
                    h => animation.DetachedFromHierarchy += h,
                    h => animation.DetachedFromHierarchy -= h
                )
            )
            .Select(_ => 0)
            .StartWith(0)
            .Select(_ =>
                GetOwner(animation, fallbackOwner)?.TimeRange.GetObservable()
                ?? Observable.ReturnThenNever(default(TimeRange))
            )
            .Switch();

    private static EngineObject? GetOwner(IPropertyAnimation animation, EngineObject? fallbackOwner) =>
        animation.FindHierarchicalParent<EngineObject>() ?? fallbackOwner;

    // The keyframe that an edit made with the playhead at time changes: the one on that frame. An edit with none there adds
    // one, so this is null, unless the playhead is outside the time of the object the animation belongs to. A keyframe added
    // there would show nowhere, so the edit changes the nearest one instead: the first before that time, the last after it.
    // A type with nothing in between, such as an enum, has the value of the next keyframe all the way to it, so that is the one
    // to change: one added here would rule the time before the playhead, and not the time after it.
    internal static IKeyFrame? FindEditingKeyFrame(
        IKeyFrameAnimation animation,
        MediaTime time,
        Scene? scene,
        EngineObject? fallbackOwner = null
    )
    {
        IListProperty<IKeyFrame> keyFrames = animation.KeyFrames;
        if (keyFrames.Count == 0)
            return null;

        MediaTime keyTime = ConvertKeyTime(animation, time, scene, fallbackOwner);
        if (keyFrames.FindKeyFrameOnFrame(keyTime, scene.GetFrameRate()) is { } onFrame)
            return onFrame;

        if (!AnimatorRegistry.HasAnimator(animation.ValueType))
        {
            // Up to a keyframe without a value, the one before it holds.
            (IKeyFrame? previous, IKeyFrame? next) = keyFrames.GetPreviousAndNextKeyFrame(keyTime);
            return next is { Value: not null } ? next : previous ?? next;
        }

        // An object with no time of its own, such as the one that holds the value of a scene's input, is there at any time.
        TimeRange range = GetOwner(animation, fallbackOwner)?.TimeRange.Value ?? default;
        if (range.IsEmpty || range.Contains(time))
            return null;
        return time < range.Start ? keyFrames[0] : keyFrames[^1];
    }

    // The value an editor shows of a property that animation animates, with the playhead at time: that of the keyframe an
    // edit changes, or what the keyframes make at the frame where an edit adds one. Separated components each go by their
    // own keyframes.
    internal static T GetEditingValue<T>(
        IPropertyAnimation animation,
        MediaTime time,
        Scene? scene,
        EngineObject? fallbackOwner = null
    )
    {
        if (animation is IComponentKeyFrames<T> components)
        {
            return components.GetEditingValue(
                time,
                keyFrames => ConvertKeyTime(keyFrames, time, scene, fallbackOwner),
                keyFrames => FindEditingKeyFrame(keyFrames, time, scene, fallbackOwner)
            );
        }

        var typed = (KeyFrameAnimation<T>)animation;
        return FindEditingKeyFrame(typed, time, scene, fallbackOwner) is KeyFrame<T> keyFrame
            ? keyFrame.Value.Value!
            : typed.Interpolate(ConvertKeyTime(typed, time, scene, fallbackOwner))!;
    }

    // GetEditingValue<T> for an animation whose value type is known only at run time.
    internal static object? GetEditingValue(
        IPropertyAnimation animation,
        MediaTime time,
        Scene? scene,
        EngineObject? fallbackOwner = null
    ) =>
        s_getEditingValue
            .MakeGenericMethod(animation.ValueType)
            .Invoke(null, BindingFlags.DoNotWrapExceptions, null, [animation, time, scene, fallbackOwner], null);

    // Writes value to the keyframe an edit made with the playhead at time changes, or to one it adds, which added then
    // holds. Separated components are written each on its own, and only those that value changes.
    internal static void SetEditingValue<T>(
        IPropertyAnimation animation,
        T value,
        MediaTime time,
        AddedKeyFrames added,
        ILogger logger,
        Scene? scene,
        EngineObject? fallbackOwner = null
    )
    {
        T shown = GetEditingValue<T>(animation, time, scene, fallbackOwner);
        if (animation is IComponentKeyFrames<T> components)
        {
            components.SetValue(value, shown, Pick);
        }
        else if (
            !EqualityComparer<T>.Default.Equals(value, shown)
            && Pick((IKeyFrameAnimation)animation) is KeyFrame<T> keyFrame
        )
        {
            keyFrame.Value.Value = value;
        }

        IKeyFrame? Pick(IKeyFrameAnimation keyFrames) =>
            FindEditingKeyFrame(keyFrames, time, scene, fallbackOwner)
            ?? added.Add(keyFrames, time, logger, scene, fallbackOwner);
    }

    // Emits now and after each change of what the animation makes. Adding or removing a keyframe raises no Edited, and
    // moving a control point of an easing edits neither its keyframe nor the animation.
    internal static IObservable<Unit> ObserveChanges(IPropertyAnimation animation) =>
        Observable.Create<Unit>(observer => new AnimationWatch(animation, observer));

    // Emits now and after each change of what property makes, by its own edits or by its animation's.
    internal static IObservable<Unit> ObserveChanges(IProperty property) =>
        Observable
            .FromEventPattern(h => property.Edited += h, h => property.Edited -= h)
            .Select(_ => Unit.Default)
            .StartWith(Unit.Default)
            .Publish(edits =>
                edits.Merge(
                    edits
                        .Select(_ => property.GetPropertyAnimation())
                        .DistinctUntilChanged()
                        .Select(animation =>
                            animation is null ? Observable.Empty<Unit>() : ObserveChanges(animation).Skip(1)
                        )
                        .Switch()
                )
            );

    // What a drag on the preview edits: the keyframe on the playhead's frame, else the two around it, which it moves by
    // the same amount.
    internal static (KeyFrame<T>? Previous, KeyFrame<T>? Next) FindKeyFramePair<T>(
        KeyFrameAnimation<T> animation,
        MediaTime time,
        Rational rate
    )
    {
        MediaTime keyTime = animation.ToLocal(time).RoundToFrame(rate, MidpointRounding.AwayFromZero);
        if (animation.KeyFrames.FindKeyFrameOnFrame(keyTime, rate) is KeyFrame<T> atFrame)
            return (atFrame, null);

        (IKeyFrame? previous, IKeyFrame? next) = animation.KeyFrames.GetPreviousAndNextKeyFrame(keyTime);
        return (previous as KeyFrame<T>, next as KeyFrame<T>);
    }

    // InsertKeyFrame<T> for an animation whose value type is known only at run time.
    public static IKeyFrame? InsertKeyFrame(
        IKeyFrameAnimation animation,
        Easing? easing,
        MediaTime keyTime,
        ILogger logger,
        EngineObject? fallbackOwner = null,
        Scene? fallbackScene = null
    )
    {
        return (IKeyFrame?)
            s_insertKeyFrame
                .MakeGenericMethod(animation.ValueType)
                .Invoke(
                    null,
                    BindingFlags.DoNotWrapExceptions,
                    null,
                    [animation, easing, keyTime, logger, fallbackOwner, fallbackScene],
                    null
                );
    }

    public static KeyFrame<T>? InsertKeyFrame<T>(
        KeyFrameAnimation<T> animation,
        Easing? easing,
        MediaTime keyTime,
        ILogger logger,
        EngineObject? fallbackOwner = null,
        Scene? fallbackScene = null
    )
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
            if (
                defaultEasing
                && nextIKeyFrame is KeyFrame<T> nextKeyFrame
                && prevIKeyFrame is KeyFrame<T> prevKeyFrame
                && nextKeyFrame.Easing.Value is SplineEasing existingEasing
            )
            {
                var duration = nextKeyFrame.KeyTime.Value - prevKeyFrame.KeyTime.Value;
                float t = (float)((double)(keyTime - prevKeyFrame.KeyTime.Value).Flicks / duration.Flicks);
                (easing, SplineEasing right) = SplineEasingHelper.SplitByT(existingEasing, t);
                split = (nextKeyFrame, right);
            }
            else if (
                defaultEasing
                && prevIKeyFrame is not null
                && nextIKeyFrame?.Easing.Value is { } whole and not LinearEasing
            )
            {
                // Another easing cannot be cut in two, but both parts can move as the whole did. What holds goes on to hold.
                easing = whole.Copy();
            }
            else
            {
                easing ??= new SplineEasing();
            }

            createdKeyFrame = new KeyFrame<T>
            {
                Value = { Value = animation.Interpolate(keyTime) },
                Easing = { Value = easing },
                KeyTime = { Value = keyTime },
            };

            animation.KeyFrames.Add(createdKeyFrame, out _);
            if (split is { } s)
                s.Next.Easing.Value = s.Right;
        }

        return createdKeyFrame;
    }

    // The keyframe at keyTime, or null when there is none.
    internal static IKeyFrame? FindKeyFrame(
        IKeyFrameAnimation animation,
        MediaTime keyTime,
        ILogger logger,
        EngineObject? fallbackOwner = null,
        Scene? fallbackScene = null
    )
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

    private sealed class AnimationWatch : IDisposable
    {
        private readonly IPropertyAnimation _animation;
        private readonly IObserver<Unit> _observer;
        private readonly HashSet<IKeyFrameAnimation> _tracks = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<Easing> _easings = new(ReferenceEqualityComparer.Instance);

        public AnimationWatch(IPropertyAnimation animation, IObserver<Unit> observer)
        {
            _animation = animation;
            _observer = observer;
            _animation.Edited += OnEdited;
            Update();
        }

        public void Dispose()
        {
            _animation.Edited -= OnEdited;
            Follow(_tracks, [], Watch, Unwatch);
            Follow(_easings, [], Watch, Unwatch);
        }

        // An edit can put other keyframes on a separated component and another easing on a keyframe.
        private void Update()
        {
            IKeyFrameAnimation[] tracks = _animation is IComponentAnimation components
                ?
                [
                    .. components
                        .Components.Select(component => component.GetKeyFrameAnimation())
                        .OfType<IKeyFrameAnimation>(),
                ]
                : [(IKeyFrameAnimation)_animation];
            Follow(_tracks, tracks, Watch, Unwatch);
            Follow(
                _easings,
                tracks
                    .SelectMany(track => track.KeyFrames)
                    .Select(keyFrame => keyFrame.Easing.Value)
                    .Where(easing => easing.ParameterNames.Count > 0),
                Watch,
                Unwatch
            );
            _observer.OnNext(Unit.Default);
        }

        private static void Follow<T>(HashSet<T> followed, IEnumerable<T> items, Action<T> watch, Action<T> unwatch)
            where T : class
        {
            var current = new HashSet<T>(items, ReferenceEqualityComparer.Instance);
            foreach (T item in followed.Where(item => !current.Contains(item)).ToArray())
            {
                unwatch(item);
                followed.Remove(item);
            }

            foreach (T item in current)
            {
                if (followed.Add(item))
                    watch(item);
            }
        }

        private void Watch(IKeyFrameAnimation track) => track.KeyFrames.CollectionChanged += OnKeyFramesChanged;

        private void Unwatch(IKeyFrameAnimation track) => track.KeyFrames.CollectionChanged -= OnKeyFramesChanged;

        private void Watch(Easing easing) => easing.Changed += OnEasingChanged;

        private void Unwatch(Easing easing) => easing.Changed -= OnEasingChanged;

        private void OnEdited(object? sender, EventArgs e) => Update();

        private void OnKeyFramesChanged(object? sender, NotifyCollectionChangedEventArgs e) => Update();

        private void OnEasingChanged(object? sender, EventArgs e) => _observer.OnNext(Unit.Default);
    }
}
