using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using Beutl.Agents;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.VersionControl.Changes;
using FluentAvalonia.UI.Controls;
using FluentIcons.Common;
using LiveMarkdown.Avalonia;
using PixelSize = Beutl.Media.PixelSize;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal abstract class AgentTimelineItemViewModel(Guid? turnId) : AgentBindable
{
    public Guid? TurnId { get; } = turnId;
}

internal static class AgentTimelineItems
{
    // Takes out and puts in only what differs between the two ends that they share, so that what stays is left alone.
    public static void SyncWith(
        this ObservableCollection<AgentTimelineItemViewModel> current, IReadOnlyList<AgentTimelineItemViewModel> updated)
    {
        int sharedStart = 0;
        while (sharedStart < current.Count && sharedStart < updated.Count && current[sharedStart] == updated[sharedStart])
            sharedStart++;
        int oldEnd = current.Count;
        int newEnd = updated.Count;
        while (oldEnd > sharedStart && newEnd > sharedStart && current[oldEnd - 1] == updated[newEnd - 1])
        {
            oldEnd--;
            newEnd--;
        }
        for (int i = oldEnd - 1; i >= sharedStart; i--)
            current.RemoveAt(i);
        for (int i = sharedStart; i < newEnd; i++)
            current.Insert(i, updated[i]);
    }
}

internal abstract class AgentMessageItem(Guid? turnId, DateTimeOffset timestamp) : AgentTimelineItemViewModel(turnId)
{
    public DateTimeOffset Timestamp { get; } = timestamp;
    public string TimeLabel => Timestamp.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture);
    public string TimeDetail => Timestamp.ToLocalTime().ToString("F", CultureInfo.CurrentCulture);
    public bool HasTurn => TurnId.HasValue;
    public abstract string Text { get; }
}

internal sealed class AgentUserItem(AgentUserMessage entry) : AgentMessageItem(entry.TurnId, entry.Timestamp), IDisposable
{
    public AgentUserMessage Entry { get; private set; } = entry;
    public override string Text => Entry.Text;
    public bool HasText => !string.IsNullOrWhiteSpace(Text);
    public IReadOnlyList<AgentMessageAttachmentItem> Attachments { get; } =
        entry.Attachments?.Select(attachment => new AgentMessageAttachmentItem(attachment)).ToArray() ?? [];
    public IReadOnlyList<AgentReviewNoteItem> Notes { get; } =
        entry.Notes?.Select((note, index) => new AgentReviewNoteItem(note, index + 1)).ToArray() ?? [];
    public string CopiedText => string.Join('\n', Notes.Select(note =>
        $"{note.Number}. {note.Detail}{(note.HasText ? $": {note.Text}" : "")}").Prepend(Text));

    internal void Follow(AgentMovedFiles movedFiles)
    {
        var moved = movedFiles.Move(Entry);
        if (ReferenceEquals(moved, Entry))
            return;
        Entry = moved;
        for (int i = 0; i < Attachments.Count; i++)
            Attachments[i].Follow(moved.Attachments![i]);
        for (int i = 0; i < Notes.Count; i++)
            Notes[i].Follow(moved.Notes![i]);
    }

    public void Dispose()
    {
        foreach (var attachment in Attachments)
            attachment.RemoveUnavailablePreview();
        foreach (var note in Notes)
            note.Dispose();
    }
}

internal sealed class AgentMessageAttachmentItem(AgentUserAttachment entry) : AgentBindable
{
    public string Label => entry.Label;
    public string Path => entry.Path;
    public string? Detail => entry.Detail;
    public AgentImagePreview? Preview { get; private set => Set(ref field, value); } =
        entry.IsImage ? AgentImagePreview.FromFile(entry.Path, entry.Label) : null;

    // Header validation alone accepts a truncated file whose pixels cannot be decoded. Decode the thumbnail the view
    // would show before choosing the image tile, so such a file falls back to its file chip instead of a blank tile.
    public bool HasPreview => Preview?.HasThumbnail == true;
    public Icon Icon => entry.IsImage ? Icon.Image : Icon.Document;

