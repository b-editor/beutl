using Beutl.Animation;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

// A video of 20 s from 2 s to 12 s with its sound, music below all of it, a title over the middle and one after it.
[TestFixture]
public sealed class FreezeFrameServiceTests
{
    private readonly DecoderRegistry _decoders = TestMediaHelper.CreateRegistry();
    private readonly EditorConfig _configuration = new();
    private SceneHistoryHarness _harness = null!;
    private FreezeFrameService _service = null!;
    private Element _picture = null!;
    private Element _sound = null!;
    private Element _music = null!;
    private Element _over = null!;
    private Element _later = null!;

    [SetUp]
    public void SetUp()
    {
        _harness = new SceneHistoryHarness("freeze-frame", MediaTime.Zero, Seconds(20));
        // Animations take the time of their element in a project alone.
        new TestHierarchicalRoot().HierarchicalChildren.Add(_harness.Scene);
        _picture = _harness.AddElement(Seconds(2), Seconds(10));
        _sound = _harness.AddElement(Seconds(2), Seconds(10), 1);
        _music = _harness.AddElement(Seconds(0), Seconds(20), 2);
        _over = _harness.AddElement(Seconds(4), Seconds(4), 3);
        _later = _harness.AddElement(Seconds(12), Seconds(3), 3);
        TrimTestMedia.AddMedia(_picture, nameof(SourceVideo), 100, offsetSeconds: 1);
        TrimTestMedia.AddMedia(_sound, nameof(SourceSound), 100, offsetSeconds: 1);
        TrimTestMedia.AddMedia(_music, nameof(SourceSound), 100);
        _over.Objects.Add(new TextBlock());
        _later.Objects.Add(new TextBlock());
        _harness.Scene.Groups.Add([_picture.Id.Value, _sound.Id.Value]);
        _harness.History.Commit("Setup");
        _service = new FreezeFrameService(_harness.History, _configuration, _decoders);
    }

    [TearDown]
    public void TearDown() => _harness.Dispose();

    [Test]
    public void A_still_is_put_in_and_all_that_comes_later_moves_back()
    {
        IReadOnlyList<Element> stills = _service.Insert(_harness.Scene, _picture, Seconds(6), Seconds(3))!;

        Assert.Multiple(() =>
        {
            Assert.That(Pieces(0), Is.EqualTo(new[] { (2.0, 6.0), (6.0, 9.0), (9.0, 15.0) }));
            Assert.That(Pieces(1), Is.EqualTo(Pieces(0)), "The sound stays with the picture.");
            Assert.That(Pieces(2), Is.EqualTo(new[] { (0.0, 20.0) }), "The music goes on.");
            Assert.That(Pieces(3), Is.EqualTo(new[] { (4.0, 11.0), (15.0, 18.0) }), "The title over it lasts as much longer.");
            Assert.That(stills.Select(still => still.Range), Is.All.EqualTo(new TimeRange(Seconds(6), Seconds(3))));
            Assert.That(stills.Select(FreezeFrameService.StandsStill), Is.All.True);
            Assert.That(_harness.Scene.Groups.Select(group => group.Count), Is.EqualTo(new[] { 2, 2, 2 }));
            Assert.That(_harness.Scene.FindGroup(stills[0].Id.Value), Does.Contain(stills[1].Id.Value));
            // One second into the file at the start, 4 s later at the cut.
            Assert.That(ShownAt(6), Is.EqualTo(5).Within(0.001));
            Assert.That(ShownAt(8.9), Is.EqualTo(5).Within(0.001));
            Assert.That(ShownAt(10), Is.EqualTo(6).Within(0.001));
            Assert.That(FreezeFrameService.CanFreeze(_harness.Scene, stills[0], Seconds(7)), Is.False);
        });

        // As no media passes, its end goes as far as one likes.
        new ElementResizeService(_harness.History, _configuration, _decoders).Resize(
            _harness.Scene, [.. stills.Select(still => new ElementResizeRequest(still, still.Start.Value, Seconds(60), still.ZIndex.Value))], ripple: true);
        Assert.That(stills[0].Length.Value, Is.EqualTo(Seconds(60)));
        Assert.That(Pieces(0)[^1], Is.EqualTo((66.0, 72.0)));

        _harness.History.Undo();
        _harness.History.Undo();
        Assert.That(Pieces(0), Is.EqualTo(new[] { (2.0, 12.0) }), "One step of the history.");
        Assert.That(Pieces(3), Is.EqualTo(new[] { (4.0, 8.0), (12.0, 15.0) }));
        Assert.That(_harness.Scene.Groups, Has.Count.EqualTo(1));
    }

