using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.ViewModels.SettingsPages;

namespace Beutl.Pages.SettingsPages;

// The "Other computers" section of the Account settings page.
public partial class OtherComputersSection : UserControl
{
    private OtherComputersSectionViewModel? _open;
    private IDisposable? _asked;

    public OtherComputersSection()
    {
        InitializeComponent();
    }

    private OtherComputersSectionViewModel? ViewModel => DataContext as OtherComputersSectionViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Follow(this.IsAttachedToVisualTree() ? ViewModel : null);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Follow(ViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Follow(null);
    }

    // The list is read while the section is shown. A computer that asks opens it, so that its buttons are in view.
    private void Follow(OtherComputersSectionViewModel? viewModel)
    {
        if (ReferenceEquals(_open, viewModel)) return;
        _asked?.Dispose();
        _open?.Close();
        _open = viewModel;
        _asked = viewModel?.IsAsked.Where(asked => asked).Subscribe(_ => Item.IsExpanded = true);
        viewModel?.Open();
    }

    private async void OnOwnNameLostFocus(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel) await viewModel.CommitOwnNameAsync();
    }

    private void OnOwnNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || ViewModel is not { } viewModel) return;
        // Handled, so that Esc takes back what was typed and does not close the settings.
        e.Handled = true;
        viewModel.RevertOwnName();
    }

    private void OnRenameClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as StyledElement)?.DataContext is not OtherComputerViewModel row) return;
        row.BeginRename();
        // The box is hidden until the row changes, and the menu gives the focus back to its button as it closes.
        Dispatcher.UIThread.Post(() =>
        {
            if (ComputerList.GetVisualDescendants().OfType<TextBox>()
                    .FirstOrDefault(box => ReferenceEquals(box.DataContext, row)) is { IsEffectivelyVisible: true } box)
            {
                box.Focus();
                box.SelectAll();
            }
        }, DispatcherPriority.Background);
    }

    private async void OnRenameKeyDown(object? sender, KeyEventArgs e)
    {
        if ((sender as StyledElement)?.DataContext is not OtherComputerViewModel row) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await row.CommitRenameAsync();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            row.CancelRename();
        }
    }
}
