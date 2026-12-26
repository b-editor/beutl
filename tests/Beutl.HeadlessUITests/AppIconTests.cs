using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Pages.SettingsPages;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;
using Beutl.Views;
using FluentAvalonia.Styling;

namespace Beutl.HeadlessUITests;

// The app icon setting (#5455): how it resolves, the windows and images that show it, and the OS integrations.
[TestFixture, NonParallelizable]
public sealed class AppIconTests
{
    private readonly List<IDisposable> _disposables = [];

    [TearDown]
    public void PutTheDarkIconBack()
    {
        foreach (IDisposable disposable in _disposables)
            disposable.Dispose();

        _disposables.Clear();
        // The application is shared by the whole run, and its other tests expect the default icon.
        if (Application.Current is { } application)
            AppIconAssets.Apply(application.Resources, AppIconVariant.Dark);
    }

    [Test]
    [TestCase(AppIconMode.Dark, "Light", "Dark")]
    [TestCase(AppIconMode.Dark, "Dark", "Dark")]
    [TestCase(AppIconMode.Light, "Light", "Light")]
    [TestCase(AppIconMode.Light, "Dark", "Light")]
    [TestCase(AppIconMode.FollowTheme, "Light", "Light")]
    [TestCase(AppIconMode.FollowTheme, "Dark", "Dark")]
    [TestCase(AppIconMode.FollowTheme, null, "Dark")]
    // FluentAvalonia's high contrast variant is made from Light, as is an extension's variant made from it.
    [TestCase(AppIconMode.FollowTheme, "HighContrast", "Light")]
    [TestCase(AppIconMode.FollowTheme, "Paper", "Light")]
    [TestCase(AppIconMode.FollowTheme, "Midnight", "Dark")]
    // A value that a newer build wrote.
    [TestCase((AppIconMode)7, "Light", "Dark")]
    public void The_setting_resolves_against_the_theme_variant(AppIconMode mode, string? variant, string expected)
    {
        ThemeVariant? actual = variant switch
        {
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            "HighContrast" => FluentAvaloniaTheme.HighContrastTheme,
            "Paper" => new ThemeVariant("Paper", ThemeVariant.Light),
            "Midnight" => new ThemeVariant("Midnight", ThemeVariant.Dark),
            _ => null,
        };

        Assert.That(AppIconService.Resolve(mode, actual), Is.EqualTo(Enum.Parse<AppIconVariant>(expected)));
    }

