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

    // Left in a copy that failed to load but could not be deleted, such as one whose files Windows still locks.
    private const string FailedMarker = ".failed";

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
            Directory.Move(partial, Path.Combine(root, name, id));
        }
        catch
        {
            try
            {
                if (Directory.Exists(partial)) Directory.Delete(partial, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            throw;
        }

        return Path.Combine(root, name, id, name);
    }

    // The newest copy of each development build, as a sideload.
    public static IReadOnlyList<LocalPackage> GetLatest(string root)
    {
        if (!Directory.Exists(root)) return [];
        var list = new List<LocalPackage>();
        foreach (string nameFolder in Directory.GetDirectories(root))
        {
            string name = Path.GetFileName(nameFolder);
            string? latest = Directory.GetDirectories(nameFolder)
                .Where(copy => !copy.EndsWith(PartialSuffix, StringComparison.Ordinal)
                               && !File.Exists(Path.Combine(copy, FailedMarker)))
                .Select(copy => Path.Combine(copy, name))
                .Where(folder => File.Exists(Path.Combine(folder, $"{name}.dll")))
                .OrderBy(folder => folder, StringComparer.Ordinal)
                .LastOrDefault();
            if (latest is not null) list.Add(Create(name, latest));
        }

        return list;
    }

    public static LocalPackage Create(string name, string folder)
        => new() { Name = name, DisplayName = name, InstalledPath = folder, SideLoad = true };

    public static bool IsDevelopmentBuild(string root, LocalPackage package)
        => package.SideLoad
           && package.InstalledPath is { } path
           && Path.GetFullPath(path).StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    // Deletes the copies of name other than those in keep, which may still be loaded. A copy whose files are in use
    // is left for a later reload.
    public static void DeleteCopiesExcept(string root, string name, IEnumerable<string> keep)
    {
        string nameFolder = Path.Combine(root, name);
        if (!Directory.Exists(nameFolder)) return;
        var kept = new HashSet<string>(keep.Select(folder => Path.GetFullPath(Path.GetDirectoryName(folder)!)));
        foreach (string copy in Directory.GetDirectories(nameFolder))
        {
            if (kept.Contains(Path.GetFullPath(copy))) continue;
            try
            {
                Directory.Delete(copy, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    // Deletes a copy that failed to load, given as the folder CopyBuild returned. One that cannot be deleted yet is
    // marked, so it is never taken for the newest build; a later cleanup deletes it.
    public static void DeleteFailedCopy(string copy)
    {
        string folder = Path.GetDirectoryName(copy)!;
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.WriteAllText(Path.Combine(folder, FailedMarker), "");
            }
            catch (Exception markerEx) when (markerEx is IOException or UnauthorizedAccessException)
            {
            }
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
