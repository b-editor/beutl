using Avalonia.Controls;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public sealed partial class MeshWarpGridEditor : UserControl, IFieldView
{
    public MeshWarpGridEditor() => InitializeComponent();

    void IFieldView.ShowAsField()
    {
        row.IsVisible = false;
        field.IsVisible = true;
        new PropertyEditorMenu { IsField = true, DataContext = DataContext }.OpenFrom(this);
    }
}
