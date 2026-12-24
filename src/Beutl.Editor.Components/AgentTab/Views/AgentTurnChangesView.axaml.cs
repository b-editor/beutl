using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Editor.Components.AgentTab.ViewModels;

namespace Beutl.Editor.Components.AgentTab.Views;

// What a turn changed, under its row in the timeline: the frame before and after it, and the changes by element.
internal sealed partial class AgentTurnChangesView : UserControl
{
    public AgentTurnChangesView() => InitializeComponent();

    private void OnOpenChange(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AgentTurnChangeRow row })
            row.Open();
    }

    private async void OnOpenPicture(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AgentTurnPicture { Preview: { } preview } } button)
            await AgentImageLightbox.OpenAsync(button, preview);
    }
}
