using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Editor.Components.PropertyEditors.ViewModels;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// Says in the head of the movement window which part of the animation is shown, and goes to the ones beside it.
internal sealed partial class MovementPartSwitcher : UserControl
{
    public MovementPartSwitcher()
    {
        InitializeComponent();
    }

    private void PreviousClick(object? sender, RoutedEventArgs e) => (DataContext as MovementViewModel)?.GoToPrevious();

    private void NextClick(object? sender, RoutedEventArgs e) => (DataContext as MovementViewModel)?.GoToNext();
}
