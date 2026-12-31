using Avalonia;
using Avalonia.Controls;

namespace Beutl.Controls;

// A few words at the end of a menu's item, such as what it would paste. In a native menu they are below its name.
public static class ItemDetail
{
    public static readonly AttachedProperty<string?> TextProperty =
        AvaloniaProperty.RegisterAttached<Control, string?>("Text", typeof(ItemDetail));

    static ItemDetail()
    {
        TextProperty.Changed.AddClassHandler<Control>(static (control, _) =>
            control.Classes.Set("detail", !string.IsNullOrEmpty(GetText(control))));
    }

    public static string? GetText(Control control) => control.GetValue(TextProperty);

    public static void SetText(Control control, string? value) => control.SetValue(TextProperty, value);
}
