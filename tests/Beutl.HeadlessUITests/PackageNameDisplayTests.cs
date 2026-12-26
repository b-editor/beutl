using Avalonia.Headless.NUnit;
using Beutl.Api;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Language;
using Beutl.Pages.ExtensionsPages;
using Beutl.Services;
using Beutl.ViewModels;
using Beutl.ViewModels.ExtensionsPages;
using Microsoft.Extensions.Logging.Abstractions;
using NuGet.Packaging.Core;
using NuGet.Versioning;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// The notices about a package name it as the store does, or by the title its author gave it. The ID is in none of them.
[TestFixture, NonParallelizable]
public sealed class PackageNameDisplayTests
{
    private const string Title = "Author's title";

    private readonly List<string> _cleanup = [];
    private AppRootFileBackup _nugetConfig = null!;
    private AppRootFileBackup _registration = null!;
    private AppRootFileBackup _queue = null!;
    private PackageIdentity _oldId = null!;
    private PackageIdentity _newId = null!;

    [SetUp]
    public void SetUp()
    {
        _nugetConfig = new AppRootFileBackup("nuget.config");
        _registration = new AppRootFileBackup("installedPackages.json");
        _queue = new AppRootFileBackup("packageChanges.json");
        // Nothing is looked up outside this home.
        Directory.CreateDirectory(Helper.LocalSourcePath);
        File.WriteAllText(
            _nugetConfig.Path,
            $"<configuration><packageSources><clear /><add key=\"Local\" value=\"{Helper.LocalSourcePath}\" /></packageSources></configuration>"
        );
        _oldId = new PackageIdentity($"NameDisplay.{Guid.NewGuid():N}", NuGetVersion.Parse("1.0.0"));
        _newId = new PackageIdentity(_oldId.Id, NuGetVersion.Parse("2.0.0"));
        _cleanup.Add(Helper.PackagePathResolver.GetInstallPath(_newId));
        _cleanup.Add(Helper.GetNupkgFilePath(_newId.Id, "2.0.0"));
    }

    [TearDown]
    public void TearDown()
    {
        TestPackages.Delete(_cleanup);
        _nugetConfig.Dispose();
        _registration.Dispose();
        _queue.Dispose();
    }

    [AvaloniaTest]
    public async Task Notices_about_a_store_package_use_the_stores_name()
    {
        await TestReset.ResetShellAsync();
        using var store = new ServedPackage(_newId, TestPackages.CreateExtensionNupkg(_newId));
        using var http = new HttpClient(store, disposeHandler: false);
        await using BeutlApiApplication app = CreateApp(http, store);
        var operation = new PackageOperationHandler(app, TestShell.Editor, TestShell.Project);
        Release release = TestStore.CreateRelease(app, "2.0.0", fileId: "archive", name: _newId.Id);
        Release releaseWithoutFile = TestStore.CreateRelease(app, "2.0.0", name: _newId.Id);
        using var notifications = new NotificationCapture(TestShell.Notifications);

        await operation.InstallOrQueueAsync(releaseWithoutFile, _newId, NullLogger.Instance, CancellationToken.None);
        await operation.UpdateOrQueueAsync(
            _newId.Id,
            _newId,
            _ => throw new HttpRequestException("The download failed."),
            NullLogger.Instance,
            CancellationToken.None
        );
        operation.Cancel(_newId.Id);
        await operation.InstallOrQueueAsync(release, _newId, NullLogger.Instance, CancellationToken.None);
        await operation.UpdateOrQueueAsync(
            _newId.Id,
            _newId,
            _ => Task.CompletedTask,
            NullLogger.Instance,
            CancellationToken.None
        );
        await operation.UninstallOrQueueAsync(
            _newId.Id,
            new ReactivePropertySlim<bool>(),
            new ReactivePropertySlim<string?>(),
            null,
            NullLogger.Instance,
            CancellationToken.None
        );

        Assert.That(
            notifications.All.Select(notification => notification.Message),
            Is.EqualTo(
                new[]
                {
                    string.Format(
                        ExtensionsStrings.PackageInstaller_ScheduledInstallation,
                        TestStore.PackageDisplayName
                    ),
                    string.Format(ExtensionsStrings.PackageInstaller_ScheduledUpdate, TestStore.PackageDisplayName),
                    string.Format(ExtensionsStrings.PackageInstaller_Installed, TestStore.PackageDisplayName),
                    string.Format(ExtensionsStrings.PackageInstaller_Updated, TestStore.PackageDisplayName),
                    string.Format(ExtensionsStrings.PackageInstaller_Uninstalled, TestStore.PackageDisplayName),
                }
            )
        );
    }

