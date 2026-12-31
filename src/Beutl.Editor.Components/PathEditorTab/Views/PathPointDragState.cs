using Avalonia.Controls.Primitives;

using Beutl.Animation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Media;

using BtlPoint = Beutl.Graphics.Point;
using BtlVector = Beutl.Graphics.Vector;

namespace Beutl.Editor.Components.PathEditorTab.Views;

public sealed class PathPointDragState
{
    public PathPointDragState(
        IExpressionProperty<BtlPoint> property,
        PathSegment target,
        KeyFrame<BtlPoint>? previous,
        KeyFrame<BtlPoint>? next,
        MediaTime time = default)
    {
        _time = time;
        _startValue = property.Evaluate(new EvaluationContext(time));
        Previous = previous;
        Next = next;
        Property = property;
        Target = target;
        OldPreviousValue = previous?.Value.Value ?? default;
        OldNextValue = next?.Value.Value ?? default;
        OldValue = property.Value;
        Animation = property.GetKeyFrameAnimation() as KeyFrameAnimation<BtlPoint>;
    }

    internal AddedKeyFrames Easings { get; } = new();

    private readonly MediaTime _time;
    private readonly BtlPoint _startValue;

    public KeyFrameAnimation<BtlPoint>? Animation { get; }

    public KeyFrame<BtlPoint>? Previous { get; }

    public KeyFrame<BtlPoint>? Next { get; }

    public Thumb? Thumb { get; set; }

    public IExpressionProperty<BtlPoint> Property { get; }

    public PathSegment Target { get; }

    public BtlPoint OldPreviousValue { get; }

    public BtlPoint OldNextValue { get; }

    public BtlPoint OldValue { get; }

    public BtlPoint GetInterpolatedValue(MediaTime currentTime)
    {
        var ctx = new CompositionContext(currentTime);
        return Property.Evaluate(ctx);
    }

    // Call before a write to the pair. An undo leaves a drag or a held arrow key running and gives the keyframes back the
    // easings they had, so this holds the parts beside them unless they are held as they are now.
    internal void Hold()
    {
        if (Animation != null) Easings.HoldForDelta(Animation, Previous, Next);
    }

    public void MoveFromStart(BtlVector delta)
    {
        if (Property.GetPropertyAnimation() is IComponentAnimation<BtlPoint> components)
        {
            BtlVector change = PathEditorHelper.Round(_startValue + delta) - GetInterpolatedValue(_time);
            components.TransformValues(value => value + change, _time);
        }
        else if (Previous == null && Next == null)
            Property.Value = PathEditorHelper.Round(OldValue + delta);
        else
        {
            Hold();
            if (Previous != null) Previous.Value.Value = OldPreviousValue + delta;
            if (Next != null) Next.Value.Value = OldNextValue + delta;
            Easings.FitEasings();
        }
    }

    public void Move(BtlVector delta)
    {
        if (Property.GetPropertyAnimation() is IComponentAnimation<BtlPoint> components)
        {
            components.TransformValues(value => PathEditorHelper.Round(value + delta), _time);
        }
        else if (Previous == null && Next == null)
        {
            BtlPoint p = Property.Value + delta;
            p = PathEditorHelper.Round(p);

            Property.Value = p;
        }
        else
        {
            Hold();
            if (Previous != null) Previous.Value.Value += delta;

            if (Next != null) Next.Value.Value += delta;
            Easings.FitEasings();
        }
    }
}
