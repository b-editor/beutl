using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Sessions;

// The scenes of the project of a file session. save_project writes and lists them, as it does what add_scene adds.
internal sealed class FileProjectScenes(FileEditingSession session) : IProjectScenes
{
    public (string Name, Uri Uri) Reserve(string name) => ProjectSceneFiles.Reserve(session.Project, name);

    public void Add(Scene scene)
    {
        if (session.Project.Items.Contains(scene)) return;

        session.Project.Items.Add(scene);
        session.MarkProjectDirty();
    }

    // As with remove_scene, a file that was saved meanwhile stays.
    public void Remove(Scene scene)
    {
        if (ProjectSceneFiles.IsShownElsewhere(session.Project, scene)) return;

        session.Project.Items.Remove(scene);
        session.MarkProjectDirty();
    }

    // A session keeps the history of the one scene that it edits.
    public HistoryManager? FindHistory(Scene scene) => ReferenceEquals(session.Scene, scene) ? session.History : null;

    public void Save(Scene scene) => session.MarkProjectDirty();
}
