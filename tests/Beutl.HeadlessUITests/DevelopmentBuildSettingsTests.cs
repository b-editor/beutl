using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Controls;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;

namespace Beutl.HeadlessUITests;

// The extension settings list the development builds that load at startup, each with the folder it was built in, and
// remove one in a click (b-editor/beutl#5431).
[TestFixture, NonParallelizable]
public sealed class DevelopmentBuildSettingsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    [AvaloniaTest]
    public async Task The_extension_settings_list_development_builds_and_remove_one()
    {
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"dev-settings-{Guid.NewGuid():N}");
        string developmentRoot = Path.Combine(root, "dev");
        string sepia = CopyBuild(root, developmentRoot, "SepiaTint");
        CopyBuild(root, developmentRoot, "GlowKit");
        var reloader = new DevelopmentExtensionReloader(
            DevelopmentExtensionReloadTests.CreatePackageManager(),
            new InstalledPackageRepository(),
            TestShell.Editor,
            notifications: null,
            developmentRoot
        );
        using var viewModel = new ExtensionsSettingsPageViewModel(
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.MainViewModel.AppServices,
            TestShell.Configuration,
            reloader
        );
        var page = new ExtensionsSettingsPage { DataContext = viewModel };
        var window = new Window
        {
            Content = page,
            Width = 900,
            Height = 640,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, nameof(DevelopmentBuildSettingsTests), "development-builds");
            OptionsDisplayItem[] rows = Rows(page);

            Assert.Multiple(() =>
            {
                Assert.That(rows.Select(row => row.Header), Is.EqualTo(new[] { "GlowKit", "SepiaTint" }));
                Assert.That(rows[1].Description, Is.EqualTo(sepia));
                Assert.That(rows.All(row => row.IsEffectivelyVisible), Is.True);
            });

            HeadlessTestHelpers.Click(
                rows[1]
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button => Equals(button.Content, Strings.Remove)),
                move: true,
                ticks: 3
            );
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return Rows(page).Length == 1;
                },
                s_timeout,
                "The removed build stays listed."
            );

            Assert.Multiple(() =>
            {
                Assert.That(Rows(page).Single().Header, Is.EqualTo("GlowKit"));
                Assert.That(Directory.Exists(Path.Combine(developmentRoot, "SepiaTint")), Is.False);
                Assert.That(
                    DevelopmentExtensions.List(developmentRoot).Select(build => build.Name),
                    Is.EqualTo(new[] { "GlowKit" })
                );
            });

            await viewModel.DevelopmentBuilds.Single().Remove.ExecuteAsync();
            HeadlessTestHelpers.Render(3);
            Assert.That(
                page.GetVisualDescendants()
                    .OfType<ItemsControl>()
                    .Single(list => list.Name == "DevelopmentBuildList")
                    .IsEffectivelyVisible,
                Is.False,
                "With no build left, the section hides."
            );
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // An agent loads a build while the page is shown, and the page lists it.
    [AvaloniaTest]
    public async Task A_build_loaded_while_the_page_is_shown_is_listed()
    {
        string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"dev-settings-live-{Guid.NewGuid():N}");
        string developmentRoot = Path.Combine(root, "dev");
        CopyBuild(root, developmentRoot, "GlowKit");
        string build = DevelopmentExtensionReloadTests.Compile(root, "v1");
        PackageManager packages = DevelopmentExtensionReloadTests.CreatePackageManager();
        var reloader = new DevelopmentExtensionReloader(
            packages,
            new InstalledPackageRepository(),
            TestShell.Editor,
            notifications: null,
            developmentRoot
        );
        using var viewModel = new ExtensionsSettingsPageViewModel(
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.MainViewModel.AppServices,
            TestShell.Configuration,
            reloader
        );
        var page = new ExtensionsSettingsPage { DataContext = viewModel };
        var window = new Window
        {
            Content = page,
            Width = 900,
            Height = 640,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);

            await reloader.ReloadAsync(build);
            HeadlessTestHelpers.Render(3);

            Assert.That(
                Rows(page).Select(row => row.Header),
                Is.EqualTo(new[] { DevelopmentExtensionReloadTests.Name, "GlowKit" })
            );
        }
        finally
        {
            window.Close();
            foreach (LocalPackage loaded in packages.FindLoadedPackage(DevelopmentExtensionReloadTests.Name))
                await packages.Unload(loaded);
            HeadlessTestHelpers.Settle();
        }
    }

    private static OptionsDisplayItem[] Rows(ExtensionsSettingsPage page) =>
        [
            .. page.GetVisualDescendants()
                .OfType<ItemsControl>()
                .Single(list => list.Name == "DevelopmentBuildList")
                .GetVisualDescendants()
                .OfType<OptionsDisplayItem>(),
        ];

    // A build output folder as `dotnet build` leaves it, copied as a reload copies it. Returns the build folder.
    private static string CopyBuild(string root, string developmentRoot, string name)
    {
        string build = Path.Combine(root, name, "bin", "Debug", "net11.0");
        Directory.CreateDirectory(build);
        File.WriteAllText(Path.Combine(build, $"{name}.dll"), "not loaded");
        DevelopmentExtensions.CopyBuild(developmentRoot, build, name);
        return Path.GetFullPath(build);
    }
}
