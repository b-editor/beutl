using System.Net;
using System.Security.Cryptography;

namespace Beutl.Html.Tests;

public class CefInstallerTests
{
    private string _home = null!;
    private byte[] _payload = null!;
    private CefDistribution _distribution = null!;

    [SetUp]
    public void SetUp()
    {
        _home = Path.Combine(Path.GetTempPath(), "bt-cef-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_home);
        _payload = new byte[3 * 1024 * 1024 + 17];
        new Random(5772).NextBytes(_payload);
        _distribution = Distribution(_payload);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_home, recursive: true);

    internal static CefDistribution Distribution(byte[] payload, string? sha1 = null, string platform = "test")
        => new(
            platform,
            "minimal",
            "cef_binary_test.tar.xz",
            "https://cef.example/cef_binary_test.tar.xz",
            payload.Length,
            sha1 ?? Convert.ToHexStringLower(SHA1.HashData(payload)));

    private CefInstaller CreateInstaller(
        Func<HttpRequestMessage, HttpResponseMessage>? respond = null,
        Func<string, string, CancellationToken, Task>? extract = null,
        CefDistribution? distribution = null)
    {
        respond ??= _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_payload) };
        return new CefInstaller(
            _home,
            distribution ?? _distribution,
            () => new HttpClient(new StubHandler(respond)),
            extract ?? ExtractFakeDistribution);
    }

    // Writes what an archive of the current operating system holds, below the folder every such archive has.
    internal static Task ExtractFakeDistribution(string archive, string destination, CancellationToken ct)
    {
        Assert.That(File.Exists(archive), "the archive is on disk while it is unpacked");
        string top = Path.Combine(destination, "cef_binary_test");
        if (OperatingSystem.IsMacOS())
        {
            string app = Path.Combine(top, "Release", "cefclient.app");
            string root = Path.Combine(top, "Release");
            Directory.CreateDirectory(Path.GetDirectoryName(CefLayout.MacHelperExecutable(app + "/.."))!);
            // CefLayout names the paths relative to the install root; build them relative to the unpacked Release folder.
            WriteFile(CefLayout.MacHelperExecutable(root));
            WriteFile(Path.Combine(CefLayout.MacFrameworkDirectory(root), "Chromium Embedded Framework"));
            WriteFile(Path.Combine(CefLayout.MacFrameworkDirectory(root), "Resources", "icudtl.dat"));
        }
        else
        {
            // The archive keeps the resource files in a folder beside Release.
            WriteFile(CefLayout.LibraryPath(top));
            WriteFile(Path.Combine(top, "Resources", "icudtl.dat"));
            WriteFile(Path.Combine(top, "Resources", "resources.pak"));
            WriteFile(Path.Combine(top, "Resources", "locales", "en-US.pak"));
            WriteFile(Path.Combine(top, "include", "cef_version.h"));
        }

        WriteFile(Path.Combine(top, "LICENSE.txt"));
        return Task.CompletedTask;
    }

    private static void WriteFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
    }

    // What is in cef/, apart from the file that serializes the last step of an installation, which stays.
    private string[] EntriesBelowCef()
        => [.. Directory.GetFileSystemEntries(Path.Combine(_home, "cef")).Where(path => Path.GetFileName(path) != ".install.lock")];

    [Test]
    public async Task A_missing_build_is_downloaded_checked_unpacked_and_put_in_one_folder()
    {
        CefInstaller installer = CreateInstaller();
        Assert.That(installer.IsInstalled, Is.False);

        string root = await installer.InstallAsync();

        Assert.That(root, Is.EqualTo(Path.Combine(_home, "cef", CefPin.Version + "-" + _distribution.Platform)));
        Assert.That(installer.IsInstalled, Is.True);
        Assert.That(CefLayout.IsComplete(root), Is.True);
        Assert.That(File.Exists(Path.Combine(root, "LICENSE.txt")), Is.True);
        if (!OperatingSystem.IsMacOS())
        {
            // CEF looks for these beside its library.
            string release = CefLayout.ReleaseDirectory(root);
            Assert.That(File.Exists(Path.Combine(release, "icudtl.dat")), Is.True);
            Assert.That(File.Exists(Path.Combine(release, "resources.pak")), Is.True);
            Assert.That(File.Exists(Path.Combine(release, "locales", "en-US.pak")), Is.True);
            Assert.That(Directory.Exists(Path.Combine(root, "Resources")), Is.False);
        }

        // Only the finished folder remains below cef/: no archive and no half-unpacked files.
        Assert.That(EntriesBelowCef(), Is.EqualTo(new[] { root }));
    }

    [Test]
    public async Task An_installed_build_is_used_again_without_a_download()
    {
        int requests = 0;
        CefInstaller installer = CreateInstaller(request =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_payload) };
        });
        await installer.InstallAsync();
        await installer.InstallAsync();
        await CreateInstaller(_ => throw new InvalidOperationException("no request is made")).InstallAsync();

        Assert.That(requests, Is.EqualTo(1));
    }

    [Test]
    public async Task The_download_reports_how_far_it_is_and_then_the_steps_that_follow()
    {
        var reports = new List<CefInstallProgress>();
        await CreateInstaller().InstallAsync(new SynchronousProgress<CefInstallProgress>(reports.Add));

        CefInstallProgress[] downloading = [.. reports.Where(r => r.Stage == CefInstallStage.Downloading)];
        Assert.That(downloading, Is.Not.Empty);
        Assert.That(downloading[^1].BytesDone, Is.EqualTo(_payload.Length));
        Assert.That(downloading.Select(r => r.BytesDone), Is.Ordered);
        Assert.That(downloading[^1].Fraction, Is.EqualTo(1.0));
        Assert.That(reports.Select(r => r.Stage).Distinct(), Is.EqualTo(new[]
        {
            CefInstallStage.Preparing,
            CefInstallStage.Downloading,
            CefInstallStage.Verifying,
            CefInstallStage.Extracting,
            CefInstallStage.Finishing,
        }));
    }

    [Test]
    public async Task A_download_that_does_not_match_the_checksum_is_discarded()
    {
        byte[] tampered = [.. _payload];
        tampered[1000] ^= 0xFF;
        CefInstaller installer = CreateInstaller(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(tampered) });

        CefInstallException? error = await Assert.ThrowsAsync<CefInstallException>(() => installer.InstallAsync());

        Assert.That(error!.Message, Does.Contain("checksum"));
        Assert.That(installer.IsInstalled, Is.False);
        Assert.That(Directory.GetFileSystemEntries(Path.Combine(_home, "cef")), Is.Empty);
    }

    [Test]
    public async Task A_server_that_announces_another_size_is_refused_before_the_download()
    {
        int read = 0;
        CefInstaller installer = CreateInstaller(
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new CountingContent(new byte[_payload.Length + 1], () => read++),
            });

        CefInstallException? error = await Assert.ThrowsAsync<CefInstallException>(() => installer.InstallAsync());

        Assert.That(error!.Message, Does.Contain("expected"));
        Assert.That(read, Is.EqualTo(0), "the body is not read");
        Assert.That(Directory.GetFileSystemEntries(Path.Combine(_home, "cef")), Is.Empty);
    }

    [Test]
    public async Task An_http_error_is_reported_with_its_status()
    {
        CefInstaller installer = CreateInstaller(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        CefInstallException? error = await Assert.ThrowsAsync<CefInstallException>(() => installer.InstallAsync());

        Assert.That(error!.Message, Does.Contain("404"));
        Assert.That(installer.IsInstalled, Is.False);
    }

    [Test]
    public async Task An_archive_without_the_renderers_files_is_not_installed()
    {
        CefInstaller installer = CreateInstaller(extract: (archive, destination, ct) =>
        {
            Directory.CreateDirectory(Path.Combine(destination, "cef_binary_test", "Release"));
            return Task.CompletedTask;
        });

        await Assert.ThrowsAsync<CefInstallException>(() => installer.InstallAsync());

        Assert.That(installer.IsInstalled, Is.False);
        Assert.That(Directory.GetFileSystemEntries(Path.Combine(_home, "cef")), Is.Empty);
    }

    [Test]
    public async Task Cancelling_the_download_leaves_nothing_behind()
    {
        using var cancellation = new CancellationTokenSource();
        var reports = new SynchronousProgress<CefInstallProgress>(report =>
        {
            if (report.Stage == CefInstallStage.Downloading && report.BytesDone > 0)
            {
                cancellation.Cancel();
            }
        });
        // A body that is slow enough for the cancellation to arrive in the middle of it.
        CefInstaller installer = CreateInstaller(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new SlowContent(_payload),
        });

        await Assert.CatchAsync<OperationCanceledException>(() => installer.InstallAsync(reports, cancellation.Token));
        await Task.Yield();

        Assert.That(installer.IsInstalled, Is.False);
        Assert.That(Directory.GetFileSystemEntries(Path.Combine(_home, "cef")), Is.Empty);
    }

    [Test]
    public async Task A_second_install_after_a_failed_one_succeeds()
    {
        bool fail = true;
        CefInstaller installer = CreateInstaller(_ => fail
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_payload) });

        await Assert.ThrowsAsync<CefInstallException>(() => installer.InstallAsync());
        fail = false;
        await installer.InstallAsync();

        Assert.That(installer.IsInstalled, Is.True);
    }

    [Test]
    public async Task A_build_that_another_caller_finished_meanwhile_is_used_and_left_alone()
    {
        // B starts first and waits for its download while A installs the same build in full. A worker may be running from A's
        // folder by then, so B must not delete it to put its own in its place.
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new CefInstaller(
            _home,
            _distribution,
            () => new HttpClient(new GatedHandler(requested, release.Task, _payload)),
            ExtractFakeDistribution);
        Task<string> late = second.InstallAsync();
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));

        string root = await CreateInstaller().InstallAsync();
        string inUse = Path.Combine(root, "in-use.txt");
        File.WriteAllText(inUse, "a worker has this open");
        release.SetResult();
        string again = await late.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.That(again, Is.EqualTo(root));
        Assert.That(File.Exists(inUse), Is.True, "the installation that was there was replaced");
        Assert.That(second.IsInstalled, Is.True);
        Assert.That(EntriesBelowCef(), Is.EqualTo(new[] { root }), "the second caller's files are left behind");
    }

    [Test]
    public async Task Callers_that_finish_together_end_with_one_complete_build()
    {
        string[] roots = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => CreateInstaller().InstallAsync())));

        Assert.That(roots.Distinct().Count(), Is.EqualTo(1));
        Assert.That(CreateInstaller().IsInstalled, Is.True);
        Assert.That(EntriesBelowCef(), Is.EqualTo(new[] { roots[0] }));
    }

    [Test]
    public async Task Builds_for_two_platforms_in_one_home_are_kept_apart()
    {
        CefDistribution other = Distribution(_payload, platform: "other");
        CefInstaller first = CreateInstaller();
        CefInstaller second = CreateInstaller(distribution: other);

        string firstRoot = await first.InstallAsync();

        Assert.That(second.IsInstalled, Is.False, "a build for another platform was taken for this one");
        Assert.That(second.InstallDirectory, Is.Not.EqualTo(first.InstallDirectory));
        string secondRoot = await second.InstallAsync();
        Assert.That(secondRoot, Is.Not.EqualTo(firstRoot));
        Assert.That(first.IsInstalled && second.IsInstalled, Is.True);
        Assert.That(EntriesBelowCef(), Is.EquivalentTo(new[] { firstRoot, secondRoot }));
    }

    [Test]
    public async Task A_folder_that_holds_another_platforms_build_is_replaced_not_used()
    {
        // As when the home is copied from another machine: the folder is complete, and its marker says what it is.
        CefInstaller other = CreateInstaller(distribution: Distribution(_payload, platform: "other"));
        string otherRoot = await other.InstallAsync();
        CefInstaller installer = CreateInstaller();
        CopyFolder(otherRoot, installer.InstallDirectory);
        Assert.That(CefLayout.IsComplete(installer.InstallDirectory), Is.True);

        Assert.That(installer.IsInstalled, Is.False);
        int requests = 0;
        installer = CreateInstaller(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_payload) };
        });
        await installer.InstallAsync();

        Assert.That(requests, Is.EqualTo(1));
        Assert.That(installer.IsInstalled, Is.True);
        StringAssert.Contains("\"platform\":\"test\"", File.ReadAllText(Path.Combine(installer.InstallDirectory, "beutl-cef.json")));
    }

    private static void CopyFolder(string source, string destination)
    {
        foreach (string directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }

        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)));
        }
    }

    [Test]
    public async Task The_override_folder_is_used_instead_of_the_installed_build()
    {
        string root = await CreateInstaller().InstallAsync();
        string? previous = Environment.GetEnvironmentVariable(CefInstallation.OverrideVariable);
        try
        {
            Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, root);
            Assert.That(CefInstallation.FindInstalledRoot(), Is.EqualTo(root));

            Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, _home);
            Assert.That(CefInstallation.FindInstalledRoot(), Is.Null, "a folder that is not a CEF build is not used");
        }
        finally
        {
            Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, previous);
        }
    }

    internal sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    // Answers once the test lets it: a download that is under way while another caller finishes.
    internal sealed class GatedHandler(TaskCompletionSource requested, Task gate, byte[] payload) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            requested.TrySetResult();
            await gate.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class CountingContent(byte[] bytes, Action onRead) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            onRead();
            return stream.WriteAsync(bytes).AsTask();
        }

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return true;
        }
    }

    // Gives the body out a piece at a time, so that a cancellation can arrive in the middle of it.
    private sealed class SlowContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(bytes).AsTask();

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
            => Task.FromResult<Stream>(new SlowStream(bytes));

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return true;
        }
    }

    private sealed class SlowStream(byte[] bytes) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => bytes.Length;

        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(30, cancellationToken);
            int count = Math.Min(Math.Min(buffer.Length, 256 * 1024), bytes.Length - _position);
            bytes.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
