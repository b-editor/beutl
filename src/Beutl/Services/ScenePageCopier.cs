using Beutl.Editor;
using Beutl.Editor.Html;
using Beutl.IO;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Services;

// Gives a copy of a scene HTML pages of its own. What is done to the elements of an HTML composition is written to its page, so with one page
// an edit in the copy would change the scene that it was made from, too.
internal static class ScenePageCopier
{
    private const string FolderName = "pages";
    private static readonly string[] s_documents =
        [$".{EditorConstants.ProjectFileExtension}", $".{EditorConstants.SceneFileExtension}", $".{EditorConstants.ElementFileExtension}"];

    // Puts the pages that scene has compositions of, with the files that they need, into the folder of the scene, which is new. Whatever shows
    // one of these files shows its copy from then on. A page that is not there stays what it is.
    public static void Copy(Scene scene, string sceneFolder)
    {
        var copies = new Dictionary<string, string>(HtmlCompositionElements.PathComparer);
        string folder = Path.Combine(sceneFolder, FolderName);
        try
        {
            // The outermost folder first, whose copy can hold the other pages.
            foreach (string page in HtmlCompositionElements.FindPaths(scene).Where(File.Exists).OrderBy(static page => Path.GetDirectoryName(page)!.Length))
            {
                if (!copies.ContainsKey(page)) CopyPage(page, folder, copies);
            }
        }
        catch
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            throw;
        }

        if (copies.Count == 0) return;

        foreach (IFileSource source in new MediaReferenceIndex(scene).GetReferences(includeSharedReferences: true)
                     .Select(static reference => reference.Value).OfType<IFileSource>())
        {
            if (source.Uri is { IsFile: true } uri && copies.TryGetValue(Path.GetFullPath(uri.LocalPath), out string? copy))
                ResourceRelocationService.RelinkFileSource(source, UriHelper.CreateFromPath(copy));
        }
    }

    private static void CopyPage(string page, string folder, Dictionary<string, string> copies)
    {
        string from = Path.GetDirectoryName(page)!;
        string[] files = [.. WebPageFiles.Find(page)];
        // A folder with a project or a scene in it is not that of the page alone.
        if (files.Any(static file => s_documents.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)))
            files = [.. WebPageFiles.FindNamed(page)];

        string name = Path.GetFileName(from) is { Length: > 0 } own ? own : FolderName, to = Path.Combine(folder, name);
        for (int number = 2; Path.Exists(to); number++) to = Path.Combine(folder, $"{name} {number}");
        foreach (string file in files.Append(page).Distinct(HtmlCompositionElements.PathComparer))
        {
            string copy = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
            copies[file] = copy;
        }
    }
}
