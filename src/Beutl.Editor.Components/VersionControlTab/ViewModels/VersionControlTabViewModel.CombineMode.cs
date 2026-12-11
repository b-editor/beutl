using Beutl.Editor.VersionControl;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.VersionControlTab.ViewModels;

// "Combine up to here" puts the history list in a mode that frames the picked snapshot and every
// older one, and pins a bar with what the combine frees under it. Clicking another row moves the
// boundary; the bar's Combine button is the confirmation.
internal partial class VersionControlTabViewModel
{
    private CancellationTokenSource? _combinePreviewCancellation;
    private int _combinePreviewGeneration;
    private bool _combineFetched;
    private CombineHistoryPreview? _combinePreview;
    private string? _combineBranch;

    public ReactivePropertySlim<bool> IsCombining { get; } = new();

    public ReactivePropertySlim<VersionControlCommitViewModel?> CombineBoundary { get; } = new();

    public ReactivePropertySlim<bool> IsCombinePreviewLoading { get; } = new();

    public ReactivePropertySlim<bool> IsCombineRunning { get; } = new();

    // Inside the frame, above the picked row: "These 128 snapshots become one".
    public ReactivePropertySlim<string> CombineHeaderText { get; } = new(string.Empty);

    // The bar's first line: what is freed, that nothing is to combine, or why the preview failed.
    public ReactivePropertySlim<string> CombineSummaryText { get; } = new(string.Empty);

    public ReactivePropertySlim<string> CombineTagsText { get; } = new(string.Empty);

    public ReactivePropertySlim<bool> CanConfirmCombine { get; } = new();

    internal Task CombinePreviewCompletion { get; private set; } = Task.CompletedTask;

    internal void EnterCombineMode(VersionControlCommitViewModel row)
    {
        if (_disposed || IsRemoteOperationRunning.Value || !CanCombineHistory.Value)
        {
            return;
        }

        // Already in the mode, the menu item only moves the boundary, and on the same row keeps the preview.
        if (IsCombining.Value)
        {
            MoveCombineBoundary(row);
            return;
        }

        _combineFetched = false;
        _combinePreview = null;
        _combineBranch = _currentBranch;
        IsCombining.Value = true;
        // The bar says "Calculating…" until the first preview lands; the header waits for its count.
        CombineHeaderText.Value = string.Empty;
        CombineSummaryText.Value = string.Empty;
        CombineTagsText.Value = string.Empty;
        MoveCombineBoundary(row);
    }

    internal void MoveCombineBoundary(VersionControlCommitViewModel row)
    {
        if (!IsCombining.Value || IsCombineRunning.Value || ReferenceEquals(CombineBoundary.Value, row))
        {
            return;
        }

        CombineBoundary.Value = row;
        UpdateCombineRows();
        // Selected, so a click on another row is what moves the boundary.
        SelectedCommit.Value = row;
        CombinePreviewCompletion = PreviewCombineAsync(row.Commit.Sha);
    }

    internal void LeaveCombineMode()
    {
        if (!IsCombining.Value)
        {
            return;
        }

        _combinePreviewGeneration++;
        TryCancel(_combinePreviewCancellation);
        _combinePreviewCancellation?.Dispose();
        _combinePreviewCancellation = null;
        _combinePreview = null;
        IsCombining.Value = false;
        CombineBoundary.Value = null;
        IsCombinePreviewLoading.Value = false;
        CombineHeaderText.Value = string.Empty;
        CombineSummaryText.Value = string.Empty;
        CombineTagsText.Value = string.Empty;
        UpdateCombineRows();
        UpdateCanConfirmCombine();
    }

    // Esc or Cancel. The rows clicked in the mode moved the selection without loading its changes,
    // so the change list follows the selection again.
    private void CancelCombine()
    {
        LeaveCombineMode();
        if (SelectedCommit.Value is { } selected)
        {
            SelectCommitChanges(selected);
        }
    }

    private async Task ConfirmCombineAsync()
    {
        if (!CanConfirmCombine.Value || CombineBoundary.Value is not { } boundary)
        {
            return;
        }

        IsCombineRunning.Value = true;
        UpdateCanConfirmCombine();
        try
        {
            await CombineHistoryAsync(boundary.Commit);
        }
        finally
        {
            if (!_disposed)
            {
                IsCombineRunning.Value = false;
                LeaveCombineMode();
            }
        }
    }

