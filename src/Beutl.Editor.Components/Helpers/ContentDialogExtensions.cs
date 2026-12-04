using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.Helpers;

internal static class ContentDialogExtensions
{
    // Shows the dialog in mainWindow, or in a window that belongs to it and is active, such as the settings, which would lie
    // over the dialog. It ends without a result when that window closes: nobody can answer there any more, and with other
    // windows open whoever waits for the answer goes on.
    public static async Task<FAContentDialogResult> ShowForAsync(this FAContentDialog dialog, Window mainWindow)
    {
        Window host = FindActiveWindow(mainWindow) ?? mainWindow;
        var closed = new TaskCompletionSource<FAContentDialogResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Closed += OnClosed;
        try
        {
            return await await Task.WhenAny(dialog.ShowAsync(host), closed.Task);
        }
        finally
        {
            host.Closed -= OnClosed;
        }

        void OnClosed(object? sender, EventArgs e) => closed.TrySetResult(FAContentDialogResult.None);
    }

    // The same for a dialog that belongs to no window, which shows for the one the user was in last.
    public static Task<FAContentDialogResult> ShowForLastUsedWindowAsync(this FAContentDialog dialog)
        => AppHelper.GetTopLevel() is Window window ? dialog.ShowForAsync(window) : dialog.ShowAsync();

    private static Window? FindActiveWindow(Window window)
        => window.IsActive
            ? window
            : window.OwnedWindows.Select(FindActiveWindow).FirstOrDefault(static active => active is not null);

    public static CancellationTokenRegistration HideWhenCanceled(this FAContentDialog dialog, CancellationToken token)
        => token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsAttachedToVisualTree())
                dialog.Hide();
        }));
}
