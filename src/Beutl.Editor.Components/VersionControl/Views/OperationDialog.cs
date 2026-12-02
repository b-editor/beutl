using Beutl.Editor.Components.VersionControl.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.VersionControl.Views;

// The primary button runs the view model's operation, and closing the dialog while it runs cancels the operation instead.
internal class OperationDialog : FAContentDialog
{
    public OperationDialog()
    {
        Closing += (_, args) =>
        {
            if (DataContext is IOperationDialogViewModel { IsBusy.Value: true } vm)
            {
                args.Cancel = true;
                vm.Cancel();
            }
        };
    }

    protected override Type StyleKeyOverride => typeof(FAContentDialog);

    protected override async void OnPrimaryButtonClick(FAContentDialogButtonClickEventArgs args)
    {
        base.OnPrimaryButtonClick(args);
        // Keep the dialog's Close button available while the operation runs.
        args.Cancel = true;
        if (DataContext is IOperationDialogViewModel vm)
        {
            await Task.Yield();
            if (await vm.RunAsync())
                Hide(FAContentDialogResult.Primary);
            else if (vm.IsCanceled)
                Hide();
        }
    }
}
