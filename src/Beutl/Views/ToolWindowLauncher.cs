using Avalonia.Controls;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Helpers;
using Beutl.Services;

namespace Beutl.Views;

// Opens tool-window extensions for the main windows. A single-instance window that is open, over any of them, comes to the
// front instead.
internal sealed class ToolWindowLauncher
{
    private readonly Dictionary<ToolWindowExtension, Window> _openToolWindows = new();

    public async Task OpenAsync(
        ToolWindowExtension extension,
        Func<Window?> resolveOwner,
        INotificationService notifications
    )
    {
        try
        {
            if (resolveOwner() is not Window owner)
                return;

            if (
                extension.Mode == ToolWindowMode.Window
                && !extension.CanMultiple
                && _openToolWindows.TryGetValue(extension, out Window? existing)
            )
            {
                MainWindows.BringToFront(existing);
                return;
            }

            if (
                ExtensionGuard.Call(extension, notifications, () =>
                    extension.TryCreateContext(out IToolWindowContext? created) ? created : null
                )
                is not { } context
            )
                return;

            if (CreateWindow(extension, context, owner, notifications) is not { } window)
                return;

            switch (extension.Mode)
            {
                case ToolWindowMode.Dialog:
                    try
                    {
                        await window.ShowDialog(owner);
                    }
                    finally
                    {
                        context.Dispose();
                    }
                    break;

                case ToolWindowMode.Window:
                    if (!extension.CanMultiple)
                    {
                        _openToolWindows[extension] = window;
                    }

                    window.Closed += (_, _) =>
                    {
                        _openToolWindows.Remove(extension);
                        context.Dispose();
                    };
                    window.Show(owner);
                    break;
            }
        }
        catch (Exception ex)
        {
            await ex.Handle(notifications);
        }
    }

    internal static Window? CreateWindow(
        ToolWindowExtension extension,
        IToolWindowContext context,
        Window owner,
        INotificationService notifications
    )
    {
        if (
            ExtensionGuard.Call(extension, notifications, () =>
                extension.TryCreateContent(out Window? created) ? created : null
            )
            is not { } window
        )
        {
            context.Dispose();
            return null;
        }

        try
        {
            window.DataContext = context;
            HostServices.CopyFrom(window, owner);
            AppHelper.GetContextCommandManager?.Invoke()?.Attach(window, extension);
            if (string.IsNullOrEmpty(window.Title))
            {
                window.Title = context.Header;
            }

            return window;
        }
        catch
        {
            context.Dispose();
            throw;
        }
    }
}