    private async Task PreviewCombineAsync(string sha)
    {
        int generation = ++_combinePreviewGeneration;
        TryCancel(_combinePreviewCancellation);
        _combinePreviewCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _combinePreviewCancellation = cancellation;
        IsCombinePreviewLoading.Value = true;
        UpdateCanConfirmCombine();
        if (_versionControlCoordinator is not { } coordinator)
        {
            IsCombinePreviewLoading.Value = false;
            return;
        }

        bool fetch = !_combineFetched;
        CombineHistoryPreview? preview = null;
        string? failure = null;
        try
        {
            // The coordinator moves the Git work off the UI thread.
            preview = await coordinator.PreviewCombineHistoryAsync(sha, fetch, cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            // A newer pick or leaving the mode cancelled it, which the generation check below ignores.
            // Otherwise, such as when the coordinator stopped it, the preview is gone and Combine
            // stays disabled until another pick.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Previewing the combined history failed.");
            failure = ex is GitOperationException git
                ? GetRemoteResultMessage(GitCliVersionControlService.MapRemoteFailure(git))
                : ex.Message;
        }

        _postToUi(() =>
        {
            if (preview is not null && fetch)
            {
                _combineFetched = true;
            }

            // Only the latest pick wins.
            if (_disposed || generation != _combinePreviewGeneration || !IsCombining.Value)
            {
                return;
            }

            IsCombinePreviewLoading.Value = false;
            if (preview is null)
            {
                _combinePreview = null;
                CombineHeaderText.Value = string.Empty;
                CombineSummaryText.Value = failure ?? string.Empty;
                CombineTagsText.Value = string.Empty;
            }
            else
            {
                ApplyCombinePreview(preview);
            }

            UpdateCanConfirmCombine();
        });
    }

    private void ApplyCombinePreview(CombineHistoryPreview preview)
    {
        _combinePreview = preview;
        CombineHeaderText.Value = preview.ResumesPendingPush || !preview.HasChanges
            ? string.Empty
            : string.Format(
                CultureInfo.CurrentCulture,
                Strings.VersionControl_CombineHistoryHeaderFormat,
                preview.CombinedSnapshotCount);
        CombineSummaryText.Value = preview.ResumesPendingPush
            ? Strings.VersionControl_CombineHistoryResume
            : !preview.HasChanges
                ? Strings.VersionControl_CombineHistoryNothingToCombine
                : preview.FreedLfsBytes > 0
                    ? string.Format(
                        CultureInfo.CurrentCulture,
                        Strings.VersionControl_CombineHistoryFreedFormat,
                        FormatApproximateSize(preview.FreedLfsBytes))
                    : Strings.VersionControl_CombineHistoryNothingFreed;
        CombineTagsText.Value = preview.RemovedTags.Count > 0 && preview.HasChanges
            ? string.Format(
                CultureInfo.CurrentCulture,
                Strings.VersionControl_CombineHistoryRemovedTagsFormat,
                string.Join(", ", preview.RemovedTags))
            : string.Empty;
    }

    private void UpdateCanConfirmCombine()
    {
        CanConfirmCombine.Value = IsCombining.Value
            && !IsCombineRunning.Value
            && !IsCombinePreviewLoading.Value
            && _combinePreview is { HasChanges: true };
    }

    // Frames the picked row and every older loaded one, and dims the older ones.
    private void UpdateCombineRows()
    {
        int boundary = CombineBoundary.Value is { } row ? Commits.IndexOf(row) : -1;
        for (int index = 0; index < Commits.Count; index++)
        {
            Commits[index].SetCombineState(
                inRange: boundary >= 0 && index >= boundary,
                isBoundary: index == boundary,
                isLast: index == Commits.Count - 1);
        }
    }

    // The history list was read again: the picked snapshot keeps the mode only if it is still there.
    private void RebindCombineBoundary()
    {
        // A running combine rewrites the history under the frame; the mode ends with it.
        if (!IsCombining.Value || IsCombineRunning.Value || CombineBoundary.Value is not { } previous)
        {
            return;
        }

        VersionControlCommitViewModel? current = Commits.FirstOrDefault(item =>
            string.Equals(item.Commit.Sha, previous.Commit.Sha, StringComparison.Ordinal));
        if (current is null)
        {
            LeaveCombineMode();
            return;
        }

        CombineBoundary.Value = current;
        UpdateCombineRows();
    }

    // Another branch checked out leaves the mode; its history is not the one framed.
    private void LeaveCombineModeIfBranchChanged()
    {
        if (IsCombining.Value
            && !IsCombineRunning.Value
            && !string.Equals(_combineBranch, _currentBranch, StringComparison.Ordinal))
        {
            LeaveCombineMode();
        }
    }

    // An estimate, so one decimal at most: "1.2 GB".
    internal static string FormatApproximateSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return string.Format(CultureInfo.CurrentCulture, "{0:0.#} {1}", size, units[unit]);
    }
}
