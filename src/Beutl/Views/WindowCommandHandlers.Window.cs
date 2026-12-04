using Avalonia;
using Avalonia.Controls;
using Beutl.Helpers;
using Beutl.Pages;
using Beutl.ViewModels;
using Beutl.Views.Tutorial;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Views;

internal sealed partial class WindowCommandHandlers
{
    private async void OpenToolWindow(ToolWindowExtension extension)
    {
        await _toolWindowLauncher.OpenAsync(extension, () => TopLevel.GetTopLevel(_view) as Window, Notifications);
    }

    private async void GoToInformationPage() => await GoToInformationPageAsync();

    private Task GoToInformationPageAsync()
    {
        if (SettingsDialog.Current is { DataContext: SettingsDialogViewModel openViewModel } open)
        {
            openViewModel.GoToSettingsPage();
            open.Activate();
            return Task.CompletedTask;
        }

        return ShowSettingsDialogAsync(static dialogViewModel => dialogViewModel.GoToSettingsPage());
    }

    private async Task ShowSettingsDialogAsync(Action<SettingsDialogViewModel> navigate)
    {
        if (TopLevel.GetTopLevel(_view) is Window window)
        {
            using var dialogViewModel = _main.CreateSettingsDialog();
            var dialog = new SettingsDialog { DataContext = dialogViewModel };
            HostServices.CopyFrom(dialog, window);
            navigate(dialogViewModel);
            await dialog.ShowDialog(window);
        }
    }

    // An open dialog keeps its page.
    private async void OpenSettingsDialog()
    {
        if (SettingsDialog.Current is { } open)
            open.Activate();
        else
            await ShowSettingsDialogAsync(static dialogViewModel => dialogViewModel.GoToAccountSettingsPage());
    }

    private async void OpenTutorialsDialog()
    {
        if (!IsDialogOpen())
            await ShowTutorialsDialogAsync();
    }

    private async Task ShowTutorialsDialogAsync()
    {
        var dialog = new TutorialListDialog(_main.AppServices.GetRequiredService<Beutl.Services.Tutorials.ITutorialService>());
        await ShowDialogAsync(dialog);
    }

    private Task<FAContentDialogResult> ShowDialogAsync(FAContentDialog dialog) => ShowDialogAsync(_view, dialog);

    internal static Task<FAContentDialogResult> ShowDialogAsync(Visual view, FAContentDialog dialog)
    {
        TopLevel? topLevel = TopLevel.GetTopLevel(view);
        if (topLevel is WindowBase window)
            window.Activate();

        return dialog.ShowAsync(topLevel!);
    }

    private bool IsDialogOpen() => TopLevel.GetTopLevel(_view) is { } topLevel && FocusedEditCommand.IsDialogOpen(topLevel);

    private void CloseTab()
    {
        if (IsDialogOpen())
            return;

        // With nothing left in it to close, a macOS window closes itself. On the other platforms the same key
        // would quit the app, as the main window's close does.
        _commands.CloseTab(() =>
        {
            if (OperatingSystem.IsMacOS())
                (TopLevel.GetTopLevel(_view) as Window)?.Close();
        });

        // The closed tab may have had the focus, and without a focus a key reaches nothing below the window.
        if (TopLevel.GetTopLevel(_view)?.FocusManager?.GetFocusedElement() is null)
            _view.Focus();
    }

    private void MinimizeWindow()
    {
        if (TopLevel.GetTopLevel(_view) is Window window)
            window.WindowState = WindowState.Minimized;
    }

    private void ToggleZoom() => ToggleZoom(_view);

    internal static void ToggleZoom(Visual view)
    {
        if (TopLevel.GetTopLevel(view) is Window window && window.WindowState != WindowState.FullScreen)
        {
            window.WindowState = window.WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }
    }

    private void ToggleFullScreen()
    {
        if (TopLevel.GetTopLevel(_view) is Window window)
        {
            window.WindowState = window.WindowState == WindowState.FullScreen
                ? WindowState.Normal
                : WindowState.FullScreen;
        }
    }
}
