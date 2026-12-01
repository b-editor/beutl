using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal static class ElementDescriptionMaterializer
{
    internal static Element CreateElementFor(ElementDescription description, EngineObject value, string name)
        => CreateElement(
            value,
            name,
            description.Start,
            description.Length ?? throw new InvalidOperationException("A non-template element source requires a length."),
            description.Layer,
            description.Position);

    // An element holding value alone, with its type's accent color, placed at position when one is given.
    internal static Element CreateElement(EngineObject value, string name, MediaTime start, MediaTime length, int layer, Point? position)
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
