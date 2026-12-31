using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Editor.Components.MediaAnalysis;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Media;
using Beutl.Media.Mattes;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Export;
using Beutl.Views;
using Beutl.Views.Export;

namespace Beutl.HeadlessUITests;

// Where the editor shows the analysis of slow videos besides the panel of the element: the timeline, the title bar and the export.
[TestFixture]
public sealed class FrameInterpolationEditorTests
{
    [TearDown]
    public void RemoveEncoders() => ExportPanelHarness.RemoveEncoders();

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_timeline_and_the_title_bar_show_how_far_the_analysis_is()
    {
        using var theme = new DarkBorderTheme();
        await TestReset.ResetShellAsync();
        using var host = new FrameInterpolationTestHost();
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("slow-timeline");
        Element element = await AddVideoAsync(editor, scene, host, "散歩", layer: 0);
        Element other = await AddVideoAsync(editor, scene, host, "海", layer: 1);
        var window = new Window { Content = new EditView { DataContext = editor }, Width = 1200, Height = 800 };
        TitleBarStatusViewModel status = TestShell.MainViewModel.Status;
        try
        {
            window.Show();
            var session = (FrameInterpolationSession)editor.GetService(typeof(FrameInterpolationSession))!;
            // 12 of the 30 moments of the first element, whose second half of each pair of frames of the scene is between two of the video.
            host.Models.Allow(12);
            await WaitAsync(() => session.IsSettled && status.Analyses is [{ Ratio.Value: > 0.39 }, _]);
            HeadlessCapture.SaveIfRequested(window, "FrameInterpolation", "timeline");

            Assert.Multiple(() =>
            {
                Assert.That(status.Analyses.Select(row => row.Title.Value), Is.EqualTo(new[] { "フレーム補間　散歩", "フレーム補間　海" }));
                Assert.That(status.Analyses[0].Status.Value, Is.EqualTo("40%・残り約54秒"));
                Assert.That(status.Analyses[1].Status.Value, Is.EqualTo("順番待ち"));
                Assert.That(Parts(window, element)!.Sum(part => part.End - part.Start), Is.EqualTo(0.7).Within(0.03));
                Assert.That(Parts(window, other), Is.Not.Null);
            });

            status.Analyses[1].Stop();
            await WaitAsync(() => status.Analyses is [{ Title.Value: "フレーム補間　散歩" }]);
            host.Models.Open();
            await WaitAsync(() => status.Analyses.Count == 0 && Parts(window, element) == null);
            // What the user stopped stays as it is.
            Assert.That(Parts(window, other), Is.Not.Null);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_export_says_what_it_analyzes_first_and_how_long_that_takes()
    {
        using var theme = new DarkBorderTheme();
        await TestReset.ResetShellAsync();
        using var host = new FrameInterpolationTestHost();
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("slow-export", seconds: 2, filled: 0);
        harness.Panel.Close();
        await AddVideoAsync(harness.Editor, harness.Scene, host, "散歩", layer: 1);
        // A few moments, which tell how long one takes.
        host.Models.Allow(10);
        await harness.OpenPanelAsync();
        await WaitAsync(harness, () => harness.Panel.TimeText.Value == "解析 約1分");
        var window = new Window { Content = new ExportPanelView { DataContext = harness.Panel }, Width = 440, Height = 700 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(10);
            HeadlessCapture.SaveIfRequested(window, "FrameInterpolation", "export-panel");

            Assert.Multiple(() =>
            {
                Assert.That(harness.Notices, Does.Contain("「散歩」のフレーム補間の解析が残っています。書き出しの前に解析します。"));
                Assert.That(harness.Panel.CanExport.Value, Is.True, "the analysis does not keep the export from starting");
            });
            host.Models.Open();
            await WaitAsync(harness, () => harness.Panel.Notices.All(notice => !notice.IsPending));
        }
        finally
        {
            window.Close();
            harness.Panel.Close();
        }
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_export_says_that_this_computer_cannot_interpolate()
    {
        await TestReset.ResetShellAsync();
        using var host = new FrameInterpolationTestHost(isAvailable: false);
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("slow-unavailable", seconds: 2, filled: 0);
        harness.Panel.Close();
        await AddVideoAsync(harness.Editor, harness.Scene, host, "散歩", layer: 1);
        await harness.OpenPanelAsync();
        await WaitAsync(harness, () => harness.Notices.Contains("このパソコンでは「オプティカルフロー」を使えません"));

        Assert.That(harness.Panel.CanExport.Value, Is.True);
        harness.Panel.Close();
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public void The_analysis_of_motion_is_a_stage_of_its_own_in_the_queue()
        => Assert.That(
            ExportFormat.Progress(new OutputProgress(OutputStage.AnalyzingMotion, 0.43, TimeSpan.FromMinutes(4))),
            Is.EqualTo("動きを解析中 43% ・ 残り4分"));

    [TestCase(false)]
    [TestCase(true)]
    public void An_export_that_waits_for_a_model_shows_the_download(bool isMotion)
    {
        var downloading = new BackgroundMattePreparationProgress(0, 180, DownloadedBytes: 3, DownloadSize: 12) { IsMotion = isMotion };

        Assert.Multiple(() =>
        {
            Assert.That(SceneExport.DescribePreparation(downloading), Is.EqualTo(new OutputProgress(OutputStage.Downloading, 0.25)));
            Assert.That(
                SceneExport.DescribePreparation(downloading with { MadeFrames = 90, DownloadSize = null }),
                Is.EqualTo(new OutputProgress(isMotion ? OutputStage.AnalyzingMotion : OutputStage.Analyzing, 0.5)));
        });
    }

    private static async Task<Element> AddVideoAsync(
        EditViewModel editor, Scene scene, FrameInterpolationTestHost host, string name, int layer)
    {
        await TestShell.AddElementAsync(editor, () => host.CreateVideoObject(name), MediaTime.Zero, MediaTime.FromSeconds(2), layer);
        Element element = scene.Children.Single(item => item.ZIndex.Value == layer);
        element.Name.Value = name;
        return element;
    }

    private static IReadOnlyList<(double Start, double End)>? Parts(Window window, Element element)
        => (window.GetVisualDescendants().OfType<ElementView>()
            .FirstOrDefault(view => view.DataContext is ElementViewModel model && model.Model == element)?.DataContext as ElementViewModel)
            ?.AnalyzedParts.Value;

    private static Task WaitAsync(Func<bool> condition)
        => HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return condition();
        }, FrameInterpolationTestHost.Limit);

    private static Task WaitAsync(ExportPanelHarness harness, Func<bool> condition)
        => WaitAsync(() => harness.Panel.Checking.IsCompleted && condition());
}
