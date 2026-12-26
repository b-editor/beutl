using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Pages;
using Beutl.Pages.ExtensionsPages.DiscoverPages;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.ExtensionsPages.DiscoverPages;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class PackageInstallNavigationTests
{
    [AvaloniaTest]
    public async Task F5RefreshesPackageDetailsInTheWindowOpenedByAnInstallLink()
    {
        await TestReset.ResetShellAsync();
        using StoreHandler handler = CreateHandler();
        using var http = new HttpClient(handler);
        var configuration = TestShell.Configuration;
        await using var app = new BeutlApiApplication(
            http,
            new ExtensionProvider(configuration.ExtensionConfig),
            configuration.ViewConfig,
            configuration.UpdateConfig
        );
        using var owner = new ControlHost(new Window());
        Assert.That(
            PackageInstallRequest.TryParse("beutl://install?package=Beutl.Sample&version=1.2.3", out var request),
            Is.True
        );

        await App.OpenPackageAsync(
            request!,
            owner.Window.OwnedWindows,
            owner.Window,
            TestShell.MainViewModel,
            app,
            CancellationToken.None
        );
        ExtensionsPage window = owner.Window.OwnedWindows.OfType<ExtensionsPage>().Single();
        try
        {
            HeadlessTestHelpers.Render();
            var page = window.GetVisualDescendants().OfType<PackageDetailsPage>().Single();
            var details = (PackageDetailsPageViewModel)page.DataContext!;
            await HeadlessTestHelpers.WaitUntilAsync(details.Refresh.CanExecute);
            Assert.That(details.SelectedRelease.Value?.Version.Value, Is.EqualTo("1.2.3"));

            const string updatedDescription = "The package description was updated.";
            handler.Package = TestStore.CreatePackageResponse(details.Package.Name, updatedDescription);
            Assert.That(window.FindControl<TextBox>("searchTextBox")!.Focus(), Is.True);
            window.KeyPressQwerty(PhysicalKey.F5, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.F5, RawInputModifiers.None);

            await HeadlessTestHelpers.WaitUntilAsync(
                () => details.Package.Description.Value == updatedDescription && details.Refresh.CanExecute(),
                message: "F5 did not refresh the linked package's details."
            );
            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(window, nameof(PackageInstallNavigationTests), "package-link-refresh");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task LinkReceivedBeforeWindowLoadsOpensTheSelectedReleaseWithoutInstalling()
    {
        await TestReset.ResetShellAsync();
        using StoreHandler handler = CreateHandler();
        using var http = new HttpClient(handler);
        await using var app = new BeutlApiApplication(
            http,
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig
        );
        using var context = new ExtensionsPageViewModel(
            app,
            TestShell.MainViewModel.EditorService,
            TestShell.MainViewModel.ProjectService
        );
        var package = await app.GetResource<DiscoverService>().GetPackage("Beutl.Sample", CancellationToken.None);
        var window = new ExtensionsPage { DataContext = context };
        try
        {
            window.OpenPackage(package, "1.2.3");
            window.Show();
            HeadlessTestHelpers.Render();
            var page = window.GetVisualDescendants().OfType<PackageDetailsPage>().Single();
            var viewModel = (PackageDetailsPageViewModel)page.DataContext!;
            await viewModel.IsBusy.FirstAsync(busy => !busy).ToTask().WaitAsync(TimeSpan.FromSeconds(10));
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(viewModel.SelectedRelease.Value?.Version.Value, Is.EqualTo("1.2.3"));
                Assert.That(viewModel.LatestRelease.Value?.Version.Value, Is.EqualTo("2.0.0"));
                Assert.That(viewModel.IsInstallButtonVisible.Value, Is.True);
                Assert.That(handler.Requests.All(r => r.Method == HttpMethod.Get), Is.True);
                Assert.That(handler.Requests.Any(r => r.RequestUri!.AbsolutePath.Contains("download")), Is.False);
            });

            // A second click reuses the open dialog and selects that link's version.
            window.OpenPackage(package, "2.0.0");
            HeadlessTestHelpers.Render();
            page = window.GetVisualDescendants().OfType<PackageDetailsPage>().Single();
            viewModel = (PackageDetailsPageViewModel)page.DataContext!;
            await viewModel.IsBusy.FirstAsync(busy => !busy).ToTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(viewModel.SelectedRelease.Value?.Version.Value, Is.EqualTo("2.0.0"));
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task MissingRequestedVersionDoesNotFallBackToInstallingLatest()
    {
        await TestReset.ResetShellAsync();
        using StoreHandler handler = CreateHandler();
        using var http = new HttpClient(handler);
        await using var app = new BeutlApiApplication(
            http,
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig
        );
        var package = await app.GetResource<DiscoverService>().GetPackage("Beutl.Sample", CancellationToken.None);
        using var viewModel = new PackageDetailsPageViewModel(
            package,
            app,
            TestShell.MainViewModel.EditorService,
            TestShell.MainViewModel.ProjectService,
            "9.0.0"
        );
        await viewModel.IsBusy.FirstAsync(busy => !busy).ToTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.SelectedRelease.Value, Is.Null);
            Assert.That(viewModel.CanInstallOrUpdate.Value, Is.False);
            Assert.That(viewModel.IsVersionUnsupported.Value, Is.False);
            Assert.That(viewModel.IsInstallButtonVisible.Value, Is.False);
            Assert.That(viewModel.VersionSelectionError.Value, Does.Contain("9.0.0"));
        });
    }

    [AvaloniaTest]
    public async Task MissingRequestedVersionStillResolvesTheInstalledRelease()
    {
        await TestReset.ResetShellAsync();
        using StoreHandler handler = CreateHandler();
        using var http = new HttpClient(handler);
        await using var app = new BeutlApiApplication(
            http,
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig
        );
        var package = await app.GetResource<DiscoverService>().GetPackage("Beutl.Sample", CancellationToken.None);
        var repository = app.GetResource<InstalledPackageRepository>();
        var installed = new PackageIdentity(package.Name, NuGetVersion.Parse("1.2.3"));
        repository.UpgradePackagesAndDeferNotifications(installed)();
        using var context = new ExtensionsPageViewModel(
            app,
            TestShell.MainViewModel.EditorService,
            TestShell.MainViewModel.ProjectService
        );
        var window = new ExtensionsPage { DataContext = context };
        try
        {
            window.OpenPackage(package, "9.0.0");
            window.Show();
            HeadlessTestHelpers.Render();
            var page = window.GetVisualDescendants().OfType<PackageDetailsPage>().Single();
            var viewModel = (PackageDetailsPageViewModel)page.DataContext!;
            await viewModel.IsBusy.FirstAsync(busy => !busy).ToTask().WaitAsync(TimeSpan.FromSeconds(10));
            HeadlessTestHelpers.Settle();
            Assert.That(viewModel.CurrentRelease.Value?.Version.Value, Is.EqualTo("1.2.3"));
            var message = page.FindControl<TextBlock>("versionSelectionError")!;
            Assert.That(message.IsVisible, Is.True);
            Assert.That(message.Text, Does.Contain("9.0.0"));

            viewModel.Refresh.Execute();
            await viewModel.IsBusy.FirstAsync(busy => !busy).ToTask().WaitAsync(TimeSpan.FromSeconds(10));
            HeadlessTestHelpers.Render();
            Assert.That(message.IsVisible, Is.True);
            Assert.That(viewModel.SelectedRelease.Value, Is.Null);

            viewModel.SelectedRelease.Value = viewModel.AllReleases.Single(release => release.Version.Value == "2.0.0");
            Assert.That(viewModel.IsUpdateButtonVisible.Value, Is.True);
            Assert.That(message.IsVisible, Is.False);
            viewModel.Refresh.Execute();
            await viewModel.IsBusy.FirstAsync(busy => !busy).ToTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(viewModel.SelectedRelease.Value?.Version.Value, Is.EqualTo("2.0.0"));
            Assert.That(viewModel.VersionSelectionError.Value, Is.Null);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            repository.RemovePackage(installed);
        }
    }

    [AvaloniaTest]
    public async Task UpdateKeepsTheCompatibleVersionSelectedAtClick()
    {
        await TestReset.ResetShellAsync();
        using var registration = new AppRootFileBackup("installedPackages.json");
        using var queueFile = new AppRootFileBackup("packageChanges.json");
        using var handler = new StoreHandler(
            TestStore.CreatePackageResponse("Beutl.Selection"),
            TestStore.CreateReleaseResponse("3.0.0", targetVersion: $"({BeutlApplication.Version},)"),
            TestStore.CreateReleaseResponse("2.0.0"),
            TestStore.CreateReleaseResponse("1.0.0")
        );
        using var http = new HttpClient(handler);
        await using var app = new BeutlApiApplication(
            http,
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig
        );
        var package = await app.GetResource<DiscoverService>().GetPackage("Beutl.Selection", CancellationToken.None);
        app.GetResource<InstalledPackageRepository>()
            .UpgradePackagesAndDeferNotifications(new(package.Name, NuGetVersion.Parse("1.0.0")))();
        using var details = new PackageDetailsPageViewModel(
            package,
            app,
            TestShell.MainViewModel.EditorService,
            TestShell.MainViewModel.ProjectService
        );
        var window = new Window
        {
            Content = new PackageDetailsPage { DataContext = details },
            Width = 800,
            Height = 600,
        };
        try
        {
            window.Show();
            await HeadlessTestHelpers.WaitUntilAsync(() => details.IsUpdateButtonVisible.Value);
            Assert.That(details.SelectedRelease.Value?.Version.Value, Is.EqualTo("2.0.0"));
            Task update;
            using (await app.Lock.LockAsync())
            {
                update = details.Update.ExecuteAsync();
                details.SelectedRelease.Value = details.LatestRelease.Value;
            }
            await update;
            var queue = app.GetResource<PackageChangesQueue>();
            Assert.That(
                queue.GetInstalls(),
                Does.Contain(new PackageIdentity(package.Name, NuGetVersion.Parse("2.0.0")))
            );
            queue.Cancel(package.Name);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(details.IsVersionUnsupported.Value, Is.True);
                Assert.That(details.IsUpdateButtonVisible.Value, Is.False);
                Assert.That(details.Update.CanExecute(), Is.False);
            });
            HeadlessCapture.SaveIfRequested(window, nameof(PackageInstallNavigationTests), "unsupported-release");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private static StoreHandler CreateHandler() =>
        new(
            TestStore.CreatePackageResponse("Beutl.Sample", "An extension opened from the Beutl web store."),
            TestStore.CreateReleaseResponse("2.0.0", "Release notes"),
            TestStore.CreateReleaseResponse("1.2.3", "Release notes")
        );
}
