using System.Globalization;
using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.Editor;

// An export's frames are at the exact sum of its start and the time from it, rounded to a flick once (#6293).
[TestFixture]
public sealed class ExportFramesTests
{
    // At 59, 29 and 2997/100 fps a frame is not a whole number of flicks; at 30 and 30000/1001 it is, and nothing changes.
    [TestCase("59")]
    [TestCase("29")]
    [TestCase("2997/100")]
    [TestCase("30")]
    [TestCase("30000/1001")]
    public void Frames_at_the_scene_rate_are_the_scene_frames(string rateText)
    {
        Rational rate = Parse(rateText);
        Scene scene = CreateScene(rate);
        var mismatches = new List<string>();
        for (int first = 0; first < 300; first++)
        {
            var frames = new ExportFrames(scene, MediaTime.FromFrames(first, rate), rate);
            for (int frame = 0; frame < 300; frame++)
                Check(mismatches, frames, frame, MediaTime.FromFrames(first + frame, rate), $"from {first}");
        }

        Assert.That(mismatches, Is.Empty);
    }

    // At 118 fps, every second frame of a 59 fps scene's export is a frame of the scene, at its time.
    [Test]
    public void Frames_at_twice_the_scene_rate_count_from_the_exact_start()
    {
        var sceneRate = new Rational(59);
        var exportRate = new Rational(118);
        Scene scene = CreateScene(sceneRate);
        var mismatches = new List<string>();
        for (int first = 0; first < 300; first++)
        {
            var frames = new ExportFrames(scene, MediaTime.FromFrames(first, sceneRate), exportRate);
            for (int frame = 0; frame < 300; frame++)
            {
                MediaTime expected = frame % 2 == 0
                    ? MediaTime.FromFrames(first + (frame / 2), sceneRate)
                    : MediaTime.FromFrames((2 * first) + frame, exportRate);
                Check(mismatches, frames, frame, expected, $"from {first}");
            }
        }

        Assert.That(mismatches, Is.Empty);
    }

    // Where the frames of both rates are whole flicks, the times stay the sum of the two rounded ones.
    [TestCase("30", "60")]
    [TestCase("30000/1001", "24")]
    public void Frames_at_whole_flick_rates_keep_their_times(string sceneRateText, string exportRateText)
    {
        Rational sceneRate = Parse(sceneRateText);
        Rational exportRate = Parse(exportRateText);
        Scene scene = CreateScene(sceneRate);
        var mismatches = new List<string>();
        for (int first = 0; first < 300; first++)
        {
            MediaTime start = MediaTime.FromFrames(first, sceneRate);
            var frames = new ExportFrames(scene, start, exportRate);
            for (int frame = 0; frame < 300; frame++)
                Check(mismatches, frames, frame, start + MediaTime.FromFrames(frame, exportRate), $"from {first}");
        }

        Assert.That(mismatches, Is.Empty);
    }

    // A scene shorter than a frame keeps its unrounded start, and the frames count from it.
    [TestCase("59")]
    [TestCase("30")]
    public void A_start_between_frames_is_not_moved_to_a_frame(string rateText)
    {
        Rational rate = Parse(rateText);
        Scene scene = CreateScene(rate);
        long frameFlicks = MediaTime.FromFrames(1, rate).Flicks;
        scene.Start.Value = new MediaTime((long)(frameFlicks * 14.6));
        scene.Duration.Value = new MediaTime((long)(frameFlicks * 0.3));
        TimeRange range = ExportRange.From(scene);
        Assert.That(range.Start, Is.EqualTo(scene.Start.Value), "The range starts between frames.");

        var frames = new ExportFrames(scene, range.Start, rate);

        var mismatches = new List<string>();
        for (int frame = 0; frame < 300; frame++)
            Check(mismatches, frames, frame, range.Start + MediaTime.FromFrames(frame, rate), "between frames");
        Assert.That(mismatches, Is.Empty);
    }

    // The export of a 59 fps scene from frame 14: frame n of it is at frame 14 + n of the scene.
    [TestCase(15, 0, 1)]
    [TestCase(15, -1, 1)]
    [TestCase(15, 1, 2)]
    [TestCase(14, 0, 0)]
    [TestCase(14, -1, 0)]
    [TestCase(12, 0, -2)]
    public void The_first_frame_at_or_after_a_time_counts_from_the_exact_start(int sceneFrame, int flicks, long expected)
    {
        var rate = new Rational(59);
        var frames = new ExportFrames(CreateScene(rate), MediaTime.FromFrames(14, rate), rate);

        long frame = frames.FirstFrameAtOrAfter(MediaTime.FromFrames(sceneFrame, rate) + new MediaTime(flicks));

        Assert.That(frame, Is.EqualTo(expected));
    }

