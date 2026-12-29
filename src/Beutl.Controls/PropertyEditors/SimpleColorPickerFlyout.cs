using Avalonia.Media;

namespace Beutl.Controls.PropertyEditors;

public sealed class SimpleColorPickerFlyout : DraggablePickerFlyout<SimpleColorPicker>
{
    private ColorPaletteService? _palettes;
    private Color _openColor;
    private bool _confirmed;

    public SimpleColorPickerFlyout()
    {
        Confirmed += (_, _) => _confirmed = true;
        ColorPicker.Classes.Add("tall");
    }

    protected override void OnOpened()
    {
        base.OnOpened();
        _palettes = ColorPaletteService.GetService(Popup);
        _openColor = ColorPicker.Color;
        _confirmed = false;
    }

    // What the flyout applied joins the recent colors: a confirmed color, or, without buttons, where every change
    // applies at once, the color it closes with.
    protected override void OnClosed()
    {
        base.OnClosed();
        Color color = ColorPicker.Color;
        if (color != _openColor && (_confirmed || !ShouldShowConfirmationButtons()))
        {
            _palettes?.AddRecentColor(color);
        }

        _palettes = null;
    }
}
