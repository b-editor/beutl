using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Beutl.Controls;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.PropertyEditors.ViewModels;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public partial class GraphModelNodeMemberView : UserControl
{
    public GraphModelNodeMemberView()
    {
        InitializeComponent();
        ExpandTransitionHelper.Attach(expandToggle, content, ExpandTransitionHelper.ListItemDuration);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is GraphModelNodeMemberViewModel viewModel
            && PropertiesEditorViewModel.SurfaceOf(viewModel) == PropertyEditorSurface.Field)
        {
            ShowAsFields();
        }
    }

    // In the element panel: a heading as wide as the fields below it.
    private void ShowAsFields()
    {
        Margin = new Thickness(0, 8, 0, 0);
        expandToggle[!ThemeProperty] = new DynamicResourceExtension("PropertyFieldExpanderToggleButton");
        expandToggle.Tag = null;
        Grid.SetColumnSpan(expandToggle, 2);
        treeLine.IsVisible = false;
        properties.Margin = new Thickness(0, 8, 0, 6);
        properties.ItemTemplate = PropertyEditorContextToViewConverter.Field;
        properties.ItemsPanel = PropertyFieldsPanel.Template;
    }

    public void Remove_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is GraphModelNodeMemberViewModel viewModel)
        {
            viewModel.Remove();
        }
    }

    private void RenameClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is GraphModelNodeMemberViewModel viewModel)
        {
            var flyout = new RenameFlyout()
            {
                Text = viewModel.GraphNode.Name.Value
            };

            flyout.Confirmed += OnNameConfirmed;

            flyout.ShowAt(this);
        }
    }

    private void OnNameConfirmed(object? sender, string? e)
    {
        if (sender is RenameFlyout flyout
            && DataContext is GraphModelNodeMemberViewModel viewModel)
        {
            flyout.Confirmed -= OnNameConfirmed;
            viewModel.UpdateName(e);
        }
    }
}
