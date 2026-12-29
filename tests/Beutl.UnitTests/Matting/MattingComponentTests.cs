using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Beutl.Matting;
using Beutl.Media.Mattes;
using Beutl.RuntimeComponents;
using Beutl.UnitTests.Core.RuntimeComponents;

namespace Beutl.UnitTests.Matting;

// What is downloaded for the models, and what happens until it is there. The variable that names a folder for the model is the process's.
[TestFixture]
[NonParallelizable]
public sealed class MattingComponentTests
{
    private const string LibraryUrl = "https://example.com/library.zip";
    private const string PluginUrl = "https://example.com/plugin.zip";
    private readonly List<RuntimeComponentManager> _managers = [];
    private string _home = null!;
    private CancellationTokenSource _timeout = null!;
    private byte[] _library = null!;
    private byte[] _plugin = null!;
    private string? _override;

    [SetUp]
    public void SetUp()
    {
        // Who works on the model has it set.
        _override = Environment.GetEnvironmentVariable(BackgroundModelComponent.OverrideVariable);
        Environment.SetEnvironmentVariable(BackgroundModelComponent.OverrideVariable, null);
        _home = Directory.CreateTempSubdirectory("beutl_matting_").FullName;
        _timeout = new CancellationTokenSource(TestLimits.Hang);
        _library = CreateArchive(("package/lib/the-library", "the library"), ("package/LICENSE", "the license"), ("package/README.md", "a readme"));
        _plugin = CreateArchive(("plugin/the-plugin", "the plugin"));
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable(BackgroundModelComponent.OverrideVariable, _override);
        foreach (RuntimeComponentManager manager in _managers)
            manager.Dispose();
        _managers.Clear();
        _timeout.Dispose();
        Directory.Delete(_home, recursive: true);
    }

    [Test]
    public async Task The_library_and_its_plugin_are_downloaded_once()
    {
        FakeServer server = Server();
        OnnxRuntimeComponent component = Runtime();
        string? before = component.InstalledDirectory;

        RuntimeComponentResult result = await Manager(server).Register(component).EnsureInstalledAsync(_timeout.Token);
        await Manager(server).Register(Runtime()).EnsureInstalledAsync(_timeout.Token);

        string directory = component.InstalledDirectory!;
        Assert.Multiple(() =>
        {
            Assert.That(before, Is.Null);
            Assert.That(result.Failure, Is.Null);
            Assert.That(server.Requests, Is.EqualTo(new[] { LibraryUrl, PluginUrl }));
            Assert.That(File.ReadAllText(Path.Combine(directory, OnnxRuntimeLibrary.LibraryName)), Is.EqualTo("the library"));
            Assert.That(Directory.GetFiles(directory).Select(Path.GetFileName), Is.EquivalentTo(
                new[] { OnnxRuntimeLibrary.LibraryName, "LICENSE", "plugin", OnnxRuntimeComponent.MarkerName }));
            Assert.That(Directory.GetDirectories(RuntimeFolder), Is.EqualTo(new[] { directory }), "Nothing is left of the download.");
        });
        Assert.That(await component.FindInstalledAsync(_timeout.Token), Is.EqualTo(new RuntimeComponentInfo("1.2.3", directory)));
    }

    [Test]
    public async Task The_size_of_everything_is_known_before_the_download()
    {
        using var client = new HttpClient(Server());

        RuntimeComponentRelease? runtime = await Runtime().FindReleaseAsync(null, client, _timeout.Token);
        RuntimeComponentRelease? model = await new BackgroundModelComponent(_home).FindReleaseAsync(null, client, _timeout.Token);

        Assert.That(runtime, Is.EqualTo(new RuntimeComponentRelease("1.2.3", _library.Length + _plugin.Length)));
        Assert.That(model?.DownloadSize, Is.GreaterThan(90_000_000));
    }

