using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public partial class PathOperationListItemEditor : UserControl, IListItemEditor, IFieldView
{
    public PathOperationListItemEditor()
    {
        InitializeComponent();
        ExpandTransitionHelper.Attach(reorderHandle, content, ExpandTransitionHelper.ListItemDuration);
    }

    public Control? ReorderHandle => reorderHandle;

    public event EventHandler? DeleteRequested;

    void IFieldView.ShowAsField()
    {
        FieldLayout.FitHeading(reorderHandle, deleteButton, count: 1);
        properties.Margin = FieldLayout.Content;
        unsetText.Margin = new Thickness(0, PropertyFieldsPanel.Gap);
    }

    private void DeleteClick(object? sender, RoutedEventArgs e)
    {
        DeleteRequested?.Invoke(this, EventArgs.Empty);
    }
}
