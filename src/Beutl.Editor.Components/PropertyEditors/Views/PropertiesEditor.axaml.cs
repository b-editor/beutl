using Avalonia.Controls;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.PropertyEditors.ViewModels;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public partial class PropertiesEditor : UserControl
{
    public PropertiesEditor()
    {
        InitializeComponent();
    }

    // What the first property shows, once the rows exist: its row, or a row for each part of a pair kept apart.
    public Control? FirstItem => items.ContainerFromIndex(0);

    // Leaves out the menu of each property editor, as the output settings do.
    public bool HideMenu
    {
        get => ReferenceEquals(items.ItemTemplate, PropertyEditorContextToViewConverter.HideMenu);
        set =>
            items.ItemTemplate = value
                ? PropertyEditorContextToViewConverter.HideMenu
                : PropertyEditorContextToViewConverter.Instance;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        // An object in the element panel shows its properties as the panel does.
        if (DataContext is PropertiesEditorViewModel { Surface: PropertyEditorSurface.Field })
        {
            items.ItemTemplate = PropertyEditorContextToViewConverter.Field;
            items.ItemsPanel = PropertyFieldsPanel.Template;
        }
    }
}
