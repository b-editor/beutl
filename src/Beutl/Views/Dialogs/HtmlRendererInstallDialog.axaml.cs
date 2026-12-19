using Beutl.ViewModels.Dialogs;
using FluentAvalonia.UI.Controls;

namespace Beutl.Views.Dialogs;

public partial class HtmlRendererInstallDialog : FAContentDialog
{
    public HtmlRendererInstallDialog()
    {
        InitializeComponent();
    }

    protected override Type StyleKeyOverride => typeof(FAContentDialog);

    // The one button stops an installation that is running, and closes the dialog when it is over.
    protected override void OnCloseButtonClick(FAContentDialogButtonClickEventArgs args)
    {
        base.OnCloseButtonClick(args);
        if (DataContext is HtmlRendererInstallDialogViewModel viewModel)
        {
            viewModel.Cancel();
        }
    }

    protected override void OnClosed(FAContentDialogClosedEventArgs args)
    {
        base.OnClosed(args);
        if (DataContext is HtmlRendererInstallDialogViewModel viewModel)
        {
            viewModel.Cancel();
            viewModel.Dispose();
        }
    }
}
