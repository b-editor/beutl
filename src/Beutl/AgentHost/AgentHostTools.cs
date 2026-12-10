using System.ComponentModel;
using Avalonia.Threading;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Tools;
using Beutl.Services;
using Beutl.ViewModels;
using ModelContextProtocol.Server;

namespace Beutl.AgentHost;

// ProjectPath is the project the window shows. Each scene names its own project; ProjectShown tells whether that is the one
// the window shows.
public sealed record ListScenesResponse(
    string? ProjectPath, string? ActiveSceneId, IReadOnlyList<LiveSceneSummary> Scenes)
{
    public IReadOnlyList<string>? Warnings { get; init; }
}

public sealed record LiveSceneSummary(
    string SceneId, string Name, int Width, int Height, string Start, string Duration, int Elements,
    string? ProjectPath, bool ProjectShown);

[McpServerToolType]
public sealed class AgentHostTools(
    ProjectService projects, EditorService editors, EditorProjectSessionGateway gateway) : ToolBase
{
    [McpServerTool(Name = "list_scenes")]
    [Description("Lists the scenes of every project loaded in this Beutl window, the one it shows and those it keeps in the background, with each scene's projectPath, without changing what the editor shows or selects. Pass a returned sceneId on each document, edit, history or render call; a scene of a project in the background is edited there, and the user sees the edit when they switch to that project. Each scene call resolves its own target; no attach or prior call is required. instanceId selects the Beutl window independently.")]
    public ToolResult<ListScenesResponse> ListScenes()
        => Execute(() => Dispatcher.UIThread.Invoke(() =>
        {
            IReadOnlyList<LiveScene> scenes = gateway.GetScenes();
            HashSet<Guid> shared = EditorProjectSessionGateway.FindSharedSceneIds(scenes);
            return new ListScenesResponse(
                projects.CurrentProject.Value?.Uri?.LocalPath,
                (editors.SelectedTabItem.Value?.Context.Value as EditViewModel)?.Scene?.Id.Value.ToString(),
                scenes.Select(entry => new LiveSceneSummary(
                    entry.Scene.Id.Value.ToString(), entry.Scene.Name.Value,
                    entry.Scene.FrameSize.Value.Width, entry.Scene.FrameSize.Value.Height,
                    entry.Scene.Start.Value.ToTimeSpan().ToString("c"), entry.Scene.Duration.Value.ToTimeSpan().ToString("c"),
                    entry.Scene.Children.Count, entry.Session?.FilePath, entry.IsShown)).ToArray())
            {
                Warnings = shared.Count == 0
                    ? null
                    :
                    [
                        $"More than one listed scene has the sceneId {string.Join(", ", shared)}, as copies of a project and projects made from one template keep their scenes' IDs. "
                        + "A call with such a sceneId reaches the scene in the project of your own Agent tab thread, else the one in the project the window shows; otherwise it is refused."
                    ]
            };
        }));
}
