using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beutl.UnitTests.Core.RuntimeComponents;

// What an installation is made of: downloads that are checked, archives, and the move to the final place.
[TestFixture]
public sealed class RuntimeComponentInstallContextTests
{
    private const string Url = "https://example.com/file.zip";
    private static readonly byte[] s_content = [.. Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7))];

    private readonly List<RuntimeComponentProgress> _reports = [];
    private string _home = null!;
    private CancellationTokenSource _timeout = null!;

    [SetUp]
    public void SetUp()
    {
        _reports.Clear();
        _home = Directory.CreateTempSubdirectory("beutl-context-").FullName;
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    }

    [TearDown]
    public void TearDown()
    {
        _timeout.Dispose();
        Directory.Delete(_home, recursive: true);
    }

    [Test]
    public async Task A_download_reports_how_far_it_is_and_is_checked()
    {
        using RuntimeComponentInstallContext context = Context(_ => FakeServer.Ok(s_content));

        await context.DownloadAsync(Download(), Target, _timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllBytes(Target), Is.EqualTo(s_content));
            Assert.That(
                _reports[0],
                Is.EqualTo(new RuntimeComponentProgress(RuntimeComponentInstallStage.Downloading, 0, s_content.Length))
            );
            Assert.That(_reports[^2].Fraction, Is.EqualTo(1));
            Assert.That(_reports[^1].Stage, Is.EqualTo(RuntimeComponentInstallStage.Verifying));
            Assert.That(context.DownloadedBytes, Is.EqualTo(s_content.Length));
        }
    }

    [Test]
    public async Task Several_downloads_go_over_one_progress()
    {
        using RuntimeComponentInstallContext context = Context(_ => FakeServer.Ok(s_content));
        context.TotalDownloadSize = s_content.Length * 2;

        await context.DownloadAsync(Download(), Target, _timeout.Token);
        double? half = _reports[^1].Fraction;
        await context.DownloadAsync(Download(), Target, _timeout.Token);

        Assert.That(half, Is.EqualTo(0.5));
        Assert.That(_reports[^1].Fraction, Is.EqualTo(1));
        Assert.That(_reports.Select(report => report.Stage), Is.All.EqualTo(RuntimeComponentInstallStage.Downloading));
        Assert.That(_reports.Select(report => report.BytesDone), Is.Ordered);
    }

    [Test]
    public async Task A_file_with_another_checksum_is_refused()
    {
        byte[] damaged = [.. s_content];
        damaged[1000] ^= 1;
        using RuntimeComponentInstallContext context = Context(_ => FakeServer.Ok(damaged));

        RuntimeComponentException failure = await FailAsync(context, Download());

        Assert.That((failure.Kind, failure.Host), Is.EqualTo((RuntimeComponentFailureKind.Damaged, "example.com")));
        Assert.That(context.DownloadedBytes, Is.Zero);
    }

    [Test]
    public async Task A_file_of_another_size_is_refused_before_it_is_read()
    {
        using RuntimeComponentInstallContext context = Context(_ => FakeServer.Ok(s_content));

        RuntimeComponentException failure = await FailAsync(context, new RuntimeComponentDownload(Url) { Size = 5 });

        Assert.That(failure.Kind, Is.EqualTo(RuntimeComponentFailureKind.Damaged));
        Assert.That(_reports, Is.Empty);
    }

    [Test]
    public async Task A_file_that_ends_early_is_refused_when_the_server_told_no_size()
    {
        using RuntimeComponentInstallContext context = Context(_ =>
        {
            HttpResponseMessage response = FakeServer.Ok(s_content);
            response.Content.Headers.ContentLength = null;
            return response;
        });

        RuntimeComponentException failure = await FailAsync(
            context,
            new RuntimeComponentDownload(Url) { Size = s_content.Length + 1 }
        );

        Assert.That(failure.Kind, Is.EqualTo(RuntimeComponentFailureKind.Damaged));
    }

    [Test]
    public async Task An_error_of_the_server_is_told_with_its_status()
    {
        using RuntimeComponentInstallContext context = Context(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        RuntimeComponentException failure = await FailAsync(context, Download());

        Assert.That(
            (failure.Kind, failure.Host, failure.StatusCode),
            Is.EqualTo((RuntimeComponentFailureKind.ServerError, "example.com", HttpStatusCode.NotFound))
        );
    }

    [TestCase(HttpRequestError.NameResolutionError, RuntimeComponentFailureKind.Offline)]
    [TestCase(HttpRequestError.ConnectionError, RuntimeComponentFailureKind.Offline)]
    [TestCase(HttpRequestError.SecureConnectionError, RuntimeComponentFailureKind.Offline)]
    [TestCase(HttpRequestError.Unknown, RuntimeComponentFailureKind.Other)]
    public async Task A_failure_tells_whether_there_was_a_connection(
        HttpRequestError error,
        RuntimeComponentFailureKind kind
    )
    {
        using RuntimeComponentInstallContext context = Context(_ => throw new HttpRequestException(error, "No luck."));

        Assert.That((await FailAsync(context, Download())).Kind, Is.EqualTo(kind));
    }

    [Test]
    public async Task A_server_that_stops_sending_ends_the_download()
    {
        using RuntimeComponentInstallContext context = Context(
            _ => FakeServer.Ok(new HeldStream(s_content, new TaskCompletionSource().Task)),
            TimeSpan.FromMilliseconds(200)
        );

        Assert.That((await FailAsync(context, Download())).Kind, Is.EqualTo(RuntimeComponentFailureKind.Stalled));
    }

    [Test]
    public async Task A_connection_that_breaks_in_the_middle_ends_the_download()
    {
        Exception[] breaks =
        [
            new HttpIOException(HttpRequestError.ResponseEnded, "The response ended."),
            new IOException("Reset.", new SocketException((int)SocketError.ConnectionReset)),
        ];
        foreach (Exception exception in breaks)
        {
            using RuntimeComponentInstallContext context = Context(_ =>
                FakeServer.Ok(new HeldStream(s_content, Task.FromException(exception)))
            );

            Assert.That(
                (await FailAsync(context, Download())).Kind,
                Is.EqualTo(RuntimeComponentFailureKind.Stalled),
                exception.GetType().Name
            );
        }
    }

    [Test]
    public async Task The_next_place_is_asked_for_what_the_first_does_not_give()
    {
        const string other = "https://other.example.com/asset";
        string? accept = null;
        var server = new FakeServer(request =>
        {
            accept = request.Headers.Accept.ToString();
            return request.RequestUri!.AbsoluteUri == Url
                ? FakeServer.Ok(
                    new HeldStream(s_content, Task.FromException(new HttpIOException(HttpRequestError.ResponseEnded)))
                )
                : FakeServer.Ok(s_content);
        });
        using RuntimeComponentInstallContext context = Context(server);

        await context.DownloadAsync(
            Download() with
            {
                Fallback = Download() with { Url = other, Accept = "application/octet-stream" },
            },
            Target,
            _timeout.Token
        );

        Assert.That(File.ReadAllBytes(Target), Is.EqualTo(s_content), "The part that the first one sent is replaced.");
        Assert.That(server.Requests, Is.EqualTo(new[] { Url, other }));
        Assert.That(accept, Is.EqualTo("application/octet-stream"));
    }

    [Test]
    public async Task What_the_user_stops_is_not_asked_for_elsewhere()
    {
        using var stop = new CancellationTokenSource();
        var server = new FakeServer(_ => FakeServer.Ok(new HeldStream(s_content, new TaskCompletionSource().Task)));
        using RuntimeComponentInstallContext context = Context(server);

        Task downloading = context.DownloadAsync(Download() with { Fallback = Download() }, Target, stop.Token);
        await stop.CancelAsync();

        await Assert.CatchAsync<OperationCanceledException>(() => downloading);
        Assert.That(server.Requests, Has.Length.EqualTo(1));
    }

    [TestCase(".zip")]
    [TestCase(".nupkg")]
    [TestCase(".tar.gz")]
    [TestCase(".tgz")]
    public async Task An_archive_is_unpacked(string extension)
    {
        string archive = Path.Combine(_home, "archive" + extension);
        WriteArchive(archive, ("bin/tool.txt", "a tool"), ("README", "a text"));
        using RuntimeComponentInstallContext context = Context();
        string directory = Path.Combine(_home, "unpacked");

        await context.ExtractAsync(archive, directory, _timeout.Token);

        Assert.That(File.ReadAllText(Path.Combine(directory, "bin", "tool.txt")), Is.EqualTo("a tool"));
        Assert.That(File.ReadAllText(Path.Combine(directory, "README")), Is.EqualTo("a text"));
        Assert.That(_reports.Single().Stage, Is.EqualTo(RuntimeComponentInstallStage.Extracting));
    }

    [TestCase(".zip")]
    [TestCase(".tar.gz")]
    public async Task An_archive_cannot_write_outside_of_its_folder(string extension)
    {
        string archive = Path.Combine(_home, "archive" + extension);
        WriteArchive(archive, ("../outside.txt", "x"));
        using RuntimeComponentInstallContext context = Context();

        await Assert.CatchAsync<Exception>(() =>
            context.ExtractAsync(archive, Path.Combine(_home, "unpacked"), _timeout.Token)
        );

        Assert.That(File.Exists(Path.Combine(_home, "outside.txt")), Is.False);
    }

    [Test]
    public async Task A_file_that_is_no_archive_is_told_as_a_damaged_one()
    {
        string archive = Path.Combine(_home, "archive.zip");
        File.WriteAllText(archive, "An error page.");
        using RuntimeComponentInstallContext context = Context();

        var failure = await Assert.ThrowsAsync<RuntimeComponentException>(() =>
            context.ExtractAsync(archive, Path.Combine(_home, "unpacked"), _timeout.Token)
        );

        Assert.That(failure!.Kind, Is.EqualTo(RuntimeComponentFailureKind.Damaged));
    }

    [Test]
    public async Task The_finished_folder_takes_the_place_of_the_one_before()
    {
        string parent = Path.Combine(_home, "software");
        string destination = CreateFolder(Path.Combine(parent, "tool"), "old");
        using (RuntimeComponentInstallContext context = Context())
        {
            string source = CreateFolder(Path.Combine(context.CreateWorkDirectory(parent), "tool"), "new");

            await context.MoveIntoPlaceAsync(source, destination, _timeout.Token);
        }

        Assert.That(ReadFolder(destination), Is.EqualTo("new"));
        Assert.That(
            Directory.GetDirectories(parent),
            Is.EqualTo(new[] { destination }),
            "Neither the old one nor the folder to work in stays."
        );
    }

    [Test]
    public async Task What_does_not_work_in_its_place_is_taken_back([Values] bool wasInstalled)
    {
        string parent = Path.Combine(_home, "software");
        string destination = Path.Combine(parent, "tool");
        if (wasInstalled)
            CreateFolder(destination, "old");
        string? tried = null;
        using (RuntimeComponentInstallContext context = Context())
        {
            string source = CreateFolder(Path.Combine(context.CreateWorkDirectory(parent), "tool"), "new");

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                context.MoveIntoPlaceAsync(
                    source,
                    destination,
                    () =>
                    {
                        tried = ReadFolder(destination);
                        throw new InvalidOperationException("It does not start.");
                    },
                    _timeout.Token
                )
            );
        }

        Assert.That(tried, Is.EqualTo("new"));
        Assert.That(Directory.GetDirectories(parent), Is.EqualTo(wasInstalled ? new[] { destination } : []));
        if (wasInstalled)
            Assert.That(ReadFolder(destination), Is.EqualTo("old"));
    }

    // Another installation in the same folder deletes what crashed ones left, which it knows by their date.
    [Test]
    public async Task The_one_before_is_kept_for_as_long_as_the_new_one_is_tried()
    {
        string parent = Path.Combine(_home, "software");
        string destination = CreateFolder(Path.Combine(parent, "tool"), "old");
        Directory.SetLastWriteTimeUtc(destination, DateTime.UtcNow.AddDays(-100));
        using RuntimeComponentInstallContext context = Context();
        string source = CreateFolder(Path.Combine(context.CreateWorkDirectory(parent), "tool"), "new");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.MoveIntoPlaceAsync(
                source,
                destination,
                () =>
                {
                    RuntimeComponentFiles.DeleteLeftovers(parent, NullLogger.Instance);
                    throw new InvalidOperationException("It does not start.");
                },
                _timeout.Token
            )
        );

        Assert.That(ReadFolder(destination), Is.EqualTo("old"));
    }

    [Test]
    [Platform("Win", Reason = "The others delete a library that is loaded.")]
    public async Task The_one_before_is_put_back_although_a_library_of_the_new_one_is_still_loaded()
    {
        string parent = Path.Combine(_home, "software");
        string destination = CreateFolder(Path.Combine(parent, "tool"), "old");
        using RuntimeComponentInstallContext context = Context();
        string source = CreateFolder(Path.Combine(context.CreateWorkDirectory(parent), "tool"), "new");
        File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), Path.Combine(source, "library.dll"));
        IntPtr library = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            context.MoveIntoPlaceAsync(
                source,
                destination,
                () =>
                {
                    library = NativeLibrary.Load(Path.Combine(destination, "library.dll"));
                    throw new InvalidOperationException("It does not work.");
                },
                _timeout.Token
            )
        );
        string before = ReadFolder(destination);
        NativeLibrary.Free(library);
        RuntimeComponentFiles.DeleteLeftovers(parent, NullLogger.Instance);

        Assert.That(before, Is.EqualTo("old"));
        Assert.That(
            Directory.GetDirectories(parent, ".removed-*"),
            Is.Empty,
            "The rest goes once it is not loaded any more."
        );
    }

    [Test]
    public async Task Callers_that_finish_together_end_with_one_folder()
    {
        string parent = Path.Combine(_home, "software");
        string destination = Path.Combine(parent, "tool");

        await Task.WhenAll(
            Enumerable
                .Range(0, 8)
                .Select(i =>
                    Task.Run(async () =>
                    {
                        using RuntimeComponentInstallContext context = Context();
                        string source = CreateFolder(
                            Path.Combine(context.CreateWorkDirectory(parent), "tool"),
                            i.ToString()
                        );
                        await context.MoveIntoPlaceAsync(
                            source,
                            destination,
                            () => Directory.Exists(destination),
                            null,
                            _timeout.Token
                        );
                    })
                )
        );

        Assert.That(ReadFolder(destination), Is.Not.Empty);
        Assert.That(Directory.GetDirectories(parent), Is.EqualTo(new[] { destination }));
    }

    private string Target => Path.Combine(_home, "file.zip");

    private static RuntimeComponentDownload Download() =>
        new(Url)
        {
            Size = s_content.Length,
            Checksum = RuntimeComponentChecksum.FromHex(
                HashAlgorithmName.SHA256,
                Convert.ToHexString(SHA256.HashData(s_content))
            ),
        };

    private RuntimeComponentInstallContext Context(
        Func<HttpRequestMessage, HttpResponseMessage>? respond = null,
        TimeSpan? stallTimeout = null
    ) =>
        Context(
            new FakeServer(respond ?? (_ => throw new AssertionException("Nothing is to be downloaded."))),
            stallTimeout
        );

    private RuntimeComponentInstallContext Context(FakeServer server, TimeSpan? stallTimeout = null) =>
        new(
            server,
            report =>
            {
                lock (_reports)
                    _reports.Add(report);
            },
            isReinstall: false,
            NullLogger.Instance
        )
        {
            StallTimeout = stallTimeout ?? TimeSpan.FromSeconds(20),
        };

    private async Task<RuntimeComponentException> FailAsync(
        RuntimeComponentInstallContext context,
        RuntimeComponentDownload download
    ) =>
        (
            await Assert.ThrowsAsync<RuntimeComponentException>(() =>
                context.DownloadAsync(download, Target, _timeout.Token)
            )
        )!;

    private static string CreateFolder(string path, string content)
    {
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "content.txt"), content);
        return path;
    }

    private static string ReadFolder(string path) => File.ReadAllText(Path.Combine(path, "content.txt"));

    private static void WriteArchive(string path, params (string Name, string Content)[] entries)
    {
        using FileStream file = File.Create(path);
        if (path.EndsWith(".zip", StringComparison.Ordinal) || path.EndsWith(".nupkg", StringComparison.Ordinal))
        {
            using var zip = new ZipArchive(file, ZipArchiveMode.Create);
            foreach ((string name, string content) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(content);
            }
        }
        else
        {
            using var gzip = new GZipStream(file, CompressionMode.Compress);
            using var tar = new TarWriter(gzip);
            foreach ((string name, string content) in entries)
                tar.WriteEntry(
                    new PaxTarEntry(TarEntryType.RegularFile, name)
                    {
                        DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)),
                    }
                );
        }
    }
}
