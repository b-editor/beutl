using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

// What happens to a file that comes to a folder that has one of the same name.
public sealed partial class FileBrowserTabViewModel
{
    // Replaced by tests, which leave nothing in the user's trash.
    internal Func<string, Task<FileTrashResult>> MoveToTrashAsync { get; set; } = FileTrash.MoveAsync;

    // Asks what to do about a file of the same name. The view asks with a menu where the files were dropped, and null cancels
    // all of them. Without a view both files stay, so that none is lost.
    internal Func<FileConflict, Task<FileConflictChoice?>>? ChooseConflictAsync { get; set; }

    private readonly record struct FileDestination(string Name, bool Replaces);

    // The names that the files get in the folder. A file that is not in the result stays away, and null cancels everything.
    // duplicates makes a copy of a file that is in the folder already, as pasting it there does.
    private async Task<IReadOnlyDictionary<string, FileDestination>?> PlanFilesAsync(
        IReadOnlyList<(string LocalPath, bool IsDirectory)> entries, string targetDir, bool move, bool duplicates)
    {
        string[] files = [.. entries.Where(entry => !entry.IsDirectory).Select(entry => entry.LocalPath).Distinct(StringComparer.Ordinal)];
        var destinations = new Dictionary<string, FileDestination>(StringComparer.Ordinal);
        var planned = new HashSet<string>(StringComparer.FromComparison(PathBoundary.Comparison));
        FileConflictAnswer? forRest = null;
        for (int i = 0; i < files.Length; i++)
        {
            string file = files[i];
            string name = Path.GetFileName(file);
            if (FilePathComparison.AreSameCanonicalPath(file, Path.Combine(targetDir, name)))
            {
                // A move to where the file is does nothing, and a drop there is a slip of the hand.
                if (move || !duplicates) continue;

                destinations[file] = new FileDestination(FindFreeName(name), Replaces: false);
            }
            else if (!IsTaken(name))
            {
                destinations[file] = new FileDestination(name, Replaces: false);
            }
            else
            {
                string existing = Path.Combine(targetDir, name);
                bool canReplace = !planned.Contains(name) && File.Exists(existing) && !IsAnyInUse([(existing, false)]);
                FileConflictAnswer answer;
                if (forRest is { } same)
                {
                    answer = same;
                }
                else if (ChooseConflictAsync is { } choose)
                {
                    int remaining = files.Skip(i + 1).Count(other => IsTaken(Path.GetFileName(other)));
                    if (await choose(new FileConflict(name, canReplace, remaining)) is not { } choice)
                        return null;

                    answer = choice.Answer;
                    if (choice.ForRest)
                        forRest = answer;
                }
                else
                {
                    answer = FileConflictAnswer.KeepBoth;
                }

                if (answer == FileConflictAnswer.Skip) continue;

                destinations[file] = answer == FileConflictAnswer.Replace && canReplace
                    ? new FileDestination(name, Replaces: true)
                    : new FileDestination(FindFreeName(name), Replaces: false);
            }

            planned.Add(destinations[file].Name);
        }

        return destinations;

        bool IsTaken(string name)
            => planned.Contains(name) || File.Exists(Path.Combine(targetDir, name)) || Directory.Exists(Path.Combine(targetDir, name));

        string FindFreeName(string name)
        {
            string stem = Path.GetFileNameWithoutExtension(name);
            string extension = Path.GetExtension(name);
            for (int number = 2; ; number++)
            {
                string free = $"{stem} ({number}){extension}";
                if (!IsTaken(free))
                    return free;
            }
        }
    }

    // Runs on the thread pool. A file that replaces another waits beside it until the old one is in the trash, so that a copy
    // that fails or is refused changes nothing. undo takes back what put did.
    private void PutFile(string path, bool replaces, Action<string> put, Action<string> undo)
    {
        if (!replaces || !File.Exists(path))
        {
            put(path);
            return;
        }

        string beside = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.new");
        bool isPlaced = false;
        try
        {
            put(beside);
            FileTrashResult result = MoveToTrashAsync(path).GetAwaiter().GetResult();
            if (result == FileTrashResult.Failed)
                throw new IOException("The file to replace could not be moved to the trash.");
            if (result == FileTrashResult.Refused) return;

            File.Move(beside, path, overwrite: true);
            isPlaced = true;
        }
        finally
        {
            if (!isPlaced && File.Exists(beside))
                undo(beside);
        }
    }

    private static void MoveBack(string beside, string source)
    {
        // A move to another drive that failed leaves its source and a part of the copy.
        if (File.Exists(source))
            File.Delete(beside);
        else
            File.Move(beside, source);
    }

    private void CopyHere(string source, string destination)
    {
        CopyFile(source, destination);
        // A copy on APFS has the time at which its source was made, and the listing sorts by when a file came.
        if (OperatingSystem.IsMacOS())
        {
            try
            {
                File.SetCreationTimeUtc(destination, DateTime.UtcNow);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    // The folder that files go to that are dropped on the page or pasted there, or null where none takes them.
    internal string? TargetDirectory => Page.Value switch
    {
        FileBrowserPage.Folder => RootPath.Value,
        FileBrowserPage.Project when !string.IsNullOrEmpty(_projectDirectory) => Path.Combine(_projectDirectory, ResourcesDirectoryName),
        _ => null,
    };

    internal Task PasteAsync(IReadOnlyList<(string LocalPath, bool IsDirectory)> files)
    {
        switch (Page.Value)
        {
            case FileBrowserPage.Folder when Directory.Exists(RootPath.Value):
                string folder = RootPath.Value;
                return TransferFilesAsync(false, files, folder, folder, () => folder, duplicates: true);
            case FileBrowserPage.Project when !string.IsNullOrEmpty(_projectDirectory):
                return TransferFilesToResourcesAsync(files, move: false);
            default:
                return Task.CompletedTask;
        }
    }
}
