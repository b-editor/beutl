using System.ComponentModel.DataAnnotations;
using System.Numerics;
using Beutl.Animation;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine.Expressions;
using Beutl.Utilities;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// A direction as one of its two angles: around the vertical axis from where z points, or up and down, where y points down.
internal class DirectionAngleAdapter(IPropertyAdapter<Vector3> inner, bool isVertical) : IPropertyAdapter<Vector3>, IAdapterForOthers
{
    private static readonly Attribute[] s_attributes =
        [new UnitAttribute(PropertyUnit.Degrees), new DisplayFormatAttribute { DataFormatString = "0.##" }, new NumberStepAttribute(1, 0.1)];

    public bool IsVertical => isVertical;

    public Type ImplementedType => inner.ImplementedType;

    public Type PropertyType => inner.PropertyType;

    public string DisplayName => isVertical ? GraphicsStrings.Direction_Vertical : GraphicsStrings.Direction_Horizontal;

    public string? Description => inner.Description;

    public bool IsReadOnly => inner.IsReadOnly;

    public object? GetDefaultValue() => inner.GetDefaultValue();

    public IProperty? GetEngineProperty() => inner.GetEngineProperty();

    public Attribute[] GetAttributes() => s_attributes;

    public Vector3 GetValue() => inner.GetValue();

    public void SetValue(Vector3 value) => inner.SetValue(value);

    public IObservable<Vector3> GetObservable() => inner.GetObservable();

    public IPropertyAdapter CreateFor(CoreObject owner, IPropertyAdapter adapter) => adapter switch
    {
        IAnimatablePropertyAdapter<Vector3> own => new MovingDirectionAngleAdapter(own, isVertical),
        IPropertyAdapter<Vector3> own => new DirectionAngleAdapter(own, isVertical),
        _ => adapter,
    };
}

// The same of a direction that can have keyframes. The value of a keyframe has none itself.
internal sealed class MovingDirectionAngleAdapter(IAnimatablePropertyAdapter<Vector3> inner, bool isVertical)
    : DirectionAngleAdapter(inner, isVertical), IAnimatablePropertyAdapter<Vector3>
{
    public bool HasExpression => inner.HasExpression;

    public IExpression<Vector3>? Expression
    {
        get => inner.Expression;
        set => inner.Expression = value;
    }

    public IObservable<IExpression<Vector3>?> ObserveExpression => inner.ObserveExpression;

    public KeyFrameAnimation<Vector3>? Animation
    {
        get => inner.Animation;
        set => inner.Animation = value;
    }

    public IObservable<KeyFrameAnimation<Vector3>?> ObserveAnimation => inner.ObserveAnimation;
}

internal sealed class DirectionAngleEditorViewModel : PropertyEditorViewModel<Vector3, float>
{
    // Short of straight up and down by less than is seen, where the vector would lose the angle around the axis.
    private const float SteepestAngle = 89.999f;

    public DirectionAngleEditorViewModel(DirectionAngleAdapter adapter) : base(adapter)
    {
        // A reset, too, leaves the other angle and the length.
        DefaultValueOverride = _ => adapter.GetDefaultValue() is Vector3 value ? Turn(GetEditingValue(), ToEdit(value)) : null;
    }

    // The constructor of the base asks for it already.
    private bool IsVertical => ((DirectionAngleAdapter)PropertyAdapter).IsVertical;

    protected override bool CanEditUnderExpression => true;

    // Each of the two angles would show all three numbers. The graph editor splits the direction, and the angles then edit what it has.
    public override bool CanSeparateComponents => false;

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (visitor is not NumberEditor<float> editor || IsDisposed) return;

        DragSession.Connect(editor, this, EndPreview, CompleteElementRepair);
        VectorEditorBindingHelper.ApplyNumberAttributes<float>(
            PropertyAdapter,
            (large, small) => (editor.LargeChange, editor.SmallChange) = (large, small),
            format => editor.NumberFormat = format);
        if (editor is NumberSliderEditor<float> slider) slider.ShowsRange = false;
    }

    // The value before the edit is the vector itself, which its angles give only nearly.
    public override void ConfirmEdit(float oldValue, float newValue)
    {
        if (!IsDisposed) SetValue(GetEditingValue(), FromEdit(newValue));
    }

    protected override float ToEdit(Vector3 value)
    {
        (float horizontal, float vertical) = ToAngles(value);
        return IsVertical ? vertical : horizontal;
    }

    protected override Vector3 FromEdit(float edit) => Turn(ShownValue.Value, edit);

    // What another element has, or what is under an expression, takes this angle and keeps the other one and its length.
    protected override Vector3 ReplaceUnderExpression(Vector3 underlying, Vector3 shown, Vector3 input) => Turn(underlying, ToEdit(input));

    private Vector3 Turn(Vector3 direction, float angle)
    {
        (float horizontal, float vertical) = ToAngles(direction);
        if (IsVertical) vertical = angle;
        else horizontal = angle;

        float length = direction.Length();
        return ToVector(horizontal, vertical) * (length > 0 && float.IsFinite(length) ? length : 1);
    }

    internal static (float Horizontal, float Vertical) ToAngles(Vector3 direction)
    {
        float vertical = MathUtilities.Rad2Deg(MathF.Atan2(direction.Y, MathF.Sqrt((direction.X * direction.X) + (direction.Z * direction.Z))));
        return (MathUtilities.Rad2Deg(MathF.Atan2(direction.X, direction.Z)), MathF.Abs(vertical) >= SteepestAngle - 0.0005f ? MathF.Round(vertical) : vertical);
    }

    internal static Vector3 ToVector(float horizontal, float vertical)
    {
        (float sin, float cos) = MathF.SinCos(MathUtilities.Deg2Rad(Math.Clamp(vertical, -SteepestAngle, SteepestAngle)));
        (float x, float z) = MathF.SinCos(MathUtilities.Deg2Rad(horizontal));
        return new Vector3(x * cos, sin, z * cos);
    }
}
