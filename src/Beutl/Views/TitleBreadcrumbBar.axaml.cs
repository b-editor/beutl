using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data.Converters;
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
    private INotificationService Notifications =>
        (DataContext as TitleBreadcrumbBarViewModel)?.Notifications
        ?? Beutl.Controls.ControlNotifications.GetOrDefault(this);

    public TitleBreadcrumbBar()
    {
        InitializeComponent();
    }

    // Of a row: its tab, the bar's view model, and the version that tells when to ask again.
    public static readonly IMultiValueConverter CanOpenInOwnWindowConverter = RowConverter(
        static (viewModel, tab) => viewModel.CanOpenInOwnWindow(tab)
    );

    public static readonly IMultiValueConverter IsInOwnWindowConverter = RowConverter(
        static (viewModel, tab) => viewModel.IsInOwnWindow(tab)
    );

    public static readonly IMultiValueConverter IsInMainWindowConverter = RowConverter(
        static (viewModel, tab) => !viewModel.IsInOwnWindow(tab)
    );

    private static IMultiValueConverter RowConverter(Func<TitleBreadcrumbBarViewModel, EditorTabItem, bool> test) =>
        new FuncMultiValueConverter<object?, bool>(values =>
            values.ToArray() is [EditorTabItem tab, TitleBreadcrumbBarViewModel viewModel, ..] && test(viewModel, tab)
        );

    private void OnOpenInOwnWindowClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (
            sender is not Button { DataContext: EditorTabItem tabItem }
            || DataContext is not TitleBreadcrumbBarViewModel viewModel
        )
        {
            return;
        }

        if (FileButton.Flyout is Flyout flyout)
            flyout.Hide();

        viewModel.OpenInOwnWindow(tabItem);
    }

    // The user picked a row. The list keeps marking the scene of the main window when the picked one shows elsewhere.
    private void OnListBoxSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (
            sender is not ListBox list
            || DataContext is not TitleBreadcrumbBarViewModel viewModel
            || list.SelectedItem is not EditorTabItem picked
            || ReferenceEquals(picked, viewModel.SelectedTabItem.Value)
        )
        {
            return;
        }

        viewModel.Show(picked);
        if (!ReferenceEquals(list.SelectedItem, viewModel.SelectedTabItem.Value))
            list.SetCurrentValue(SelectingItemsControl.SelectedItemProperty, viewModel.SelectedTabItem.Value);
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
        if (
            sender is not Button { DataContext: EditorTabItem tabItem }
            || DataContext is not TitleBreadcrumbBarViewModel viewModel
        )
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
        if (FileButton.Flyout is not Flyout flyout)
            return;
        if (
            e.Source is StyledElement source
            && !source.GetSelfAndLogicalAncestors().Any(i => i is Button)
            && source.GetSelfAndLogicalAncestors().Any(i => i is ListBoxItem)
        )
        {
            flyout.Hide();
        }
    }
}
