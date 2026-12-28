using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Media;

// What the axes that fonts share are called. An axis of a font's own has only the name that the font gives it.
internal static class FontAxisNames
{
    public static string? Find(string axis) => FindKey(axis) is null ? null : Describe(axis).GetName();

    // For the property that holds the place on the axis.
    public static DisplayAttribute Describe(string axis)
        => FindKey(axis) is { } key
            ? new DisplayAttribute { Name = key, ResourceType = typeof(GraphicsStrings) }
            : new DisplayAttribute { Name = axis };

    private static string? FindKey(string axis) => axis switch
    {
        "wdth" => nameof(GraphicsStrings.FontAxis_Width),
        "slnt" => nameof(GraphicsStrings.FontAxis_Slant),
        "ital" => nameof(GraphicsStrings.FontAxis_Italic),
        "opsz" => nameof(GraphicsStrings.FontAxis_OpticalSize),
        _ => null,
    };
}
