namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

// What a listing says about a file or a folder, read where the folder is enumerated.
internal readonly record struct FileEntry(string Path, bool IsDirectory, DateTime AddedUtc = default, long Size = 0)
{
    // A copied file keeps the time of its last change, which can be long ago, and a file that is written again keeps that of
    // its creation, so the later one says when it came here.
    public static FileEntry From(FileSystemInfo info) => new(
        info.FullName,
        info is DirectoryInfo,
        info.CreationTimeUtc > info.LastWriteTimeUtc ? info.CreationTimeUtc : info.LastWriteTimeUtc,
        info is FileInfo file ? file.Length : 0);
}
