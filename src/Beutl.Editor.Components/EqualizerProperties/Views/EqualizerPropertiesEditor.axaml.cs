using Avalonia.Controls;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.PropertyEditors.Views;

namespace Beutl.Editor.Components.EqualizerProperties.Views;

public sealed partial class EqualizerPropertiesEditor : UserControl
{
    public EqualizerPropertiesEditor()
        : this(PropertyEditorSurface.Panel) { }

    internal EqualizerPropertiesEditor(PropertyEditorSurface surface)
    {
        bool isField = surface == PropertyEditorSurface.Field;
        Resources["ViewModelToViewConverter"] = isField
            ? PropertyEditorContextToViewConverter.Field
            : PropertyEditorContextToViewConverter.Instance;
        InitializeComponent();
        if (!isField)
            return;

        contentPanel.Spacing = bandRows.Spacing = PropertyFieldsPanel.Gap;
        curveEditor.Margin = default;
    }
}
