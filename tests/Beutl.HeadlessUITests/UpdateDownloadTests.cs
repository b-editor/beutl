using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Language;
using Beutl.Services;
using Beutl.ViewModels.Dialogs;

namespace Beutl.HeadlessUITests;

// The update endpoint steers where the download goes and which file is installed, so the
// downloader trusts only HTTPS and a server-supplied name that cannot leave its folder.
[TestFixture, NonParallelizable]
public sealed class UpdateDownloadTests
{
    private const string Url = "https://downloads.example.test/update.zip";
    private string _root = null!;
    private string? _previousHome;

    [SetUp]
    public void SetUp()
    {
        Directory.CreateDirectory(_root = Path.Combine(Path.GetTempPath(), "beutl-update-" + Guid.NewGuid().ToString("N")));
        _previousHome = Environment.GetEnvironmentVariable(BeutlEnvironment.HomeVariable);
        Environment.SetEnvironmentVariable(BeutlEnvironment.HomeVariable, _root);
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable(BeutlEnvironment.HomeVariable, _previousHome);
        Directory.Delete(_root, true);
    }

    private static UpdateDialogViewModel ViewModel(string url, string? sha256 = null, HttpClient? client = null,
        string type = "installer", TimeProvider? clock = null) => new(new AppUpdateResponse
        {
            LatestVersion = "2.0.0",
            Url = null,
            DownloadUrl = url,
            Sha256 = sha256,
            IsLatest = false,
            MustLatest = false,
        }, new Beutl.Configuration.UpdateConfig(), false, httpClient: client, loadMetadata: () => Task.FromResult<AssetMetadataJson?>(new AssetMetadataJson
        {
            Id = "test",
            OS = type == "app" ? "osx" : "linux",
            Arch = "x64",
            Version = "2.0.0",
            Standalone = "false",
            Type = type,
        }), claimUpdateFolders: () => true, timeProvider: clock ?? new ImmediateClock());

