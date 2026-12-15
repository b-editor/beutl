using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Editor.Components.SceneSettingsTab.ViewModels;

namespace Beutl.Editor.Components.SceneSettingsTab.Views;

internal sealed partial class SceneInputConnectionsView : UserControl
{
    public SceneInputConnectionsView()
    {
        InitializeComponent();
    }

    private void Entry_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: SceneInputConnectionViewModel entry })
            entry.Reveal();
    }

    private void Unlink_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: SceneInputConnectionViewModel entry })
            entry.Unlink();
    }
}
