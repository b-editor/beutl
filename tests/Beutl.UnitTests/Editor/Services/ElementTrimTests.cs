using System.Text.RegularExpressions;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;
using static Beutl.UnitTests.TestInfrastructure.TrimTestMedia;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public sealed class ElementTrimTests
{
    private readonly DecoderRegistry _decoders = TestMediaHelper.CreateRegistry();
    private SceneHistoryHarness _harness = null!;
    private ElementStructureService _service = null!;

    private Scene Scene => _harness.Scene;

    [SetUp]
    public void SetUp()
    {
        _harness = new SceneHistoryHarness("beutl_trim", start: MediaTime.Zero, duration: Seconds(60));
        // Animations take the time of their element in a project alone.
        new TestHierarchicalRoot().HierarchicalChildren.Add(Scene);
        _service = new ElementStructureService(_harness.History, new EditorConfig(), _decoders);
    }

    [TearDown]
    public void TearDown() => _harness.Dispose();

    [TestCase(true, false, 5, 5, 10)]
    [TestCase(false, false, 2, 3, 10)]
    [TestCase(true, true, 2, 5, 7)]
    [TestCase(false, true, 2, 3, 5)]
    public void Trim_leaves_the_rest_and_closes_the_gap_with_ripple(bool atStart, bool ripple, double start, double length, double later)
    {
        Element element = _harness.AddElement(Seconds(2), Seconds(8));
        Element after = _harness.AddElement(Seconds(10), Seconds(4));
        Element beside = _harness.AddElement(Seconds(10), Seconds(4), 1);
        Guid id = element.Id.Value;
        _harness.History.Commit("Setup");

        Assert.That(_service.Trim(Scene, [element], Seconds(5), atStart, ripple), Is.EqualTo(new[] { element }));

        Assert.Multiple(() =>
        {
            Assert.That(Scene.Children, Has.Count.EqualTo(3));
            Assert.That(element.Id.Value, Is.EqualTo(id));
            Assert.That(element.Range, Is.EqualTo(new TimeRange(Seconds(start), Seconds(length))));
            Assert.That(after.Start.Value, Is.EqualTo(Seconds(later)));
            Assert.That(beside.Start.Value, Is.EqualTo(Seconds(10)), "Another layer stays.");
        });
    }

    [TestCase(true, 5)]
    [TestCase(false, 3)]
    public void Trim_keeps_what_the_rest_shows(bool atStart, double shown)
    {
        Element element = _harness.AddElement(Seconds(2), Seconds(8));
        SourceVideo video = CreateVideo(20, speed: 150, offsetSeconds: 1);
        KeyFrameAnimation<float> opacity = CreateSpeedRamp(useGlobalClock: false);
        video.Opacity.SetKeyFrameAnimation(opacity);
        element.AddObject(video);
        _harness.History.Commit("Setup");
        double before = ShownAt(video, shown);

        _service.Trim(Scene, [element], Seconds(5), atStart, ripple: false);

        Assert.Multiple(() =>
        {
            Assert.That(ShownAt(video, shown), Is.EqualTo(before).Within(0.001));
            Assert.That(opacity.KeyFrames.Select(key => element.Start.Value + key.KeyTime.Value),
                Is.EqualTo(new[] { Seconds(2), Seconds(12) }));
        });
    }

    [TestCase(nameof(SourceVideo), true)]
    [TestCase(nameof(SourceSound), true)]
    [TestCase("reverse", true)]
    [TestCase("reverse", false)]
    [TestCase("frames", true)]
    public void Trim_leaves_what_splitting_and_deleting_leaves(string content, bool atStart)
    {
        Element element = _harness.AddElement(Seconds(2), Seconds(8));
        if (content is "reverse" or "frames")
        {
            element.AddObject(CreateVideo(20, speed: 100, offsetSeconds: 1));
            element.AddObject(content == "reverse"
                ? new DrawableTimeController { Reverse = { Value = true } }
                : new DrawableTimeController { FrameRate = { Value = 4f } });
        }
        else
        {
            AddMedia(element, content, 100, offsetSeconds: 1, speedAnimation: CreateSpeedRamp(useGlobalClock: false));
        }

        element.Markers.Add(new ElementMarker(Seconds(1), "before"));
        element.Markers.Add(new ElementMarker(Seconds(6), "after"));
        _harness.History.Commit("Setup");

        _service.Split(Scene, [element], Seconds(5));
        Element back = Scene.Children.Single(child => child != element);
        _service.Delete(Scene, [atStart ? element : back]);
        string expected = Saved(Scene.Children.Single());
        _harness.History.Undo();
        _harness.History.Undo();

        _service.Trim(Scene, [element], Seconds(5), atStart, ripple: false);

        Assert.That(Saved(Scene.Children.Single()), Is.EqualTo(expected));
    }

    [Test]
    public void Trim_leaves_locked_elements_and_those_away_from_the_cut()
    {
        Element element = _harness.AddElement(Seconds(2), Seconds(8));
        Element locked = _harness.AddElement(Seconds(2), Seconds(8), 1);
        Element away = _harness.AddElement(Seconds(5), Seconds(8), 2);
        locked.IsLocked.Value = true;
        Scene.Groups.Add([element.Id.Value, locked.Id.Value, away.Id.Value]);
        _harness.History.Commit("Setup");

        IReadOnlyList<Element> trimmed = _service.Trim(Scene, [element, locked, away], Seconds(5), atStart: true, ripple: false);

        Assert.Multiple(() =>
        {
            Assert.That(trimmed, Is.EqualTo(new[] { element }));
            Assert.That(locked.Range, Is.EqualTo(new TimeRange(Seconds(2), Seconds(8))));
            Assert.That(away.Range, Is.EqualTo(new TimeRange(Seconds(5), Seconds(8))));
            Assert.That(Scene.FindGroup(element.Id.Value), Is.EquivalentTo(new[] { element.Id.Value, locked.Id.Value, away.Id.Value }));
        });
    }

    [Test]
    public void Trim_of_a_group_with_ripple_moves_it_with_its_content()
    {
        Element group = _harness.AddElement(Seconds(2), Seconds(8));
        group.AddObject(new DrawableGroup());
        Element member = _harness.AddElement(Seconds(3), Seconds(6), 1);
        member.AddObject(new RectShape());
        Element after = _harness.AddElement(Seconds(10), Seconds(4), 1);
        after.AddObject(new RectShape());
        group.Objects.OfType<PortalObject>().Single().Count.Value = 1;
        _harness.History.Commit("Setup");
        int steps = _harness.History.UndoCount;

        _service.Trim(Scene, [group, member], Seconds(5), atStart: true, ripple: true);

        Assert.Multiple(() =>
        {
            Assert.That(group.Range, Is.EqualTo(new TimeRange(Seconds(2), Seconds(5))));
            Assert.That(member.Range, Is.EqualTo(new TimeRange(Seconds(2), Seconds(4))));
            Assert.That(after.Start.Value, Is.EqualTo(Seconds(7)));
            Assert.That(_harness.History.UndoCount, Is.EqualTo(steps + 1));
        });

        _harness.History.Undo();
        Assert.That(member.Range, Is.EqualTo(new TimeRange(Seconds(3), Seconds(6))));
        Assert.That(after.Start.Value, Is.EqualTo(Seconds(10)));
    }

    private double ShownAt(SourceVideo video, double seconds)
    {
        using var resource = (SourceVideo.Resource)video
            .ToResource(new CompositionContext(Seconds(seconds)) { Decoders = _decoders, Fonts = TestFonts.Manager });
        return resource.SourcePosition.ToSeconds();
    }

    // The back piece of a split has Ids of its own.
    private static string Saved(Element element)
        => Regex.Replace(CoreSerializer.SerializeToJsonObject(element).ToString(),
            "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", "id");
}
