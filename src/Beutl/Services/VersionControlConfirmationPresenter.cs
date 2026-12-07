using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.VersionControl.Views;
using Beutl.Editor.VersionControl;
using Beutl.Services;
using FluentAvalonia.UI.Controls;

namespace Beutl.Services;

// findWindow gives the window to ask in. Without one, or while there is none, that is the one the user was in last.
internal sealed class VersionControlConfirmationPresenter(
    Dispatcher dispatcher, INotificationService notifications, Func<Window?>? findWindow = null)
{
    internal Task<bool> ShowRestoreConfirmationAsync(
        CancellationToken cancellationToken)
    {
        return ShowConfirmationAsync(
            Strings.VersionControl_Restore,
            Strings.VersionControl_RestoreConfirmation,
            cancellationToken);
    }

    // Names the project, which with several loaded need not be the one on screen.
    internal Task<bool> ShowCloseWithoutSnapshotConfirmationAsync(string projectFile, CancellationToken cancellationToken)
    {
        return ShowConfirmationAsync(
            Strings.VersionControl_CloseWithoutSnapshot,
            $"{Strings.VersionControl_CloseWithoutSnapshotConfirmation}\n\n{projectFile}",
            cancellationToken);
    }

    internal Task<bool> ShowPullConfirmationAsync(
        CancellationToken cancellationToken)
    {
        return ShowConfirmationAsync(
            Strings.VersionControl_Pull,
            Strings.VersionControl_PullConfirmation,
            cancellationToken);
    }

    internal Task<bool> ShowDeleteUnusedLfsFilesConfirmationAsync(
        CancellationToken cancellationToken)
    {
        return ShowDialogAsync(
            VersionControlConfirmationDialog.CreateLocalLfsCleanup(),
            cancellationToken);
    }

    internal Task<bool> ShowLfsPurgeConfirmationAsync(
        LfsPurgePreview preview,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preview);
        return ShowDialogAsync(
            VersionControlConfirmationDialog.CreateHistoryCompaction(preview),
            cancellationToken);
    }

    internal Task<bool> ShowRewrittenUpstreamConfirmationAsync(
        RemoteOpResult.HistoryRewritten rewritten,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rewritten);
        return ShowDialogAsync(
            VersionControlConfirmationDialog.CreateRewrittenUpstream(rewritten),
            cancellationToken);
    }

    internal Task<bool> ShowEnclosingRepositoryConfirmationAsync(
        RepositoryInfo repository,
        CancellationToken cancellationToken)
    {
        return ShowConfirmationAsync(
            Strings.VersionControl,
            $"{Strings.VersionControl_EnclosingRepositoryFound}\n\n{repository.RepoRoot}",
            cancellationToken);
    }

    internal Task<bool> ShowUntrackReservedPathsConfirmationAsync(
        IReadOnlyList<string> reservedPaths,
        CancellationToken cancellationToken)
    {
        return ShowConfirmationAsync(
            Strings.VersionControl,
            $"{Strings.VersionControl_UntrackReservedPathsConfirmation}\n\n{string.Join('\n', reservedPaths)}",
            cancellationToken);
    }

    internal async Task ShowConflictMarkerWarningAsync(string markerFile)
    {
        await dispatcher.InvokeAsync(
            () => notifications.ShowWarning(
                Strings.VersionControl_ConflictMarkerWarningTitle,
                string.Format(
                    Strings.VersionControl_ConflictMarkerWarning,
                    markerFile)));
    }

    private async Task<bool> ShowDialogAsync(
        FAContentDialog dialog,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Window? window = FindWindow();
        if (window is null)
        {
            return false;
        }

        Task<FAContentDialogResult> shown = dialog.ShowAsync(window);
        using CancellationTokenRegistration registration = dialog.HideWhenCanceled(cancellationToken);
        return await shown.WaitAsync(cancellationToken) == FAContentDialogResult.Primary;
    }

    internal async Task<bool> ShowConfirmationAsync(
        string title,
        string message,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        VersionControlPickerFlyout? flyout = null;
        Task<bool>? confirmation = null;
        await dispatcher.InvokeAsync(() =>
        {
            if (GetFlyoutAnchor() is not { } anchor)
            {
                return;
            }

            flyout = new VersionControlPickerFlyout();
            confirmation = flyout.ShowConfirmationAsync(anchor, title, message);
        });

        if (flyout is null || confirmation is null)
        {
            return false;
        }

        using CancellationTokenRegistration registration = cancellationToken.Register(
            () => dispatcher.Post(flyout.Hide));
        return await confirmation.WaitAsync(cancellationToken);
    }

    private Window? FindWindow()
    {
        return findWindow?.Invoke()
               ?? (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
    }

    private Control? GetFlyoutAnchor()
    {
        Window? window = FindWindow();
        if (window is null)
            return null;

        Control? focused = window.FocusManager?.GetFocusedElement() as Control;
        return focused?.IsAttachedToVisualTree() == true
            ? focused
            : window;
    }

    private static string FormatPathList(IReadOnlyList<string> paths)
    {
        const int MaxListedPaths = 5;
        string listed = string.Join(", ", paths.Take(MaxListedPaths));
        return paths.Count > MaxListedPaths ? listed + ", …" : listed;
    }

    internal async Task ShowPolicyNoticeAsync(
        VersionControlPolicyNotice notice,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string message = notice switch
        {
            VersionControlPolicyNotice.LfsRemoteQuota
                => Strings.VersionControl_LfsQuotaNotice,
            VersionControlPolicyNotice.LfsInstallFailed
                => Strings.VersionControl_LfsInstallFailedNotice,
            VersionControlPolicyNotice.LargeMediaWithoutLfs largeMedia
                => string.Format(
                    Strings.VersionControl_LargeMediaWarningFormat,
                    largeMedia.Path),
            VersionControlPolicyNotice.MissingIdentity
                => Strings.VersionControl_MissingIdentityNotice,
            VersionControlPolicyNotice.IgnoredProjectFiles ignored
                => string.Format(
                    Strings.VersionControl_IgnoredProjectFilesNoticeFormat,
                    FormatPathList(ignored.Paths)),
            _ => throw new ArgumentOutOfRangeException(nameof(notice)),
        };

        await dispatcher.InvokeAsync(() =>
            notifications.ShowWarning(Strings.VersionControl, message));
    }
}
