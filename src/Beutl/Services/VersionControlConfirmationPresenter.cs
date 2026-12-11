using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.VersionControl.Views;
using Beutl.Editor.VersionControl;
using Beutl.Services;
using Beutl.ViewModels;
using Beutl.Views;

namespace Beutl.Services;

// Asks in the window that shows the editors of host. Once that one has closed, the answer is no.
internal sealed class VersionControlConfirmationPresenter(
    Dispatcher dispatcher, INotificationService notifications, IEditorWindowHost host)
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

    // Opens at once with the preview still being computed, which can take a fetch, and fills it in
    // once it is ready. A preview that fails closes the flyout; the caller reports why.
    internal async Task<bool> ShowCombineHistoryConfirmationAsync(
        Task<CombineHistoryPreview> preview,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        VersionControlPickerFlyout? flyout = null;
        Task<bool>? confirmation = null;
        Task<VersionControlConfirmationDetails> details = DescribeAsync(preview);
        await dispatcher.InvokeAsync(() =>
        {
            if (GetFlyoutAnchor() is not { } anchor)
            {
                return;
            }

            flyout = new VersionControlPickerFlyout();
            confirmation = flyout.ShowPendingConfirmationAsync(
                anchor,
                Strings.VersionControl_CombineHistory,
                Strings.VersionControl_CombineHistoryCalculating,
                details,
                Strings.VersionControl_CombineHistoryConfirm);
        });

        if (flyout is null || confirmation is null)
        {
            return false;
        }

        using CancellationTokenRegistration registration = cancellationToken.Register(
            () => dispatcher.Post(flyout.Hide));
        return await confirmation.WaitAsync(cancellationToken);

        static async Task<VersionControlConfirmationDetails> DescribeAsync(Task<CombineHistoryPreview> preview)
        {
            CombineHistoryPreview result = await preview.ConfigureAwait(false);
            return new VersionControlConfirmationDetails(
                FormatCombineHistoryPreview(result, DateTimeOffset.Now),
                result.HasChanges);
        }
    }

    internal static string FormatCombineHistoryPreview(CombineHistoryPreview preview, DateTimeOffset now)
    {
        if (preview.ResumesPendingPush)
        {
            return Strings.VersionControl_CombineHistoryResume;
        }

        if (!preview.HasChanges)
        {
            return Strings.VersionControl_CombineHistoryNothingToCombine;
        }

        CultureInfo culture = CultureInfo.CurrentCulture;
        DateTime local = preview.BaseDate.ToLocalTime().DateTime;
        string date = local.Year == now.ToLocalTime().Year
            ? local.ToString("M", culture)
            : local.ToString("d", culture);
        string summary = string.Format(
            culture,
            Strings.VersionControl_CombineHistoryConfirmationFormat,
            preview.CombinedSnapshotCount,
            date);
        if (preview.FreedLfsBytes > 0)
        {
            summary += "\n" + string.Format(
                culture,
                Strings.VersionControl_CombineHistoryFreedFormat,
                FormatApproximateSize(preview.FreedLfsBytes, culture));
        }

        var paragraphs = new List<string> { summary };
        if (preview.RemovedTags.Count > 0)
        {
            paragraphs.Add(string.Format(
                culture,
                Strings.VersionControl_CombineHistoryRemovedTagsFormat,
                string.Join(", ", preview.RemovedTags)));
        }

        paragraphs.Add(Strings.VersionControl_CombineHistoryReopenNotice);
        return string.Join("\n\n", paragraphs);
    }

    // An estimate, so one decimal at most: "1.2 GB".
    private static string FormatApproximateSize(long bytes, CultureInfo culture)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return string.Format(culture, "{0:0.#} {1}", size, units[unit]);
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

    private Control? GetFlyoutAnchor()
    {
        if (host.FindWindow() is not { } window)
            return null;

        return window.FocusManager?.GetFocusedElement() is Control focused
               && focused.IsAttachedToVisualTree()
               && !CommandWindowView.IsInAnotherWindow(focused, (window.DataContext as ICommandWindow)?.Commands)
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
