using System.Globalization;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class SceneTimeRangeServiceTests
{
    private HistoryHarness _harness = null!;
    private Scene _scene = null!;
    private HistoryManager _history = null!;
    private SceneTimeRangeService _service = null!;

    [SetUp]
    public void Setup()
    {
        _scene = new Scene(100, 100, string.Empty)
        {
            Start = { Value = MediaTime.FromSeconds(1) },
            Duration = { Value = MediaTime.FromSeconds(5) },
        };
        _harness = new HistoryHarness(_scene);
        _history = _harness.History;
        _service = new SceneTimeRangeService(_history);
    }

    [TearDown]
    public void TearDown()
    {
        _harness.Dispose();
    }

    [Test]
    public void Constructor_NullHistoryManager_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new SceneTimeRangeService(null!));
    }

    [Test]
    public void SetStart_NegativeValue_ClampsToZero()
    {
        _service.SetStart(_scene, MediaTime.FromSeconds(-3));

        Assert.That(_scene.Start.Value, Is.EqualTo(MediaTime.Zero));
    }

    [Test]
    public void SetStart_KeepsSceneEnd_WhenInsideRange()
    {
        MediaTime originalEnd = _scene.Start.Value + _scene.Duration.Value;

        _service.SetStart(_scene, MediaTime.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(_scene.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(_scene.Start.Value + _scene.Duration.Value, Is.EqualTo(originalEnd));
        });
    }

    [Test]
    public void SetStart_CommitsExactlyOneHistoryEntry()
    {
        int before = _history.UndoCount;

        _service.SetStart(_scene, MediaTime.FromSeconds(2));

        Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
    }

    [Test]
    public void SetEnd_BeforeSceneStart_ShiftsSceneBack()
    {
        // Scene Start=1s, Duration=5s => End=6s. Setting End to 0.5s should pull start back.
        _service.SetEnd(_scene, MediaTime.FromSeconds(0.5));

        Assert.That(_scene.Start.Value, Is.LessThan(MediaTime.FromSeconds(1)));
    }

    [Test]
    public void SetEnd_ExtendsDuration()
    {
        _service.SetEnd(_scene, MediaTime.FromSeconds(10));

        Assert.That(_scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(9)));
    }

    [Test]
    public void SetEnd_CommitsExactlyOneHistoryEntry()
    {
        int before = _history.UndoCount;

        _service.SetEnd(_scene, MediaTime.FromSeconds(10));

        Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
    }

    [Test]
    public void UpdateEndDrag_Alone_DoesNotCommit()
    {
        int before = _history.UndoCount;

        _service.UpdateEndDrag(_scene, MediaTime.FromSeconds(10));

        Assert.That(_history.UndoCount, Is.EqualTo(before));
    }

    [Test]
    public void UpdateEndDrag_InACompletedEditSession_RecordsOneEntry()
    {
        int before = _history.UndoCount;

        EditSession session = _history.BeginEdit(CommandNames.ChangeSceneDuration);
        using (session.Enter())
        {
            _service.UpdateEndDrag(_scene, MediaTime.FromSeconds(8));
            _service.UpdateEndDrag(_scene, MediaTime.FromSeconds(10));
        }
        session.Complete();

        Assert.Multiple(() =>
        {
            Assert.That(_scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(9)));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void UpdateStartDrag_PreservesInitialSceneEnd_AcrossPointerFrames()
    {
        MediaTime initialStart = _scene.Start.Value;
        MediaTime initialDuration = _scene.Duration.Value;
        MediaTime initialEnd = initialStart + initialDuration;

        _service.UpdateStartDrag(_scene, MediaTime.FromSeconds(2), initialStart, initialDuration);
        _service.UpdateStartDrag(_scene, MediaTime.FromSeconds(3), initialStart, initialDuration);

        Assert.Multiple(() =>
        {
            Assert.That(_scene.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            // End must stay pinned: without this, each drag frame compounds the previous one.
            Assert.That(_scene.Start.Value + _scene.Duration.Value, Is.EqualTo(initialEnd));
        });
    }

    [Test]
    public void UpdateStartDrag_InACancelledEditSession_RestoresInitialValues()
    {
        MediaTime initialStart = _scene.Start.Value;
        MediaTime initialDuration = _scene.Duration.Value;
        int before = _history.UndoCount;

        EditSession session = _history.BeginEdit(CommandNames.ChangeSceneStart);
        using (session.Enter())
        {
            _service.UpdateStartDrag(_scene, MediaTime.FromSeconds(4), initialStart, initialDuration);
        }
        session.Cancel();

        Assert.Multiple(() =>
        {
            Assert.That(_scene.Start.Value, Is.EqualTo(initialStart));
            Assert.That(_scene.Duration.Value, Is.EqualTo(initialDuration));
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void UpdateEndDrag_PointerBeforeStart_KeepsStartPinned()
    {
        // Moving the end before the start keeps the start and rounds the duration up to one frame.
        MediaTime initialStart = _scene.Start.Value;

        _service.UpdateEndDrag(_scene, MediaTime.Zero);

        Assert.Multiple(() =>
        {
            Assert.That(_scene.Start.Value, Is.EqualTo(initialStart));
            // duration clamped to one frame (default rate = 30 fps)
            Assert.That(_scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(1d / 30)));
        });
    }

    [Test]
    public void UpdateStartDrag_PointerAfterInitialEnd_ClampsToOneFrameBeforeEnd()
    {
        // Moving the start past the end does not extend the end; the start stops one frame before it.
        MediaTime initialStart = _scene.Start.Value;
        MediaTime initialDuration = _scene.Duration.Value;
        MediaTime initialEnd = initialStart + initialDuration;
        MediaTime frame = MediaTime.FromSeconds(1d / 30);

        _service.UpdateStartDrag(_scene, MediaTime.FromSeconds(100), initialStart, initialDuration);

        Assert.Multiple(() =>
        {
            Assert.That(_scene.Start.Value, Is.EqualTo(initialEnd - frame));
            Assert.That(_scene.Start.Value + _scene.Duration.Value, Is.EqualTo(initialEnd));
        });
    }

    // Shuttle playback leaves the playhead between frames, and a start there would export another frame than the
    // preview shows (#6258).
    [TestCase("30", 99.7, 100)]
    [TestCase("30", 99.4, 99)]
    [TestCase("30", 99.5, 100)]
    [TestCase("30000/1001", 99.7, 100)]
    [TestCase("30000/1001", 99.4, 99)]
    [TestCase("30000/1001", 99.5, 100)]
    public void SetStart_BetweenFrames_GoesToTheNearestFrame(string rateText, double frames, int expected)
    {
        Rational rate = UseRate(rateText);
        _scene.Duration.Value = MediaTime.FromFrames(300, rate) - _scene.Start.Value;

        _service.SetStart(_scene, Frames(frames, rate));

        Assert.Multiple(() =>
        {
            Assert.That(_scene.Start.Value, Is.EqualTo(MediaTime.FromFrames(expected, rate)));
            Assert.That(_scene.Start.Value + _scene.Duration.Value, Is.EqualTo(MediaTime.FromFrames(300, rate)));
        });
    }

    // end and newStart are counted in frames; the end is between two.
    [TestCase(150.4, 200, 150, 201)]
    [TestCase(150.6, 200, 151, 201)]
    [TestCase(150.4, 150.7, 150, 152)]
    [TestCase(150.4, 150.4, 149, 150.4)]
    [TestCase(150.4, 150, 149, 150.4)]
    [TestCase(150.6, 150.2, 150, 151)]
    [TestCase(0.4, 0, 0, 1)]
    public void SetStart_AtTheEndOfASceneEndingBetweenFrames_StoresAFrameAndKeepsOne(
        double end,
        double newStart,
        int start,
        double newEnd
    )
    {
        Rational rate = UseRate("30");
        _scene.Start.Value = MediaTime.Zero;
        _scene.Duration.Value = Frames(end, rate);

        _service.SetStart(_scene, Frames(newStart, rate));

        Assert.Multiple(() =>
        {
            Assert.That(_scene.Start.Value, Is.EqualTo(MediaTime.FromFrames(start, rate)));
            Assert.That(_scene.Start.Value + _scene.Duration.Value, Is.EqualTo(Frames(newEnd, rate)));
        });
    }

    // The scene starts at frame 30; an end before that moves the start to the frame before the new end.
    [TestCase(10.4, 9)]
    [TestCase(10.6, 10)]
    [TestCase(0.3, 0)]
    public void SetEnd_BeforeSceneStart_AtATimeBetweenFrames_StartsOnAFrame(double newEnd, int start)
    {
        Rational rate = UseRate("30");

        _service.SetEnd(_scene, Frames(newEnd, rate));

        Assert.Multiple(() =>
        {
            Assert.That(_scene.Start.Value, Is.EqualTo(MediaTime.FromFrames(start, rate)));
            Assert.That(_scene.Start.Value + _scene.Duration.Value, Is.EqualTo(MediaTime.FromFrames(30, rate)));
        });
    }

    [TestCase(180.4, 179)]
    [TestCase(180.6, 180)]
    public void UpdateStartDrag_PastAnEndBetweenFrames_StopsOnAFrame(double end, int start)
    {
        Rational rate = UseRate("30");
        MediaTime initialStart = _scene.Start.Value;
        MediaTime initialDuration = Frames(end, rate) - initialStart;
        _scene.Duration.Value = initialDuration;

        _service.UpdateStartDrag(_scene, MediaTime.FromSeconds(100), initialStart, initialDuration);

        Assert.Multiple(() =>
        {
            Assert.That(_scene.Start.Value, Is.EqualTo(MediaTime.FromFrames(start, rate)));
            Assert.That(_scene.Start.Value + _scene.Duration.Value, Is.EqualTo(Frames(end, rate)));
        });
    }

    private Rational UseRate(string rateText)
    {
        Rational rate = Rational.Parse(rateText, CultureInfo.InvariantCulture);
        _scene.FrameRate.Value = rate;
        return rate;
    }

    private static MediaTime Frames(double frames, Rational rate) =>
        new((long)Math.Round(MediaTime.FromFrames(1, rate).Flicks * frames));
}
