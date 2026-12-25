using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.Views;

namespace Beutl.Editor.Components.ChannelMapProperties.Views;

public sealed partial class ChannelMapEditor : UserControl, IFieldView
{
    public ChannelMapEditor()
    {
        InitializeComponent();
        ExpandTransitionHelper.Attach(expandToggle, content);
    }

    void IFieldView.ShowAsField()
    {
        expandToggle.Margin = default;
        menu.Margin = default;
        rows.Spacing = PropertyFieldsPanel.Gap;
        FormatEditor.EditorStyle = PropertyEditorStyle.Field;
        FormatEditor.MenuContent = null;
        channels.ItemsPanel = FieldLayout.Rows;
        channels.ItemTemplate = (IDataTemplate)Resources["ChannelField"]!;
    }
}
