using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Language;

namespace Beutl.Media;

/// <summary>
/// A place on one axis of a variable font, which can move over time.
/// </summary>
[Display(Name = nameof(GraphicsStrings.FontVariation), ResourceType = typeof(GraphicsStrings))]
public sealed partial class FontVariation : EngineObject
{
    private static readonly DisplayAttribute s_valueName
        = new() { Name = nameof(GraphicsStrings.FontVariation_Value), ResourceType = typeof(GraphicsStrings) };

    public FontVariation()
    {
        ScanProperties<FontVariation>();
        // A text with several axes has several of these, which their keyframes and links are told apart by.
        Axis.ValueChanged += (_, e) =>
            Value.SetAttributes(Value.Name, [e.NewValue.Length > 0 ? FontAxisNames.Describe(e.NewValue) : s_valueName]);
    }

    public FontVariation(string axis, float value) : this()
    {
        Axis.Value = axis;
        Value.Value = value;
    }

    /// <summary>
    /// Gets the four letters that name the axis in the font, such as <c>wdth</c>, <c>slnt</c>, <c>opsz</c> or <c>GRAD</c>. The
    /// weight axis, <c>wght</c>, is not among them, as it follows the font weight of the text.
    /// </summary>
    [RegularExpression("(?!wght$)[ -~]{4}", ErrorMessage = "Axis takes the tag of a font axis, four characters such as 'wdth'. "
        + "The weight axis is not one of them: set FontWeight, which takes any whole number and keyframes.")]
    [Display(Name = nameof(GraphicsStrings.FontVariation_Axis), ResourceType = typeof(GraphicsStrings))]
    public IProperty<string> Axis { get; } = Property.CreateValue(string.Empty);

    /// <summary>
    /// Gets the place on the axis, in the unit of the font. The font stops at the ends of its axis.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.FontVariation_Value), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> Value { get; } = Property.CreateAnimatable<float>();
}
