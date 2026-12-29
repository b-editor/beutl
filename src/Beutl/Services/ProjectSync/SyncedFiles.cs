using System.Text.Json.Serialization;
using Beutl.RemoteControl;
using Beutl.Serialization;

namespace Beutl.Services.ProjectSync;

// Where a file is on this computer that a project names and that is not one of the project's own. Name is its path among the
// files that it needs around it, such as "index.html" or "models/tree.gltf".
internal sealed record SyncedSource(string Path, string Name)
{
    // How the documents in the version history name the file, seen from the folder of the project: as the first computer that had it does.
    public string? Reference { get; init; }

    // The folder that Name starts from.
    [JsonIgnore]
    public string Root => System.IO.Path.GetFullPath(System.IO.Path.Combine(
        Path, string.Join(System.IO.Path.DirectorySeparatorChar, Enumerable.Repeat("..", Name.Split('/').Length))));
}

// A file outside the folder of a project that a document names, with every name that it can have later. The path stays when the project
// is moved, the place seen from the document when both are, and the place in a shared media folder when that one is.
internal sealed record OutsideFile(string Path, IReadOnlyList<string> Names)
{
    // folder is the shared media folder by which the document names the file. One folder can be in another one.
    public static OutsideFile Of(string file, string document, SharedMediaFolders folders, string? folder)
    {
        var names = new List<string> { file, GetRelativePath(System.IO.Path.GetDirectoryName(document)!, file) };
        if (folder is not null) names.Add(GetReference(folder, folders.GetLocation(folder)));
        if (folders.TryGetFolder(file, out string? inner, out string? location) && inner != folder) names.Add(GetReference(inner, location));
        return new OutsideFile(file, names);

        string GetReference(string name, string root) => $"{SharedMediaFolders.Scheme}:{name}/{GetRelativePath(root, file)}";
    }

    private static string GetRelativePath(string folder, string file) => System.IO.Path.GetRelativePath(folder, file).Replace(System.IO.Path.DirectorySeparatorChar, '/');
}

// What this computer knows of the files of a project besides those that are there. Awaited are the contents that are still to come,
// by the paths that they go to. Foreign are the names of files elsewhere that only a document from another computer names. That
// computer did not have them, and this one does not give them away: nobody here has chosen them, and what has the path here can be
// something private.
internal sealed record SyncedFiles(
    IReadOnlyDictionary<string, SyncedSource> Sources, IReadOnlyDictionary<string, RemoteContent> Awaited, IReadOnlyCollection<string> Foreign)
{
    public static SyncedFiles None { get; } = new(new Dictionary<string, SyncedSource>(), new Dictionary<string, RemoteContent>(), []);

    public static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}

// A project could not be made the same.
internal sealed class ProjectSyncException(ProjectSyncProblem problem) : Exception($"The project is not the same on the other computer: {problem}.")
{
    public ProjectSyncProblem Problem => problem;
}

internal enum ProjectNotSyncableReason
{
    Unreadable,
    // It is not in the folder of the project.
    Outside,
    // Not every system can have a file with the name.
    Name,
    // Another copy of the project on this computer is kept the same already.
    Copy,
}

// The files of a project cannot be read, or cannot be on another computer.
internal sealed class ProjectNotSyncableException(string file, ProjectNotSyncableReason reason, Exception? innerException = null)
    : Exception($"The project cannot be on another computer: {reason}.", innerException)
{
    // What the matter is with.
    public string File => file;

    public ProjectNotSyncableReason Reason => reason;
}
