using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Beutl.Editor.Components.Clipping;

internal sealed partial class SoundClippingRow : UserControl
{
    public SoundClippingRow()
    {
        InitializeComponent();
    }

    private void OnLinkClick(object? sender, RoutedEventArgs e) => (DataContext as SoundClippingViewModel)?.Lower();
}
