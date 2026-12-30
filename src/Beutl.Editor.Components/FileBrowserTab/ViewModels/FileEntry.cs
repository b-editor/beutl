using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

// What a listing says about a file or a folder, read where the folder is enumerated.
internal readonly record struct FileEntry(string Path, bool IsDirectory, DateTime AddedUtc = default, long Size = 0)
{
    // Listed as a way to the folder alone. What is in it is not looked at, as a drive or a network can take long to answer.
    public bool IsPlace { get; init; }

    // Used by the project, and not there.
    public bool IsMissing { get; init; }

    // The scene that the file holds, of the project that is open.
    public Scene? Scene { get; init; }

    public static FileEntry Place(string path) => new(path, true) { IsPlace = true };

    // A copied file keeps the time of its last change, which can be long ago, and a file that is written again keeps that of
    // its creation, so the later one says when it came here.
    public static FileEntry From(FileSystemInfo info) => new(
        info.FullName,
        info is DirectoryInfo,
        info.CreationTimeUtc > info.LastWriteTimeUtc ? info.CreationTimeUtc : info.LastWriteTimeUtc,
        info is FileInfo file ? file.Length : 0);
}
