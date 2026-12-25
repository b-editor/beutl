using Avalonia;
using Beutl.Controls.PropertyEditors;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public sealed class RelativePointEditorViewModel(IPropertyAdapter<Graphics.RelativePoint> property)
    : RelativeValueEditorViewModel<Graphics.RelativePoint>(property)
{
    private protected override Graphics.RelativePoint United(Graphics.RelativePoint value)
        => new(value.Point.X, value.Point.X, value.Unit);

    protected override Graphics.RelativeUnit GetUnit(Graphics.RelativePoint value) => value.Unit;

    protected override Graphics.RelativePoint WithUnit(Graphics.RelativePoint value, Graphics.RelativeUnit unit)
        => new(value.Point, unit);

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (visitor is RelativePointEditor editor && !Disposables.IsDisposed)
        {
            editor.Bind(Vector2Editor.IsUniformProperty, IsUniformEditorEnabled.ToBinding())
                .DisposeWith(Disposables);
        }
    }
}