    internal void Follow(AgentUserAttachment moved)
    {
        if (moved.Path == entry.Path)
            return;
        entry = moved;
        Notify(nameof(Path));
        if (!entry.IsImage)
            return;
        var preview = Preview;
        Preview = AgentImagePreview.FromFile(entry.Path, entry.Label);
        Notify(nameof(HasPreview));
        preview?.Dispose();
    }

    public void RemoveUnavailablePreview()
    {
        if (Preview is not { } preview)
            return;
        Preview = null;
        Notify(nameof(HasPreview));
        preview.Dispose();
    }
}

internal sealed class AgentAssistantItem(Guid? turnId, DateTimeOffset timestamp, string? projectDirectory)
    : AgentMessageItem(turnId, timestamp), IDisposable
{
    public ObservableStringBuilder Markdown { get; } = new();
    public override string Text => Markdown.ToString();
    public bool ReceivedCompletion { get; private set; }
    public bool IsFinalTurnResponse { get; private set => Set(ref field, value); }
    public bool CanCopy => IsFinalTurnResponse && !string.IsNullOrWhiteSpace(Text);
    // Whether a message began the turn, which can be sent again.
    public bool CanRetry { get; private set => Set(ref field, value); }
    public IReadOnlyList<AgentImagePreview> Images { get; private set => Set(ref field, value); } = [];
    internal AgentMovedFiles? MovedFiles { get; init; }
    private bool _showsImages;

    internal void MoveTo(string? directory)
    {
        projectDirectory = directory;
        FollowMovedFiles();
    }

    internal void FollowMovedFiles()
    {
        if (_showsImages)
            UpdateImages(Text);
    }

    public void Append(string text)
    {
        Markdown.Append(text);
        Notify(nameof(Text));
    }

    public void Complete(string text)
    {
        bool refreshImages = !ReceivedCompletion || Text != text;
        ReceivedCompletion = true;
        if (Text != text)
        {
            Markdown.Clear();
            Append(text);
        }
        if (refreshImages)
            UpdateImages(text);
    }

    public void MarkFinal(bool canRetry = true)
    {
        if (!ReceivedCompletion)
            UpdateImages(Text);
        CanRetry = canRetry && HasTurn;
        IsFinalTurnResponse = true;
        Notify(nameof(CanCopy));
    }

    private void UpdateImages(string text)
    {
        _showsImages = true;
        Dispose();
        Images = AgentMarkdownImages.GetPreviews(text, projectDirectory, MovedFiles);
    }

    public void Dispose()
    {
        var images = Images;
        Images = [];
        foreach (var image in images)
            image.Dispose();
    }
}

