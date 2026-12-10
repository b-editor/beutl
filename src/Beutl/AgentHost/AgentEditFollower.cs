using System.Text.Json;
using Avalonia.Threading;
using Beutl.AgentToolkit.Live;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Beutl.AgentHost;

// Experimental "follow" mode: while AiAgentConfig.FollowLiveMcpEdits is on, the editor jumps to
// whatever a live MCP client just edited or rendered (scene tab, selection, playhead, timeline
// scroll, property editor), so the user can watch the agent work.
public sealed partial class AgentEditFollower(EditorService editorService, AiAgentConfig config)
{
    public bool IsEnabled => config.FollowLiveMcpEdits.Value;

    // The undo stack top and redo depth, taken on the UI thread before an agent call runs.
    internal readonly record struct HistoryMark(HistoryTransaction? UndoTop, int RedoCount);

    private sealed record EditTarget(
        Element? Element,
        CoreObject? Object,
        string? PropertyName,
        MediaTime? Time,
        TimeRange? RemovedRange = null,
        int RemovedZIndex = 0);

    internal HistoryMark? Capture(EditViewModel editor)
    {
        if (!IsEnabled || editor.IsDisposingOrDisposed)
            return null;

        try
        {
            return new HistoryMark(editor.HistoryManager.PeekUndo(), editor.HistoryManager.RedoCount);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    // Finds the transaction the agent call committed, undid or redid, and navigates to it once the
    // call has returned.
    internal void FollowHistoryChange(EditViewModel editor, HistoryMark mark)
    {
        if (editor.IsDisposingOrDisposed)
            return;

        HistoryTransaction? changed;
        try
        {
            HistoryManager history = editor.HistoryManager;
            HistoryTransaction? undoTop = history.PeekUndo();
            // Undo, by any number of steps, deepens the redo stack and leaves the last reverted
            // transaction on top of it; a commit or a redo puts another transaction on top of the
            // undo stack.
            if (history.RedoCount > mark.RedoCount)
                changed = history.PeekRedo();
            else if (!ReferenceEquals(undoTop, mark.UndoTop))
                changed = undoTop;
            else
                return;

            if (changed is null)
                return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (ResolveTarget(editor.Scene, changed.Operations) is { } target)
            Dispatcher.UIThread.Post(() => NavigateToEdit(editor, target), DispatcherPriority.Normal);
    }

    // render_still is the agent's single-frame check, so show the user the same frame. Register
    // ahead of AgentHostSceneRouter, which strips sceneId from the arguments.
    internal static void AddFilters(IMcpRequestFilterBuilder filters)
    {
        filters.AddCallToolFilter(next => async (context, cancellationToken) =>
        {
            if (context.Params is not { Name: "render_still", Arguments: { } arguments }
                || !arguments.TryGetValue(AgentHostSceneRouting.SceneIdArgument, out JsonElement id)
                || id.ValueKind != JsonValueKind.String
                || !Guid.TryParse(id.GetString(), out Guid sceneId)
                || context.Services?.GetService<AgentEditFollower>() is not { IsEnabled: true } follower)
            {
                return await next(context, cancellationToken);
            }

            double seconds = 0;
            if (arguments.TryGetValue("timeSeconds", out JsonElement time)
                && !(time.TryGetDouble(out seconds) && seconds is >= 0 and < 1e9))
            {
                return await next(context, cancellationToken);
            }

            // Seek before rendering when the scene already has a tab. A closed scene only gets
            // its background tab while the call resolves its target, so seek after it instead.
            if (await follower.ShowFrameAsync(sceneId, MediaTime.FromSeconds(seconds)))
                return await next(context, cancellationToken);

            CallToolResult result = await next(context, cancellationToken);
            await follower.ShowFrameAsync(sceneId, MediaTime.FromSeconds(seconds));
            return result;
        });
    }

    // `sceneTime` is relative to the scene start, as in render_still. Returns false when the scene
    // has no editor tab yet.
    internal async Task<bool> ShowFrameAsync(Guid sceneId, MediaTime sceneTime)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (FindEditor(sceneId) is not { } editor)
                return false;
            if (!CanNavigate(editor))
                return true;

            Activate(editor);
            if (editor.Player.IsPlaying.Value)
                return true;

            Scene scene = editor.Scene;
            Rational rate = editor.Player.GetFrameRate();
            MediaTime last = (scene.Start.Value + scene.Duration.Value - new MediaTime(1)).RoundToFrame(rate, MidpointRounding.ToNegativeInfinity);
            MediaTime time = (scene.FromWindowTime(sceneTime)).RoundToFrame(rate, MidpointRounding.AwayFromZero);
            editor.SeekAndScroll(Clamp(time, scene.Start.Value, last));
            return true;
        }, DispatcherPriority.Normal);
    }

