using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// Says which OpenType features a text sets, and opens the list of those that its font has.
internal sealed class FontFeaturesEditor : DropDownPickerEditor
{
    private Flyout? _list;

    public FontFeaturesEditor()
    {
        DropDownClick += (_, _) => OpenList();
    }

    protected override Type StyleKeyOverride => typeof(DropDownPickerEditor);

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _list?.Hide();
        base.OnDetachedFromVisualTree(e);
    }

    private void OpenList()
    {
        if (DataContext is not FontFeaturesEditorViewModel { IsDisposed: false } viewModel) return;

        _list = new Flyout
        {
            Content = new FontFeatureList { DataContext = viewModel },
            FlyoutPresenterTheme = this.FindResource("CompactFlyoutPresenterTheme") as ControlTheme,
        };
        _list.Closed += (_, _) => _list = null;
        SideWindow.Show(_list, this);
    }
}
