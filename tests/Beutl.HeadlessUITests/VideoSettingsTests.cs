using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Controls;
using Beutl.Extensions.FFmpeg.Decoding;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Graphics.Backend;
using Beutl.Language;
using Beutl.Media.Decoding;
using Beutl.Pages;
using Beutl.Pages.SettingsPages;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.SettingsPages;

namespace Beutl.HeadlessUITests;

// How video is read and written is on the performance page, and not among the settings of the extensions that people add.
[TestFixture]
public sealed class VideoSettingsTests
{
    [AvaloniaTest]
    public async Task The_settings_of_FFmpeg_are_on_the_performance_page_once_it_is_installed()
    {
        await TestReset.ResetShellAsync();
        var decoding = new FFmpegDecodingExtension();
        var encoding = new FFmpegControlledEncodingExtension();
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        using var components = new RuntimeComponentManager();
        var ffmpeg = new SampleFFmpeg();
        components.Register(ffmpeg);
        using var model = new PerformanceSettingsPageViewModel(
            TestShell.Configuration, null, new VideoSettingsViewModel(provider, components), new DecoderRegistry(TestShell.Configuration.ExtensionConfig));
        var page = new PerformanceSettingsPage { DataContext = model };
        var window = new Window { Content = page, Width = 800, Height = 900 };
        window.Show();
        try
        {
            HeadlessTestHelpers.Settle();
            Assert.That(Rows(page, SettingsStrings.VideoDecoding), Is.EqualTo(new[] { SettingsStrings.DecoderPriority }));
            Assert.That(Titles(page), Has.No.Member(SettingsStrings.VideoEncoding));

            await components.Installers.Single().InstallAsync(reinstall: false, CancellationToken.None);
            provider.AddExtensions(901, [decoding, encoding]);
            await HeadlessTestHelpers.WaitUntilAsync(() => model.Video!.ShowsDecoding.Value);
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(Rows(page, SettingsStrings.VideoDecoding),
                    Is.EqualTo(new[] { Strings.HardwareAcceleration, Strings.ThreadCount, SettingsStrings.DecoderPriority }));
                Assert.That(Rows(page, SettingsStrings.VideoEncoding), Is.EqualTo(new[] { Strings.HardwareAcceleration, Strings.ThreadCount }));
            });

            ComboBox hardware = Box(page, SettingsStrings.VideoDecoding, Strings.HardwareAcceleration);
            Assert.That(hardware.Items.Cast<string>().Take(2), Is.EqualTo(new[] { Strings.Automatic, Strings.Off }));
            hardware.SelectedIndex = 0;
            Assert.That(decoding.Settings.Acceleration.Value, Is.EqualTo(FFmpegDecodingSettings.AccelerationOptions.Auto));
            Assert.That(encoding.Settings.Acceleration.Value, Is.EqualTo(FFmpegEncodingSettings.AccelerationOptions.Software));

            ComboBox threads = Box(page, SettingsStrings.VideoEncoding, Strings.ThreadCount);
            Assert.That(threads.Text, Is.EqualTo(Strings.Automatic));
            threads.Text = "3";
            Assert.That(encoding.Settings.ThreadCount.Value, Is.EqualTo(3));
            threads.Text = "many";
            hardware.Focus();
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(encoding.Settings.ThreadCount.Value, Is.EqualTo(3));
                Assert.That(decoding.Settings.ThreadCount.Value, Is.EqualTo(-1));
            });
            threads.Text = Strings.Automatic;
            Assert.That(encoding.Settings.ThreadCount.Value, Is.EqualTo(-1));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void The_extensions_page_lists_the_settings_of_what_was_added_alone()
    {
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        provider.AddExtensions(901, [new FFmpegDecodingExtension(), new FFmpegControlledEncodingExtension()]);
        using var model = new ExtensionsSettingsPageViewModel(provider, TestShell.MainViewModel.AppServices);
        var page = new ExtensionsSettingsPage { DataContext = model };
        var window = new Window { Content = page, Width = 600, Height = 500 };
        window.Show();
        try
        {
            HeadlessTestHelpers.Render(3);
            Assert.That(model.Extensions, Is.Empty);
            Assert.That(page.GetVisualDescendants().OfType<OptionsDisplayItem>().Where(row => row.IsEffectivelyVisible).Select(SettingsDialog.FindTitle),
                Has.Member(SettingsStrings.Editor_Extension_Priority)
                    .And.No.Member(SettingsStrings.DecoderPriority).And.No.Member(SettingsStrings.ExtensionsSettings));
        }
        finally
        {
            window.Close();
        }
    }

    [Test]
    public void A_method_of_another_graphics_card_is_not_offered()
    {
        if (OperatingSystem.IsMacOS())
        {
            Assert.That(VideoSettingsViewModel.FindAccelerations([]), Is.EqualTo(new[] { "VideoToolbox" }));
            return;
        }

        string[] intel = [.. VideoSettingsViewModel.FindAccelerations([new GraphicsDeviceInfo("Intel(R) UHD Graphics", GraphicsDeviceType.Integrated, "1.3", 0)])];
        Assert.That(intel, Has.Member("QSV").And.No.Member("CUDA").And.No.Member("VideoToolbox"));
    }

    private static IEnumerable<string?> Titles(Control page)
        => page.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text);

    // The rows of the group below a title.
    private static OptionsDisplayItem[] Group(Control page, string section)
    {
        TextBlock title = page.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == section);
        var panel = (Panel)title.Parent!;
        return [.. panel.Children[panel.Children.IndexOf(title) + 1].GetVisualDescendants().OfType<OptionsDisplayItem>().Where(row => row.IsEffectivelyVisible)];
    }

    private static IEnumerable<string?> Rows(Control page, string section) => Group(page, section).Select(SettingsDialog.FindTitle);

    private static ComboBox Box(Control page, string section, string row)
        => (ComboBox)Group(page, section).Single(item => SettingsDialog.FindTitle(item) == row).ActionButton!;

    private sealed class SampleFFmpeg : RuntimeComponent
    {
        private volatile bool _isInstalled;

        public override string Id => "ffmpeg";

        public override string DisplayName => "FFmpeg";

        public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken)
            => Task.FromResult(_isInstalled ? new RuntimeComponentInfo("8.0", "ffmpeg") : null);

        public override Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
        {
            _isInstalled = true;
            return Task.CompletedTask;
        }
    }
}