    private static HttpResponseMessage Response(params byte[] content) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(content),
    };

    [Test]
    public async Task HttpDownloadUrlIsRejected()
    {
        using var response = Response(1, 2, 3, 4);
        using var client = new HttpClient(new Handler(response));
        var viewModel = ViewModel("http://downloads.example.test/update.zip", client: client);
        using var cache = UpdateDownloadCache.Open(Path.Combine(_root, "download"));
        string path = Path.Combine(cache.DirectoryPath, "update.zip");

        string? result = await viewModel.DownloadFile(cache);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.Null);
            Assert.That(File.Exists(path), Is.False);
            Assert.That(viewModel.ProgressText.Value, Is.EqualTo(MessageStrings.DownloadFailed));
        });
    }

    [Test]
    public async Task RedirectToHttpIsRejected()
    {
        using var response = Response(1, 2, 3, 4);
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://downloads.example.test/update.zip");
        response.RequestMessage = request;
        using var client = new HttpClient(new Handler(response));
        var viewModel = ViewModel(Url, client: client);
        using var cache = UpdateDownloadCache.Open(Path.Combine(_root, "download"));
        string path = Path.Combine(cache.DirectoryPath, "update.zip");

        string? result = await viewModel.DownloadFile(cache);

        Assert.That(result, Is.Null);
        Assert.That(File.Exists(path), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ContentDispositionPathIsReducedToItsFileName(bool windowsSeparators)
    {
        string escaped = $"evil-{Guid.NewGuid():N}.exe";
        string fileName = windowsSeparators ? $@"..\..\{escaped}" : $"../../{escaped}";
        using var response = Response(1, 2, 3, 4);
        response.Content.Headers.ContentDisposition =
            new ContentDispositionHeaderValue("attachment") { FileName = fileName };
        using var client = new HttpClient(new Handler(response));
        var viewModel = ViewModel(Url, client: client);
        using var cache = UpdateDownloadCache.Open(UpdateFolders.DownloadDirectory);

        string? result = await viewModel.DownloadFile(cache);

        string expected = Path.Combine(
            BeutlEnvironment.GetHomeDirectoryPath(), "tmp", "download", escaped);
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(expected));
            Assert.That(File.ReadAllBytes(expected), Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
            Assert.That(File.Exists(Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "..", escaped)), Is.False);
        });
    }

    [TestCase("nested/dir/update.zip", "update.zip")]
    [TestCase("$(touch pwned).deb", "__touch_pwned_.deb")]
    public async Task ContentDispositionNameIsReducedToASafeFileName(string sent, string saved)
    {
        using var response = Response(1, 2, 3, 4);
        response.Content.Headers.ContentDisposition =
            new ContentDispositionHeaderValue("attachment") { FileName = sent };
        using var client = new HttpClient(new Handler(response));
        var viewModel = ViewModel(Url, client: client);
        using var cache = UpdateDownloadCache.Open(UpdateFolders.DownloadDirectory);

        string? result = await viewModel.DownloadFile(cache);

        Assert.That(result, Is.EqualTo(Path.Combine(
            BeutlEnvironment.GetHomeDirectoryPath(), "tmp", "download", saved)));
    }

    [Test]
    public async Task DownloadCannotOverwriteTheUpdateScript()
    {
        using var response = Response(1, 2, 3, 4);
        response.Content.Headers.ContentDisposition =
            new ContentDispositionHeaderValue("attachment") { FileName = "update.sh" };
        using var client = new HttpClient(new Handler(response));
        var viewModel = ViewModel(Url, client: client);
        using var cache = UpdateDownloadCache.Open(UpdateFolders.DownloadDirectory);

        string? result = await viewModel.DownloadFile(cache);

        Assert.That(result, Is.EqualTo(Path.Combine(
            BeutlEnvironment.GetHomeDirectoryPath(), "tmp", "download", "update.sh")));
        Assert.That(result, Is.Not.EqualTo(Path.Combine(
            BeutlEnvironment.GetHomeDirectoryPath(), "tmp", "update.sh")));
    }

    [Test]
    public async Task UrlNameIsUsedWithoutItsQueryWhenTheServerGivesNoName()
    {
        using var response = Response(1, 2, 3, 4);
        using var client = new HttpClient(new Handler(response));
        var viewModel = ViewModel("https://downloads.example.test/releases/Beutl-2.0.zip?token=opaque", client: client);
        using var cache = UpdateDownloadCache.Open(UpdateFolders.DownloadDirectory);

        string? result = await viewModel.DownloadFile(cache);

        Assert.That(result, Is.EqualTo(Path.Combine(
            BeutlEnvironment.GetHomeDirectoryPath(), "tmp", "download", "Beutl-2.0.zip")));
        Assert.That(File.Exists(result), Is.True);
    }

    [Test]
    public async Task ContentThatDoesNotMatchTheAdvertisedSha256IsRejected()
    {
        using var response = Response(1, 2, 3, 4);
        using var client = new HttpClient(new Handler(response));
        var viewModel = ViewModel(Url, new string('0', 64), client);
        using var cache = UpdateDownloadCache.Open(Path.Combine(_root, "download"));
        string path = Path.Combine(cache.DirectoryPath, "update.zip");

        string? result = await viewModel.DownloadFile(cache);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.Null);
            Assert.That(File.Exists(path), Is.False);
            Assert.That(Directory.GetFiles(cache.DirectoryPath).Select(Path.GetFileName), Is.EqualTo(new[] { ".lock" }));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ContentMatchingTheAdvertisedSha256IsAccepted(bool prefixed)
    {
        byte[] content = [1, 2, 3, 4];
        string hash = Convert.ToHexString(SHA256.HashData(content));
        using var response = Response(content);
        using var client = new HttpClient(new Handler(response));
        var viewModel = ViewModel(Url, prefixed ? "sha256:" + hash : hash, client);
        using var cache = UpdateDownloadCache.Open(Path.Combine(_root, "download"));
        string path = Path.Combine(cache.DirectoryPath, "update.zip");

        string? result = await viewModel.DownloadFile(cache);

        Assert.That(result, Is.EqualTo(path));
        Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(content));
    }

    [Test]
    public async Task MalformedSha256IsRejected()
    {
        using var response = Response(1, 2, 3, 4);
        using var client = new HttpClient(new Handler(response));
        var viewModel = ViewModel(Url, "not-a-hash", client);
        using var cache = UpdateDownloadCache.Open(Path.Combine(_root, "download"));
        string path = Path.Combine(cache.DirectoryPath, "update.zip");

        string? result = await viewModel.DownloadFile(cache);

        Assert.That(result, Is.Null);
        Assert.That(File.Exists(path), Is.False);
    }

    [TestCase("installer", "match", 1)]
    [TestCase("debian", "match", 1)]
    [TestCase("installer", "damaged", 2)]
    [TestCase("debian", "no hash", 2)]
    public async Task NextLaunchReusesOnlyTheVerifiedDownload(string type, string state, int requests)
    {
        byte[] bytes = [1, 2, 3, 4];
        string? hash = state == "no hash" ? null : "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
        using var handler = new AssetHandler("release-" + (type == "installer" ? "setup.exe" : "2.deb"), bytes);
        using var client = new HttpClient(handler);
        var first = ViewModel(Url, hash, client, type);
        first.Start();
        await first.UpdateTask!;
        Assert.That(first.Phase.Value, Is.EqualTo(AppUpdatePhase.Ready));
        first.Cancel();

        string path = Path.Combine(_root, "tmp", "download", handler.Name);
        if (state == "damaged") File.WriteAllBytes(path, [4, 3, 2, 1]);
        var next = ViewModel(Url, hash, client, type);
        try
        {
            next.Start();
            await next.UpdateTask!;
            Assert.That(next.Phase.Value, Is.EqualTo(AppUpdatePhase.Ready));
            Assert.That(handler.Requests, Is.EqualTo(requests));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
        }
        finally { next.Cancel(); }
    }

    [Test]
    public async Task OldVersionsArePrunedOnlyAfterAVerifiedReplacement()
    {
        using var cache = UpdateDownloadCache.Open(_root);
        string old = Path.Combine(_root, "release-1.zip");
        string partial = Path.Combine(_root, ".unfinished.part");
        File.WriteAllBytes(old, [1]);
        File.WriteAllBytes(partial, [2]);
        string hash = Convert.ToHexString(SHA256.HashData(new byte[] { 2 }));
        using var bad = new HttpClient(new AssetHandler("release-2.zip", [3]));
        Assert.That(await ViewModel(Url, hash, bad).DownloadFile(cache), Is.Null);
        Assert.That(File.Exists(old), Is.True);

        using var good = new HttpClient(new AssetHandler("release-2.zip", [2]));
        string? file = await ViewModel(Url, hash, good).DownloadFile(cache);
        Assert.That(file, Is.EqualTo(Path.Combine(_root, "release-2.zip")));
        Assert.That(File.Exists(old), Is.False);
        Assert.That(File.Exists(partial), Is.True);
    }

    [Test]
    public async Task ConcurrentPreparationsKeepTheirInstallersUntilReleased()
    {
        string firstHash = Convert.ToHexString(SHA256.HashData(new byte[] { 1 }));
        using var original = new HttpClient(new AssetHandler("setup.exe", [1]));
        using var handler = new AssetHandler("setup.exe", [2]);
        using var client = new HttpClient(handler);
        var later = ViewModel(Url, Convert.ToHexString(SHA256.HashData(new byte[] { 2 })), client);
        using (var primary = UpdateDownloadCache.Open(_root))
        using (var secondary = UpdateDownloadCache.Open(_root))
        {
            string? ready = await ViewModel(Url, firstHash, original).DownloadFile(primary);
            string? same = await ViewModel(Url, firstHash, client).DownloadFile(secondary);
            Assert.That(handler.Requests, Is.Zero);
            Assert.That(File.ReadAllBytes(same!), Is.EqualTo(new byte[] { 1 }));

            string? replacement = await later.DownloadFile(secondary);
            Assert.That(File.ReadAllBytes(replacement!), Is.EqualTo(new byte[] { 2 }));
            Assert.That(File.ReadAllBytes(ready!), Is.EqualTo(new byte[] { 1 }));
        }

        using var next = UpdateDownloadCache.Open(_root);
        string? cached = await later.DownloadFile(next);
        Assert.That(handler.Requests, Is.EqualTo(1));
        Assert.That(Directory.GetFiles(_root, "*.exe", SearchOption.AllDirectories), Is.EquivalentTo(new[] { cached }));
    }

    [TestCase(false, 0)]
    [TestCase(true, 1)]
    public async Task DebianInstallerKeepsThePackageUntilAptFinishes(bool manual, int installExitCode)
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("Uses the Debian installer's Bash command.");
        string cacheRoot = Path.Combine(_root, "user's downloads");
        using var cache = UpdateDownloadCache.Open(cacheRoot);
        string original = Path.Combine(cache.DirectoryPath, "release.deb");
        File.WriteAllText(original, "verified package");
        string bashEnv = Path.Combine(_root, "mock-apt.sh");
        File.WriteAllText(bashEnv, """
            sudo() {
              case "$1 $2" in
                "apt update") echo updating; read -r gate; return 0 ;;
                "apt install") echo "$3"; cat "$3" && return "$APT_EXIT" ;;
                *) return 99 ;;
              esac
            }
            """);

        ProcessStartInfo Shell(IReadOnlyList<string> args)
        {
            var info = new ProcessStartInfo(args[0]) { RedirectStandardInput = true, RedirectStandardOutput = true };
            foreach (string arg in args.Skip(1)) info.ArgumentList.Add(arg);
            info.Environment["BASH_ENV"] = bashEnv;
            info.Environment["APT_EXIT"] = installExitCode.ToString();
            return info;
        }

        Process? child = null;
        if (manual)
            child = Process.Start(Shell(["bash", "-c", DebianPackageInstaller.GetManualCommand(original)]));
        else
            DebianPackageInstaller.Start(original, Shell(DebianPackageInstaller.Command), info => child = Process.Start(info));
        using var apt = child!;
        using var timeout = new CancellationTokenSource(TestLimits.Hang);
        try
        {
            Assert.That(await apt.StandardOutput.ReadLineAsync(timeout.Token), Is.EqualTo("updating"));
            cache.Dispose();
            using var newer = UpdateDownloadCache.Open(cacheRoot);
            string replacement = Path.Combine(newer.DirectoryPath, "new.deb");
            File.WriteAllText(replacement, "new package");
            newer.RemoveOtherDownloads(replacement);
            Assert.That(File.Exists(original), Is.False);
        }
        finally
        {
            apt.StandardInput.Close();
            await apt.WaitForExitAsync(timeout.Token);
        }

        string? handoff = await apt.StandardOutput.ReadLineAsync(timeout.Token);
        Assert.That(await apt.StandardOutput.ReadToEndAsync(timeout.Token), Is.EqualTo("verified package"));
        Assert.That(apt.ExitCode, Is.EqualTo(installExitCode));
        Assert.That(Directory.Exists(Path.GetDirectoryName(handoff!)), Is.False);
    }

    [Test]
    public void FailedDebianTerminalLaunchRemovesOnlyItsHandoff()
    {
        string original = Path.Combine(_root, "release.deb");
        File.WriteAllText(original, "verified package");
        string? handoff = null;
        void FailToStart(ProcessStartInfo info)
        {
            handoff = info.ArgumentList[^1];
            Assert.That(File.ReadAllText(Path.Combine(handoff, "update.deb")), Is.EqualTo("verified package"));
            throw new IOException("Terminal failed to start.");
        }

        Assert.Throws<IOException>(() => DebianPackageInstaller.Start(original, new ProcessStartInfo(), FailToStart));
        Assert.That(handoff, Is.Not.Null);
        Assert.That(Directory.Exists(handoff), Is.False);
        Assert.That(File.Exists(original), Is.True);
    }

    [Test]
    public async Task CacheLookupAndPruningLeaveLinkedFilesAlone()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("Creating file links requires privileges on Windows.");
        using var cache = UpdateDownloadCache.Open(Path.Combine(_root, "download"));
        byte[] bytes = [1, 2, 3, 4];
        string outside = Path.Combine(_root, "outside");
        File.WriteAllBytes(outside, bytes);
        string link = Path.Combine(cache.DirectoryPath, "old.zip");
        File.CreateSymbolicLink(link, outside);
        using var handler = new AssetHandler("release.zip", bytes);
        using var client = new HttpClient(handler);
        var vm = ViewModel(Url, Convert.ToHexString(SHA256.HashData(bytes)), client);

        Assert.That(await vm.DownloadFile(cache), Is.EqualTo(Path.Combine(cache.DirectoryPath, "release.zip")));
        Assert.That(handler.Requests, Is.EqualTo(1));
        Assert.That(File.Exists(link), Is.True);
        Assert.That(File.ReadAllBytes(outside), Is.EqualTo(bytes));
    }

    [Test]
    public async Task NextLaunchRestagesTheAppFromTheVerifiedArchive()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) Assert.Ignore("Uses the desktop archive updater.");
        bool mac = OperatingSystem.IsMacOS();
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (mac)
            {
                using var writer = new StreamWriter(zip.CreateEntry("Beutl.app/Contents/Info.plist").Open());
                writer.Write("<plist><dict/></plist>");
            }
            UpdateExtractionTests.AddApplicationPayload(zip, standalone: false, prefix: mac ? "Beutl.app/Contents/MacOS/" : "");
        }

        byte[] bytes = buffer.ToArray();
        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        using var handler = new AssetHandler("release.zip", bytes);
        using var client = new HttpClient(handler);
        string staging = Path.Combine(_root, "tmp", "update");
        string app = mac ? Path.Combine(staging, "Beutl.app", "Contents", "MacOS")
            : UpdateFolders.GetZipStagingDirectory(AppContext.BaseDirectory, staging);
        string dll = Path.Combine(app, "Beutl.dll");
        string stale = Path.Combine(app, "stale.txt");

        async Task Prepare()
        {
            var vm = ViewModel(Url, hash, client, mac ? "app" : "zip");
            vm.Start();
            await vm.UpdateTask!;
            Assert.That(vm.Phase.Value, Is.EqualTo(AppUpdatePhase.Ready), vm.ProgressText.Value);
        }

        await Prepare();
        File.Delete(dll);
        File.WriteAllText(stale, "old staging");
        await Prepare();

        Assert.That(handler.Requests, Is.EqualTo(1));
        Assert.That(File.Exists(dll), Is.True);
        Assert.That(File.Exists(stale), Is.False);
    }

    [TestCase("http://downloads.example.test/release", 4)]
    [TestCase(Url, 3)]
    public async Task ExistingBytesCannotBypassTheUrlOrSizeCheck(string url, long limit)
    {
        using var cache = UpdateDownloadCache.Open(_root);
        byte[] bytes = [1, 2, 3, 4];
        File.WriteAllBytes(Path.Combine(_root, "release.zip"), bytes);
        using var client = new HttpClient(new AssetHandler("release.zip", bytes));
        var vm = ViewModel(url, Convert.ToHexString(SHA256.HashData(bytes)), client);
        Assert.That(await vm.DownloadFile(cache, limit), Is.Null);
    }

    private static readonly byte[] s_payload = [1, 2, 3, 4, 5, 6];

    private static HttpResponseMessage Tagged(HttpResponseMessage response, string? tag)
    {
        if (tag != null) response.Headers.ETag = new EntityTagHeaderValue(tag);
        return response;
    }

    private static HttpResponseMessage Broken(int delivered, string? tag = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new BreakingStream(s_payload[..delivered])),
        };
        response.Content.Headers.ContentLength = s_payload.Length;
        return Tagged(response, tag);
    }

    private static HttpResponseMessage Rest(int from, string? tag = null)
        => Partial(new ByteArrayContent(s_payload[from..]), from, s_payload.Length, tag);

    private static HttpResponseMessage BrokenRest(int from, int delivered, int length)
        => Partial(new StreamContent(new BreakingStream(new byte[delivered])), from, length, "\"a\"");

    private static HttpResponseMessage Partial(HttpContent content, int from, int length, string? tag)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
        content.Headers.ContentLength = length - from;
        content.Headers.ContentRange = new ContentRangeHeaderValue(from, length - 1, length);
        return Tagged(response, tag);
    }

    [TestCase(true, null)]
    [TestCase(false, "\"a\"")]
    public async Task InterruptedDownloadResumesWhereItBrokeOff(bool hashed, string? tag)
    {
        using var handler = new ScriptedHandler(Broken(2, tag), Rest(2, tag));
        using var client = new HttpClient(handler);
        using var cache = UpdateDownloadCache.Open(_root);
        string? hash = hashed ? Convert.ToHexString(SHA256.HashData(s_payload)) : null;

        string? result = await ViewModel(Url, hash, client).DownloadFile(cache);

        Assert.That(await File.ReadAllBytesAsync(result!), Is.EqualTo(s_payload));
        Assert.That(handler.Offsets, Is.EqualTo(new long?[] { null, 2 }));
        Assert.That(handler.IfRanges[1], Is.EqualTo(tag));
    }

    [TestCase("no validator", new long[] { -1, -1 })]
    [TestCase("ignored range", new long[] { -1, 2 })]
    [TestCase("other tag", new long[] { -1, 2, -1 })]
    [TestCase("other range", new long[] { -1, 2, -1 })]
    [TestCase("unsatisfiable", new long[] { -1, 2, -1 })]
    public async Task InterruptedDownloadStartsOverWhenItCannotResume(string state, long[] offsets)
    {
        string? tag = state == "no validator" ? null : "\"a\"";
        HttpResponseMessage[] script = state switch
        {
            "no validator" or "ignored range" => [Broken(2, tag), Tagged(Response(s_payload), tag)],
            "other tag" => [Broken(2, tag), Rest(2, "\"b\""), Response(s_payload)],
            "other range" => [Broken(2, tag), Rest(3, tag), Response(s_payload)],
            _ => [Broken(2, tag), new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable), Response(s_payload)],
        };
        using var handler = new ScriptedHandler(script);
        using var client = new HttpClient(handler);
        using var cache = UpdateDownloadCache.Open(_root);

        string? result = await ViewModel(Url, client: client).DownloadFile(cache);

        Assert.That(await File.ReadAllBytesAsync(result!), Is.EqualTo(s_payload));
        Assert.That(handler.Offsets.Select(offset => offset ?? -1), Is.EqualTo(offsets));
    }

    [Test]
    public async Task RestartedDownloadIsHashedFromItsStart()
    {
        using var handler = new ScriptedHandler(Broken(2), Response(s_payload));
        using var client = new HttpClient(handler);
        using var cache = UpdateDownloadCache.Open(_root);

        string? result = await ViewModel(Url, Convert.ToHexString(SHA256.HashData(s_payload)), client).DownloadFile(cache);

        Assert.That(await File.ReadAllBytesAsync(result!), Is.EqualTo(s_payload));
    }

    [Test]
    public async Task FailedReconnectionIsTriedAgain()
    {
        using var handler = new ScriptedHandler(Broken(2, "\"a\""), null,
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), Rest(2, "\"a\""));
        using var client = new HttpClient(handler);
        using var cache = UpdateDownloadCache.Open(_root);

        string? result = await ViewModel(Url, client: client).DownloadFile(cache);

        Assert.That(await File.ReadAllBytesAsync(result!), Is.EqualTo(s_payload));
        Assert.That(handler.Offsets, Is.EqualTo(new long?[] { null, 2, 2, 2 }));
    }

    [Test]
    public async Task ReconnectDelaysStartOverAfterFurtherProgress()
    {
        HttpResponseMessage progress = Partial(
            new StreamContent(new BreakingStream(s_payload[2..4])), 2, s_payload.Length, "\"a\"");
        using var handler = new ScriptedHandler(Broken(2, "\"a\""), null, null, progress, null, null, null);
        using var client = new HttpClient(handler);
        using var cache = UpdateDownloadCache.Open(_root);
        var clock = new ImmediateClock();

        Assert.That(await ViewModel(Url, client: client, clock: clock).DownloadFile(cache), Is.Null);
        Assert.That(handler.Offsets, Is.EqualTo(new long?[] { null, 2, 2, 2, 4, 4, 4 }));
        Assert.That(clock.Delays.Select(delay => delay.TotalSeconds), Is.EqualTo(new double[] { 1, 5, 15, 1, 5, 15 }));
    }

    [Test]
    public async Task DownloadThatKeepsProgressingReconnectsAtMostTenTimes()
    {
        HttpResponseMessage first = Broken(1, "\"a\"");
        first.Content.Headers.ContentLength = 100;
        HttpResponseMessage?[] script =
            [first, .. Enumerable.Range(1, 12).Select(from => BrokenRest(from, 1, 100))];
        using var handler = new ScriptedHandler(script);
        using var client = new HttpClient(handler);
        using var cache = UpdateDownloadCache.Open(_root);

        Assert.That(await ViewModel(Url, client: client).DownloadFile(cache), Is.Null);
        Assert.That(handler.Offsets, Has.Count.EqualTo(11));
    }

    [Test]
    public async Task DownloadThatKeepsBreakingOffGivesUp()
    {
        using var handler = new ScriptedHandler(Broken(2), null, null, null, Response(s_payload));
        using var client = new HttpClient(handler);
        using var cache = UpdateDownloadCache.Open(_root);
        var viewModel = ViewModel(Url, client: client);

        Assert.That(await viewModel.DownloadFile(cache), Is.Null);
        Assert.That(handler.Offsets, Has.Count.EqualTo(4));
        Assert.That(viewModel.ProgressText.Value,
            Is.EqualTo($"{MessageStrings.DownloadFailed}\n{SettingsStrings.SettingsSync_Action_Offline}"));
        Assert.That(Directory.GetFiles(_root).Select(Path.GetFileName), Is.EqualTo(new[] { ".lock" }));
    }

    [Test]
    public async Task ReconnectionRedirectedToHttpIsRejected()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://downloads.example.test/update.zip");
        HttpResponseMessage redirected = Rest(2, "\"a\"");
        redirected.RequestMessage = request;
        using var handler = new ScriptedHandler(Broken(2, "\"a\""), redirected);
        using var client = new HttpClient(handler);
        using var cache = UpdateDownloadCache.Open(_root);

        Assert.That(await ViewModel(Url, client: client).DownloadFile(cache), Is.Null);
        Assert.That(handler.Offsets, Has.Count.EqualTo(2));
    }

    // Records each delay and ends it at once.
    private sealed class ImmediateClock : TimeProvider
    {
        public List<TimeSpan> Delays { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Add(dueTime);
            return System.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    // Answers in order; a null answer fails to connect.
    private sealed class ScriptedHandler(params HttpResponseMessage?[] script) : HttpMessageHandler
    {
        public List<long?> Offsets { get; } = [];
        public List<string?> IfRanges { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            HttpResponseMessage? response = script[Offsets.Count];
            Offsets.Add(request.Headers.Range?.Ranges.Single().From);
            IfRanges.Add(request.Headers.IfRange?.EntityTag?.Tag);
            return response == null
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("offline"))
                : Task.FromResult(response);
        }
    }

    private sealed class BreakingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
            => Position < Length
                ? base.ReadAsync(buffer, token)
                : ValueTask.FromException<int>(new HttpIOException(HttpRequestError.ResponseEnded));
    }

    private sealed class AssetHandler(string name, byte[] bytes) : HttpMessageHandler
    {
        public string Name => name;
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            var response = Response(bytes);
            response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = name };
            return Task.FromResult(response);
        }
    }

    private sealed class Handler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(response);
    }
}
