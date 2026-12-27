using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class TimeRulerTicksTests
{
    private static readonly Rational s_30 = new(30);
    private static readonly Rational s_24 = new(24);
    private static readonly Rational s_drop = new(30000, 1001);

    private static string[] Texts(double pixelsPerSecond, Rational rate, TimeDisplayFormat format, int count)
    {
        var ticks = TimeRulerTicks.Create(pixelsPerSecond, rate, format);
        return [.. Enumerable.Range(0, count * ticks.TicksPerText).Select(i => ticks.GetText(i, out _)).OfType<string>()];
    }

    // 150 px are a second at 100%.
    [TestCase(300, "0:00 10f 20f 0:01")]
    [TestCase(150, "0:00 0:01 0:02 0:03")]
    [TestCase(93, "0:00 0:01 0:02 0:03")]
    [TestCase(55.5, "0:00 0:02 0:04 0:06")]
    [TestCase(30, "0:00 0:05 0:10 0:15")]
    [TestCase(15, "0:00 0:10 0:20 0:30")]
    [TestCase(7.5, "0:00 0:15 0:30 0:45")]
    [TestCase(1.5, "0:00 1:00 2:00 3:00")]
    [TestCase(0.05, "0:00 30:00 1:00:00 1:30:00")]
    public void The_texts_are_round_at_every_zoom(double pixelsPerSecond, string expected)
    {
        Assert.That(string.Join(' ', Texts(pixelsPerSecond, s_30, TimeDisplayFormat.Timecode, 4)), Is.EqualTo(expected));
    }

    [Test]
    public void Two_texts_never_come_closer_than_they_have_room_for()
    {
        using (Assert.EnterMultipleScope())
        {
            foreach (Rational rate in new[] { s_24, new Rational(25), s_drop, s_30, new Rational(60), new Rational(120), new Rational(1) })
                foreach (TimeDisplayFormat format in Enum.GetValues<TimeDisplayFormat>())
                    for (double pixelsPerSecond = 300; pixelsPerSecond > 1e-4; pixelsPerSecond *= 0.83)
                    {
                        var ticks = TimeRulerTicks.Create(pixelsPerSecond, rate, format);
                        string at = $"{rate} {format} at {pixelsPerSecond}";
                        double tick = (ticks.GetTime(1) - ticks.GetTime(0)).ToSeconds() * pixelsPerSecond;
                        double text = (ticks.GetTime(ticks.TicksPerText) - ticks.GetTime(0)).ToSeconds() * pixelsPerSecond;
                        Assert.That(text, Is.GreaterThanOrEqualTo(TimeRulerTicks.MinTextDistance * 0.99), at);
                        // One frame a second has nothing to divide it by.
                        Assert.That(tick, Is.GreaterThanOrEqualTo(TimeRulerTicks.MinTickDistance * 0.99), at);
                        Assert.That(ticks.GetText(0, out _), Is.Not.Null, at);
                        Assert.That(ticks.GetText(1, out _), ticks.TicksPerText == 1 ? Is.Not.Null : Is.Null, at);
                    }
        }
    }

    [TestCase(111, 6, "3 9")]
    [TestCase(300, 10, "5 15")]
    [TestCase(55.5, 12, "6 18")]
    [TestCase(30, 15, "")]
    public void The_tick_in_the_middle_between_two_texts_is_the_halfway_one(double pixelsPerSecond, int ticksPerText, string expected)
    {
        var ticks = TimeRulerTicks.Create(pixelsPerSecond, s_30, TimeDisplayFormat.Timecode);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ticks.TicksPerText, Is.EqualTo(ticksPerText));
            Assert.That(string.Join(' ', Enumerable.Range(0, 2 * ticksPerText).Where(i => ticks.IsHalfway(i))), Is.EqualTo(expected));
        }
    }

    [Test]
    public void The_ticks_divide_a_second_as_the_frame_rate_does()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Texts(300, s_24, TimeDisplayFormat.Timecode, 3), Is.EqualTo(new[] { "0:00", "12f", "0:01" }));
            Assert.That(Texts(300, new Rational(60), TimeDisplayFormat.Timecode, 4), Is.EqualTo(new[] { "0:00", "20f", "40f", "0:01" }));
            Assert.That(Texts(300, s_30, TimeDisplayFormat.Time, 4), Is.EqualTo(new[] { "0:00", ".5", "0:01", ".5" }));
            Assert.That(Texts(300, s_30, TimeDisplayFormat.Frames, 4), Is.EqualTo(new[] { "0", "10", "20", "30" }));
            Assert.That(Texts(93, s_30, TimeDisplayFormat.Frames, 4), Is.EqualTo(new[] { "0", "50", "100", "150" }));
        }
    }

    // A drop-frame timecode has no 00:01:00;00: the frame that starts the minute is 00:01:00;02. The ticks stand on the
    // frames that the texts name, however far into the scene.
    [Test]
    public void A_tick_stands_at_the_frame_that_its_timecode_names()
    {
        var ticks = TimeRulerTicks.Create(1.5, s_drop, TimeDisplayFormat.Timecode);
        using (Assert.EnterMultipleScope())
        {
            for (int minute = 0; minute <= 61; minute++)
            {
                MediaTime time = ticks.GetTime((long)minute * ticks.TicksPerText);
                Assert.That(ticks.GetText((long)minute * ticks.TicksPerText, out bool isPart),
                    Is.EqualTo(minute < 60 ? $"{minute}:00" : $"1:{minute - 60:00}:00"));
                Assert.That(isPart, Is.False);
                Assert.That(TimeDisplayFormatter.Format(time, s_drop, TimeDisplayFormat.Timecode),
                    Is.EqualTo($"{minute / 60:00}:{minute % 60:00}:00;{(minute % 10 == 0 ? "00" : "02")}"));
                Assert.That(time.ToSeconds(), Is.EqualTo(minute * 60).Within(0.1));
            }
        }
    }

    [Test]
    public void The_index_before_a_time_is_never_after_it()
    {
        using (Assert.EnterMultipleScope())
        {
            foreach (Rational rate in new[] { s_24, new Rational(24000, 1001), s_drop, s_30, new Rational(60000, 1001) })
                foreach (TimeDisplayFormat format in Enum.GetValues<TimeDisplayFormat>())
                    foreach (double pixelsPerSecond in new[] { 300, 93, 7.5, 0.4 })
                    {
                        var ticks = TimeRulerTicks.Create(pixelsPerSecond, rate, format);
                        Assert.That(ticks.GetIndexBefore(MediaTime.Zero), Is.Zero);
                        for (double seconds = 0.1; seconds < 40000; seconds *= 1.7)
                        {
                            string at = $"{rate} {format} at {pixelsPerSecond}, {seconds} s";
                            var time = MediaTime.FromSeconds(seconds);
                            long index = ticks.GetIndexBefore(time);
                            Assert.That(ticks.GetTime(index), Is.LessThanOrEqualTo(time), at);
                            Assert.That(ticks.GetTime(index + 3), Is.GreaterThan(time), at);
                        }
                    }
        }
    }
}
