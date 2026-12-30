using System.Collections.Immutable;
using Beutl.Audio;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.ViewModels;

// A scene of the project that is put on the timeline of another one.
internal sealed partial class ElementAdderImpl
{
    // An element refers to a scene by its Id, which only finds one of its own project.
    private static ElementSourcePreflightResult PreflightScene(ElementSourcePreflightContext context, string fileName)
    {
        FilePathComparison.ResolutionContext paths = FilePathComparison.CreateResolutionContext();
        string file = paths.ResolveCanonicalPath(fileName);
        Scene? placed = context.Scene.FindHierarchicalParent<Project>()?.Items.OfType<Scene>()
            .FirstOrDefault(scene => scene.Uri is { IsFile: true } uri && paths.ResolveCanonicalPath(uri.LocalPath) == file);
        if (placed is null)
            return ElementSourcePreflightResult.Rejected(new SceneNotInProjectFailure(fileName));

        bool hasSound = placed.Children.SelectMany(element => element.Objects).Any(content => content is Sound);
        int layer = context.Description.Layer;
        return ElementSourcePreflightResult.Ready(new ScenePreflight(placed, hasSound), hasSound ? [layer, layer + 1] : [layer]);
    }

    private static ElementMaterialization MaterializeScene(ElementSourceMaterializationContext context, ScenePreflight preflight)
    {
        ElementDescription description = context.Description;
        Scene placed = preflight.Scene;
        string name = string.IsNullOrWhiteSpace(description.Name) ? placed.Name.Value : description.Name;
        var picture = new SceneDrawable
        {
            ReferencedScene = { Expression = new ReferenceExpression<Scene?>(placed.Id.Value) },
            FrameFit = { Value = InitialFrameFit.Of(placed.FrameSize.Value, context.Scene.FrameSize.Value) },
        };
        Element pictureElement = CreateElement(picture, description.Layer);
        if (!preflight.HasSound) return new ElementMaterialization(pictureElement);

        var sound = new SceneSound { ReferencedScene = { Expression = new ReferenceExpression<Scene?>(placed.Id.Value) } };
        Element soundElement = CreateElement(sound, description.Layer + 1);
        return new ElementMaterialization(
            pictureElement, [soundElement], [ImmutableHashSet.Create(pictureElement.Id.Value, soundElement.Id.Value)])
        {
            KeepsArrangement = true,
            KeepsStart = true
        };

        // A scene fills a frame of its own, so it is in the middle of this one, wherever on the preview it was dropped.
        Element CreateElement(EngineObject content, int layer)
            => ElementDescriptionMaterializer.CreateElement(content, name, description.Start, placed.Duration.Value, layer, position: null);
    }

    private sealed record ScenePreflight(Scene Scene, bool HasSound) : IElementSourcePreflight
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
