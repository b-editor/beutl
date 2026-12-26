using System.Collections.Immutable;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.AgentTab;

// The notes for the agent that the user puts on an editor's preview and timeline. They wait in the composer of one of the
// editor's Agent tabs, as a part of its draft, and the preview and the timeline show from here what waits there.
internal sealed class AgentReviewSession(IEditorContext editor) : IDisposable
{
    // Of the marks on the preview, on the timeline and in the pictures, always over white, which keeps them visible on any frame.
    public static readonly Avalonia.Media.Color MarkColor = Avalonia.Media.Color.FromRgb(0x25, 0x63, 0xEB);

    private static readonly ILogger s_logger = Log.CreateLogger<AgentReviewSession>();
    private readonly ReactivePropertySlim<ImmutableArray<AgentReviewNote>> _notes = new([]);

    // Notes that wait for their picture, or for the tab to load.
    private ImmutableArray<AgentReviewNote> _adding = [];
    private Task _work = Task.CompletedTask;

    private IAgentWorkspaceHost Host => editor.GetRequiredService<IAgentWorkspaceHost>();

    // Whether the preview's note tool is on, with which a drag on the timeline's ruler marks a range.
    public ReactivePropertySlim<bool> IsMarking { get; } = new();

    // In the order they are sent, which numbers them from 1.
    public IReadOnlyReactiveProperty<ImmutableArray<AgentReviewNote>> Notes => _notes;

    public bool IsAvailable => AgentComposerLauncher.IsAvailable(editor);

    // A note on the editor's scene. Region is a mark on the frame at start; a stretch of the timeline has an end instead.
    public AgentReviewNote Create(
        MediaTime start,
        MediaTime? end = null,
        AgentNoteRegion? region = null,
        IReadOnlyList<AgentNoteElement>? elements = null,
        string? text = null
    )
    {
        var scene = (Scene)editor.Object;
        return new AgentReviewNote(
            Guid.NewGuid(),
            Seconds(start),
            text,
            end is { } last ? Seconds(last) : null,
            scene.Id.Value.ToString("D"),
            scene.Name.Value,
            region,
            elements is { Count: > 0 } ? elements : null
        );

        double Seconds(MediaTime time) => Math.Round((time - scene.Start.Value).ToSeconds(), 3);
    }

    // The scene time of a note, or null for one of another scene.
    public MediaTime? TimeOf(AgentReviewNote note, double seconds) =>
        editor.Object is Scene scene && note.SceneId == scene.Id.Value.ToString("D")
            ? scene.Start.Value + MediaTime.FromSeconds(seconds)
            : null;

    public Task<AgentMarkedElements> FindMarkedElementsAsync(MediaTime time, AgentNoteRegion mark) =>
        Host.FindMarkedElementsAsync(editor, time, mark, CancellationToken.None);

    // The frame shown with the mark on it, or null when it cannot be drawn: the note then goes without a picture.
    public async Task<AgentAttachedFile?> CapturePictureAsync(AgentNoteRegion mark)
    {
        try
        {
            return await Host.CaptureMarkedFrameAsync(editor, mark, CancellationToken.None);
        }
        catch (Exception ex) when (!Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogWarning(ex, "Could not take the picture of a marked frame.");
            return null;
        }
    }

    public async Task DropPictureAsync(Task<AgentAttachedFile?> picture)
    {
        if (await picture is { } file)
            Host.DeleteUnsentAttachment(file.Path);
    }

    // Completes once every note added so far is in the composer.
    public Task Added => _adding.IsEmpty ? Task.CompletedTask : _work;

    // Shown at once. It goes to the composer when its picture is there, after the notes added before it.
    public Task AddAsync(AgentReviewNote note, Task<AgentAttachedFile?>? picture = null)
    {
        _adding = _adding.Add(note);
        Update();
        return _work = AddAfterAsync(_work, note.Id, picture);
    }

