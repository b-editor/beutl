using Avalonia;
using Avalonia.Controls;
using Beutl.Controls.Converters;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The axes of a variable font, a field each. Those that are the font's own open below a heading when they are many.
public sealed partial class FontAxesEditor : UserControl, IFieldView
{
    public FontAxesEditor()
    {
        InitializeComponent();
        fields.ItemTemplate = otherFields.ItemTemplate = PropertyEditorContextToViewConverter.Instance;
        ExpandTransitionHelper.Attach(othersToggle, otherFields);
    }

    void IFieldView.ShowAsField()
    {
        title.IsVisible = false;
        // The panel leaves the whole editor out then.
        none.Opacity = 0;
        fields.ItemsPanel = otherFields.ItemsPanel = PropertyFieldsPanel.Template;
        fields.ItemTemplate = otherFields.ItemTemplate = PropertyEditorContextToViewConverter.Field;
        others.Margin = new Thickness(0, 8, 0, 0);
    }
}
