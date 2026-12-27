using Avalonia.Controls;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The fields of a TransformFieldsViewModel among those of its object.
internal sealed class TransformFields : Decorator, IFieldView
{
    public TransformFields()
    {
        Child = new PlacementSection();
    }

    void IFieldView.ShowAsField()
    {
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Child!.DataContext = (DataContext as TransformFieldsViewModel)?.Placement;
    }
}
