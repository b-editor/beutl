using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Primitives;
using Beutl.ProjectSystem;
using Beutl.Services;

namespace Beutl.Editor.Components.Helpers;

internal readonly record struct LibraryElementItem(string? LibraryItemId, Type Type);

internal static class LibraryElementDescription
{
    public static ElementDescription Create(
        Type type,
        MediaTime start,
        MediaTime length,
        int layer,
        Point? position = null
    ) => Create(null, null, type, start, length, layer, position);

    public static ElementDescription Create(
        LibraryService? library,
        string? libraryItemId,
        Type type,
        MediaTime start,
        MediaTime length,
        int layer,
        Point? position = null
    )
    {
        if (type == typeof(Scene3D))
        {
            // Place the scene and cube together, the cube in the scene's box.
            return new ElementDescription(
                start,
                Length: null,
                layer,
                new ElementSource.ElementSetTemplate(() =>
                    CreateScene3DSet(library, libraryItemId, start, length, position)
                )
            );
        }

        if (typeof(IFlowOperator).IsAssignableFrom(type))
        {
            // The factory applies the drop position while setting up the drawable's transforms.
            return new ElementDescription(
                start,
                length,
                layer,
                new ElementSource.ElementTemplate(() =>
                    CreateElement(
                        (EngineObject)LibraryItemFactory.CreateInstance(library, libraryItemId, type),
                        start,
                        length,
                        layer,
                        position
                    )
                ),
                Position: null
            )
            {
                TakesInNextLayer = true,
            };
        }

        return new ElementDescription(
            start,
            length,
            layer,
            new ElementSource.EngineObject(() =>
                (EngineObject)LibraryItemFactory.CreateInstance(library, libraryItemId, type)
            ),
            Position: position
        );
    }

    private static ElementSet CreateScene3DSet(
        LibraryService? library,
        string? libraryItemId,
        MediaTime start,
        MediaTime length,
        Point? position
    )
    {
        var scene = (Scene3D)LibraryItemFactory.CreateInstance(library, libraryItemId, typeof(Scene3D));
        Element sceneElement = CreateElement(scene, start, length, layer: 0, position: position);
        sceneElement.Objects.OfType<PortalObject>().Single().Count.Value = 1;
        Element cubeElement = CreateElement(new Cube3D(), start, length, layer: 1);
        var set = new ElementSet();
        set.Elements.AddRange([sceneElement, cubeElement]);
        return set;
    }

    private static Element CreateElement(
        EngineObject value,
        MediaTime start,
        MediaTime length,
        int layer,
        Point? position = null
    ) =>
        ElementDescriptionMaterializer.CreateElement(
            value,
            TypeDisplayHelpers.GetLocalizedName(value.GetType()),
            start,
            length,
            layer,
            position
        );
}
