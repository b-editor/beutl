using Avalonia;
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
        // It closed while the caller was at work.
        if (mainWindow.PlatformImpl is null)
            return FAContentDialogResult.None;

        Window host = FindActiveWindow(mainWindow) ?? mainWindow;
        var closed = new TaskCompletionSource<FAContentDialogResult>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        host.Closed += OnClosed;
        try
        {
            return await await Task.WhenAny(dialog.ShowAsync(host), closed.Task);
        }
        finally
        {
            host.Closed -= OnClosed;
            WindowFocusGuard.ReturnFocus(host);
        }

        void OnClosed(object? sender, EventArgs e) => closed.TrySetResult(FAContentDialogResult.None);
    }

    // The same for the window that shows the editors of host. It ends at once when that one has closed.
    public static Task<FAContentDialogResult> ShowForAsync(this FAContentDialog dialog, IEditorWindowHost host) =>
        dialog.ShowForOrEndAsync(host.FindWindow());

    // The same for what belongs to an editor, such as a tool tab.
    public static Task<FAContentDialogResult> ShowForEditorAsync(
        this FAContentDialog dialog,
        IServiceProvider editor
    ) => dialog.ShowForOrEndAsync(IEditorWindowHost.Find(editor));

    // The same for a view, which can also be in a tool window or in a popup.
    public static Task<FAContentDialogResult> ShowForViewAsync(this FAContentDialog dialog, Visual view) =>
        dialog.ShowForOrEndAsync(AppHelper.FindWindow(view));

    private static Task<FAContentDialogResult> ShowForOrEndAsync(this FAContentDialog dialog, Window? window) =>
        window is null ? Task.FromResult(FAContentDialogResult.None) : dialog.ShowForAsync(window);

    // The same for a dialog that belongs to no window, which shows for the one the user was in last.
    public static Task<FAContentDialogResult> ShowForLastUsedWindowAsync(this FAContentDialog dialog) =>
        AppHelper.GetTopLevel() is Window window ? dialog.ShowForAsync(window) : dialog.ShowAsync();

    private static Window? FindActiveWindow(Window window) =>
        window.IsActive
            ? window
            : window.OwnedWindows.Select(FindActiveWindow).FirstOrDefault(static active => active is not null);

    public static CancellationTokenRegistration HideWhenCanceled(
        this FAContentDialog dialog,
        CancellationToken token
    ) =>
        token.Register(() =>
            Dispatcher.UIThread.Post(() =>
            {
                if (dialog.IsAttachedToVisualTree())
                    dialog.Hide();
            })
        );
}
