using Beutl.Editor;
using Beutl.IO;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Services;

internal sealed record SharedMediaFileGroup(string Name, string Location, IReadOnlyList<string> Files);

// Collects the media files a loaded project references in its shared media folders, grouped by folder. It walks the
// model and must run on the UI thread, where the model lives.
internal static class SharedMediaFiles
{
    internal static IReadOnlyList<SharedMediaFileGroup> Collect(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var sources = new List<IFileSource>();
        var seenSources = new HashSet<IFileSource>(ReferenceEqualityComparer.Instance);
        CoreSerializer.Visit(project, visit =>
        {
            if (visit.Value is IFileSource source && seenSources.Add(source))
                sources.Add(source);
            return false;
        });

        string? projectFolder = project.Uri is { IsFile: true } projectUri
            ? Path.GetDirectoryName(projectUri.LocalPath)
            : null;
        var groups = new Dictionary<(string Name, string Location), List<string>>();
        var seenFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (IFileSource source in sources)
        {
            foreach (string path in EnumerateFiles(source))
            {
                if (projectFolder is not null && SharedMediaFolders.IsBelow(projectFolder, path))
                    continue;
                if (!project.SharedMediaFolders.TryGetFolder(path, out string? name, out string? location))
                    continue;
                if (!seenFiles.Add(path))
                    continue;
                if (!groups.TryGetValue((name, location), out List<string>? files))
                    groups[(name, location)] = files = [];
                files.Add(path);
            }
        }

        return
        [
            .. groups
                .OrderBy(pair => pair.Key.Name, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.Location, StringComparer.Ordinal)
                .Select(pair => new SharedMediaFileGroup(
                    pair.Key.Name,
                    pair.Key.Location,
                    [.. pair.Value.Order(StringComparer.Ordinal)]
                )),
        ];
    }

    // A model also reads the files its own file names, such as a material library and its textures, which have to reach
    // the remote with it. A source that was never given a file, such as one a recovery kept, throws for its Uri.
    private static string[] EnumerateFiles(IFileSource source)
    {
        try
        {
            return [.. FileSourceFiles.EnumerateLocalPaths(source)];
        }
        catch (InvalidOperationException)
        {
            return [];
        }
    }
}
