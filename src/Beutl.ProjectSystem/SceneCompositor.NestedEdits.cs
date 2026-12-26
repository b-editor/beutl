using Beutl.Composition;
using Beutl.Engine;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl;

public sealed partial class SceneCompositor
{
    private readonly OuterScene? _outer;
    private int _nestedEdits;

    /// <summary>
    /// Raised when a scene that an element of <see cref="Scene"/> shows was edited, directly or through further scenes.
    /// </summary>
    /// <remarks>
    /// The arguments are those of an edit of that element. <see cref="Scene.Edited"/> is not raised for it, as no object
    /// of this scene has changed. Only scenes that this compositor has evaluated report their edits. Like
    /// <see cref="Scene.Edited"/>, this can be raised on any thread.
    /// </remarks>
    internal event EventHandler<ElementEditedEventArgs>? NestedSceneEdited;

    // A former dynamic reference is no longer listening to edits of its source. Drop cached images that
    // may show it without treating the switch itself as an edit or scheduling another render.
    internal event EventHandler<ElementEditedEventArgs>? NestedFrameCacheInvalidated;

    // Moves with every edit that can change the sound, in this scene or in one nested in it.
    internal int PlaybackVersion
        => AudioEligibilityVersion + Volatile.Read(ref _audioPlaybackVersion) + Volatile.Read(ref _nestedEdits);

    // The compositor that draws this one's scene in its own, and the element there that shows it. Both are held weakly: a
    // resource that is finalized does not dispose its compositor, so the nested scene keeps that one, which must not keep
    // the outer compositor and its scene too.
    private sealed record OuterScene(WeakReference<SceneCompositor> Compositor, WeakReference<Element> Element);

    // FlowOwner is the object of the element that is being evaluated. A presenter there can show an obj of another
    // element, whose range does not tell when it is drawn. Without an element, as in a library thumbnail, there is no
    // preview to keep up to date.
    private static OuterScene? FindOuter(SceneCompositor? compositor, EngineObject obj, CompositionContext context)
    {
        if (compositor is null) return null;

        Element? element = context.FlowOwner?.FindHierarchicalParent<Element>() ?? obj.FindHierarchicalParent<Element>();
        return element is null ? null : new OuterScene(new(compositor), new(element));
    }

    // Two scenes can show each other, but an outer compositor is older than the ones it draws with, so this ends.
    private void NotifyOuter(bool affectsAudio)
    {
        if (_outer is { } outer
            && outer.Compositor.TryGetTarget(out SceneCompositor? compositor)
            && outer.Element.TryGetTarget(out Element? element))
        {
            compositor.OnNestedSceneEdited(element, affectsAudio);
        }
    }

    private void NotifyOuterAudio()
    {
        if (_outer is { } outer
            && outer.Compositor.TryGetTarget(out SceneCompositor? compositor))
        {
            compositor.OnNestedSceneAudioEdited();
        }
    }

    internal void InvalidateOuterFrameCache()
    {
        if (_outer is { } outer
            && outer.Compositor.TryGetTarget(out SceneCompositor? compositor)
            && outer.Element.TryGetTarget(out Element? element))
        {
            compositor.InvalidateOuterFrameCache();
            if (compositor.NestedFrameCacheInvalidated is { } handler)
                handler(compositor, compositor.GetNestedElementRanges(element));
        }
    }

    private void OnNestedSceneEdited(Element element, bool affectsAudio)
    {
        bool propagateAudio = affectsAudio || _audioEligibility?.HasAudioExpressions == true;
        if (propagateAudio)
            Interlocked.Increment(ref _nestedEdits);
        NotifyOuter(propagateAudio);
        if (NestedSceneEdited is { } handler)
            handler(this, GetNestedElementRanges(element));
    }

    private void OnNestedSceneAudioEdited()
    {
        Interlocked.Increment(ref _nestedEdits);
        NotifyOuterAudio();
    }

    private ElementEditedEventArgs GetNestedElementRanges(Element element)
    {
        TimeRange range = element.Range;
        // A transition draws the element past its own range.
        return new ElementEditedEventArgs
        {
            AffectedRange = [range, .. ElementTransitions.GetRegionsNear(Scene, range)]
        };
    }
}
