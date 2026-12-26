using System.Net;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.PackageTools.UI.Models;
using Beutl.PackageTools.UI.ViewModels;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Versioning;
using PackageToolsStrings = Beutl.PackageTools.UI.Resources.Strings;

namespace Beutl.HeadlessUITests;

// The package tools name a package as the store does, or by the title its author gave it. The ID takes the place of the
// name only when there is neither.
[TestFixture, NonParallelizable]
public sealed class PackageToolsNameDisplayTests
{
    private const string Title = "Author's title";

    private readonly List<string> _cleanup = [];
    private AppRootFileBackup _registration = null!;
    private PackageIdentity _package = null!;

    [SetUp]
    public void SetUp()
    {
        _registration = new AppRootFileBackup("installedPackages.json");
        _package = new PackageIdentity($"ToolsNameDisplay.{Guid.NewGuid():N}", NuGetVersion.Parse("1.0.0"));
        Directory.CreateDirectory(Helper.LocalSourcePath);
    }

    [TearDown]
    public void TearDown()
    {
        TestPackages.Delete(_cleanup);
        _registration.Dispose();
    }

    [AvaloniaTest]
    public async Task The_rows_show_names_and_publishers_without_IDs()
    {
        using var http = new HttpClient();
        await using BeutlApiApplication app = CreateApp(http);
        var changes = new ChangesModel();
        changes.InstallItems.Add(CreateChange("Example.Install", "Comment overlay", PackageChangeAction.Install));
        changes.UpdateItems.Add(CreateChange("Example.Update", "Voice pack", PackageChangeAction.Update));
        changes.UninstallItems.Add(CreateChange("Example.Uninstall", "Vlog captions", PackageChangeAction.Uninstall));
        var viewModel = PackageToolsRestartTests.CreateViewModel(
            http,
            app,
            static _ => Task.CompletedTask,
            restarting: false,
            static () => { },
            changes
        );
        (Window window, FAFrame frame, _) = PackageToolsRestartTests.Show(viewModel);

        try
        {
            frame.NavigateFromObject(viewModel);
            AssertRows("changes");

            frame.NavigateFromObject(
                new ResultViewModel(
                    install: [new InstallViewModel(app, changes, changes.InstallItems[0])],
                    uninstall: [new UninstallViewModel(app, changes, changes.UninstallItems[0])],
                    update: [new InstallViewModel(app, changes, changes.UpdateItems[0])],
                    clean: null
                )
            );
            AssertRows("result");
        }
        finally
        {
            await viewModel.DisposeAsync();
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        void AssertRows(string page)
        {
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, nameof(PackageToolsNameDisplayTests), page);
            string[] texts =
            [
                .. ((Control)frame.Content!)
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Where(block => block.IsEffectivelyVisible)
                    .Select(block => block.Text ?? ""),
            ];
            Assert.Multiple(() =>
            {
                Assert.That(texts, Is.SupersetOf(new[] { "Comment overlay", "Voice pack", "Vlog captions" }), page);
                Assert.That(texts.Count(text => text == "publisher"), Is.EqualTo(3), page);
                Assert.That(texts, Has.None.Contains("Example."), page);
            });
        }
    }

    [AvaloniaTest]
    public async Task A_change_is_named_without_the_store()
    {
        using var http = new HttpClient(new UnreachableStore());
        await using BeutlApiApplication app = CreateApp(http);
        TestPackages.CreateExtracted(_package, data: false, cleanup: _cleanup, title: Title);
        PackageIdentity titled = TestPackages.CreateNupkg("ToolsNameDisplay", "1.0.0", _cleanup);
        var untitled = new PackageIdentity($"ToolsNameDisplay.{Guid.NewGuid():N}", NuGetVersion.Parse("1.0.0"));
        string untitledFile = Helper.GetNupkgFilePath(untitled.Id, "1.0.0");
        _cleanup.Add(untitledFile);
        File.WriteAllBytes(untitledFile, TestPackages.CreateExtensionNupkg(untitled));

        string?[] names =
        [
            await ReadNameAsync(_package, PackageChangeAction.Uninstall),
            await ReadNameAsync(titled, PackageChangeAction.Install),
            await ReadNameAsync(untitled, PackageChangeAction.Install),
        ];

        Assert.That(names, Is.EqualTo(new[] { Title, "Local package test", untitled.Id }));

        async Task<string?> ReadNameAsync(PackageIdentity package, PackageChangeAction action) =>
            (
                await PackageChangeModel.TryParse(
                    app,
                    $"{package.Id}/{package.Version}",
                    action,
                    CancellationToken.None
                )
            )?.DisplayName;
    }

