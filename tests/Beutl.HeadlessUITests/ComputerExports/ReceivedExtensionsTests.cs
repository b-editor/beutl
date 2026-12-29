using System.Net;
using Avalonia.Headless.NUnit;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Services.ComputerExports;
using Beutl.Testing.Headless;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Beutl.HeadlessUITests.ComputerExports;

// The package of an extension that another computer has sent is installed in the home of the tests.
[TestFixture, NonParallelizable]
public sealed class ReceivedExtensionsTests
{
    private readonly List<string> _cleanup = [];
    private AppRootFileBackup _config = null!;
    private AppRootFileBackup _registry = null!;
    private AppRootFileBackup _changes = null!;
    private string _folder = null!;
    private BeutlApiApplication _app = null!;
    private NotificationCapture _notifications = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Directory.CreateTempSubdirectory("beutl-received-extensions-").FullName;
        _cleanup.Add(_folder);
        _config = new AppRootFileBackup("nuget.config");
        _registry = new AppRootFileBackup("installedPackages.json");
        _changes = new AppRootFileBackup("packageChanges.json");
        File.Delete(_changes.Path);
        Directory.CreateDirectory(Helper.LocalSourcePath);
        File.WriteAllText(_config.Path,
            """<configuration><packageSources><clear /><add key="Beutl Local Packages" value="packageSource" /></packageSources></configuration>""");
        _notifications = new NotificationCapture();
        _app = new BeutlApiApplication(new HttpClient(new NoServer()), new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _app.DisposeAsync();
        _notifications.Dispose();
        TestPackages.Delete(_cleanup);
        _changes.Dispose();
        _registry.Dispose();
        _config.Dispose();
    }

    [AvaloniaTest]
    public async Task An_extension_can_be_used_at_once_and_be_sent_on()
    {
        PackageIdentity package = NewPackage();
        byte[] archive = TestPackages.CreateExtensionNupkg(package, TestPackages.Compile(_folder, "SentCaptions", "namespace SentCaptions; public class Caption;"));
        string type = "[SentCaptions]:Caption";
        var manager = _app.GetResource<PackageManager>();
        var services = new ComputerExportServices(
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.FontManager, TestShell.Decoders, components: null, _ => null!, manager);
        Assert.That(TypeFormat.ToType(type), Is.Null);

        Assert.That(await InstallAsync(archive), Is.EqualTo(new RemoteComputerExportInstallResult(RemoteComputerExportInstallState.Installed)));

        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(TypeFormat.ToType(type), Is.Not.Null);
                Assert.That(Told(ExtensionsStrings.PackageInstaller_Installed, package), Is.EqualTo(1));
                PackagedExtension? extension = services.FindExtension(type);
                Assert.That((extension?.Name, extension?.Version), Is.EqualTo((package.Id, "1.2.0")));
                Assert.That(File.ReadAllBytes(extension!.File!), Is.EqualTo(archive));
                Assert.That(services.FindExtension(TypeFormat.ToString(typeof(Scene))), Is.Null);
            }

            // The same again changes nothing.
            Assert.That((await InstallAsync(archive)).State, Is.EqualTo(RemoteComputerExportInstallState.Installed));
            Assert.That(Told(ExtensionsStrings.PackageInstaller_Installed, package), Is.EqualTo(1));

            // Nor does another version, as what is open here may use this one.
            byte[] newer = TestPackages.CreateExtensionNupkg(new PackageIdentity(package.Id, NuGetVersion.Parse("2.0.0")));
            Assert.That(await InstallAsync(newer), Is.EqualTo(new RemoteComputerExportInstallResult(RemoteComputerExportInstallState.OtherVersion, "1.2.0")));
            Assert.That(manager.FindLoadedPackage(package.Id).Single().Version, Is.EqualTo("1.2.0"));

