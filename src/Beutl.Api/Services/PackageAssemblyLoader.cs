using System.Reflection;
using NuGet.Frameworks;
using NuGet.Packaging;

namespace Beutl.Api.Services;

// Finds the assemblies of an installed package that suit the host's framework, checks that the host has the APIs they
// use, and loads them into a context of their own. PackageManager loads packages for the editor with it, and so does the
// headless host of agents' tools.
internal sealed class PackageAssemblyLoader(PackageCompatibility compatibility)
{
    public (Assembly[] Assemblies, PluginLoadContext LoadContext) Load(LocalPackage package, string installedPath)
    {
        using var reader = new PackageFolderReader(installedPath);
        (string mainDirectory, string[] asmFiles) = GetCompatibleAssemblyPaths(package, installedPath, reader);

        var loadContext = new PluginLoadContext(mainDirectory, reader);
        Assembly[] assemblies = new Assembly[asmFiles.Length];

        int index = 0;
        foreach (string asmFile in asmFiles)
        {
            assemblies[index++] = loadContext.LoadFromAssemblyPath(asmFile);
        }

        return (assemblies, loadContext);
    }

    public void CheckCompatibility(LocalPackage package, string installedPath)
    {
        using var reader = new PackageFolderReader(installedPath);
        GetCompatibleAssemblyPaths(package, installedPath, reader);
    }

    // The assemblies that suit the host's framework, which are neither loaded nor checked.
    public string[] FindAssemblyPaths(string installedPath)
    {
        using var reader = new PackageFolderReader(installedPath);
        return FindAssemblyPaths(installedPath, reader).Assemblies;
    }

    private (string Directory, string[] Assemblies) GetCompatibleAssemblyPaths(
        LocalPackage package, string installedPath, PackageFolderReader reader)
    {
        (string directory, string[] assemblies) = FindAssemblyPaths(installedPath, reader);
        EnsureCompatible(package, directory, reader, assemblies);
        return (directory, assemblies);
    }

    private static (string Directory, string[] Assemblies) FindAssemblyPaths(string installedPath, PackageFolderReader reader)
    {
        NuGetFramework framework = Helper.GetFrameworkName();
        NuGetFramework nearest = Helper.FrameworkReducer
            .GetNearest(framework, reader.GetLibItems().Select(x => x.TargetFramework))
            ?? Helper.FrameworkReducer.GetNearest(framework, reader.GetPackageDependencies().Select(x => x.TargetFramework))
            ?? throw new Exception("Unknown Framework");
        string directory = Path.Combine(installedPath, "lib", nearest.ToString());
        string[] assemblies = Directory.GetFiles(directory, "*.dll");
        // Extensions load in assembly order, and file systems list files in different orders.
        Array.Sort(assemblies, StringComparer.Ordinal);
        return (directory, assemblies);
    }

    // The types of the assembly without those that cannot load.
    public static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.OfType<Type>();
        }
    }

    // Runs before anything loads; references to assemblies that the package brings itself are not checked.
    public void EnsureCompatible(LocalPackage package, string mainDirectory, PackageFolderReader? reader, string[] assemblies)
    {
        compatibility.EnsureCompatible(package, assemblies, () => PackageCompatibility.HostAssemblies(
            assemblies.Select(Path.GetFileNameWithoutExtension).OfType<string>()
                .Concat(new PluginDependencyResolver(mainDirectory, reader).AssemblyNames)));
    }
}
