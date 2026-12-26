using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Rendering;

// flat_frames and content_dips on 160x90 scenes at 30 fps, rendered at full size. White stripes 4 px wide every
// 8 px put edges in nearly every tile; shifting them by 4 px changes nearly every pixel, as a cut does.
[TestFixture]
public sealed class CheckSceneTransitionTests
{
    private const int Width = 160;
    private const int Height = 90;
    private const double Frame = 1 / 30.0;

    private static readonly Color s_wipe = Color.FromRgb(20, 99, 108);

    private string _directory = null!;
    private DecoderRegistry _decoders = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = TestWorkspace.CreateDirectory();
        _decoders = new DecoderRegistry(new());
    }

    [Test]
    public async Task A_full_cover_between_two_samples_is_found_by_the_frames_probed_between_them()
    {
        // The wipe covers the frame from 1.4 s for three frames; the 0.25 s grid samples 1.25 s and 1.5 s only.
        Scene scene = CreateScene(3);
        AddStripes(scene, 0, 1.4, offset: 0);
        AddFlat(scene, 1.4, 3 * Frame);
        AddStripes(scene, 1.5, 1.5, offset: 4);

        CheckSceneResponse response = await AnalyzeAsync(
            scene,
            Options(SceneCheckCategories.FlatFrames, SceneCheckCategories.ContentDips)
        );
        CheckSceneResponse all = await AnalyzeAsync(scene, new SceneCheckOptions { RenderScale = 1 });

        SceneCheckFinding finding = response.Findings.Single(item => item.Code == SceneCheckCodes.FlatFrame);
        Assert.Multiple(() =>
        {
            Assert.That(finding.TimeRange, Is.EqualTo(new SceneCheckTimeRange(1.4, 1.467)));
            Assert.That(finding.SampleCount, Is.EqualTo(3));
            Assert.That(finding.ElementId, Is.Null);
            Assert.That(finding.Measured, Does.Contain("about 0.1 s"));
            Assert.That(finding.Detail, Does.Contain("wipe"));
            // Three frames are shorter than a content dip.
            Assert.That(response.Findings.Any(item => item.Code == SceneCheckCodes.ContentDip), Is.False);
            Assert.That(
                all.ChecksRun,
                Does.Contain(SceneCheckCategories.FlatFrames).And.Contain(SceneCheckCategories.ContentDips)
            );
            Assert.That(all.Findings.Select(item => item.Code), Does.Contain(SceneCheckCodes.FlatFrame));
        });
    }

    [Test]
    public async Task Flat_frames_at_the_window_edges_or_held_past_the_limit_are_left_out()
    {
        // A flat opening, a flat card held for 1.5 s, and a full cover of three frames from 3.2 s.
        Scene scene = CreateScene(4);
        AddFlat(scene, 0, 0.5);
        AddStripes(scene, 0.5, 0.5, offset: 0);
        AddFlat(scene, 1, 1.5);
        AddStripes(scene, 2.5, 0.7, offset: 4);
        AddFlat(scene, 3.2, 3 * Frame);
        AddStripes(scene, 3.3, 0.7, offset: 0);

        CheckSceneResponse response = await AnalyzeAsync(scene, Options(SceneCheckCategories.FlatFrames));
        CheckSceneResponse longer = await AnalyzeAsync(
            scene,
            Options(SceneCheckCategories.FlatFrames) with
            {
                TransitionMaxSeconds = 2,
            }
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                response.Findings.Select(item => item.TimeRange),
                Is.EqualTo(new[] { new SceneCheckTimeRange(3.2, 3.267) })
            );
            Assert.That(
                longer.Findings.Select(item => item.TimeRange),
                Is.EqualTo(new[] { new SceneCheckTimeRange(1, 2.467), new SceneCheckTimeRange(3.2, 3.267) })
            );
        });
    }

    [Test]
    public async Task Frames_with_much_less_detail_than_the_frames_around_them_are_a_content_dip()
    {
        // From 1.4 s for 0.4 s only the top fifth holds stripes; from 2.6 s the same happens for two frames,
        // which reads as part of the cut.
        Scene scene = CreateScene(4);
        AddStripes(scene, 0, 1.4, offset: 0);
        AddStripes(scene, 1.4, 0.4, offset: 0, height: 18);
        AddStripes(scene, 1.8, 0.8, offset: 4);
        AddStripes(scene, 2.6, 2 * Frame, offset: 4, height: 18);
        AddStripes(scene, 2.6 + (2 * Frame), 1.4 - (2 * Frame), offset: 0);

        CheckSceneResponse response = await AnalyzeAsync(
            scene,
            Options(SceneCheckCategories.FlatFrames, SceneCheckCategories.ContentDips)
        );

        SceneCheckFinding dip = response.Findings.Single(item => item.Code == SceneCheckCodes.ContentDip);
        Assert.Multiple(() =>
        {
            Assert.That(dip.TimeRange, Is.EqualTo(new SceneCheckTimeRange(1.4, 1.767)));
            Assert.That(dip.ElementId, Is.Null);
            Assert.That(dip.Measured, Does.Contain("about 0.4 s"));
            Assert.That(dip.Detail, Does.Contain("overlap the exit with the entrance"));
            Assert.That(response.Findings.Any(item => item.Code == SceneCheckCodes.FlatFrame), Is.False);
        });
    }

    [Test]
    public async Task A_sparse_card_held_past_the_limit_is_no_content_dip()
    {
        // The card is sparse for 1.5 s; the frames in its middle have richer frames within 1 s on both sides,
        // but the whole low stretch lasts longer than the limit.
        Scene scene = CreateScene(4);
        AddStripes(scene, 0, 1, offset: 0);
        AddStripes(scene, 1, 1.5, offset: 0, height: 18);
        AddStripes(scene, 2.5, 1.5, offset: 4);

        CheckSceneResponse held = await AnalyzeAsync(scene, Options(SceneCheckCategories.ContentDips));
        CheckSceneResponse longer = await AnalyzeAsync(
            scene,
            Options(SceneCheckCategories.ContentDips) with
            {
                TransitionMaxSeconds = 2,
            }
        );

        Assert.Multiple(() =>
        {
            Assert.That(held.Findings, Is.Empty);
            Assert.That(
                longer.Findings.Single(item => item.Code == SceneCheckCodes.ContentDip).TimeRange,
                Is.EqualTo(new SceneCheckTimeRange(1, 2.467))
            );
        });
    }

    [Test]
    public async Task A_blank_gap_only_the_probes_see_is_a_flat_frame()
    {
        // From 1.4 s an Element covers three frames but draws nothing visible, as a fully transparent wipe does, so
        // the timeline has no gap to sample. The 0.25 s grid samples 1.25 s and 1.5 s, so only the probes between
        // them see the blank frames, which blank_frames, reading the grid, cannot report. On a grid of one frame
        // the samples see them, and they stay blank_span's alone unless blank_frames is not asked for.
        Scene scene = CreateScene(3);
        AddStripes(scene, 0, 1.4, offset: 0);
        CheckSceneTestHelpers
            .AddElement(scene, 1.4, 3 * Frame)
            .AddObject(CheckSceneTestHelpers.CreateFullFrameRect(Width, Height, Color.FromArgb(0, 0, 0, 0)));
        AddStripes(scene, 1.4 + (3 * Frame), 1.6 - (3 * Frame), offset: 4);

        CheckSceneResponse coarse = await AnalyzeAsync(scene, new SceneCheckOptions { RenderScale = 1 });
        CheckSceneResponse fine = await AnalyzeAsync(
            scene,
            new SceneCheckOptions { RenderScale = 1, SampleIntervalSeconds = Frame }
        );
        CheckSceneResponse fineFlatOnly = await AnalyzeAsync(
            scene,
            Options(SceneCheckCategories.FlatFrames) with
            {
                SampleIntervalSeconds = Frame,
            }
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                coarse.Findings.Single(item => item.Code == SceneCheckCodes.FlatFrame).TimeRange,
                Is.EqualTo(new SceneCheckTimeRange(1.4, 1.467))
            );
            Assert.That(coarse.Findings.Any(item => item.Code == SceneCheckCodes.BlankSpan), Is.False);
            Assert.That(fine.Findings.Any(item => item.Code == SceneCheckCodes.BlankSpan), Is.True);
            Assert.That(fine.Findings.Any(item => item.Code == SceneCheckCodes.FlatFrame), Is.False);
            Assert.That(
                fineFlatOnly.Findings.Single(item => item.Code == SceneCheckCodes.FlatFrame).TimeRange,
                Is.EqualTo(new SceneCheckTimeRange(1.4, 1.467))
            );
        });
    }

    [Test]
    public void Probes_in_a_long_gap_are_picked_by_frame_number()
    {
        var rate = new Rational(60);
        List<MediaTime>? hours = SceneCheckAnalyzer.PickFramesBetween(
            MediaTime.Zero,
            MediaTime.FromSeconds(2 * 60 * 60),
            rate,
            maximum: 8,
            budget: 160
        );
        List<MediaTime>? quarter = SceneCheckAnalyzer.PickFramesBetween(
            MediaTime.FromSeconds(1.25),
            MediaTime.FromSeconds(1.5),
            new Rational(30),
            maximum: 8,
            budget: 160
        );
        List<MediaTime>? over = SceneCheckAnalyzer.PickFramesBetween(
            MediaTime.Zero,
            MediaTime.FromSeconds(10),
            rate,
            maximum: 8,
            budget: 7
        );

        Assert.Multiple(() =>
        {
            Assert.That(hours, Has.Count.EqualTo(8));
            Assert.That(hours![0], Is.EqualTo(MediaTime.FromFrames(1, rate)));
            Assert.That(hours[^1], Is.EqualTo(MediaTime.FromFrames((2 * 60 * 60 * 60) - 1, rate)));
            Assert.That(hours, Is.Ordered.And.Unique);
            // Every frame strictly between 1.25 s and 1.5 s at 30 fps.
            Assert.That(
                quarter,
                Is.EqualTo(Enumerable.Range(38, 7).Select(frame => MediaTime.FromFrames(frame, new Rational(30))))
            );
            Assert.That(over, Is.Null);
        });
    }

    private Scene CreateScene(double duration) =>
        CheckSceneTestHelpers.CreateScene(_directory, Width, Height, duration);

    private static void AddStripes(Scene scene, double start, double length, int offset, int height = Height)
    {
        Element element = CheckSceneTestHelpers.AddElement(scene, start, length);
        for (int x = offset; x < Width; x += 8)
        {
            RectShape stripe = CheckSceneTestHelpers.CreateFullFrameRect(4, height, Colors.White);
            stripe.Transform.Value = new TranslateTransform(x, 0);
            element.AddObject(stripe);
        }
    }

    private static void AddFlat(Scene scene, double start, double length) =>
        CheckSceneTestHelpers
            .AddElement(scene, start, length)
            .AddObject(CheckSceneTestHelpers.CreateFullFrameRect(Width, Height, s_wipe));

    private static SceneCheckOptions Options(params string[] checks) => new() { Checks = checks, RenderScale = 1 };

    private async ValueTask<CheckSceneResponse> AnalyzeAsync(Scene scene, SceneCheckOptions options) =>
        await CheckSceneTestHelpers.AnalyzeAsync(_decoders, scene, options);
}