            // It will be gone after the next start, so a start does not help.
            _app.GetResource<PackageChangesQueue>().UninstallQueue(package);
            Assert.That((await InstallAsync(archive)).State, Is.EqualTo(RemoteComputerExportInstallState.Failed));
        }
        finally
        {
            await manager.Unload(manager.FindLoadedPackage(package.Id).Single());
        }
    }

    // As after a crash.
    [AvaloniaTest]
    public async Task A_Beutl_that_was_started_without_extensions_has_it_after_the_next_start()
    {
        PackageIdentity package = NewPackage();
        byte[] archive = TestPackages.CreateExtensionNupkg(package);

        Assert.That((await InstallAsync(archive, isRestricted: true)).State, Is.EqualTo(RemoteComputerExportInstallState.Restart));

        Assert.That(new InstalledPackageRepository().ExistsPackage(package), Is.True);
        Assert.That(_app.GetResource<PackageManager>().FindLoadedPackage(package.Id), Is.Empty);
        Assert.That(Told(ExtensionsStrings.PackageInstaller_ScheduledInstallation, package), Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task One_that_the_next_start_installs_needs_that_start()
    {
        PackageIdentity package = NewPackage();
        _app.GetResource<PackageChangesQueue>().InstallQueue(package);

        Assert.That((await InstallAsync(TestPackages.CreateExtensionNupkg(package))).State, Is.EqualTo(RemoteComputerExportInstallState.Restart));
        Assert.That(new InstalledPackageRepository().ExistsPackage(package), Is.False);
    }

    [AvaloniaTest]
    public async Task A_build_in_the_sideload_folder_is_another_version()
    {
        PackageIdentity package = NewPackage();
        string folder = Path.Combine(Helper.SideLoadsPath, package.Id);
        _cleanup.Add(folder);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, $"{package.Id}.dll"), "");

        Assert.That(await InstallAsync(TestPackages.CreateExtensionNupkg(package)),
            Is.EqualTo(new RemoteComputerExportInstallResult(RemoteComputerExportInstallState.OtherVersion)));
        Assert.That(new InstalledPackageRepository().ExistsPackage(package), Is.False);
    }

    [AvaloniaTest]
    [TestCase("damaged", RemoteComputerExportInstallState.Failed)]
    [TestCase("license", RemoteComputerExportInstallState.Failed)]
    [TestCase("beutl", RemoteComputerExportInstallState.Outdated)]
    public async Task What_cannot_be_installed_leaves_nothing_behind(string problem, RemoteComputerExportInstallState state)
    {
        PackageIdentity package = NewPackage();
        byte[] archive = problem switch
        {
            "damaged" => [1, 2, 3],
            "license" => TestPackages.CreateExtensionNupkg(package, requireLicenseAcceptance: true),
            _ => TestPackages.CreateIncompatibleNupkg(package, _cleanup),
        };

        Assert.That((await InstallAsync(archive)).State, Is.EqualTo(state));
        Assert.That(new InstalledPackageRepository().ExistsPackage(package), Is.False);
        Assert.That(_app.GetResource<PackageManager>().FindLoadedPackage(package.Id), Is.Empty);
    }

    // The contents of files are kept under their hashes, so the file does not say what it is.
    private Task<RemoteComputerExportInstallResult> InstallAsync(byte[] archive, bool isRestricted = false)
    {
        string file = Path.Combine(_folder, Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(file, archive);
        return ReceivedExtensions.InstallAsync(_app, Task.FromResult(isRestricted), _notifications, file).WaitAsync(TestLimits.Hang);
    }

    private int Told(string text, PackageIdentity package)
        => _notifications.All.Count(notification => notification.Message == string.Format(text, package.Id));

    private PackageIdentity NewPackage()
    {
        var package = new PackageIdentity($"Sent.Extension.{Guid.NewGuid():N}", NuGetVersion.Parse("1.2.0"));
        _cleanup.Add(Helper.PackagePathResolver.GetInstallPath(package));
        return package;
    }

    private sealed class NoServer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}
