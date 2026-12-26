using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media;

namespace Beutl.Graphics;

/// <summary>
/// A value an <see cref="HtmlClip"/> hands to its page, by name: as <c>window.__hyperframes.getVariables()[Name]</c>, and to the
/// elements that bind it with <c>data-var-text</c>, <c>data-var-src</c> or <c>var(--Name)</c>.
/// </summary>
/// <remarks>
/// A page declares the variables it reads in <c>data-composition-variables</c>; a clip has one of these for each, in
/// the type the declaration names. A value can be animated or taken from a scene input like any other property.
/// </remarks>
public abstract partial class HtmlVariable : EngineObject
{
    protected HtmlVariable()
    {
        Name.SetAttributes(
            nameof(Name),
            [new DisplayAttribute { Name = nameof(Strings.Name), ResourceType = typeof(Strings) }]
        );
        ReorderProperties(Name);
    }

    internal abstract IProperty GetValueProperty();

    internal override void OnPropertyValueChanged(IProperty property)
    {
        base.OnPropertyValueChanged(property);
        if (ReferenceEquals(property, Name))
            RaiseEdited();
    }

    public new abstract partial class Resource
    {
        /// <summary>The name the page reads the value by.</summary>
        public string Name { get; private set; } = string.Empty;

        partial void PostReconcile(HtmlVariable obj, CompositionContext context)
        {
            string name = obj.Name.Value;
            if (Name != name)
            {
                Name = name;
                Version++;
            }
        }

        /// <summary>Writes the value as a JSON value, the way the page reads it.</summary>
        public abstract void WriteValue(Utf8JsonWriter writer);
    }
}

/// <summary>A variable that holds text; the page's <c>string</c>, <c>enum</c>, <c>font</c> and <c>image</c> variables.</summary>
[Display(Name = nameof(GraphicsStrings.TextScriptParameter), ResourceType = typeof(GraphicsStrings))]
public sealed partial class HtmlTextVariable : HtmlVariable
{
    public HtmlTextVariable() => ScanProperties<HtmlTextVariable>();

    [Display(Name = nameof(GraphicsStrings.ScriptParameterValue), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<string> Value { get; } = Property.CreateAnimatable(string.Empty);

    internal override IProperty GetValueProperty() => Value;

    public new partial class Resource
    {
        public override void WriteValue(Utf8JsonWriter writer) => writer.WriteStringValue(Value ?? string.Empty);
    }
}

/// <summary>A variable that holds a number.</summary>
[Display(Name = nameof(GraphicsStrings.NumberScriptParameter), ResourceType = typeof(GraphicsStrings))]
public sealed partial class HtmlNumberVariable : HtmlVariable
{
    public HtmlNumberVariable() => ScanProperties<HtmlNumberVariable>();

    [Display(Name = nameof(GraphicsStrings.ScriptParameterValue), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> Value { get; } = Property.CreateAnimatable<float>();

    internal override IProperty GetValueProperty() => Value;

    public new partial class Resource
    {
        // JSON has no NaN or infinity; a page that is handed one would read null.
        public override void WriteValue(Utf8JsonWriter writer) =>
            writer.WriteNumberValue(float.IsFinite(Value) ? Value : 0f);
    }
}

/// <summary>A variable that holds a color, which the page reads as <c>#rrggbb</c>, or <c>#rrggbbaa</c> when it is not opaque.</summary>
[Display(Name = nameof(GraphicsStrings.ColorScriptParameter), ResourceType = typeof(GraphicsStrings))]
public sealed partial class HtmlColorVariable : HtmlVariable
{
    public HtmlColorVariable() => ScanProperties<HtmlColorVariable>();

    [Display(Name = nameof(GraphicsStrings.ScriptParameterValue), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Color> Value { get; } = Property.CreateAnimatable(Colors.White);

    internal override IProperty GetValueProperty() => Value;

    /// <summary>Writes a color as a CSS hexadecimal color.</summary>
    internal static string ToCssHex(Color color) =>
        color.A == 255
            ? $"#{color.R:x2}{color.G:x2}{color.B:x2}"
            : $"#{color.R:x2}{color.G:x2}{color.B:x2}{color.A:x2}";

    /// <summary>
    /// Reads a color the way a page writes it: <c>#rgb</c>, <c>#rgba</c>, <c>#rrggbb</c> or <c>#rrggbbaa</c>, with the alpha last,
    /// or the name of a color. <see cref="Color.TryParse(string, out Color)"/> puts the alpha of the long forms first, as the
    /// editor writes colors, so it would read <c>#ff000080</c> as an opaque dark blue.
    /// </summary>
    internal static bool TryParseCss(string? text, out Color color)
    {
        color = default;
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        // With the alpha in front, as Color.TryParse reads it: its last digit or last two digits go to the front.
        if (text[0] == '#' && text.Length is 5 or 9)
        {
            int alphaLength = (text.Length - 1) / 4;
            text = string.Concat(
                "#",
                text.AsSpan(text.Length - alphaLength),
                text.AsSpan(1, text.Length - 1 - alphaLength)
            );
        }

        return Color.TryParse(text, out color);
    }

    public new partial class Resource
    {
        public override void WriteValue(Utf8JsonWriter writer) => writer.WriteStringValue(ToCssHex(Value));
    }
}

/// <summary>A variable that holds a yes or no.</summary>
[Display(Name = nameof(GraphicsStrings.BooleanScriptParameter), ResourceType = typeof(GraphicsStrings))]
public sealed partial class HtmlBooleanVariable : HtmlVariable
{
    public HtmlBooleanVariable() => ScanProperties<HtmlBooleanVariable>();

    [Display(Name = nameof(GraphicsStrings.ScriptParameterValue), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> Value { get; } = Property.CreateAnimatable(false);

    internal override IProperty GetValueProperty() => Value;

    public new partial class Resource
    {
        public override void WriteValue(Utf8JsonWriter writer) => writer.WriteBooleanValue(Value);
    }
}
