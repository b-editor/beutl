using System.ComponentModel.DataAnnotations;
using Beutl.Collections;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Language;

namespace Beutl.Media;

public sealed partial class Pen : EngineObject
{
    public Pen()
    {
        ScanProperties<Pen>();
    }

    [Display(Name = nameof(GraphicsStrings.Brush), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Brush?> Brush { get; } = Property.CreateExpression<Brush?>();

    [Display(Name = nameof(GraphicsStrings.Pen_DashArray), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Beutl.Collections.CoreList<float>?> DashArray { get; } = Property.CreateExpression<CoreList<float>?>();

    [Display(Name = nameof(GraphicsStrings.Pen_DashOffset), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> DashOffset { get; } = Property.CreateAnimatable<float>(0);

    [Display(Name = nameof(GraphicsStrings.Pen_Thickness), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> Thickness { get; } = Property.CreateAnimatable<float>(1);

    [Display(Name = nameof(GraphicsStrings.Pen_MiterLimit), ResourceType = typeof(GraphicsStrings))]
    [UsedWhen(nameof(StrokeJoin), Media.StrokeJoin.Miter)]
    public IExpressionProperty<float> MiterLimit { get; } = Property.CreateAnimatable<float>(10);

    [Display(Name = nameof(GraphicsStrings.Pen_StrokeCap), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<StrokeCap> StrokeCap { get; } = Property.CreateExpression(Media.StrokeCap.Flat);

    [Display(Name = nameof(GraphicsStrings.Pen_StrokeJoin), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<StrokeJoin> StrokeJoin { get; } = Property.CreateExpression(Media.StrokeJoin.Miter);

    [Display(Name = nameof(GraphicsStrings.Pen_StrokeAlignment), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<StrokeAlignment> StrokeAlignment { get; } = Property.CreateExpression(Media.StrokeAlignment.Center);

    [Display(Name = nameof(GraphicsStrings.Pen_StrokeOrder), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<StrokeOrder> StrokeOrder { get; } = Property.CreateExpression(Media.StrokeOrder.AboveFill);

    [Display(Name = nameof(GraphicsStrings.Pen_TrimStart), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> TrimStart { get; } = Property.CreateAnimatable<float>(0);

    [Display(Name = nameof(GraphicsStrings.Pen_TrimEnd), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> TrimEnd { get; } = Property.CreateAnimatable<float>(100);

    [Display(Name = nameof(GraphicsStrings.Pen_TrimOffset), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> TrimOffset { get; } = Property.CreateAnimatable<float>(0);

    [Display(Name = nameof(GraphicsStrings.Pen_Offset), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> Offset { get; } = Property.CreateAnimatable<float>(0);

    public new partial class Resource
    {
        // The editor writes a dash into the list DashArray holds, which leaves the list the reconcile compares as it
        // was. The values the version stands for are kept, so that such a change still moves it, and with it every
        // stroke cached by the pen's version.
        private float[]? _dashes;
        private bool _dashesKept;
        private int _versionBeforeReconcile;

        partial void PreReconcile(Pen obj, CompositionContext context) => _versionBeforeReconcile = Version;

        partial void PostReconcile(Pen obj, CompositionContext context)
        {
            if (_dashesKept && HasDashes(DashArray))
                return;

            bool first = !_dashesKept;
            _dashes = CopyDashes(DashArray);
            _dashesKept = true;
            // A resource just made has no earlier version to move, and a pass that moved it already said so.
            if (!first && Version == _versionBeforeReconcile)
                Version++;
        }

        // Read by index, as PenHelper reads them, so a list that changes meanwhile cannot fail an enumeration.
        private static float[]? CopyDashes(CoreList<float>? dashes)
        {
            if (dashes is not { Count: > 0 })
                return null;

            var copy = new float[dashes.Count];
            for (int i = 0; i < copy.Length; i++)
                copy[i] = dashes[i];
            return copy;
        }

        private bool HasDashes(CoreList<float>? dashes)
        {
            if (dashes is not { Count: > 0 })
                return _dashes == null;
            if (_dashes == null || _dashes.Length != dashes.Count)
                return false;

            for (int i = 0; i < _dashes.Length; i++)
            {
                if (!_dashes[i].Equals(dashes[i]))
                    return false;
            }

            return true;
        }
    }
}
