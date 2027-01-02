using PackageInstaller = Beutl.Api.Services.PackageInstaller;

namespace Beutl.Editor.Components.FileBrowserTab.Services;

// The names that folders are shown with in place of the ones they have on the disk.
internal static class FolderNames
{
    // Null for a folder that is shown with its own name.
    public static string? Find(string directory)
    {
        string path = Normalize(directory);
        if (IsSame(path, BeutlEnvironment.GetMaterialsDirectoryPath()))
            return Strings.Materials;
        if (IsSame(path, BeutlEnvironment.GetTemplatesDirectoryPath()))
            return Strings.Templates;
        if (NodeTemplateFolder.Is(path))
            return Strings.NodeGraph;

        return PackageInstaller.FindDataPackageDisplayName(path);
    }

    // A shared media folder that was named after the folder itself, which it is unless the user gave it a name.
    public static string OfSharedFolder(string name, string location)
        => name == Path.GetFileName(Normalize(location)) ? Find(location) ?? name : name;

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsSame(string path, string other) => string.Equals(path, Normalize(other), PathBoundary.Comparison);
}
