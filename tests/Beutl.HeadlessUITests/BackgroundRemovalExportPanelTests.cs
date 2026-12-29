using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.OutputTab;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels.Export;
using Beutl.Views.Export;

namespace Beutl.HeadlessUITests;

// What the export panel says while the removal of a background that it exports is not analyzed.
[TestFixture]
public sealed class BackgroundRemovalExportPanelTests
{
    [TearDown]
    public void RemoveEncoders() => ExportPanelHarness.RemoveEncoders();

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_panel_says_what_is_analyzed_first_and_how_long_that_takes_until_it_is_done()
    {
        using var theme = new DarkBorderTheme();
        await TestReset.ResetShellAsync();
        using var host = new BackgroundRemovalTestHost();
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("background-export", seconds: 2, filled: 0);
        harness.Panel.Close();
        await TestShell.AddElementAsync(
            harness.Editor,
            () =>
            {
                var video = host.CreateVideoObject("猫とコーヒー");
                ((FilterEffectGroup)video.FilterEffect.Value!).Children.Add(new BackgroundRemoval());
                return video;
            },
            MediaTime.Zero, MediaTime.FromSeconds(2));
        harness.Scene.Children[0].Name.Value = "猫とコーヒー";
        // A few frames, which tell how long one takes.
        host.Models.Allow(10);
        await harness.OpenPanelAsync();
        // 52 of the 62 frames at 6.4 s each, written as the panel writes the time of an export.
        await WaitAsync(harness, () => harness.Panel.TimeText.Value == "解析 約5分33秒");

        var view = new ExportPanelView { DataContext = harness.Panel };
        var window = new Window { Content = view, Width = 440, Height = 700 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(10);
            HeadlessCapture.SaveIfRequested(window, "BackgroundRemoval", "export-panel");

            Assert.Multiple(() =>
            {
                Assert.That(harness.Notices, Does.Contain("「猫とコーヒー」の背景除去の解析が残っています。書き出しの前に解析します。"));
                Assert.That(harness.Panel.Notices.Single(notice => notice.IsPending).IsWarning, Is.False);
                Assert.That(harness.Panel.CanExport.Value, Is.True, "the analysis does not keep the export from starting");
            });

            // A sound has no background, also when the analysis is looked at again.
            await harness.SelectAsync(ExportPurpose.Audio);
            await harness.Panel.RefreshAnalysisAsync();
            Assert.That(harness.Panel.Notices.Any(notice => notice.IsPending), Is.False);
            Assert.That(harness.Panel.TimeText.Value, Does.Not.Contain("解析"));
            await harness.SelectAsync(ExportPurpose.Mp4);
            await WaitAsync(harness, () => harness.Panel.Notices.Any(notice => notice.IsPending));

            host.Models.Open();
            await WaitAsync(harness, () => harness.Panel.Notices.All(notice => !notice.IsPending));
            Assert.That(harness.Panel.TimeText.Value, Does.Not.Contain("解析"));
        }
        finally
        {
            window.Close();
            harness.Panel.Close();
        }
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public void The_analysis_is_a_stage_of_its_own_in_the_queue()
    {
        using var theme = new DarkBorderTheme();

        Assert.Multiple(() =>
        {
            Assert.That(
                ExportFormat.Progress(new OutputProgress(OutputStage.Analyzing, 0.43)),
                Is.EqualTo("背景を解析中 43%"));
            Assert.That(
                ExportFormat.Progress(new OutputProgress(OutputStage.Analyzing, 0.43, TimeSpan.FromMinutes(4))),
                Is.EqualTo("背景を解析中 43% ・ 残り4分"));
        });
    }

    private static Task WaitAsync(ExportPanelHarness harness, Func<bool> condition)
        => HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return harness.Panel.Checking.IsCompleted && condition();
        }, BackgroundRemovalTestHost.Limit);
}
