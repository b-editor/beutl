using Avalonia.Controls;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public sealed partial class MeshWarpGridEditor : UserControl, IFieldView
{
    public MeshWarpGridEditor() => InitializeComponent();

    void IFieldView.ShowAsField()
    {
        row.IsVisible = false;
        field.IsVisible = true;
        var menu = new PropertyEditorMenu { IsField = true };
        menuHost.Content = menu;
        menu.OpenFrom(this);
    }
}
