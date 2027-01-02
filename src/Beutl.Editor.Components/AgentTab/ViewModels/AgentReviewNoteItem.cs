using Beutl.Agents;
using FluentIcons.Common;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

// A note as the bar over the composer lists it, and as the message that took it to the agent shows it.
internal sealed class AgentReviewNoteItem(AgentReviewNote note, int number = 0) : AgentBindable, IDisposable
{
    public AgentReviewNote Note
    {
        get;
        set
        {
            if (Set(ref field, value))
                Notify(nameof(Text), nameof(HasText));
        }
    } = note;

    public int Number { get; set => Set(ref field, value); } = number;
    public string? Text => Note.Text;
    public bool HasText => !string.IsNullOrWhiteSpace(Text);
    public string Detail => DetailOf(Note);
    public AgentImagePreview? Picture { get; private set => Set(ref field, value); } =
        note.ImagePath is { } path ? AgentImagePreview.FromFile(path, AgentStrings.CurrentFrame) : null;
    // Stands in for the picture.
    public Icon Icon => Note.EndSeconds is null ? Icon.Location : Icon.ArrowFit;

    public bool IsEditing { get; private set => Set(ref field, value); }
    public string? EditedText { get; set => Set(ref field, value); }

    public void BeginEdit()
    {
        EditedText = Text;
        IsEditing = true;
    }

    public void EndEdit() => IsEditing = false;

    internal void Follow(AgentReviewNote moved)
    {
        if (moved.ImagePath == Note.ImagePath || moved.ImagePath is not { } path)
            return;
        Note = moved;
        var picture = Picture;
        Picture = AgentImagePreview.FromFile(path, AgentStrings.CurrentFrame);
        picture?.Dispose();
    }

    public void Dispose()
    {
        var picture = Picture;
        // The view lets go of it first.
        Picture = null;
        picture?.Dispose();
    }

    // When the note is about and what its mark goes around, such as "0:02.4 · Title +1", or else what it lies on.
    public static string DetailOf(AgentReviewNote note)
    {
        string time = note.EndSeconds is { } end ? $"{FormatTime(note.StartSeconds)}–{FormatTime(end)}" : FormatTime(note.StartSeconds);
        if (note.Elements is not { Count: > 0 } elements)
            return time;
        int others = elements.Skip(1).Count(element => !element.IsBehind);
        return $"{time} · {elements[0].Name}{(others > 0 ? $" +{others}" : "")}";
    }

    public static string FormatTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Round(Math.Abs(seconds), 1));
        string text = time.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours}:{time:mm\\:ss\\.f}")
            : time.ToString(@"m\:ss\.f", CultureInfo.InvariantCulture);
        return seconds < 0 && time > TimeSpan.Zero ? "-" + text : text;
    }

    // What a message that only has notes says, as every message has a text: in the queue and on a phone.
    public static string TextOf(int noteCount) => string.Format(CultureInfo.CurrentCulture, AgentStrings.ReviewNotesCount, noteCount);

    // What the user typed for a message with that text, or null when it only has notes.
    public static string? PromptOf(string text, IReadOnlyList<AgentReviewNote>? notes)
        => notes is { Count: > 0 } && text == TextOf(notes.Count) ? null : text;

    // What names the thread that the message begins: what its first note says, when it only has notes.
    public static string TitleTextOf(string text, IReadOnlyList<AgentReviewNote>? notes)
        => PromptOf(text, notes) ?? notes!.Select(note => note.Text).FirstOrDefault(note => !string.IsNullOrWhiteSpace(note)) ?? text;
}
