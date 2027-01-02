using Beutl.Animation;
using Beutl.Audio;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

// A recording of 20 s with its picture, music below all of it, and a title at 12 s.
[TestFixture]
public class SceneRangeCutServiceTests
{
    private SceneHistoryHarness _harness = null!;
    private SceneRangeCutService _service = null!;
    private Element _voice = null!;
    private Element _music = null!;
    private Element _title = null!;

    [SetUp]
    public void SetUp()
    {
        _harness = new SceneHistoryHarness("range-cut");
        _voice = _harness.AddElement(Seconds(0), Seconds(20));
        Element picture = _harness.AddElement(Seconds(0), Seconds(20), 1);
        _music = _harness.AddElement(Seconds(0), Seconds(20), 2);
        _title = _harness.AddElement(Seconds(12), Seconds(2), 3);
        _harness.Scene.Groups.Add([_voice.Id.Value, picture.Id.Value]);
        _harness.History.Commit("Setup");
        _service = new SceneRangeCutService(_harness.History, new Beutl.Configuration.EditorConfig(), TestMediaHelper.CreateRegistry());
    }

    [TearDown]
    public void TearDown() => _harness.Dispose();

    [Test]
    public void A_cut_takes_the_sound_and_the_picture_and_moves_up_what_starts_later_on_every_layer()
    {
        Cut(Range(3, 4), Range(8, 10));

        Assert.Multiple(() =>
        {
            Assert.That(Pieces(0), Is.EqualTo(new[] { (0.0, 3.0), (3.0, 7.0), (7.0, 17.0) }));
            Assert.That(Pieces(1), Is.EqualTo(Pieces(0)));
            Assert.That(Pieces(2), Is.EqualTo(new[] { (0.0, 20.0) }), "The music goes on over the cuts.");
            Assert.That(_title.Start.Value, Is.EqualTo(Seconds(9)));
        });

        _harness.History.Undo();
        Assert.That(Pieces(0), Is.EqualTo(new[] { (0.0, 20.0) }), "One step of the history.");
        Assert.That(_title.Start.Value, Is.EqualTo(Seconds(12)));
    }

    [Test]
    public void What_follows_an_element_that_goes_on_over_a_cut_does_not_land_on_it()
    {
        Element next = _harness.AddElement(Seconds(21), Seconds(5), 2);
        _harness.History.Commit("Setup");

        Cut(Range(3, 6));

        Assert.That(next.Start.Value, Is.EqualTo(_music.Range.End));
    }

    [Test]
    public void Locked_elements_stay_where_they_are()
    {
        _title.IsLocked.Value = true;
        _harness.History.Commit("Setup");

        Cut(Range(3, 4));

        Assert.That(_title.Start.Value, Is.EqualTo(Seconds(12)));
    }

