using System.Text.Json.Nodes;
using Beutl.UnitTests.TestInfrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Beutl.UnitTests.Build;

[TestFixture]
public class DistributionTrimmerTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("beutl-trimmer-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [Test]
    public void Trim_RemovesTheAspNetCoreAssembliesThatNothingReferences()
    {
        // Beutl uses Kestrel, which uses Http. Nothing outside of ASP.NET Core uses Mvc, which uses Razor and Http.
        EmitAssembly("Microsoft.AspNetCore.Http");
        EmitAssembly("Microsoft.AspNetCore.Kestrel", "Microsoft.AspNetCore.Http");
        EmitAssembly("Microsoft.AspNetCore.Razor");
        EmitAssembly("Microsoft.AspNetCore.Mvc", "Microsoft.AspNetCore.Razor", "Microsoft.AspNetCore.Http");
        EmitAssembly("Beutl", "Microsoft.AspNetCore.Kestrel");
        EmitAssembly("System.Unreferenced");
        string[] aspNetCore =
        [
            "Microsoft.AspNetCore.Http.dll",
            "Microsoft.AspNetCore.Kestrel.dll",
            "Microsoft.AspNetCore.Mvc.dll",
            "Microsoft.AspNetCore.Razor.dll",
        ];
        WriteManifest(
            "Beutl",
            new()
            {
                ["runtimepack.Microsoft.AspNetCore.App.Runtime.linux-x64/11.0.1"] = CreateRuntimePack(aspNetCore),
                ["runtimepack.Microsoft.NETCore.App.Runtime.linux-x64/11.0.1"] = CreateRuntimePack(
                    "System.Unreferenced.dll"
                ),
            }
        );

        string[] removed = DistributionTrimmer.Trim(_directory, "linux-x64");

        Assert.Multiple(() =>
        {
            Assert.That(
                removed,
                Is.EquivalentTo(new[] { "Microsoft.AspNetCore.Mvc.dll", "Microsoft.AspNetCore.Razor.dll" })
            );
            Assert.That(
                GetFiles("*.dll"),
                Is.EquivalentTo(
                    new[]
                    {
                        "Beutl.dll",
                        "Microsoft.AspNetCore.Http.dll",
                        "Microsoft.AspNetCore.Kestrel.dll",
                        "System.Unreferenced.dll",
                    }
                )
            );
            Assert.That(
                ReadManifest("Beutl"),
                Is.EqualTo(
                    new[]
                    {
                        "Microsoft.AspNetCore.Http.dll",
                        "Microsoft.AspNetCore.Kestrel.dll",
                        "System.Unreferenced.dll",
                    }
                ),
                "An extension can bring a copy only of what Beutl does not list."
            );
        });
    }

    [Test]
    public void Trim_KeepsWhatAnyOfTheProgramsReferences()
    {
        // The app and its helpers share one folder, and a helper can use a part that the app does not.
        EmitAssembly("Microsoft.AspNetCore.Cors");
        EmitAssembly("Beutl");
        EmitAssembly("Beutl.Helper", "Microsoft.AspNetCore.Cors");
        foreach (string program in new[] { "Beutl", "Beutl.Helper" })
        {
            WriteManifest(
                program,
                new()
                {
                    ["runtimepack.Microsoft.AspNetCore.App.Runtime.win-x64/11.0.1"] = CreateRuntimePack(
                        "Microsoft.AspNetCore.Cors.dll"
                    ),
                }
            );
        }

        Assert.That(DistributionTrimmer.Trim(_directory, "win-x64"), Is.Empty);
    }

    [TestCase("osx-arm64", "libassimp.5.dylib", "libBeutlAVF.dylib", "Beutl.pdb")]
    [TestCase(
        "linux-x64",
        "libassimp.5.dylib",
        "libBeutlAVF.dylib",
        "Beutl.pdb",
        "libvk_swiftshader.dylib",
        "vk_swiftshader_icd.json"
    )]
    public void Trim_RemovesTheFilesThatNothingLoads(string runtimeIdentifier, params string[] kept)
    {
        foreach (
            string file in new[]
            {
                "libassimp.5.dylib",
                "libassimp.6.dylib",
                "libBeutlAVF.dylib",
                "Beutl.pdb",
                "Beutl.Language.pdb",
                "libHarfBuzzSharp.pdb",
                "libvk_swiftshader.dylib",
                "vk_swiftshader_icd.json",
                "runtimes/osx-arm64/native/libBeutlAVF.dylib",
            }
        )
        {
            WriteFile(file);
        }

        DistributionTrimmer.Trim(_directory, runtimeIdentifier);

        Assert.Multiple(() =>
        {
            Assert.That(GetFiles("*"), Is.EquivalentTo(kept));
            Assert.That(Directory.GetDirectories(_directory), Is.Empty);
        });
    }

    [Test]
    public void Trim_KeepsTheOnlyCopyOfTheMacOSLibrary()
    {
        const string Copy = "runtimes/osx-arm64/native/libBeutlAVF.dylib";
        WriteFile(Copy);

        DistributionTrimmer.Trim(_directory, "osx-arm64");

        Assert.That(GetFiles("*"), Is.EqualTo(new[] { Copy }));
    }

    [Test]
    public void EveryTargetThatShipsBeutlLeavesTheUnusedFilesOut()
    {
        string build = File.ReadAllText(Path.Combine(RepositoryPaths.Root, "nukebuild", "Build.cs"));

        Assert.Multiple(() =>
        {
            Assert.That(build, Does.Contain("TrimUnusedFiles(mainOutput);"));
            Assert.That(build, Does.Contain("TrimUnusedFiles(output / \"Beutl.app\" / \"Contents\" / \"MacOS\");"));
        });
    }

    private void EmitAssembly(string name, params string[] references)
    {
        // The compiler writes a reference only for an assembly whose types are used.
        string members = string.Concat(references.Select((reference, index) => $"public {Type(reference)} M{index};"));
        CSharpCompilation compilation = CSharpCompilation.Create(
            name,
            [CSharpSyntaxTree.ParseText($"public class {Type(name)} {{ {members} }}")],
            [
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                .. references.Select(reference =>
                    MetadataReference.CreateFromFile(Path.Combine(_directory, reference + ".dll"))
                ),
            ],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        Assert.That(compilation.Emit(Path.Combine(_directory, name + ".dll")).Success, Is.True);

        static string Type(string assembly) => assembly.Replace('.', '_');
    }

    private void WriteManifest(string program, JsonObject libraries)
    {
        var root = new JsonObject { ["targets"] = new JsonObject { [".NETCoreApp,Version=v11.0"] = libraries } };
        File.WriteAllText(Path.Combine(_directory, program + ".deps.json"), root.ToJsonString());
    }

    private string[] ReadManifest(string program) =>
        [
            .. JsonNode.Parse(File.ReadAllText(Path.Combine(_directory, program + ".deps.json")))!["targets"]!
                .AsObject()
                .SelectMany(target => target.Value!.AsObject())
                .SelectMany(library => library.Value!["runtime"]!.AsObject())
                .Select(assembly => assembly.Key),
        ];

    private static JsonObject CreateRuntimePack(params string[] assemblies) =>
        new()
        {
            ["runtime"] = new JsonObject(
                assemblies.Select(assembly => KeyValuePair.Create<string, JsonNode?>(assembly, new JsonObject()))
            ),
        };

    private void WriteFile(string file)
    {
        string path = Path.Combine(_directory, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
    }

    private string[] GetFiles(string pattern) =>
        [
            .. Directory
                .GetFiles(_directory, pattern, SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(_directory, path).Replace('\\', '/')),
        ];
}
