using Avalonia.Headless.NUnit;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Extensibility;
using Beutl.Services;
using Beutl.ViewModels.ExtensionsPages;
using Microsoft.Extensions.Logging.Abstractions;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Beutl.HeadlessUITests;

// An update must not remove the installed version before the new one is in place (#2833).
[TestFixture, NonParallelizable]
public class PackageUpdateOrderTests
{
    private string _name = null!;
    private PackageIdentity _oldId = null!;
    private PackageIdentity _newId = null!;
    private AppRootFileBackup _registration = null!;
    private AppRootFileBackup _queue = null!;
    private readonly List<string> _directories = [];

    private string Materials => Path.Combine(BeutlEnvironment.GetMaterialsDirectoryPath(), _name);

    private string Templates => Path.Combine(BeutlEnvironment.GetTemplatesDirectoryPath(), _name);

    private readonly List<string> _cleanup = [];

    [SetUp]
    public void SetUp()
    {
        _name = "UpdateOrder." + Guid.NewGuid().ToString("N");
        _oldId = new PackageIdentity(_name, NuGetVersion.Parse("1.0.0"));
        _newId = new PackageIdentity(_name, NuGetVersion.Parse("2.0.0"));
        _registration = new AppRootFileBackup("installedPackages.json");
        // A queued update would reach every later queue and the shell's hand-off.
        _queue = new AppRootFileBackup("packageChanges.json");
        _directories.AddRange([Materials, Templates]);
    }

    [TearDown]
    public void TearDown()
    {
        foreach (string directory in _directories.Where(Directory.Exists))
            Directory.Delete(directory, true);
        _directories.Clear();
        TestPackages.Delete(_cleanup);
        _registration.Dispose();
        _queue.Dispose();
    }