    [AvaloniaTest]
    public async Task Downloading_names_the_package_instead_of_its_file()
    {
        _cleanup.Add(Helper.GetNupkgFilePath(_package.Id, "1.0.0"));
        using var store = new ServedPackage(_package, TestPackages.CreateExtensionNupkg(_package));
        using var http = new HttpClient(store, disposeHandler: false);
        await using var app = new BeutlApiApplication(
            http,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig(),
            () => new HttpClient(store, disposeHandler: false)
        );
        var download = new DownloadTaskModel(
            CreateChange(_package.Id, "Comment overlay", PackageChangeAction.Install),
            app
        );

        Assert.That(await download.Run(CancellationToken.None), Is.True, download.ErrorMessage.Value);

        Assert.That(
            download.DownloadMessage.Value,
            Is.EqualTo(string.Format(PackageToolsStrings.Downloaded_XXX, "Comment overlay"))
        );
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Uninstalling_names_the_package_whether_its_files_go_or_not(bool deletable)
    {
        using var http = new HttpClient();
        await using BeutlApiApplication app = CreateApp(http);
        string directory = TestPackages
            .CreateExtracted(_package, data: false, cleanup: _cleanup, title: Title)
            .InstalledPath!;
        app.GetResource<InstalledPackageRepository>().UpgradePackagesAndDeferNotifications(_package)();
        var uninstall = new UninstallViewModel(
            app,
            new ChangesModel(),
            CreateChange(_package.Id, "Comment overlay", PackageChangeAction.Uninstall)
        );

        RunWithFiles(directory, deletable, () => uninstall.Run(CancellationToken.None));

        Assert.That(uninstall.Succeeded.Value, Is.EqualTo(deletable));
        if (deletable)
            Assert.That(
                uninstall.Message.Value,
                Is.EqualTo(string.Format(PackageToolsStrings.Uninstalled_XXX, "Comment overlay"))
            );
        else
            Assert.That(uninstall.ErrorMessage.Value.Split('\n'), Does.Contain("- Comment overlay"));
    }

    // An extension's old version is left over beside a library, which has no other name than its ID.
    [AvaloniaTest]
    public async Task Cleaning_names_what_has_a_name_and_tells_the_versions_apart()
    {
        using var http = new HttpClient();
        await using BeutlApiApplication app = CreateApp(http);
        var current = new PackageIdentity(_package.Id, NuGetVersion.Parse("2.0.0"));
        var library = new PackageIdentity($"ToolsNameDisplay.{Guid.NewGuid():N}", NuGetVersion.Parse("3.0.0"));
        string old = TestPackages
            .CreateExtracted(_package, data: false, cleanup: _cleanup, title: Title)
            .InstalledPath!;
        TestPackages.CreateExtracted(current, data: false, cleanup: _cleanup, title: Title);
        TestPackages.CreateExtracted(library, data: false, cleanup: _cleanup);
        app.GetResource<InstalledPackageRepository>().UpgradePackagesAndDeferNotifications(current)();

        var clean = new CleanViewModel(app);
        // Other tests share this home, so nothing they left behind is deleted here.
        foreach (CleanPackage item in clean.Items)
        {
            item.Condition.Value = item.Package.Equals(_package);
        }

        Assert.Multiple(() =>
        {
            Assert.That(
                clean.Items.Single(item => item.Package.Equals(_package)).DisplayName,
                Is.EqualTo($"{Title} 1.0.0")
            );
            Assert.That(
                clean.Items.Single(item => item.Package.Equals(library)).DisplayName,
                Is.EqualTo($"{library.Id} 3.0.0")
            );
        });

        RunWithFiles(old, deletable: false, () => clean.Run(CancellationToken.None));

        Assert.That(clean.ErrorMessage.Value.Split('\n'), Does.Contain($"- {Title} 1.0.0"));
    }

    [AvaloniaTest]
    public async Task A_license_is_shown_with_the_name_of_its_package()
    {
        using var http = new HttpClient();
        await using BeutlApiApplication app = CreateApp(http);
        TestPackages.CreateExtracted(_package, data: false, cleanup: _cleanup, title: Title);
        using var reader = new PackageArchiveReader(
            new MemoryStream(TestPackages.CreateExtensionNupkg(_package, requireLicenseAcceptance: true))
        );
        var context = new PackageInstallContext(_package.Id, "1.0.0", "");
        context.LicensesRequiringApproval.Add((_package, reader.NuspecReader.GetLicenseMetadata()!));

        var licenses = new AcceptLicenseTaskModel(app, context);

        Assert.That(licenses.Licenses.Value!.Single().DisplayName, Is.EqualTo($"{Title} 1.0.0"));
    }

    private static PackageChangeModel CreateChange(string id, string name, PackageChangeAction action) =>
        new(id, NuGetVersion.Parse("1.0.0"), name, true, action) { Publisher = "publisher" };

    // Runs the action while the files of the package can be read but, unless deletable, not deleted.
    private static void RunWithFiles(string directory, bool deletable, Action action)
    {
        if (deletable)
        {
            action();
        }
        else if (OperatingSystem.IsWindows())
        {
            using FileStream _ = File.Open(
                Directory.GetFiles(directory, "*.nuspec").Single(),
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read
            );
            action();
        }
        else
        {
            UnixFileMode original = File.GetUnixFileMode(directory);
            File.SetUnixFileMode(directory, original & ~UnixFileMode.UserWrite);
            try
            {
                action();
            }
            finally
            {
                File.SetUnixFileMode(directory, original);
            }
        }
    }

    private static BeutlApiApplication CreateApp(HttpClient http) =>
        new(
            http,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );

    private sealed class UnreachableStore : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}