    private async Task AddAfterAsync(Task previous, Guid id, Task<AgentAttachedFile?>? picture)
    {
        await previous;
        try
        {
            string? path = picture is null ? null : (await picture)?.Path;
            // A save turns the editor off for a moment.
            await editor.IsEnabled.FirstAsync(static enabled => enabled);
            if (FindAdding(id) is { } note)
            {
                await AgentComposerLauncher.AddNoteAsync(editor, note with { ImagePath = path });
                // What the user did to it on the way there.
                if (FindAdding(id) is not { } latest)
                    TabWith(id)?.RemoveNote(id);
                else if (latest.Text != note.Text)
                    TabWith(id)?.SetNoteText(id, latest.Text);
            }
            else if (path is not null)
            {
                Host.DeleteUnsentAttachment(path);
            }
        }
        catch (Exception ex) when (!Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogWarning(ex, "Could not add a note for the agent.");
        }
        finally
        {
            _adding = _adding.RemoveAll(note => note.Id == id);
            Update();
        }
    }

    private AgentReviewNote? FindAdding(Guid id) => _adding.FirstOrDefault(note => note.Id == id);

    // What sends a marker to the agent as a note, or null where no agent can take one.
    public static Action? SenderOf(IEditorContext? editor, Marker marker) =>
        editor?.GetService<AgentReviewSession>() is { IsAvailable: true } session
            ? () => _ = session.AddMarkerAsync(marker)
            : null;

    private async Task AddMarkerAsync(Marker marker)
    {
        try
        {
            await AddMarkerCoreAsync(marker);
        }
        catch (Exception ex) when (!Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogWarning(ex, "Could not send a marker to the agent.");
        }
    }

    private async Task AddMarkerCoreAsync(Marker marker)
    {
        MediaTime time = marker.Time.Value;
        string text = string.IsNullOrWhiteSpace(marker.Note.Value) ? marker.Name.Value : marker.Note.Value;
        if (marker is ElementMarker onElement && marker.FindHierarchicalParent<Element>() is { } element)
        {
            if (MarkerEditing.DescribeTarget(onElement, element) is { } target)
                text = $"{target}: {text}";
            await AddAsync(
                Create(
                    time + element.Start.Value,
                    text: text,
                    elements: [AgentComposerLauncher.CreateNoteElement(element)]
                )
            );
        }
        else if (marker is SceneMarker { Position.Value: { } point })
        {
            var pin = new AgentNoteRegion(Math.Round(point.X, 1), Math.Round(point.Y, 1), 0, 0);
            var marked = await FindMarkedElementsAsync(time, pin);
            // Only the frame shown can be drawn without moving the playhead.
            bool isShown = editor.GetService<IEditorClock>()?.CurrentTime.Value == time;
            await AddAsync(
                Create(time, region: pin, elements: marked.Elements, text: text),
                isShown ? CapturePictureAsync(pin) : null
            );
        }
        else
        {
            await AddAsync(Create(time, text: text));
        }
    }

    public void SetText(Guid id, string? text)
    {
        if (TabWith(id) is { } tab)
        {
            tab.SetNoteText(id, text);
        }
        else if (FindAdding(id) is { } note)
        {
            _adding = _adding.Replace(note, note with { Text = string.IsNullOrWhiteSpace(text) ? null : text.Trim() });
            Update();
        }
    }

    public void Remove(Guid id)
    {
        if (TabWith(id) is { } tab)
        {
            tab.RemoveNote(id);
        }
        else
        {
            _adding = _adding.RemoveAll(note => note.Id == id);
            Update();
        }
    }

    private AgentTabViewModel? TabWith(Guid id) =>
        editor.FindToolTab<AgentTabViewModel>(tab => tab.Notes.Any(item => item.Note.Id == id));

    // Called as the tabs change what they hold. closing is one that is about to leave.
    public void Update(AgentTabViewModel? closing = null)
    {
        if (_notes.IsDisposed)
            return;
        AgentTabViewModel? tab = AgentComposerLauncher.FindTab(editor);
        var waiting =
            tab is null || ReferenceEquals(tab, closing) ? [] : tab.Notes.Select(item => item.Note).ToImmutableArray();
        var notes = waiting.AddRange(_adding.Where(note => waiting.All(other => other.Id != note.Id)));
        if (!notes.SequenceEqual(_notes.Value))
            _notes.Value = notes;
    }

    public void Dispose()
    {
        _notes.Dispose();
        IsMarking.Dispose();
    }
}