internal sealed partial class AgentReasoningItem(Guid? turnId, DateTimeOffset startedAt) : AgentTimelineItemViewModel(turnId)
{
    // A summary of thoughts comes in paragraphs that begin with a bold line, and often are no more than that.
    [GeneratedRegex(@"^\*\*((?:(?!\*\*).)+)\*\*[ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex HeadingPattern();

    internal AgentToolGroupItem? Group { get; set; }
    public string Summary { get; private set => Set(ref field, value); } = AgentStrings.Thinking;
    public bool IsFinished { get; private set => Set(ref field, value); }
    public bool CanGroup => TurnId.HasValue && IsFinished;
    public bool IsExpanded { get; set => Set(ref field, value); }

    // What the row of a thought in the timeline says: what it is about, if a summary tells, and how long the agent has had it,
    // as the live status said before it, and then how long it took.
    public string Title => IsFinished ? Summary : Heading is null ? ThinkingFor(Elapsed)
        : string.Format(CultureInfo.CurrentCulture, AgentStrings.ThinkingAboutForSeconds, Heading, Math.Floor(Elapsed.TotalSeconds));

    private TimeSpan Elapsed => DateTimeOffset.UtcNow - startedAt;

    // The latest heading of a summary.
    public string? Heading { get; private set; }

    public string Text
    {
        get;
        set
        {
            if (!Set(ref field, value))
                return;
            Heading = value.StartsWith("**", StringComparison.Ordinal) ? HeadingPattern().Matches(value).LastOrDefault()?.Groups[1].Value : null;
            Notify(nameof(PlainText), nameof(Title));
        }
    } = "";

    // As the view shows it, which knows no Markdown.
    public string PlainText => (Heading is null ? Text : HeadingPattern().Replace(Text, "$1")).TrimEnd();

    internal static string ThinkingFor(TimeSpan elapsed) => elapsed >= TimeSpan.FromSeconds(1)
        ? string.Format(CultureInfo.CurrentCulture, AgentStrings.ThinkingForSeconds, Math.Floor(elapsed.TotalSeconds))
        : AgentStrings.ThinkingInProgress;

    public void RefreshElapsed() => Notify(nameof(Title));

    public void Finish(DateTimeOffset timestamp)
    {
        if (IsFinished)
            return;
        Summary = string.Format(CultureInfo.CurrentCulture, AgentStrings.ThoughtForSeconds,
            Math.Max(0, (timestamp - startedAt).TotalSeconds));
        IsFinished = true;
        Notify(nameof(Title));
    }
}

internal sealed class AgentTurnStatsItem(Guid? turnId, DateTimeOffset startedAt, int segment = 0) : AgentTimelineItemViewModel(turnId)
{
    private AgentTurnCompleted? _completed;
    private long? _elapsedMs;

    public int Segment { get; } = segment;
    public bool IsRunning => _elapsedMs is null;
    // Neither stopped nor failed.
    public bool HasCompleted => _completed is not null;
    public string WorkTime => Duration is { } duration
        ? string.Format(CultureInfo.CurrentCulture, AgentStrings.TurnWorkedFor, duration)
        : string.Format(CultureInfo.CurrentCulture, AgentStrings.TurnWorkingFor,
            AgentTurnTime.Format((long)(DateTimeOffset.UtcNow - startedAt).TotalMilliseconds));

    public void RefreshElapsed() => Notify(nameof(WorkTime));

    public void Finish(AgentTimelineEvent entry)
    {
        _completed = entry as AgentTurnCompleted;
        _elapsedMs = (Segment == 0 ? _completed?.DurationMs : null) ?? (long)(entry.Timestamp - startedAt).TotalMilliseconds;
        Notify(null);
    }

    public string Detail => string.Join(Environment.NewLine, new[]
    {
        Duration,
        FormatCount(_completed?.InputTokens, AgentStrings.TurnInputTokens),
        FormatCount(_completed?.OutputTokens, AgentStrings.TurnOutputTokens),
        FormatCount(_completed?.CachedInputTokens, AgentStrings.TurnCachedInputTokens)
    }.Where(value => !string.IsNullOrWhiteSpace(value)));

    private string? Duration => _elapsedMs is { } milliseconds
        ? AgentTurnTime.Format(milliseconds, fractionalSeconds: true) : null;

    private static string? FormatCount(long? count, string format) => count is { } value
        ? string.Format(CultureInfo.CurrentCulture, format, value.ToString("N0", CultureInfo.CurrentCulture)) : null;
}

internal static class AgentTurnTime
{
    public static string Format(long milliseconds, bool fractionalSeconds = false)
    {
        long elapsed = Math.Max(0, milliseconds);
        long seconds = elapsed / 1000;
        var culture = CultureInfo.CurrentCulture;
        if (seconds >= 3600)
            return string.Format(culture, AgentStrings.TurnDurationHours, seconds / 3600, seconds / 60 % 60, seconds % 60);
        if (seconds >= 60)
            return string.Format(culture, AgentStrings.TurnDurationMinutes, seconds / 60, seconds % 60);
        return string.Format(culture, AgentStrings.TurnDuration, fractionalSeconds ? elapsed / 1000d : seconds);
    }
}

internal sealed class AgentModelChangeItem(AgentThreadModelChanged entry) : AgentTimelineItemViewModel(entry.TurnId)
{
    public AgentThreadModelChanged Entry { get; } = entry;
}

internal sealed class AgentProviderChangeItem(AgentThreadProviderChanged entry) : AgentTimelineItemViewModel(entry.TurnId)
{
    public AgentThreadProviderChanged Entry { get; } = entry;
}

internal sealed class AgentTimelineDividerItem(Guid? turnId, string text, Icon icon) : AgentTimelineItemViewModel(turnId)
{
    public string Text { get; } = text;
    public Icon Icon { get; } = icon;
}

internal sealed class AgentTurnWorkItem(AgentTurnStatsItem header, bool expanded, Action<bool> setExpanded)
    : AgentTimelineItemViewModel(header.TurnId)
{
    private bool _wasRunning = header.IsRunning;

    public AgentTurnStatsItem Header { get; } = header;
    public ObservableCollection<AgentTimelineItemViewModel> Entries { get; } = [];
    public bool IsExpanded
    {
        get;
        set
        {
            if (Set(ref field, value))
                setExpanded(value);
        }
    } = expanded;

    internal void SyncRunningState(bool manuallyExpanded)
    {
        if (Header.IsRunning)
        {
            _wasRunning = true;
            return;
        }
        if (!_wasRunning)
            return;
        _wasRunning = false;
        if (IsExpanded != manuallyExpanded)
            IsExpanded = manuallyExpanded;
    }
}

// Says at the end of the timeline what the agent is doing, from the moment a message is sent until its turn ends, unless a row
// in sight says it already.
internal sealed class AgentLiveStatusItem() : AgentTimelineItemViewModel(null)
{
    public AgentLiveStatus? Status { get; private set => Set(ref field, value); }

    // Another activity is another status. Time that goes by in the same one only changes what it says.
    public void Update(AgentThreadTimeline transcript)
    {
        if (Status is { } status && Equals(status.Activity, transcript.Activity))
            status.Text = transcript.LiveStatus;
        else
            Status = new AgentLiveStatus(transcript.Activity, transcript.LiveStatusIcon, transcript.LiveStatus);
    }

    public void Clear() => Status = null;
}

internal sealed class AgentLiveStatus(object activity, Icon icon, string text) : AgentBindable
{
    public object Activity { get; } = activity;
    public Icon Icon { get; } = icon;
    public string Text { get; set => Set(ref field, value); } = text;
}

internal sealed class AgentPlanItem(AgentPlanUpdated entry) : AgentTimelineItemViewModel(entry.TurnId)
{
    public string? PlanId => Entry.PlanId;
    public bool IsMarkdown => Entry.Markdown is not null;
    public string? Markdown => Entry.Markdown;
    public bool HasExplanation => !IsMarkdown && !string.IsNullOrEmpty(Explanation);
    public IReadOnlyList<AgentPlanRow> Steps => Entry.Steps.Select(step => new AgentPlanRow(step.Text, step.Status)).ToArray();
    public string? Explanation => Entry.Explanation;
    public string Progress => $"{Entry.Steps.Count(step => step.Status == AgentPlanStepStatus.Completed)}/{Entry.Steps.Count}";

    public AgentPlanUpdated Entry
    {
        get;
        set
        {
            field = value;
            Notify(nameof(Entry), nameof(PlanId), nameof(IsMarkdown), nameof(Markdown),
                nameof(Steps), nameof(Explanation), nameof(HasExplanation), nameof(Progress));
        }
    } = entry;
}

internal sealed record AgentPlanRow(string Text, AgentPlanStepStatus Status)
{
    public bool IsCompleted => Status == AgentPlanStepStatus.Completed;
    public bool IsInProgress => Status == AgentPlanStepStatus.InProgress;
    public Icon StatusIcon => Status switch
    {
        AgentPlanStepStatus.Completed => Icon.CheckmarkCircle,
        AgentPlanStepStatus.InProgress => Icon.CircleHalfFill,
        _ => Icon.Circle
    };
    public string StatusText => Status switch
    {
        AgentPlanStepStatus.Completed => AgentStrings.Completed,
        AgentPlanStepStatus.InProgress => AgentStrings.Running,
        _ => AgentStrings.Pending
    };
}

internal sealed class AgentNoticeItem(Guid? turnId, string message, FAInfoBarSeverity severity) : AgentTimelineItemViewModel(turnId)
{
    public string Message { get; } = message;
    public FAInfoBarSeverity Severity { get; } = severity;
    public string DisplayMessage => Severity == FAInfoBarSeverity.Error ? AgentStrings.TurnFailed : Message;
    public Icon StatusIcon => Severity is FAInfoBarSeverity.Error or FAInfoBarSeverity.Warning ? Icon.Warning : Icon.Info;
}

internal sealed class AgentHistoryRecordItem(AgentTurnHistoryRecorded entry) : AgentTimelineItemViewModel(entry.TurnId)
{
    public AgentTurnHistoryRecorded Entry { get; } = entry;
}

// Asks what becomes of the scene when a conversation goes back to before turns that edited it.
internal sealed class AgentGoBackMenu(
    AgentTurnEdits edits, string revertLabel, string keepLabel, Icon keepIcon, bool tellsCount, Func<bool, Task> go)
{
    public string RevertLabel { get; } = revertLabel;
    public bool CanRevert => edits.Obstacle is null;
    // Why the scene cannot go back, or how much goes back with it.
    public string? RevertDetail => edits.Obstacle ?? (tellsCount
        ? string.Format(CultureInfo.CurrentCulture, AgentStrings.TurnEditsToUndo, edits.TurnCount, edits.TransactionCount) : null);
    public string KeepLabel { get; } = keepLabel;
    public Icon KeepIcon { get; } = keepIcon;

    public Task RevertAsync() => go(true);
    public Task KeepAsync() => go(false);
}

// What an AgentHistoryItem asks of its tab.
internal sealed record AgentTurnHistoryActions(
    Func<AgentHistoryItem, Task> Revert, Action<VersionChangeTarget> Open, Func<Guid, PixelSize?> FindFrameSize,
    Func<Guid, Task<AgentTurnFrames?>> RenderAsync, Func<AgentTurnHistoryRecorded, SceneChanges?> FindPlayable, Action<Guid, SceneChanges> Play);

internal sealed class AgentHistoryItem(AgentTurnHistoryRecorded entry, string? scene, AgentTurnHistoryActions actions)
    : AgentTimelineItemViewModel(entry.TurnId), IDisposable
{
    private bool _wasExpanded;

    public AgentTurnHistoryRecorded Entry => entry;
    public int TransactionCount => entry.TransactionCount;
    // Whether it is known of every scene what the edits came to. An earlier version did not record that.
    private bool IsDescribed => entry.Scenes is { Count: > 0 } scenes && scenes.All(edits => edits.ChangeCount.HasValue);
    // By element, what the edits came to, or else the names of the edits.
    public IReadOnlyList<AgentTurnChangeRow> Rows => field ??= IsDescribed ? AgentTurnChangeRow.Create(entry.Scenes, scene, actions.Open) : [];
    public IReadOnlyList<string> Changes => IsDescribed ? [] : entry.Changes ?? [];
    public bool HasChanges => Rows.Count > 0 || Changes.Count > 0;
    // Null until the row is opened, and where there are none.
    public AgentTurnPictures? Pictures { get; private set => Set(ref field, value); }
    internal Task PicturesShown { get; private set; } = Task.CompletedTask;

    public bool IsExpanded
    {
        get;
        set
        {
            if (Set(ref field, value) && value && !_wasExpanded)
            {
                _wasExpanded = true;
                PicturesShown = ShowPicturesAsync();
            }
        }
    }

    private int ElementCount => entry.Scenes?.Sum(edits => edits.ElementCount ?? 0) ?? 0;
    private int ChangeCount => entry.Scenes?.Sum(edits => edits.ChangeCount ?? 0) ?? 0;
    private int MoreCount => Rows.Count > 0
        ? ChangeCount - Rows.Sum(row => row switch { AgentChangeRow change => change.Count, AgentChangedElementRow { HasBadge: true } => 1, _ => 0 })
        : TransactionCount - Changes.Count;
    public bool HasMoreChanges => HasChanges && MoreCount > 0;
    public string MoreChanges => string.Format(CultureInfo.CurrentCulture, AgentStrings.MoreHistoryChanges, MoreCount);

    public string Summary
    {
        get
        {
            var culture = CultureInfo.CurrentCulture;
            // Names the scenes when the turn edited one other than the tab's.
            var others = entry.Scenes is { Count: > 0 } scenes && (scenes.Count > 1 || scenes[0].Scene != scene) ? scenes : null;
            if (IsDescribed && ElementCount > 0)
            {
                return others is null ? string.Format(culture, AgentStrings.TurnChangeCount, ElementCount, ChangeCount)
                    : string.Format(culture, AgentStrings.TurnChangeCountByScene, ElementCount, ChangeCount,
                        string.Join(AgentStrings.SceneListSeparator, others.Select(edits => edits.Scene)));
            }
            return others is null ? string.Format(culture, AgentStrings.TurnEditCount, TransactionCount)
                : string.Format(culture, AgentStrings.TurnEditCountByScene, TransactionCount,
                    string.Join(AgentStrings.SceneListSeparator, others.Select(edits =>
                        string.Format(culture, AgentStrings.SceneEditCount, edits.Scene, edits.TransactionCount))));
        }
    }
    public string DisplayText => Result ?? Summary;
    public bool CanRevert
    {
        get;
        set => Set(ref field, value);
    }

    public string? Result
    {
        get;
        set
        {
            if (Set(ref field, value))
                Notify(nameof(DisplayText));
        }
    }

    public Task RevertAsync() => actions.Revert(this);

    // What the turn changed of the tab's scene, when any of it can be seen or heard.
    private Lazy<SceneChanges?> Playable => field ??= new(() => TurnId is null ? null : actions.FindPlayable(entry));
    public bool CanPlay => Playable.Value is not null;
    public bool IsPlaying
    {
        get;
        private set
        {
            if (Set(ref field, value))
                Notify(nameof(PlayText), nameof(PlayIcon), nameof(PlayIconVariant));
        }
    }
    public string PlayText => IsPlaying ? AgentStrings.ExitTurnPlayback : AgentStrings.PlayTurn;
    public Icon PlayIcon => IsPlaying ? Icon.Stop : Icon.Play;
    public IconVariant PlayIconVariant => IsPlaying ? IconVariant.Filled : IconVariant.Regular;

    public void Play()
    {
        if (TurnId is { } turnId && Playable.Value is { } changes)
            actions.Play(turnId, changes);
    }

    // Marks the rows of what the preview plays at the moment.
    public void ShowPlayback(AgentTurnPlaybackState? state)
    {
        bool wasPlaying = IsPlaying;
        IsPlaying = state is not null && state.TurnId == TurnId;
        if (!wasPlaying && !IsPlaying)
            return;
        foreach (var row in Rows)
            row.IsPlayed = IsPlaying && state!.Current.Parts.Any(part => part.ElementId == row.ElementId);
    }

    private async Task ShowPicturesAsync()
    {
        if (TurnId is not { } turnId || actions.FindFrameSize(turnId) is not { } size)
            return;
        var pictures = new AgentTurnPictures(size);
        Pictures = pictures;
        var frames = await actions.RenderAsync(turnId);
        // It can have left the thread meanwhile.
        if (Pictures != pictures)
            return;
        if (frames is null)
            Pictures = null;
        else
            pictures.Show(frames);
    }

    public void Dispose()
    {
        var pictures = Pictures;
        Pictures = null;
        pictures?.Dispose();
    }
}