    [Test]
    public async Task What_is_not_the_published_file_is_not_installed()
    {
        byte[] damaged = [.. _plugin];
        damaged[^1] ^= 1;
        var server = new FakeServer(request => FakeServer.Ok(request.RequestUri!.AbsoluteUri == LibraryUrl ? _library : damaged));
        OnnxRuntimeComponent runtime = Runtime();
        var model = new BackgroundModelComponent(_home);

        RuntimeComponentResult runtimeResult = await Manager(server).Register(runtime).EnsureInstalledAsync(_timeout.Token);
        RuntimeComponentResult modelResult = await Manager(server).Register(model).EnsureInstalledAsync(_timeout.Token);

        Assert.Multiple(() =>
        {
            Assert.That(runtimeResult.Failure?.Kind, Is.EqualTo(RuntimeComponentFailureKind.Damaged));
            Assert.That(modelResult.Failure?.Kind, Is.EqualTo(RuntimeComponentFailureKind.Damaged));
            Assert.That(runtime.InstalledDirectory, Is.Null);
            Assert.That(model.InstalledFile, Is.Null);
        });
    }

    [Test]
    public async Task A_version_that_nothing_uses_any_more_is_cleaned_up()
    {
        OnnxRuntimeComponent runtime = Runtime();
        await Manager(Server()).Register(runtime).EnsureInstalledAsync(_timeout.Token);
        string used = PutOld(RuntimeFolder, "1.2.2-test", OnnxRuntimeComponent.MarkerName, days: 1);
        string unused = PutOld(RuntimeFolder, "1.2.1-test", OnnxRuntimeComponent.MarkerName, days: 30);
        var model = new BackgroundModelComponent(_home);
        string currentModel = PutOld(ModelFolder, "1", BackgroundModelComponent.FileName, days: 30);
        string unusedModel = PutOld(ModelFolder, "0", BackgroundModelComponent.FileName, days: 30);

        await runtime.CleanUpAsync(_timeout.Token);
        await model.CleanUpAsync(_timeout.Token);

        Assert.That(
            new[] { runtime.InstalledDirectory!, used, unused, currentModel, unusedModel }.Select(Directory.Exists),
            Is.EqualTo(new[] { true, true, false, true, false }));
    }

    [Test]
    public async Task Uninstalling_leaves_nothing()
    {
        OnnxRuntimeComponent runtime = Runtime();
        await Manager(Server()).Register(runtime).EnsureInstalledAsync(_timeout.Token);
        var model = new BackgroundModelComponent(_home);
        string folder = PutOld(ModelFolder, "1", BackgroundModelComponent.FileName, days: 0);
        string? installed = model.InstalledFile;
        RuntimeComponentInfo? found = await model.FindInstalledAsync(_timeout.Token);

        await runtime.UninstallAsync(_timeout.Token);
        await model.UninstallAsync(_timeout.Token);

        Assert.Multiple(() =>
        {
            Assert.That(installed, Is.EqualTo(Path.Combine(folder, BackgroundModelComponent.FileName)));
            Assert.That(found, Is.EqualTo(new RuntimeComponentInfo("1", folder)));
            Assert.That((runtime.InstalledDirectory, model.InstalledFile), Is.EqualTo(((string?)null, (string?)null)));
            Assert.That((Directory.Exists(RuntimeFolder), Directory.Exists(ModelFolder)), Is.EqualTo((false, false)));
        });
    }

    [TestCase("osx", Architecture.Arm64, 2)]
    [TestCase("linux", Architecture.X64, 2)]
    [TestCase("linux", Architecture.Arm64, 2)]
    [TestCase("win", Architecture.X64, 2)]
    [TestCase("win", Architecture.Arm64, 1)]
    public void Every_system_names_complete_downloads(string system, Architecture architecture, int count)
    {
        OnnxRuntimeDistribution distribution = OnnxRuntimeDistribution.Get(system, architecture)!;

        Assert.Multiple(() =>
        {
            Assert.That(distribution.Files, Has.Count.EqualTo(count));
            Assert.That(distribution.Files.Select(file => file.Url), Is.All.StartsWith("https://"));
            Assert.That(distribution.Files.Select(file => file.Sha256), Is.All.Match("^[0-9a-f]{64}$"));
            Assert.That(distribution.Files.SelectMany(file => file.Contents).Select(content => content.To), Is.Unique);
            Assert.That(distribution.Files[0].Contents.Select(content => content.To), Does.Contain("LICENSE"));
        });
    }

