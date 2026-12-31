using System.Net;
using Beutl.Editor;

namespace Beutl.Services;

// The files that a web page needs next to it, for a copy of the page elsewhere.
internal static class WebPageFiles
{
    // A page can only reach what is in its folder. One this large holds other things too, such as a whole project.
    private const long LargeFolder = 500_000_000;
    private const int ManyFiles = 2000;
    private const int MaxNameLength = 1000;
    private static readonly string[] s_texts = [".html", ".htm", ".css", ".js", ".mjs", ".json", ".svg"];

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

    // Those that the page names, for a page whose folder is not its own.
    public static IEnumerable<string> FindNamed(string page) => FindNamed(page, Path.GetDirectoryName(Path.GetFullPath(page))!);

    // The files of the folder that the page names, or a text that it names does.
    private static HashSet<string> FindNamed(string page, string folder)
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
                    if (!File.Exists(file) || !FilePathComparison.IsSameOrDescendant(folder, file) || !found.Add(file)) continue;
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
