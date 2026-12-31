using Beutl.Editor.Components.OutputTab;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.ExportNotifications;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels.Export;

// What the system tells of the exports of the scene while the user is in another app: a failure at once, and the rest together once
// the queue has nothing more to do.
internal sealed partial class ExportPanelViewModel
{
    // What has ended since the queue began to work, without what was stopped, which the user did.
    private readonly List<OutputProfileItem> _ended = [];
    // The scene can have been closed when the last export ends.
    private string _sceneName = "";

    // Null where the app has none. A test gives its own.
    internal ExportNotifier? Notifier { get; set; }

    private void PrepareNotices()
    {
        if (_isDisposed) return;

        _sceneName = _elsewhere?.Name ?? (Scene.Uri is { } uri ? Path.GetFileNameWithoutExtension(uri.LocalPath) : Scene.Name.Value);
        Notifier?.Prepare();
    }

    private void CollectEnded(OutputProfileItem item)
    {
        // One that was exported once more counts with what came of it last.
        _ended.Remove(item);
        if (Notifier is null || item.Result is null or { End: OutputEnd.Stopped }) return;

        _ended.Add(item);
        // The last one is told of with the others.
        if (item.Result.End == OutputEnd.Failed && _queue.GoesOn) Notifier.Tell(DescribeOne(item, isOneOfSeveral: true));
    }

    private void TellEnded()
    {
        OutputProfileItem[] ended = [.. _ended];
        _ended.Clear();
        if (ended.Length > 0) Notifier?.Tell(ended is [var only] ? DescribeOne(only, isOneOfSeveral: false) : DescribeSeveral(ended));
    }

    private ExportNotice DescribeOne(OutputProfileItem item, bool isOneOfSeveral)
    {
        ExportNotice notice = ExportNotice.Of(item.Result!, NameOf(item)) with { Open = () => ShowInFront(() => ShowResult(item)) };
        if (item.Result!.End != OutputEnd.Failed) return notice with { Picture = _isDisposed ? null : FindJob(item)?.Image.Value };

        return notice with
        {
            Body = isOneOfSeveral ? ExportNotice.Join(NameOf(item), notice.Body) : notice.Body,
            Button = ExportStrings.EditSettings,
            Act = () => ShowInFront(() => ShowSettings(item)),
            ActsInBeutl = true,
        };
    }

    private ExportNotice DescribeSeveral(OutputProfileItem[] ended)
    {
        OutputProfileItem[] failed = [.. ended.Where(item => item.Result!.End == OutputEnd.Failed)];
        string? file = ended.Select(item => item.Result!.File).LastOrDefault(file => file is not null);
        // The last failure has not been told of yet when it is that of the last export.
        string? error = failed.Length > 0 && failed[^1] == ended[^1] ? failed[^1].Result!.Error : null;
        return new ExportNotice(
            failed.Length == 0
                ? string.Format(ExportStrings.Notification_CompletedSeveral, ended.Length)
                : string.Format(ExportStrings.Notification_FailedOfSeveral, ended.Length, failed.Length),
            error is null ? _sceneName : ExportNotice.Join(NameOf(failed[^1]), error),
            () => ShowInFront(ShowEntries)).WithFolderOf(file);
    }

    private static string NameOf(OutputProfileItem item)
        => Path.GetFileName(item.Result?.File ?? (item.Context as IOutputDestination)?.DestinationFile) is { Length: > 0 } name ? name : item.Context.Name.Value;

    // The scene can have been closed since, or the window that it was in, and then there is only Beutl to show.
    private async void ShowInFront(Action show)
    {
        try
        {
            if (_editor.EditorService.ShowInFront is { } bring) await bring(_isDisposed ? null : Scene);
            else Notifier?.BringToFront();
            if (!_isDisposed) show();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "What came of an export could not be shown.");
        }
    }

    private void ShowResult(OutputProfileItem item)
    {
        if (!IsOpen.Value) Open();
        // It can have been taken off the list since.
        if (FindJob(item) is not { State: ExportJobState.Past } job)
        {
            ShowQueue();
            return;
        }

        LastJob.Value = job;
        Page.Value = ExportPage.Result;
    }

    private void ShowSettings(OutputProfileItem item)
    {
        if (!IsOpen.Value) Open();
        if (_service.Items.Contains(item)) Edit(item);
    }

    private void ShowEntries()
    {
        if (!IsOpen.Value) Open();
        ShowQueue();
    }
}
