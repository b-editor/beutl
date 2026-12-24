using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beutl.Agents.Tests;

public sealed class AgentNodeInstallerTests
{
    private const string PackageId = "Microsoft.JavaScript.LibNode.osx-arm64";
    private const string PackageUrl =
        "https://api.nuget.org/v3-flatcontainer/microsoft.javascript.libnode.osx-arm64/1.2.3/microsoft.javascript.libnode.osx-arm64.1.2.3.nupkg";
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
        _timeout.Dispose();
        _directory.Delete(recursive: true);
    }

    [Test]
    public async Task A_worker_with_its_own_library_needs_no_download()
    {
        File.Delete(Path.Combine(_worker, AgentNodeInstaller.PackageFileName));
        await using var node = Create(new Server(_ => throw new AssertionException("Nothing is to be downloaded.")));

        Assert.That(node.HasLibrary(_worker), Is.True);
        Assert.That(await node.EnsureAsync(_worker, _timeout.Token), Is.Null);
        Assert.That(Directory.Exists(Path.Combine(_home, "node")), Is.False);
    }

    [Test]
    public async Task The_library_is_downloaded_once_and_kept_with_its_licenses()
    {
        var server = new Server(_ => Respond(_package));
        List<AgentNodeStatus> seen = [];
        int folders = 0;
        string? library;
        await using (var node = Create(server))
        {
            node.StatusChanged += () =>
            {
                seen.Add(node.Status);
                if (node.Status.State == AgentNodeState.Idle)
                    folders = Directory.GetDirectories(Path.Combine(_home, "node")).Length;
            };
            Assert.That(node.HasLibrary(_worker), Is.False);
            library = await node.EnsureAsync(_worker, _timeout.Token);
            Assert.That(node.HasLibrary(_worker), Is.True);
            Assert.That(await node.EnsureAsync(_worker, _timeout.Token), Is.EqualTo(library));
        }
        await using var later = Create(server);
        string? found = await later.EnsureAsync(_worker, _timeout.Token);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.EqualTo(library));
            Assert.That(File.ReadAllText(library!), Is.EqualTo("the library"));
            Assert.That(Directory.GetFiles(Path.GetDirectoryName(library)!).Select(Path.GetFileName),
                Is.EquivalentTo(new[] { "libnode.dylib", "LICENSE", "NOTICE.txt" }));
            Assert.That(server.Requests, Is.EqualTo(new[] { PackageUrl }));
            Assert.That(seen.Select(status => status.State).Distinct(),
                Is.EqualTo(new[] { AgentNodeState.Downloading, AgentNodeState.Unpacking, AgentNodeState.Idle }));
            Assert.That(seen.Last(status => status.State == AgentNodeState.Downloading).BytesTotal, Is.EqualTo(_package.Length));
            Assert.That(folders, Is.EqualTo(1), "The rest of the download is deleted before the end is reported.");
        });
    }

    [Test]
    public async Task A_new_version_takes_the_place_of_the_last()
    {
        await using var node = Create(new Server(_ => Respond(_package)));
        string first = (await node.EnsureAsync(_worker, _timeout.Token))!;
        NamePackage("1.2.4", _package);

        string second = (await node.EnsureAsync(_worker, _timeout.Token))!;

        Assert.That(File.Exists(second), Is.True);
        Assert.That(File.Exists(first), Is.False);
    }

    [Test]
    public async Task A_damaged_download_is_thrown_away_and_the_next_request_starts_over()
    {
        byte[] damaged = [.. _package];
        damaged[^1] ^= 1;
        byte[][] answers = [damaged, _package];
        int request = 0;
        await using var node = Create(new Server(_ => Respond(answers[request++])));

        var failure = await Assert.ThrowsAsync<AgentNodeException>(() => node.EnsureAsync(_worker, _timeout.Token));
        Assert.That(node.Status, Is.EqualTo(new AgentNodeStatus(AgentNodeState.Failed, Failure: failure!.Message)));
        Assert.That(Directory.GetDirectories(Path.Combine(_home, "node")), Is.Empty);

        Assert.That(await node.EnsureAsync(_worker, _timeout.Token), Is.Not.Null);
        Assert.That(node.Status.State, Is.EqualTo(AgentNodeState.Idle));
    }

    [TestCase(HttpRequestError.NameResolutionError, true)]
    [TestCase(HttpRequestError.ConnectionError, true)]
    [TestCase(HttpRequestError.Unknown, false)]
    public async Task A_failure_tells_whether_there_was_a_connection(HttpRequestError error, bool isOffline)
    {
        await using var node = Create(new Server(_ => throw new HttpRequestException(error, "No luck.")));

        await Assert.ThrowsAsync<AgentNodeException>(() => node.EnsureAsync(_worker, _timeout.Token));

        Assert.That(node.Status.Failure, Is.EqualTo("No luck."));
        Assert.That(node.Status.IsOffline, Is.EqualTo(isOffline));
    }

    [Test]
    public async Task A_failure_is_forgotten_once_another_app_has_downloaded_the_library()
    {
        await using var node = Create(new Server(_ => throw new HttpRequestException("No luck.")));
        await Assert.ThrowsAsync<AgentNodeException>(() => node.EnsureAsync(_worker, _timeout.Token));
        await using var other = Create(new Server(_ => Respond(_package)));
        string? library = await other.EnsureAsync(_worker, _timeout.Token);
        List<AgentNodeState> seen = [];
        node.StatusChanged += () => seen.Add(node.Status.State);

        Assert.That(await node.EnsureAsync(_worker, _timeout.Token), Is.EqualTo(library));
        Assert.That(await node.EnsureAsync(_worker, _timeout.Token), Is.EqualTo(library));

        Assert.That(seen, Is.EqualTo(new[] { AgentNodeState.Idle }));
    }

    [Test]
    public async Task Who_stops_waiting_leaves_the_download_to_the_next()
    {
        var release = new TaskCompletionSource();
        var server = new Server(_ => Respond(new GatedStream(_package, release.Task)));
        await using var node = Create(server);
        using var impatient = new CancellationTokenSource();
        var started = WhenReceiving(node);
        var first = node.EnsureAsync(_worker, impatient.Token);
        await started;

        await impatient.CancelAsync();
        await Assert.CatchAsync<OperationCanceledException>(() => first);
        var second = node.EnsureAsync(_worker, _timeout.Token);
        release.SetResult();

        Assert.That(await second, Is.Not.Null);
        Assert.That(server.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task A_server_that_stops_sending_ends_the_download()
    {
        await using var node = Create(
            new Server(_ => Respond(new GatedStream(_package, new TaskCompletionSource().Task))), TimeSpan.FromMilliseconds(200));

        var failure = await Assert.ThrowsAsync<AgentNodeException>(() => node.EnsureAsync(_worker, _timeout.Token));

        Assert.That(failure!.InnerException, Is.InstanceOf<TimeoutException>());
    }

    [Test]
    public async Task Disposal_stops_the_download_and_leaves_nothing()
    {
        var node = Create(new Server(_ => Respond(new GatedStream(_package, new TaskCompletionSource().Task))));
        var started = WhenReceiving(node);
        var running = node.EnsureAsync(_worker, _timeout.Token);
        await started;

        await node.DisposeAsync();

        await Assert.CatchAsync<OperationCanceledException>(() => running);
        Assert.That(Directory.GetDirectories(Path.Combine(_home, "node")), Is.Empty);
    }

    private AgentNodeInstaller Create(Server server, TimeSpan? stallTimeout = null)
        => new(_home, NullLogger.Instance, () => server) { StallTimeout = stallTimeout ?? TimeSpan.FromSeconds(30) };

    private Task WhenReceiving(AgentNodeInstaller node)
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        node.StatusChanged += () =>
        {
            if (node.Status.BytesDone > 0)
                received.TrySetResult();
        };
        return received.Task.WaitAsync(_timeout.Token);
    }

    // As the publish of the worker does.
    private void NamePackage(string version, byte[] package)
        => File.WriteAllText(Path.Combine(_worker, AgentNodeInstaller.PackageFileName), JsonSerializer.Serialize(
            new { id = PackageId, version, sha512 = Convert.ToBase64String(SHA512.HashData(package)) }));

    private static byte[] CreatePackage()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach ((string name, string text) in new[]
            {
                ("runtimes/osx-arm64/native/libnode.dylib", "the library"), ("LICENSE", "the license"), ("NOTICE.txt", "the notices"),
                ("build/native/include/node-api/node_api.h", "a header"), ("README.md", "a readme")
            })
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        }
        return stream.ToArray();
    }

    private static HttpResponseMessage Respond(byte[] content) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
    private static HttpResponseMessage Respond(Stream content) => new(HttpStatusCode.OK) { Content = new StreamContent(content) };

    private sealed class Server(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(respond(request));
        }
    }

    // Sends the first byte, and the rest once the gate is open.
    private sealed class GatedStream(byte[] content, Task gate) : MemoryStream(content)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0)
                return Read(buffer.Span[..1]);
            await gate.WaitAsync(cancellationToken);
            return Read(buffer.Span);
        }
    }
}
