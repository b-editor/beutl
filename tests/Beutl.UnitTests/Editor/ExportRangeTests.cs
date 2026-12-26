using System.Globalization;
using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.Editor;

// An export renders the frames that the preview plays: from the frame of the scene's rate nearest the start, up to the
// end of the scene (#6258).
[TestFixture]
public sealed class ExportRangeTests
{
    // start and end are counted in frames of the scene's rate.
    [TestCase("30", 99.4, 300, 99, 201)]
    [TestCase("30", 99.4, 300.6, 99, 202)]
    [TestCase("30", 99.5, 300, 100, 200)]
    [TestCase("30", 99.5, 300.4, 100, 200)]
    [TestCase("30", 99.7, 300, 100, 200)]
    [TestCase("30", 99.7, 300.6, 100, 201)]
    [TestCase("30", 100, 300, 100, 200)]
    [TestCase("30", 100, 300.4, 100, 200)]
    [TestCase("30000/1001", 99.4, 300.6, 99, 202)]
    [TestCase("30000/1001", 99.7, 300, 100, 200)]
    public void Starts_on_the_nearest_frame_and_keeps_the_end(
        string rateText,
        double start,
        double end,
        int firstFrame,
        int frames
    )
    {
        Rational rate = Rational.Parse(rateText, CultureInfo.InvariantCulture);
        Scene scene = CreateScene(rate, Frames(start, rate), Frames(end, rate) - Frames(start, rate));

        TimeRange range = ExportRange.From(scene);

        PlaybackRange playback = PlaybackRange.From(scene.Start.Value, scene.Start.Value, scene.Duration.Value, rate);
        Assert.Multiple(() =>
        {
            Assert.That(range.Start, Is.EqualTo(MediaTime.FromFrames(firstFrame, rate)));
            Assert.That(range.End, Is.EqualTo(scene.Start.Value + scene.Duration.Value));
            Assert.That(ExportRange.FrameCount(scene, range, rate), Is.EqualTo(frames));
            Assert.That(playback.EndFrame - playback.StartFrame, Is.EqualTo(frames));
        });
    }

    // At the scene's rate an export holds the frames that the preview plays, from the same first one, also where a frame
    // is not a whole number of flicks (29, 59, 2997/100). Starts and ends step through tenths of a frame.
    [TestCase("30")]
    [TestCase("30000/1001")]
    [TestCase("29")]
    [TestCase("59")]
    [TestCase("2997/100")]
    public void Holds_the_preview_frames_at_the_scene_rate(string rateText)
    {
        Rational rate = Rational.Parse(rateText, CultureInfo.InvariantCulture);
        var tenths = new Rational(rate.Numerator * 10, rate.Denominator);
        Scene scene = CreateScene(rate, MediaTime.Zero, MediaTime.Zero);
        var mismatches = new List<string>();
        for (int start = 0; start < 200; start++)
        {
            foreach (int length in new[] { 3, 8, 15, 148, 1000 })
            {
                scene.Start.Value = MediaTime.FromFrames(start, tenths);
                scene.Duration.Value = MediaTime.FromFrames(start + length, tenths) - scene.Start.Value;
                PlaybackRange preview = PlaybackRange.From(
                    scene.Start.Value,
                    scene.Start.Value,
                    scene.Duration.Value,
                    rate
                );
                // A scene with no frame in the preview keeps its own range; see A_scene_shorter_than_a_frame_keeps_a_frame.
                if (preview.EndFrame <= preview.StartFrame)
                    continue;

                TimeRange range = ExportRange.From(scene);
                long frames = ExportRange.FrameCount(scene, range, rate);
                if (
                    range.Start != MediaTime.FromFrames(preview.StartFrame, rate)
                    || frames != preview.EndFrame - preview.StartFrame
                )
                {
                    mismatches.Add(
                        $"{start}+{length} tenths: {frames} frames from {range.Start} for {preview.StartFrame}..{preview.EndFrame}"
                    );
                }
            }
        }

        Assert.That(mismatches, Is.Empty);
    }

    // A scene shorter than a frame can lose its only frame when its start is rounded, and then keeps its own range.
    [TestCase(0.5, 0.6, 0.5)]
    [TestCase(0.4, 0.3, 0)]
    public void A_scene_shorter_than_a_frame_keeps_a_frame(double start, double duration, double rangeStart)
    {
        var rate = new Rational(30);
        Scene scene = CreateScene(rate, Frames(start, rate), Frames(duration, rate));

        TimeRange range = ExportRange.From(scene);

        Assert.Multiple(() =>
        {
            Assert.That(range.Start, Is.EqualTo(Frames(rangeStart, rate)));
            Assert.That(range.End, Is.EqualTo(scene.Start.Value + scene.Duration.Value));
            Assert.That(ExportRange.FrameCount(scene, range, rate), Is.EqualTo(1));
        });
    }

    // A time from an old file can be a tick short of its frame.
    [Test]
    public void A_start_a_tick_short_of_a_frame_exports_the_frames_of_that_frame()
    {
        var rate = new Rational(30000, 1001);
        MediaTime frame = MediaTime.FromFrames(100, rate);
        Scene scene = CreateScene(
            rate,
            frame - MediaTime.FromTimeSpan(TimeSpan.FromTicks(1)),
            MediaTime.FromFrames(200, rate)
        );

        TimeRange range = ExportRange.From(scene);

        Assert.Multiple(() =>
        {
            Assert.That(range.Start, Is.EqualTo(frame));
            Assert.That(ExportRange.FrameCount(scene, range, rate), Is.EqualTo(200));
        });
    }

    [Test]
    public void Rounds_on_the_scene_rate_whatever_rate_the_export_has()
    {
        var rate = new Rational(30);
        Scene scene = CreateScene(rate, Frames(99.7, rate), Frames(200.3, rate));

        TimeRange range = ExportRange.From(scene);

        Assert.Multiple(() =>
        {
            // Rounded at the export's 60 fps, the start would be its frame 199, half a scene frame early.
            Assert.That(range.Start, Is.EqualTo(MediaTime.FromFrames(100, rate)));
            Assert.That(ExportRange.FrameCount(scene, range, new Rational(60)), Is.EqualTo(400));
        });
    }

    private static Scene CreateScene(Rational rate, MediaTime start, MediaTime duration) =>
        new(32, 32, "export-range")
        {
            FrameRate = { Value = rate },
            Start = { Value = start },
            Duration = { Value = duration },
        };

    private static MediaTime Frames(double frames, Rational rate) =>
        new((long)Math.Round(MediaTime.FromFrames(1, rate).Flicks * frames));
}