    [Test]
    public void A_part_of_what_was_cut_comes_back()
    {
        Cut(Range(4, 10));

        // Of the six seconds that are missing the first two and the last one stay out.
        bool restored = _service.Restore(_harness.Scene, _voice, Seconds(6), [Range(0, 2), Range(5, 6)], "Restore");

        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.True);
            Assert.That(Pieces(0), Is.EqualTo(new[] { (0.0, 4.0), (4.0, 7.0), (7.0, 17.0) }));
            Assert.That(Pieces(1), Is.EqualTo(Pieces(0)));
            Assert.That(_title.Start.Value, Is.EqualTo(Seconds(9)));
        });
    }

    [Test]
    public void What_was_cut_at_the_start_comes_back_with_its_animation()
    {
        var gain = new KeyFrameAnimation<float> { KeyFrames = { new KeyFrame<float> { KeyTime = { Value = Seconds(8) }, Value = { Value = 50 } } } };
        var sound = new SourceSound();
        sound.Gain.SetKeyFrameAnimation(gain);
        _voice.Objects.Add(sound);
        _harness.History.Commit("Setup");
        Cut(Range(0, 6));
        Element rest = _harness.Scene.Children.Single(element => element.ZIndex.Value == 0);
        Assert.That(GetKeyTime(), Is.EqualTo(Seconds(2)));

        // Of the six seconds the first two stay out.
        bool restored = _service.RestoreBefore(_harness.Scene, rest, Seconds(6), [Range(0, 2)], "Restore");

        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.True);
            Assert.That(Pieces(0), Is.EqualTo(new[] { (0.0, 18.0) }));
            Assert.That(Pieces(1), Is.EqualTo(Pieces(0)));
            Assert.That(_title.Start.Value, Is.EqualTo(Seconds(10)));
            Assert.That(GetKeyTime(), Is.EqualTo(Seconds(6)));
        });

        MediaTime GetKeyTime() => _harness.Scene.Children.Single(static element => element.ZIndex.Value == 0)
            .Objects.OfType<SourceSound>().Single().Gain.GetKeyFrameAnimation()!.KeyFrames.Single().KeyTime.Value;
    }

    [Test]
    public void RestoringBeforeAnElementKeepsItsMarkersWithTheContent()
    {
        foreach (Element element in _harness.Scene.Children.Where(static element => element.ZIndex.Value < 2))
            element.Markers.Add(new ElementMarker { Time = { Value = Seconds(8) } });
        _harness.History.Commit("Setup");
        Cut(Range(0, 6));
        Assert.That(GetMarkerTimes(), Is.EqualTo(new[] { Seconds(2), Seconds(2) }));
        Element rest = _harness.Scene.Children.Single(static element => element.ZIndex.Value == 0);

        Assert.That(_service.RestoreBefore(_harness.Scene, rest, Seconds(6), [Range(0, 2)], "Restore"), Is.True);

        Assert.That(GetMarkerTimes(), Is.EqualTo(new[] { Seconds(6), Seconds(6) }));
        _harness.History.Undo();
        Assert.That(GetMarkerTimes(), Is.EqualTo(new[] { Seconds(2), Seconds(2) }));

        MediaTime[] GetMarkerTimes() => [.. _harness.Scene.Children.SelectMany(static element => element.Markers).Select(static marker => marker.Time.Value)];
    }

    [Test]
    public void Nothing_comes_back_onto_a_locked_element()
    {
        Cut(Range(4, 10));
        _harness.Scene.Children.Single(element => element.ZIndex.Value == 0 && element.Start.Value == Seconds(4)).IsLocked.Value = true;
        _harness.History.Commit("Lock");

        Assert.Throws<InvalidOperationException>(() => _service.Restore(_harness.Scene, _voice, Seconds(6), [], "Restore"));

        Assert.That(Pieces(0), Is.EqualTo(new[] { (0.0, 4.0), (4.0, 14.0) }));
        Assert.That(Pieces(1), Is.EqualTo(Pieces(0)));
    }

    [Test]
    public void Nothing_lands_on_music_that_goes_on_below_another_element()
    {
        _harness.AddElement(Seconds(5), Seconds(1), 2);
        Element next = _harness.AddElement(Seconds(21), Seconds(5), 2);
        _harness.History.Commit("Setup");

        Cut(Range(3, 6));

        Assert.That(next.Start.Value, Is.EqualTo(_music.Range.End));
    }

    [Test]
    public void A_cut_in_a_linked_element_that_goes_on_longer_is_made()
    {
        Element longer = _harness.AddElement(Seconds(0), Seconds(30), 4);
        _harness.Scene.Groups[0] = _harness.Scene.Groups[0].Add(longer.Id.Value);
        _harness.History.Commit("Setup");

        _service.Cut(_harness.Scene, [new SceneRangeCut(_voice, [Range(3, 4)]), new SceneRangeCut(longer, [Range(24, 26)])], "Cut");

        Assert.That(Pieces(4), Is.EqualTo(new[] { (0.0, 3.0), (3.0, 23.0), (23.0, 27.0) }));
        Assert.That(Pieces(0), Is.EqualTo(new[] { (0.0, 3.0), (3.0, 19.0) }));
    }

    [Test]
    public void Linked_elements_move_together_where_one_of_them_has_less_room()
    {
        Element sound = _harness.AddElement(Seconds(21), Seconds(5));
        Element picture = _harness.AddElement(Seconds(21), Seconds(5), 2);
        _harness.Scene.Groups.Add([sound.Id.Value, picture.Id.Value]);
        _harness.History.Commit("Setup");

        Cut(Range(3, 6));

        Assert.That(picture.Start.Value, Is.EqualTo(_music.Range.End));
        Assert.That(sound.Start.Value, Is.EqualTo(picture.Start.Value));
    }

    [Test]
    public void Cuts_are_on_frames_and_a_rest_shorter_than_one_goes_with_the_cut()
    {
        double frame = SceneTimeRangeService.GetFrameDuration(_harness.Scene).ToSeconds();
        TimeRange between = SceneRangeCutService.Plan(_harness.Scene, _voice, [Range(frame * 30.4, frame * 40.6)]).Single();
        Assert.That(between.Start.ToSeconds() / frame, Is.EqualTo(30).Within(0.001));
        Assert.That(between.End.ToSeconds() / frame, Is.EqualTo(41).Within(0.001));

        IReadOnlyList<TimeRange> plan = SceneRangeCutService.Plan(_harness.Scene, _voice, [Range(0.01, 1), Range(1.01, 2), Range(5, 5.005)]);

        Assert.That(plan, Is.EqualTo(new[] { Range(0, 2) }));
    }

    private void Cut(params TimeRange[] ranges) => _service.Cut(_harness.Scene, [new SceneRangeCut(_voice, ranges)], "Cut");

    private (double Start, double End)[] Pieces(int layer)
        => [.. _harness.Scene.Children.Where(element => element.ZIndex.Value == layer).OrderBy(element => element.Start.Value)
            .Select(element => (Math.Round(element.Start.Value.ToSeconds(), 3), Math.Round(element.Range.End.ToSeconds(), 3)))];

    private static MediaTime Seconds(double value) => MediaTime.FromSeconds(value);

    private static TimeRange Range(double start, double end) => TimeRange.FromRange(Seconds(start), Seconds(end));
}
