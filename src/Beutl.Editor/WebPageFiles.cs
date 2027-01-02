using System.Net;
using Beutl.Editor.Html;

namespace Beutl.Editor;

// The files that a web page needs next to it, for a copy of the page elsewhere.
internal static class WebPageFiles
{
    // A page can only reach what is in its folder. One this large holds other things too, such as a whole project.
    private const long LargeFolder = 500_000_000;
    private const int ManyFiles = 2000;
    private const int MaxNameLength = 1000;
    private static readonly string[] s_texts = [".html", ".htm", ".css", ".js", ".mjs", ".json", ".svg"];

    private static readonly string[] s_documents =
        [$".{EditorConstants.ProjectFileExtension}", $".{EditorConstants.SceneFileExtension}", $".{EditorConstants.ElementFileExtension}"];

    public static bool IsPage(string file)
        => Path.GetExtension(file).ToLowerInvariant() is ".html" or ".htm";

    // The page can be among them.
    public static IEnumerable<string> Find(string page)
    {
        var folder = new DirectoryInfo(Path.GetDirectoryName(page)!);
        bool leavesOut = false;
        FileInfo[] files = !folder.Exists ? [] :
        [
            .. folder.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Where(file =>
                {
                    bool isLeftOut = IsLeftOut(Path.GetRelativePath(folder.FullName, file.FullName));
                    leavesOut |= isLeftOut;
                    return !isLeftOut;
                })
                .Take(ManyFiles + 1),
        ];
        if (files.Length > ManyFiles || files.Sum(file => file.Length) > LargeFolder) return FindNamed(page, folder.FullName);

        // A link to somewhere else leads the page nowhere.
        IEnumerable<string> found = files.Select(file => file.FullName).Where(file => FilePathComparison.IsSameOrDescendant(folder.FullName, file));
        return leavesOut && File.Exists(page) ? found.Union(FindNamed(page, folder.FullName)) : found;
    }

    // Unless the page names it, as it can a script: what is hidden, such as the history of a repository, and packages.
    private static bool IsLeftOut(string path)
        => path.Split(Path.DirectorySeparatorChar).Any(part => part.StartsWith('.') || part == "node_modules");

    // What a copy of the page takes along, with the page first. destination is the folder that the copy goes to. What the page
    // names there comes along too, as the page finds it by the same relative path from its copy.
    public static string[] FindForCopy(string page, string? destination = null)
    {
        page = Path.GetFullPath(page);
        string[] files = [.. Find(page)];
        // A folder with a project or a scene in it is not that of the page alone.
        if (files.Any(IsDocument) || (destination != null && FilePathComparison.IsSameOrDescendant(Path.GetDirectoryName(page)!, destination)))
            files = [.. FindNamed(page, Path.GetDirectoryName(page)!)];

        return [page, .. files.Where(file => !IsDocument(file))
            .Distinct(HtmlCompositionElements.PathComparer)
            .Where(file => !HtmlCompositionElements.PathComparer.Equals(file, page))
            .Order(StringComparer.Ordinal)];
    }

    private static bool IsDocument(string file) => s_documents.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase);

    // Where a file of the folder of a page goes in the copy of that folder.
    public static string GetCopyPath(string folder, string file, string copyFolder)
    {
        string copy = Path.Combine(copyFolder, GetPathInFolder(folder, file));
        return ProjectAssetPaths.IsBelow(copyFolder, copy) ? copy
            : throw new IOException($"The copy of '{file}' would be outside '{copyFolder}'.");
    }

    public static string GetPathInFolder(string folder, string file)
        => ProjectAssetPaths.IsBelow(folder, file) ? Path.GetRelativePath(folder, file)
            : throw new IOException($"'{file}' is outside the folder '{folder}'.");

    // Those that the page names, for a page whose folder is not its own. These are to be kept, so a path that leaves the folder
    // and comes back through a link counts too. onMissing gets each path that names no file.
    public static IEnumerable<string> FindNamed(string page, Action<string> onMissing)
        => FindNamed(page, Path.GetDirectoryName(Path.GetFullPath(page))!, onMissing, forCopy: false);

    // The files of the folder that the page names, or a text that it names does.
    private static HashSet<string> FindNamed(string page, string folder, Action<string>? onMissing = null, bool forCopy = true)
    {
        var found = new HashSet<string>(StringComparer.Ordinal) { page };
        var texts = new Queue<string>([page]);
        while (texts.TryDequeue(out string? text))
        {
            string content = File.ReadAllText(text);
            if (IsPage(text)) content = WebUtility.HtmlDecode(content);
            foreach (string name in FindNames(Uri.UnescapeDataString(content)))
            {
                foreach (string start in (ReadOnlySpan<string>)[folder, Path.GetDirectoryName(text)!])
                {
                    string file = Path.GetFullPath(Path.Combine(start, name.TrimStart('/', '\\')));
                    if (!File.Exists(file))
                    {
                        onMissing?.Invoke(file);
                        continue;
                    }

                    // A copy keeps the path as it is written, so a link from outside that leads back in does not count for one.
                    if (forCopy && !ProjectAssetPaths.IsBelow(folder, file)) continue;
                    if (!FilePathComparison.IsSameOrDescendant(folder, file) || !found.Add(file)) continue;
                    if (s_texts.Contains(Path.GetExtension(file).ToLowerInvariant())) texts.Enqueue(file);
                }
            }
        }

        return found;
    }

    // Whatever can name a file: what is between quotes or brackets, and the parts of it, as in "small.png 1x, large.png 2x".
    private static IEnumerable<string> FindNames(string text)
        => text.Split(['"', '\'', '`', '(', ')', '<', '>', '\r', '\n', '\0'], StringSplitOptions.TrimEntries)
            .SelectMany(part => part.Split([' ', '\t', ',', ';', '=', '?', '#']).Prepend(part))
            .Where(name => name.Length <= MaxNameLength && name.Contains('.'))
            .Distinct(StringComparer.Ordinal);
}