    // Macs with an Intel processor.
    [Test]
    public async Task Where_nobody_publishes_the_library_nothing_is_offered()
    {
        var component = new OnnxRuntimeComponent(_home, OnnxRuntimeDistribution.Get("osx", Architecture.X64));
        using RuntimeComponentManager manager = Manager(Server());
        using var models = new MatteModels(manager, _home, component, new BackgroundModelComponent(_home));
        models.Register();

        Assert.Multiple(() =>
        {
            Assert.That(component.IsAvailable, Is.False);
            Assert.That(component.FindObstacle()?.Kind, Is.EqualTo(RuntimeComponentFailureKind.Unsupported));
            Assert.That(manager.Installers, Is.Empty);
            Assert.That(models.GetName(BackgroundRemovalAccuracy.High), Is.EqualTo(VisionModel.IsSupported ? MatteModelNames.Vision : null));
        });
        Assert.That(await component.FindReleaseAsync(null, new HttpClient(Server()), _timeout.Token), Is.Null);
    }

    [Test]
    public void Only_a_new_Mac_has_a_model_of_its_own_for_the_accuracy_standard()
    {
        using var models = new MatteModels(Manager(Server()), _home, Runtime(), new BackgroundModelComponent(_home));
        models.Register();

        Assert.Multiple(() =>
        {
            Assert.That(models.GetName(BackgroundRemovalAccuracy.Standard),
                Is.EqualTo(VisionModel.IsSupported ? MatteModelNames.Vision : MatteModelNames.BiRefNetForStandard));
            Assert.That(models.GetName(BackgroundRemovalAccuracy.High), Is.EqualTo(MatteModelNames.BiRefNet));
        });
    }

    [Test]
    public async Task A_preview_starts_both_downloads_and_goes_on_without_the_model()
    {
        var asked = new TaskCompletionSource();
        var answer = new TaskCompletionSource();
        var hosts = new HashSet<string>();
        var server = new FakeServer(async (request, token) =>
        {
            lock (hosts)
            {
                hosts.Add(request.RequestUri!.Host);
                if (hosts.Count == 2)
                    asked.TrySetResult();
            }

            await answer.Task.WaitAsync(token);
            return FakeServer.Ok("something else"u8.ToArray());
        });
        RuntimeComponentManager manager = Manager(server);
        using var models = new MatteModels(manager, _home, Runtime(), new BackgroundModelComponent(_home));
        models.Register();

        IMatteModel? model = models.TryGet(MatteModelNames.BiRefNet);
        // Neither has an answer yet, so the second one did not wait for the first.
        await asked.Task.WaitAsync(_timeout.Token);
        string[] askedFor = [.. hosts];
        // Nothing writes to the folder any more when it is deleted.
        answer.SetResult();
        await Task.WhenAll(manager.Installers.Select(installer => installer.EnsureInstalledAsync(_timeout.Token)));

        Assert.That(model, Is.Null);
        Assert.That(askedFor, Is.EquivalentTo(new[] { "example.com", "github.com" }));
    }

    [Test]
    public async Task The_two_downloads_are_told_as_one_until_the_last_is_done()
    {
        var goOn = new TaskCompletionSource();
        var server = new FakeServer(request => FakeServer.Ok(new HeldStream(
            request.RequestUri!.AbsoluteUri == LibraryUrl ? _library
            : request.RequestUri.AbsoluteUri == PluginUrl ? _plugin
            : "something else"u8.ToArray(), goOn.Task)));
        using MatteModels models = Models(server);
        long runtimeSize = _library.Length + _plugin.Length;
        MatteModelDownload before = models.GetDownload(MatteModelNames.BiRefNet);

        MatteModelDownload started = models.Download(MatteModelNames.BiRefNet, isAskedFor: false);
        goOn.SetResult();
        // What the server has for the model is not the published one.
        MatteModelDownload failed = await WaitForAsync(models, download => download.State == MatteModelDownloadState.Failed);
        int requests = server.Requests.Length;
        MatteModelDownload again = models.Download(MatteModelNames.BiRefNet, isAskedFor: false);

        Assert.Multiple(() =>
        {
            Assert.That(before.State, Is.EqualTo(MatteModelDownloadState.Missing));
            Assert.That(started.State, Is.EqualTo(MatteModelDownloadState.Downloading));
            Assert.That(started.BytesTotal, Is.EqualTo(runtimeSize + BackgroundModelComponent.DownloadSize));
            Assert.That((failed.BytesDone, failed.BytesTotal), Is.EqualTo((runtimeSize, started.BytesTotal)).Using<(long Done, long Total)>(
                (actual, expected) => actual.Done >= expected.Done && actual.Total == expected.Total), "What is installed counts as done.");
            Assert.That(failed.Failure?.Kind, Is.EqualTo(RuntimeComponentFailureKind.Damaged));
            Assert.That(again.State, Is.EqualTo(MatteModelDownloadState.Failed));
            Assert.That(server.Requests, Has.Length.EqualTo(requests), "Only the user tries again.");
        });

        models.Download(MatteModelNames.BiRefNet, isAskedFor: true);
        await WaitForAsync(models, download => download.State == MatteModelDownloadState.Failed && server.Requests.Length > requests);
    }