    [AvaloniaTest]
    public async Task FailedDownload_KeepsTheInstalledDataPackage()
    {
        await TestReset.ResetShellAsync();
        using var http = new HttpClient();
        await using var app = new BeutlApiApplication(
            http,
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig
        );
        var operation = new PackageOperationHandler(
            app,
            new EditorService(
                new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
                TestShell.MainViewModel.AppServices,
                TestShell.Sessions
            ),
            new ProjectService(
                TestShell.Configuration.ViewConfig,
                TestShell.FontManager,
                TestShell.Notifications,
                TestShell.Sessions
            )
        );
        string oldDirectory = InstallOldVersion(app);

        await operation.UpdateOrQueueAsync(
            _name,
            _newId,
            _ => throw new HttpRequestException("The download failed."),
            NullLogger.Instance,
            CancellationToken.None
        );

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(Path.Combine(Materials, "item.txt")), Is.EqualTo("1.0.0"));
            Assert.That(File.ReadAllText(Path.Combine(Templates, "item.txt")), Is.EqualTo("1.0.0"));
            Assert.That(app.GetResource<InstalledPackageRepository>().ExistsPackage(_oldId), Is.True);
            Assert.That(Directory.Exists(oldDirectory), Is.True);
            // The update is still retried by PackageTools.UI at shutdown, as before.
            Assert.That(app.GetResource<PackageChangesQueue>().GetInstalls(), Does.Contain(_newId));
        });
    }

    [AvaloniaTest]
    public async Task CanceledDownload_KeepsTheInstalledDataPackageWithoutQueueing()
    {
        await TestReset.ResetShellAsync();
        using var http = new HttpClient();
        await using var app = new BeutlApiApplication(
            http,
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig
        );
        var operation = new PackageOperationHandler(
            app,
            new EditorService(
                new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
                TestShell.MainViewModel.AppServices,
                TestShell.Sessions
            ),
            new ProjectService(
                TestShell.Configuration.ViewConfig,
                TestShell.FontManager,
                TestShell.Notifications,
                TestShell.Sessions
            )
        );
        string oldDirectory = InstallOldVersion(app);
        using var cancellation = new CancellationTokenSource();

        await Assert.CatchAsync<OperationCanceledException>(() =>
            operation.UpdateOrQueueAsync(
                _name,
                _newId,
                token =>
                {
                    cancellation.Cancel();
                    token.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                },
                NullLogger.Instance,
                cancellation.Token
            )
        );

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(Path.Combine(Materials, "item.txt")), Is.EqualTo("1.0.0"));
            Assert.That(app.GetResource<InstalledPackageRepository>().ExistsPackage(_oldId), Is.True);
            Assert.That(Directory.Exists(oldDirectory), Is.True);
            Assert.That(app.GetResource<PackageChangesQueue>().GetInstalls(), Does.Not.Contain(_newId));
        });
    }

    // The update unloads the old version first, and it stays installed, so a failed update must not leave it unloaded.
    [AvaloniaTest]
    public async Task FailedDownload_LoadsTheOldVersionAgain()
    {
        await TestReset.ResetShellAsync();
        using var http = new HttpClient();
        await using var app = new BeutlApiApplication(
            http,
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig
        );
        var operation = new PackageOperationHandler(
            app,
            new EditorService(
                new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
                TestShell.MainViewModel.AppServices,
                TestShell.Sessions
            ),
            new ProjectService(
                TestShell.Configuration.ViewConfig,
                TestShell.FontManager,
                TestShell.Notifications,
                TestShell.Sessions
            )
        );
        PackageManager manager = LoadOldExtension(app);

        await operation.UpdateOrQueueAsync(
            _name,
            _newId,
            _ => throw new HttpRequestException("The download failed."),
            NullLogger.Instance,
            CancellationToken.None
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                manager.FindLoadedPackage(_name).Select(package => package.Version),
                Is.EqualTo(new[] { "1.0.0" })
            );
            Assert.That(app.GetResource<PackageChangesQueue>().GetInstalls(), Does.Contain(_newId));
        });
    }

    [AvaloniaTest]
    public async Task CanceledDownload_LoadsTheOldVersionAgain()
    {
        await TestReset.ResetShellAsync();
        using var http = new HttpClient();
        await using var app = new BeutlApiApplication(
            http,
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig
        );
        var operation = new PackageOperationHandler(
            app,
            new EditorService(
                new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
                TestShell.MainViewModel.AppServices,
                TestShell.Sessions
            ),
            new ProjectService(
                TestShell.Configuration.ViewConfig,
                TestShell.FontManager,
                TestShell.Notifications,
                TestShell.Sessions
            )
        );
        PackageManager manager = LoadOldExtension(app);
        using var cancellation = new CancellationTokenSource();

        await Assert.CatchAsync<OperationCanceledException>(() =>
            operation.UpdateOrQueueAsync(
                _name,
                _newId,
                token =>
                {
                    cancellation.Cancel();
                    token.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                },
                NullLogger.Instance,
                cancellation.Token
            )
        );

        Assert.That(manager.FindLoadedPackage(_name).Select(package => package.Version), Is.EqualTo(new[] { "1.0.0" }));
    }

    // The package stays registered, quarantined until the next launch, so loading it again would run a second copy.
    [AvaloniaTest]
    public async Task UnloadThatFails_DoesNotLoadACopyOfThePackage()
    {
        await TestReset.ResetShellAsync();
        using var http = new HttpClient();
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        await using var app = new BeutlApiApplication(
            http,
            provider,
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig
        );
        var operation = new PackageOperationHandler(
            app,
            new EditorService(
                new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
                TestShell.MainViewModel.AppServices,
                TestShell.Sessions
            ),
            new ProjectService(
                TestShell.Configuration.ViewConfig,
                TestShell.FontManager,
                TestShell.Notifications,
                TestShell.Sessions
            )
        );
        LocalPackage old = TestPackages.CreateExtracted(_oldId, data: false, loadable: true, cleanup: _cleanup);
        app.GetResource<InstalledPackageRepository>().UpgradePackagesAndDeferNotifications(_oldId)();
        var manager = app.GetResource<PackageManager>();
        manager.LoadExtensionsAndRegister(
            activity: null,
            old,
            assemblies: [],
            loadContext: null,
            [typeof(FaultedDrainExtension)]
        );
        ExtensionRegistrationLifetimes.Retire(provider.GetExtensions<FaultedDrainExtension>().Single(), () =>
            new ValueTask(Task.FromException(new InvalidOperationException("The drain failed.")))
        );

        await operation.UpdateOrQueueAsync(
            _name,
            _newId,
            _ => Task.CompletedTask,
            NullLogger.Instance,
            CancellationToken.None
        );

        Assert.Multiple(() =>
        {
            Assert.That(manager.FindLoadedPackage(_name), Is.EqualTo(new[] { old }));
            Assert.That(app.GetResource<PackageChangesQueue>().GetInstalls(), Does.Contain(_newId));
        });
    }

    [AvaloniaTest]
    public async Task SuccessfulUpdate_RemovesTheOldVersionAfterTheNewOneIsInPlace()
    {
        await TestReset.ResetShellAsync();
        using var http = new HttpClient();
        await using var app = new BeutlApiApplication(
            http,
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig
        );
        var operation = new PackageOperationHandler(
            app,
            new EditorService(
                new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
                TestShell.MainViewModel.AppServices,
                TestShell.Sessions
            ),
            new ProjectService(
                TestShell.Configuration.ViewConfig,
                TestShell.FontManager,
                TestShell.Notifications,
                TestShell.Sessions
            )
        );
        var repository = app.GetResource<InstalledPackageRepository>();
        string oldDirectory = InstallOldVersion(app);
        string newDirectory = CreatePackage(_newId);
        bool oldVersionPresentDuringActivation = false;

        await operation.UpdateOrQueueAsync(
            _name,
            _newId,
            token =>
            {
                oldVersionPresentDuringActivation = Directory.Exists(oldDirectory) && repository.ExistsPackage(_oldId);
                return operation.ActivateInstalledPackageAsync(_newId, token);
            },
            NullLogger.Instance,
            CancellationToken.None
        );

        Assert.Multiple(() =>
        {
            Assert.That(oldVersionPresentDuringActivation, Is.True);
            Assert.That(File.ReadAllText(Path.Combine(Materials, "item.txt")), Is.EqualTo("2.0.0"));
            Assert.That(File.ReadAllText(Path.Combine(Templates, "item.txt")), Is.EqualTo("2.0.0"));
            Assert.That(repository.ExistsPackage(_newId), Is.True);
            Assert.That(repository.ExistsPackage(_oldId), Is.False);
            Assert.That(Directory.Exists(newDirectory), Is.True);
            Assert.That(Directory.Exists(oldDirectory), Is.False);
            Assert.That(app.GetResource<PackageChangesQueue>().GetInstalls(), Does.Not.Contain(_newId));
        });
    }

    [Export]
    private sealed class FaultedDrainExtension : McpToolExtension
    {
        public override IReadOnlyList<McpToolDefinition> Tools => [];

        public override ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private PackageManager LoadOldExtension(BeutlApiApplication app)
    {
        LocalPackage old = TestPackages.CreateExtracted(_oldId, data: false, loadable: true, cleanup: _cleanup);
        app.GetResource<InstalledPackageRepository>().UpgradePackagesAndDeferNotifications(_oldId)();
        var manager = app.GetResource<PackageManager>();
        manager.Load(old);
        return manager;
    }

    // Registers version 1.0.0 and publishes its materials and templates.
    private string InstallOldVersion(BeutlApiApplication app)
    {
        string directory = CreatePackage(_oldId);
        app.GetResource<InstalledPackageRepository>().UpgradePackagesAndDeferNotifications(_oldId)();
        app.GetResource<PackageInstaller>()
            .InstallDataPackage(
                new LocalPackage
                {
                    Name = _name,
                    Version = "1.0.0",
                    Tags = [PackageKinds.MaterialTag, PackageKinds.TemplateTag],
                    InstalledPath = directory,
                }
            );
        return directory;
    }

    // An extracted material and template package whose payload files contain its version.
    private string CreatePackage(PackageIdentity identity) =>
        TestPackages.CreateExtracted(identity, data: true, cleanup: _directories).InstalledPath!;
}
