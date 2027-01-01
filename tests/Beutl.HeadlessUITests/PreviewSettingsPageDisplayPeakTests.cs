using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Graphics.Backend.Vulkan;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.SettingsPages;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable] // uses the shared test app configuration
public sealed class PreviewSettingsPageDisplayPeakTests
{
    // The HDR preview takes the setting from the player, which reads the editor settings, and follows a change.
    [AvaloniaTest]
    public async Task Hdr_preview_follows_the_display_peak_setting()
    {
        await TestReset.ResetShellAsync();
        EditorConfig config = TestShell.Configuration.EditorConfig;
        float prior = config.DisplayPeakLuminance.Value;
        try
        {
            config.DisplayPeakLuminance.Value = 600f;
            EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("display-peak");
            // Unattached: headless cannot create the native child window, and the bindings need only the DataContext.
            var image = (HdrBitmapView)PreviewSurface.CreateImage(useHdr: true, "PreviewImage.Value");
            image.DataContext = editor.Player;
            Dispatcher.UIThread.RunJobs();
            Assert.That(image.DisplayPeakLuminance, Is.EqualTo(600f));

            config.DisplayPeakLuminance.Value = 0f;
            Dispatcher.UIThread.RunJobs();
            Assert.That(image.DisplayPeakLuminance, Is.Zero);
        }
        finally
        {
            config.DisplayPeakLuminance.Value = prior;
        }
    }

    // The override goes to the editor settings, which keep it within what PQ carries, and the description names what
    // the display reports, so the user can tell whether its peak needs overriding.
    [AvaloniaTest]
    public void Peak_override_round_trips_and_the_description_names_the_reported_display()
    {
        EditorConfig config = TestShell.Configuration.EditorConfig;
        float prior = config.DisplayPeakLuminance.Value;
        try
        {
            using var viewModel = new PreviewSettingsPageViewModel(config);

            viewModel.DisplayPeakLuminance.Value = "600";
            Assert.That(config.DisplayPeakLuminance.Value, Is.EqualTo(600f));

            viewModel.DisplayPeakLuminance.Value = 486.25f.ToString(CultureInfo.CurrentCulture);
            Assert.That(config.DisplayPeakLuminance.Value, Is.EqualTo(486.25f));
            viewModel.DisplayPeakLuminance.Value = "NaN";
            Assert.That(config.DisplayPeakLuminance.Value, Is.EqualTo(486.25f));

            viewModel.DisplayPeakLuminance.Value = "20000";
            Assert.That(config.DisplayPeakLuminance.Value, Is.EqualTo(10000f));
            viewModel.DisplayPeakLuminance.Value = "bright";
            Assert.That(config.DisplayPeakLuminance.Value, Is.EqualTo(10000f));
            viewModel.ShowDisplayPeakLuminance();
            Assert.That(viewModel.DisplayPeakLuminance.Value, Is.EqualTo("10000"));

            viewModel.DisplayPeakLuminance.Value = viewModel.DisplayPeakLuminances[0];
            Assert.That(config.DisplayPeakLuminance.Value, Is.Zero);
            Assert.That(viewModel.DisplayPeakLuminance.Value, Is.EqualTo(Strings.Automatic));

            viewModel.ShowReportedDisplay(new HdrDisplayReport(SdrWhiteNits: 80f, PeakNits: 486f));
            Assert.That(viewModel.DisplayPeakLuminanceDescription.Value,
                Does.StartWith(SettingsStrings.DisplayPeakLuminance_Description)
                    .And.EndWith(string.Format(SettingsStrings.DisplayPeakLuminance_Reported, 486f, 80f)));

            viewModel.ShowReportedDisplay(null);
            Assert.That(viewModel.DisplayPeakLuminanceDescription.Value,
                Does.StartWith(SettingsStrings.DisplayPeakLuminance_Description)
                    .And.EndWith(SettingsStrings.DisplayPeakLuminance_NotHdr));
        }
        finally
        {
            config.DisplayPeakLuminance.Value = prior;
        }
    }

    // The row shows only where the override applies, which is Windows. With BEUTL_HEADLESS_CAPTURE_DIR set, the
    // shown row is captured for design review.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void Peak_override_row_shows_only_where_it_applies(bool supported)
    {
        EditorConfig config = TestShell.Configuration.EditorConfig;
        float prior = config.DisplayPeakLuminance.Value;
        config.DisplayPeakLuminance.Value = 1000f;
        using var viewModel = new PreviewSettingsPageViewModel(config) { IsDisplayPeakLuminanceSupported = supported };
        var page = new PreviewSettingsPage { DataContext = viewModel };
        var window = new Window { Content = page, Width = 900, Height = 700, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            // Only Windows reads the display; elsewhere the description shows what it is given.
            if (!OperatingSystem.IsWindows())
                viewModel.ShowReportedDisplay(new HdrDisplayReport(SdrWhiteNits: 80f, PeakNits: 486f));
            HeadlessTestHelpers.Render(3);

            OptionsDisplayItem row = page.GetVisualDescendants().OfType<OptionsDisplayItem>()
                .Single(x => Equals(x.Header, SettingsStrings.DisplayPeakLuminance));
            Assert.That(row.IsEffectivelyVisible, Is.EqualTo(supported));
            if (!supported)
                return;

            row.BringIntoView();
            HeadlessTestHelpers.Render(3);
            Assert.That(((ComboBox)row.ActionButton!).Text, Is.EqualTo("1000"));
            Assert.That(row.Description, Is.EqualTo(viewModel.DisplayPeakLuminanceDescription.Value));
            HeadlessCapture.SaveIfRequested(window, nameof(PreviewSettingsPageDisplayPeakTests), "display-peak");
        }
        finally
        {
            window.Close();
            config.DisplayPeakLuminance.Value = prior;
        }
    }
}
