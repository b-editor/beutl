using Beutl.Animation;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Services;

// The scene that an object of an element shows or plays, and the way to it.
internal static class PlacedScene
{
    // Null where there is nothing to go to: a scene that is gone, one that an expression picks, or the one that content is in.
    public static Scene? Find(EngineObject? content)
    {
        Scene? scene = content switch
        {
            SceneDrawable drawable => SceneReference.Find(drawable, drawable.ReferencedScene),
            SceneSound sound => SceneReference.Find(sound, sound.ReferencedScene),
            _ => null,
        };
        return scene?.Uri is null || ReferenceEquals(scene, content!.FindHierarchicalParent<Scene>()) ? null : scene;
    }

    public static bool CanOpen(IEditorContext editor, EngineObject? content)
        => Find(content) is not null && editor.GetService<ISceneLocator>() is not null;

    // Shows the scene at the moment that the playhead is on, so that the same picture is there. Its own playhead stays where it is
    // while this one is beside the element.
    public static void Open(IEditorContext editor, EngineObject content)
    {
        if (Find(content) is not { } scene || editor.GetService<ISceneLocator>() is not { } locator) return;

        MediaTime time = editor.GetRequiredService<IEditorClock>().CurrentTime.Value;
        locator.Locate(new SceneLocation { Scene = scene, Time = FindTime(content, scene, time) }, SceneLocateOptions.None);
    }

    // Null where content does not show or play the scene at time, or at a speed that changes.
    internal static MediaTime? FindTime(EngineObject content, Scene scene, MediaTime time)
    {
        if (content.FindHierarchicalParent<Element>() is not { } element || !element.Range.Contains(time)) return null;

        MediaTime? found = content switch
        {
            SceneDrawable drawable => drawable.CreateInputContext(scene, time).Time,
            SceneSound sound when !sound.Speed.HasExpression && !AnimationSampler.IsAnimated(sound.Speed) && !sound.OffsetPosition.HasExpression
                => scene.FromWindowTime(MediaTime.FromSeconds((time - sound.Start).ToSeconds() * sound.Speed.Value / 100) + sound.OffsetPosition.Value),
            _ => null,
        };
        return found is not { } exact ? null
            : exact <= MediaTime.Zero ? MediaTime.Zero
            : exact.RoundToFrame(scene.GetFrameRate(), MidpointRounding.ToNegativeInfinity);
    }
}
