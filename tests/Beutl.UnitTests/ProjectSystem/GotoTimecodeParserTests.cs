using Beutl;
using Beutl.Configuration;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.ProjectSystem;

[TestFixture]
public class GotoTimecodeParserTests
{
    private static readonly Rational FrameRate = new(30);

    private static readonly IReadOnlyList<SceneMarker> EmptyMarkers = Array.Empty<SceneMarker>();

    [TestCase("00:00:05", 0, 0, 5, 0)]
    [TestCase("00:01:23.45", 0, 1, 23, 450)]
    [TestCase("1:02:03", 1, 2, 3, 0)]
    [TestCase("12:34", 0, 12, 34, 0)]
    [TestCase("5:00", 0, 5, 0, 0)]
    [TestCase("0:05.250", 0, 0, 5, 250)]
    public void TryParse_Absolute_Succeeds(string input, int h, int m, int s, int ms)
    {
        bool ok = GotoTimecodeParser.TryParse(
            input,
            FrameRate,
            MediaTime.Zero,
            EmptyMarkers,
            TimeDisplayFormat.Time,
            out MediaTime result,
            out GotoTimecodeError error
        );

        Assert.That(ok, Is.True);
        Assert.That(error, Is.EqualTo(GotoTimecodeError.None));
        Assert.That(result, Is.EqualTo(MediaTime.FromTimeSpan(new TimeSpan(0, h, m, s, ms))));
    }

    [TestCase("1.00:00:05", 1, 0, 0, 5, 0)]
    [TestCase("2.13:45:30.50", 2, 13, 45, 30, 500)]
    public void TryParse_AbsoluteWithDayPrefix_Succeeds(string input, int d, int h, int m, int s, int ms)
    {
        // Required so users can type a >=24h timecode that the current-time
        // display would render as a day-wrapped value otherwise.
        bool ok = GotoTimecodeParser.TryParse(
            input,
            FrameRate,
            MediaTime.Zero,
            EmptyMarkers,
            TimeDisplayFormat.Time,
            out MediaTime result,
            out GotoTimecodeError error
        );

        Assert.That(ok, Is.True);
        Assert.That(error, Is.EqualTo(GotoTimecodeError.None));
        Assert.That(result, Is.EqualTo(MediaTime.FromTimeSpan(new TimeSpan(d, h, m, s, ms))));
    }

    [TestCase("60f", 60)]
    [TestCase("0f", 0)]
    [TestCase("1234F", 1234)]
    [TestCase("#90", 90)]
    [TestCase("#0", 0)]
    public void TryParse_Frame_ReturnsFrameDuration(string input, int frame)
    {
        bool ok = GotoTimecodeParser.TryParse(
            input,
            FrameRate,
            MediaTime.Zero,
            EmptyMarkers,
            TimeDisplayFormat.Time,
            out MediaTime result,
            out GotoTimecodeError error
        );

        Assert.That(ok, Is.True);
        Assert.That(error, Is.EqualTo(GotoTimecodeError.None));
        Assert.That(result, Is.EqualTo(MediaTime.FromFrames(frame, FrameRate)));
    }

    [TestCase("00:00:02:15", 30, 1, 75)]
    [TestCase("1:00:00:00", 25, 1, 25 * 3600)]
    [TestCase("25:00:00:00", 30, 1, 30 * 3600 * 25)]
    [TestCase("00:01:00:00", 30, 1, 1800)]
    [TestCase("00:00:00:119", 120, 1, 119)]
    [TestCase("00:01:00:00", 24000, 1001, 1440)]
    // At 29.97 and 59.94 fps a timecode is drop-frame whichever separators it has.
    [TestCase("00:01:00;02", 30000, 1001, 1800)]
    [TestCase("00:01:00:02", 30000, 1001, 1800)]
    [TestCase("00;01;00;02", 30000, 1001, 1800)]
    [TestCase("00:10:00;00", 30000, 1001, 17982)]
    [TestCase("01:00:00;00", 30000, 1001, 107892)]
    [TestCase("00:01:00;04", 60000, 1001, 3600)]
    // A number that drop-frame skips names the first frame of its minute.
    [TestCase("00:01:00;00", 30000, 1001, 1800)]
    [TestCase("00:01:00;01", 30000, 1001, 1800)]
    [TestCase("00:01:00;00", 60000, 1001, 3600)]
    public void TryParse_Timecode_ReturnsItsFrameInEveryFormat(
        string input,
        long numerator,
        long denominator,
        long frame
    )
    {
        var rate = new Rational(numerator, denominator);
        foreach (TimeDisplayFormat format in Enum.GetValues<TimeDisplayFormat>())
        {
            bool ok = GotoTimecodeParser.TryParse(
                input,
                rate,
                MediaTime.Zero,
                EmptyMarkers,
                format,
                out MediaTime result,
                out GotoTimecodeError error
            );

            Assert.That(
                (ok, error, result),
                Is.EqualTo((true, GotoTimecodeError.None, MediaTime.FromFrames(frame, rate))),
                format.ToString()
            );
        }
    }