    [AvaloniaTest]
    public async Task The_notice_that_no_release_fits_this_Beutl_uses_the_stores_name()
    {
        await TestReset.ResetShellAsync();
        using var store = new StoreHandler(
            TestStore.CreatePackageResponse(_newId.Id),
            TestStore.CreateReleaseResponse("2.0.0", targetVersion: $"({BeutlApplication.Version},)")
        );
        using var http = new HttpClient(store, disposeHandler: false);
        await using BeutlApiApplication app = CreateApp(http, store);
        Package package = await app.GetResource<DiscoverService>().GetPackage(_newId.Id, CancellationToken.None);
        MainViewModel main = TestShell.MainViewModel;
        using var row = new RemoteUserPackageViewModel(package, app, main.EditorService, main.ProjectService);
        using var notifications = new NotificationCapture(TestShell.Notifications);

        await row.Install.ExecuteAsync();

        Notification notice = notifications.Single();
        Assert.Multiple(() =>
        {
            Assert.That(notice.Title, Is.EqualTo(TestStore.PackageDisplayName));
            Assert.That(
                notice.Message,
                Is.EqualTo(ExtensionsStrings.This_extension_does_not_support_your_Beutl_version)
            );
        });
    }

    // The store does not know these, so the nuspec is what tells their name.
    [AvaloniaTest]
    public async Task Notices_about_a_local_extension_use_its_title()
    {
        await TestReset.ResetShellAsync();
        using var http = new HttpClient();
        await using var app = new BeutlApiApplication(
            http,
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig
        );
        MainViewModel main = TestShell.MainViewModel;
        PackageIdentity source = TestPackages.CreateNupkg("NameDisplay", "1.0.0", _cleanup);
        LocalPackage listed = app.GetResource<PackageManager>()
            .GetLocalSourcePackages()
            .Single(package => package.Name == source.Id);
        using var listedRow = new LocalUserPackageViewModel(listed, app, main.EditorService, main.ProjectService);
        LocalPackage installed = TestPackages.CreateExtracted(_oldId, data: false, cleanup: _cleanup, title: Title);
        app.GetResource<InstalledPackageRepository>().UpgradePackagesAndDeferNotifications(_oldId)();
        using var installedRow = new LocalUserPackageViewModel(installed, app, main.EditorService, main.ProjectService);
        using var notifications = new NotificationCapture(TestShell.Notifications);

        // No hash is known for the file, so its install waits for the next launch.
        await listedRow.Install.ExecuteAsync();
        await installedRow.Uninstall.ExecuteAsync();

        Assert.That(
            notifications.All.Select(notification => notification.Message),
            Is.EqualTo(
                new[]
                {
                    string.Format(ExtensionsStrings.PackageInstaller_ScheduledInstallation, "Local package test"),
                    string.Format(ExtensionsStrings.PackageInstaller_Uninstalled, Title),
                }
            )
        );
    }

    // It is needed for the command line tool, and the store has no page that tells it.
    [AvaloniaTest]
    public async Task The_details_of_a_local_package_tell_its_ID_only_at_the_end()
    {
        await TestReset.ResetShellAsync();
        await using var clients = new StoreClients();
        MainViewModel main = TestShell.MainViewModel;
        var package = new LocalPackage
        {
            Name = _oldId.Id,
            DisplayName = Title,
            Version = "1.0.0",
        };
        using var row = new LocalUserPackageViewModel(package, clients.App, main.EditorService, main.ProjectService);

        string[] lines = ((string)LibraryPage.CreateLocalPackageDialog(row).Content!).Split('\n');

        Assert.Multiple(() =>
        {
            Assert.That(
                lines[0],
                Is.EqualTo(string.Format(ExtensionsStrings.Could_not_find_a_package_from_remote, Title))
            );
            Assert.That(lines.Where(line => line.Contains(_oldId.Id)), Is.EqualTo(new[] { lines[^1] }));
        });
    }

    private static BeutlApiApplication CreateApp(HttpClient http, HttpMessageHandler store) =>
        new(
            http,
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig,
            () => new HttpClient(store, disposeHandler: false)
        );
}
