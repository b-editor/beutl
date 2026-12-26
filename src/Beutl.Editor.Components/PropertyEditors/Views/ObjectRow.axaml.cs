using Avalonia.Interactivity;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// A row of the element panel for an object of a list, such as an effect or a transform. Its fields open in place.
public sealed partial class ObjectRow : PresenterListItemEditor
{
    public ObjectRow()
    {
        InitializeComponent();
        AttachParts(reorderHandle, content, presenterEditor);
        FieldLayout.FitGrip(presenterEditor);
        FieldLayout.Indent(rows);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is PropertyEditorViewModel viewModel)
            viewModel.TellsType = false;
    }

    private void SelectClick(object? sender, RoutedEventArgs e)
    {
        (DataContext as FilterEffectEditorViewModel)?.SelectEffect();
    }

    private void ResetClick(object? sender, RoutedEventArgs e)
    {
        (DataContext as IObjectRowViewModel)?.ResetProperties();
    }
}
