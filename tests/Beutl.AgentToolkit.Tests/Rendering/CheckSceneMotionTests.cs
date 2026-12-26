using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Particles;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Rendering;

[TestFixture]
public sealed class CheckSceneMotionTests
{
    private string _directory = null!;
    private DecoderRegistry _decoders = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = TestWorkspace.CreateDirectory();
        _decoders = new DecoderRegistry(new());
    }

    [Test]
    public async Task Linear_majority_is_reported_only_above_half_of_eased_segments()
    {
        Scene halfScene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 4);
        Element halfElement = CheckSceneTestHelpers.AddElement(halfScene, 0, 3);
        RectShape halfShape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        halfElement.AddObject(halfShape);
        halfShape.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(
                false,
                (0, 100, new LinearEasing()),
                (1, 80, new LinearEasing()),
                (2, 60, new CubicEaseOut())
            )
        );

        CheckSceneResponse halfResponse = await AnalyzeAsync(halfScene, MotionOptions());

        Scene majorityScene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 4);
        Element majorityElement = CheckSceneTestHelpers.AddElement(majorityScene, 0, 3);
        RectShape majorityShape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        majorityElement.AddObject(majorityShape);
        majorityShape.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(
                false,
                (0, 100, new LinearEasing()),
                (1, 80, new LinearEasing()),
                (2, 60, new CubicEaseOut()),
                (3, 40, new LinearEasing())
            )
        );

        CheckSceneResponse majorityResponse = await AnalyzeAsync(majorityScene, MotionOptions());

        Assert.Multiple(() =>
        {
            Assert.That(halfResponse.Findings.Any(f => f.Code == SceneCheckCodes.LinearEasingMajority), Is.False);
            Assert.That(halfResponse.MotionEasings, Is.Not.Null);
            Assert.That(halfResponse.MotionEasings!.AnimatedPropertyCount, Is.EqualTo(1));
            Assert.That(halfResponse.MotionEasings.SegmentCount, Is.EqualTo(2));
            Assert.That(halfResponse.MotionEasings.LinearSegmentCount, Is.EqualTo(1));
            Assert.That(halfResponse.MotionEasings.CurvedSegmentCount, Is.EqualTo(1));
            Assert.That(halfResponse.MotionEasings.HoldSegmentCount, Is.EqualTo(0));

            SceneCheckFinding finding = majorityResponse.Findings.Single(f =>
                f.Code == SceneCheckCodes.LinearEasingMajority
            );
            Assert.That(majorityResponse.MotionEasings!.SegmentCount, Is.EqualTo(3));
            Assert.That(majorityResponse.MotionEasings.LinearSegmentCount, Is.EqualTo(2));
            Assert.That(majorityResponse.MotionEasings.CurvedSegmentCount, Is.EqualTo(1));
            Assert.That(
                majorityResponse.MotionEasings.Easings.Select(e => (e.Easing, e.SegmentCount)),
                Is.EqualTo(new[] { ("LinearEasing", 2), ("CubicEaseOut", 1) })
            );
            Assert.That(finding.ElementId, Is.EqualTo(majorityElement.Id.Value.ToString()));
            Assert.That(finding.ObjectId, Is.EqualTo(majorityShape.Id.Value.ToString()));
            Assert.That(finding.TimeRange, Is.EqualTo(new SceneCheckTimeRange(0, 3)));
            Assert.That(finding.Measured, Is.EqualTo("2 of 3 eased segments are linear"));
            Assert.That(finding.Reference, Is.EqualTo("more than half of an element's eased segments"));
            Assert.That(finding.Detail, Is.EqualTo("RectShape.Opacity 2."));
        });
    }

    [Test]
    public async Task Hold_segments_are_counted_but_do_not_change_the_share_and_a_straight_spline_is_linear()
    {
        Scene holdScene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 4);
        Element holdElement = CheckSceneTestHelpers.AddElement(holdScene, 0, 3);
        RectShape holdShape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        holdElement.AddObject(holdShape);
        holdShape.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(
                false,
                (0, 100, new LinearEasing()),
                (1, 80, new LinearEasing()),
                (2, 60, new HoldEasing())
            )
        );

        CheckSceneResponse holdResponse = await AnalyzeAsync(holdScene, MotionOptions());

        Scene splineScene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 4);
        Element splineElement = CheckSceneTestHelpers.AddElement(splineScene, 0, 3);
        RectShape splineShape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        splineElement.AddObject(splineShape);
        splineShape.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(
                false,
                (0, 100, new LinearEasing()),
                (1, 60, new SplineEasing(0.25f, 0.25f, 0.75f, 0.75f))
            )
        );

        CheckSceneResponse splineResponse = await AnalyzeAsync(splineScene, MotionOptions());

        Assert.Multiple(() =>
        {
            Assert.That(holdResponse.MotionEasings!.SegmentCount, Is.EqualTo(2));
            Assert.That(holdResponse.MotionEasings.LinearSegmentCount, Is.EqualTo(1));
            Assert.That(holdResponse.MotionEasings.CurvedSegmentCount, Is.EqualTo(0));
            Assert.That(holdResponse.MotionEasings.HoldSegmentCount, Is.EqualTo(1));
            SceneCheckFinding holdFinding = holdResponse.Findings.Single(f =>
                f.Code == SceneCheckCodes.LinearEasingMajority
            );
            Assert.That(holdFinding.Measured, Is.EqualTo("1 of 1 eased segments are linear"));

            Assert.That(splineResponse.MotionEasings!.SegmentCount, Is.EqualTo(1));
            Assert.That(splineResponse.MotionEasings.LinearSegmentCount, Is.EqualTo(1));
            Assert.That(splineResponse.MotionEasings.CurvedSegmentCount, Is.EqualTo(0));
            Assert.That(splineResponse.MotionEasings.Easings.Single().Easing, Is.EqualTo("SplineEasing"));
            Assert.That(splineResponse.Findings.Any(f => f.Code == SceneCheckCodes.LinearEasingMajority), Is.True);
        });
    }

    [Test]
    public async Task Equal_keyframe_values_make_no_segment_and_the_arriving_keyframe_supplies_the_easing()
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 4);
        Element element = CheckSceneTestHelpers.AddElement(scene, 0, 3);
        RectShape shape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        element.AddObject(shape);
        shape.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(
                false,
                (0, 10, new LinearEasing()),
                (1, 20, new CubicEaseOut()),
                (2, 20, new LinearEasing()),
                (3, 30, new LinearEasing())
            )
        );

        CheckSceneResponse response = await AnalyzeAsync(scene, MotionOptions());

        Assert.Multiple(() =>
        {
            Assert.That(response.MotionEasings!.SegmentCount, Is.EqualTo(2));
            Assert.That(response.MotionEasings.CurvedSegmentCount, Is.EqualTo(1));
            Assert.That(response.MotionEasings.LinearSegmentCount, Is.EqualTo(1));
            Assert.That(response.Findings.Any(f => f.Code == SceneCheckCodes.LinearEasingMajority), Is.False);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Nested_transform_animation_uses_the_owner_clock_and_scene_start(bool useGlobalClock)
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 8, startSeconds: 5);
        double elementStart = 5 + 2;
        Element element = CheckSceneTestHelpers.AddElement(scene, elementStart, 1.5);
        var group = new DrawableGroup();
        RectShape shape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        group.Children.Add(shape);
        var translate = new TranslateTransform();
        double firstTime = useGlobalClock ? elementStart : 0;
        double secondTime = useGlobalClock ? elementStart + 1 : 1;
        translate.X.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(
                useGlobalClock,
                (firstTime, 0, new LinearEasing()),
                (secondTime, 10, new LinearEasing())
            )
        );
        group.Transform.Value = translate;
        element.AddObject(group);

        CheckSceneResponse response = await AnalyzeAsync(scene, MotionOptions(duration: 4));
        CheckSceneResponse excluded = await AnalyzeAsync(scene, MotionOptions(start: 3.2, duration: 0.3));

        Assert.Multiple(() =>
        {
            Assert.That(response.MotionEasings!.SegmentCount, Is.EqualTo(1));
            SceneCheckFinding finding = response.Findings.Single(f => f.Code == SceneCheckCodes.LinearEasingMajority);
            Assert.That(finding.TimeRange, Is.EqualTo(new SceneCheckTimeRange(2, 3)));
            Assert.That(finding.Detail, Does.Contain("TranslateTransform.X 1"));
            Assert.That(finding.ElementId, Is.EqualTo(element.Id.Value.ToString()));

            Assert.That(excluded.MotionEasings!.SegmentCount, Is.EqualTo(0));
            Assert.That(excluded.Findings.Any(f => f.Code == SceneCheckCodes.LinearEasingMajority), Is.False);
        });
    }

    [Test]
    public async Task Component_animation_counts_each_component_once_and_skips_unit_source()
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 4);
        Element element = CheckSceneTestHelpers.AddElement(scene, 0, 3);
        RectShape shape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        element.AddObject(shape);
        var components = (ComponentAnimation<RelativePoint, float>)ComponentAnimations.Separate(shape.TransformOrigin);
        foreach (IProperty component in components.Components)
        {
            component.SetKeyFrameAnimation(
                CheckSceneTestHelpers.FloatAnimation(false, (0, 0, new LinearEasing()), (1, 10, new LinearEasing()))
            );
        }

        components.UnitSource.Value = new KeyFrameAnimation<RelativePoint>
        {
            KeyFrames =
            {
                new KeyFrame<RelativePoint>
                {
                    KeyTime = { Value = MediaTime.Zero },
                    Value = { Value = new RelativePoint(0, 0, RelativeUnit.Relative) },
                    Easing = { Value = new LinearEasing() },
                },
                new KeyFrame<RelativePoint>
                {
                    KeyTime = { Value = MediaTime.FromSeconds(1) },
                    Value = { Value = new RelativePoint(1, 1, RelativeUnit.Relative) },
                    Easing = { Value = new LinearEasing() },
                },
            },
        };

        CheckSceneResponse response = await AnalyzeAsync(scene, MotionOptions());

        Assert.Multiple(() =>
        {
            Assert.That(response.MotionEasings!.AnimatedPropertyCount, Is.EqualTo(2));
            Assert.That(response.MotionEasings.SegmentCount, Is.EqualTo(2));
            SceneCheckFinding finding = response.Findings.Single(f => f.Code == SceneCheckCodes.LinearEasingMajority);
            Assert.That(finding.Detail, Does.Contain("TransformOrigin.X 1"));
            Assert.That(finding.Detail, Does.Contain("TransformOrigin.Y 1"));
        });
    }

    [Test]
    public async Task Expression_override_disabled_and_ignored_objects_are_not_counted()
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 4);
        Element activeElement = CheckSceneTestHelpers.AddElement(scene, 0, 2);
        RectShape activeShape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        activeShape.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (0, 100, new LinearEasing()), (1, 50, new LinearEasing()))
        );
        activeElement.AddObject(activeShape);

        Element expressionElement = CheckSceneTestHelpers.AddElement(scene, 2, 2);
        RectShape expressionShape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        expressionShape.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (0, 100, new LinearEasing()), (1, 50, new LinearEasing()))
        );
        expressionShape.Opacity.Expression = new StringExpression<float>("50");
        expressionElement.AddObject(expressionShape);

        Element disabledElement = CheckSceneTestHelpers.AddElement(scene, 0, 2);
        RectShape disabledShape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        disabledShape.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (0, 100, new LinearEasing()), (1, 50, new LinearEasing()))
        );
        disabledElement.AddObject(disabledShape);
        disabledElement.IsEnabled.Value = false;

        Element ignoredElement = CheckSceneTestHelpers.AddElement(scene, 0, 2);
        RectShape ignoredShape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        ignoredShape.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (0, 100, new LinearEasing()), (1, 50, new LinearEasing()))
        );
        ignoredElement.AddObject(ignoredShape);

        Element nestedElement = CheckSceneTestHelpers.AddElement(scene, 2, 2);
        var group = new DrawableGroup();
        RectShape visibleChild = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        visibleChild.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (0, 100, new LinearEasing()), (1, 50, new LinearEasing()))
        );
        RectShape disabledChild = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.Black);
        disabledChild.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (0, 100, new LinearEasing()), (1, 50, new LinearEasing()))
        );
        disabledChild.IsEnabled.Value = false;
        group.Children.Add(visibleChild);
        group.Children.Add(disabledChild);
        nestedElement.AddObject(group);

        CheckSceneResponse response = await AnalyzeAsync(
            scene,
            MotionOptions(new HashSet<Guid> { ignoredElement.Id.Value })
        );

        Assert.Multiple(() =>
        {
            Assert.That(response.MotionEasings!.AnimatedPropertyCount, Is.EqualTo(2));
            Assert.That(response.MotionEasings.SegmentCount, Is.EqualTo(2));
            Assert.That(
                response.Findings.Where(f => f.Code == SceneCheckCodes.LinearEasingMajority).Select(f => f.ElementId),
                Is.EquivalentTo(new[] { activeElement.Id.Value.ToString(), nestedElement.Id.Value.ToString() })
            );
        });
    }

    [Test]
    public async Task Unanimated_clip_requires_the_minimum_on_screen_time()
    {
        Scene reportedScene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 5);
        Element reportedElement = CheckSceneTestHelpers.AddElement(reportedScene, 0, 3);
        reportedElement.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White));

        Scene shortScene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 5);
        Element shortElement = CheckSceneTestHelpers.AddElement(shortScene, 0, 2.9);
        shortElement.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White));

        CheckSceneResponse reported = await AnalyzeAsync(reportedScene, MotionOptions());
        CheckSceneResponse notReported = await AnalyzeAsync(shortScene, MotionOptions());

        Assert.Multiple(() =>
        {
            SceneCheckFinding finding = reported.Findings.Single(f => f.Code == SceneCheckCodes.UnanimatedClip);
            Assert.That(finding.ElementId, Is.EqualTo(reportedElement.Id.Value.ToString()));
            Assert.That(finding.TimeRange, Is.EqualTo(new SceneCheckTimeRange(0, 3)));
            Assert.That(finding.Measured, Is.EqualTo("no moving keyframe, expression or transition for 3 s on screen"));
            Assert.That(finding.Reference, Is.EqualTo("still clips shown for at least 3 s"));
            Assert.That(notReported.Findings.Any(f => f.Code == SceneCheckCodes.UnanimatedClip), Is.False);
        });
    }

    [TestCase(StillBlocker.MovingKeyframe)]
    [TestCase(StillBlocker.Expression)]
    [TestCase(StillBlocker.Transition)]
    [TestCase(StillBlocker.Video)]
    [TestCase(StillBlocker.UnknownDrawable)]
    [TestCase(StillBlocker.ShakeEffect)]
    [TestCase(StillBlocker.EffectOutsideSet)]
    [TestCase(StillBlocker.DrawableBrush)]
    [TestCase(StillBlocker.Portal)]
    public async Task Unanimated_clip_is_not_reported_when_the_document_cannot_prove_stillness(StillBlocker blocker)
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 4);
        Element element = CheckSceneTestHelpers.AddElement(scene, 0, 3);
        element.ZIndex.Value = blocker == StillBlocker.Portal ? 1 : 0;
        RectShape shape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        element.AddObject(shape);

        switch (blocker)
        {
            case StillBlocker.MovingKeyframe:
                shape.Opacity.SetKeyFrameAnimation(
                    CheckSceneTestHelpers.FloatAnimation(
                        false,
                        (0, 100, new LinearEasing()),
                        (1, 50, new LinearEasing())
                    )
                );
                break;
            case StillBlocker.Expression:
                shape.Opacity.Expression = new StringExpression<float>("50");
                break;
            case StillBlocker.Transition:
                element.ExitTransition.Value = new CrossDissolveTransition
                {
                    Duration = { Value = MediaTime.FromSeconds(0.5) },
                };
                break;
            case StillBlocker.Video:
                element.AddObject(new SourceVideo());
                break;
            case StillBlocker.UnknownDrawable:
                element.AddObject(new ParticleEmitter());
                break;
            case StillBlocker.ShakeEffect:
                shape.FilterEffect.Value = new ShakeEffect();
                break;
            case StillBlocker.EffectOutsideSet:
                shape.FilterEffect.Value = new FilmGrain();
                break;
            case StillBlocker.DrawableBrush:
                shape.Fill.Value = new DrawableBrush();
                break;
            case StillBlocker.Portal:
                Element holder = CheckSceneTestHelpers.AddElement(scene, 0, 3);
                holder.ZIndex.Value = 0;
                holder.AddObject(new PortalObject { Count = { Value = 1 } });
                break;
        }

        CheckSceneResponse response = await AnalyzeAsync(scene, MotionOptions());

        Assert.That(
            response.Findings.Any(f =>
                f.Code == SceneCheckCodes.UnanimatedClip && f.ElementId == element.Id.Value.ToString()
            ),
            Is.False
        );
    }

    [TestCase(0, 8, false, false)]
    [TestCase(0, 8, true, true)]
    [TestCase(0, 2, true, false)]
    [TestCase(0, 2, true, true)]
    public async Task A_portal_blocks_a_still_clip_only_when_it_draws_in_the_checked_window(
        double portalStart,
        double portalLength,
        bool visible,
        bool checkAfterPortal
    )
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 8);
        Element element = CheckSceneTestHelpers.AddElement(scene, 0, 8);
        element.ZIndex.Value = 1;
        element.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White));
        Element holder = CheckSceneTestHelpers.AddElement(scene, portalStart, portalLength);
        holder.ZIndex.Value = 0;
        holder.IsVisibleInOutput.Value = visible;
        holder.AddObject(new PortalObject { Count = { Value = 1 } });
        double windowStart = checkAfterPortal ? 4 : 0;

        CheckSceneResponse response = await AnalyzeAsync(
            scene,
            MotionOptions() with
            {
                StartSeconds = windowStart,
                DurationSeconds = 4,
            }
        );

        bool draws = visible && portalStart + portalLength > windowStart;
        Assert.That(
            response.Findings.Any(f =>
                f.Code == SceneCheckCodes.UnanimatedClip && f.ElementId == element.Id.Value.ToString()
            ),
            Is.EqualTo(!draws)
        );
    }

    [Test]
    public async Task A_portal_drawn_past_its_range_by_a_transition_blocks_a_still_clip()
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 8);
        Element element = CheckSceneTestHelpers.AddElement(scene, 0, 8);
        element.ZIndex.Value = 1;
        element.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White));
        Element holder = CheckSceneTestHelpers.AddElement(scene, 0, 3);
        holder.ZIndex.Value = 0;
        holder.AddObject(new PortalObject { Count = { Value = 1 } });
        Element next = CheckSceneTestHelpers.AddElement(scene, 3, 5);
        next.ZIndex.Value = 0;
        next.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.Red));
        next.EnterTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(2) } };

        CheckSceneResponse response = await AnalyzeAsync(
            scene,
            MotionOptions() with
            {
                StartSeconds = 3.5,
                DurationSeconds = 4,
            }
        );

        Assert.Multiple(() =>
        {
            Assert.That(ElementTransitions.GetBoundaryAtEnd(holder)!.Value.Region.End.ToSeconds(), Is.GreaterThan(3.5));
            Assert.That(
                response.Findings.Any(f =>
                    f.Code == SceneCheckCodes.UnanimatedClip && f.ElementId == element.Id.Value.ToString()
                ),
                Is.False
            );
        });
    }

    [TestCase(5, true)]
    [TestCase(3, false)]
    public async Task A_hold_moves_a_clip_only_when_it_ends_in_the_checked_window(double holdEnd, bool still)
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 8);
        Element element = CheckSceneTestHelpers.AddElement(scene, 0, 8);
        RectShape shape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        shape.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (0, 100, new LinearEasing()), (holdEnd, 50, new HoldEasing()))
        );
        element.AddObject(shape);

        CheckSceneResponse response = await AnalyzeAsync(
            scene,
            MotionOptions() with
            {
                StartSeconds = 1,
                DurationSeconds = 4,
            }
        );

        Assert.Multiple(() =>
        {
            Assert.That(response.MotionEasings!.HoldSegmentCount, Is.EqualTo(1));
            Assert.That(response.Findings.Any(f => f.Code == SceneCheckCodes.UnanimatedClip), Is.EqualTo(still));
        });
    }

    [Test]
    public async Task Unanimated_clip_is_reported_for_a_shape_with_blur_and_gradient()
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 4);
        Element element = CheckSceneTestHelpers.AddElement(scene, 0, 3);
        RectShape shape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        shape.Fill.Value = new LinearGradientBrush
        {
            GradientStops = { new GradientStop(Colors.Red, 0), new GradientStop(Colors.Blue, 1) },
        };
        shape.FilterEffect.Value = new Blur { Sigma = { Value = new Size(2, 2) } };
        element.AddObject(shape);

        CheckSceneResponse response = await AnalyzeAsync(scene, MotionOptions());

        Assert.That(
            response.Findings.Any(f =>
                f.Code == SceneCheckCodes.UnanimatedClip && f.ElementId == element.Id.Value.ToString()
            ),
            Is.True
        );
    }

    [Test]
    public async Task More_than_64_unanimated_clips_report_64_findings_and_a_warning()
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 3);
        for (int index = 0; index < 70; index++)
        {
            Element element = CheckSceneTestHelpers.AddElement(scene, 0, 3);
            element.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White));
        }

        CheckSceneResponse response = await AnalyzeAsync(scene, MotionOptions());

        Assert.Multiple(() =>
        {
            Assert.That(response.Findings.Count(f => f.Code == SceneCheckCodes.UnanimatedClip), Is.EqualTo(64));
            Assert.That(
                response.Warnings.Any(w =>
                    w.Contains("unanimated_clip", StringComparison.Ordinal)
                    && w.Contains("70", StringComparison.Ordinal)
                ),
                Is.True
            );
        });
    }

    [Test]
    public async Task Sound_animations_are_not_motion_and_a_still_picture_with_a_volume_fade_is_unanimated_clip()
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 4);
        Element element = CheckSceneTestHelpers.AddElement(scene, 0, 3);
        RectShape shape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        element.AddObject(shape);
        var sound = new SourceSound();
        sound.Gain.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (0, 100, new LinearEasing()), (1, 50, new LinearEasing()))
        );
        var effect = new TimeStretchEffect();
        effect.Speed.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (0, 100, new LinearEasing()), (1, 200, new LinearEasing()))
        );
        var group = new AudioEffectGroup();
        group.Children.Add(effect);
        sound.Effect.Value = group;
        element.AddObject(sound);

        CheckSceneResponse response = await AnalyzeAsync(scene, MotionOptions());

        Assert.Multiple(() =>
        {
            Assert.That(response.MotionEasings!.AnimatedPropertyCount, Is.Zero);
            Assert.That(response.MotionEasings.SegmentCount, Is.Zero);
            Assert.That(response.MotionEasings.LinearSegmentCount, Is.Zero);
            Assert.That(response.Findings.Any(f => f.Code == SceneCheckCodes.LinearEasingMajority), Is.False);
            SceneCheckFinding finding = response.Findings.Single(f => f.Code == SceneCheckCodes.UnanimatedClip);
            Assert.That(finding.ElementId, Is.EqualTo(element.Id.Value.ToString()));
        });
    }

    [Test]
    public async Task Ignored_moving_transform_effect_and_portal_do_not_make_a_still_clip()
    {
        Scene transformScene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 4);
        Element transformElement = CheckSceneTestHelpers.AddElement(transformScene, 0, 3);
        RectShape transformShape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        var translate = new TranslateTransform();
        translate.X.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (0, 0, new LinearEasing()), (1, 20, new LinearEasing()))
        );
        transformShape.Transform.Value = translate;
        transformElement.AddObject(transformShape);

        CheckSceneResponse transformResponse = await AnalyzeAsync(
            transformScene,
            MotionOptions(new HashSet<Guid> { translate.Id.Value })
        );

        Scene effectScene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 4);
        Element effectElement = CheckSceneTestHelpers.AddElement(effectScene, 0, 3);
        RectShape effectShape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        var shake = new ShakeEffect();
        effectShape.FilterEffect.Value = shake;
        effectElement.AddObject(effectShape);
        CheckSceneResponse effectResponse = await AnalyzeAsync(
            effectScene,
            MotionOptions(new HashSet<Guid> { shake.Id.Value })
        );

        Scene portalScene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 4);
        Element portalTarget = CheckSceneTestHelpers.AddElement(portalScene, 0, 3);
        portalTarget.ZIndex.Value = 1;
        portalTarget.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White));
        Element holder = CheckSceneTestHelpers.AddElement(portalScene, 0, 3);
        var portal = new PortalObject { Count = { Value = 1 } };
        holder.AddObject(portal);

        CheckSceneResponse portalResponse = await AnalyzeAsync(
            portalScene,
            MotionOptions(new HashSet<Guid> { portal.Id.Value })
        );

        Assert.Multiple(() =>
        {
            Assert.That(transformResponse.MotionEasings!.SegmentCount, Is.Zero);
            Assert.That(
                transformResponse.Findings.Any(f =>
                    f.Code == SceneCheckCodes.UnanimatedClip && f.ElementId == transformElement.Id.Value.ToString()
                ),
                Is.False
            );
            Assert.That(
                effectResponse.Findings.Any(f =>
                    f.Code == SceneCheckCodes.UnanimatedClip && f.ElementId == effectElement.Id.Value.ToString()
                ),
                Is.False
            );
            Assert.That(
                portalResponse.Findings.Any(f =>
                    f.Code == SceneCheckCodes.UnanimatedClip && f.ElementId == portalTarget.Id.Value.ToString()
                ),
                Is.False
            );
        });
    }

    [Test]
    public async Task Nested_animation_owners_without_a_range_use_the_element_range_through_the_tool_snapshot()
    {
        var cases = new (string Name, Action<Element> Configure)[] { ("brush", element =>
            {
                RectShape shape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
                var brush = new SolidColorBrush(Colors.White);
                brush.Opacity.SetKeyFrameAnimation(
                    CheckSceneTestHelpers.FloatAnimation(
                        false,
                        (0, 100, new LinearEasing()),
                        (1, 50, new LinearEasing())
                    )
                );
                shape.Fill.Value = brush;
                element.AddObject(shape);
            }), ("pen", element =>
            {
                RectShape shape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
                var pen = new Pen { Brush = { Value = new SolidColorBrush(Colors.White) } };
                pen.Thickness.SetKeyFrameAnimation(
                    CheckSceneTestHelpers.FloatAnimation(false, (0, 1, new LinearEasing()), (1, 5, new LinearEasing()))
                );
                shape.Pen.Value = pen;
                element.AddObject(shape);
            }), ("filter effect in group", element =>
            {
                RectShape shape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
                var effect = new OpacityEffect();
                effect.Opacity.SetKeyFrameAnimation(
                    CheckSceneTestHelpers.FloatAnimation(
                        false,
                        (0, 100, new LinearEasing()),
                        (1, 0, new LinearEasing())
                    )
                );
                var group = new FilterEffectGroup();
                group.Children.Add(effect);
                shape.FilterEffect.Value = group;
                element.AddObject(shape);
            }), ("transform in group", element =>
            {
                RectShape shape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
                var transform = new TranslateTransform();
                transform.X.SetKeyFrameAnimation(
                    CheckSceneTestHelpers.FloatAnimation(false, (0, 0, new LinearEasing()), (1, 10, new LinearEasing()))
                );
                var group = new TransformGroup();
                group.Children.Add(transform);
                shape.Transform.Value = group;
                element.AddObject(shape);
            }), ("nested drawable child", element =>
            {
                RectShape child = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.Red);
                child.Opacity.SetKeyFrameAnimation(
                    CheckSceneTestHelpers.FloatAnimation(
                        false,
                        (0, 100, new LinearEasing()),
                        (1, 50, new LinearEasing())
                    )
                );
                var inner = new DrawableGroup();
                inner.Children.Add(child);
                var outer = new DrawableGroup();
                outer.Children.Add(inner);
                element.AddObject(outer);
            }) };

        foreach ((string name, Action<Element> configure) in cases)
        {
            Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 5);
            Element element = CheckSceneTestHelpers.AddElement(scene, 2, 3);
            configure(element);
            using var session = new AgentToolkitTestSession(scene);
            RenderTools tools = TestRenderTools.Create(session.CreateManager(), decoders: _decoders);
            ToolResult<CheckSceneResponse> result = await tools.CheckScene(
                checks: [SceneCheckCategories.MotionEasings]
            );

            Assert.Multiple(() =>
            {
                Assert.That(result.IsSuccess, Is.True, $"{name}: {result.Error?.Message}");
                Assert.That(result.Value!.MotionEasings!.SegmentCount, Is.EqualTo(1), name);
                Assert.That(result.Value.MotionEasings.AnimatedPropertyCount, Is.EqualTo(1), name);
                Assert.That(
                    result.Value.Findings.Any(f =>
                        f.Code == SceneCheckCodes.UnanimatedClip && f.ElementId == element.Id.Value.ToString()
                    ),
                    Is.False,
                    name
                );
            });
        }
    }

    [Test]
    public async Task An_animation_owner_with_empty_range_uses_the_element_range()
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, 5);
        Element element = CheckSceneTestHelpers.AddElement(scene, 2, 3);
        RectShape shape = CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White);
        var brush = new SolidColorBrush(Colors.White);
        brush.Opacity.SetKeyFrameAnimation(
            CheckSceneTestHelpers.FloatAnimation(false, (0, 100, new LinearEasing()), (1, 50, new LinearEasing()))
        );
        shape.Fill.Value = brush;
        element.AddObject(shape);
        brush.TimeRange.Value = TimeRange.Empty;

        CheckSceneResponse response = await AnalyzeAsync(scene, MotionOptions());

        Assert.Multiple(() =>
        {
            Assert.That(response.MotionEasings!.SegmentCount, Is.EqualTo(1));
            SceneCheckFinding finding = response.Findings.Single(f => f.Code == SceneCheckCodes.LinearEasingMajority);
            Assert.That(finding.TimeRange, Is.EqualTo(new SceneCheckTimeRange(2, 3)));
            Assert.That(
                response.Findings.Any(f =>
                    f.Code == SceneCheckCodes.UnanimatedClip && f.ElementId == element.Id.Value.ToString()
                ),
                Is.False
            );
        });
    }

    private static SceneCheckOptions MotionOptions(
        HashSet<Guid>? ignoreIds = null,
        double start = 0,
        double? duration = null
    )
    {
        return new SceneCheckOptions
        {
            Checks = [SceneCheckCategories.MotionEasings],
            IgnoreIds = ignoreIds,
            StartSeconds = start,
            DurationSeconds = duration,
        };
    }

    private async ValueTask<CheckSceneResponse> AnalyzeAsync(Scene scene, SceneCheckOptions options) =>
        await CheckSceneTestHelpers.AnalyzeAsync(_decoders, scene, options);

    public enum StillBlocker
    {
        MovingKeyframe,
        Expression,
        Transition,
        Video,
        UnknownDrawable,
        ShakeEffect,
        EffectOutsideSet,
        DrawableBrush,
        Portal,
    }
}
