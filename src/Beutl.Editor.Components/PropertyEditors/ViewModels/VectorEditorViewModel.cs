using System.Numerics;
using System.Runtime.CompilerServices;
using Avalonia;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.PropertyEditors;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// The editor of a value with two to four TElement components, such as a point or a rectangle, which a
// Vector2Editor, Vector3Editor or Vector4Editor edits; headers name the components, or the editor's theme does.
public class VectorEditorViewModel<TValue, TElement, TEdit>(
    IPropertyAdapter<TValue> property,
    Func<TValue, TEdit> toEdit,
    Func<TEdit, TValue> fromEdit,
    params string[] headers
) : PropertyEditorViewModel<TValue, TEdit>(property), IConfigureUniformEditor, IVectorNumbers
    where TElement : INumber<TElement>
{
    // Whether the numbers are the corners of a box, which headers then name only to a screen reader.
    internal bool AreCorners { get; init; }

    internal bool IsSize { get; init; }

    internal bool StartsAsOne { get; init; }

    bool IVectorNumbers.IsSize => IsSize;

    bool IVectorNumbers.StartsAsOne => StartsAsOne;

    IObservable<bool> IVectorNumbers.AreSame =>
        EditValue.Select(value => EqualityComparer<TEdit>.Default.Equals(value, United(value))).DistinctUntilChanged();

    void IVectorNumbers.Unite()
    {
        if (Mirrors((editor, _) => ((IVectorNumbers)editor).Unite()))
            return;

        TValue value = GetEditingValue()!;
        SetValue(value, fromEdit(United(toEdit(value))));
    }

    private static TEdit United(TEdit value) =>
        value switch
        {
            ValueTuple<TElement, TElement> two => (TEdit)(object)(two.Item1, two.Item1),
            ValueTuple<TElement, TElement, TElement> three => (TEdit)(object)(three.Item1, three.Item1, three.Item1),
            ValueTuple<TElement, TElement, TElement, TElement> four => (TEdit)
                (object)(four.Item1, four.Item1, four.Item1, four.Item1),
            _ => value,
        };

    protected override bool CanEditUnderExpression => true;

    // Each field shows its component of the expression's result; typing in one keeps the others' own values.
    protected override TValue ReplaceUnderExpression(TValue underlying, TValue shown, TValue input) =>
        Beutl.Animation.ComponentAnimations.ReplaceEditedComponents(underlying, shown, input);

    protected override TValue ReplaceUnderExpression(
        TValue underlying,
        TValue shown,
        TValue input,
        int editedComponents
    ) => Beutl.Animation.ComponentAnimations.ReplaceEditedComponents(underlying, input, editedComponents);

    public ReactivePropertySlim<bool> IsUniformEditorEnabled { get; } = new();

    protected override TEdit ToEdit(TValue value) => toEdit(value);

    protected override TValue FromEdit(TEdit edit) => fromEdit(edit);

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (Disposables.IsDisposed)
            return;

        if (visitor is VectorEditorBase vector)
        {
            vector.HapticReferenceValues =
                GetDefaultValue() is TValue value && ToEdit(value) is ITuple tuple ? tuple : null;
            vector.MarksCorners = AreCorners;
            DragSession.Connect(vector, this, EndPreview, CompleteElementRepair);
        }

        switch (visitor)
        {
            case Vector2Editor<TElement> editor:
                VectorEditorBindingHelper.ApplyNumberAttributes(editor, PropertyAdapter);
                if (headers.Length == 2)
                    (editor.FirstHeader, editor.SecondHeader) = (headers[0], headers[1]);
                BindUniform(editor, Vector2Editor.IsUniformProperty);
                break;

            case Vector3Editor<TElement> editor:
                VectorEditorBindingHelper.ApplyNumberAttributes(editor, PropertyAdapter);
                if (headers.Length == 3)
                    (editor.FirstHeader, editor.SecondHeader, editor.ThirdHeader) = (
                        headers[0],
                        headers[1],
                        headers[2]
                    );
                BindUniform(editor, Vector3Editor.IsUniformProperty);
                break;

            case Vector4Editor<TElement> editor:
                VectorEditorBindingHelper.ApplyNumberAttributes(editor, PropertyAdapter);
                if (headers.Length == 4)
                {
                    (editor.FirstHeader, editor.SecondHeader, editor.ThirdHeader, editor.FourthHeader) = (
                        headers[0],
                        headers[1],
                        headers[2],
                        headers[3]
                    );
                }

                BindUniform(editor, Vector4Editor.IsUniformProperty);
                break;
        }
    }

    private void BindUniform(VectorEditorBase editor, AvaloniaProperty<bool> property)
    {
        editor.Bind(property, IsUniformEditorEnabled.ToBinding()).DisposeWith(Disposables);
    }
}

