using System.Collections.ObjectModel;
using Beutl.Agents;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed partial class AgentTabViewModel
{
    private readonly ObservableCollection<AgentReviewNoteItem> _notes = [];

    // What the user marked on the preview and the timeline, which goes along with the next message.
    public ReadOnlyObservableCollection<AgentReviewNoteItem> Notes { get; }
    public bool HasNotes => _notes.Count > 0;
    private bool AwaitsNotes => ReviewSession is { Added.IsCompleted: false };
    public string? NotesTitle
    {
        get;
        private set => Set(ref field, value);
    }

    internal async Task AddNoteAsync(AgentReviewNote note)
    {
        await InitializeAsync();
        // As in PopulateComposerAsync: the draft of the thread can still be on its way.
        while (_managementCompletion is { } pending)
            await pending.Task;
        if (_disposed)
            return;
        _notes.Add(new AgentReviewNoteItem(note));
        OnNotesChanged();
        _ = PrepareNodeAsync();
        _ = RequestUsageLimitsAsync();
    }

    internal void SetNoteText(Guid id, string? text)
    {
        if (_notes.FirstOrDefault(item => item.Note.Id == id) is not { } item)
            return;
        item.Note = item.Note with { Text = string.IsNullOrWhiteSpace(text) ? null : text.Trim() };
        OnNotesChanged();
    }

    internal void RemoveNote(Guid id)
    {
        if (_notes.FirstOrDefault(item => item.Note.Id == id) is { } item)
            RemoveNotes([item]);
    }

    public void RemoveAllNotes() => RemoveNotes([.. _notes]);

    private void RemoveNotes(AgentReviewNoteItem[] items)
    {
        foreach (var item in items)
        {
            _notes.Remove(item);
            item.Dispose();
        }
        OnNotesChanged();
        foreach (string path in items.Select(item => item.Note.ImagePath).OfType<string>())
            DeleteUnsentAttachment(path);
    }

    // The notes of a draft. The files of those that go are left alone, as another draft or a message has them.
    private void SetNotes(IReadOnlyList<AgentReviewNote>? notes)
    {
        notes ??= [];
        if (_notes.Select(item => item.Note).SequenceEqual(notes))
            return;
        var items = notes
            .Select(note =>
            {
                var item = _notes.FirstOrDefault(item =>
                    item.Note.Id == note.Id && item.Note.ImagePath == note.ImagePath
                ) ?? new(note);
                item.Note = note;
                return item;
            })
            .ToArray();
        foreach (var item in _notes.Except(items).ToArray())
            item.Dispose();
        _notes.Clear();
        foreach (var item in items)
            _notes.Add(item);
        OnNotesChanged();
    }

    private void OnNotesChanged()
    {
        for (int index = 0; index < _notes.Count; index++)
            _notes[index].Number = index + 1;
        // The bar keeps its title while it goes away.
        if (_notes.Count > 0)
            NotesTitle = AgentReviewNoteItem.TextOf(_notes.Count);
        MarkDraftChanged();
        Notify(nameof(HasNotes));
        NotifyPromptActions();
        UpdateReviewSession();
    }

    private AgentReviewSession? ReviewSession => _editor.GetService(typeof(AgentReviewSession)) as AgentReviewSession;

    private void UpdateReviewSession(AgentTabViewModel? closing = null) => ReviewSession?.Update(closing);

    // Goes back to the moment the note is about.
    public Task OpenNoteAsync(AgentReviewNote note) =>
        OpenMarkdownLinkAsync(
            new AgentMarkdownLink(
                AgentMarkdownLinkKind.Time,
                SceneId: Guid.TryParse(note.SceneId, out Guid scene) ? scene : null,
                Time: MediaTime.FromSeconds(note.StartSeconds)
            )
        );
}
