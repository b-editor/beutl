using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Services;
using Beutl.Services.StartupTasks;
using Beutl.Testing.Headless;
using Beutl.ViewModels.ExtensionsPages;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class AutomaticExtensionUpdateTests
{
    [Test]
    public async Task Update_checks_use_the_release_for_the_requested_Beutl_version()
    {
        var installed = new PackageIdentity("TargetedExtension", new NuGetVersion(1, 0, 0));
        var future = new NuGetVersion(99, 0, 0);
        using var store = new StoreHandler(TestStore.CreatePackageResponse(installed.Id),
            TestStore.CreateReleaseResponse("4.0.0", targetVersion: $"[{future}]"),
            TestStore.CreateReleaseResponse("3.0.0", fileId: "future", targetVersion: $"[{future}]"),
            TestStore.CreateReleaseResponse("2.0.0", fileId: "current", targetVersion: $"[{BeutlApplication.Version}]"),
            TestStore.CreateReleaseResponse("1.0.0"));
        using var http = new HttpClient(store, false);
        await using var app = new BeutlApiApplication(http, new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig);
        var manager = app.GetResource<PackageManager>();

        var manual = (await manager.CheckUpdatesForHost(null, default, [installed])).Single();
        Assert.That(manual.NewVersion.Version.Value, Is.EqualTo("2.0.0"));
        var automatic = (await manager.CheckUpdatesForHost(future, default, [installed])).Single();
        Assert.That(automatic.NewVersion.Version.Value, Is.EqualTo("3.0.0"));
    }

    [AvaloniaTest]
    [TestCase(ExtensionUpdateMode.WithAppUpdate, true, true)]
    [TestCase(ExtensionUpdateMode.Always, false, true)]
    [TestCase(ExtensionUpdateMode.WithAppUpdate, true, false)]
    public async Task Verified_update_is_applied_on_the_matching_launch(ExtensionUpdateMode mode, bool appUpdate, bool compatible)
    {
        using var notifications = new NotificationCapture(TestShell.Notifications);
        using var registration = new AppRootFileBackup("installedPackages.json");
        using var queue = new AppRootFileBackup("packageChanges.json");
        var setting = TestShell.Configuration.UpdateConfig.ExtensionUpdates;
        ExtensionUpdateMode previous = setting.Value;
        var installed = new PackageIdentity($"AutoUpdate.{Guid.NewGuid():N}", NuGetVersion.Parse("1.0.0"));
        var candidate = new PackageIdentity(installed.Id, NuGetVersion.Parse("2.0.0"));
        NuGetVersion host = NuGetVersion.Parse(BeutlApplication.Version);
        var cleanup = new List<string>
        {
            Helper.PackagePathResolver.GetInstallPath(candidate),
            Path.Combine(HomeLayout.GetPath(Helper.AppRoot, HomeLayout.ExtensionUpdates), installed.Id.ToLowerInvariant())
        };
        using var store = new UpdateStore(candidate, compatible
            ? TestPackages.CreateExtensionNupkg(candidate) : TestPackages.CreateIncompatibleNupkg(candidate, cleanup));
        using var http = new HttpClient(store, disposeHandler: false);
        try
        {
            setting.Value = mode;
            await using (var app = new BeutlApiApplication(http, new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig, () => new HttpClient(store, false), services: TestShell.MainViewModel.AppServices))
            {
                var manager = app.GetResource<PackageManager>();
                var local = TestPackages.CreateExtracted(installed, false, loadable: true, cleanup);
                var repository = app.GetResource<InstalledPackageRepository>();
                repository.UpgradePackagesAndDeferNotifications(installed)();
                // The user's own update of an extension in use is queued for the package tools, which may not get to it.
                app.GetResource<PackageChangesQueue>().InstallQueue(candidate);
                if (appUpdate)
                {
                    manager.Load(local);
                    Assert.That((await manager.StageExtensionUpdatesAsync(host, false, default)).Staged, Is.Zero);
                    Assert.That((await manager.StageExtensionUpdatesAsync(host, true, default)).Staged, Is.EqualTo(1));
                }
                else
                {
                    setting.Value = ExtensionUpdateMode.NotifyOnly;
                    var startup = new Startup(app, new ProjectService(TestShell.Configuration.ViewConfig, TestShell.FontManager, TestShell.Notifications, TestShell.Sessions), new EditorService(app.GetResource<ExtensionProvider>(), TestShell.MainViewModel.AppServices, TestShell.Sessions));
                    await startup.WaitAll().WaitAsync(TestLimits.Hang);
                    Assert.That(store.Downloads, Is.Zero);
                    setting.Value = ExtensionUpdateMode.Always;
                    await HeadlessTestHelpers.WaitUntilAsync(() => PackageInstaller.FindStagedExtensionUpdate(installed, host, true) != null);
                }
                Assert.That((await manager.StageExtensionUpdatesAsync(host, appUpdate, default)).Staged, Is.EqualTo(1));
                Assert.That(store.Downloads, Is.EqualTo(1));
                Assert.That(repository.ExistsPackage(installed), Is.True);
                Assert.That(manager.FindLoadedPackage(installed.Id).Single().Version, Is.EqualTo("1.0.0"));
            }

            // The store can be offline on the next launch.
            using var offline = new HttpClient(new StoreHandler(TestStore.CreatePackageResponse(installed.Id)));
            await using var restarted = new BeutlApiApplication(offline, new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig, TestShell.MainViewModel.AppServices);
            var editor = new EditorService(restarted.GetResource<ExtensionProvider>(), TestShell.MainViewModel.AppServices, TestShell.Sessions);
            var projects = new ProjectService(TestShell.Configuration.ViewConfig, TestShell.FontManager, TestShell.Notifications, TestShell.Sessions);
            var handler = new PackageOperationHandler(restarted, editor, projects);
            Task<bool> Apply(NuGetVersion target) => handler.TryApplyStagedExtensionUpdateAsync(installed, target, () => Task.CompletedTask);
            Assert.That(await Apply(NuGetVersion.Parse("9.0.0")), Is.False);
            setting.Value = ExtensionUpdateMode.NotifyOnly;
            Assert.That(await Apply(host), Is.False);
            if (!appUpdate)
            {
                setting.Value = ExtensionUpdateMode.WithAppUpdate;
                Assert.That(await Apply(host), Is.False);
            }
            setting.Value = mode;
            handler.Queue.UninstallQueue(installed);
            Assert.That(await Apply(host), Is.False);
            handler.Queue.Cancel(installed.Id);
            handler.Queue.InstallQueue(candidate);
            var updateNotices = notifications.All.Where(n => n.Title == ExtensionsStrings.AutomaticExtensionUpdateCompleted);
            Assert.That(updateNotices, Is.Empty);

            var restartedStartup = new Startup(restarted, projects, editor);
            await restartedStartup.WaitAll().WaitAsync(TestLimits.Hang);
            Assert.That(restartedStartup.GetTask<LoadInstalledExtensionTask>().Failures, Is.Empty);
            Assert.That(handler.InstalledPackageRepository.ExistsPackage(candidate), Is.EqualTo(compatible));
            Assert.That(handler.InstalledPackageRepository.ExistsPackage(installed), Is.EqualTo(!compatible));
            var restartedManager = restarted.GetResource<PackageManager>();
            Assert.That(restartedManager.FindLoadedPackage(installed.Id).Single().Version, Is.EqualTo(compatible ? "2.0.0" : "1.0.0"));
            Assert.That(PackageInstaller.FindStagedExtensionUpdate(installed, host, true), Is.Null);
            Assert.That(handler.Queue.GetInstalls(), Does.Not.Contain(candidate), "The package tools would install it on the way out.");
            if (!compatible)
            {
                Assert.That(await Apply(host), Is.False);
                Assert.That((await restartedManager.StageExtensionUpdatesAsync(host, true, default)).Staged, Is.Zero);
                using var nextHttp = new HttpClient(store, false);
                await using var next = new BeutlApiApplication(nextHttp, new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig, () => new HttpClient(store, false));
                var release = TestStore.CreateRelease(next, "2.0.0", fileId: "archive", name: installed.Id);
                var installer = next.GetResource<PackageInstaller>();
                Assert.That(await installer.StageExtensionUpdateAsync(installed, release, host, false, default), Is.EqualTo(ExtensionUpdateStageResult.Skipped));
                Assert.That(store.Downloads, Is.EqualTo(1));
                Assert.That(await installer.StageExtensionUpdateAsync(installed, release, new NuGetVersion(99, 0, 0), true, default), Is.EqualTo(ExtensionUpdateStageResult.Ready));
            }

            string[] expectedMessages = compatible ? [string.Empty] : [];
            Assert.That(updateNotices.Select(n => n.Message), Is.EqualTo(expectedMessages));
            // The update that could not be applied is named as in the store, and its report is the short one.
            Notification[] failures = [.. notifications.All.Where(n => n.Title == string.Format(ExtensionsStrings.PackageNotUpdated, TestStore.PackageDisplayName))];
            Assert.That(failures, Has.Length.EqualTo(compatible ? 0 : 1));
            Assert.That(failures.Select(n => n.Message), Has.None.Contains(installed.Id));
        }
        finally
        {
            setting.Value = previous;
            TestPackages.Delete(cleanup);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Ready_update_keeps_its_dependencies_for_an_offline_restart(bool alreadyInstalled)
    {
        using var config = new AppRootFileBackup("nuget.config");
        Directory.CreateDirectory(Helper.LocalSourcePath);
        File.WriteAllText(config.Path, $"<configuration><packageSources><clear /><add key=\"Local\" value=\"{Helper.LocalSourcePath}\" /></packageSources></configuration>");
        var cleanup = new List<string>();
        var dependency = TestPackages.CreateNupkg("Required", "1.0.0", cleanup);
        string dependencyFile = Helper.GetNupkgFilePath(dependency.Id, dependency.Version.ToString());
        string installedDependencyPath = Helper.PackagePathResolver.GetInstallPath(dependency);
        var installed = new PackageIdentity($"WithDependency.{Guid.NewGuid():N}", NuGetVersion.Parse("1.0.0"));
        var candidate = new PackageIdentity(installed.Id, NuGetVersion.Parse("2.0.0"));
        cleanup.Add(Helper.PackagePathResolver.GetInstallPath(candidate));
        cleanup.Add(Path.Combine(HomeLayout.GetPath(Helper.AppRoot, HomeLayout.ExtensionUpdates), installed.Id.ToLowerInvariant()));
        var host = NuGetVersion.Parse(BeutlApplication.Version);
        using var store = new UpdateStore(candidate, TestPackages.CreateExtensionNupkg(candidate, dependency: dependency));
        using var http = new HttpClient(store, false);
        try
        {
            await using (var app = new BeutlApiApplication(http, new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig, () => new HttpClient(store, false)))
            {
                var installer = app.GetResource<PackageInstaller>();
                var release = TestStore.CreateRelease(app, "2.0.0", "archive", installed.Id);
                byte[] bytes = File.ReadAllBytes(dependencyFile);
                File.Delete(dependencyFile);
                await Assert.ThatAsync(() => installer.StageExtensionUpdateAsync(installed, release, host, true, default), Throws.Exception);
                Assert.That(PackageInstaller.FindStagedExtensionUpdate(installed, host, true), Is.Null);
                File.WriteAllBytes(dependencyFile, bytes);
                if (alreadyInstalled)
                {
                    var context = installer.PrepareForInstall(dependency.Id, dependency.Version.ToString());
                    await installer.ResolveDependencies(context, null);
                    File.Delete(dependencyFile);
                }
                Assert.That(await installer.StageExtensionUpdateAsync(installed, release, host, true, default), Is.EqualTo(ExtensionUpdateStageResult.Ready));
                Assert.That(Directory.Exists(installedDependencyPath), Is.EqualTo(alreadyInstalled));
            }
            TestPackages.Delete([dependencyFile, installedDependencyPath]);
            await using var offline = new StoreClients();
            var ready = PackageInstaller.FindStagedExtensionUpdate(installed, host, true)!;
            await offline.App.GetResource<PackageInstaller>().ResolveStagedExtensionAsync(ready, default);
            Assert.That(File.ReadAllText(Path.Combine(installedDependencyPath, "content", "payload.txt")), Is.EqualTo("local payload"));
        }
        finally
        {
            TestPackages.Delete(cleanup);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Automatic_updates_wait_for_the_required_license(bool licenseOnDependency)
    {
        using var registration = new AppRootFileBackup("installedPackages.json");
        using var licenses = new AppRootFileBackup("accepted-licenses.json");
        var installed = new PackageIdentity($"Licensed.{Guid.NewGuid():N}", new NuGetVersion(1, 0, 0));
        var candidate = new PackageIdentity(installed.Id, new NuGetVersion(2, 0, 0));
        var dependency = new PackageIdentity(installed.Id + ".Dependency", installed.Version);
        byte[] dependencyBytes = TestPackages.CreateExtensionNupkg(dependency, requireLicenseAcceptance: licenseOnDependency);
        byte[] candidateBytes = TestPackages.CreateExtensionNupkg(candidate, dependency: dependency, requireLicenseAcceptance: !licenseOnDependency);
        var host = NuGetVersion.Parse(BeutlApplication.Version);
        string updates = Path.Combine(HomeLayout.GetPath(Helper.AppRoot, HomeLayout.ExtensionUpdates), installed.Id.ToLowerInvariant());
        string dependencyFile = Helper.GetNupkgFilePath(dependency.Id, dependency.Version.ToString());
        var cleanup = new List<string> { updates, dependencyFile, Helper.PackagePathResolver.GetInstallPath(candidate), Helper.PackagePathResolver.GetInstallPath(dependency) };
        using var store = new UpdateStore(candidate, candidateBytes);
        using var http = new HttpClient(store, false);
        await using var app = new BeutlApiApplication(http, new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig, () => new HttpClient(store, false));
        var setting = TestShell.Configuration.UpdateConfig.ExtensionUpdates;
        var previous = setting.Value;
        try
        {
            setting.Value = ExtensionUpdateMode.WithAppUpdate;
            Directory.CreateDirectory(Helper.LocalSourcePath);
            File.WriteAllBytes(dependencyFile, dependencyBytes);
            TestPackages.CreateExtracted(installed, false, true, cleanup);
            var handler = new PackageOperationHandler(app, new EditorService(app.GetResource<ExtensionProvider>(), TestShell.MainViewModel.AppServices, TestShell.Sessions), new ProjectService(TestShell.Configuration.ViewConfig, TestShell.FontManager, TestShell.Notifications, TestShell.Sessions));
            handler.InstalledPackageRepository.UpgradePackagesAndDeferNotifications(installed)();
            var manager = app.GetResource<PackageManager>();
            var result = await manager.StageExtensionUpdatesAsync(host, true, default, [installed]);
            Assert.That(result.Staged, Is.Zero);
            Assert.That(result.Remaining.Single().Package.Name, Is.EqualTo(installed.Id));
            Assert.That(PackageInstaller.FindStagedExtensionUpdate(installed, host, true), Is.Null);

            // An earlier launch may already have prepared the update.
            string feed = Path.Combine(updates, installed.Version.ToNormalizedString(), host.ToNormalizedString(), "app",
                $"{candidate.Id}.{candidate.Version}.ready");
            Directory.CreateDirectory(feed);
            File.WriteAllBytes(Path.Combine(feed, Helper.PackagePathResolver.GetPackageFileName(candidate)), candidateBytes);
            File.Copy(dependencyFile, Path.Combine(feed, Path.GetFileName(dependencyFile)));
            Task<bool> Apply() => handler.TryApplyStagedExtensionUpdateAsync(installed, host, () => Task.CompletedTask);
            Assert.That(await Apply(), Is.False);
            Assert.That(handler.InstalledPackageRepository.ExistsPackage(installed), Is.True);
            Assert.That(Helper.PackagePathResolver.GetInstalledPath(candidate), Is.Null);

            using var reader = new PackageArchiveReader(new MemoryStream(licenseOnDependency ? dependencyBytes : candidateBytes));
            app.GetResource<AcceptedLicenseManager>().Accepts([(reader.GetIdentity(), reader.NuspecReader.GetLicenseMetadata()!)]);
            Assert.That((await manager.StageExtensionUpdatesAsync(host, true, default, [installed])).Staged, Is.EqualTo(1));
            Assert.That(await Apply(), Is.True);
            Assert.That(handler.InstalledPackageRepository.ExistsPackage(candidate), Is.True);
        }
        finally
        {
            setting.Value = previous;
            TestPackages.Delete(cleanup);
        }
    }

    [AvaloniaTest]
    public async Task Preparing_an_update_removes_the_drafts_an_earlier_run_left()
    {
        using var registration = new AppRootFileBackup("installedPackages.json");
        var installed = new PackageIdentity($"Drafts.{Guid.NewGuid():N}", new NuGetVersion(1, 0, 0));
        var candidate = new PackageIdentity(installed.Id, new NuGetVersion(2, 0, 0));
        var host = NuGetVersion.Parse(BeutlApplication.Version);
        string updates = Path.Combine(HomeLayout.GetPath(Helper.AppRoot, HomeLayout.ExtensionUpdates), installed.Id.ToLowerInvariant());
        using var store = new UpdateStore(candidate, TestPackages.CreateExtensionNupkg(candidate));
        using var http = new HttpClient(store, false);
        await using var app = new BeutlApiApplication(http, new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig, () => new HttpClient(store, false));
        var setting = TestShell.Configuration.UpdateConfig.ExtensionUpdates;
        var previous = setting.Value;
        try
        {
            setting.Value = ExtensionUpdateMode.Always;
            app.GetResource<InstalledPackageRepository>().UpgradePackagesAndDeferNotifications(installed)();
            string left = Draft("0.9.0", "left");
            Directory.SetLastWriteTimeUtc(left, DateTime.UtcNow.AddDays(-2));
            // Another Beutl may be preparing this one right now.
            string recent = Draft("1.0.0", "recent");

            await app.GetResource<PackageManager>().StageExtensionUpdatesAsync(host, false, default, [installed]);

            Assert.That(Directory.Exists(left), Is.False);
            Assert.That(Directory.Exists(recent), Is.True);
        }
        finally
        {
            setting.Value = previous;
            TestPackages.Delete([updates]);
        }

        string Draft(string version, string name)
        {
            string draft = Directory.CreateDirectory(Path.Combine(updates, version, host.ToNormalizedString(), $".preparing-{name}")).FullName;
            File.WriteAllText(Path.Combine(draft, "partial.nupkg"), "partial");
            return draft;
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_version_awaiting_license_acceptance_is_not_downloaded_again(bool licenseOnDependency)
    {
        using var registration = new AppRootFileBackup("installedPackages.json");
        using var licenses = new AppRootFileBackup("accepted-licenses.json");
        var installed = new PackageIdentity($"Unaccepted.{Guid.NewGuid():N}", new NuGetVersion(1, 0, 0));
        var candidate = new PackageIdentity(installed.Id, new NuGetVersion(2, 0, 0));
        var dependency = new PackageIdentity(installed.Id + ".Dependency", installed.Version);
        byte[] dependencyBytes = TestPackages.CreateExtensionNupkg(dependency, requireLicenseAcceptance: licenseOnDependency);
        byte[] candidateBytes = TestPackages.CreateExtensionNupkg(candidate, dependency: dependency, requireLicenseAcceptance: !licenseOnDependency);
        var host = NuGetVersion.Parse(BeutlApplication.Version);
        string dependencyFile = Helper.GetNupkgFilePath(dependency.Id, dependency.Version.ToString());
        var cleanup = new List<string> { Path.Combine(HomeLayout.GetPath(Helper.AppRoot, HomeLayout.ExtensionUpdates), installed.Id.ToLowerInvariant()), dependencyFile };
        using var store = new UpdateStore(candidate, candidateBytes);
        BeutlApiApplication Launch() => new(new HttpClient(store, false), new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig, () => new HttpClient(store, false));
        var setting = TestShell.Configuration.UpdateConfig.ExtensionUpdates;
        var previous = setting.Value;
        try
        {
            setting.Value = ExtensionUpdateMode.WithAppUpdate;
            Directory.CreateDirectory(Helper.LocalSourcePath);
            File.WriteAllBytes(dependencyFile, dependencyBytes);
            await using (var app = Launch())
            {
                app.GetResource<InstalledPackageRepository>().UpgradePackagesAndDeferNotifications(installed)();
                await app.GetResource<PackageManager>().StageExtensionUpdatesAsync(host, true, default, [installed]);
                Assert.That(store.Downloads, Is.EqualTo(1));
            }

            await using var restarted = Launch();
            var manager = restarted.GetResource<PackageManager>();
            var waiting = await manager.StageExtensionUpdatesAsync(host, true, default, [installed]);
            Assert.That(store.Downloads, Is.EqualTo(1));
            Assert.That(waiting.Staged, Is.Zero);
            Assert.That(waiting.Remaining.Single().Package.Name, Is.EqualTo(installed.Id));

            using var reader = new PackageArchiveReader(new MemoryStream(licenseOnDependency ? dependencyBytes : candidateBytes));
            restarted.GetResource<AcceptedLicenseManager>().Accepts([(reader.GetIdentity(), reader.NuspecReader.GetLicenseMetadata()!)]);
            Assert.That((await manager.StageExtensionUpdatesAsync(host, true, default, [installed])).Staged, Is.EqualTo(1));
            Assert.That(store.Downloads, Is.EqualTo(2));
        }
        finally
        {
            setting.Value = previous;
            TestPackages.Delete(cleanup);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Background_update_checks_respect_concurrent_package_changes(bool duringStoreQuery)
    {
        using var registration = new AppRootFileBackup("installedPackages.json");
        using var changes = new AppRootFileBackup("packageChanges.json");
        var installed = new PackageIdentity($"Concurrent.{Guid.NewGuid():N}", new NuGetVersion(1, 0, 0));
        var candidate = new PackageIdentity(installed.Id, new NuGetVersion(2, 0, 0));
        var host = NuGetVersion.Parse(BeutlApplication.Version);
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Pause(CancellationToken token)
        {
            requestStarted.TrySetResult();
            return resume.Task.WaitAsync(token);
        }
        using var store = new UpdateStore(candidate, TestPackages.CreateExtensionNupkg(candidate))
        {
            BeforeReleases = duringStoreQuery ? Pause : null,
            BeforeDownload = duringStoreQuery ? null : Pause,
        };
        using var http = new HttpClient(store, false);
        await using var app = new BeutlApiApplication(http, new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig, () => new HttpClient(store, false));
        var setting = TestShell.Configuration.UpdateConfig.ExtensionUpdates;
        var previous = setting.Value;
        Task<(int Staged, IReadOnlyList<PackageUpdate> Remaining)>? staging = null;
        try
        {
            setting.Value = ExtensionUpdateMode.Always;
            var repository = app.GetResource<InstalledPackageRepository>();
            repository.UpgradePackagesAndDeferNotifications(installed)();
            var queue = app.GetResource<PackageChangesQueue>();
            var manager = app.GetResource<PackageManager>();
            staging = manager.StageExtensionUpdatesAsync(host, false, default, [installed]);
            await requestStarted.Task.WaitAsync(TestLimits.Hang);
            using (var deadline = new CancellationTokenSource(TestLimits.Hang))
            using (await app.Lock.LockAsync(deadline.Token))
            {
                if (duringStoreQuery) repository.UpgradePackagesAndDeferNotifications(candidate)();
                else queue.UninstallQueue(installed);
            }
            resume.SetResult();
            Assert.That((await staging).Staged, Is.Zero);
            Assert.That(PackageInstaller.FindStagedExtensionUpdate(installed, host, true), Is.Null);
            if (duringStoreQuery)
                Assert.That(store.Downloads, Is.Zero);
            else
            {
                queue.Cancel(installed.Id);
                Assert.That((await manager.StageExtensionUpdatesAsync(host, false, default, [installed])).Staged, Is.EqualTo(1));
            }
        }
        finally
        {
            resume.TrySetResult();
            if (staging != null) await staging;
            setting.Value = previous;
            app.GetResource<PackageInstaller>().ClearStagedExtensionUpdates(installed);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Upgrade_retries_the_unprepared_extension_without_holding_up_projects(bool slow)
    {
        using var notifications = new NotificationCapture(TestShell.Notifications);
        using var registration = new AppRootFileBackup("installedPackages.json");
        var setting = TestShell.Configuration.UpdateConfig.ExtensionUpdates;
        var previous = setting.Value;
        var cleanup = new List<string>();
        var host = NuGetVersion.Parse(BeutlApplication.Version);
        var installed = new PackageIdentity($"Missing.{Guid.NewGuid():N}", NuGetVersion.Parse("1.0.0"));
        var other = new PackageIdentity($"Prepared.{Guid.NewGuid():N}", installed.Version);
        var candidate = new PackageIdentity(installed.Id, NuGetVersion.Parse("2.0.0"));
        var otherCandidate = new PackageIdentity(other.Id, candidate.Version);
        var releaseDownload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var store = new UpdateStore(candidate, TestPackages.CreateExtensionNupkg(candidate))
        {
            BeforeDownload = slow ? token => releaseDownload.Task.WaitAsync(token) : null,
        };
        using var otherStore = new UpdateStore(otherCandidate, TestPackages.CreateExtensionNupkg(otherCandidate));
        using var http = new HttpClient(store, false);
        try
        {
            setting.Value = ExtensionUpdateMode.WithAppUpdate;
            await using (var before = new BeutlApiApplication(new HttpClient(otherStore, false), new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig, () => new HttpClient(otherStore, false)))
            {
                foreach (var old in new[] { installed, other })
                {
                    TestPackages.CreateExtracted(old, false, true, cleanup);
                    before.GetResource<InstalledPackageRepository>().UpgradePackagesAndDeferNotifications(old)();
                    cleanup.Add(Helper.PackagePathResolver.GetInstallPath(new PackageIdentity(old.Id, candidate.Version)));
                    cleanup.Add(Path.Combine(HomeLayout.GetPath(Helper.AppRoot, HomeLayout.ExtensionUpdates), old.Id.ToLowerInvariant()));
                }
                var release = TestStore.CreateRelease(before, "2.0.0", "archive", other.Id);
                await before.GetResource<PackageInstaller>().StageExtensionUpdateAsync(other, release, host, true, default);
            }
            await using var app = new BeutlApiApplication(http, new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig, () => new HttpClient(store, false), services: TestShell.MainViewModel.AppServices);
            var startup = new Startup(app, new ProjectService(TestShell.Configuration.ViewConfig, TestShell.FontManager, TestShell.Notifications, TestShell.Sessions), new EditorService(app.GetResource<ExtensionProvider>(), TestShell.MainViewModel.AppServices, TestShell.Sessions), "0.0.1",
                extensionUpdateWait: slow ? TimeSpan.FromMilliseconds(200) : TestLimits.Hang);
            var manager = app.GetResource<PackageManager>();
            try
            {
                await startup.WaitLoadingExtensions().WaitAsync(TestLimits.Hang);
                Assert.That(manager.FindLoadedPackage(other.Id).Single().Version, Is.EqualTo("2.0.0"));
                Assert.That(manager.FindLoadedPackage(installed.Id).Single().Version, Is.EqualTo(slow ? "1.0.0" : "2.0.0"));
            }
            finally
            {
                releaseDownload.TrySetResult();
                await startup.WaitAll().WaitAsync(TestLimits.Hang);
            }
            if (slow)
                Assert.That(PackageInstaller.FindStagedExtensionUpdate(installed, host, false), Is.Not.Null);
            Assert.That(store.Downloads, Is.EqualTo(1), "The download that startup stopped waiting for goes on.");
            Assert.That(notifications.All.Count(n => n.Title == ExtensionsStrings.AutomaticExtensionUpdateReady), Is.EqualTo(slow ? 1 : 0));
            Assert.That(notifications.All.Count(n => n.Title == ExtensionsStrings.AutomaticExtensionUpdateCompleted), Is.EqualTo(1));
        }
        finally
        {
            setting.Value = previous;
            TestPackages.Delete(cleanup);
        }
    }

    [AvaloniaTest]
    public Task A_quick_update_applies_on_the_launch_that_finds_it()
        => RunLaunchAsync(broken: false, slow: false, (manager, installed, notifications) =>
        {
            Assert.That(manager.FindLoadedPackage(installed.Id).Single().Version, Is.EqualTo("2.0.0"));
            Assert.That(notifications.All.Count(n => n.Title == ExtensionsStrings.AutomaticExtensionUpdateCompleted), Is.EqualTo(1));
            Assert.That(notifications.All.Where(n => n.Title == ExtensionsStrings.AutomaticExtensionUpdateReady), Is.Empty);
        });

    [AvaloniaTest]
    public Task A_slow_update_of_a_loaded_extension_offers_a_restart()
        => RunLaunchAsync(broken: false, slow: true, (manager, installed, notifications) =>
        {
            Assert.That(manager.FindLoadedPackage(installed.Id).Single().Version, Is.EqualTo("1.0.0"));
            Notification ready = notifications.All.Single(n => n.Title == ExtensionsStrings.AutomaticExtensionUpdateReady);
            Assert.That(ready.Message, Is.EqualTo(string.Format(ExtensionsStrings.AutomaticExtensionUpdateReadyMessage, 1)));
            Assert.That(ready.Actions!.Single().Text, Is.EqualTo(MessageStrings.UpdateAction_RestartAndUpdate));
        });

    [AvaloniaTest]
    public Task A_slow_update_replaces_an_extension_that_did_not_load_at_once()
        => RunLaunchAsync(broken: true, slow: true, (manager, installed, notifications) =>
        {
            Assert.That(manager.FindLoadedPackage(installed.Id).Single().Version, Is.EqualTo("2.0.0"));
            Assert.That(notifications.All.Count(n => n.Title == ExtensionsStrings.AutomaticExtensionUpdateCompleted), Is.EqualTo(1));
            Assert.That(notifications.All.Where(n => n.Title == ExtensionsStrings.AutomaticExtensionUpdateReady
                || n.Title == MessageStrings.PackageUpdatesRequired
                || n.Title == string.Format(ExtensionsStrings.PackageNotLoaded, TestStore.PackageDisplayName)), Is.Empty);
        });

    [AvaloniaTest]
    public async Task The_notice_of_ready_updates_restarts_Beutl()
    {
        using var notifications = new NotificationCapture();
        int restarts = 0;
        CheckForPackageUpdatesTask.ShowReady(notifications, 2, () => restarts++);

        Notification shown = notifications.Single();
        shown.Actions!.Single().Callback();
        Assert.That(restarts, Is.EqualTo(1));
        await CaptureAsync(shown, "ready");
    }

    // The notification as the main window shows it, saved when a capture is asked for.
    private static async Task CaptureAsync(Notification notification, string name)
    {
        if (!HeadlessCapture.IsRequested)
            return;

        var mainView = new MainView();
        var window = new Window { Content = mainView, Width = 900, Height = 320 };
        using var cancellation = new CancellationTokenSource();
        var handler = new NotificationServiceHandler(() => mainView);
        Task showing = Task.CompletedTask;
        try
        {
            window.Show();
            showing = handler.ShowCoreAsync(notification with
            {
                Expiration = Timeout.InfiniteTimeSpan,
                CancellationToken = cancellation.Token,
            });
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return mainView.NotificationPanel.Children.OfType<FAInfoBar>().FirstOrDefault() is { Opacity: > 0.99 };
            }, message: "The notification did not appear.");
            HeadlessCapture.SaveIfRequested(window, nameof(AutomaticExtensionUpdateTests), name);
        }
        finally
        {
            cancellation.Cancel();
            window.Close();
            await showing.WaitAsync(TestLimits.Hang);
        }
    }

    [TestCase(HttpStatusCode.ServiceUnavailable, true)]
    [TestCase(HttpStatusCode.TooManyRequests, true)]
    [TestCase(HttpStatusCode.NotFound, false)]
    public async Task Only_failures_that_may_pass_ask_for_an_early_retry(HttpStatusCode status, bool retry)
    {
        var installed = new PackageIdentity($"Retry.{Guid.NewGuid():N}", NuGetVersion.Parse("1.0.0"));
        using var store = new UpdateStore(new PackageIdentity(installed.Id, NuGetVersion.Parse("2.0.0")), []) { Failure = status };
        using var http = new HttpClient(store, false);
        var config = new UpdateConfig();
        await using var app = new BeutlApiApplication(http, new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.Configuration.ViewConfig, config);
        var round = new ExtensionUpdateRound();

        await app.GetResource<PackageManager>().StageExtensionUpdatesAsync(
            NuGetVersion.Parse(BeutlApplication.Version), false, default, [installed], round);

        Assert.That(round.FailedTransiently, Is.EqualTo(retry));
    }

    [Test]
    public void Only_sign_ins_after_the_saved_one_was_restored_ask_for_a_check()
    {
        var restored = new TaskCompletionSource();
        using var signedIn = new System.Reactive.Subjects.BehaviorSubject<bool>(false);
        int checks = 0;
        using var subscription = CheckForPackageUpdatesTask.SignInsAfter(restored.Task, signedIn).Subscribe(_ => checks++);

        signedIn.OnNext(true);
        restored.SetResult();
        signedIn.OnNext(true);
        Assert.That(checks, Is.Zero);

        signedIn.OnNext(false);
        signedIn.OnNext(true);
        Assert.That(checks, Is.EqualTo(1));
    }

    [TestCase(0, 60)]
    [TestCase(1, 5)]
    [TestCase(2, 10)]
    [TestCase(4, 40)]
    [TestCase(5, 60)]
    [TestCase(100, 60)]
    public void Failed_checks_are_retried_sooner_with_growing_waits(int failures, int minutes)
        => Assert.That(CheckForPackageUpdatesTask.GetNextCheckDelay(failures), Is.EqualTo(TimeSpan.FromMinutes(minutes)));

    private static async Task RunLaunchAsync(bool broken, bool slow, Action<PackageManager, PackageIdentity, NotificationCapture> verify)
    {
        using var notifications = new NotificationCapture(TestShell.Notifications);
        using var registration = new AppRootFileBackup("installedPackages.json");
        var setting = TestShell.Configuration.UpdateConfig.ExtensionUpdates;
        var previous = setting.Value;
        var installed = new PackageIdentity($"Launch.{Guid.NewGuid():N}", NuGetVersion.Parse("1.0.0"));
        var candidate = new PackageIdentity(installed.Id, NuGetVersion.Parse("2.0.0"));
        var cleanup = new List<string>
        {
            Helper.PackagePathResolver.GetInstallPath(candidate),
            Path.Combine(HomeLayout.GetPath(Helper.AppRoot, HomeLayout.ExtensionUpdates), installed.Id.ToLowerInvariant())
        };
        var releaseDownload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var store = new UpdateStore(candidate, TestPackages.CreateExtensionNupkg(candidate))
        {
            BeforeDownload = slow ? token => releaseDownload.Task.WaitAsync(token) : null,
        };
        using var http = new HttpClient(store, false);
        try
        {
            setting.Value = ExtensionUpdateMode.Always;
            if (broken)
            {
                string directory = Helper.PackagePathResolver.GetInstallPath(installed);
                cleanup.Add(directory);
                byte[] archive = TestPackages.CreateIncompatibleNupkg(installed, cleanup);
                System.IO.Compression.ZipFile.ExtractToDirectory(new MemoryStream(archive), directory);
                File.WriteAllBytes(Path.Combine(directory, Helper.PackagePathResolver.GetPackageFileName(installed)), archive);
            }
            else
            {
                TestPackages.CreateExtracted(installed, false, true, cleanup);
            }
            await using var app = new BeutlApiApplication(http, new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig, () => new HttpClient(store, false), services: TestShell.MainViewModel.AppServices);
            app.GetResource<InstalledPackageRepository>().UpgradePackagesAndDeferNotifications(installed)();
            var startup = new Startup(app, new ProjectService(TestShell.Configuration.ViewConfig, TestShell.FontManager, TestShell.Notifications, TestShell.Sessions), new EditorService(app.GetResource<ExtensionProvider>(), TestShell.MainViewModel.AppServices, TestShell.Sessions), BeutlApplication.Version,
                extensionUpdateWait: slow ? TimeSpan.FromMilliseconds(200) : TestLimits.Hang);
            try
            {
                await startup.WaitLoadingExtensions().WaitAsync(TestLimits.Hang);
                Assert.That(startup.GetTask<LoadInstalledExtensionTask>().Failures, Has.Count.EqualTo(broken ? 1 : 0));
            }
            finally
            {
                releaseDownload.TrySetResult();
                await startup.WaitAll().WaitAsync(TestLimits.Hang);
            }
            Assert.That(store.Downloads, Is.EqualTo(1));
            verify(app.GetResource<PackageManager>(), installed, notifications);
        }
        finally
        {
            setting.Value = previous;
            TestPackages.Delete(cleanup);
        }
    }

    [Test]
    public async Task A_download_with_the_wrong_digest_is_never_available_to_the_next_launch()
    {
        var installed = new PackageIdentity($"AutoUpdate.{Guid.NewGuid():N}", NuGetVersion.Parse("1.0.0"));
        var candidate = new PackageIdentity(installed.Id, NuGetVersion.Parse("2.0.0"));
        using var store = new UpdateStore(candidate, TestPackages.CreateExtensionNupkg(candidate), correctHash: false);
        using var http = new HttpClient(store, false);
        await using var app = new BeutlApiApplication(http, new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig, () => new HttpClient(store, false));
        var installer = app.GetResource<PackageInstaller>();
        var host = NuGetVersion.Parse(BeutlApplication.Version);
        var release = TestStore.CreateRelease(app, candidate.Version.ToString(), "archive", installed.Id);
        try
        {
            await Assert.ThatAsync(() => installer.StageExtensionUpdateAsync(installed, release, host, true, default), Throws.TypeOf<InvalidDataException>());
            Assert.That(PackageInstaller.FindStagedExtensionUpdate(installed, host, true), Is.Null);
        }
        finally
        {
            installer.ClearStagedExtensionUpdates(installed);
        }
    }

    private sealed class UpdateStore(PackageIdentity candidate, byte[] archive, bool correctHash = true) : HttpMessageHandler
    {
        public int Downloads { get; private set; }
        public Func<CancellationToken, Task>? BeforeReleases { get; init; }
        public Func<CancellationToken, Task>? BeforeDownload { get; init; }
        public HttpStatusCode? Failure { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            HttpContent content;
            if (Failure is { } failure) return new HttpResponseMessage(failure) { RequestMessage = request };
            if (path.EndsWith(".nupkg", StringComparison.Ordinal))
            {
                Downloads++;
                if (BeforeDownload != null) await BeforeDownload(cancellationToken);
                content = new ByteArrayContent(archive);
            }
            else if (path.EndsWith("/files/archive", StringComparison.Ordinal))
                content = JsonContent.Create(new
                {
                    id = "archive",
                    name = "package.nupkg",
                    contentType = "application/octet-stream",
                    downloadUrl = "https://store.test/package.nupkg",
                    size = archive.Length,
                    sha256 = correctHash ? Convert.ToHexString(SHA256.HashData(archive)) : new string('0', 64)
                });
            else if (path.EndsWith("/releases", StringComparison.Ordinal))
            {
                if (BeforeReleases != null) await BeforeReleases(cancellationToken);
                content = JsonContent.Create(new[] {
                    TestStore.CreateReleaseResponse("3.0.0", fileId: "future", targetVersion: "[999.0.0,)"),
                    TestStore.CreateReleaseResponse(candidate.Version.ToString(), fileId: "archive", targetVersion: $"[{BeutlApplication.Version}]") });
            }
            else if (path.Contains("/releases/", StringComparison.Ordinal))
                content = JsonContent.Create(TestStore.CreateReleaseResponse("1.0.0"));
            else
                content = JsonContent.Create(TestStore.CreatePackageResponse(Path.GetFileName(path)));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }
}
