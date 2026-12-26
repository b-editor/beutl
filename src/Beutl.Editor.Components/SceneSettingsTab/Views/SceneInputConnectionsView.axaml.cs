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

    // Raised before an entry shows its property or properties are picked, so that the popup closes first and does not take
    // the focus back.
    public event EventHandler? Leaving;

    private void Entry_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: SceneInputConnectionViewModel entry })
            return;

        Leaving?.Invoke(this, EventArgs.Empty);
        entry.Reveal();
    }

    private void Unlink_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: SceneInputConnectionViewModel entry })
            entry.Unlink();
    }

    private void Connect_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SceneInputConnectionsViewModel connections)
            return;

        Leaving?.Invoke(this, EventArgs.Empty);
        connections.PickProperties();
    }
}
