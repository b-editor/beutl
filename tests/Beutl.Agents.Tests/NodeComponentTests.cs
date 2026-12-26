using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Beutl.RuntimeComponents;
using Beutl.UnitTests.Core.RuntimeComponents;

namespace Beutl.Agents.Tests;

public sealed class NodeComponentTests
{
    private const string PackageId = "Microsoft.JavaScript.LibNode.osx-arm64";
    private const string PackageUrl =
        "https://api.nuget.org/v3-flatcontainer/microsoft.javascript.libnode.osx-arm64/1.2.3/microsoft.javascript.libnode.osx-arm64.1.2.3.nupkg";
    private readonly List<RuntimeComponentManager> _managers = [];
    private DirectoryInfo _directory = null!;
    private CancellationTokenSource _timeout = null!;
    private string _home = null!;
    private string _worker = null!;
    private byte[] _package = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("beutl-agent-node-");
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _home = _directory.CreateSubdirectory("home").FullName;
        _worker = _directory.CreateSubdirectory("worker").FullName;
        _package = CreatePackage();
        NamePackage("1.2.3", _package);
    }

    [TearDown]
    public void TearDown()
    {
        foreach (RuntimeComponentManager manager in _managers)
            manager.Dispose();
        _managers.Clear();
        _timeout.Dispose();
        _directory.Delete(recursive: true);
    }

    [Test]
    public async Task A_worker_with_its_own_library_needs_no_download()
    {
        File.Delete(Path.Combine(_worker, NodeComponent.PackageFileName));
        var component = new NodeComponent(_home, _worker);

        Assert.That(component.IsInstalled, Is.True);
        Assert.That(component.UseLibrary(), Is.Null);
        Assert.That(
            (await component.FindInstalledAsync(_timeout.Token))?.Origin,
            Is.EqualTo(RuntimeComponentOrigin.Bundled)
        );
    }

    [Test]
    public async Task The_library_is_downloaded_once_and_kept_with_its_licenses()
    {
        var server = new FakeServer(_ => FakeServer.Ok(_package));
        var component = new NodeComponent(_home, _worker);
        Assert.That(component.IsInstalled, Is.False);
        Assert.Throws<AgentNodeException>(() => component.UseLibrary());

        await Installer(component, server).EnsureInstalledAsync(_timeout.Token);
        await Installer(new NodeComponent(_home, _worker), server).EnsureInstalledAsync(_timeout.Token);

        string library = component.UseLibrary()!;
        string directory = Path.GetDirectoryName(library)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(server.Requests, Is.EqualTo(new[] { PackageUrl }));
            Assert.That(File.ReadAllText(library), Is.EqualTo("the library"));
            Assert.That(
                Directory.GetFiles(directory).Select(Path.GetFileName),
                Is.EquivalentTo(new[] { "libnode.dylib", "LICENSE", "NOTICE.txt", NodeComponent.MarkerName })
            );
            Assert.That(Directory.GetDirectories(Path.Combine(_home, "node")), Is.EqualTo(new[] { directory }));
            Assert.That(
                await component.FindInstalledAsync(_timeout.Token),
                Is.EqualTo(new RuntimeComponentInfo("26.15.0", directory)),
                "The version is that of Node.js and not that of the package."
            );
        }
    }

    [Test]
    public async Task The_library_of_another_version_stays_for_as_long_as_it_is_used()
    {
        var server = new FakeServer(_ => FakeServer.Ok(_package));
        var component = new NodeComponent(_home, _worker);
        RuntimeComponentInstaller installer = Installer(component, server);
        await installer.EnsureInstalledAsync(_timeout.Token);
        string first = component.UseLibrary()!;
        NamePackage("1.2.4", _package);
        await installer.EnsureInstalledAsync(_timeout.Token);

        await component.CleanUpAsync(_timeout.Token);
        bool isKept = File.Exists(first);
        File.SetLastWriteTimeUtc(
            Path.Combine(Path.GetDirectoryName(first)!, NodeComponent.MarkerName),
            DateTime.UtcNow.AddDays(-15)
        );
        await component.CleanUpAsync(_timeout.Token);

        Assert.That((isKept, File.Exists(first), File.Exists(component.UseLibrary())), Is.EqualTo((true, false, true)));
    }

    [Test]
    public async Task A_damaged_download_is_thrown_away()
    {
        byte[] damaged = [.. _package];
        damaged[^1] ^= 1;

        RuntimeComponentResult result = await Installer(
                new NodeComponent(_home, _worker),
                new FakeServer(_ => FakeServer.Ok(damaged))
            )
            .EnsureInstalledAsync(_timeout.Token);

        Assert.That(result.Failure?.Kind, Is.EqualTo(RuntimeComponentFailureKind.Damaged));
        Assert.That(Directory.GetDirectories(Path.Combine(_home, "node")), Is.Empty);
    }

    [Test]
    public async Task The_size_of_the_download_is_known_before_it()
    {
        HttpMethod? method = null;
        var server = new FakeServer(request =>
        {
            method = request.Method;
            return FakeServer.Ok(_package);
        });
        using var client = new HttpClient(server);

        RuntimeComponentRelease? release = await new NodeComponent(_home, _worker).FindReleaseAsync(
            null,
            client,
            _timeout.Token
        );

        Assert.That(release, Is.EqualTo(new RuntimeComponentRelease(null, _package.Length)));
        Assert.That(method, Is.EqualTo(HttpMethod.Head));
    }

    [Test]
    public async Task Only_what_the_user_asks_for_tries_again_right_after_a_failure()
    {
        var server = new FakeServer(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        await using var bridge = new WorkerAgentRuntimeBridge(Installer(new NodeComponent(_home, _worker), server));
        int changes = 0;
        bridge.NodeStatusChanged += () => Interlocked.Increment(ref changes);

        await Assert.ThrowsAsync<AgentNodeException>(() => bridge.PrepareAsync(isAskedFor: false, _timeout.Token));
        RuntimeComponentStatus status = bridge.NodeStatus;
        await Assert.ThrowsAsync<AgentNodeException>(() => bridge.PrepareAsync(isAskedFor: false, _timeout.Token));
        int afterNeeded = server.Requests.Length;
        await Assert.ThrowsAsync<AgentNodeException>(() => bridge.PrepareAsync(isAskedFor: true, _timeout.Token));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bridge.HasNode, Is.False);
            Assert.That(status.Failure?.Kind, Is.EqualTo(RuntimeComponentFailureKind.ServerError));
            Assert.That((afterNeeded, server.Requests.Length), Is.EqualTo((1, 2)));
            Assert.That(changes, Is.GreaterThan(0));
        }
    }

    private RuntimeComponentInstaller Installer(NodeComponent component, FakeServer server)
    {
        var manager = new RuntimeComponentManager(_home, () => server);
        _managers.Add(manager);
        return manager.Register(component);
    }

    // As the publish of the worker does.
    private void NamePackage(string version, byte[] package) =>
        File.WriteAllText(
            Path.Combine(_worker, NodeComponent.PackageFileName),
            JsonSerializer.Serialize(
                new
                {
                    id = PackageId,
                    version,
                    sha512 = Convert.ToBase64String(SHA512.HashData(package)),
                }
            )
        );

    private static byte[] CreatePackage()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach (
                (string name, string text) in new[]
                {
                    ("runtimes/osx-arm64/native/libnode.dylib", "the library"),
                    ("LICENSE", "the license"),
                    ("NOTICE.txt", "the notices"),
                    ("build/native/include/node-api/node_api.h", "a header"),
                    ("README.md", "a readme"),
                    (
                        $"{PackageId}.nuspec",
                        """
                        <package xmlns="http://schemas.microsoft.com/packaging/2012/06/nuspec.xsd">
                          <metadata><version>1.2.3</version><title>Node.js 26.15.0 library (libnode) for osx-arm64</title></metadata>
                        </package>
                        """
                    ),
                }
            )
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        }
        return stream.ToArray();
    }
}
