using Beutl.Graphics3D.Models;
using Beutl.IO;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Editor;

/// <summary>
/// Lists the local files a file source reads.
/// </summary>
internal static class FileSourceFiles
{
    // Each file source the project saves, once and in the order of the walk. The scenes go into scenes the same way.
    public static List<IFileSource> CollectSources(Project project, List<Scene>? scenes = null)
    {
        var sources = new List<IFileSource>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        CoreSerializer.Visit(project, visit =>
        {
            if (scenes is not null && visit.Value is Scene scene && seen.Add(scene))
                scenes.Add(scene);
            if (visit.Value is IFileSource source && seen.Add(source))
                sources.Add(source);
            return false;
        });
        return sources;
    }

    public static IEnumerable<string> EnumerateReferencedPaths(object value)
    {
        if (value is CoreObject { Uri: { IsAbsoluteUri: true, IsFile: true } uri }) yield return uri.LocalPath;
        if (value is FileInfo file) yield return file.FullName;
        if (value is IFileSource source)
        {
            foreach (string path in EnumerateLocalPaths(source)) yield return path;
        }
    }

    public static IEnumerable<string> EnumerateLocalPaths(IFileSource source)
    {
        // Media and model sources throw from Uri until they have read a file.
        if (source is MediaSource { HasUri: false } or ModelSource { HasUri: false }
            || source.Uri is not { IsAbsoluteUri: true, IsFile: true })
            return [];

        // A model also reads the textures and other files its own file names.
        return source is ModelSource model ? [source.Uri.LocalPath, .. model.Dependencies, .. model.MissingTextures] : [source.Uri.LocalPath];
    }
}
