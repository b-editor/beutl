using System.ComponentModel;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tools;
using ModelContextProtocol.Server;

namespace Beutl.AgentHost;

public sealed record RenameProjectResponse(string ProjectFile);

public sealed record RenameSceneResponse(string SceneId, string SceneFile, string ProjectFile);

// Without a running editor nothing holds the files, so an agent renames them itself.
[McpServerToolType]
internal sealed class AgentHostProjectTools(AgentSessionManager sessions, EditorProjectSessionGateway projects) : ToolBase
{
    private const string Consequences =
        " The project is saved, closed and opened again as it was, shown or in the background, and its scenes keep their IDs. "
        + "Edits made before can no longer be undone. Running exports of the project and a gesture of the user refuse it.";

    [McpServerTool(Name = "rename_project")]
    [Description("Renames the project of the scene: its file, and its folder when that has the same name, with what Beutl keeps beside them." + Consequences)]
    public ValueTask<ToolResult<RenameProjectResponse>> RenameProject(
        [Description("New name, without a folder or an extension.")]
        string name)
        => ExecuteAsync(async () =>
        {
            ProjectSessionResult renamed = await projects.RenameProjectAsync(sessions.RequireSession(), SessionTools.RequireFileName(name, nameof(name)));
            return new RenameProjectResponse(renamed.Project.Uri!.LocalPath);
        });

    [McpServerTool(Name = "rename_scene")]
    [Description("Renames the scene: its name, its file, and its folder when that has the same name. The project follows." + Consequences)]
    public ValueTask<ToolResult<RenameSceneResponse>> RenameScene(
        [Description("New name, without a folder or an extension.")]
        string name)
        => ExecuteAsync(async () =>
        {
            var (scene, opened) = await projects.RenameSceneAsync(sessions.RequireSession(), SessionTools.RequireFileName(name, nameof(name)));
            return new RenameSceneResponse(scene.Id.Value.ToString(), scene.Uri!.LocalPath, opened.Project.Uri!.LocalPath);
        });
}