    // It runs on another thread, and says so itself only a moment later. An analysis that looks meanwhile would take it for canceled.
    [Test]
    public async Task A_download_is_told_from_the_moment_in_which_it_starts()
    {
        var never = new TaskCompletionSource<HttpResponseMessage>();
        var server = new FakeServer((_, token) => never.Task.WaitAsync(token));
        using MatteModels models = Models(server);
        var states = new List<MatteModelDownloadState>();

        for (int i = 0; i < 20; i++)
        {
            models.Download(MatteModelNames.BiRefNet, isAskedFor: true);
            states.Add(models.GetDownload(MatteModelNames.BiRefNet).State);
            models.CancelDownload(MatteModelNames.BiRefNet);
            await WaitForAsync(models, download => download.State == MatteModelDownloadState.Missing);
        }

        Assert.That(states, Is.All.EqualTo(MatteModelDownloadState.Downloading));
    }

    [Test]
    public async Task A_download_that_the_user_canceled_waits_to_be_asked_for()
    {
        // It never answers. What it has for the model would be the wrong file, which can fail before it is canceled.
        var never = new TaskCompletionSource<HttpResponseMessage>();
        var server = new FakeServer((_, token) => never.Task.WaitAsync(token));
        using MatteModels models = Models(server);
        models.Download(MatteModelNames.BiRefNet, isAskedFor: false);

        models.CancelDownload(MatteModelNames.BiRefNet);
        await WaitForAsync(models, download => download.State == MatteModelDownloadState.Missing);
        MatteModelDownload byItself = models.Download(MatteModelNames.BiRefNet, isAskedFor: false);
        MatteModelDownload asked = models.Download(MatteModelNames.BiRefNet, isAskedFor: true);

        Assert.That((byItself.State, asked.State), Is.EqualTo((MatteModelDownloadState.Missing, MatteModelDownloadState.Downloading)));

        models.CancelDownload(MatteModelNames.BiRefNet);
        await WaitForAsync(models, download => download.State == MatteModelDownloadState.Missing);
    }

    [Test]
    public async Task What_is_installed_has_nothing_to_download()
    {
        FakeServer server = Server();
        PutOld(ModelFolder, "1", BackgroundModelComponent.FileName, days: 0);
        using MatteModels models = Models(server);

        models.Download(MatteModelNames.BiRefNet, isAskedFor: true);
        await WaitForAsync(models, download => download.State == MatteModelDownloadState.Ready);

        Assert.Multiple(() =>
        {
            Assert.That(server.Requests, Is.EqualTo(new[] { LibraryUrl, PluginUrl }), "The model was there.");
            Assert.That(models.Download(MatteModelNames.BiRefNet, isAskedFor: true), Is.EqualTo(MatteModelDownload.Ready));
            Assert.That(models.GetDownload(MatteModelNames.Vision), Is.EqualTo(MatteModelDownload.Ready));
        });
    }

    [Test]
    public void A_render_is_told_when_the_model_cannot_be_installed()
    {
        var server = new FakeServer(_ => FakeServer.Ok("something else"u8.ToArray()));
        using var models = new MatteModels(Manager(server), _home, Runtime(), new BackgroundModelComponent(_home));
        models.Register();

        Assert.That(() => models.Get(MatteModelNames.BiRefNet, _timeout.Token), Throws.TypeOf<BackgroundMatteException>().With.Message.StartsWith("ONNX Runtime could not be installed. "));
    }

