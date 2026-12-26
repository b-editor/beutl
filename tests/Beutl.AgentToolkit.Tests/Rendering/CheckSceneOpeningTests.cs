using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Rendering;

[TestFixture]
public sealed class CheckSceneOpeningTests
{
    private string _directory = null!;
    private DecoderRegistry _decoders = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = TestWorkspace.CreateDirectory();
        _decoders = new DecoderRegistry(new());
    }

    [Test]
    public async Task A_still_opening_reports_opening_low_motion_with_zero_peak()
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 2);
        Element element = CheckSceneTestHelpers.AddElement(scene, 0, 2);
        element.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White));

        CheckSceneResponse response = await AnalyzeAsync(scene, OpeningOptions());

        Assert.Multiple(() =>
        {
            SceneCheckOpeningMotion summary = response.OpeningMotion!;
            Assert.That(summary.TimeRange, Is.EqualTo(new SceneCheckTimeRange(0, 2)));
            Assert.That(summary.SampleCount, Is.EqualTo(20));
            Assert.That(summary.SampleIntervalSeconds, Is.EqualTo(0.1));
            Assert.That(summary.AverageChangedPixelRatio, Is.EqualTo(0));
            Assert.That(summary.PeakChangedPixelRatio, Is.EqualTo(0));
            SceneCheckFinding finding = response.Findings.Single(f => f.Code == SceneCheckCodes.OpeningLowMotion);
            Assert.That(finding.ElementId, Is.Null);
            Assert.That(finding.TimeRange, Is.EqualTo(new SceneCheckTimeRange(0, 2)));
            Assert.That(finding.Measured, Does.Contain("0"));
            Assert.That(finding.Reference, Does.Contain("0.01"));
            Assert.That(finding.Reference, Does.Contain("0.1"));
            Assert.That(finding.Reference, Does.Contain("48"));
        });
    }

    [Test]
    public async Task The_peak_is_compared_with_the_threshold_before_it_is_rounded()
    {
        // 16 of 14400 pixels change, a ratio of 0.00111 that is shown as 0.0011.
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 2);
        Element element = CheckSceneTestHelpers.AddElement(scene, 1, 1);
        element.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(4, 4, Colors.White));

        CheckSceneResponse response = await AnalyzeAsync(
            scene,
            OpeningOptions() with
            {
                RenderScale = 1,
                OpeningChangedPixelRatioThreshold = 0.0011,
            }
        );

        Assert.Multiple(() =>
        {
            Assert.That(response.OpeningMotion!.PeakChangedPixelRatio, Is.EqualTo(0.0011));
            Assert.That(response.Findings.Any(f => f.Code == SceneCheckCodes.OpeningLowMotion), Is.False);
        });
    }

    [Test]
    public async Task A_moving_shape_raises_the_opening_change_and_reports_no_low_motion()
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 2);
        Element element = CheckSceneTestHelpers.AddElement(scene, 0, 2);
        var rect = new RectShape
        {
            Width = { Value = 30 },
            Height = { Value = 30 },
            Fill = { Value = new SolidColorBrush(Colors.White) },
        };
        var translate = new TranslateTransform();
        translate.X.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (0, -60, new LinearEasing()), (2, 60, new LinearEasing()))
        );
        rect.Transform.Value = translate;
        element.AddObject(rect);

        CheckSceneResponse response = await AnalyzeAsync(scene, OpeningOptions());

        Assert.Multiple(() =>
        {
            SceneCheckOpeningMotion summary = response.OpeningMotion!;
            Assert.That(summary.PeakChangedPixelRatio, Is.GreaterThan(0.01));
            Assert.That(summary.AverageChangedPixelRatio, Is.GreaterThan(0));
            Assert.That(summary.AverageChangedPixelRatio, Is.LessThanOrEqualTo(summary.PeakChangedPixelRatio));
            Assert.That(summary.PeakAtSeconds, Is.InRange(0, 2));
            Assert.That(response.Findings.Any(f => f.Code == SceneCheckCodes.OpeningLowMotion), Is.False);
        });
    }

    [Test]
    public async Task A_hard_cut_at_one_second_sets_the_peak_at_that_frame_without_low_motion()
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 2);
        Element first = CheckSceneTestHelpers.AddElement(scene, 0, 1);
        first.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.Red));
        Element second = CheckSceneTestHelpers.AddElement(scene, 1, 1);
        second.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.Blue));

        CheckSceneResponse response = await AnalyzeAsync(scene, OpeningOptions());

        Assert.Multiple(() =>
        {
            SceneCheckOpeningMotion summary = response.OpeningMotion!;
            Assert.That(summary.PeakAtSeconds, Is.EqualTo(1).Within(0.001));
            Assert.That(summary.PeakChangedPixelRatio, Is.GreaterThan(0.01));
            Assert.That(response.Findings.Any(f => f.Code == SceneCheckCodes.OpeningLowMotion), Is.False);
        });
    }

    [Test]
    public async Task A_window_starting_later_skips_opening_motion_and_warns()
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 2);
        Element element = CheckSceneTestHelpers.AddElement(scene, 0, 2);
        element.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White));

        CheckSceneResponse response = await AnalyzeAsync(scene, OpeningOptions(start: 0.5));

        Assert.Multiple(() =>
        {
            Assert.That(response.ChecksRun, Does.Not.Contain(SceneCheckCategories.OpeningMotion));
            Assert.That(response.OpeningMotion, Is.Null);
            Assert.That(response.Warnings, Has.Some.Contains("opening_motion"));
            Assert.That(response.Findings.Any(f => f.Code == SceneCheckCodes.OpeningLowMotion), Is.False);
        });
    }

    [Test]
    public async Task A_scene_shorter_than_the_opening_ends_the_opening_at_the_scene_end()
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 1);
        Element element = CheckSceneTestHelpers.AddElement(scene, 0, 1);
        element.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White));

        CheckSceneResponse response = await AnalyzeAsync(scene, OpeningOptions());

        Assert.Multiple(() =>
        {
            SceneCheckOpeningMotion summary = response.OpeningMotion!;
            Assert.That(summary.TimeRange, Is.EqualTo(new SceneCheckTimeRange(0, 1)));
            Assert.That(summary.SampleCount, Is.EqualTo(10));
            SceneCheckFinding finding = response.Findings.Single(f => f.Code == SceneCheckCodes.OpeningLowMotion);
            Assert.That(finding.TimeRange, Is.EqualTo(new SceneCheckTimeRange(0, 1)));
        });
    }

    [Test]
    public async Task A_five_fps_scene_samples_every_frame()
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 2, frameRate: 5);
        Element element = CheckSceneTestHelpers.AddElement(scene, 0, 2);
        element.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White));

        CheckSceneResponse response = await AnalyzeAsync(scene, OpeningOptions());

        Assert.Multiple(() =>
        {
            SceneCheckOpeningMotion summary = response.OpeningMotion!;
            Assert.That(summary.SampleCount, Is.EqualTo(10));
            Assert.That(summary.SampleIntervalSeconds, Is.EqualTo(0.2));
        });
    }

    [Test]
    public async Task Opening_motion_alone_keeps_response_sample_count_zero_and_does_not_change_static_stretches()
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 4);
        Element element = CheckSceneTestHelpers.AddElement(scene, 0, 4);
        element.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White));

        CheckSceneResponse openingOnly = await AnalyzeAsync(
            scene,
            new SceneCheckOptions { Checks = [SceneCheckCategories.OpeningMotion] }
        );
        CheckSceneResponse staticOnly = await AnalyzeAsync(
            scene,
            new SceneCheckOptions { Checks = [SceneCheckCategories.StaticStretches], SampleIntervalSeconds = 1 }
        );
        CheckSceneResponse both = await AnalyzeAsync(
            scene,
            new SceneCheckOptions
            {
                Checks = [SceneCheckCategories.StaticStretches, SceneCheckCategories.OpeningMotion],
                SampleIntervalSeconds = 1,
            }
        );

        Assert.Multiple(() =>
        {
            Assert.That(openingOnly.SampleCount, Is.EqualTo(0));
            Assert.That(openingOnly.OpeningMotion, Is.Not.Null);
            Assert.That(
                both.Findings.Where(f => f.Code == SceneCheckCodes.StaticStretch)
                    .Select(f => (f.Code, f.TimeRange, f.Measured, f.Reference)),
                Is.EqualTo(
                    staticOnly
                        .Findings.Where(f => f.Code == SceneCheckCodes.StaticStretch)
                        .Select(f => (f.Code, f.TimeRange, f.Measured, f.Reference))
                )
            );
        });
    }

    [Test]
    public async Task Fewer_than_two_opening_samples_leaves_opening_motion_out_of_checks_run()
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 0.05);
        Element element = CheckSceneTestHelpers.AddElement(scene, 0, 0.05);
        element.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White));

        CheckSceneResponse response = await AnalyzeAsync(scene, OpeningOptions());

        Assert.Multiple(() =>
        {
            Assert.That(response.ChecksRun, Does.Not.Contain(SceneCheckCategories.OpeningMotion));
            Assert.That(response.OpeningMotion, Is.Null);
            Assert.That(response.Warnings, Has.Some.Contains("opening_motion"));
            Assert.That(response.Findings.Any(f => f.Code == SceneCheckCodes.OpeningLowMotion), Is.False);
        });
    }

    private static SceneCheckOptions OpeningOptions(double start = 0) =>
        new() { Checks = [SceneCheckCategories.OpeningMotion], StartSeconds = start };

    private async ValueTask<CheckSceneResponse> AnalyzeAsync(Scene scene, SceneCheckOptions options) =>
        await CheckSceneTestHelpers.AnalyzeAsync(_decoders, scene, options);
}
