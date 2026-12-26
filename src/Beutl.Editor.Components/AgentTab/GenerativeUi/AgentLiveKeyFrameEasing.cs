using Beutl.Agents;
using Beutl.Animation;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.AgentTab.GenerativeUi;

// The keyframe an easing card edits: a keyframe of an animated property of a live object, and the Object Property tab's
// easing editor for its Easing, with the services of the editor whose history records the edits. Disposing releases it.
internal sealed class AgentLiveKeyFrameEasing : IDisposable
{
    private AgentLiveKeyFrameEasing(
        AgentLiveObject live,
        IProperty property,
        IKeyFrameAnimation animation,
        KeyFrame keyFrame,
        AgentLivePropertyEditor editor
    )
    {
        Object = live.Object;
        Element = live.Element;
        Property = property;
        Animation = animation;
        KeyFrame = keyFrame;
        Editor = editor;
    }

    public CoreObject Object { get; }

    public Element? Element { get; }

    public IProperty Property { get; }

    public IKeyFrameAnimation Animation { get; }

    public KeyFrame KeyFrame { get; }

    // The editor of KeyFrame.Easing: its preset picker and spline handles write through the property with an undo step.
    public AgentLivePropertyEditor Editor { get; }

    public MediaTime SceneTime => Animation.ToScene(KeyFrame.KeyTime.Value);

    // pinned is the keyframe a card already edits: it stays the one edited while it is in the property's keyframes, even
    // when keyframes before it were added or removed, and none is when it was removed.
    public static AgentLiveKeyFrameEasing? TryCreate(
        IEditorContext editor,
        AgentLiveObject live,
        AgentUiEasingTarget target,
        KeyFrame? pinned
    )
    {
        if (
            AgentLivePropertyEditor.FindProperty(live.Object, target.PropertyName) is not { } property
            || property.GetKeyFrameAnimation() is not { } animation
        )
        {
            return null;
        }

        Scene? scene = (live.Object as IHierarchical)?.FindHierarchicalParent<Scene>();
        KeyFrame? found = pinned is not null
            ? animation.KeyFrames.Contains(pinned)
                ? pinned
                : null
            : FindKeyFrame(animation, target, scene.GetFrameRate());
        if (
            found is not { } keyFrame
            || AgentLivePropertyEditor.TryCreate(
                editor,
                new AgentLiveObject(keyFrame, live.Element),
                nameof(KeyFrame.Easing)
            )
                is not { } easingEditor
        )
        {
            return null;
        }

        return new AgentLiveKeyFrameEasing(live, property, animation, keyFrame, easingEditor);
    }

    // By position, or the keyframe nearest the key time within half a frame.
    internal static KeyFrame? FindKeyFrame(IKeyFrameAnimation animation, AgentUiEasingTarget target, Rational frameRate)
    {
        if (target.KeyFrameIndex is { } index)
            return index >= 0 && index < animation.KeyFrames.Count ? animation.KeyFrames[index] as KeyFrame : null;
        if (target.KeyTimeSeconds is not { } seconds)
            return null;

        MediaTime time = MediaTime.FromSeconds(seconds);
        long tolerance = MediaTime.FromFrames(1, frameRate).Flicks / 2;
        KeyFrame? nearest = null;
        long nearestDistance = long.MaxValue;
        foreach (IKeyFrame item in animation.KeyFrames)
        {
            long distance = Math.Abs(item.KeyTime.Value.Flicks - time.Flicks);
            if (distance <= tolerance && distance < nearestDistance && item is KeyFrame keyFrame)
            {
                nearest = keyFrame;
                nearestDistance = distance;
            }
        }

        return nearest;
    }

    public void Dispose() => Editor.Dispose();
}
