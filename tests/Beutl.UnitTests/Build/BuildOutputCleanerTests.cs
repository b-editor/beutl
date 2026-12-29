using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Build;

[TestFixture]
public class BuildOutputCleanerTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("beutl-clean-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [Test]
    public void Clean_PreservesInstalledBridgeTools()
    {
        const string Bridge = "src/Beutl.Agents.NodeBridge";
        Write($"{Bridge}/bin/Debug/net11.0/x.dll");
        Write($"{Bridge}/obj/project.assets.json");
        string[] keep =
        [
            Write($"{Bridge}/dist/bridge.mjs"),
            Write($"{Bridge}/node_modules/.bin/tsc"),
            Write($"{Bridge}/node_modules/.pnpm/typescript@7.1.2/node_modules/typescript/bin/tsc"),
            Write($"{Bridge}/node_modules/some-pkg/obj/cache.bin"),
        ];

        BuildOutputCleaner.Clean(Path.Combine(_root, "src"));

        Assert.Multiple(() =>
        {
            foreach (string path in keep)
                Assert.That(File.Exists(path), Is.True, path);
            foreach (string name in new[] { "bin", "obj" })
                Assert.That(Directory.Exists(Path.Combine(_root, Bridge, name)), Is.False, name);
        });
    }

    [TestCase("bin")]
    [TestCase("obj")]
    [TestCase("node_modules")]
    public void Clean_RemovesOnlyOutputTreesBelowTheRoot(string rootName)
    {
        string root = Path.Combine(_root, rootName);
        Directory.CreateDirectory(root);
        BuildOutputCleaner.Clean(root);
        Assert.That(Directory.Exists(root), Is.True);

        var outputs = new List<string>();
        foreach ((int index, string name) in new[] { "bin", "BIN", "obj", "OBJ" }.Index())
        {
            string project = $"{rootName}/project-{index}";
            for (int depth = 1; depth <= 4; depth++)
            {
                string output = $"{project}/{name}";
                outputs.Add(Path.GetFullPath(output, _root));
                Write($"{output}/bin/data");
                Write($"{output}/obj/data");
                Write($"{output}/node_modules/bin/data");
                string modules = depth % 2 == 0 ? "node_modules" : "NODE_MODULES";
                Write($"{project}/{modules}/pkg/{name}/data");
                project += "/node_modules_extra";
            }
        }
        outputs.Add(Path.GetFullPath($"{rootName}/bin", _root));
        Write($"{rootName}/bin/data");
        foreach (string name in new[] { "binary", "object", "my_bin", "obj2", "node_modules_extra" })
            Write($"{rootName}/{name}/data");
        Write($"{rootName}/files/bin");
        Write($"{rootName}/files/obj");

        string[] expected = Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Where(path => !outputs.Any(output => path == output || path.StartsWith(output + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            .ToArray();
        for (int pass = 1; pass <= 2; pass++)
        {
            BuildOutputCleaner.Clean(root);
            Assert.That(Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories),
                Is.EquivalentTo(expected), $"root={rootName}, pass={pass}");
        }
    }

    [Test]
    public void Clean_IgnoresMissingRoot()
    {
        string missing = Path.Combine(_root, "missing");
        BuildOutputCleaner.Clean(missing);
        Assert.That(Directory.Exists(missing), Is.False);
    }

    [TestCase("bin")]
    [TestCase("obj")]
    public void Clean_RemovesReadOnlyOutputs(string name)
    {
        var file = new FileInfo(Write($"{name}/nested/data")) { IsReadOnly = true };
        try
        {
            BuildOutputCleaner.Clean(_root);
            Assert.That(Directory.Exists(Path.Combine(_root, name)), Is.False);
        }
        finally
        {
            if (File.Exists(file.FullName))
                file.IsReadOnly = false;
        }
    }

    [Test]
    public void Clean_DoesNotFollowDirectoryLinks()
    {
        string file = Write("outside/bin/data");
        string root = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        string target = Path.Combine(_root, "outside");
        string link = Path.Combine(root, "link");
        try
        {
            Directory.CreateSymbolicLink(link, target);
        }
        catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) == 1314)
        {
            Assert.Ignore("Creating symbolic links requires Windows developer mode or the symlink privilege.");
        }

        Directory.CreateSymbolicLink(Path.Combine(root, "obj"), target);
        Directory.CreateDirectory(Path.Combine(root, "bin"));
        Directory.CreateSymbolicLink(Path.Combine(root, "bin", "link"), target);
        BuildOutputCleaner.Clean(link);
        BuildOutputCleaner.Clean(root);
        Assert.That(File.Exists(file), Is.True);
        Assert.That(Directory.Exists(link), Is.True);
        Assert.That(Directory.Exists(Path.Combine(root, "obj")), Is.True);
        Assert.That(Directory.Exists(Path.Combine(root, "bin")), Is.False);
    }

    [Test]
    public void CleanTargetUsesTheCleanerForSourceAndTests()
    {
        string build = File.ReadAllText(Path.Combine(RepositoryPaths.Root, "nukebuild", "Build.cs"));
        int start = build.IndexOf("Target Clean", StringComparison.Ordinal);
        string clean = build[start..build.IndexOf("Target ", start + 1, StringComparison.Ordinal)];
        Assert.That(clean, Does.Contain("BuildOutputCleaner.Clean(SourceDirectory);"));
        Assert.That(clean, Does.Contain("BuildOutputCleaner.Clean(TestsDirectory);"));
        Assert.That(clean, Does.Not.Contain("GlobDirectories"));
    }

    private string Write(string relative)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, relative);
        return path;
    }
}
