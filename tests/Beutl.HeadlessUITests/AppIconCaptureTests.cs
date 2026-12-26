using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Controls.Styling.Themes;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

// Produces PNG captures of the app icon setting (#5455) for the pull request, in English.
[TestFixture, NonParallelizable]
[Explicit("Produces PNG captures for manual design review; not a regression test.")]
public sealed class AppIconCaptureTests
{
    private CultureInfo? _culture;
    private CultureInfo? _uiCulture;
    private ThemeVariant? _variant;

    [SetUp]
    public void UseEnglish()
    {
        (_culture, _uiCulture) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        _variant = Application.Current!.RequestedThemeVariant;
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
    }

    [TearDown]
    public void PutThingsBack()
    {
        (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (_culture!, _uiCulture!);
        Application.Current!.RequestedThemeVariant = _variant;
        AppIconAssets.Apply(Application.Current.Resources, AppIconVariant.Dark);
    }

    [AvaloniaTest]
    [TestCase("Dark", false)]
    [TestCase("Dark", true)]
    [TestCase("Light", false)]
    public async Task Capture_the_settings_row(string theme, bool open)
    {
        UseTheme(theme);
        using var viewModel = new ViewSettingsPageViewModel(
            new ViewConfig { AppIcon = { Value = AppIconMode.FollowTheme } }
        );
        var page = new ViewSettingsPage { DataContext = viewModel };
        var window = new Window
        {
            Content = page,
            Width = 900,
            Height = open ? 420 : 330,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Settle();
            if (open)
            {
                ComboBox combo =
                    page.GetLogicalDescendants()
                        .OfType<OptionsDisplayItem>()
                        .Single(item => Equals(item.Header, SettingsStrings.AppIcon))
                        .ActionButton as ComboBox
                    ?? throw new InvalidOperationException("The row has no combo box.");
                combo.IsDropDownOpen = true;
                await Task.Delay(500);
            }

            HeadlessTestHelpers.Render(5);
            ThemeCaptureTests.Capture(window, $"settings-row-{theme.ToLowerInvariant()}{(open ? "-open" : "")}.png");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase("Dark", "Dark")]
    [TestCase("Dark", "Light")]
    [TestCase("Light", "Dark")]
    [TestCase("Light", "Light")]
    public async Task Capture_the_title_bar(string theme, string icon)
    {
        UseTheme(theme);
        AppIconAssets.Apply(Application.Current!.Resources, Enum.Parse<AppIconVariant>(icon));
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true, withKeys: true);
        Window window = windows.WindowOf(windows[0]);
        if (MainWindows.FindMainView(window) is { } view)
            view.NotificationPanel.IsVisible = false;
        (window.Width, window.Height) = (1280, 760);
        HeadlessTestHelpers.Settle();
        HeadlessTestHelpers.Render(5);
        ThemeCaptureTests.Capture(
            window,
            $"title-bar-{theme.ToLowerInvariant()}-theme-{icon.ToLowerInvariant()}-icon.png"
        );
    }

    [AvaloniaTest]
    [TestCase("Dark", "Dark")]
    [TestCase("Light", "Light")]
    public void Capture_the_information_page(string theme, string icon)
    {
        UseTheme(theme);
        AppIconAssets.Apply(Application.Current!.Resources, Enum.Parse<AppIconVariant>(icon));
        var window = new Window
        {
            Content = new InformationPage(),
            Width = 900,
            Height = 260,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Settle();
            HeadlessTestHelpers.Render(5);
            ThemeCaptureTests.Capture(
                window,
                $"information-{theme.ToLowerInvariant()}-theme-{icon.ToLowerInvariant()}-icon.png"
            );
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private static void UseTheme(string theme)
    {
        if (theme == "Dark")
            ThemeCaptureTests.UseCaptureTheme(ThemeVariant.Dark, BeutlDarkBorderTheme.AccentColor);
        else
            ThemeCaptureTests.UseCaptureTheme(ThemeVariant.Light, null);
    }
}
