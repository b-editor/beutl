using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Rendering;

[TestFixture]
public sealed class CheckSceneFlashTests
{
    private const int Width = 1920;
    private const int Height = 1080;
    private const int FrameRate = 60;

    private static readonly SceneCheckOptions s_flashOnly = new()
    {
        Checks = [SceneCheckCategories.Flashes],
        MaxSamples = 1,
        SampleIntervalSeconds = 2,
    };

    private string _directory = null!;
    private DecoderRegistry _decoders = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = TestWorkspace.CreateDirectory();
        _decoders = new DecoderRegistry(new());
    }

    [Test]
    public async Task Full_frame_flashes_are_measured_on_every_frame()
    {
        Scene scene = CreateScene(2);
        AddFlashingRectangle(scene, 0, 2);

        SceneCheckFinding finding = (await AnalyzeAsync(scene)).Findings.Single();
        Assert.Multiple(() =>
        {
            Assert.That(finding.Code, Is.EqualTo(SceneCheckCodes.FlashRate));
            Assert.That(finding.TimeRange, Is.EqualTo(new SceneCheckTimeRange(0, 2)));
            Assert.That(finding.Measured, Is.EqualTo("5 general flashes per second"));
            Assert.That(
                finding.Reference,
                Is.EqualTo(
                    "WCAG 2.3.1: at most three general and three red flashes in any one second, flashing over at least 25 % of the frame"
                )
            );
            Assert.That(finding.Detail, Is.EqualTo("Peak flashing share was 100.00 % of the frame."));
            Assert.That(finding.ElementId, Is.Null);
            Assert.That(finding.ObjectId, Is.Null);
        });
    }

    [TestCase(20)]
    [TestCase(10)]
    public async Task At_most_three_flashes_per_second_produce_no_finding(int framesPerColor)
    {
        Scene scene = CreateScene(2);
        AddFlashingRectangle(scene, 0, 2, halfPeriod: framesPerColor / (double)FrameRate);

        Assert.That((await AnalyzeAsync(scene)).Findings, Is.Empty);
    }

    [Test]
    public async Task A_small_flashing_rectangle_is_measured_with_a_lower_area_share()
    {
        // 1920x1200 scales to 256x160, so the top tenth covers exactly two rows of blocks.
        Scene scene = CreateScene(2, height: 1200);
        AddFlashingRectangle(scene, 0, 2, rectangleHeight: 120);

        CheckSceneResponse defaults = await AnalyzeAsync(scene);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = TestRenderTools.Create(session.CreateManager(), decoders: _decoders);
        ToolResult<CheckSceneResponse> lowered = await tools.CheckScene(
            checks: [SceneCheckCategories.Flashes],
            flashAreaShare: 0.05
        );

        Assert.That(lowered.IsSuccess, Is.True, lowered.Error?.Message);
        SceneCheckFinding finding = lowered.Value!.Findings.Single();
        Assert.Multiple(() =>
        {
            Assert.That(defaults.Findings, Is.Empty);
            Assert.That(finding.Code, Is.EqualTo(SceneCheckCodes.FlashRate));
            Assert.That(finding.Measured, Is.EqualTo("5 general flashes per second"));
            // The rectangle's edge is drawn at the reduced size, so its share lands near, not exactly on, a tenth.
            Assert.That(
                finding.Detail,
                Does.Match(@"^Peak flashing share was (9\.[5-9]\d|10\.[0-4]\d) % of the frame\.$")
            );
        });
    }

    [Test]
    public async Task Saturated_red_flashes_at_constant_luminance_are_measured_separately()
    {
        Scene scene = CreateScene(2);
        AddFlashingRectangle(scene, 0, 2, first: Colors.Red, second: Color.FromRgb(128, 128, 128));

        SceneCheckFinding finding = (await AnalyzeAsync(scene)).Findings.Single();
        Assert.Multiple(() =>
        {
            Assert.That(finding.Code, Is.EqualTo(SceneCheckCodes.FlashRate));
            Assert.That(finding.Measured, Is.EqualTo("5 red flashes per second"));
            Assert.That(finding.TimeRange, Is.EqualTo(new SceneCheckTimeRange(0, 2)));
        });
    }

    // sRGB 200, 90, 90 has about the luminance of pure red and is not a saturated red (R / (R + G + B) is 0.74), and the
    // two lie 0.137 apart in u'v', under WCAG's 0.2: neither a general nor a red flash.
    [Test]
    public async Task A_red_that_alternates_with_a_paler_red_of_its_luminance_is_no_red_flash()
    {
        Scene scene = CreateScene(2);
        AddFlashingRectangle(scene, 0, 2, first: Colors.Red, second: Color.FromRgb(200, 90, 90));

        Assert.That((await AnalyzeAsync(scene)).Findings, Is.Empty);
    }

    // Black has no chromaticity of its own and takes the white point's, 0.26 from red in u'v'.
    [Test]
    public async Task Red_alternating_with_black_is_a_red_flash_as_well_as_a_general_one()
    {
        Scene scene = CreateScene(2);
        AddFlashingRectangle(scene, 0, 2, first: Colors.Red, second: Colors.Black);

        Assert.That(
            (await AnalyzeAsync(scene)).Findings.Select(item => item.Measured),
            Is.EquivalentTo(new[] { "5 general flashes per second", "5 red flashes per second" })
        );
    }

    // sRGB grays 177, 190 and 202 have relative luminances of about 0.44, 0.515 and 0.59: each level lies within 0.1 of
    // the first frame's, but 0.15 from the other level.
    [Test]
    public async Task Flashes_between_levels_on_either_side_of_the_first_frame_are_measured()
    {
        Scene scene = CreateScene(2);
        AddLeadIn(scene, 0.1, Color.FromRgb(190, 190, 190));
        AddFlashingRectangle(scene, 0.1, 2, first: Color.FromRgb(177, 177, 177), second: Color.FromRgb(202, 202, 202));

        Assert.That(
            (await AnalyzeAsync(scene)).Findings.Select(item => item.Measured),
            Is.EqualTo(new[] { "5 general flashes per second" })
        );
    }

    // The paler red lies under 0.2 from red in u'v', so red flashes are measured from the gray or black that follows it.
    [Test]
    public async Task Red_flashes_after_a_paler_red_lead_in_are_measured()
    {
        Scene withGray = CreateScene(2);
        AddLeadIn(withGray, 0.1, Color.FromRgb(200, 90, 90));
        AddFlashingRectangle(withGray, 0.1, 2, first: Colors.Red, second: Color.FromRgb(128, 128, 128));
        Scene withBlack = CreateScene(2);
        AddLeadIn(withBlack, 0.1, Color.FromRgb(200, 90, 90));
        AddFlashingRectangle(withBlack, 0.1, 2, first: Colors.Black, second: Colors.Red);

        CheckSceneResponse gray = await AnalyzeAsync(withGray);
        CheckSceneResponse black = await AnalyzeAsync(withBlack);
        Assert.Multiple(() =>
        {
            Assert.That(gray.Findings.Select(item => item.Measured), Is.EqualTo(new[] { "5 red flashes per second" }));
            Assert.That(
                black.Findings.Select(item => item.Measured),
                Is.EquivalentTo(new[] { "5 general flashes per second", "5 red flashes per second" })
            );
        });
    }

    [TestCase(2, false)]
    [TestCase(120, true)]
    public async Task Inverting_checkerboards_are_measured_when_the_squares_cover_whole_blocks(
        int squareSize,
        bool expectFlash
    )
    {
        Scene scene = CreateScene(1);
        Element element = CheckSceneTestHelpers.AddElement(scene, 0, 1);
        element.AddObject(CreateCheckerboard(squareSize, inverted: false));
        SourceImage inverted = CreateCheckerboard(squareSize, inverted: true);
        inverted.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(
                false,
                [
                    .. Enumerable
                        .Range(0, FrameRate)
                        .Select(frame =>
                            (frame / (double)FrameRate, frame % 2 == 0 ? 0f : 100f, (Easing)new HoldEasing())
                        ),
                ]
            )
        );
        element.AddObject(inverted);

        CheckSceneResponse response = await AnalyzeAsync(scene);
        Assert.That(
            response.Findings.Select(item => item.Code),
            Is.EqualTo(expectFlash ? new[] { SceneCheckCodes.FlashRate } : Array.Empty<string>())
        );
    }

    [Test]
    public async Task Flash_transitions_before_the_window_start_are_excluded()
    {
        Scene scene = CreateScene(2);
        AddFlashingRectangle(scene, 0, 0.8, first: Colors.White, second: Colors.Black);

        CheckSceneResponse whole = await AnalyzeAsync(scene);
        CheckSceneResponse window = await AnalyzeAsync(scene, s_flashOnly with { StartSeconds = 0.5 });

        Assert.Multiple(() =>
        {
            Assert.That(whole.Findings.Single().Measured, Is.EqualTo("3.5 general flashes per second"));
            Assert.That(window.Findings, Is.Empty);
        });
    }

    [TestCase(43d / FrameRate)]
    [TestCase(2d)]
    public async Task The_exclusive_window_end_is_respected_with_or_without_more_scene_frames(double sceneDuration)
    {
        const double flashingDuration = 43d / FrameRate;
        Scene scene = CreateScene(sceneDuration);
        // The seventh transition is on the excluded edge of the shorter window. The longer window includes
        // that frame and ends with the flashing stretch, which can also be the end of the whole scene.
        AddFlashingRectangle(scene, 0, flashingDuration);

        CheckSceneResponse shorter = await AnalyzeAsync(scene, s_flashOnly with { DurationSeconds = 0.7 });
        CheckSceneResponse toFlashingEnd = await AnalyzeAsync(
            scene,
            s_flashOnly with
            {
                DurationSeconds = flashingDuration,
            }
        );

        Assert.Multiple(() =>
        {
            Assert.That(shorter.Findings, Is.Empty);
            SceneCheckFinding finding = toFlashingEnd.Findings.Single();
            Assert.That(finding.TimeRange, Is.EqualTo(new SceneCheckTimeRange(0, 0.717)));
            Assert.That(finding.Measured, Is.EqualTo("3.5 general flashes per second"));
        });
    }

    [TestCase(30, 1)]
    [TestCase(30000, 1001)]
    public async Task Thirty_and_ntsc_frame_rates_measure_the_same_flash_rate(int numerator, int denominator)
    {
        Scene scene = CreateScene(2);
        scene.FrameRate.Value = new Rational(numerator, denominator);
        AddFlashingRectangle(scene, 0, 2);

        SceneCheckFinding finding = (await AnalyzeAsync(scene)).Findings.Single();
        Assert.Multiple(() =>
        {
            Assert.That(finding.Measured, Is.EqualTo("5 general flashes per second"));
            Assert.That(finding.TimeRange, Is.EqualTo(new SceneCheckTimeRange(0, 2)));
        });
    }

    [Test]
    public async Task The_frame_cap_reports_the_unmeasured_range()
    {
        Scene scene = CreateScene(2);
        AddFlashingRectangle(scene, 0, 2);

        CheckSceneResponse response = await AnalyzeAsync(scene, s_flashOnly with { MaxFlashFrames = FrameRate });

        string warning = response.Warnings.Single(item => item.StartsWith("flashes", StringComparison.Ordinal));
        Assert.Multiple(() =>
        {
            Assert.That(response.Findings.Single().TimeRange, Is.EqualTo(new SceneCheckTimeRange(0, 1)));
            Assert.That(
                warning,
                Does.Contain("first 60 frames")
                    .And.Contains("startSeconds and durationSeconds")
                    .And.Contains("unmeasured range from 1 to 2 s")
            );
        });
    }

    [Test]
    public async Task Flashes_runs_by_default_and_is_excluded_when_only_other_checks_are_requested()
    {
        Scene scene = CreateScene(2);
        AddFlashingRectangle(scene, 0, 2);

        CheckSceneResponse defaults = await AnalyzeAsync(scene, s_flashOnly with { Checks = null });
        CheckSceneResponse readingOnly = await AnalyzeAsync(
            scene,
            s_flashOnly with
            {
                Checks = [SceneCheckCategories.ReadingTime],
            }
        );

        Assert.Multiple(() =>
        {
            Assert.That(defaults.ChecksRun, Does.Contain(SceneCheckCategories.Flashes));
            Assert.That(defaults.Findings.Select(item => item.Code), Does.Contain(SceneCheckCodes.FlashRate));
            Assert.That(readingOnly.ChecksRun, Is.EqualTo(new[] { SceneCheckCategories.ReadingTime }));
            Assert.That(readingOnly.Findings, Is.Empty);
        });
    }

    [TestCase(0d)]
    [TestCase(-0.1d)]
    [TestCase(1.01d)]
    [TestCase(double.NaN)]
    [TestCase(double.PositiveInfinity)]
    public async Task Invalid_area_shares_are_rejected_by_name(double areaShare)
    {
        using var session = new AgentToolkitTestSession(CreateScene(2));
        RenderTools tools = TestRenderTools.Create(session.CreateManager(), decoders: _decoders);

        ToolError? error = (await tools.CheckScene(flashAreaShare: areaShare)).Error;
        Assert.That((error?.Code, error?.Target), Is.EqualTo((ErrorCode.ValidationRejected, "flashAreaShare")));
    }

    private Scene CreateScene(double duration, int height = Height) =>
        CheckSceneTestHelpers.CreateScene(_directory, Width, height, duration, frameRate: FrameRate);

    private ValueTask<CheckSceneResponse> AnalyzeAsync(Scene scene, SceneCheckOptions? options = null) =>
        CheckSceneTestHelpers.AnalyzeAsync(_decoders, scene, options ?? s_flashOnly);

    private static void AddLeadIn(Scene scene, double duration, Color color)
    {
        PixelSize size = scene.FrameSize.Value;
        Element element = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(duration));
        element.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(size.Width, size.Height, color));
    }

    private static void AddFlashingRectangle(
        Scene scene,
        double start,
        double end,
        double halfPeriod = 0.1,
        int? rectangleHeight = null,
        Color? first = null,
        Color? second = null
    )
    {
        PixelSize size = scene.FrameSize.Value;
        MediaTime endTime = MediaTime.FromSeconds(end);
        for (int index = 0; ; index++)
        {
            MediaTime time = MediaTime.FromSeconds(start + (index * halfPeriod));
            if (time >= endTime)
                break;
            MediaTime next = MediaTime.FromSeconds(Math.Min(end, start + ((index + 1) * halfPeriod)));
            Element element = TestWorkspace.AddElement(scene, time, next - time);
            Color color = index % 2 == 0 ? first ?? Colors.Black : second ?? Colors.White;
            element.AddObject(
                CheckSceneTestHelpers.CreateFullFrameRect(size.Width, rectangleHeight ?? size.Height, color)
            );
        }
    }

    private SourceImage CreateCheckerboard(int squareSize, bool inverted)
    {
        using var bitmap = new Bitmap(
            Width,
            Height,
            BitmapColorType.Bgra8888,
            BitmapAlphaType.Premul,
            BitmapColorSpace.Srgb
        );
        for (int y = 0; y < Height; y++)
        {
            Span<Bgra8888> row = bitmap.GetRow<Bgra8888>(y);
            for (int x = 0; x < Width; x++)
            {
                bool dark = (((x / squareSize) + (y / squareSize)) % 2 == 0) ^ inverted;
                byte value = dark ? byte.MinValue : byte.MaxValue;
                row[x] = new Bgra8888(value, value, value, byte.MaxValue);
            }
        }

        string path = Path.Combine(_directory, inverted ? "checker-inverted.png" : "checker.png");
        Assert.That(bitmap.Save(path, EncodedImageFormat.Png), Is.True);
        var source = new ImageSource();
        source.ReadFrom(new Uri(path));
        return new SourceImage { Source = { Value = source } };
    }
}