    // Times from before the first frame on, also where several frames round to one flick or to half a flick before it.
    [TestCase("59", "59", 14, 0)]
    [TestCase("59", "118", 15, 0)]
    [TestCase("2997/100", "2997/100", 7, -1_000_000_000)]
    [TestCase("30", "30", 0, 0)]
    [TestCase("59", "1411200000", 0, 0)]
    public void The_first_frame_at_or_after_a_time_is_the_first_one_not_before_it(
        string sceneRateText, string exportRateText, int first, long shift)
    {
        Rational sceneRate = Parse(sceneRateText);
        ExportFrames frames = new ExportFrames(
            CreateScene(sceneRate), MediaTime.FromFrames(first, sceneRate), Parse(exportRateText))
            .Shifted(new MediaTime(shift));
        var mismatches = new List<string>();
        for (long around = -100; around < 200; around++)
        {
            foreach (int flicks in new[] { -1, 0, 1 })
            {
                MediaTime time = frames.TimeOf(around) + new MediaTime(flicks);
                long frame = frames.FirstFrameAtOrAfter(time);
                if (frames.TimeOf(frame) < time || frames.TimeOf(frame - 1) >= time)
                    mismatches.Add($"{time}: frame {frame} at {frames.TimeOf(frame)}");
            }
        }

        Assert.That(mismatches, Is.Empty);
    }

    // A nested scene sees the frames moved by whole flicks, which is added after the rounding.
    [Test]
    public void Shifted_frames_are_moved_after_rounding()
    {
        var rate = new Rational(59);
        var frames = new ExportFrames(CreateScene(rate), MediaTime.FromFrames(14, rate), rate);
        var shift = new MediaTime(-1_000_000_000);

        ExportFrames shifted = frames.Shifted(new MediaTime(1000)).Shifted(shift - new MediaTime(1000));

        Assert.Multiple(() =>
        {
            for (int frame = 0; frame < 100; frame++)
            {
                Assert.That(shifted.TimeOf(frame), Is.EqualTo(frames.TimeOf(frame) + shift));
                Assert.That(shifted.FirstFrameAtOrAfter(frames.TimeOf(frame) + shift), Is.EqualTo(frame));
            }
        });
    }

    // A rate typed with huge terms is 59 fps all the same, though the products of its terms do not fit in 128 bits, and
    // one with two negative terms is valid.
    [TestCase(5_900_000_000_000_000_000, 100_000_000_000_000_000, true)]
    [TestCase(5_900_000_000_000_000_000, 100_000_000_000_000_000, false)]
    [TestCase(-59, -1, false)]
    public void A_rate_with_huge_or_negative_terms_times_the_frames_of_its_value(
        long numerator, long denominator, bool sceneRateToo)
    {
        var rate = new Rational(numerator, denominator);
        var written = new Rational(59);
        Rational sceneRate = sceneRateToo ? rate : written;
        var frames = new ExportFrames(CreateScene(sceneRate), MediaTime.FromFrames(14, sceneRate), rate);

        Assert.Multiple(() =>
        {
            for (int frame = 0; frame < 100; frame++)
            {
                Assert.That(frames.TimeOf(frame), Is.EqualTo(MediaTime.FromFrames(14 + frame, written)));
                Assert.That(frames.FirstFrameAtOrAfter(MediaTime.FromFrames(14 + frame, written)), Is.EqualTo(frame));
            }
        });
    }

    // An unusable rate fails where MediaTime fails for it, when a frame is timed: an audio-only preflight never times one.
    [TestCase(0, 1)]
    [TestCase(1, 0)]
    [TestCase(0, 0)]
    [TestCase(-4, 1)]
    [TestCase(4, -1)]
    public void An_unusable_rate_fails_only_when_a_frame_is_timed(long numerator, long denominator)
    {
        var rate = new Rational(30);
        var frames = new ExportFrames(CreateScene(rate), MediaTime.Zero, new Rational(numerator, denominator));

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => frames.TimeOf(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => frames.FirstFrameAtOrAfter(MediaTime.Zero));
        });
    }

    private static void Check(List<string> mismatches, ExportFrames frames, long frame, MediaTime expected, string what)
    {
        MediaTime time = frames.TimeOf(frame);
        if (time != expected)
            mismatches.Add($"frame {frame} {what}: {time}, not {expected}");
    }

    private static Scene CreateScene(Rational rate)
        => new(32, 32, "export-frames") { FrameRate = { Value = rate } };

    private static Rational Parse(string text) => Rational.Parse(text, CultureInfo.InvariantCulture);
}
