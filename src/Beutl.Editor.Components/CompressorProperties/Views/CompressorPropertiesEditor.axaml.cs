using Avalonia.Controls;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.PropertyEditors.Views;

namespace Beutl.Editor.Components.CompressorProperties.Views;

public sealed partial class CompressorPropertiesEditor : UserControl
{
    public CompressorPropertiesEditor()
        : this(PropertyEditorSurface.Panel) { }

    internal CompressorPropertiesEditor(PropertyEditorSurface surface)
    {
        Resources["ViewModelToViewConverter"] = PropertyEditorContextToViewConverter.Instance;
        InitializeComponent();
        if (surface != PropertyEditorSurface.Field)
            return;

        rows.Spacing = PropertyFieldsPanel.Gap;
        curve.Margin = default;
        properties.ItemsPanel = PropertyFieldsPanel.Template;
        properties.ItemTemplate = PropertyEditorContextToViewConverter.Field;
    }
}
