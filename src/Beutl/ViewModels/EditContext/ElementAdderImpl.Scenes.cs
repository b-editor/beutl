using System.Collections.Immutable;
using Beutl.Audio;
using Beutl.Editor.Services;
using Beutl.Engine;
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
        // A scene is in the middle of this one, wherever on the preview it was dropped.
        var range = new TimeRange(description.Start, placed.Duration.Value);
        Element picture = PlacedScene.CreatePicture(placed, context.Scene.FrameSize.Value, name, range, description.Layer);
        if (!preflight.HasSound) return new ElementMaterialization(picture);

        Element sound = PlacedScene.CreateSound(placed, name, range, description.Layer + 1);
        return new ElementMaterialization(picture, [sound], [ImmutableHashSet.Create(picture.Id.Value, sound.Id.Value)])
        {
            KeepsArrangement = true,
            KeepsStart = true
        };
    }

    private sealed record ScenePreflight(Scene Scene, bool HasSound) : IElementSourcePreflight
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
