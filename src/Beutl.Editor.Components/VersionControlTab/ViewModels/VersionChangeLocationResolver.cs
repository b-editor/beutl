using Beutl.Animation;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Extensibility;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.VersionControlTab.ViewModels;

// Finds the place a change row names in the live project when the row is clicked, as the list may be older than the
// scene: objects are looked up by their Ids, and one that is gone leaves its owner or, for an element, its former span.
internal static class VersionChangeLocationResolver
{
    public static SceneLocation? Resolve(
        VersionChangeTarget target,
        IReadOnlyList<(Scene Scene, string Path)> scenes,
        StringComparison pathComparison
    )
    {
        Scene? scene = null;
        foreach ((Scene candidate, string path) in scenes)
        {
            if (string.Equals(path, target.ScenePath, pathComparison))
            {
                scene = candidate;
                break;
            }
        }

        if (scene is null)
        {
            return null;
        }

        return target.Element is { } element
            ? ResolveElement(scene, element, target.Change)
            : ResolveSceneItem(scene, target.Change);
    }

    private static SceneLocation ResolveElement(Scene scene, ElementChanges changes, ProjectChange? change)
    {
        MediaTime? time = change?.Time is { } changeTime ? GetTime(scene, changes, change, changeTime) : null;
        Element? element = null;
        foreach (Element child in scene.Children)
        {
            if (child.Id.Value == changes.ElementId)
            {
                element = child;
                break;
            }
        }

        if (element is null)
        {
            return new SceneLocation
            {
                Scene = scene,
                Range = new TimeRange(changes.Start, changes.Length),
                LayerNumber = changes.Layer,
                Time = time ?? changes.Start,
            };
        }

        if (change is null)
        {
            return new SceneLocation { Scene = scene, Element = element };
        }

        CoreObject target = FindTarget(element, change.ObjectPath);
        (IKeyFrameAnimation Animation, KeyFrame KeyFrame)? keyFrame = change.KeyFrameId is { } keyFrameId
            ? FindKeyFrame(target, change.PropertyName, keyFrameId)
            : null;
        return new SceneLocation
        {
            Scene = scene,
            Element = element,
            TargetObject = target,
            PropertyOwner = target,
            PropertyName = change.PropertyName,
            Animation = keyFrame?.Animation,
            KeyFrame = keyFrame?.KeyFrame,
            // A live key frame may have moved since the list was computed; without a time the locator seeks to it.
            Time = keyFrame is null ? time : null,
        };
    }

    // Markers and layers are found by their Ids. Any other item of the scene only reports what changed.
    private static SceneLocation? ResolveSceneItem(Scene scene, ProjectChange? change)
    {
        if (change is null)
        {
            return null;
        }

        if (change.MarkerId is { } markerId)
        {
            foreach (SceneMarker marker in scene.Markers)
            {
                if (marker.Id.Value == markerId)
                {
                    return new SceneLocation { Scene = scene, Marker = marker };
                }
            }

            return change.Time is { } time
                ? new SceneLocation
                {
                    Scene = scene,
                    Range = new TimeRange(time, MediaTime.FromFrames(1, scene.GetFrameRate())),
                }
                : null;
        }

        foreach (Guid id in change.ObjectPath)
        {
            foreach (TimelineLayer layer in scene.Layers)
            {
                if (layer.Id.Value == id)
                {
                    return new SceneLocation { Scene = scene, Layer = layer };
                }
            }
        }

        return null;
    }

    // A trimmed end names the new end, which is past the element's last frame.
    private static MediaTime GetTime(Scene scene, ElementChanges element, ProjectChange change, MediaTime time)
    {
        MediaTime end = element.Start + element.Length;
        if (change.Kind != ProjectChangeKind.Trimmed || time != end)
        {
            return time;
        }

        MediaTime last = (end - new MediaTime(1)).RoundToFrame(
            scene.GetFrameRate(),
            MidpointRounding.ToNegativeInfinity
        );
        return last < element.Start ? element.Start : last;
    }

    // The deepest object of the path that is still there.
    private static CoreObject FindTarget(Element element, IReadOnlyList<Guid> objectPath)
    {
        for (int i = objectPath.Count - 1; i >= 0; i--)
        {
            if (element.FindById(objectPath[i]) is CoreObject found)
            {
                return found;
            }
        }

        return element;
    }

    private static (IKeyFrameAnimation, KeyFrame)? FindKeyFrame(CoreObject owner, string? propertyName, Guid keyFrameId)
    {
        // A port's animation is not one of its properties: it is the one its adapter holds for the property it
        // stands for, saved in the Setter wrapper the change is named by.
        IKeyFrameAnimation? animation = (owner as INodeMember)?.Property is IAnimatablePropertyAdapter adapter
            ? adapter.Animation
            : owner.Properties.FirstOrDefault(property => property.Name == propertyName)?.GetKeyFrameAnimation();
        if (animation is null)
        {
            return null;
        }

        foreach (IKeyFrame item in animation.KeyFrames)
        {
            if (item.Id.Value == keyFrameId && item is KeyFrame keyFrame)
            {
                return (animation, keyFrame);
            }
        }

        return null;
    }
}
