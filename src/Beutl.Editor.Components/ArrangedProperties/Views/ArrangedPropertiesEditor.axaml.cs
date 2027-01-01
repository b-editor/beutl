using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.ArrangedProperties.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;

namespace Beutl.Editor.Components.ArrangedProperties.Views;

public sealed partial class ArrangedPropertiesEditor : UserControl
{
    public ArrangedPropertiesEditor()
        : this(PropertyEditorSurface.Panel)
    {
    }

    internal ArrangedPropertiesEditor(PropertyEditorSurface surface)
    {
        InitializeComponent();
        properties.ItemTemplate = details.ItemTemplate = PropertyEditorContextToViewConverter.For(surface);
        ExpandTransitionHelper.Attach(detailsToggle, details);
        if (!surface.ShowsFields()) return;

        FieldLayout.Space(rows);
        FieldLayout.Space(detailRows);
        detailsToggle.Margin = default;
        details.ItemsPanel = PropertyFieldsPanel.Template;
        properties.ItemsPanel = new FuncTemplate<Panel?>(() => new PropertyFieldsPanel { RowStarts = (DataContext as ArrangedPropertiesViewModel)?.RowStarts });
    }
}
