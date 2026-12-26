using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Rendering;

// The flashes check renders only the frames that can differ from the frame before them. A frame it leaves out adds no
// transition, so each test here pins one way a frame can change and shows that the frame that shows it is rendered,
// either in the plan itself or by finding the same flashes with and without the shortcut.
[TestFixture]
public sealed class CheckSceneFlashSkipTests
{
    private const int Width = 320;
    private const int Height = 180;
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
    public void An_Element_that_never_changes_is_rendered_only_around_where_it_starts_and_ends()
    {
        Scene scene = CreateScene(6);
        AddStill(scene, 1, 4);

        bool[] plan = Plan(scene, 6);

        Assert.Multiple(() =>
        {
            Assert.That(plan[0], Is.True, "the first frame sets the level every later frame is compared with");
            AssertRendered(plan, 0.97, 1.03, "the Element starts");
            AssertSkipped(plan, 0.1, 0.9);
            AssertSkipped(plan, 1.2, 4.8);
            AssertRendered(plan, 4.97, 5.03, "the Element ends");
            AssertSkipped(plan, 5.2, 5.9);
        });
    }

    [Test]
    public void A_keyframe_segment_that_changes_a_value_is_rendered_over_its_whole_length()
    {
        Scene scene = CreateScene(6);
        RectShape shape = CreateRect(Colors.White);
        shape.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (1, 100, new LinearEasing()), (3, 0, new LinearEasing()))
        );
        CheckSceneTestHelpers.AddElement(scene, 0, 6).AddObject(shape);

        bool[] plan = Plan(scene, 6);

        Assert.Multiple(() =>
        {
            AssertSkipped(plan, 0.1, 0.9);
            AssertRendered(plan, 1, 3, "the value moves");
            AssertSkipped(plan, 3.2, 5.9);
        });
    }

    [Test]
    public void A_segment_between_equal_keyframe_values_changes_nothing()
    {
        Scene scene = CreateScene(6);
        RectShape shape = CreateRect(Colors.White);
        shape.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (1, 100, new LinearEasing()), (3, 100, new LinearEasing()))
        );
        CheckSceneTestHelpers.AddElement(scene, 0, 6).AddObject(shape);

        AssertSkipped(Plan(scene, 6), 0.2, 5.9);
    }

    // The value jumps at the key that ends the hold, 1.0042 s, which no frame is on: the frame that first shows it is the
    // one after, so a segment is rendered a little beyond its end.
    [Test]
    public void A_hold_keyframe_is_rendered_on_the_frame_that_first_shows_its_jump()
    {
        Scene scene = CreateScene(3);
        RectShape shape = CreateRect(Colors.White);
        shape.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (0, 100, new HoldEasing()), (1.0042, 0, new HoldEasing()))
        );
        CheckSceneTestHelpers.AddElement(scene, 0, 3).AddObject(shape);

        bool[] plan = Plan(scene, 3);

        Assert.Multiple(() =>
        {
            AssertSkipped(plan, 0.1, 0.9);
            Assert.That(plan[60], Is.True, "the last frame before the jump");
            Assert.That(plan[61], Is.True, "the frame at 1.0167 s shows the jump");
            AssertSkipped(plan, 1.2, 2.9);
        });
    }

    [Test]
    public void Keyframes_on_the_brush_and_the_effect_an_object_holds_are_found()
    {
        Scene scene = CreateScene(8);
        var fillBrush = new SolidColorBrush(Colors.White);
        fillBrush.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (0, 100, new LinearEasing()), (1, 0, new LinearEasing()))
        );
        var brushed = new RectShape
        {
            Width = { Value = Width },
            Height = { Value = Height },
            Fill = { Value = fillBrush },
        };
        CheckSceneTestHelpers.AddElement(scene, 1, 2).AddObject(brushed);

        var opacity = new OpacityEffect();
        opacity.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (0, 100, new LinearEasing()), (1, 0, new LinearEasing()))
        );
        RectShape faded = CreateRect(Colors.White);
        faded.FilterEffect.Value = opacity;
        CheckSceneTestHelpers.AddElement(scene, 5, 3).AddObject(faded);

        bool[] plan = Plan(scene, 8);

        Assert.Multiple(() =>
        {
            AssertRendered(plan, 1, 2, "the brush's opacity moves for a second");
            AssertSkipped(plan, 2.2, 2.9);
            AssertRendered(plan, 5, 6, "the effect's opacity moves for a second");
            AssertSkipped(plan, 6.2, 7.9);
        });
    }

    [Test]
    public void An_expression_makes_the_Element_rendered_on_every_frame()
    {
        Scene scene = CreateScene(6);
        AddStill(scene, 0, 1);
        RectShape shape = CreateRect(Colors.White);
        shape.Opacity.Expression = new StringExpression<float>("50");
        CheckSceneTestHelpers.AddElement(scene, 2, 3).AddObject(shape);

        bool[] plan = Plan(scene, 6);

        Assert.Multiple(() =>
        {
            AssertSkipped(plan, 0.1, 0.9);
            AssertRendered(plan, 2, 5, "its value is computed from the time");
        });
    }

    [TestCaseSource(nameof(ContentThatCanChangeWithoutKeyframes))]
    public void Content_that_can_change_without_keyframes_is_rendered_on_every_frame(string name, Action<Element> add)
    {
        Scene scene = CreateScene(6);
        Element element = CheckSceneTestHelpers.AddElement(scene, 1, 4);
        add(element);

        bool[] plan = Plan(scene, 6);

        Assert.Multiple(() =>
        {
            AssertSkipped(plan, 0.1, 0.9);
            AssertRendered(plan, 1, 5, name);
            AssertSkipped(plan, 5.2, 5.9);
        });
    }

    [Test]
    public void A_track_matte_makes_the_Element_rendered_on_every_frame()
    {
        Scene scene = CreateScene(6);
        Element source = CheckSceneTestHelpers.AddElement(scene, 1, 4);
        source.ZIndex.Value = 0;
        source.AddObject(CreateRect(Colors.White));
        Element matted = CheckSceneTestHelpers.AddElement(scene, 1, 4);
        matted.ZIndex.Value = 1;
        matted.MatteMode.Value = MatteMode.Alpha;
        matted.MatteSourceKind.Value = MatteSourceKind.Above;
        matted.AddObject(CreateRect(Colors.Red));

        AssertRendered(Plan(scene, 6), 1, 5, "the matte follows the layer above it");
    }

    // A child that keeps a time range of its own is drawn for as long as its group is, and its keyframes run past that
    // range, so its Element is rendered on every frame, in the default run as well.
    [TestCase(false)]
    [TestCase(true)]
    public void An_object_with_a_time_range_of_its_own_makes_the_Element_rendered_on_every_frame(bool fastChangesOnly)
    {
        Scene scene = CreateScene(6);
        var group = new DrawableGroup();
        RectShape child = CreateRect(Colors.White);
        child.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (2, 100, new LinearEasing()), (2.2, 0, new LinearEasing()))
        );
        group.Children.Add(child);
        // Objects.Add and not AddObject, which pairs the group with a portal that is rendered on every frame anyway.
        CheckSceneTestHelpers.AddElement(scene, 0, 6).Objects.Add(group);
        child.IsTimeAnchor.Value = true;
        child.TimeRange.Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));

        AssertRendered(
            Plan(scene, 6, fastChangesOnly: fastChangesOnly),
            0.1,
            5.9,
            "the child is drawn past its own range"
        );
    }

    [Test]
    public void The_frames_of_a_transition_are_rendered_over_its_whole_span()
    {
        Scene scene = CreateScene(8);
        Element outgoing = CheckSceneTestHelpers.AddElement(scene, 0, 4);
        outgoing.AddObject(CreateRect(Colors.White));
        outgoing.ExitTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(1) } };
        Element incoming = CheckSceneTestHelpers.AddElement(scene, 4, 4);
        incoming.AddObject(CreateRect(Colors.Black));

        bool[] plan = Plan(scene, 8);

        Assert.Multiple(() =>
        {
            AssertSkipped(plan, 0.2, 2.5);
            AssertRendered(plan, 3.05, 3.95, "the Elements blend");
            AssertSkipped(plan, 4.6, 7.5);
        });
    }

    [Test]
    public void A_disabled_Element_adds_no_frames()
    {
        Scene scene = CreateScene(6);
        AddStill(scene, 0, 6);
        Element disabled = CheckSceneTestHelpers.AddElement(scene, 2, 2);
        disabled.AddObject(CreateRect(Colors.Black));
        disabled.IsEnabled.Value = false;

        AssertSkipped(Plan(scene, 6), 0.2, 5.8);
    }

    [Test]
    public void Element_times_are_read_from_the_scene_start()
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(
            _directory,
            Width,
            Height,
            6,
            startSeconds: 2,
            frameRate: FrameRate
        );
        // The visible window is 2 to 8 s of the scene; the Element lies on 4 to 6 s, so on 2 to 4 s of the window.
        CheckSceneTestHelpers.AddElement(scene, 4, 2).AddObject(CreateRect(Colors.White));

        bool[] plan = Plan(scene, 6);

        Assert.Multiple(() =>
        {
            AssertSkipped(plan, 0.2, 1.9);
            AssertRendered(plan, 1.97, 2.03, "the Element starts");
            AssertSkipped(plan, 2.2, 3.8);
            AssertRendered(plan, 3.97, 4.03, "the Element ends");
        });
    }

    [Test]
    public void Only_the_first_frame_is_rendered_in_a_window_that_lies_inside_a_still_stretch()
    {
        Scene scene = CreateScene(8);
        AddStill(scene, 0, 8);

        bool[] plan = Plan(scene, 6, windowStart: 2);

        Assert.That(plan.Count(frame => frame), Is.EqualTo(1));
        Assert.That(plan[0], Is.True);
    }

    [Test]
    public async Task Cuts_inside_a_still_stretch_are_found_as_without_the_shortcut()
    {
        Scene scene = CreateScene(4);
        AddStill(scene, 0, 4, Colors.White);
        // Ten black frames-long blips, each a flash, between two stretches that never change.
        for (int index = 0; index < 10; index++)
        {
            Element blip = CheckSceneTestHelpers.AddElement(scene, 1 + (index * 0.1), 0.05);
            blip.ZIndex.Value = 1;
            blip.AddObject(CreateRect(Colors.Black));
        }

        (CheckSceneResponse skipped, CheckSceneResponse full) = await AnalyzeBothWaysAsync(scene);

        AssertFound(skipped, full, "10 general flashes per second");
        Assert.That(Plan(scene, 4).Count(frame => frame), Is.LessThan(Plan(scene, 4).Length / 2));
    }

    [Test]
    public async Task Keyframed_flicker_between_still_stretches_is_found_as_without_the_shortcut()
    {
        Scene scene = CreateScene(4);
        AddStill(scene, 0, 4, Colors.Black);
        RectShape shape = CreateRect(Colors.White);
        // The value alternates every 0.1 s, at times between frames, from 1 s on.
        shape.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(
                false,
                [
                    (0, 0, new HoldEasing()),
                    .. Enumerable
                        .Range(0, 12)
                        .Select(index =>
                            (1.0042 + (index * 0.1), index % 2 == 0 ? 100f : 0f, (Easing)new HoldEasing())
                        ),
                ]
            )
        );
        Element flicker = CheckSceneTestHelpers.AddElement(scene, 0, 4);
        flicker.ZIndex.Value = 1;
        flicker.AddObject(shape);

        (CheckSceneResponse skipped, CheckSceneResponse full) = await AnalyzeBothWaysAsync(scene);

        AssertFound(skipped, full, null);
        Assert.That(Plan(scene, 4).Count(frame => frame), Is.LessThan(Plan(scene, 4).Length / 2));
    }

    // Seven transitions are just over the limit, and the last of them is on a jump between two frames.
    [Test]
    public async Task The_last_jump_of_a_flicker_is_rendered_even_between_frames()
    {
        Scene scene = CreateScene(3);
        AddStill(scene, 0, 3, Colors.Black);
        RectShape shape = CreateRect(Colors.White);
        shape.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(
                false,
                [
                    (0, 0, new HoldEasing()),
                    .. Enumerable
                        .Range(0, 7)
                        .Select(index =>
                            (1.0042 + (index * 0.1), index % 2 == 0 ? 100f : 0f, (Easing)new HoldEasing())
                        ),
                ]
            )
        );
        Element flicker = CheckSceneTestHelpers.AddElement(scene, 0, 3);
        flicker.ZIndex.Value = 1;
        flicker.AddObject(shape);

        (CheckSceneResponse skipped, CheckSceneResponse full) = await AnalyzeBothWaysAsync(scene);

        AssertFound(skipped, full, "3.5 general flashes per second");
    }

    [Test]
    public async Task Keyframes_on_a_brush_that_flash_are_found_as_without_the_shortcut()
    {
        Scene scene = CreateScene(4);
        AddStill(scene, 0, 4, Colors.Black);
        var brush = new SolidColorBrush(Colors.White);
        brush.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(
                false,
                [
                    (0, 0, new HoldEasing()),
                    .. Enumerable
                        .Range(0, 12)
                        .Select(index =>
                            (1.0042 + (index * 0.1), index % 2 == 0 ? 100f : 0f, (Easing)new HoldEasing())
                        ),
                ]
            )
        );
        var shape = new RectShape
        {
            Width = { Value = Width },
            Height = { Value = Height },
            Fill = { Value = brush },
        };
        shape.AlignmentX.Value = AlignmentX.Left;
        shape.AlignmentY.Value = AlignmentY.Top;
        Element flicker = CheckSceneTestHelpers.AddElement(scene, 0, 4);
        flicker.ZIndex.Value = 1;
        flicker.AddObject(shape);

        (CheckSceneResponse skipped, CheckSceneResponse full) = await AnalyzeBothWaysAsync(scene);

        AssertFound(skipped, full, null);
    }

    [Test]
    public async Task Keyframes_on_an_effect_that_flash_are_found_as_without_the_shortcut()
    {
        Scene scene = CreateScene(4);
        AddStill(scene, 0, 4, Colors.Black);
        var effect = new OpacityEffect();
        effect.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(
                false,
                [
                    (0, 0, new HoldEasing()),
                    .. Enumerable
                        .Range(0, 12)
                        .Select(index =>
                            (1.0042 + (index * 0.1), index % 2 == 0 ? 100f : 0f, (Easing)new HoldEasing())
                        ),
                ]
            )
        );
        RectShape shape = CreateRect(Colors.White);
        shape.FilterEffect.Value = effect;
        Element flicker = CheckSceneTestHelpers.AddElement(scene, 0, 4);
        flicker.ZIndex.Value = 1;
        flicker.AddObject(shape);

        (CheckSceneResponse skipped, CheckSceneResponse full) = await AnalyzeBothWaysAsync(scene);

        AssertFound(skipped, full, null);
    }

    [Test]
    public async Task Flicker_computed_by_an_expression_is_found_as_without_the_shortcut()
    {
        Scene scene = CreateScene(4);
        AddStill(scene, 0, 4, Colors.Black);
        RectShape shape = CreateRect(Colors.White);
        shape.Opacity.Expression = new StringExpression<float>("((int)(Time * 20)) % 2 == 0 ? 100f : 0f");
        Element flicker = CheckSceneTestHelpers.AddElement(scene, 1, 2);
        flicker.ZIndex.Value = 1;
        flicker.AddObject(shape);

        (CheckSceneResponse skipped, CheckSceneResponse full) = await AnalyzeBothWaysAsync(scene);

        AssertFound(skipped, full, null);
    }

    [Test]
    public async Task A_window_that_starts_inside_a_still_stretch_is_measured_as_without_the_shortcut()
    {
        Scene scene = CreateScene(4);
        AddStill(scene, 0, 4, Colors.Black);
        for (int index = 0; index < 10; index++)
        {
            Element blip = CheckSceneTestHelpers.AddElement(scene, 2 + (index * 0.1), 0.05);
            blip.ZIndex.Value = 1;
            blip.AddObject(CreateRect(Colors.White));
        }

        SceneCheckOptions window = s_flashOnly with { StartSeconds = 0.5 };
        CheckSceneResponse skipped = await AnalyzeAsync(scene, window);
        CheckSceneResponse full = await AnalyzeAsync(scene, window with { SkipStaticFlashFrames = false });

        AssertFound(skipped, full, "10 general flashes per second");
    }

    [Test]
    public void The_default_plan_leaves_out_smooth_motion_that_naming_flashes_renders()
    {
        Scene scene = CreateScene(8);
        RectShape shape = CreateRect(Colors.White);
        shape.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (1, 100, new LinearEasing()), (5, 0, new LinearEasing()))
        );
        CheckSceneTestHelpers.AddElement(scene, 0, 8).AddObject(shape);

        bool[] named = Plan(scene, 8);
        bool[] byDefault = Plan(scene, 8, fastChangesOnly: true);

        Assert.Multiple(() =>
        {
            AssertRendered(named, 1, 5, "the value moves for four seconds");
            AssertSkipped(byDefault, 0.2, 7.8);
        });
    }

    [Test]
    public void The_default_plan_keeps_cuts_holds_transitions_and_fast_keyframe_changes()
    {
        Scene scene = CreateScene(12);
        RectShape fast = CreateRect(Colors.White);
        fast.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (1, 100, new LinearEasing()), (1.3, 0, new LinearEasing()))
        );
        CheckSceneTestHelpers.AddElement(scene, 0, 12).AddObject(fast);
        RectShape hold = CreateRect(Colors.White);
        hold.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (0, 100, new HoldEasing()), (4.0042, 0, new HoldEasing()))
        );
        Element held = CheckSceneTestHelpers.AddElement(scene, 0, 12);
        held.ZIndex.Value = 1;
        held.AddObject(hold);
        Element outgoing = CheckSceneTestHelpers.AddElement(scene, 6, 2);
        outgoing.ZIndex.Value = 2;
        outgoing.AddObject(CreateRect(Colors.White));
        outgoing.ExitTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(1) } };
        Element incoming = CheckSceneTestHelpers.AddElement(scene, 8, 2);
        incoming.ZIndex.Value = 2;
        incoming.AddObject(CreateRect(Colors.Black));

        bool[] plan = Plan(scene, 12, fastChangesOnly: true);

        Assert.Multiple(() =>
        {
            AssertRendered(plan, 1, 1.3, "a keyframe segment of 0.3 s is a fast change");
            AssertRendered(plan, 3.98, 4.03, "a hold jumps");
            AssertRendered(plan, 7.05, 7.95, "the Elements blend");
            AssertRendered(plan, 7.97, 8.03, "a cut");
            AssertSkipped(plan, 1.5, 3.9);
            AssertSkipped(plan, 4.2, 5.9);
            AssertSkipped(plan, 6.1, 6.9);
        });
    }

    [TestCaseSource(nameof(ContentThatCanChangeWithoutKeyframes))]
    public void The_default_plan_leaves_out_content_that_changes_continuously_as_naming_flashes_renders_it(
        string name,
        Action<Element> add
    )
    {
        Scene scene = CreateScene(6);
        Element element = CheckSceneTestHelpers.AddElement(scene, 1, 4);
        add(element);

        bool[] named = Plan(scene, 6);
        bool[] byDefault = Plan(scene, 6, fastChangesOnly: true);

        Assert.Multiple(() =>
        {
            AssertRendered(named, 1, 5, name);
            AssertRendered(byDefault, 0.97, 1.03, "the Element starts");
            AssertSkipped(byDefault, 1.2, 4.8);
            AssertRendered(byDefault, 4.97, 5.03, "the Element ends");
        });
    }

    [Test]
    public async Task The_default_run_says_what_it_leaves_out_and_naming_flashes_finds_it()
    {
        Scene scene = CreateScene(4);
        AddStill(scene, 0, 4, Colors.Black);
        RectShape shape = CreateRect(Colors.White);
        shape.Opacity.Expression = new StringExpression<float>("((int)(Time * 20)) % 2 == 0 ? 100f : 0f");
        Element flicker = CheckSceneTestHelpers.AddElement(scene, 1, 2);
        flicker.ZIndex.Value = 1;
        flicker.AddObject(shape);

        CheckSceneResponse byDefault = await AnalyzeAsync(scene, s_flashOnly with { Checks = null });
        CheckSceneResponse named = await AnalyzeAsync(scene, s_flashOnly);

        Assert.Multiple(() =>
        {
            Assert.That(
                byDefault.Findings.Select(finding => finding.Code),
                Does.Not.Contain(SceneCheckCodes.FlashRate)
            );
            Assert.That(byDefault.Warnings, Has.Some.StartsWith("flashes measured only the frames around cuts"));
            Assert.That(named.Findings.Select(finding => finding.Code), Does.Contain(SceneCheckCodes.FlashRate));
            Assert.That(named.Warnings, Has.None.StartsWith("flashes measured only"));
        });
    }

    [Test]
    public async Task The_default_run_finds_flicker_made_of_cuts_and_fast_keyframe_changes()
    {
        Scene scene = CreateScene(4);
        AddStill(scene, 0, 4, Colors.Black);
        RectShape shape = CreateRect(Colors.White);
        shape.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(
                false,
                [
                    (0, 0, new HoldEasing()),
                    .. Enumerable
                        .Range(0, 12)
                        .Select(index =>
                            (1.0042 + (index * 0.1), index % 2 == 0 ? 100f : 0f, (Easing)new HoldEasing())
                        ),
                ]
            )
        );
        Element flicker = CheckSceneTestHelpers.AddElement(scene, 0, 4);
        flicker.ZIndex.Value = 1;
        flicker.AddObject(shape);
        for (int index = 0; index < 10; index++)
        {
            Element blip = CheckSceneTestHelpers.AddElement(scene, 3 + (index * 0.05), 0.025);
            blip.ZIndex.Value = 2;
            blip.AddObject(CreateRect(Colors.White));
        }

        CheckSceneResponse byDefault = await AnalyzeAsync(scene, s_flashOnly with { Checks = null });
        CheckSceneResponse named = await AnalyzeAsync(scene, s_flashOnly);

        Assert.That(named.Findings, Is.Not.Empty);
        Assert.That(
            byDefault.Findings.Where(finding => finding.Code == SceneCheckCodes.FlashRate),
            Is.EqualTo(named.Findings)
        );
    }

    [Test]
    public async Task Cancelling_a_sweep_stops_it_and_leaves_the_next_one_unharmed()
    {
        Scene scene = CreateScene(20);
        for (int index = 0; index < 200; index++)
        {
            Element blip = CheckSceneTestHelpers.AddElement(scene, index * 0.1, 0.05);
            blip.AddObject(CreateRect(Colors.White));
        }

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        await Assert.CatchAsync<OperationCanceledException>(async () =>
            await new SceneCheckAnalyzer(_decoders).AnalyzeAsync(
                scene,
                s_flashOnly,
                TestFonts.Manager,
                cancellation.Token
            )
        );

        Scene next = CreateScene(2);
        for (int index = 0; index < 20; index++)
        {
            CheckSceneTestHelpers.AddElement(next, index * 0.1, 0.05).AddObject(CreateRect(Colors.White));
        }

        CheckSceneResponse response = await AnalyzeAsync(next, s_flashOnly);
        Assert.That(response.Findings.Select(finding => finding.Code), Does.Contain(SceneCheckCodes.FlashRate));
    }

    private static IEnumerable<TestCaseData> ContentThatCanChangeWithoutKeyframes()
    {
        yield return new TestCaseData(
            "a video follows its own frames",
            new Action<Element>(element => element.AddObject(new SourceVideo()))
        ).SetName("Video");
        yield return new TestCaseData(
            "a portal draws the layers above it",
            new Action<Element>(element => element.AddObject(new PortalObject()))
        ).SetName("Portal");
        yield return new TestCaseData(
            "an effect that reads the time",
            new Action<Element>(element =>
            {
                RectShape shape = CreateRect(Colors.White);
                shape.FilterEffect.Value = new ShakeEffect();
                element.AddObject(shape);
            })
        ).SetName("ShakeEffect");
        yield return new TestCaseData(
            "an effect that renders earlier frames",
            new Action<Element>(element =>
            {
                RectShape shape = CreateRect(Colors.White);
                shape.FilterEffect.Value = new Echo();
                element.AddObject(shape);
            })
        ).SetName("Echo");
        yield return new TestCaseData(
            "a brush that draws a drawable",
            new Action<Element>(element =>
            {
                var shape = new RectShape { Width = { Value = Width }, Height = { Value = Height } };
                shape.Fill.Value = new DrawableBrush();
                element.AddObject(shape);
            })
        ).SetName("DrawableBrush");
        yield return new TestCaseData(
            "a transform that presents another object's",
            new Action<Element>(element =>
            {
                RectShape shape = CreateRect(Colors.White);
                shape.Transform.Value = new TransformPresenter();
                element.AddObject(shape);
            })
        ).SetName("TransformPresenter");
        yield return new TestCaseData(
            "an effect that presents another object's",
            new Action<Element>(element =>
            {
                RectShape shape = CreateRect(Colors.White);
                shape.FilterEffect.Value = new FilterEffectPresenter();
                element.AddObject(shape);
            })
        ).SetName("FilterEffectPresenter");
        yield return new TestCaseData(
            "a brush that presents another object's",
            new Action<Element>(element =>
            {
                var shape = new RectShape { Width = { Value = Width }, Height = { Value = Height } };
                shape.Fill.Value = new BrushPresenter();
                element.AddObject(shape);
            })
        ).SetName("BrushPresenter");
        yield return new TestCaseData(
            "a group holding such an effect",
            new Action<Element>(element =>
            {
                var group = new DrawableGroup();
                RectShape shape = CreateRect(Colors.White);
                shape.FilterEffect.Value = new FilmGrain();
                group.Children.Add(shape);
                element.AddObject(group);
            })
        ).SetName("EffectInGroup");
    }

    private Scene CreateScene(double duration) =>
        CheckSceneTestHelpers.CreateScene(_directory, Width, Height, duration, frameRate: FrameRate);

    private static RectShape CreateRect(Color color) => CheckSceneTestHelpers.CreateFullFrameRect(Width, Height, color);

    private static void AddStill(Scene scene, double start, double length, Color? color = null)
    {
        Element element = CheckSceneTestHelpers.AddElement(scene, start, length);
        element.AddObject(CreateRect(color ?? Colors.White));
    }

    private ValueTask<CheckSceneResponse> AnalyzeAsync(Scene scene, SceneCheckOptions options) =>
        CheckSceneTestHelpers.AnalyzeAsync(_decoders, scene, options);

    private async Task<(CheckSceneResponse Skipped, CheckSceneResponse Full)> AnalyzeBothWaysAsync(Scene scene)
    {
        CheckSceneResponse skipped = await AnalyzeAsync(scene, s_flashOnly);
        CheckSceneResponse full = await AnalyzeAsync(scene, s_flashOnly with { SkipStaticFlashFrames = false });
        return (skipped, full);
    }

    private static void AssertFound(CheckSceneResponse skipped, CheckSceneResponse full, string? measured)
    {
        Assert.Multiple(() =>
        {
            Assert.That(full.Findings, Is.Not.Empty, "the scene flashes, or the comparison proves nothing");
            Assert.That(skipped.Findings, Is.EqualTo(full.Findings));
            if (measured is not null)
            {
                Assert.That(full.Findings.Select(finding => finding.Measured), Does.Contain(measured));
            }
        });
    }

    // The plan for the frames of a window that starts at windowStart and ends at seconds.
    private static bool[] Plan(Scene scene, double seconds, double windowStart = 0, bool fastChangesOnly = false)
    {
        var rate = new Rational(FrameRate);
        long first = (long)Math.Round(windowStart * FrameRate);
        int count = (int)Math.Round(seconds * FrameRate) - (int)first;
        MediaTime[] times = [.. Enumerable.Range(0, count).Select(index => MediaTime.FromFrames(first + index, rate))];
        return SceneCheckAnalyzer.PlanFlashRenders(scene, times, rate, fastChangesOnly);
    }

    private static void AssertRendered(bool[] plan, double from, double to, string reason)
    {
        for (int frame = (int)Math.Ceiling(from * FrameRate); frame <= (int)Math.Floor(to * FrameRate); frame++)
        {
            Assert.That(
                plan[frame],
                Is.True,
                $"frame {frame} ({frame / (double)FrameRate:0.####} s) is rendered: {reason}"
            );
        }
    }

    private static void AssertSkipped(bool[] plan, double from, double to)
    {
        for (int frame = (int)Math.Ceiling(from * FrameRate); frame <= (int)Math.Floor(to * FrameRate); frame++)
        {
            Assert.That(plan[frame], Is.False, $"frame {frame} ({frame / (double)FrameRate:0.####} s) is left out");
        }
    }
}
