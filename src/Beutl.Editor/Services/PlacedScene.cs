using Beutl.Animation;
using Beutl.Engine;
using Beutl.Engine.Expressions;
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
            IScenePlacement placement => SceneReference.Find(placement, placement.ReferencedScene),
            _ => null,
        };
        return scene?.Uri is null || ReferenceEquals(scene, content!.FindHierarchicalParent<Scene>()) ? null : scene;
    }

    // An element that shows the scene in another one, or that plays its sound.
    public static Element CreatePicture(Scene placed, PixelSize frame, string name, TimeRange range, int layer)
        => Create(
            new SceneDrawable
            {
                ReferencedScene = { Expression = new ReferenceExpression<Scene?>(placed.Id.Value) },
                FrameFit = { Value = InitialFrameFit.Of(placed.FrameSize.Value, frame) },
            },
            name, range, layer);

    public static Element CreateSound(Scene placed, string name, TimeRange range, int layer)
        => Create(new SceneSound { ReferencedScene = { Expression = new ReferenceExpression<Scene?>(placed.Id.Value) } }, name, range, layer);

    // A scene fills a frame of its own, so it is in the middle of the other one.
    private static Element Create(EngineObject content, string name, TimeRange range, int layer)
        => ElementDescriptionMaterializer.CreateElement(content, name, range.Start, range.Duration, layer, position: null);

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
            SceneSound { EffectSpeedFactor: { } faster } sound when !sound.Speed.HasExpression && !AnimationSampler.IsAnimated(sound.Speed) && !sound.OffsetPosition.HasExpression
                => scene.FromWindowTime(MediaTime.FromSeconds((time - sound.Start).ToSeconds() * faster * sound.Speed.Value / 100) + sound.OffsetPosition.Value),
            _ => null,
        };
        return found is not { } exact ? null
            : exact <= MediaTime.Zero ? MediaTime.Zero
            : exact.RoundToFrame(scene.GetFrameRate(), MidpointRounding.ToNegativeInfinity);
    }
}
