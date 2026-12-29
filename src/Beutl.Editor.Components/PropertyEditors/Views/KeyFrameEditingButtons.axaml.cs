using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.PropertyEditors;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The ways from a small window at a field to where the keyframes behind it are edited in full. The context is the field's
// editor.
internal sealed partial class KeyFrameEditingButtons : UserControl
{
    // The icon, the gap behind it and the edges of the button, without the room that a name has around it.
    private const double IconWidth = 16;

    public KeyFrameEditingButtons()
    {
        InitializeComponent();
        PropertyFieldsPanel.SetSharedRow(graphEditorButton, new SharedRowField(Strings.GraphEditor, IconWidth));
        PropertyFieldsPanel.SetSharedRow(inlineViewButton, new SharedRowField(Strings.InlineView, IconWidth));
    }

    // Raised after a click on one of them.
    public event EventHandler? Opened;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        inlineViewButton.IsVisible = DataContext is PropertyEditorViewModel editor && KeyFrameEditing.HasInlineView(editor);
    }

    private void GraphEditorClick(object? sender, RoutedEventArgs e) => Open(KeyFrameEditing.OpenGraphEditor);

    private void InlineViewClick(object? sender, RoutedEventArgs e) => Open(KeyFrameEditing.OpenInlineView);

    private void Open(Action<PropertyEditorViewModel> open)
    {
        if (DataContext is not PropertyEditorViewModel editor) return;

        open(editor);
        Opened?.Invoke(this, EventArgs.Empty);
    }
}
