using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.ViewModels;

namespace Beutl.Views;

// A project on another computer, in place of an editor.
internal sealed partial class OtherProjectView : UserControl
{
    public OtherProjectView()
    {
        InitializeComponent();
    }

    private void OnActionClick(object? sender, RoutedEventArgs e) => (DataContext as OtherProjectViewModel)?.Notice.Value?.Action?.Invoke();
}
