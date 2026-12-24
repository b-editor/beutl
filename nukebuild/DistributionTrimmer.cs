using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json.Nodes;

// Takes the files that nothing loads out of a published output, which every package is made from. The deps.json files
// still list them, which is harmless: the .NET host does not look for a listed file until something asks for it.
internal static class DistributionTrimmer
{
    // Beutl uses a part of ASP.NET Core. The base framework ships whole, since extensions may use any of it.
    private const string AspNetCoreRuntimePack = "runtimepack.Microsoft.AspNetCore.App.Runtime.";

    // Returns the paths of the removed files, relative to the directory and with forward slashes.
    internal static string[] Trim(string directory, string runtimeIdentifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeIdentifier);

        bool isMacOS = runtimeIdentifier.StartsWith("osx-", StringComparison.Ordinal);
        string[] unused =
        [
            .. Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(directory, path).Replace('\\', '/'))
                .Where(path => IsNeverLoaded(directory, path, isMacOS)),
            .. FindUnreferencedAspNetCoreAssemblies(directory),
        ];
        foreach (string path in unused)
            File.Delete(Path.Combine(directory, path));

        string runtimes = Path.Combine(directory, "runtimes");
        if (Directory.Exists(runtimes) && !Directory.EnumerateFiles(runtimes, "*", SearchOption.AllDirectories).Any())
            Directory.Delete(runtimes, recursive: true);

        return unused;
    }

    private static bool IsNeverLoaded(string directory, string path, bool isMacOS) => Path.GetFileName(path) switch
    {
        // Ultz.Native.Assimp has two versions of the library, and Silk.NET.Assimp loads the one named 5.
        "libassimp.so.6" or "libassimp.6.dylib" => true,
        // On macOS only a MoltenVK device can back Skia, so VulkanInstance never offers the driver that runs on the CPU.
        "libvk_swiftshader.dylib" or "vk_swiftshader_icd.json" => isMacOS,
        // Beutl.AgentToolkit brings these to every platform. A macOS package loads the copy next to the executable.
        "libBeutlAVF.dylib" => path.StartsWith("runtimes/", StringComparison.Ordinal)
            && (!isMacOS || File.Exists(Path.Combine(directory, "libBeutlAVF.dylib"))),
        // Debug symbols of a native library, which no crash report of Beutl reads, and of generated string lookups.
        "libHarfBuzzSharp.pdb" or "Beutl.Language.pdb" => true,
        _ => false,
    };

    private static IEnumerable<string> FindUnreferencedAspNetCoreAssemblies(string directory)
    {
        var unreferenced = Directory.GetFiles(directory, "*.deps.json")
            .SelectMany(path => JsonNode.Parse(File.ReadAllText(path))!["targets"]!.AsObject())
            .SelectMany(target => target.Value!.AsObject())
            .Where(library => library.Key.StartsWith(AspNetCoreRuntimePack, StringComparison.Ordinal))
            .SelectMany(library => library.Value!["runtime"]!.AsObject())
            .Select(assembly => assembly.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Dictionary<string, string[]> references = Directory.GetFiles(directory, "*.dll")
            .ToDictionary(path => Path.GetFileName(path), ReadReferences, StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>(references.Keys.Where(file => !unreferenced.Contains(file)));
        while (pending.TryDequeue(out string? file))
        {
            foreach (string reference in references[file])
            {
                if (unreferenced.Remove(reference) && references.ContainsKey(reference))
                    pending.Enqueue(reference);
            }
        }

        return unreferenced.Where(references.ContainsKey);
    }

    // The files of the assemblies that an assembly names; none for a native library.
    private static string[] ReadReferences(string path)
    {
        using var pe = new PEReader(File.OpenRead(path));
        if (!pe.HasMetadata)
            return [];

        MetadataReader metadata = pe.GetMetadataReader();
        return
        [
            .. metadata.AssemblyReferences
                .Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name) + ".dll")
        ];
    }
}
