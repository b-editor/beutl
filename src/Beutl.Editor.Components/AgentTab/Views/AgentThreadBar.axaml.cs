using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.AgentTab.Views;

internal sealed partial class AgentThreadBar : UserControl
{
    private AgentThreadMetadata? _actionThread;
    private Flyout ThreadPicker => (Flyout)ThreadSwitcherButton.Flyout!;
    private Flyout ThreadActionFlyout => (Flyout)FlyoutBase.GetAttachedFlyout(ThreadSwitcherButton)!;
    internal bool IsThreadPickerOpen => ThreadPicker.IsOpen;

    public AgentThreadBar()
    {
        InitializeComponent();
    }

    internal void OpenThreadPicker()
    {
        if (ThreadPicker.IsOpen)
            ThreadSearchBox.Focus();
        else
            ThreadPicker.ShowAt(ThreadSwitcherButton);
    }

    // The details of the meter hold the limits of the provider's plan too.
    private async void OnContextMeterEntered(object? sender, PointerEventArgs e)
    {
        if (DataContext is AgentTabViewModel viewModel)
            await viewModel.RequestUsageLimitsAsync();
    }

    private void OnThreadPickerOpening(object? sender, EventArgs e)
    {
        if (DataContext is AgentTabViewModel viewModel)
            viewModel.ThreadSearch = null;
    }

    private void OnThreadPickerClosed(object? sender, EventArgs e)
    {
        if (DataContext is AgentTabViewModel viewModel)
            viewModel.CancelThreadBodySearch();
    }

    private async void OnThreadPickerOpened(object? sender, EventArgs e)
    {
        ThreadSearchBox.Focus();
        if (DataContext is AgentTabViewModel viewModel)
            await viewModel.RefreshThreadsAsync();
    }

    private async void OnSelectThread(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AgentThreadRow row } && DataContext is AgentTabViewModel viewModel)
        {
            ThreadPicker.Hide();
            if (row.Thread.Id != viewModel.SelectedThread?.Id)
                await viewModel.SelectThreadAsync(row.Thread);
        }
    }

    private void OnBeginRename(object? sender, RoutedEventArgs e) => ShowThreadAction(sender, rename: true);

    private void OnBeginDelete(object? sender, RoutedEventArgs e) => ShowThreadAction(sender, rename: false);

    private async void OnToggleRowPin(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: AgentThreadRow row } && DataContext is AgentTabViewModel viewModel)
            await viewModel.SetPinnedAsync(row.Thread);
    }

    private async void OnToggleRowArchive(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: AgentThreadRow row } && DataContext is AgentTabViewModel viewModel)
            await viewModel.SetArchivedAsync(row.Thread);
    }

    private async void OnEditInstructions(object? sender, RoutedEventArgs e)
    {
        if (
            DataContext is not AgentTabViewModel viewModel
            || await viewModel.LoadInstructionsAsync() is not { } instructions
        )
            return;
        var dialog = new AgentInstructionsDialog { DataContext = instructions };
        if (await dialog.ShowForViewAsync(this) == FAContentDialogResult.Secondary)
            await viewModel.AskForInstructionsAsync();
    }

    private void ShowThreadAction(object? sender, bool rename)
    {
        if (DataContext is not AgentTabViewModel { CanManage: true } viewModel)
            return;

        var thread = (sender as Control)?.DataContext is AgentThreadRow row ? row.Thread : viewModel.SelectedThread;
        if (thread is null)
            return;

        ThreadPicker.Hide();
        _actionThread = thread;
        RenameForm.IsVisible = rename;
        DeleteForm.IsVisible = !rename;
        RenameTextBox.Text = thread.Title;
        DeleteTitle.Text = thread.Title;
        ThreadActionFlyout.ShowAt(ThreadSwitcherButton);
    }

    private void OnThreadActionOpened(object? sender, EventArgs e)
    {
        if (RenameForm.IsVisible)
        {
            RenameTextBox.Focus();
            RenameTextBox.SelectAll();
        }
    }

    private void OnThreadActionClosed(object? sender, EventArgs e) => _actionThread = null;

    private void OnCancelThreadAction(object? sender, RoutedEventArgs e) => ThreadActionFlyout.Hide();

    private async void OnCommitThreadAction(object? sender, RoutedEventArgs e)
    {
        if (_actionThread is not { } thread || DataContext is not AgentTabViewModel viewModel)
            return;

        bool rename = RenameForm.IsVisible;
        string? name = RenameTextBox.Text;
        if (rename && string.IsNullOrWhiteSpace(name))
            return;

        ThreadActionFlyout.Hide();
        if (rename)
            await viewModel.RenameThreadAsync(thread, name!);
        else
            await viewModel.DeleteThreadAsync(thread);
    }
}