    [TestCase("00:00:00:30", 30, 1)]
    [TestCase("00:60:00:00", 30, 1)]
    [TestCase("00:00:60:00", 30, 1)]
    [TestCase("00:00:00;30", 30000, 1001)]
    [TestCase("00:00:00:00:00", 30, 1)]
    [TestCase("00:00:02:", 30, 1)]
    [TestCase(":00:02:15", 30, 1)]
    [TestCase("00:00:02:1a", 30, 1)]
    [TestCase("00:00:02 :15", 30, 1)]
    public void TryParse_InvalidTimecode_ReturnsInvalidFormat(string input, long numerator, long denominator)
    {
        bool ok = GotoTimecodeParser.TryParse(
            input,
            new Rational(numerator, denominator),
            MediaTime.Zero,
            EmptyMarkers,
            TimeDisplayFormat.Timecode,
            out _,
            out GotoTimecodeError error
        );

        Assert.That((ok, error), Is.EqualTo((false, GotoTimecodeError.InvalidFormat)));
    }

    [TestCase("99999999999999999999:00:00:00")]
    [TestCase("99999999999999:00:00:00")]
    [TestCase("9999999999999:00:00:00")]
    public void TryParse_TimecodeBeyondTheRangeOfMediaTime_ReturnsOutOfRange(string input)
    {
        bool ok = GotoTimecodeParser.TryParse(
            input,
            FrameRate,
            MediaTime.Zero,
            EmptyMarkers,
            TimeDisplayFormat.Timecode,
            out _,
            out GotoTimecodeError error
        );

        Assert.That((ok, error), Is.EqualTo((false, GotoTimecodeError.OutOfRange)));
    }

    [TestCase("75", 75)]
    [TestCase("0075", 75)]
    [TestCase("0", 0)]
    public void TryParse_BareNumber_IsAFrameWhileFramesAreShown(string input, int frame)
    {
        bool ok = GotoTimecodeParser.TryParse(
            input,
            FrameRate,
            MediaTime.Zero,
            EmptyMarkers,
            TimeDisplayFormat.Frames,
            out MediaTime result,
            out _
        );

        Assert.That((ok, result), Is.EqualTo((true, MediaTime.FromFrames(frame, FrameRate))));
    }

    // A bare number could as well be seconds.
    [TestCase(TimeDisplayFormat.Time)]
    [TestCase(TimeDisplayFormat.Timecode)]
    public void TryParse_BareNumber_IsInvalidWhileTimesAreShown(TimeDisplayFormat format)
    {
        bool ok = GotoTimecodeParser.TryParse(
            "75",
            FrameRate,
            MediaTime.Zero,
            EmptyMarkers,
            format,
            out _,
            out GotoTimecodeError error
        );

        Assert.That((ok, error), Is.EqualTo((false, GotoTimecodeError.InvalidFormat)));
    }

    [Test]
    public void TryParse_RelativeSeconds_AddsToCurrent()
    {
        MediaTime current = MediaTime.FromSeconds(10);
        bool ok = GotoTimecodeParser.TryParse(
            "+5s",
            FrameRate,
            current,
            EmptyMarkers,
            TimeDisplayFormat.Time,
            out MediaTime result,
            out _
        );

        Assert.That(ok, Is.True);
        Assert.That(result, Is.EqualTo(MediaTime.FromSeconds(15)));
    }

    [Test]
    public void TryParse_RelativeNegativeSeconds_SubtractsFromCurrent()
    {
        MediaTime current = MediaTime.FromSeconds(10);
        bool ok = GotoTimecodeParser.TryParse(
            "-3s",
            FrameRate,
            current,
            EmptyMarkers,
            TimeDisplayFormat.Time,
            out MediaTime result,
            out _
        );

        Assert.That(ok, Is.True);
        Assert.That(result, Is.EqualTo(MediaTime.FromSeconds(7)));
    }

    [Test]
    public void TryParse_RelativeMinutes_AddsToCurrent()
    {
        MediaTime current = MediaTime.FromSeconds(60);
        bool ok = GotoTimecodeParser.TryParse(
            "+2m",
            FrameRate,
            current,
            EmptyMarkers,
            TimeDisplayFormat.Time,
            out MediaTime result,
            out _
        );

        Assert.That(ok, Is.True);
        Assert.That(result, Is.EqualTo(MediaTime.FromSeconds(180)));
    }

