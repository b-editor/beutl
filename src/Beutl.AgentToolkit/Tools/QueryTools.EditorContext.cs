using System.ComponentModel;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed partial class QueryTools
{
    [McpServerTool(Name = "read_editor_context", ReadOnly = true)]
    [Description("Reads the current editor context for the target scene. In a live editor it reports the playhead time and frame, whether playback is playing, the timeline zoom and visible time range when the timeline view reports them, the object selected in the property tabs, and summaries of the selected elements. In a file-backed session there is no editor, so mode is \"file\" and the playhead, playback state, timeline view, selected object, and selection are null or empty. Times are seconds on the scene timeline, the same scale as element Start. visibleEndSeconds is null when the timeline viewport width is not reported; call this with sceneId in live MCP, or after open_project/create_project in the stdio host.")]
    public ToolResult<EditorContextResponse> ReadEditorContext()
    {
        return Execute(() =>
        {
            IEditingSession session = sessions.RequireSession();
            // The playhead, selection and timeline view belong to the editor's UI thread, so read them there.
            return session.ReadOnSession(() =>
            {
                Scene scene = RequireSceneRoot(session);
                Rational frameRate = scene.GetFrameRate();
                LiveEditorContextSnapshot? context = null;
                IReadOnlyList<Element> selected = [];
                if (session is LiveEditingSession liveSession)
                {
                    context = liveSession.EditorContext?.GetEditorContext();
                    selected = liveSession.TryElements?.GetSelectedElements() ?? [];
                }

                SelectedElementSummary[] summaries = selected
                    .Select(element => new SelectedElementSummary(
                        element.Id.Value.ToString(),
                        element.Name.Value,
                        element.ZIndex.Value,
                        element.Start.Value.ToSeconds(),
                        element.Length.Value.ToSeconds()))
                    .ToArray();
                return new EditorContextResponse(
                    session.Source == EditingSessionSource.LiveEditor ? "live" : "file",
                    scene.Id.Value.ToString(),
                    scene.Name.Value,
                    scene.FrameSize.Value.Width,
                    scene.FrameSize.Value.Height,
                    frameRate.ToDouble(),
                    scene.Duration.Value.ToSeconds(),
                    context?.Playhead?.ToSeconds(),
                    context?.Playhead?.ToFrame(frameRate, MidpointRounding.AwayFromZero),
                    context?.IsPlaying,
                    context?.SelectedObjectId?.ToString(),
                    FiniteOrNull(context?.TimelineScale),
                    FiniteOrNull(context?.VisibleStartSeconds),
                    FiniteOrNull(context?.VisibleEndSeconds),
                    summaries.Select(summary => summary.Id).ToArray(),
                    summaries);
            });

            static double? FiniteOrNull(double? value)
                => value is { } seconds && double.IsFinite(seconds) ? seconds : null;
        });
    }
}

public sealed record EditorContextResponse(
    string Mode,
    string SceneId,
    string SceneName,
    int FrameWidth,
    int FrameHeight,
    double FrameRate,
    double DurationSeconds,
    double? PlayheadSeconds,
    long? PlayheadFrame,
    bool? IsPlaying,
    string? SelectedObjectId,
    double? TimelineScale,
    double? VisibleStartSeconds,
    double? VisibleEndSeconds,
    IReadOnlyList<string> SelectedElementIds,
    IReadOnlyList<SelectedElementSummary> SelectedElements);

public sealed record SelectedElementSummary(
    string Id,
    string Name,
    int ZIndex,
    double StartSeconds,
    double LengthSeconds);