    [Test]
    public void The_animations_are_held_where_they_are_and_go_on_after_it()
    {
        SourceVideo video = _picture.Objects.OfType<SourceVideo>().Single();
        video.Speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(useGlobalClock: false));
        video.Opacity.SetKeyFrameAnimation(Animate((0, 0), (10, 100)));
        var blur = new Blur();
        blur.Sigma.SetKeyFrameAnimation(new KeyFrameAnimation<Size>
        {
            KeyFrames =
            {
                new KeyFrame<Size> { Value = { Value = new Size(0, 0) }, Easing = { Value = new Beutl.Animation.Easings.LinearEasing() } },
                new KeyFrame<Size> { KeyTime = { Value = Seconds(10) }, Value = { Value = new Size(10, 20) }, Easing = { Value = new Beutl.Animation.Easings.LinearEasing() } },
            },
        });
        video.FilterEffect.Value = blur;
        var title = (TextBlock)_over.Objects[0];
        title.Opacity.SetKeyFrameAnimation(Animate((1, 0), (3, 100)));
        _harness.History.Commit("Setup");
        double shown = ShownAt(6);

        Element still = _service.Insert(_harness.Scene, _picture, Seconds(6), Seconds(3))![0];

        SourceVideo stopped = still.Objects.OfType<SourceVideo>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(stopped.Opacity.GetPropertyAnimation(), Is.Null);
            Assert.That(stopped.Opacity.Value, Is.EqualTo(40).Within(0.01));
            Assert.That(((Blur)stopped.FilterEffect.Value!).Sigma.Value, Is.EqualTo(new Size(4, 8)));
            Assert.That(ShownAt(6), Is.EqualTo(shown).Within(0.02));
            Assert.That(ShownAt(8.9), Is.EqualTo(ShownAt(6)));
            Assert.That(ShownAt(9), Is.EqualTo(shown).Within(0.02));
            Assert.That(title.Opacity.GetKeyFrameAnimation()!.KeyFrames.Select(key => key.KeyTime.Value), Is.EqualTo(new[] { Seconds(1), Seconds(6) }));
        });
    }

    [Test]
    public void A_time_controller_decides_which_moment_is_held()
    {
        SourceVideo video = _picture.Objects.OfType<SourceVideo>().Single();
        video.Opacity.SetKeyFrameAnimation(Animate((0, 0), (20, 100)));
        // It is at 4 s of its element, which the controller makes 10 s.
        _picture.Objects.Add(new DrawableTimeController { Speed = { Value = 200 }, OffsetPosition = { Value = Seconds(1) } });
        _harness.History.Commit("Setup");

        SourceVideo stopped = _service.Insert(_harness.Scene, _picture, Seconds(6), Seconds(3))![0].Objects.OfType<SourceVideo>().Single();

        Assert.That(stopped.OffsetPosition.Value.ToSeconds(), Is.EqualTo(11).Within(0.001));
        Assert.That(stopped.Opacity.Value, Is.EqualTo(50).Within(0.01));
    }

    [Test]
    public void An_expression_of_the_offset_does_not_move_the_still()
    {
        SourceVideo video = _picture.Objects.OfType<SourceVideo>().Single();
        video.OffsetPosition.Expression = Expression.Create<MediaTime>("TimeSpan.FromSeconds(Time / 2)");
        _harness.History.Commit("Setup");
        double shown = ShownAt(6);
        Assert.That(shown - ShownAt(5), Is.EqualTo(1.5).Within(0.001), "It moves before.");

        _service.Insert(_harness.Scene, _picture, Seconds(6), Seconds(3));

        Assert.That(ShownAt(6), Is.EqualTo(shown).Within(0.001));
        Assert.That(ShownAt(8.9), Is.EqualTo(shown).Within(0.001));
    }

    [Test]
    public void Keyframes_below_an_expression_of_the_speed_do_not_come_back()
    {
        SourceVideo video = _picture.Objects.OfType<SourceVideo>().Single();
        video.Speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(useGlobalClock: false));
        video.Speed.Expression = Expression.Create<float>("100");
        _harness.History.Commit("Setup");

        Element still = _service.Insert(_harness.Scene, _picture, Seconds(6), Seconds(3))![0];

        Assert.That(FreezeFrameService.StandsStill(still), Is.True);
        Assert.That(ShownAt(8.9), Is.EqualTo(ShownAt(6)));
    }

    [Test]
    public async Task The_sound_is_silent_while_the_picture_stands_still_and_then_goes_on()
    {
        // The music would be heard too.
        _harness.Scene.RemoveChild(_music);
        float[] before = await HearAsync(6);

        _service.Insert(_harness.Scene, _picture, Seconds(6), Seconds(3));

        Assert.That(await HearAsync(6), Is.All.Zero);
        Assert.That(await HearAsync(8.5), Is.All.Zero);
        Assert.That(before.Max(), Is.GreaterThan(0.01));
        Assert.That((await HearAsync(9)).Skip(100).Zip(before.Skip(100), (now, then) => Math.Abs(now - then)).Max(), Is.LessThan(0.01));

        async Task<float[]> HearAsync(double at)
        {
            var heard = new List<float>();
            foreach (Element element in _harness.Scene.Children.Where(item => item.ZIndex.Value == 1 && item.Range.Contains(Seconds(at))).ToArray())
            {
                heard.AddRange(await ElementAudioSampler.ReadMonoAsync(
                    _harness.Scene, element, new TimeRange(Seconds(at), Seconds(0.4)), 48000, TestFonts.Manager, _decoders, CancellationToken.None));
            }

            return [.. heard];
        }
    }

    [Test]
    public void Nothing_changes_when_a_locked_element_would_have_to_move()
    {
        _later.IsLocked.Value = true;
        _harness.History.Commit("Setup");
        int steps = _harness.History.UndoCount;

        Assert.That(_service.Insert(_harness.Scene, _picture, Seconds(6), Seconds(3)), Is.Null);
        Assert.That(_harness.History.UndoCount, Is.EqualTo(steps));
        Assert.That(Pieces(0), Is.EqualTo(new[] { (2.0, 12.0) }));
    }

    [Test]
    public void At_the_start_of_a_video_the_still_goes_before_it_in_the_same_group()
    {
        Element box = new ElementGroupService(_harness.History, _configuration).Group(_harness.Scene, [_picture, _sound])!;
        double shown = ShownAt(2);

        IReadOnlyList<Element> stills = _service.Insert(_harness.Scene, _picture, Seconds(2), Seconds(3))!;

        Assert.Multiple(() =>
        {
            Assert.That(_harness.Scene.Children, Has.Count.EqualTo(8), "Nothing was split.");
            Assert.That(_picture.Range, Is.EqualTo(new TimeRange(Seconds(5), Seconds(10))));
            Assert.That(stills[0].Range, Is.EqualTo(new TimeRange(Seconds(2), Seconds(3))));
            Assert.That(ShownAt(4), Is.EqualTo(shown).Within(0.001));
            Assert.That(box.Range, Is.EqualTo(new TimeRange(Seconds(2), Seconds(13))));
            Assert.That(GroupElement.Of(box)!.Value.GetMembers(_harness.Scene), Is.SupersetOf(stills));
        });
    }

    [Test]
    public void To_the_end_only_the_picture_stops_and_stays_linked_with_the_sound()
    {
        Element still = _service.FreezeToEnd(_harness.Scene, _picture, Seconds(6))[0];

        Assert.Multiple(() =>
        {
            Assert.That(Pieces(0), Is.EqualTo(new[] { (2.0, 6.0), (6.0, 12.0) }));
            Assert.That(Pieces(1), Is.EqualTo(new[] { (2.0, 12.0) }));
            Assert.That(_later.Start.Value, Is.EqualTo(Seconds(12)));
            Assert.That(ShownAt(11.9), Is.EqualTo(5).Within(0.001));
            Assert.That(_harness.Scene.Groups.Single(), Is.EquivalentTo(new[] { _picture.Id.Value, _sound.Id.Value, still.Id.Value }));
            Assert.That((FreezeFrameService.StandsStill(still), FreezeFrameService.StandsStill(_sound)), Is.EqualTo((true, false)));
        });

        _harness.History.Undo();
        Assert.That(Pieces(0), Is.EqualTo(new[] { (2.0, 12.0) }));
        Assert.That(_harness.Scene.Groups.Single(), Has.Count.EqualTo(2));
    }

    private static MediaTime Seconds(double value) => MediaTime.FromSeconds(value);

    private static KeyFrameAnimation<float> Animate(params (double At, float Value)[] keys)
    {
        var animation = new KeyFrameAnimation<float>();
        foreach ((double at, float value) in keys)
        {
            animation.KeyFrames.Add(new KeyFrame<float>
            {
                KeyTime = { Value = Seconds(at) },
                Value = { Value = value },
                Easing = { Value = new Beutl.Animation.Easings.LinearEasing() },
            });
        }

        return animation;
    }

    private (double Start, double End)[] Pieces(int layer)
        =>
        [
            .. _harness.Scene.Children.Where(element => element.ZIndex.Value == layer).OrderBy(element => element.Start.Value)
                .Select(element => (element.Start.Value.ToSeconds(), element.Range.End.ToSeconds())),
        ];

    // Where in the file the picture at that time is.
    private double ShownAt(double seconds)
    {
        Element element = _harness.Scene.Children.Single(item => item.Objects.OfType<SourceVideo>().Any() && item.Range.Contains(Seconds(seconds)));
        using var resource = (SourceVideo.Resource)element.Objects.OfType<SourceVideo>().Single()
            .ToResource(new CompositionContext(Seconds(seconds)) { Decoders = _decoders, Fonts = TestFonts.Manager });
        return resource.SourcePosition.ToSeconds();
    }
}
