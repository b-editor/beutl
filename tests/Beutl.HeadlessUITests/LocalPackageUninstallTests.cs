using Avalonia.Headless.NUnit;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.ViewModels;
using Beutl.ViewModels.ExtensionsPages;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class LocalPackageUninstallTests
{
    // The library lists the newer file of the local source in place of the installed version it would replace.
    [AvaloniaTest]
    public async Task Uninstalling_a_row_read_from_the_local_source_removes_the_installed_version()
    {
        await TestReset.ResetShellAsync();
        using var registration = new AppRootFileBackup("installedPackages.json");
        using var queue = new AppRootFileBackup("packageChanges.json");
        using var http = new HttpClient();
        await using var app = new BeutlApiApplication(
            http,
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig
        );
        var cleanup = new List<string>();
        try
        {
            Directory.CreateDirectory(Helper.LocalSourcePath);
            PackageIdentity newer = TestPackages.CreateNupkg("LocalUninstall", "2.0.0", cleanup);
            var installed = new PackageIdentity(newer.Id, NuGetVersion.Parse("1.0.0"));
            string directory = TestPackages.CreateExtracted(installed, data: true, cleanup: cleanup).InstalledPath!;
            var repository = app.GetResource<InstalledPackageRepository>();
            repository.UpgradePackagesAndDeferNotifications(installed)();
            LocalPackage listed = app.GetResource<PackageManager>()
                .GetLocalSourcePackages()
                .Single(package => package.Name == newer.Id);
            MainViewModel main = TestShell.MainViewModel;
            using var row = new LocalUserPackageViewModel(listed, app, main.EditorService, main.ProjectService);

            await row.Uninstall.ExecuteAsync();

            Assert.That(repository.ExistsPackage(installed), Is.False);
            Assert.That(Directory.Exists(directory), Is.False);
        }
        finally
        {
            TestPackages.Delete(cleanup);
        }
    }
}