    [Test]
    public void TryParse_RelativeFrames_AddsFramesToCurrent()
    {
        MediaTime current = MediaTime.FromFrames(30, FrameRate);
        bool ok = GotoTimecodeParser.TryParse(
            "+15f",
            FrameRate,
            current,
            EmptyMarkers,
            TimeDisplayFormat.Time,
            out MediaTime result,
            out _
        );

        Assert.That(ok, Is.True);
        Assert.That(result, Is.EqualTo(MediaTime.FromFrames(45, FrameRate)));
    }

    [Test]
    public void TryParse_RelativeUnderflow_ReturnsOutOfRange()
    {
        MediaTime current = MediaTime.FromSeconds(1);
        bool ok = GotoTimecodeParser.TryParse(
            "-10s",
            FrameRate,
            current,
            EmptyMarkers,
            TimeDisplayFormat.Time,
            out _,
            out GotoTimecodeError error
        );

        Assert.That(ok, Is.False);
        Assert.That(error, Is.EqualTo(GotoTimecodeError.OutOfRange));
    }

    [Test]
    public void TryParse_MarkerByName_ReturnsMarkerTime()
    {
        var markers = new[]
        {
            new SceneMarker(MediaTime.FromSeconds(2), "Intro"),
            new SceneMarker(MediaTime.FromSeconds(10), "Outro"),
        };

        bool ok = GotoTimecodeParser.TryParse(
            "@outro",
            FrameRate,
            MediaTime.Zero,
            markers,
            TimeDisplayFormat.Time,
            out MediaTime result,
            out _
        );

        Assert.That(ok, Is.True);
        Assert.That(result, Is.EqualTo(MediaTime.FromSeconds(10)));
    }