    // Window.Icon is what each OS reads. MainWindow and SceneWindow are FAAppWindows, whose style key is FAAppWindow
    // and whose own Icon property is another one, so the rule has to reach Window.Icon through them too.
    [AvaloniaTest]
    public void Every_window_takes_the_chosen_icon()
    {
        var config = new ViewConfig();
        Start(config);
        Window[] windows =
        [
            HeadlessAppWindow.Create(static () => new SceneWindow()),
            HeadlessAppWindow.Create(static () => new KeyModifierMonitor()),
            new Window(),
        ];
        try
        {
            foreach (Window window in windows)
                window.Show();

            HeadlessTestHelpers.Render();
            AssertWindowIcons(windows, AppIconVariant.Dark);

            config.AppIcon.Value = AppIconMode.Light;
            Dispatcher.UIThread.RunJobs();
            AssertWindowIcons(windows, AppIconVariant.Light);

            config.AppIcon.Value = AppIconMode.Dark;
            Dispatcher.UIThread.RunJobs();
            AssertWindowIcons(windows, AppIconVariant.Dark);
        }
        finally
        {
            foreach (Window window in windows)
                window.Close();

            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void Follow_theme_follows_the_theme_variant()
    {
        var config = new ViewConfig { AppIcon = { Value = AppIconMode.FollowTheme } };
        var window = new Window();
        _disposables.Add(ThemeVariantScope.Use(ThemeVariant.Dark));
        Start(config);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            AssertWindowIcons([window], AppIconVariant.Dark);

            Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();
            AssertWindowIcons([window], AppIconVariant.Light);

            Application.Current.RequestedThemeVariant = ThemeVariant.Dark;
            Dispatcher.UIThread.RunJobs();
            AssertWindowIcons([window], AppIconVariant.Dark);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // The scene window's title bar has the same icon as the main window's, and the Information page has the logo.
    [AvaloniaTest]
    public void The_title_bar_and_the_information_page_show_the_chosen_icon()
    {
        var config = new ViewConfig();
        Start(config);
        SceneWindow sceneWindow = HeadlessAppWindow.Create(static () => new SceneWindow());
        var page = new InformationPage();
        var pageWindow = new Window
        {
            Content = page,
            Width = 900,
            Height = 700,
        };
        try
        {
            Image titleBarIcon = sceneWindow.View.FindControl<Image>("WindowIcon")!;
            sceneWindow.Show();
            pageWindow.Show();
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(titleBarIcon.Source, Is.SameAs(AppIconAssets.GetImage(AppIconVariant.Dark)));
                Assert.That(ImagesShowing(page, AppIconVariant.Dark), Is.EqualTo(1));
            });

            config.AppIcon.Value = AppIconMode.Light;
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(titleBarIcon.Source, Is.SameAs(AppIconAssets.GetImage(AppIconVariant.Light)));
                Assert.That(ImagesShowing(page, AppIconVariant.Light), Is.EqualTo(1));
                Assert.That(ImagesShowing(page, AppIconVariant.Dark), Is.Zero);
            });
        }
        finally
        {
            sceneWindow.Close();
            pageWindow.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // The integrations wait for the posted apply, get each change once, run where they ask to, and one that throws
    // stops neither the others nor the service.
    [AvaloniaTest]
    public async Task The_integrations_get_each_change_once()
    {
        var config = new ViewConfig();
        var onUIThread = new RecordingIntegration(runsOnUIThread: true);
        var onBackground = new RecordingIntegration(runsOnUIThread: false);
        var failing = new FailingIntegration();
        _disposables.Add(ThemeVariantScope.Use(ThemeVariant.Dark));
        AppIconService service = Start(config, failing, onUIThread, onBackground);
        Assert.That(onUIThread.Icons, Is.Empty, "The integrations wait for the posted apply.");

        Dispatcher.UIThread.RunJobs();
        config.AppIcon.Value = AppIconMode.Light;
        Dispatcher.UIThread.RunJobs();
        // Follow theme with the dark variant is the dark icon again; Dark is the same icon, so nothing more.
        config.AppIcon.Value = AppIconMode.FollowTheme;
        Dispatcher.UIThread.RunJobs();
        config.AppIcon.Value = AppIconMode.Dark;
        Dispatcher.UIThread.RunJobs();
        await service.BackgroundWork;

        AppIconVariant[] expected = [AppIconVariant.Dark, AppIconVariant.Light, AppIconVariant.Dark];
        Assert.Multiple(() =>
        {
            Assert.That(onUIThread.Icons, Is.EqualTo(expected));
            Assert.That(onBackground.Icons, Is.EqualTo(expected));
            Assert.That(failing.Calls, Is.EqualTo(3));
            Assert.That(onUIThread.OnUIThread, Is.All.True);
            Assert.That(onBackground.OnUIThread, Is.All.False);
        });
    }

    [AvaloniaTest]
    public void The_combo_box_and_the_setting_follow_each_other()
    {
        var config = new ViewConfig();
        using var viewModel = new ViewSettingsPageViewModel(config);
        Assert.That(viewModel.AppIcon.Value, Is.EqualTo((int)AppIconMode.Dark));

        viewModel.AppIcon.Value = (int)AppIconMode.FollowTheme;
        Assert.That(config.AppIcon.Value, Is.EqualTo(AppIconMode.FollowTheme));

        // The combo box's -1 while it has no selection is no choice.
        viewModel.AppIcon.Value = -1;
        Assert.That(config.AppIcon.Value, Is.EqualTo(AppIconMode.FollowTheme));

        config.AppIcon.Value = AppIconMode.Light;
        Assert.That(viewModel.AppIcon.Value, Is.EqualTo((int)AppIconMode.Light));
    }

    [AvaloniaTest]
    public void The_light_icons_ship_with_the_app()
    {
        Assert.Multiple(() =>
        {
            Assert.That(AppIconAssets.GetImage(AppIconVariant.Light).PixelSize, Is.EqualTo(new PixelSize(256, 256)));
            Assert.That(AssetLoader.Exists(new Uri("avares://Beutl.Controls/Assets/logo-light.ico")), Is.True);
        });

        // The macOS tile comes from assets/logos through a linked resource.
        using Stream stream = AssetLoader.Open(AppIconAssets.MacOSLightTile);
        using var tile = new Bitmap(stream);
        Assert.That(tile.PixelSize, Is.EqualTo(new PixelSize(1024, 1024)));
    }

    private AppIconService Start(ViewConfig config, params IAppIconPlatformIntegration[] integrations)
    {
        var service = new AppIconService(Application.Current!, config, integrations);
        _disposables.Add(service);
        service.Start();
        return service;
    }

    private static void AssertWindowIcons(IEnumerable<Window> windows, AppIconVariant expected)
    {
        WindowIcon icon = AppIconAssets.GetWindowIcon(expected);
        Assert.Multiple(() =>
        {
            foreach (Window window in windows)
                Assert.That(window.GetValue(Window.IconProperty), Is.SameAs(icon), window.GetType().Name);
        });
    }

    private static int ImagesShowing(Control root, AppIconVariant icon)
    {
        Bitmap bitmap = AppIconAssets.GetImage(icon);
        return root.GetLogicalDescendants().OfType<Image>().Count(image => ReferenceEquals(image.Source, bitmap));
    }

    private sealed class RecordingIntegration(bool runsOnUIThread) : IAppIconPlatformIntegration
    {
        public List<AppIconVariant> Icons { get; } = [];

        public List<bool> OnUIThread { get; } = [];

        public bool RunsOnUIThread => runsOnUIThread;

        public void Apply(AppIconVariant icon)
        {
            Icons.Add(icon);
            OnUIThread.Add(Dispatcher.UIThread.CheckAccess());
        }
    }

    private sealed class FailingIntegration : IAppIconPlatformIntegration
    {
        public int Calls { get; private set; }

        public bool RunsOnUIThread => true;

        public void Apply(AppIconVariant icon)
        {
            Calls++;
            throw new InvalidOperationException("The OS refused the icon.");
        }
    }
}
