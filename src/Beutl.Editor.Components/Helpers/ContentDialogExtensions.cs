using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.Helpers;

internal static class ContentDialogExtensions
{
    public static CancellationTokenRegistration HideWhenCanceled(this FAContentDialog dialog, CancellationToken token)
        => token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsAttachedToVisualTree())
                dialog.Hide();
        }));
}
