using System.ComponentModel.DataAnnotations;
using System.Reactive;
using Beutl.Animation;
using Beutl.Editor.Services;
using Beutl.Media;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// An adapter that edits a property in a way of its own, which the like objects of other elements that are edited with it take too.
internal interface IAdapterForOthers
{
    // The one for owner, whose property adapter edits.
    IPropertyAdapter CreateFor(CoreObject owner, IPropertyAdapter adapter);
}

// The angle of a linear gradient, which its two points make.
internal sealed class GradientAngleAdapter(Func<float> read, Action<float> write, IObservable<Unit> changes) : IPropertyAdapter<float>
{
    private static readonly Attribute[] s_attributes =
        [new UnitAttribute(PropertyUnit.Degrees), new DisplayFormatAttribute { DataFormatString = "0.#" }];

    public Type ImplementedType => typeof(LinearGradientBrush);

    public Type PropertyType => typeof(float);

    public string DisplayName => GraphicsStrings.Angle;

    public string? Description => null;

    public bool IsReadOnly => false;

    public object? GetDefaultValue() => null;

    public Attribute[] GetAttributes() => s_attributes;

    public float GetValue() => read();

    public void SetValue(float value) => write(value);

    public IObservable<float> GetObservable() => changes.StartWith(Unit.Default).Select(_ => read()).DistinctUntilChanged();
}

// How opaque a solid brush is: its own opacity times that of its color, so that one number says what shows through. The first
// edit puts all of it into the brush and makes the color opaque. While the color moves or follows something, its opacity is a
// matter of its own.
internal sealed class SolidOpacityAdapter(SolidColorBrush brush, IAnimatablePropertyAdapter<float> opacity)
    : IAnimatablePropertyAdapter<float>, IAdapterForOthers
{
    public IPropertyAdapter CreateFor(CoreObject owner, IPropertyAdapter adapter)
        => owner is SolidColorBrush other && adapter is IAnimatablePropertyAdapter<float> own ? new SolidOpacityAdapter(other, own) : adapter;

    public Type ImplementedType => opacity.ImplementedType;

    public Type PropertyType => opacity.PropertyType;

    public string DisplayName => opacity.DisplayName;

    public string? Description => opacity.Description;

    public bool IsReadOnly => opacity.IsReadOnly;

    public bool HasExpression => opacity.HasExpression;

    public IExpression<float>? Expression
    {
        get => opacity.Expression;
        set => opacity.Expression = value;
    }

    public IObservable<IExpression<float>?> ObserveExpression => opacity.ObserveExpression;

    // The keyframes begin with the number that shows, which the brush also has once they are gone again.
    public KeyFrameAnimation<float>? Animation
    {
        get => opacity.Animation;
        set
        {
            if (value is not null) SetValue(GetValue());
            opacity.Animation = value;
        }
    }

    public IObservable<KeyFrameAnimation<float>?> ObserveAnimation => opacity.ObserveAnimation;

    public object? GetDefaultValue() => opacity.GetDefaultValue();

    public IProperty? GetEngineProperty() => opacity.GetEngineProperty();

    public float GetValue() => opacity.GetValue() * ColorOpacity();

    // With keyframes value is that of one of them, which the color's opacity is not in.
    public void SetValue(float value)
    {
        if (ColorOpacity() < 1)
        {
            Color color = brush.Color.Value;
            brush.Color.Value = Color.FromRgb(color.R, color.G, color.B);
        }

        opacity.SetValue(value);
    }

    public IObservable<float> GetObservable()
        => opacity.GetObservable()
            .CombineLatest(AnimationOperations.ObserveChanges(brush.Color), (value, _) => value * ColorOpacity())
            .DistinctUntilChanged();

    // Whether the number is all there is of the opacity. That of the color is no part of it while the color moves or follows
    // something, or once the opacity does so.
    public static bool IsWhole(SolidColorBrush brush)
        => IsStill(brush.Color) && (IsStill(brush.Opacity) || brush.Color.Value.A == 255);

    private static bool IsStill<T>(IExpressionProperty<T> property) => !property.HasExpression && property.GetPropertyAnimation() is null;

    // What of the color's opacity is in the number.
    private float ColorOpacity() => IsStill(brush.Color) && IsStill(brush.Opacity) ? brush.Color.Value.A / 255f : 1;
}
