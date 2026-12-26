using System.ComponentModel.DataAnnotations;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;

namespace Beutl.Graphics;

public abstract partial class ScriptParameter : EngineObject
{
    protected ScriptParameter()
    {
        Name.SetAttributes(
            nameof(Name),
            [new DisplayAttribute { Name = nameof(Strings.Name), ResourceType = typeof(Strings) }]
        );
        ReorderProperties(Name);
    }

    internal override void OnPropertyValueChanged(IProperty property)
    {
        base.OnPropertyValueChanged(property);
        if (ReferenceEquals(property, Name))
            RaiseEdited();
    }

    public new abstract partial class Resource
    {
        public string Name { get; private set; } = string.Empty;

        partial void PostReconcile(ScriptParameter obj, CompositionContext context)
        {
            string name = obj.Name.Value;
            if (Name != name)
            {
                Name = name;
                Version++;
            }
        }
    }
}

[Display(Name = nameof(GraphicsStrings.NumberScriptParameter), ResourceType = typeof(GraphicsStrings))]
public sealed partial class NumberScriptParameter : ScriptParameter
{
    public NumberScriptParameter() => ScanProperties<NumberScriptParameter>();

    [Display(Name = nameof(GraphicsStrings.ScriptParameterValue), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> Value { get; } = Property.CreateAnimatable<float>();
}

[Display(Name = nameof(GraphicsStrings.ColorScriptParameter), ResourceType = typeof(GraphicsStrings))]
public sealed partial class ColorScriptParameter : ScriptParameter
{
    public ColorScriptParameter() => ScanProperties<ColorScriptParameter>();

    [Display(Name = nameof(GraphicsStrings.ScriptParameterValue), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Color> Value { get; } = Property.CreateAnimatable(Colors.White);
}

[Display(Name = nameof(GraphicsStrings.PointScriptParameter), ResourceType = typeof(GraphicsStrings))]
public sealed partial class PointScriptParameter : ScriptParameter
{
    public PointScriptParameter() => ScanProperties<PointScriptParameter>();

    [Display(Name = nameof(GraphicsStrings.ScriptParameterValue), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Point> Value { get; } = Property.CreateAnimatable<Point>();
}

[Display(Name = nameof(GraphicsStrings.BooleanScriptParameter), ResourceType = typeof(GraphicsStrings))]
public sealed partial class BooleanScriptParameter : ScriptParameter
{
    public BooleanScriptParameter() => ScanProperties<BooleanScriptParameter>();

    [Display(Name = nameof(GraphicsStrings.ScriptParameterValue), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> Value { get; } = Property.CreateAnimatable(false);
}

[Display(Name = nameof(GraphicsStrings.TextScriptParameter), ResourceType = typeof(GraphicsStrings))]
public sealed partial class TextScriptParameter : ScriptParameter
{
    public TextScriptParameter() => ScanProperties<TextScriptParameter>();

    [Display(Name = nameof(GraphicsStrings.ScriptParameterValue), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<string> Value { get; } = Property.CreateAnimatable(string.Empty);
}

[Display(Name = nameof(GraphicsStrings.ImageScriptParameter), ResourceType = typeof(GraphicsStrings))]
public sealed partial class ImageScriptParameter : ScriptParameter
{
    public ImageScriptParameter() => ScanProperties<ImageScriptParameter>();

    [Display(Name = nameof(GraphicsStrings.Source), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<ImageSource?> Value { get; } = Property.CreateExpression<ImageSource?>();
}
