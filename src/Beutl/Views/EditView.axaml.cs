using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Controls;
using Beutl.ViewModels;
using Dock.Avalonia.Controls;

namespace Beutl.Views;

public sealed partial class EditView : UserControl
{
    public EditView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        DockControl.PropertyChanged += (_, e) =>
        {
            // Another layout is in place at once and fades in there.
            if (e.Property == DockControl.LayoutProperty
                && e is { OldValue: not null, NewValue: not null }
                && UiMotion.CanFade(DockControl))
            {
                UiMotion.FadeIn(DockControl, UiMotion.Fast);
            }
        };
    }

    // Before the parts of the editor, which have uses of their own for Escape.
    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None
            && DataContext is EditViewModel editor && editor.Player.TryCancelRendering())
        {
            e.Handled = true;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (DataContext is EditViewModel editor)
            editor.Player.HandleEscape(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        // The editor's controls show the fonts of its scene's fork, including its project's bundled fonts.
        if (DataContext is EditViewModel editor)
            ControlFonts.SetFonts(this, editor.GetService(typeof(Beutl.Media.FontManager)) as Beutl.Media.FontManager);
        else
            ClearValue(ControlFonts.FontsProperty);
    }
}
