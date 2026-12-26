using System.Collections.Immutable;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal static class ElementDescriptionMaterializer
{
    // The elements a source with a factory makes, where the description asks for them. A set keeps its arrangement
    // from that start and layer, and brings its groups. An element made around one object lasts fallbackLength when
    // the description gives no length.
    internal static (Element[] Elements, ImmutableHashSet<Guid>[] Groups) Materialize(
        ElementDescription description,
        MediaTime? fallbackLength = null
    )
    {
        switch (description.Source)
        {
            case ElementSource.EngineObject source:
                EngineObject value = source.Factory()
                    ?? throw new InvalidOperationException("The engine-object factory returned null.");
                return (
                    [CreateElementFor(description, value, description.ResolveName(value.GetType()), fallbackLength)],
                    []
                );
            case ElementSource.ElementTemplate source:
                Element element = source.Factory()
                    ?? throw new InvalidOperationException("The element-template factory returned null.");
                ApplyTemplatePlacement(element, description);
                return ([element], []);
            case ElementSource.ElementSetTemplate source:
                ElementSet set = source.Factory()
                    ?? throw new InvalidOperationException("The element-set template factory returned null.");
                Element[] elements = [.. set.Elements];
                if (elements.Length > 0)
                {
                    GroupPlacement placement = ElementPlacementHelper.PlaceAt(
                        elements,
                        description.Start,
                        description.Layer
                    );
                    ElementPlacementHelper.MoveTogether(elements, placement.StartDelta, placement.LayerDelta);
                }

                return (elements, [.. set.Groups]);
            default:
                throw new NotSupportedException($"Unsupported element source '{description.Source.GetType().Name}'.");
        }
    }

    // For a file session, which has no element adder. The caller owns the history transaction and adds the groups.
    // A set goes to the free place nearest where it is; false, with nothing added, when there is none. stackFrom is
    // the first free layer for elements that go above the scene.
    internal static bool TryAddToScene(
        Scene scene,
        IReadOnlyList<Element> elements,
        bool keepsArrangement,
        int? stackFrom,
        bool autoAdjustDuration
    )
    {
        if (stackFrom is { } firstFreeLayer)
            ElementPlacementHelper.StackAboveScene(scene, firstFreeLayer, elements, keepsArrangement);

        if (keepsArrangement)
        {
            if (ElementPlacementHelper.FindFreePlacement(scene, elements) is not { } placement)
                return false;

            ElementPlacementHelper.MoveTogether(elements, placement.StartDelta, placement.LayerDelta);
        }

        foreach (Element element in elements)
        {
            if (scene.Uri is { } uri)
                element.Uri = ElementFileNaming.GetUri(uri, element.Id.Value);
            scene.AddChild(
                element,
                keepsArrangement ? ElementOverlapHandling.Allow : ElementOverlapHandling.Auto,
                autoAdjustDuration
            );
        }

        return true;
    }

    internal static Element CreateElementFor(
        ElementDescription description,
        EngineObject value,
        string name,
        MediaTime? fallbackLength = null
    ) =>
        CreateElement(
            value,
            name,
            description.Start,
            description.Length
                ?? fallbackLength
                ?? throw new InvalidOperationException("A non-template element source requires a length."),
            description.Layer,
            description.Position
        );

    // An element holding value alone, with its type's accent color, placed at position when one is given.
    internal static Element CreateElement(
        EngineObject value,
        string name,
        MediaTime start,
        MediaTime length,
        int layer,
        Point? position
    )
    {
        Type type = value.GetType();
        var element = new Element
        {
            Name = { Value = name },
            Start = { Value = start },
            Length = { Value = length },
            ZIndex = { Value = layer },
            AccentColor = { Value = ElementAccentColorGenerator.GenerateColor(type.FullName ?? type.Name) },
        };
        element.AddObject(value);
        if (CanonicalTransformLayout.SeedEmptyGroup(value) is { } translate)
        {
            if (position is { } at)
            {
                translate.X.Value = at.X;
                translate.Y.Value = at.Y;
            }
        }
        else if (value is Drawable drawable && position is { } at)
        {
            CanonicalTransformLayout.Insert(drawable.Transform, new TranslateTransform(at));
        }

        return element;
    }

    internal static void ApplyTemplatePlacement(Element element, ElementDescription description)
    {
        element.Start.Value = description.Start;
        if (description.Length is { } length)
        {
            element.Length.Value = length;
        }
        element.ZIndex.Value = description.Layer;
        if (!string.IsNullOrWhiteSpace(description.Name))
        {
            element.Name.Value = description.Name;
        }
        if (description.Position is { } position)
        {
            foreach (Drawable drawable in element.Objects.OfType<Drawable>())
            {
                CanonicalTransformLayout.Insert(drawable.Transform, new TranslateTransform(position));
            }
        }
    }
}
