using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

// The scenes of the project that is edited, which come and go together with their files.
internal interface IProjectScenes
{
    // Where the file of a new scene with that name goes, and the name, which gets a number when it is taken.
    (string Name, Uri Uri) Reserve(string name);

    void Add(Scene scene);

    void Remove(Scene scene);

    // The history of the scene while its editor is open, which records and saves what is done to it.
    HistoryManager? FindHistory(Scene scene);

    void Save(Scene scene);
}
