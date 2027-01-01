using System.ComponentModel.DataAnnotations;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Language;

namespace Beutl.Graphics.Transformation;

[Display(Name = nameof(Strings.Brush_Reference), ResourceType = typeof(Strings))]
public sealed partial class TransformPresenter : Transform, IPresenter<Transform>
{
    public TransformPresenter()
    {
        ScanProperties<TransformPresenter>();
    }

    [Display(Name = nameof(Strings.Brush_Reference), ResourceType = typeof(Strings))]
    public IExpressionProperty<Transform?> Target { get; } = Property.CreateReference<Transform?>();

    // A disabled target applies nothing here either, as a drawable's or a filter effect's presenter draws nothing for one.
    public override Matrix CreateMatrix(CompositionContext context)
    {
        var target = ResourceReconciler.EvaluateValue(context, Target, out StandInClock? standInClock);
        if (target == null || !target.IsEnabled.Value)
            return Matrix.Identity;

        using (ResourceReconciler.StandInClockScope.Enter(context, standInClock))
            return target.CreateMatrix(context);
    }
}