    [Test]
    public void TryParse_MarkerByPrefix_MatchesFirstHit()
    {
        var markers = new[]
        {
            new SceneMarker(MediaTime.FromSeconds(2), "Intro"),
            new SceneMarker(MediaTime.FromSeconds(5), "Interlude"),
        };

        bool ok = GotoTimecodeParser.TryParse(
            "@in",
            FrameRate,
            MediaTime.Zero,
            markers,
            TimeDisplayFormat.Time,
            out MediaTime result,
            out _
        );

        Assert.That(ok, Is.True);
        Assert.That(result, Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    [Test]
    public void TryParse_MarkerNotFound_ReturnsError()
    {
        var markers = new[] { new SceneMarker(MediaTime.FromSeconds(2), "Intro") };

        bool ok = GotoTimecodeParser.TryParse(
            "@missing",
            FrameRate,
            MediaTime.Zero,
            markers,
            TimeDisplayFormat.Time,
            out _,
            out GotoTimecodeError error
        );

        Assert.That(ok, Is.False);
        Assert.That(error, Is.EqualTo(GotoTimecodeError.MarkerNotFound));
    }

    [Test]
    public void TryParse_MarkerByPrefix_TimeOrderDoesNotOverrideDeclarationOrder()
    {
        // Tie-breaker contract: when multiple markers share a prefix, the first
        // in declaration order wins regardless of which has the earlier Time.
        var markers = new[]
        {
            new SceneMarker(MediaTime.FromSeconds(10), "Interlude"),
            new SceneMarker(MediaTime.FromSeconds(2), "Intro"),
        };

        bool ok = GotoTimecodeParser.TryParse(
            "@in",
            FrameRate,
            MediaTime.Zero,
            markers,
            TimeDisplayFormat.Time,
            out MediaTime result,
            out _
        );

        Assert.That(ok, Is.True);
        Assert.That(result, Is.EqualTo(MediaTime.FromSeconds(10)));
    }

    [TestCase("@INTRO")]
    [TestCase("@Intro")]
    [TestCase("@intro")]
    public void TryParse_MarkerName_IsCaseInsensitive(string input)
    {
        var markers = new[] { new SceneMarker(MediaTime.FromSeconds(2), "Intro") };

        bool ok = GotoTimecodeParser.TryParse(
            input,
            FrameRate,
            MediaTime.Zero,
            markers,
            TimeDisplayFormat.Time,
            out MediaTime result,
            out _
        );

        Assert.That(ok, Is.True);
        Assert.That(result, Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    [Test]
    public void TryParse_MarkerWithEmptyName_IsSkipped()
    {
        var markers = new[]
        {
            new SceneMarker(MediaTime.FromSeconds(1), ""),
            new SceneMarker(MediaTime.FromSeconds(5), "Outro"),
        };

        bool ok = GotoTimecodeParser.TryParse(
            "@outro",
            FrameRate,
            MediaTime.Zero,
            markers,
            TimeDisplayFormat.Time,
            out MediaTime result,
            out _
        );

        Assert.That(ok, Is.True);
        Assert.That(result, Is.EqualTo(MediaTime.FromSeconds(5)));
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("abc")]
    [TestCase("+5x")]
    [TestCase("+abcs")]
    [TestCase("#abc")]
    [TestCase("@")]
    [TestCase("+")]
    [TestCase("100")]
    [TestCase("1.5")]
    [TestCase("+-5s")]
    [TestCase("--5s")]
    [TestCase("+-1m")]
    [TestCase("+-5f")]
    [TestCase("--5f")]
    [TestCase("-+5s")]
    [TestCase("-+5m")]
    [TestCase("-+5f")]
    public void TryParse_InvalidInput_ReturnsError(string input)
    {
        bool ok = GotoTimecodeParser.TryParse(
            input,
            FrameRate,
            MediaTime.Zero,
            EmptyMarkers,
            TimeDisplayFormat.Time,
            out _,
            out GotoTimecodeError error
        );

        Assert.That(ok, Is.False);
        Assert.That(error, Is.EqualTo(GotoTimecodeError.InvalidFormat));
    }

    [Test]
    public void TryParse_NullInput_ReturnsError()
    {
        bool ok = GotoTimecodeParser.TryParse(
            null,
            FrameRate,
            MediaTime.Zero,
            EmptyMarkers,
            TimeDisplayFormat.Time,
            out _,
            out GotoTimecodeError error
        );

        Assert.That(ok, Is.False);
        Assert.That(error, Is.EqualTo(GotoTimecodeError.InvalidFormat));
    }

    [TestCase("-10f")]
    [TestCase("#-30")]
    public void TryParse_NegativeFrame_ReturnsOutOfRange(string input)
    {
        bool ok = GotoTimecodeParser.TryParse(
            input,
            FrameRate,
            MediaTime.Zero,
            EmptyMarkers,
            TimeDisplayFormat.Time,
            out _,
            out GotoTimecodeError error
        );

        Assert.That(ok, Is.False);
        Assert.That(error, Is.EqualTo(GotoTimecodeError.OutOfRange));
    }

    [TestCase("+1e20s")]
    [TestCase("-1e20s")]
    [TestCase("+1e20m")]
    [TestCase("+1e20f")]
    [TestCase("+99999999999999s")]
    public void TryParse_RelativeOutOfRange_ReturnsOutOfRangeWithoutThrowing(string input)
    {
        bool ok = GotoTimecodeParser.TryParse(
            input,
            FrameRate,
            MediaTime.Zero,
            EmptyMarkers,
            TimeDisplayFormat.Time,
            out _,
            out GotoTimecodeError error
        );

        Assert.That(ok, Is.False);
        Assert.That(error, Is.EqualTo(GotoTimecodeError.OutOfRange));
    }

    // A TimeSpan reaches past the range of MediaTime (about 414 years).
    [TestCase("200000.00:00:00")]
    [TestCase("10675199.02:48:05")]
    public void TryParse_AbsoluteBeyondTheRangeOfMediaTime_ReturnsOutOfRange(string input)
    {
        bool ok = GotoTimecodeParser.TryParse(
            input,
            FrameRate,
            MediaTime.Zero,
            EmptyMarkers,
            TimeDisplayFormat.Time,
            out _,
            out GotoTimecodeError error
        );

        Assert.That(ok, Is.False);
        Assert.That(error, Is.EqualTo(GotoTimecodeError.OutOfRange));
    }

    [Test]
    public void TryParse_RelativeOverflowOnAddition_ReturnsOutOfRange()
    {
        // The delta alone fits in a MediaTime, but adding it to half of MaxValue overflows.
        // This is a different path from the FromSeconds overflow.
        var current = new MediaTime(MediaTime.MaxValue.Flicks / 2);
        bool ok = GotoTimecodeParser.TryParse(
            "+1e10s",
            FrameRate,
            current,
            EmptyMarkers,
            TimeDisplayFormat.Time,
            out _,
            out GotoTimecodeError error
        );

        Assert.That(ok, Is.False);
        Assert.That(error, Is.EqualTo(GotoTimecodeError.OutOfRange));
    }

    [TestCase(0)]
    [TestCase(-1)]
    public void TryParse_NonPositiveFrameRate_Throws(int frameRate)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            GotoTimecodeParser.TryParse(
                "30f",
                new Rational(frameRate),
                MediaTime.Zero,
                EmptyMarkers,
                TimeDisplayFormat.Time,
                out _,
                out _
            )
        );
    }
}
