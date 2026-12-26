using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Beutl.Editor.Components.PropertyEditors.ViewModels;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The properties and group items of AudioEffectEditor, FilterEffectEditor and TransformEditor.
public partial class EffectEditorContent : UserControl
{
    private bool _showsFields;

    public EffectEditorContent()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (
            _showsFields
            || DataContext is not IServiceProvider services
            || PropertiesEditorViewModel.SurfaceOf(services) != PropertyEditorSurface.Field
        )
        {
            return;
        }

        // In the element panel the items of a group have the rows that those of the panel's own lists have.
        _showsFields = true;
        items.ItemTemplate = new FuncDataTemplate<object>((_, _) => new ObjectRowHost());
        FieldLayout.FitRows(items);
        FieldLayout.Indent(items);
        unsetText.Margin = new Thickness(0, PropertyFieldsPanel.Gap);
    }
}
