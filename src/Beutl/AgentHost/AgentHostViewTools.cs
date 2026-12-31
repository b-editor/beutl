using System.ComponentModel;
using Avalonia.Threading;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tools;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace Beutl.AgentHost;

// Shown tells whether the window shows the scene now. The scene of a project in the background is prepared for when it is.
public sealed record ShowInEditorResponse(
    Guid SceneId, bool Shown, double PlayheadSeconds, long PlayheadFrame, IReadOnlyList<Guid> SelectedElementIds);

// What the user sees, which no other tool changes.
[McpServerToolType]
internal sealed class AgentHostViewTools(AgentSessionManager sessions, EditorService editors) : ToolBase
{
    [McpServerTool(Name = "show_in_editor", Destructive = false, Idempotent = true)]
    [Description("Moves the playhead and selects elements in the running editor, so that the user sees the moment or the elements you mean, and can go on from there. It edits nothing and adds no undo step; every other tool leaves the view alone. Playback stops when the playhead moves. The scene's tab comes to the front when the window shows its project; a project kept in the background stays there, with the playhead and the selection set for when the user opens it. Use it when the user asks to be shown something or when a question is about a certain place, not after each edit. read_editor_context reads the same state.")]
    public ValueTask<ToolResult<ShowInEditorResponse>> ShowInEditor(
        [Description("Where to put the playhead, in seconds from timeline zero as playheadSeconds of read_editor_context, rounded to the nearest frame and kept inside the scene. Omit to leave it where it is.")]
        double? timeSeconds = null,
        [Description("IDs of the elements to select in place of the selected ones, from read_document_summary. The timeline scrolls to the first of them. An empty array selects nothing. Omit to keep the selection.")]
        string[]? elementIds = null,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(async () =>
        {
            if (timeSeconds is null && elementIds is null)
                throw ReconcileException.Rejected("Supply timeSeconds, elementIds, or both.", nameof(timeSeconds));

            IEditingSession session = sessions.RequireSession();
            return await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                Scene scene = RequireSceneRoot(session);
                EditViewModel editor = FindEditor(scene);
                // Everything is checked before anything moves.
                MediaTime? time = timeSeconds is { } seconds ? KeepInScene(scene, ReadFrameTime(scene, seconds, nameof(timeSeconds))) : null;
                Element[]? elements = elementIds switch
                {
                    null => null,
                    [] => [],
                    _ => ReadElements(scene, elementIds),
                };
                // A gesture of the user holds on to what is selected.
                if (editor.HistoryManager.IsEditing) throw new UserEditingException();

                bool shown = AgentRequestEditor.IsShown(editors, editor);
                if (shown) BringToFront(scene);
                if (time is { } target)
                {
                    // Playback would move on from there.
                    await editor.Player.Pause();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (editor.IsDisposingOrDisposed || !editor.IsEnabled.Value) throw new SessionUnavailableException();
                    editor.SeekAndScroll(target);
                }

                var selection = editor.GetRequiredService<IEditorSelection>();
                if (elements is not null)
                {
                    // One can have been deleted while playback stopped.
                    selection.SelectOnly([.. elements.Where(scene.Children.Contains)]);
                    if (selection.SelectedObject.Value is Element first)
                        editor.LocateOnTimeline(first.Range, first.ZIndex.Value, first);
                }

                editor.Player.QueuePreviewRender();
                MediaTime now = editor.GetRequiredService<IEditorClock>().CurrentTime.Value;
                return new ShowInEditorResponse(
                    scene.Id.Value, shown, now.ToSeconds(), now.ToFrame(scene.GetFrameRate(), MidpointRounding.AwayFromZero),
                    [.. selection.SelectedElements.Select(element => element.Id.Value)]);
            });
        });

    private EditViewModel FindEditor(Scene scene)
    {
        IEnumerable<EditViewModel> candidates = scene.FindHierarchicalParent<Project>() is { } project
            ? AgentRequestEditor.EditorsOf(editors, project)
            : editors.TabItems.Select(tab => tab.Context.Value).OfType<EditViewModel>();
        return candidates.FirstOrDefault(editor => ReferenceEquals(editor.Scene, scene) && !editor.IsDisposingOrDisposed && editor.IsEnabled.Value)
            ?? throw new SessionUnavailableException();
    }

    private void BringToFront(Scene scene)
    {
        // A scene in a window of its own brings that window to the front.
        if (!editors.TryGetTabItem(scene, out EditorTabItem? tab) || editors.ShowDetached(tab)) return;

        tab.IsSelected.Value = true;
        editors.SelectedTabItem.Value = tab;
    }

    // The last frame of the scene is the last one that the preview shows.
    private static MediaTime KeepInScene(Scene scene, MediaTime time)
    {
        MediaTime start = scene.Start.Value;
        MediaTime last = start + scene.Duration.Value - MediaTime.FromFrames(1, scene.GetFrameRate());
        return time > last && last > start ? last : time < start ? start : time;
    }
}
