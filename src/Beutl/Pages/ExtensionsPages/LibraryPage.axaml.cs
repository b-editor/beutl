using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Beutl.Editor.Components.Helpers;
using Beutl.Pages.ExtensionsPages.DiscoverPages;
using Beutl.ViewModels.ExtensionsPages;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Navigation;

namespace Beutl.Pages.ExtensionsPages;

public sealed partial class LibraryPage : UserControl
{
    public LibraryPage()
    {
        InitializeComponent();
        AddHandler(FAFrame.NavigatedToEvent, OnNavigatedTo, RoutingStrategies.Direct);
    }

    private void OnNavigatedTo(object? sender, FANavigationEventArgs e)
    {
        if (e.Parameter is LibraryPageViewModel viewModel)
        {
            DataContext = viewModel;
        }
    }

    private void Package_Click(object? sender, RoutedEventArgs e)
    {
        if (
            this.FindLogicalAncestorOfType<FAFrame>() is { } frame
            && DataContext is LibraryPageViewModel viewModel
            && sender is Button button
        )
        {
            if (button.DataContext is RemoteUserPackageViewModel package)
            {
                frame.Navigate(typeof(PackageDetailsPage), package.Package);
            }
            else if (button.DataContext is LocalUserPackageViewModel localPackage)
            {
                LocalPackage_Click(button, localPackage, viewModel, frame);
            }
        }
    }

    private static async void LocalPackage_Click(
        Button button,
        LocalUserPackageViewModel localPackage,
        LibraryPageViewModel viewModel,
        FAFrame frame
    )
    {
        button.IsEnabled = false;
        try
        {
            var package = await viewModel.TryFindPackage(localPackage.Package);
            button.IsEnabled = true;
            if (package != null)
            {
                frame.Navigate(typeof(PackageDetailsPage), package);
            }
            else
            {
                await CreateLocalPackageDialog(localPackage).ShowForViewAsync(frame);
            }
        }
        catch (OperationCanceledException)
        {
            // The page was disposed while the remote lookup was pending; end navigation
            // normally instead of letting the cancellation escape the async void handler.
        }
    }

    // The only place that tells the ID of a package the store does not know, so it stays at the end of the details.
    internal static FAContentDialog CreateLocalPackageDialog(LocalUserPackageViewModel localPackage)
    {
        string name = localPackage.DisplayName.Value;
        return new FAContentDialog
        {
            Title = ExtensionsStrings.LocalPackage,
            Content =
                $"{string.Format(ExtensionsStrings.Could_not_find_a_package_from_remote, name)}\n"
                + $"Name: {name}\n"
                + $"Publisher: {localPackage.Publisher}\n"
                + $"Description: {localPackage.Package.Description}\n"
                + $"Version: {localPackage.Package.Version}\n"
                + $"WebSite: {localPackage.Package.WebSite}\n"
                + $"Package ID: {localPackage.Name}",
            CloseButtonText = Strings.Close,
        };
    }

    public void ActionButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Command: { } command } button && command.CanExecute(button.CommandParameter))
        {
            command.Execute(button.CommandParameter);
            e.Handled = true;
        }
    }

    public void Overflow_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextFlyout: { } menu } button)
        {
            menu.ShowAt(button);
            e.Handled = true;
        }
    }
}
