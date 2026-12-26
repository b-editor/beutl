using System.ComponentModel;
using Avalonia.Threading;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Tools;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace Beutl.AgentHost;

// ProjectPath is the project the window shows. Each scene names its own project; ProjectShown tells whether that is the one
// the window shows.
public sealed record ListScenesResponse(
    string? ProjectPath,
    string? ActiveSceneId,
    IReadOnlyList<LiveSceneSummary> Scenes
)
{
    public IReadOnlyList<string>? Warnings { get; init; }
}

public sealed record LiveSceneSummary(
    string SceneId,
    string Name,
    int Width,
    int Height,
    string Start,
    string Duration,
    int Elements,
    string? ProjectPath,
    bool ProjectShown
);

public sealed record EditorContextResponse(
    Guid SceneId,
    IReadOnlyList<Guid> SelectedElementIds,
    Guid? SelectedObjectId,
    double PlayheadSeconds,
    long PlayheadFrame,
    double FrameRate,
    TimelineViewport? Timeline
);

public sealed record TimelineViewport(double StartSeconds, double EndSeconds, float Zoom);

[McpServerToolType]
public sealed class AgentHostTools(ProjectService projects, EditorService editors, EditorProjectSessionGateway gateway)
    : ToolBase
{
    [McpServerTool(Name = "read_editor_context", ReadOnly = true)]
    [Description(
        "Reads the active scene editor in the target Beutl window without changing focus, selection, or playhead. Returns selected element IDs, the selected non-element object ID if any, and the playhead in timeline seconds and zero-based frames (nearest frame). Timeline viewport bounds in seconds and zoom are returned only when the timeline is visible and laid out. Use this to resolve requests referring to the user's current selection or playhead."
    )]
    public ToolResult<EditorContextResponse> ReadEditorContext() =>
        Execute(() =>
            Dispatcher.UIThread.Invoke(() =>
            {
                if (
                    editors.SelectedTabItem.Value?.Context.Value is not EditViewModel editor
                    || editor.IsDisposingOrDisposed
                    || !editor.IsEnabled.Value
                    || editor.Scene is not Scene scene
                )
                {
                    throw new ReconcileException(
                        new ToolError(
                            ErrorCode.NoActiveEditorSession,
                            "No active scene editor is available in this Beutl window.",
                            null,
                            "Select a scene tab in the target window and retry when the editor is enabled."
                        )
                    );
                }

                var selection = editor.GetRequiredService<IEditorSelection>();
                var clock = editor.GetRequiredService<IEditorClock>();
                var time = clock.CurrentTime.Value;
                var rate = scene.GetFrameRate();
                Guid? objectId =
                    selection.SelectedObject.Value is { } selected
                    && selected is not Element and not Scene
                    && (
                        selected is IHierarchical hierarchical
                            ? ReferenceEquals(hierarchical.FindHierarchicalParent<Scene>(), scene)
                            : ReferenceEquals(scene.FindById(selected.Id.Value), selected)
                    )
                        ? selected.Id.Value
                        : null;

                TimelineViewport? viewport = null;
                if (
                    editor.FindToolTab<TimelineTabViewModel>(tab => tab.IsSelected.Value) is { } timeline
                    && timeline.ViewportView?.TryGetTarget(out TimelineTabView? view) == true
                    && view.ReadVisibleViewport(timeline) is { } visible
                    && timeline.Options.Value.Scale is > 0 and < float.PositiveInfinity
                )
                {
                    float scale = timeline.Options.Value.Scale;
                    viewport = new TimelineViewport(
                        visible.Offset.PixelToTime(scale).ToSeconds(),
                        (visible.Offset + visible.Width).PixelToTime(scale).ToSeconds(),
                        scale
                    );
                }

                return new EditorContextResponse(
                    scene.Id.Value,
                    selection
                        .SelectedElements.Where(element =>
                            ReferenceEquals(element.FindHierarchicalParent<Scene>(), scene)
                        )
                        .Select(element => element.Id.Value)
                        .ToArray(),
                    objectId,
                    time.ToSeconds(),
                    time.ToFrame(rate, MidpointRounding.AwayFromZero),
                    rate.ToDouble(),
                    viewport
                );
            })
        );

    [McpServerTool(Name = "list_scenes")]
    [Description(
        "Lists the scenes of every project loaded in this Beutl window, the one it shows and those it keeps in the background, with each scene's projectPath, without changing what the editor shows or selects. Pass a returned sceneId on each document, edit, history or render call; a scene of a project in the background is edited there, and the user sees the edit when they switch to that project. Each scene call resolves its own target; no attach or prior call is required. instanceId selects the Beutl window independently."
    )]
    public ToolResult<ListScenesResponse> ListScenes() =>
        Execute(() =>
            Dispatcher.UIThread.Invoke(() =>
            {
                IReadOnlyList<LiveScene> scenes = gateway.GetScenes();
                HashSet<Guid> shared = EditorProjectSessionGateway.FindSharedSceneIds(scenes);
                return new ListScenesResponse(
                    projects.CurrentProject.Value?.Uri?.LocalPath,
                    (editors.SelectedTabItem.Value?.Context.Value as EditViewModel)?.Scene?.Id.Value.ToString(),
                    scenes
                        .Select(entry => new LiveSceneSummary(
                            entry.Scene.Id.Value.ToString(),
                            entry.Scene.Name.Value,
                            entry.Scene.FrameSize.Value.Width,
                            entry.Scene.FrameSize.Value.Height,
                            entry.Scene.Start.Value.ToTimeSpan().ToString("c"),
                            entry.Scene.Duration.Value.ToTimeSpan().ToString("c"),
                            entry.Scene.Children.Count,
                            entry.Session?.FilePath,
                            entry.IsShown
                        ))
                        .ToArray()
                )
                {
                    Warnings =
                        shared.Count == 0
                            ? null
                            :
                            [
                                $"More than one listed scene has the sceneId {string.Join(", ", shared)}, as copies of a project and projects made from one template keep their scenes' IDs. "
                                    + "A call with such a sceneId reaches the scene in the project of your own Agent tab thread, else the one in the project the window shows; otherwise it is refused.",
                            ],
                };
            })
        );
}
