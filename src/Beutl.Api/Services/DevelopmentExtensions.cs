namespace Beutl.Api.Services;

// The copies of development builds that an agent or a user reloads into the running editor (b-editor/beutl#5386). Each
// reload copies the build output to a fresh folder, <root>/<name>/<copy>/<name>/, because a build copied over the
// path of one still loaded runs the old code on macOS, and Windows locks the loaded files. The newest copy of each
// name is loaded again at startup, without the confirmation sideloads ask for. The root sits inside the sideloads
// folder, under a name no sideload can have, so the sideload scan passes over it.
internal static class DevelopmentExtensions
{
    public const string FolderName = ".development";

    public static string Root => Path.Combine(Helper.SideLoadsPath, FolderName);

    private const string PartialSuffix = ".partial";

    // Left in a copy that failed to load or was removed but could not be deleted, such as one whose files Windows still
    // locks, so it never loads again.
    private const string FailedMarker = ".failed";

    // Beside the copied build: the build output folder it was copied from, which the settings show.
    private const string SourceFile = ".source";

    // Copies the build output to a new folder and returns the folder to load. The copy is written under another name
    // and moved into place once complete, so a failed copy is never taken for the newest build.
    public static string CopyBuild(string root, string buildOutput, string name)
    {
        // Sortable, so the newest copy is the last by name.
        string id = $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}"[..26];
        string partial = Path.Combine(root, name, id + PartialSuffix);
        try
        {
            CopyDirectory(buildOutput, Path.Combine(partial, name));
            File.WriteAllText(Path.Combine(partial, SourceFile), Path.GetFullPath(buildOutput));
            Directory.Move(partial, Path.Combine(root, name, id));
        }
        catch
        {
            try
            {
                if (Directory.Exists(partial))
                    Directory.Delete(partial, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

            throw;
        }

        return Path.Combine(root, name, id, name);
    }

    // The newest copy of each development build, as a sideload.
    public static IReadOnlyList<LocalPackage> GetLatest(string root) =>
        [.. List(root).Select(build => Create(build.Name, build.Folder))];

    // The development builds that load at the next start: the newest copy of each name, ordered by name.
    public static IReadOnlyList<DevelopmentBuild> List(string root)
    {
        if (!Directory.Exists(root))
            return [];
        var list = new List<DevelopmentBuild>();
        foreach (string nameFolder in Directory.GetDirectories(root).Order(StringComparer.Ordinal))
        {
            string name = Path.GetFileName(nameFolder);
            string? latest = Directory
                .GetDirectories(nameFolder)
                .Where(copy =>
                    !copy.EndsWith(PartialSuffix, StringComparison.Ordinal)
                    && !File.Exists(Path.Combine(copy, FailedMarker))
                    && File.Exists(Path.Combine(copy, name, $"{name}.dll"))
                )
                .OrderBy(copy => copy, StringComparer.Ordinal)
                .LastOrDefault();
            if (latest is not null)
                list.Add(new DevelopmentBuild(name, Path.Combine(latest, name), ReadSource(latest)));
        }

        return list;
    }

    private static string? ReadSource(string copy)
    {
        try
        {
            string path = Path.Combine(copy, SourceFile);
            if (!File.Exists(path))
                return null;
            string source = File.ReadAllText(path).Trim();
            return source.Length > 0 ? source : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static LocalPackage Create(string name, string folder) =>
        new()
        {
            Name = name,
            DisplayName = name,
            InstalledPath = folder,
            SideLoad = true,
        };

    public static bool IsDevelopmentBuild(string root, LocalPackage package) =>
        package.SideLoad
        && package.InstalledPath is { } path
        && Path.GetFullPath(path)
            .StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    // Deletes the copies of name other than those in keep, which may still be loaded. A copy whose files are in use
    // is left for a later reload.
    public static void DeleteCopiesExcept(string root, string name, IEnumerable<string> keep)
    {
        string nameFolder = Path.Combine(root, name);
        if (!Directory.Exists(nameFolder))
            return;
        var kept = new HashSet<string>(keep.Select(folder => Path.GetFullPath(Path.GetDirectoryName(folder)!)));
        foreach (string copy in Directory.GetDirectories(nameFolder))
        {
            if (kept.Contains(Path.GetFullPath(copy)))
                continue;
            try
            {
                Directory.Delete(copy, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // Deletes a copy that failed to load, given as the folder CopyBuild returned. One that cannot be deleted yet is
    // marked, so it is never taken for the newest build; a later cleanup deletes it.
    public static void DeleteFailedCopy(string copy) => DeleteOrMark(Path.GetDirectoryName(copy)!);

    // Deletes every copy of name, so that it does not load at the next start. A copy that cannot be deleted yet, such
    // as one Windows still locks, is marked so that it never loads; a later reload or removal deletes it.
    public static void DeleteAll(string root, string name)
    {
        string nameFolder = Path.Combine(root, name);
        if (!Directory.Exists(nameFolder))
            return;
        foreach (string copy in Directory.GetDirectories(nameFolder))
            DeleteOrMark(copy);
        try
        {
            if (!Directory.EnumerateFileSystemEntries(nameFolder).Any())
                Directory.Delete(nameFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void DeleteOrMark(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.WriteAllText(Path.Combine(folder, FailedMarker), "");
            }
            catch (Exception markerEx) when (markerEx is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (string directory in Directory.GetDirectories(source))
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }
}

// A development build that loads at the next start. Folder is its newest copy, and BuildOutput the folder it was copied
// from, unknown for a copy made before it was recorded.
internal sealed record DevelopmentBuild(string Name, string Folder, string? BuildOutput);
