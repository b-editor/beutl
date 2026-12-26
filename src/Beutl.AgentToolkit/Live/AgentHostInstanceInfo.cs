namespace Beutl.AgentToolkit.Live;

// One main window of a running Beutl. Those of one process share its ProcessId. ProjectName, ProjectPath, SceneId and
// SceneName are what the window shows. Projects lists every project the window has loaded, the one it shows and those it
// keeps in the background, all of which its live tools reach; it is null from an editor that predates the list.
public sealed record AgentHostInstanceInfo(
    string InstanceId,
    int ProcessId,
    string? ProjectName,
    string? ProjectPath,
    string? SceneId,
    string? SceneName
)
{
    public IReadOnlyList<AgentHostInstanceProject>? Projects { get; init; }

    // Whether the window has the project at path loaded, shown or not.
    public bool HasLoaded(string path) =>
        (Projects?.Select(project => project.ProjectPath) ?? (ProjectPath is { } shown ? [shown] : [])).Any(loaded =>
            FilePathComparison.AreSameCanonicalPath(loaded, path)
        );
}

// A project loaded in a window. Shown says whether the window shows it.
public sealed record AgentHostInstanceProject(string? ProjectName, string ProjectPath, bool Shown);

// ConnectedInstanceId is the window that receives calls without an explicit instanceId: the one of the
// host on a direct connection. Through the installed server it is always null, because a call
// without instanceId works headlessly on files and every live call names its target.
public sealed record ListAgentHostInstancesResponse(
    string? ConnectedInstanceId,
    IReadOnlyList<AgentHostInstanceInfo> Instances
);