    // Only an editor among the tabs the window shows is followed. One of a project kept in the background waits there
    // unseen, and following its edit would move what the user sees into that project, or leave its selection and playhead
    // changed for when the user switches to it.
    private bool CanNavigate(EditViewModel editor)
        => IsEnabled && !editor.IsDisposingOrDisposed && editor.IsEnabled.Value
           && editorService.TabItems.Any(item => ReferenceEquals(item.Context.Value, editor));

    private EditViewModel? FindEditor(Guid sceneId)
        => editorService.TabItems
            .Select(item => item.Context.Value)
            .OfType<EditViewModel>()
            .FirstOrDefault(editor => !editor.IsDisposingOrDisposed && editor.Scene?.Id.Value == sceneId);

    // Live MCP binds closed scenes to unselected background tabs; bring the edited one forward. A scene in a window of its own
    // is on the screen already, and only the user brings a window to the front.
    private void Activate(EditViewModel editor)
    {
        EditorTabItem? tab = editorService.TabItems.FirstOrDefault(item => ReferenceEquals(item.Context.Value, editor));
        if (tab is null || ReferenceEquals(editorService.SelectedTabItem.Value, tab) || editorService.IsDetached(tab))
            return;

        tab.IsSelected.Value = true;
        editorService.SelectedTabItem.Value = tab;
    }

    private void NavigateToEdit(EditViewModel editor, EditTarget target)
    {
        if (!CanNavigate(editor))
            return;

        Activate(editor);
        TimelineTabViewModel? timeline = editor.FindToolTab<TimelineTabViewModel>();
        if (target.Element is not { } element)
        {
            // Nothing left to select; show where the removed element was.
            if (target.RemovedRange is { } removed)
                timeline?.ScrollTo.Execute((removed, target.RemovedZIndex));
            return;
        }

        // Following an edit to the element already selected still tells the editor, which reopens a closed
        // element property tab on it.
        editor.GetRequiredService<IEditorSelection>().Select(element, notifyIfSelected: true);
        if (!editor.Player.IsPlaying.Value)
        {
            IEditorClock clock = editor.GetRequiredService<IEditorClock>();
            Rational rate = editor.Player.GetFrameRate();
            MediaTime last = (element.Range.End - new MediaTime(1)).RoundToFrame(rate, MidpointRounding.ToNegativeInfinity);
            // Keep the playhead when it already shows the element; otherwise move it the least.
            MediaTime time = Clamp(target.Time ?? clock.CurrentTime.Value, element.Start.Value, last);
            if (clock.CurrentTime.Value != time)
                clock.Seek(time);
        }

        if (timeline is not null)
        {
            timeline.ScrollTo.Execute((element.Range, element.ZIndex.Value));
            timeline.HighlightElement.Execute(element);
        }

        // Selecting the element above opened it in an element property tab, possibly next to tabs pinned to
        // other elements, so reveal the edit in the tab showing this element.
        if (target.Object is { } edited && !ReferenceEquals(edited, element)
            && editor.FindToolTab<ElementPropertyTabViewModel>(t => t.Element.Value == element) is { } properties)
        {
            properties.IsSelected.Value = true;
            properties.Reveal(edited, target.PropertyName);
        }

        // Selection alone does not redraw the preview, and its bounds outline the selected layer.
        editor.Player.QueuePreviewRender();
    }
}
