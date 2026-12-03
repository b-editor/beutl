using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Beutl.Editor.Components.Helpers;
using Beutl.Services;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Views;

public partial class TitleBreadcrumbBar : UserControl
{
    private INotificationService Notifications => (DataContext as TitleBreadcrumbBarViewModel)?.Notifications
        ?? Beutl.Controls.ControlNotifications.GetOrDefault(this);

    public TitleBreadcrumbBar()
    {
        InitializeComponent();
    }

    private async void OnButtonClick(object? sender, RoutedEventArgs e)
    {
        // Commandプロパティを使わない理由
        // - flyout.Hideを実行するとbuttonのDataContextとCommandがnullになり実行されなくなってしまうため
        Func<Task>? execute = null;
        if (sender is Button button && DataContext is TitleBreadcrumbBarViewModel viewModel)
        {
            switch (button.Tag)
            {
                case "OpenFile":
                    execute = () => viewModel.OpenFile.ExecuteAsync(null!);
                    break;
                case "NewScene":
                    execute = () => viewModel.NewScene.ExecuteAsync(null!);
                    break;
            }
        }

        if (FileButton.Flyout is Flyout flyout)
        {
            flyout.Hide();
        }

        if (execute is not null)
        {
            try
            {
                await execute();
            }
            catch (Exception ex)
            {
                await ex.Handle(Notifications);
            }
        }
    }

    private async void OnRenameProjectClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TitleBreadcrumbBarViewModel viewModel || !viewModel.IsProjectOpened.Value)
            return;

        try
        {
            await viewModel.RenameProjectAsync();
        }
        catch (Exception ex)
        {
            await ex.Handle(Notifications);
        }
    }

    private async void OnRenameFileClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { DataContext: EditorTabItem tabItem }
            || DataContext is not TitleBreadcrumbBarViewModel viewModel)
        {
            return;
        }

        if (FileButton.Flyout is Flyout flyout)
        {
            flyout.Hide();
        }

        try
        {
            await viewModel.RenameSceneAsync(tabItem);
        }
        catch (Exception ex)
        {
            await ex.Handle(Notifications);
        }
    }

    private void OnListBoxTapped(object? sender, TappedEventArgs e)
    {
        if (FileButton.Flyout is not Flyout flyout) return;
        if (e.Source is StyledElement source
            && !source.GetSelfAndLogicalAncestors().Any(i => i is Button)
            && source.GetSelfAndLogicalAncestors().Any(i => i is ListBoxItem))
        {
            flyout.Hide();
        }
    }
}
