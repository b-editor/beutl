using Avalonia;
using Beutl.Controls.PropertyEditors;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public sealed class RelativeRectEditorViewModel(IPropertyAdapter<Graphics.RelativeRect> property)
    : RelativeValueEditorViewModel<Graphics.RelativeRect>(property)
{
    private protected override Graphics.RelativeRect United(Graphics.RelativeRect value)
        => new(value.Rect.X, value.Rect.X, value.Rect.X, value.Rect.X, value.Unit);

    protected override Graphics.RelativeUnit GetUnit(Graphics.RelativeRect value) => value.Unit;

    protected override Graphics.RelativeRect WithUnit(Graphics.RelativeRect value, Graphics.RelativeUnit unit)
        => new(value.Rect, unit);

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
