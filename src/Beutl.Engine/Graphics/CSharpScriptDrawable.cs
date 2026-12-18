using System.ComponentModel.DataAnnotations;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Language;

namespace Beutl.Graphics;

public sealed partial class CSharpScriptDrawable : Drawable
{
    public CSharpScriptDrawable()
    {
        ScanProperties<CSharpScriptDrawable>();
    }

    [Display(Name = nameof(GraphicsStrings.Script), ResourceType = typeof(GraphicsStrings))]
    [DataType(CustomDataTypes.Code)]
    public IExpressionProperty<string> Script { get; } = Property.CreateExpression(string.Empty);

    [Display(Name = nameof(GraphicsStrings.Width), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    [CombinedEditor(nameof(Height), Name = nameof(Strings.Size), ResourceType = typeof(Strings))]
    public IExpressionProperty<float> Width { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.Height), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> Height { get; } = Property.CreateAnimatable<float>();

    public IListProperty<ScriptParameter> Parameters { get; } = Property.CreateList<ScriptParameter>();

    public new partial class Resource
    {
        protected override Size MeasureCore(Size availableSize) => new(
            ResolveDimension(Width, availableSize.Width), ResolveDimension(Height, availableSize.Height));

        private static float ResolveDimension(float value, float available)
        {
            float extent = value == 0 ? available : value;
            return float.IsFinite(extent) ? Math.Max(extent, 0) : 0;
        }

        protected override void OnDraw(GraphicsContext2D context)
        {
        }
    }
}
