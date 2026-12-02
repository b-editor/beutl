using Avalonia.Interactivity;
using Beutl.Editor.Components.VersionControl.Views;
using Beutl.Editor.Components.VersionControlTab.ViewModels;

namespace Beutl.Editor.Components.VersionControlTab.Views;

internal sealed partial class ConnectRemoteDialog : OperationDialog
{
    public ConnectRemoteDialog()
    {
        InitializeComponent();
    }

    private async void SignIn_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ConnectRemoteDialogViewModel vm)
            await vm.Picker.SignInAsync();
    }
}