// The vector editors of the built-in value types.
internal static class VectorEditors
{
    public static VectorEditorViewModel<Media.PixelPoint, int, (int, int)> PixelPoint(
        IPropertyAdapter<Media.PixelPoint> p
    ) => new(p, v => (v.X, v.Y), e => new(e.Item1, e.Item2), "X", "Y");

    public static VectorEditorViewModel<Media.PixelSize, int, (int, int)> PixelSize(
        IPropertyAdapter<Media.PixelSize> p
    ) =>
        new(p, v => (v.Width, v.Height), e => new(e.Item1, e.Item2), Strings.Width, Strings.Height)
        {
            IsSize = true,
            StartsAsOne = true,
        };

    public static VectorEditorViewModel<Graphics.Point, float, (float, float)> Point(
        IPropertyAdapter<Graphics.Point> p
    ) => new(p, v => (v.X, v.Y), e => new(e.Item1, e.Item2), "X", "Y");

    public static VectorEditorViewModel<Graphics.Size, float, (float, float)> Size(IPropertyAdapter<Graphics.Size> p) =>
        new(p, v => (v.Width, v.Height), e => new(e.Item1, e.Item2), Strings.Horizontal, Strings.Vertical)
        {
            IsSize = true,
            StartsAsOne = true,
        };

    public static VectorEditorViewModel<Graphics.Vector, float, (float, float)> Vector(
        IPropertyAdapter<Graphics.Vector> p
    ) => new(p, v => (v.X, v.Y), e => new(e.Item1, e.Item2), "X", "Y");

    public static VectorEditorViewModel<Vector2, float, (float, float)> Vector2(IPropertyAdapter<Vector2> p) =>
        new(p, v => (v.X, v.Y), e => new(e.Item1, e.Item2), "X", "Y") { IsSize = IsRatio(p), StartsAsOne = IsRatio(p) };

    // The scale of an object in space is a row of the same table as its position and its rotation.
    public static VectorEditorViewModel<Vector3, float, (float, float, float)> Vector3(IPropertyAdapter<Vector3> p) =>
        new(p, v => (v.X, v.Y, v.Z), e => new(e.Item1, e.Item2, e.Item3), "X", "Y", "Z") { IsSize = IsRatio(p) };

    public static VectorEditorViewModel<Media.PixelRect, int, (int, int, int, int)> PixelRect(
        IPropertyAdapter<Media.PixelRect> p
    ) =>
        new(
            p,
            v => (v.X, v.Y, v.Width, v.Height),
            e => new(e.Item1, e.Item2, e.Item3, e.Item4),
            "X",
            "Y",
            Strings.Width,
            Strings.Height
        );

    public static VectorEditorViewModel<Graphics.Rect, float, (float, float, float, float)> Rect(
        IPropertyAdapter<Graphics.Rect> p
    ) =>
        new(
            p,
            v => (v.X, v.Y, v.Width, v.Height),
            e => new(e.Item1, e.Item2, e.Item3, e.Item4),
            "X",
            "Y",
            Strings.Width,
            Strings.Height
        );

    public static VectorEditorViewModel<Vector4, float, (float, float, float, float)> Vector4(
        IPropertyAdapter<Vector4> p
    ) => new(p, v => (v.X, v.Y, v.Z, v.W), e => new(e.Item1, e.Item2, e.Item3, e.Item4), "X", "Y", "Z", "W");

    public static VectorEditorViewModel<Graphics.Thickness, float, (float, float, float, float)> Thickness(
        IPropertyAdapter<Graphics.Thickness> p
    ) =>
        new(
            p,
            v => (v.Left, v.Top, v.Right, v.Bottom),
            e => new(e.Item1, e.Item2, e.Item3, e.Item4),
            Strings.Left,
            Strings.Top,
            Strings.Right,
            Strings.Bottom
        )
        {
            IsSize = true,
            StartsAsOne = true,
        };

    public static VectorEditorViewModel<Media.CornerRadius, float, (float, float, float, float)> CornerRadius(
        IPropertyAdapter<Media.CornerRadius> p
    ) =>
        new(
            p,
            v => (v.TopLeft, v.TopRight, v.BottomRight, v.BottomLeft),
            e => new(e.Item1, e.Item2, e.Item3, e.Item4),
            Strings.TopLeft,
            Strings.TopRight,
            Strings.BottomRight,
            Strings.BottomLeft
        )
        {
            IsSize = true,
            StartsAsOne = true,
            AreCorners = true,
        };

    // A scale, which is as many times as large in every direction.
    private static bool IsRatio(IPropertyAdapter property) =>
        property.GetAttributes().OfType<UnitAttribute>().Any(attribute => attribute.Unit == PropertyUnit.Ratio);
}
