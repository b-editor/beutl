using Avalonia;
using Beutl.Controls.PropertyEditors;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public sealed class RelativeRectEditorViewModel(IPropertyAdapter<Graphics.RelativeRect> property)
    : ValueEditorViewModel<Graphics.RelativeRect>(property), IConfigureUniformEditor, IRelativeUnitEditor
{
    protected override bool CanEditUnderExpression => true;

    protected override Graphics.RelativeRect ReplaceUnderExpression(
        Graphics.RelativeRect underlying, Graphics.RelativeRect shown, Graphics.RelativeRect input)
        => Beutl.Animation.ComponentAnimations.ReplaceEditedComponents(underlying, shown, input);

    protected override Graphics.RelativeRect ReplaceUnderExpression(
        Graphics.RelativeRect underlying, Graphics.RelativeRect shown, Graphics.RelativeRect input, int editedComponents)
        => Beutl.Animation.ComponentAnimations.ReplaceEditedComponents(underlying, input, editedComponents);

    public ReactivePropertySlim<bool> IsUniformEditorEnabled { get; } = new();

    IObservable<Graphics.RelativeUnit> IRelativeUnitEditor.Unit => Value.Select(value => value.Unit);

    // Each selected element puts its own rectangle in the unit.
    void IRelativeUnitEditor.SetUnit(Graphics.RelativeUnit unit)
    {
        if (Mirrors((editor, _) => ((IRelativeUnitEditor)editor).SetUnit(unit))) return;
        Graphics.RelativeRect value = GetEditingValue();
        SetValue(value, new Graphics.RelativeRect(value.Rect, unit));
    }

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (visitor is RelativeRectEditor editor && !Disposables.IsDisposed)
        {
            editor.Bind(Vector4Editor.IsUniformProperty, IsUniformEditorEnabled.ToBinding())
                .DisposeWith(Disposables);
        }
    }
}
