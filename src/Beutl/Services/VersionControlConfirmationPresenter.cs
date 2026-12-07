using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Editor.Components.VersionControl.Views;
using Beutl.Editor.VersionControl;
using Beutl.Services;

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
        return ShowConfirmationAsync(
            Strings.VersionControl,
            Strings.VersionControl_DeleteUnusedLfsFilesConfirmation,
            cancellationToken);
    }

    internal Task<bool> ShowLfsPurgeConfirmationAsync(
        LfsPurgePreview preview,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preview);
        return ShowConfirmationAsync(
            Strings.VersionControl,
            CreateLfsPurgeConfirmation(preview),
            cancellationToken);
    }

    internal Task<bool> ShowRewrittenUpstreamConfirmationAsync(
        RemoteOpResult.HistoryRewritten rewritten,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rewritten);
        string branch = FormatUpstreamBranch(rewritten.UpstreamRef);
        return ShowConfirmationAsync(
            Strings.VersionControl_RewrittenUpstreamTitle,
            string.Format(
                CultureInfo.CurrentCulture,
                Strings.VersionControl_RewrittenUpstreamConfirmationFormat,
                branch),
            cancellationToken,
            acceptText: Strings.VersionControl_ResetToRewrittenRemote,
            dismissText: Strings.VersionControl_KeepThisCopy);
    }

    private static string FormatUpstreamBranch(string upstreamRef)
    {
        const string Origin = "refs/remotes/origin/";
        if (upstreamRef.StartsWith(Origin, StringComparison.Ordinal))
        {
            return upstreamRef[Origin.Length..];
        }

        const string Local = "refs/heads/";
        return upstreamRef.StartsWith(Local, StringComparison.Ordinal)
            ? upstreamRef[Local.Length..]
            : upstreamRef;
    }

    internal static string CreateLfsPurgeConfirmation(LfsPurgePreview preview)
    {
        string message = string.Format(
            CultureInfo.CurrentCulture,
            Strings.VersionControl_LfsPurgeConfirmationFormat,
            preview.Paths.Count,
            FormatBytes(preview.ObjectSizeBytes),
            preview.PushTargets.Count);
        const int MaxListedPaths = 5;
        string listed = string.Join(
            '\n',
            preview.Paths.Take(MaxListedPaths));
        if (preview.Paths.Count > MaxListedPaths)
        {
            listed += "\n…";
        }

        if (listed.Length > 0)
        {
            message += "\n\n" + listed;
        }

        return $"{message}\n\n{Strings.VersionControl_LfsPurgeHostRetentionNotice}";
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? string.Format(CultureInfo.CurrentCulture, "{0} {1}", bytes, units[unit])
            : string.Format(CultureInfo.CurrentCulture, "{0:0.#} {1}", value, units[unit]);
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

    internal async Task<bool> ShowConfirmationAsync(
        string title,
        string message,
        CancellationToken cancellationToken,
        string? acceptText = null,
        string? dismissText = null)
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
            confirmation = flyout.ShowConfirmationAsync(anchor, title, message, acceptText, dismissText);
        });

        if (flyout is null || confirmation is null)
        {
            return false;
        }

        using CancellationTokenRegistration registration = cancellationToken.Register(
            () => dispatcher.Post(flyout.Hide));
        return await confirmation.WaitAsync(cancellationToken);
    }

    private Control? GetFlyoutAnchor()
    {
        Window? window = findWindow?.Invoke()
                         ?? (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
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
