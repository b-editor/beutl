using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Live;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Extensibility;
using Beutl.Services;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NuGet.Packaging.Core;
using NuGet.Versioning;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class AgentHostExtensionInstallTests
{
    private const string ToolName = "test.installed_extension";
    private const string DownloadUrl = "https://packages.example.test/test.nupkg";
    private static readonly TimeSpan s_timeout = TestLimits.Hang;
    private readonly List<string> _cleanup = [];
    private AppRootFileBackup _config = null!;
    private AppRootFileBackup _registry = null!;
    private AppRootFileBackup _changes = null!;
    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = CreateDirectory("beutl-mcp-extensions-");
        _cleanup.Add(_directory);
        _config = new AppRootFileBackup("nuget.config");
        _registry = new AppRootFileBackup("installedPackages.json");
        _changes = new AppRootFileBackup("packageChanges.json");
        File.Delete(_changes.Path);
        Directory.CreateDirectory(Helper.LocalSourcePath);
        File.WriteAllText(_config.Path,
            """<configuration><packageSources><clear /><add key="Beutl Local Packages" value="packageSource" /></packageSources></configuration>""");
    }

    [TearDown]
    public void TearDown()
    {
        TestPackages.Delete(_cleanup);
        _changes.Dispose();
        _registry.Dispose();
        _config.Dispose();
    }

    [AvaloniaTest]
    [TestCase("store")]
    [TestCase("path")]
    [TestCase("url")]
    public async Task Installed_extension_is_listed_and_callable_in_the_running_editor(string source)
    {
        await TestReset.ResetShellAsync();
        PackageIdentity package = NewPackage();
        byte[] archive = CreateToolPackage(package);
        if (source == "path")
        {
            // The configured feed also has this identity, with different bytes and no tool.
            string conflictingPath = Helper.GetNupkgFilePath(package.Id, package.Version.ToString());
            File.WriteAllBytes(conflictingPath, TestPackages.CreateExtensionNupkg(package));
            _cleanup.Add(conflictingPath);
        }
        using var store = new PackageStore(package, archive);
        await using var app = CreateApplication(store, out EditorService editor);
        await using var host = CreateHost(editor, _directory, "extension-install-token");
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        var registry = new AgentHostInstanceRegistry(_directory);

        Assert.That((await client.ListToolsAsync()).Select(tool => tool.Name), Does.Contain("install_extension"));
        if (source == "store")
        {
            JsonObject search = Success(await client.CallToolAsync("search_extensions",
                new Dictionary<string, object?> { ["query"] = "test" }));
            Assert.That(search["extensions"]![0]!["packageId"]!.GetValue<string>(), Is.EqualTo(package.Id));
            Assert.That(store.SearchType, Is.EqualTo("extension"));
            JsonObject featured = Success(await client.CallToolAsync("list_store_extensions",
                new Dictionary<string, object?> { ["offset"] = 3, ["limit"] = 7 }));
            Assert.That(featured["extensions"]![0]!["packageId"]!.GetValue<string>(),
                Is.EqualTo(store.FeaturedPackageName));
            Assert.That(store.FeaturedType, Is.EqualTo("extension"));
            Assert.That(store.FeaturedStart, Is.EqualTo("3"));
            Assert.That(store.FeaturedCount, Is.EqualTo("7"));
        }

        var arguments = new Dictionary<string, object?>
        {
            [source == "store" ? "packageId" : source] = source switch
            {
                "store" => package.Id,
                "path" => WriteArchive(archive),
                _ => DownloadUrl
            },
            ["instanceId"] = host.InstanceId
        };
        JsonObject installed = Success(await client.CallToolAsync("install_extension", arguments));
        Assert.That(installed["status"]!.GetValue<string>(), Is.EqualTo("installed"));
        Assert.That(installed["version"]!.GetValue<string>(), Is.EqualTo(package.Version.ToString()));
        Assert.That(registry.Read().Single().ToolsVersion, Is.EqualTo(1));
        Assert.That((await client.ListToolsAsync()).Select(tool => tool.Name), Does.Contain(ListedName(package)));
        CallToolResult result = await client.CallToolAsync(ListedName(package));
        Assert.That(result.Content.OfType<TextContentBlock>().Single().Text, Is.EqualTo("from the installed extension"));

        JsonObject listed = FindExtension(Success(await client.CallToolAsync("list_installed_extensions")), package.Id);
        Assert.That(listed["loadedVersion"]!.GetValue<string>(), Is.EqualTo(package.Version.ToString()));
        Assert.That(listed["restartRequired"]!.GetValue<bool>(), Is.False);
        JsonObject retried = Success(await client.CallToolAsync("install_extension", arguments));
        Assert.That(retried["status"]!.GetValue<string>(), Is.EqualTo("already_installed"));
        Assert.That(app.GetResource<PackageManager>().FindLoadedPackage(package.Id), Has.Length.EqualTo(1));
        Assert.That(store.Downloads, Is.EqualTo(source == "path" ? 0 : source == "url" ? 2 : 1));
        if (source == "path")
        {
            var replacement = new PackageIdentity(package.Id, NuGetVersion.Parse("2.0.0"));
            AssertError(await client.CallToolAsync("install_extension", new Dictionary<string, object?>
            {
                ["path"] = WriteArchive(TestPackages.CreateExtensionNupkg(replacement))
            }), "extension_version_conflict");
            string otherArchive = Helper.GetNupkgFilePath(package.Id, package.Version.ToString());
            AssertError(await client.CallToolAsync("install_extension", new Dictionary<string, object?>
            {
                ["path"] = otherArchive
            }), "extension_archive_conflict");
        }

        app.GetResource<PackageChangesQueue>().UninstallQueue(package);
        AssertError(await client.CallToolAsync("install_extension", arguments), "extension_change_pending");
        await UnloadAsync(app, package);
    }

    [AvaloniaTest]
    public async Task Update_and_removal_wait_for_the_next_start_and_can_be_taken_back()
    {
        await TestReset.ResetShellAsync();
        PackageIdentity package = NewPackage();
        var newer = new PackageIdentity(package.Id, NuGetVersion.Parse("1.1.0"));
        // The Store has the newer version. The older one comes from a file.
        using var store = new PackageStore(newer, TestPackages.CreateExtensionNupkg(newer));
        await using var app = CreateApplication(store, out EditorService editor);
        await using var host = CreateHost(editor, _directory, "extension-change-token");
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        var target = new Dictionary<string, object?> { ["packageId"] = package.Id };
        AssertError(await client.CallToolAsync("update_extension", target), "extension_not_installed");
        AssertError(await client.CallToolAsync("uninstall_extension", target), "extension_not_installed");
        Success(await client.CallToolAsync("install_extension", new Dictionary<string, object?> { ["path"] = WriteArchive(CreateToolPackage(package)) }));
        var queue = app.GetResource<PackageChangesQueue>();

        JsonObject update = Success(await client.CallToolAsync("update_extension", target));

        Assert.Multiple(() =>
        {
            Assert.That(update["status"]!.GetValue<string>(), Is.EqualTo("scheduled"));
            Assert.That(update["installedVersion"]!.GetValue<string>(), Is.EqualTo("1.0.0"));
            Assert.That(update["version"]!.GetValue<string>(), Is.EqualTo("1.1.0"));
            Assert.That(update["restartRequired"]!.GetValue<bool>(), Is.True);
            Assert.That(queue.GetInstalls(), Is.EqualTo(new[] { newer }));
            Assert.That(store.Downloads, Is.Zero, "The next start downloads it.");
        });
        JsonObject waiting = FindExtension(Success(await client.CallToolAsync("list_installed_extensions")), package.Id);
        Assert.That(waiting["pendingInstallVersion"]!.GetValue<string>(), Is.EqualTo("1.1.0"));
        Assert.That(waiting["loadedVersion"]!.GetValue<string>(), Is.EqualTo("1.0.0"));

        // A removal takes the place of the update that waits.
        JsonObject removal = Success(await client.CallToolAsync("uninstall_extension", target));
        Assert.Multiple(() =>
        {
            Assert.That(removal["status"]!.GetValue<string>(), Is.EqualTo("scheduled"));
            Assert.That(queue.GetInstalls(), Is.Empty);
            Assert.That(queue.GetUninstalls(), Is.EqualTo(new[] { package }));
            Assert.That(app.GetResource<PackageManager>().FindLoadedPackage(package.Id), Has.Length.EqualTo(1), "It works until then.");
        });

        Assert.That(Success(await client.CallToolAsync("cancel_extension_change", target))["status"]!.GetValue<string>(), Is.EqualTo("cancelled"));
        Assert.That(queue.GetUninstalls(), Is.Empty);
        Assert.That(Success(await client.CallToolAsync("cancel_extension_change", target))["status"]!.GetValue<string>(), Is.EqualTo("no_pending_change"));
        await UnloadAsync(app, package);
    }

    [AvaloniaTest]
    public async Task Update_to_what_is_installed_changes_nothing()
    {
        await TestReset.ResetShellAsync();
        PackageIdentity package = NewPackage();
        using var store = new PackageStore(package, CreateToolPackage(package))
        {
            Intercept = static uri => uri.AbsolutePath.EndsWith("/releases/9.9.9", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : null,
        };
        await using var app = CreateApplication(store, out EditorService editor);
        await using var host = CreateHost(editor, _directory, "extension-current-token");
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        var target = new Dictionary<string, object?> { ["packageId"] = package.Id };
        Success(await client.CallToolAsync("install_extension", target));

        JsonObject update = Success(await client.CallToolAsync("update_extension", target));
        var queue = app.GetResource<PackageChangesQueue>();
        queue.UninstallQueue(package);
        CallToolResult waiting = await client.CallToolAsync("update_extension", target);
        queue.Cancel(package.Id);
        target["version"] = "9.9.9";
        CallToolResult unknown = await client.CallToolAsync("update_extension", target);

        Assert.That(update["status"]!.GetValue<string>(), Is.EqualTo("up_to_date"));
        Assert.That(update["restartRequired"]!.GetValue<bool>(), Is.False);
        AssertError(waiting, "extension_change_pending");
        AssertError(unknown, "extension_not_found");
        Assert.That(queue.GetInstalls(), Is.Empty);
        await UnloadAsync(app, package);
    }

    [AvaloniaTest]
    [TestCase("corrupt", "extension_install_failed")]
    [TestCase("hash", "extension_install_failed")]
    [TestCase("api", "extension_incompatible")]
    [TestCase("license", "extension_license_required")]
    [TestCase("unowned", "extension_purchase_required")]
    public async Task Rejected_package_leaves_no_registration_or_restart_work(string problem, string error)
    {
        await TestReset.ResetShellAsync();
        PackageIdentity package = NewPackage();
        byte[] archive = problem switch
        {
            "corrupt" => "not an archive"u8.ToArray(),
            "api" => TestPackages.CreateIncompatibleNupkg(package, _cleanup),
            _ => TestPackages.CreateExtensionNupkg(package, requireLicenseAcceptance: problem == "license")
        };
        using var store = new PackageStore(package, archive)
        {
            CorrectHash = problem != "hash",
            PurchaseRequired = problem == "unowned"
        };
        await using var app = CreateApplication(store, out EditorService editor);
        await using var host = CreateHost(editor, _directory, "extension-install-token");
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        Dictionary<string, object?> arguments = problem is "unowned" or "hash"
            ? new() { ["packageId"] = package.Id }
            : new() { ["path"] = WriteArchive(archive) };

        AssertError(await client.CallToolAsync("install_extension", arguments), error);
        Assert.That(new InstalledPackageRepository().ExistsPackage(package), Is.False);
        Assert.That(app.GetResource<PackageManager>().FindLoadedPackage(package.Id), Is.Empty);
        Assert.That(new PackageChangesQueue().GetInstalls(), Does.Not.Contain(package));
        if (problem == "unowned") Assert.That(store.Downloads, Is.Zero);
    }

    [AvaloniaTest]
    public async Task Restricted_mode_persists_the_exact_package_for_the_next_launch()
    {
        await TestReset.ResetShellAsync();
        PackageIdentity package = NewPackage();
        byte[] archive = CreateToolPackage(package);
        string path = WriteArchive(archive);
        using var store = new PackageStore(package, archive);
        await using (var app = CreateApplication(store, out EditorService editor))
        {
            editor.ExtensionStartupRestrictedMode = Task.FromResult(true);
            await using var host = CreateHost(editor, _directory, "extension-install-token");
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);
            JsonObject response = Success(await client.CallToolAsync("install_extension",
                new Dictionary<string, object?> { ["path"] = path }));
            Assert.That(response["status"]!.GetValue<string>(), Is.EqualTo("restart_required"));
            Assert.That((await client.ListToolsAsync()).Select(tool => tool.Name), Does.Not.Contain(ListedName(package)));
            var status = FindExtension(Success(await client.CallToolAsync("list_installed_extensions")), package.Id);
            Assert.That(status["installedVersion"]!.GetValue<string>(), Is.EqualTo(package.Version.ToString()));
            Assert.That(status["restartRequired"]!.GetValue<bool>(), Is.True);
        }
        File.Delete(path);

        await using var reopened = CreateApplication(store, out EditorService reopenedEditor);
        Assert.That(reopened.GetResource<InstalledPackageRepository>().ExistsPackage(package), Is.True);
        reopened.GetResource<PackageManager>().Load(PackageManager.ReadInstalledPackage(package)!);
        await using var reopenedHost = CreateHost(reopenedEditor, _directory, "extension-install-token");
        await reopenedHost.StartAsync();
        await using McpClient reopenedClient = await ConnectAsync(reopenedHost);
        Assert.That((await reopenedClient.ListToolsAsync()).Select(tool => tool.Name), Does.Contain(ListedName(package)));
        await UnloadAsync(reopened, package);
    }

    [AvaloniaTest]
    public async Task Cancellation_during_download_leaves_no_installation()
    {
        await TestReset.ResetShellAsync();
        PackageIdentity package = NewPackage();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var store = new PackageStore(package, TestPackages.CreateExtensionNupkg(package))
        {
            BeforeDownload = async token =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
        };
        await using var app = CreateApplication(store, out EditorService editor);
        var tools = new AgentHostExtensionTools(editor);
        using var cancel = new CancellationTokenSource(TestLimits.Hang);
        var call = tools.InstallExtension(url: DownloadUrl, cancellationToken: cancel.Token);
        await started.Task.WaitAsync(cancel.Token);
        cancel.Cancel();

        await Assert.CatchAsync<OperationCanceledException>(async () => await call);
        Assert.That(new InstalledPackageRepository().ExistsPackage(package), Is.False);
        Assert.That(Directory.Exists(Helper.PackagePathResolver.GetInstallPath(package)), Is.False);
    }

    [AvaloniaTest]
    public async Task Concurrent_installs_survive_a_cleanup_prepared_before_registration()
    {
        await TestReset.ResetShellAsync();
        PackageIdentity first = NewPackage();
        PackageIdentity second = NewPackage();
        PackageIdentity anchor = NewPackage();
        string firstPath = WriteArchive(TestPackages.CreateExtensionNupkg(first));
        byte[] archive = TestPackages.CreateExtensionNupkg(second);
        string secondPath = WriteArchive(archive);
        string cached = TestPackages.CreateExtracted(second, data: false, loadable: true).InstalledPath!;
        File.WriteAllBytes(Path.Combine(cached, $"{second.Id}.{second.Version}.nupkg"), archive);
        TestPackages.CreateExtracted(anchor, data: false);
        new InstalledPackageRepository().UpgradePackagesAndDeferNotifications(anchor)();

        using var store = new PackageStore(first, []);
        await using var firstApp = CreateApplication(store, out EditorService firstEditor);
        await using var secondApp = CreateApplication(store, out EditorService secondEditor);
        var cleaner = firstApp.GetResource<PackageInstaller>();
        var cleanup = cleaner.PrepareForClean();
        Assert.That(cleanup.UnnecessaryPackages, Does.Contain(second));
        Assert.That(firstApp.GetResource<InstalledPackageRepository>().ExistsPackage(second), Is.False);
        Assert.That(secondApp.GetResource<InstalledPackageRepository>().ExistsPackage(first), Is.False);
        var firstTools = new AgentHostExtensionTools(firstEditor);
        var secondTools = new AgentHostExtensionTools(secondEditor);
        using var deadline = new CancellationTokenSource(TestLimits.Hang);
        var results = await Task.WhenAll(
            firstTools.InstallExtension(path: firstPath, cancellationToken: deadline.Token),
            secondTools.InstallExtension(path: secondPath, cancellationToken: deadline.Token));

        Assert.That(results.Select(result => result.Value?.Status), Is.EqualTo(new[] { "installed", "installed" }),
            () => JsonSerializer.Serialize(results));
        cleaner.Clean(cleanup, new Progress<double>());
        Assert.That(new InstalledPackageRepository().GetLocalPackages(), Does.Contain(first).And.Contain(second));
        Assert.That(Directory.Exists(cached), Is.True);
        var firstList = await firstTools.ListInstalledExtensions();
        var secondInFirst = firstList.Value!.Extensions.Single(item => item.PackageId == second.Id);
        Assert.That(secondInFirst.InstalledVersion, Is.EqualTo(second.Version.ToString()));
        Assert.That(secondInFirst.LoadedVersion, Is.Null);
        Assert.That(secondInFirst.RestartRequired, Is.True);
    }

    [AvaloniaTest]
    public async Task Pending_data_package_is_not_listed_as_an_extension()
    {
        await TestReset.ResetShellAsync();
        PackageIdentity data = NewPackage();
        PackageIdentity extension = NewPackage();
        TestPackages.CreateExtracted(data, data: true);
        TestPackages.CreateExtracted(extension, data: false, loadable: true);
        using var store = new PackageStore(data, []);
        await using var app = CreateApplication(store, out EditorService editor);
        PackageChangesQueue queue = app.GetResource<PackageChangesQueue>();
        queue.InstallQueue(data);
        queue.InstallQueue(extension);

        var tools = new AgentHostExtensionTools(editor);
        var response = await tools.ListInstalledExtensions();

        string[] ids = [.. response.Value!.Extensions.Select(item => item.PackageId)];
        Assert.That(ids, Does.Contain(extension.Id));
        Assert.That(ids, Does.Not.Contain(data.Id));
        Assert.That(response.Value.Extensions.Single(item => item.PackageId == extension.Id).PendingInstallVersion,
            Is.EqualTo(extension.Version.ToString()));
    }

    [AvaloniaTest]
    public async Task Loaded_extension_missing_from_the_profile_requires_a_restart()
    {
        await TestReset.ResetShellAsync();
        PackageIdentity package = NewPackage();
        string path = WriteArchive(CreateToolPackage(package));
        using var store = new PackageStore(package, []);
        await using var app = CreateApplication(store, out EditorService editor);
        var tools = new AgentHostExtensionTools(editor);

        var installed = await tools.InstallExtension(path: path);
        Assert.That(installed.Value!.Loaded, Is.True);
        app.GetResource<InstalledPackageRepository>().RemovePackage(package);
        var listed = await tools.ListInstalledExtensions();
        var item = listed.Value!.Extensions.Single(entry => entry.PackageId == package.Id);

        Assert.That(item.InstalledVersion, Is.Null);
        Assert.That(item.LoadedVersion, Is.EqualTo(package.Version.ToString()));
        Assert.That(item.RestartRequired, Is.True);
        await UnloadAsync(app, package);
    }

    [AvaloniaTest]
    public async Task Install_is_rejected_while_a_matching_sideload_is_pending()
    {
        await TestReset.ResetShellAsync();
        PackageIdentity package = NewPackage();
        string sideLoad = Path.Combine(Helper.SideLoadsPath, package.Id);
        Directory.CreateDirectory(sideLoad);
        File.WriteAllText(Path.Combine(sideLoad, $"{package.Id}.dll"), "");
        _cleanup.Add(sideLoad);
        using var store = new PackageStore(package, []);
        await using var app = CreateApplication(store, out EditorService editor);
        await using var host = CreateHost(editor, _directory, "extension-install-token");
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        AssertError(await client.CallToolAsync("install_extension", new Dictionary<string, object?>
        {
            ["path"] = WriteArchive(TestPackages.CreateExtensionNupkg(package))
        }), "extension_version_conflict");
        Assert.That(new InstalledPackageRepository().ExistsPackage(package), Is.False);
    }

    [AvaloniaTest]
    public async Task Cleanup_waits_for_an_active_package_file_change()
    {
        await TestReset.ResetShellAsync();
        PackageIdentity anchor = NewPackage();
        TestPackages.CreateExtracted(anchor, data: false);
        new InstalledPackageRepository().UpgradePackagesAndDeferNotifications(anchor)();
        using var store = new PackageStore(anchor, []);
        await using var app = CreateApplication(store, out _);
        var installer = app.GetResource<PackageInstaller>();
        PackageCleanContext context = installer.PrepareForClean();
        string lockPath = Path.Combine(Helper.AppRoot, ".package-file-changes.lock");

        Task clean;
        using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            clean = Task.Run(() => installer.Clean(context, new Progress<double>()));
            await Task.Delay(200);
            Assert.That(clean.IsCompleted, Is.False);
        }

        await clean.WaitAsync(TestLimits.Hang);
    }

    [AvaloniaTest]
    public async Task Uninstall_acquires_the_package_file_lease_asynchronously()
    {
        await TestReset.ResetShellAsync();
        PackageIdentity package = NewPackage();
        TestPackages.CreateExtracted(package, data: false);
        new InstalledPackageRepository().UpgradePackagesAndDeferNotifications(package)();
        using var store = new PackageStore(package, []);
        await using var app = CreateApplication(store, out _);
        var installer = app.GetResource<PackageInstaller>();
        string directory = Helper.ResolveInstalledDirectory(package);
        PackageUninstallContext context = installer.PrepareForUninstall(directory);
        var held = new FileStream(Path.Combine(Helper.AppRoot, ".package-file-changes.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            Task release = Task.Run(async () =>
            {
                await Task.Delay(500);
                held.Dispose();
            });
            Task uninstall = installer.UninstallAsync(context, new Progress<double>());

            Assert.That(uninstall.IsCompleted, Is.False);
            await uninstall.WaitAsync(TestLimits.Hang);
            await release;
            Assert.That(Directory.Exists(directory), Is.False);
        }
        finally
        {
            held.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task Insecure_redirect_of_a_url_archive_is_rejected()
    {
        await TestReset.ResetShellAsync();
        PackageIdentity package = NewPackage();
        using var store = new PackageStore(package, TestPackages.CreateExtensionNupkg(package))
        {
            RedirectToInsecureUrl = true
        };
        await using var app = CreateApplication(store, out EditorService editor);
        await using var host = CreateHost(editor, _directory, "extension-install-token");
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        AssertError(await client.CallToolAsync("install_extension",
            new Dictionary<string, object?> { ["url"] = DownloadUrl }), "extension_install_failed");
        Assert.That(new InstalledPackageRepository().ExistsPackage(package), Is.False);
        Assert.That(Directory.Exists(Helper.PackagePathResolver.GetInstallPath(package)), Is.False);
        Assert.That(store.Downloads, Is.EqualTo(1));
        Assert.That(store.InsecureRequests, Is.Zero);
    }

    // A Store that cannot be reached, or that answers with an error, is not a fault of Beutl: the tools report it as
    // store_request_failed, as the Store project tools do, and say what an agent can do next.
    [AvaloniaTest]
    [TestCase("refused", "could not be reached")]
    [TestCase("unresolved", "could not be reached")]
    [TestCase("timeout", "could not be reached")]
    [TestCase("error", "(503)")]
    public async Task Store_that_fails_is_reported_as_store_request_failed(string failure, string message)
    {
        await TestReset.ResetShellAsync();
        using HttpMessageHandler store = failure switch
        {
            // A real connection, to a local port that nothing listens on.
            "refused" => new RefusedConnection(),
            "unresolved" => new PackageStore(NewPackage(), [])
            {
                Intercept = _ => throw new HttpRequestException("No such host is known.",
                    new SocketException((int)SocketError.HostNotFound))
            },
            "timeout" => new PackageStore(NewPackage(), [])
            {
                Intercept = _ => throw new TaskCanceledException(
                    "The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException())
            },
            _ => new PackageStore(NewPackage(), []) { Intercept = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) },
        };
        await using var app = CreateApplication(store, out EditorService editor);
        var tools = new AgentHostExtensionTools(editor);

        ToolError?[] errors = [(await tools.SearchExtensions("test")).Error, (await tools.ListStoreExtensions()).Error];

        Assert.Multiple(() =>
        {
            foreach (ToolError? error in errors)
            {
                Assert.That(error?.Code, Is.EqualTo("store_request_failed"), error?.Message);
                Assert.That(error?.Message, Does.Contain(message));
                Assert.That(error?.Hint, Does.Contain("later").And.Contain("install_extension"));
            }
        });
    }

    // The Store is behind a package ID only: a url that cannot be downloaded is not the Store's doing.
    [AvaloniaTest]
    [TestCase("packageId", false, "store_request_failed")]
    [TestCase("packageId", true, "store_request_failed")]
    [TestCase("url", true, "extension_install_failed")]
    public async Task Failed_download_is_a_store_failure_only_for_a_package_id(string source, bool downloadOnly, string code)
    {
        await TestReset.ResetShellAsync();
        PackageIdentity package = NewPackage();
        using var store = new PackageStore(package, TestPackages.CreateExtensionNupkg(package))
        {
            // Either every request fails, or only the archive's download does.
            Intercept = uri =>
            {
                if (!downloadOnly || uri.AbsoluteUri == DownloadUrl)
                    throw new HttpRequestException("The network is unreachable.", new SocketException((int)SocketError.NetworkUnreachable));
                return null;
            }
        };
        await using var app = CreateApplication(store, out EditorService editor);
        var tools = new AgentHostExtensionTools(editor);

        var result = source == "packageId"
            ? await tools.InstallExtension(packageId: package.Id)
            : await tools.InstallExtension(url: DownloadUrl);

        Assert.Multiple(() =>
        {
            Assert.That(result.Error?.Code, Is.EqualTo(code), result.Error?.Message);
            if (code == "store_request_failed")
            {
                Assert.That(result.Error?.Target, Is.EqualTo(package.Id));
                Assert.That(result.Error?.Message, Does.Contain("could not be reached"));
                Assert.That(result.Error?.Hint, Does.Contain("later").And.Contain("install_extension"));
            }
            Assert.That(new InstalledPackageRepository().ExistsPackage(package), Is.False);
        });
    }

    // The archive's download checks its status itself: an error status is reported as the Store's answer, with the status.
    [AvaloniaTest]
    public async Task Download_that_gets_an_error_status_reports_the_status()
    {
        await TestReset.ResetShellAsync();
        PackageIdentity package = NewPackage();
        using var store = new PackageStore(package, TestPackages.CreateExtensionNupkg(package))
        {
            Intercept = uri => uri.AbsoluteUri == DownloadUrl ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null
        };
        await using var app = CreateApplication(store, out EditorService editor);
        var tools = new AgentHostExtensionTools(editor);

        var result = await tools.InstallExtension(packageId: package.Id);

        Assert.Multiple(() =>
        {
            Assert.That(result.Error?.Code, Is.EqualTo("store_request_failed"), result.Error?.Message);
            Assert.That(result.Error?.Message, Does.Contain("answered with an error (503)"));
            Assert.That(new InstalledPackageRepository().ExistsPackage(package), Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Cancelled_search_is_reported_as_cancelled_not_as_a_store_failure()
    {
        await TestReset.ResetShellAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var store = new SilentStore(started);
        await using var app = CreateApplication(store, out EditorService editor);
        var tools = new AgentHostExtensionTools(editor);
        using var cancel = new CancellationTokenSource();
        // The MCP server hands the request's token to the error mapper this way.
        using IDisposable request = ToolCallCancellationContext.Begin(cancel.Token);

        Task<ToolResult<AgentHostExtensionTools.SearchResponse>> call = tools.SearchExtensions("test", cancellationToken: cancel.Token).AsTask();
        await started.Task.WaitAsync(s_timeout);
        await cancel.CancelAsync();
        var result = await call.WaitAsync(s_timeout);

        Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.Cancelled), result.Error?.Message);
    }

    [AvaloniaTest]
    public async Task Fault_that_is_not_the_stores_is_still_an_internal_error()
    {
        await TestReset.ResetShellAsync();
        // Refit wraps whatever the request pipeline throws in an ApiRequestException, so a bug in it arrives that way too.
        using var store = new PackageStore(NewPackage(), [])
        {
            Intercept = _ => throw new InvalidOperationException("The request pipeline is broken.")
        };
        await using var app = CreateApplication(store, out EditorService editor);
        var tools = new AgentHostExtensionTools(editor);

        var result = await tools.SearchExtensions("test");

        Assert.That(result.Error?.Code, Is.EqualTo("internal_error"), result.Error?.Message);
    }

    private static JsonObject FindExtension(JsonObject response, string packageId)
        => response["extensions"]!.AsArray().OfType<JsonObject>().Single(item => item["packageId"]!.GetValue<string>() == packageId);

    private static async Task UnloadAsync(BeutlApiApplication app, PackageIdentity package)
    {
        var manager = app.GetResource<PackageManager>();
        await manager.Unload(manager.FindLoadedPackage(package.Id).Single());
    }

    // Beutl lists a tool of a package under the package's ID.
    private static string ListedName(PackageIdentity package) => $"{package.Id}.{ToolName}";

    private static BeutlApiApplication CreateApplication(HttpMessageHandler store, out EditorService editor)
    {
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        var app = new BeutlApiApplication(new HttpClient(store, disposeHandler: false), provider,
            TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig, () => new HttpClient(store, disposeHandler: false));
        editor = new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions) { ApiApplication = app };
        return app;
    }

    private PackageIdentity NewPackage()
    {
        var package = new PackageIdentity($"Agent.Install.{Guid.NewGuid():N}", NuGetVersion.Parse("1.0.0"));
        _cleanup.Add(Helper.PackagePathResolver.GetInstallPath(package));
        return package;
    }

    private string WriteArchive(byte[] archive)
    {
        string path = Path.Combine(_directory, $"{Guid.NewGuid():N}.nupkg");
        File.WriteAllBytes(path, archive);
        return path;
    }

    private byte[] CreateToolPackage(PackageIdentity package)
    {
        string runtime = Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll");
        string assembly = TestPackages.Compile(_directory, "InstalledMcpExtension", $$"""
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Beutl.Extensibility;

            [Export]
            public sealed class InstalledExtension : McpToolExtension
            {
                public override IReadOnlyList<McpToolDefinition> Tools { get; } =
                    new McpToolDefinition[] { new("{{ToolName}}", "Runs from an installed extension.") };

                public override ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken)
                    => new(McpToolResult.Text("from the installed extension"));
            }
            """, typeof(McpToolExtension).Assembly.Location, typeof(JsonElement).Assembly.Location, runtime);
        return TestPackages.CreateExtensionNupkg(package, assembly);
    }

    private sealed class PackageStore(PackageIdentity package, byte[] archive) : HttpMessageHandler
    {
        public Func<CancellationToken, Task>? BeforeDownload { get; init; }
        // Answers a request in the Store's place. It throws what the network would, or returns null to leave the request to the Store.
        public Func<Uri, HttpResponseMessage?>? Intercept { get; init; }
        public bool CorrectHash { get; init; } = true;
        public bool PurchaseRequired { get; init; }
        public bool RedirectToInsecureUrl { get; init; }
        public int Downloads { get; private set; }
        public int InsecureRequests { get; private set; }
        public string? SearchType { get; private set; }
        public string FeaturedPackageName => $"{package.Id}.Featured";
        public string? FeaturedType { get; private set; }
        public string? FeaturedStart { get; private set; }
        public string? FeaturedCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            if (Intercept?.Invoke(uri) is { } intercepted)
            {
                // Refit reads the request of a failed response when it makes its exception.
                intercepted.RequestMessage = request;
                return intercepted;
            }
            string path = uri.AbsolutePath;
            var release = TestStore.CreateReleaseResponse(package.Version.ToString(), fileId: "archive");
            HttpContent content;
            if (uri.AbsoluteUri == DownloadUrl)
            {
                Downloads++;
                if (BeforeDownload is not null) await BeforeDownload(cancellationToken);
                if (RedirectToInsecureUrl)
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                    redirect.Headers.Location = new Uri("http://packages.example.test/insecure.nupkg");
                    return redirect;
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) };
            }
            if (uri.Scheme != Uri.UriSchemeHttps)
            {
                InsecureRequests++;
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                redirect.Headers.Location = new Uri("https://packages.example.test/final.nupkg");
                return redirect;
            }
            if (uri.AbsoluteUri == "https://packages.example.test/final.nupkg")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) };
            }
            else if (path == "/api/v3/discover/search")
            {
                SearchType = System.Web.HttpUtility.ParseQueryString(uri.Query)["type"];
                content = JsonContent.Create(new[] { TestStore.CreatePackageResponse(package.Id) });
            }
            else if (path == "/api/v3/discover/featured")
            {
                var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
                FeaturedType = query["type"];
                FeaturedStart = query["start"];
                FeaturedCount = query["count"];
                content = JsonContent.Create(new[] { TestStore.CreatePackageResponse(FeaturedPackageName) });
            }
            else if (path == "/api/v3/files/archive")
            {
                content = JsonContent.Create(new
                {
                    id = "archive",
                    name = "test.nupkg",
                    contentType = "application/octet-stream",
                    downloadUrl = DownloadUrl,
                    size = archive.Length,
                    sha256 = CorrectHash ? Convert.ToHexString(SHA256.HashData(archive)) : new string('0', 64)
                });
            }
            else if (path.EndsWith("/releases", StringComparison.Ordinal))
            {
                content = JsonContent.Create(new[] { TestStore.CreateReleaseResponse("2.0.0", fileId: "future", targetVersion: "[999.0.0,)"), release });
            }
            else if (path.EndsWith($"/releases/{release.Version}", StringComparison.Ordinal))
            {
                content = JsonContent.Create(release);
            }
            else if (path == $"/api/v3/packages/{package.Id}")
            {
                content = JsonContent.Create(TestStore.CreatePackageResponse(package.Id, paid: PurchaseRequired, owned: !PurchaseRequired));
            }
            else
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }

    // Never answers: a request ends only when its caller gives up.
    private sealed class SilentStore(TaskCompletionSource started) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The request was not cancelled.");
        }
    }

    // Sends every request to a local port that nothing listens on, as a machine with no route to the Store does: the
    // connection is refused by the network stack itself.
    private sealed class RefusedConnection : DelegatingHandler
    {
        private readonly int _port = FindClosedPort();

        public RefusedConnection()
            : base(new SocketsHttpHandler())
        {
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = new UriBuilder(request.RequestUri!) { Scheme = Uri.UriSchemeHttp, Host = "127.0.0.1", Port = _port }.Uri;
            return base.SendAsync(request, cancellationToken);
        }

        private static int FindClosedPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            finally
            {
                listener.Stop();
            }
        }
    }
}
