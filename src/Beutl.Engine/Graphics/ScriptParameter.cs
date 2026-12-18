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

public sealed partial class NumberScriptParameter : ScriptParameter
{
    public NumberScriptParameter() => ScanProperties<NumberScriptParameter>();

    public IExpressionProperty<float> Value { get; } = Property.CreateAnimatable<float>();
}

public sealed partial class ColorScriptParameter : ScriptParameter
{
    public ColorScriptParameter() => ScanProperties<ColorScriptParameter>();

    public IExpressionProperty<Color> Value { get; } = Property.CreateAnimatable(Colors.White);
}

public sealed partial class PointScriptParameter : ScriptParameter
{
    public PointScriptParameter() => ScanProperties<PointScriptParameter>();

    public IExpressionProperty<Point> Value { get; } = Property.CreateAnimatable<Point>();
}

public sealed partial class BooleanScriptParameter : ScriptParameter
{
    public BooleanScriptParameter() => ScanProperties<BooleanScriptParameter>();

    public IExpressionProperty<bool> Value { get; } = Property.CreateAnimatable(false);
}

public sealed partial class TextScriptParameter : ScriptParameter
{
    public TextScriptParameter() => ScanProperties<TextScriptParameter>();

    public IExpressionProperty<string> Value { get; } = Property.CreateAnimatable(string.Empty);
}

public sealed partial class ImageScriptParameter : ScriptParameter
{
    public ImageScriptParameter() => ScanProperties<ImageScriptParameter>();

    [Display(Name = nameof(GraphicsStrings.Source), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<ImageSource?> Value { get; } = Property.CreateExpression<ImageSource?>();
}
