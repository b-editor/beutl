using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.ViewModels;

namespace Beutl.Views;

// The picture of a project on another computer, below what there is to say about that computer.
internal sealed partial class OtherProjectPreview : UserControl
{
    public OtherProjectPreview()
    {
        InitializeComponent();
    }

    private void OnActionClick(object? sender, RoutedEventArgs e) => (DataContext as OtherProjectViewModel)?.Notice.Value?.Action?.Invoke();
}