    [Test]
    public void The_tracker_is_there_only_with_all_of_its_files()
    {
        var component = new SubjectTrackerComponent(_home);
        string folder = PutOld(Path.Combine(HomeLayout.GetPath(_home, HomeLayout.MattingModels), "edgetam"), "1", EdgeTamModel.EncoderFile, days: 0);
        File.WriteAllText(Path.Combine(folder, EdgeTamModel.ClickFile), "x");
        File.WriteAllText(Path.Combine(folder, EdgeTamModel.RememberFile), "x");
        string? withThree = component.InstalledDirectory;
        File.WriteAllText(Path.Combine(folder, EdgeTamModel.FollowFile), "x");

        Assert.That((withThree, component.InstalledDirectory), Is.EqualTo(((string?)null, folder)));
    }

    [Test]
    public void Picked_subjects_need_the_runtime_their_matte_model_and_the_tracker()
    {
        using var models = new MatteModels(
            Manager(Server()), _home, Runtime(), new BackgroundModelComponent(_home), new SubjectTrackerComponent(_home));
        models.Register();
        long runtimeSize = _library.Length + _plugin.Length;

        Assert.Multiple(() =>
        {
            Assert.That(models.HasTracker, Is.True);
            Assert.That(models.GetDownload(MatteModelNames.WithTracker(MatteModelNames.BiRefNet)).BytesTotal,
                Is.EqualTo(runtimeSize + BackgroundModelComponent.DownloadSize + SubjectTrackerComponent.DownloadSize));
        });
    }

    // Nothing that Beutl installs would change which one is used then.
    [Test]
    public async Task A_model_in_a_folder_that_the_user_names_is_not_ours_to_install()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_home, "own")).FullName;
        File.WriteAllText(Path.Combine(folder, BackgroundModelComponent.FileName), "x");
        Environment.SetEnvironmentVariable(BackgroundModelComponent.OverrideVariable, folder);

        RuntimeComponentInfo? found = await new BackgroundModelComponent(_home).FindInstalledAsync(_timeout.Token);

        Assert.That((found?.Origin, found?.CanInstall, found?.Directory),
            Is.EqualTo(((RuntimeComponentOrigin?)RuntimeComponentOrigin.External, (bool?)false, folder)));
    }

    private string RuntimeFolder => HomeLayout.GetPath(_home, HomeLayout.OnnxRuntime);

    private string ModelFolder => Path.Combine(HomeLayout.GetPath(_home, HomeLayout.MattingModels), "birefnet");

    private FakeServer Server()
        => new(request => FakeServer.Ok(request.RequestUri!.AbsoluteUri == LibraryUrl ? _library : _plugin));

    private OnnxRuntimeComponent Runtime() => new(_home, new OnnxRuntimeDistribution("1.2.3", "test",
    [
        new(LibraryUrl, ".zip", _library.Length, Convert.ToHexStringLower(SHA256.HashData(_library)),
            ("package/lib/the-library", OnnxRuntimeLibrary.LibraryName), ("package/LICENSE", "LICENSE")),
        new(PluginUrl, ".zip", _plugin.Length, Convert.ToHexStringLower(SHA256.HashData(_plugin)), ("plugin/the-plugin", "plugin")),
    ]));

    private RuntimeComponentManager Manager(FakeServer server)
    {
        var manager = new RuntimeComponentManager(_home, () => server);
        _managers.Add(manager);
        return manager;
    }

    private MatteModels Models(FakeServer server)
    {
        var models = new MatteModels(Manager(server), _home, Runtime(), new BackgroundModelComponent(_home));
        models.Register();
        return models;
    }

    private async Task<MatteModelDownload> WaitForAsync(MatteModels models, Func<MatteModelDownload, bool> condition)
    {
        using var changed = new SemaphoreSlim(0);
        Action release = () => changed.Release();
        models.DownloadChanged += release;
        try
        {
            while (true)
            {
                MatteModelDownload now = models.GetDownload(MatteModelNames.BiRefNet);
                if (condition(now))
                    return now;
                await changed.WaitAsync(_timeout.Token);
            }
        }
        finally
        {
            models.DownloadChanged -= release;
        }
    }

    private static string PutOld(string parent, string version, string marker, int days)
    {
        string folder = Directory.CreateDirectory(Path.Combine(parent, version)).FullName;
        string file = Path.Combine(folder, marker);
        File.WriteAllText(file, "x");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-days));
        return folder;
    }

    private static byte[] CreateArchive(params (string Name, string Text)[] files)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach ((string name, string text) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        }

        return stream.ToArray();
    }
}
