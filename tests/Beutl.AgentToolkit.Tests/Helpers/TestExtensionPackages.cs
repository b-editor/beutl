using System.Text.Json.Nodes;
using Beutl.Api.Services;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace Beutl.AgentToolkit.Tests.Helpers;

// Installed packages as Beutl's installer leaves them in a profile: a folder under packages/ with the nuspec and the
// assemblies of lib/, and an entry in installedPackages.json.
internal static class TestExtensionPackages
{
    // Compiles source into the package's lib folder as assemblyName.dll and registers the package. references are the
    // assemblies it is compiled against besides the runtime and Beutl.Extensibility.
    public static string Install(
        string profile,
        string id,
        string assemblyName,
        string source,
        params string[] references
    )
    {
        string directory = CreateFolder(profile, id);
        string assembly = Compile(
            Path.Combine(directory, "lib", Helper.GetFrameworkName().GetShortFolderName()),
            assemblyName,
            source,
            references
        );
        return assembly;
    }

    // A package whose assembly is not an assembly at all.
    public static void InstallCorrupt(string profile, string id, string assemblyName)
    {
        string directory = CreateFolder(profile, id);
        string lib = Directory
            .CreateDirectory(Path.Combine(directory, "lib", Helper.GetFrameworkName().GetShortFolderName()))
            .FullName;
        File.WriteAllBytes(Path.Combine(lib, assemblyName + ".dll"), [0x4D, 0x5A, 0x00, 0x01, 0x02, 0x03]);
    }

    // A package that installedPackages.json lists and the packages folder does not hold.
    public static void RegisterOnly(string profile, string id) => Register(profile, id, "1.0.0");

    public static string Compile(string directory, string name, string source, params string[] references)
    {
        string path = Path.Combine(Directory.CreateDirectory(directory).FullName, $"{name}.dll");
        // The shared framework's facades and implementations, so that every type a signature of Beutl names resolves.
        string runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        EmitResult result = CSharpCompilation
            .Create(
                name,
                [CSharpSyntaxTree.ParseText(source)],
                [
                    // Windows keeps native libraries, such as System.IO.Compression.Native.dll, beside the managed ones.
                    .. Directory
                        .GetFiles(runtimeDirectory, "System.*.dll")
                        .Where(file => !file.EndsWith(".Native.dll", StringComparison.Ordinal))
                        .Select(file => MetadataReference.CreateFromFile(file)),
                    MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                    MetadataReference.CreateFromFile(typeof(Beutl.Extensibility.McpToolExtension).Assembly.Location),
                    .. references.Select(reference => MetadataReference.CreateFromFile(reference)),
                ],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            )
            .Emit(path);
        Assert.That(result.Success, Is.True, () => string.Join(Environment.NewLine, result.Diagnostics));
        return path;
    }

    private static string CreateFolder(string profile, string id)
    {
        const string version = "1.0.0";
        string directory = Directory.CreateDirectory(Path.Combine(profile, "packages", $"{id}.{version}")).FullName;
        // The installer leaves the archive beside what it extracts, and finds the package by it.
        File.WriteAllText(Path.Combine(directory, $"{id}.{version}.nupkg"), "");
        File.WriteAllText(
            Path.Combine(directory, id + ".nuspec"),
            $"<package><metadata><id>{id}</id><version>{version}</version><authors>test</authors><description>test</description>"
                + $"<tags>effects</tags><dependencies><group targetFramework=\"{Helper.GetFrameworkName().GetShortFolderName()}\" /></dependencies></metadata></package>"
        );
        Register(profile, id, version);
        return directory;
    }

    private static void Register(string profile, string id, string version)
    {
        string file = Path.Combine(profile, "installedPackages.json");
        JsonArray packages = File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file))!.AsArray() : [];
        packages.Add(
            new JsonObject
            {
                ["Name"] = id,
                ["Version"] = version,
                ["BeutlVersion"] = BeutlApplication.Version,
            }
        );
        File.WriteAllText(file, packages.ToJsonString());
    }
}
