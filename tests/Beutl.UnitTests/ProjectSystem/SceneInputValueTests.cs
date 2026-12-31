using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Composition;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Audio;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;
using SkiaSharp;

namespace Beutl.UnitTests.ProjectSystem;

[TestFixture]
public class SceneInputValueTests
{
    private const string MissingHolderType = "[Missing.Plugin]Missing.Namespace:MissingHolder";
    private static MediaTime Seconds(double value) => MediaTime.FromSeconds(value);

    [Test]
    public void Each_placement_shows_its_own_value_and_the_scene_keeps_its_own()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Width = { Value = 10 } };
        SceneInput input = AddInput(inner, "Width", sceneHolder, nameof(RectShape.Width));
        var widthFollower = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(sceneHolder.Id.Value, nameof(RectShape.Width)) }
        };
        var heightFollower = new RectShape
        {
            Height = { Expression = new ReferenceExpression<float>(sceneHolder.Id.Value, nameof(RectShape.Width)) }
        };
        AddElement(inner, widthFollower, MediaTime.Zero, Seconds(10));
        AddElement(inner, heightFollower, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var firstHolder = new RectShape { Width = { Value = 111 } };
        var secondHolder = new RectShape { Width = { Value = 222 } };
        var (_, firstDrawable) = AddPlacement(outer, inner, MediaTime.Zero, Seconds(10), zIndex: 0, values: [CreateValue(input.Id.Value, firstHolder, nameof(RectShape.Width))]);
        var (_, secondDrawable) = AddPlacement(outer, inner, MediaTime.Zero, Seconds(10), zIndex: 1, values: [CreateValue(input.Id.Value, secondHolder, nameof(RectShape.Width))]);
        var (_, thirdDrawable) = AddPlacement(outer, inner, MediaTime.Zero, Seconds(10), zIndex: 2);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.Zero);

        CompositionFrame firstFrame = DrawableResource(frame, firstDrawable).Frame!.Value;
        CompositionFrame secondFrame = DrawableResource(frame, secondDrawable).Frame!.Value;
        CompositionFrame thirdFrame = DrawableResource(frame, thirdDrawable).Frame!.Value;

        Assert.Multiple(() =>
        {
            Assert.That(ShapeResource(firstFrame, widthFollower).Width, Is.EqualTo(111));
            Assert.That(ShapeResource(firstFrame, heightFollower).Height, Is.EqualTo(111));
            Assert.That(ShapeResource(secondFrame, widthFollower).Width, Is.EqualTo(222));
            Assert.That(ShapeResource(secondFrame, heightFollower).Height, Is.EqualTo(222));
            Assert.That(ShapeResource(thirdFrame, widthFollower).Width, Is.EqualTo(10));
            Assert.That(ShapeResource(thirdFrame, heightFollower).Height, Is.EqualTo(10));
            Assert.That(sceneHolder.Width.Value, Is.EqualTo(10));
            Assert.That(widthFollower.Width.Value, Is.EqualTo(100));
        });
    }

    [Test]
    public void A_value_for_one_of_two_joined_properties_leaves_the_other_to_the_scene()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Width = { Value = 10 }, Height = { Value = 20 } };
        SceneInput input = AddInput(inner, "Size", sceneHolder, nameof(RectShape.Width), nameof(RectShape.Height));
        var follower = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(sceneHolder.Id.Value, nameof(RectShape.Width)) },
            Height = { Expression = new ReferenceExpression<float>(sceneHolder.Id.Value, nameof(RectShape.Height)) },
        };
        AddElement(inner, follower, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);
        var (_, drawable) = AddPlacement(outer, inner, MediaTime.Zero, Seconds(10),
            [CreateValue(input.Id.Value, new RectShape { Width = { Value = 111 }, Height = { Value = 222 } }, nameof(RectShape.Width))]);

        using var compositor = CreateCompositor(outer);
        RectShape.Resource shown = ShapeResource(
            DrawableResource(compositor.EvaluateGraphics(MediaTime.Zero), drawable).Frame!.Value, follower);

        Assert.That((shown.Width, shown.Height), Is.EqualTo((111f, 20f)));
    }

    [Test]
    public void A_brush_from_a_placement_runs_its_keyframes_on_the_placement_clock()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Fill = { Value = new SolidColorBrush() } };
        SceneInput input = AddInput(inner, "Fill", sceneHolder, nameof(RectShape.Fill));
        var follower = new RectShape
        {
            Fill = { Expression = new ReferenceExpression<Brush?>(sceneHolder.Id.Value, nameof(RectShape.Fill)) }
        };
        AddElement(inner, follower, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var brush = new SolidColorBrush();
        brush.Opacity.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        var placementHolder = new RectShape { Fill = { Value = brush } };
        var (_, drawable) = AddPlacement(outer, inner, Seconds(2), Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Fill))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(5));
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;
        Brush.Resource fill = ShapeResource(innerFrame, follower).Fill!;

        Assert.That(fill.Opacity, Is.EqualTo(30).Within(0.01),
            "Placement at 2 s, frame at 5 s, opacity 0 to 100 over 10 s is 30.");
    }

    [Test]
    public void Keyframes_on_an_object_nested_in_a_brush_from_a_placement_run_on_the_placement_clock()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Fill = { Value = new SolidColorBrush() } };
        SceneInput input = AddInput(inner, "Fill", sceneHolder, nameof(RectShape.Fill));
        var follower = new RectShape
        {
            Fill = { Expression = new ReferenceExpression<Brush?>(sceneHolder.Id.Value, nameof(RectShape.Fill)) }
        };
        AddElement(inner, follower, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var brush = new LinearGradientBrush();
        brush.GradientStops.Add(new GradientStop(Colors.Red, 0));
        brush.GradientStops.Add(new GradientStop(Colors.Blue, 1));
        var transform = new TranslateTransform();
        transform.X.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        brush.Transform.Value = transform;
        var placementHolder = new RectShape { Fill = { Value = brush } };
        var (_, drawable) = AddPlacement(outer, inner, Seconds(2), Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Fill))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(5));
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;
        var fill = (LinearGradientBrush.Resource)ShapeResource(innerFrame, follower).Fill!;

        Assert.Multiple(() =>
        {
            Assert.That(fill.Transform!.Matrix.M31, Is.EqualTo(30f).Within(0.01f),
                "The brush transform counts from the placed element's start 2 s.");
        });
    }

    [Test]
    public void Two_placements_with_different_starts_keep_their_own_clocks_when_evaluated_twice()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Fill = { Value = new SolidColorBrush() } };
        SceneInput input = AddInput(inner, "Fill", sceneHolder, nameof(RectShape.Fill));
        var follower = new RectShape
        {
            Fill = { Expression = new ReferenceExpression<Brush?>(sceneHolder.Id.Value, nameof(RectShape.Fill)) }
        };
        AddElement(inner, follower, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        Brush BrushAt(float first)
        {
            var brush = new SolidColorBrush();
            brush.Opacity.SetKeyFrameAnimation(CreateAnimation(first, first + 100, 10));
            return brush;
        }

        var firstHolder = new RectShape { Fill = { Value = BrushAt(0) } };
        var secondHolder = new RectShape { Fill = { Value = BrushAt(0) } };
        var (_, firstDrawable) = AddPlacement(outer, inner, Seconds(2), Seconds(10), zIndex: 0,
            values: [CreateValue(input.Id.Value, firstHolder, nameof(RectShape.Fill))]);
        var (_, secondDrawable) = AddPlacement(outer, inner, Seconds(4), Seconds(10), zIndex: 1,
            values: [CreateValue(input.Id.Value, secondHolder, nameof(RectShape.Fill))]);

        using var compositor = CreateCompositor(outer);
        for (int pass = 0; pass < 2; pass++)
        {
            CompositionFrame frame = compositor.EvaluateGraphics(Seconds(5));
            CompositionFrame firstFrame = DrawableResource(frame, firstDrawable).Frame!.Value;
            CompositionFrame secondFrame = DrawableResource(frame, secondDrawable).Frame!.Value;
            Assert.Multiple(() =>
            {
                Assert.That(ShapeResource(firstFrame, follower).Fill!.Opacity, Is.EqualTo(30).Within(0.01),
                    $"Pass {pass}: the placement at 2 s is 3 s into its brush.");
                Assert.That(ShapeResource(secondFrame, follower).Fill!.Opacity, Is.EqualTo(10).Within(0.01),
                    $"Pass {pass}: the placement at 4 s is 1 s into its brush.");
            });
        }
    }

    [Test]
    public void A_scene_animated_brush_stays_on_the_scene_clock_beside_a_placement_brush()
    {
        Scene inner = NewScene("inner", start: Seconds(5));
        var placedHolder = new RectShape { Fill = { Value = new SolidColorBrush() } };
        SceneInput placedInput = AddInput(inner, "Placed", placedHolder, nameof(RectShape.Fill));
        var sceneHolder = new RectShape { Fill = { Value = new SolidColorBrush() } };
        var sceneBrush = (SolidColorBrush)sceneHolder.Fill.Value!;
        sceneBrush.Opacity.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        AddInput(inner, "Scene", sceneHolder, nameof(RectShape.Fill));
        var placedFollower = new RectShape
        {
            Fill = { Expression = new ReferenceExpression<Brush?>(placedHolder.Id.Value, nameof(RectShape.Fill)) }
        };
        var sceneFollower = new RectShape
        {
            Fill = { Expression = new ReferenceExpression<Brush?>(sceneHolder.Id.Value, nameof(RectShape.Fill)) }
        };
        AddElement(inner, placedFollower, Seconds(5), Seconds(10));
        AddElement(inner, sceneFollower, Seconds(5), Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var placementBrush = new SolidColorBrush();
        placementBrush.Opacity.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        var placementHolder = new RectShape { Fill = { Value = placementBrush } };
        var (_, drawable) = AddPlacement(outer, inner, Seconds(2), Seconds(10), offset: Seconds(1),
            values: [CreateValue(placedInput.Id.Value, placementHolder, nameof(RectShape.Fill))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(5));
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(ShapeResource(innerFrame, placedFollower).Fill!.Opacity, Is.EqualTo(30).Within(0.01),
                "The placement brush counts from the placed element's start 2 s.");
            Assert.That(ShapeResource(innerFrame, sceneFollower).Fill!.Opacity, Is.EqualTo(90).Within(0.01),
                "The scene input's brush counts from the scene start 5 s at inner time 9 s.");
        });
    }

    [Test]
    public void An_inner_object_reached_through_inner_references_keeps_the_inner_clock_beside_a_substitution()
    {
        Scene inner = NewScene("inner", start: Seconds(5));
        var placedHolder = new RectShape { Fill = { Value = new SolidColorBrush() } };
        SceneInput placedInput = AddInput(inner, "Placed", placedHolder, nameof(RectShape.Fill));
        var ownShape = new RectShape();
        var ownBrush = new SolidColorBrush();
        ownBrush.Opacity.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        ownShape.Fill.Value = ownBrush;
        AddElement(inner, ownShape, Seconds(5), Seconds(10));
        var innerLink = new RectShape
        {
            Fill = { Expression = new ReferenceExpression<Brush?>(ownShape.Id.Value, nameof(RectShape.Fill)) }
        };
        var directFollower = new RectShape
        {
            Fill = { Expression = new ReferenceExpression<Brush?>(ownShape.Id.Value, nameof(RectShape.Fill)) }
        };
        var chainedFollower = new RectShape
        {
            Fill = { Expression = new ReferenceExpression<Brush?>(innerLink.Id.Value, nameof(RectShape.Fill)) }
        };
        AddElement(inner, innerLink, Seconds(5), Seconds(10));
        AddElement(inner, directFollower, Seconds(5), Seconds(10));
        AddElement(inner, chainedFollower, Seconds(5), Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var placementBrush = new SolidColorBrush();
        placementBrush.Opacity.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        var placementHolder = new RectShape { Fill = { Value = placementBrush } };
        var (_, drawable) = AddPlacement(outer, inner, Seconds(2), Seconds(10), offset: Seconds(1),
            values: [CreateValue(placedInput.Id.Value, placementHolder, nameof(RectShape.Fill))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(5));
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(ShapeResource(innerFrame, directFollower).Fill!.Opacity, Is.EqualTo(40).Within(0.01),
                "The inner scene's own brush counts from its element start 5 s at inner time 9 s.");
            Assert.That(ShapeResource(innerFrame, chainedFollower).Fill!.Opacity, Is.EqualTo(40).Within(0.01),
                "A reference chain through an inner object keeps the inner clock too.");
        });
    }

    [Test]
    public void A_property_after_a_stand_in_object_is_evaluated_with_the_inner_clock_again()
    {
        Scene inner = NewScene("inner", start: Seconds(5));
        var fillHolder = new RectShape { Fill = { Value = new SolidColorBrush() } };
        SceneInput fillInput = AddInput(inner, "Fill", fillHolder, nameof(RectShape.Fill));
        var widthHolder = new RectShape { Width = { Value = 0 } };
        widthHolder.Width.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        AddInput(inner, "Width", widthHolder, nameof(RectShape.Width));
        var follower = new RectShape
        {
            Fill = { Expression = new ReferenceExpression<Brush?>(fillHolder.Id.Value, nameof(RectShape.Fill)) },
            Width = { Expression = new ReferenceExpression<float>(widthHolder.Id.Value, nameof(RectShape.Width)) }
        };
        AddElement(inner, follower, Seconds(5), Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var placementBrush = new SolidColorBrush();
        placementBrush.Opacity.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        var placementHolder = new RectShape { Fill = { Value = placementBrush } };
        var (_, drawable) = AddPlacement(outer, inner, Seconds(2), Seconds(10),
            [CreateValue(fillInput.Id.Value, placementHolder, nameof(RectShape.Fill))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(5));
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;
        RectShape.Resource shown = ShapeResource(innerFrame, follower);
        Assert.Multiple(() =>
        {
            Assert.That(shown.Fill!.Opacity, Is.EqualTo(30).Within(0.01),
                "The placement brush counts from the placed element's start 2 s.");
            Assert.That(shown.Width, Is.EqualTo(80).Within(0.01),
                "The width after it still counts from the scene start 5 s at inner time 8 s.");
        });
    }

    [Test]
    public void An_object_from_a_placement_looks_as_it_does_directly_in_the_outer_scene()
    {
        MediaTime[] elementStarts = [MediaTime.Zero, Seconds(2), Seconds(2.01)];
        MediaTime[] innerStarts = [MediaTime.Zero, Seconds(5)];
        MediaTime[] offsets = [MediaTime.Zero, Seconds(1)];
        double[] localTimes = [0, 0.5, 1, 2, 3, 4, 6];
        (MediaTime Start, MediaTime Offset)[] nestedInnerPlacements =
        [
            (MediaTime.Zero, MediaTime.Zero),
            (Seconds(2), Seconds(3)),
            (Seconds(2.01), Seconds(3.5)),
        ];

        foreach (MediaTime elementStart in elementStarts)
            foreach (MediaTime innerStart in innerStarts)
                foreach (MediaTime offset in offsets)
                    foreach (bool nested in new[] { false, true })
                        foreach ((MediaTime innerPlacementStart, MediaTime innerPlacementOffset) in
                                 nested ? nestedInnerPlacements : [(MediaTime.Zero, MediaTime.Zero)])
                        {
                            Scene inner = NewScene("inner", start: innerStart);
                            var sceneHolder = new RectShape { Fill = { Value = new SolidColorBrush() } };
                            SceneInput innerInput = AddInput(inner, "Fill", sceneHolder, nameof(RectShape.Fill));
                            var follower = new RectShape
                            {
                                Fill = { Expression = new ReferenceExpression<Brush?>(sceneHolder.Id.Value, nameof(RectShape.Fill)) }
                            };
                            AddElement(inner, follower, innerStart, Seconds(20));

                            Scene outer = NewScene("outer");
                            var offsetHolder = new RectShape();
                            offsetHolder.Width.SetKeyFrameAnimation(CreateKeys((1, 0.1f), (3, 0.5f), (5, 0.9f)));
                            AddElement(outer, offsetHolder, elementStart, Seconds(20), zIndex: 2);
                            SceneDrawable placementDrawable;
                            SceneDrawable? middleInnerDrawable = null;
                            if (nested)
                            {
                                Scene middle = NewScene("middle", start: innerPlacementStart);
                                AddProject(outer, middle, inner);
                                var middleHolder = new RectShape { Fill = { Value = new SolidColorBrush() } };
                                SceneInput middleInput = AddInput(middle, "Fill", middleHolder, nameof(RectShape.Fill));
                                var middleValueHolder = new RectShape
                                {
                                    Fill = { Expression = new ReferenceExpression<Brush?>(middleHolder.Id.Value, nameof(RectShape.Fill)) }
                                };
                                (_, middleInnerDrawable) = AddPlacement(middle, inner, innerPlacementStart, Seconds(20),
                                    offset: innerPlacementOffset,
                                    values: [CreateValue(innerInput.Id.Value, middleValueHolder, nameof(RectShape.Fill))]);
                                var outerHolder = new RectShape { Fill = { Value = CreateRuleBrush(offsetHolder.Id.Value) } };
                                (_, placementDrawable) = AddPlacement(outer, middle, elementStart, Seconds(20), offset: offset,
                                    values: [CreateValue(middleInput.Id.Value, outerHolder, nameof(RectShape.Fill))]);
                            }
                            else
                            {
                                AddProject(outer, inner);
                                var placementHolder = new RectShape { Fill = { Value = CreateRuleBrush(offsetHolder.Id.Value) } };
                                (_, placementDrawable) = AddPlacement(outer, inner, elementStart, Seconds(20), offset: offset,
                                    values: [CreateValue(innerInput.Id.Value, placementHolder, nameof(RectShape.Fill))]);
                            }

                            var directShape = new RectShape { Fill = { Value = CreateRuleBrush(offsetHolder.Id.Value) } };
                            AddElement(outer, directShape, elementStart, Seconds(20), zIndex: 1);

                            using var compositor = CreateCompositor(outer);
                            foreach (double localTime in localTimes)
                            {
                                MediaTime frameTime = elementStart + Seconds(localTime);
                                string combination =
                                    $"start={elementStart.ToSeconds():0.###}s innerStart={innerStart.ToSeconds():0}s "
                                    + $"offset={offset.ToSeconds():0}s nested={nested} "
                                    + $"innerPlacementStart={innerPlacementStart.ToSeconds():0.###}s "
                                    + $"innerPlacementOffset={innerPlacementOffset.ToSeconds():0.###}s local={localTime}s";
                                CompositionFrame frame;
                                try
                                {
                                    frame = compositor.EvaluateGraphics(frameTime);
                                }
                                catch (Exception ex)
                                {
                                    throw new AssertionException($"{combination}: evaluating the frame failed: {ex.Message}", ex);
                                }
                                CompositionFrame innerFrame;
                                if (nested)
                                {
                                    CompositionFrame middleFrame = DrawableResource(frame, placementDrawable).Frame!.Value;
                                    innerFrame = DrawableResource(middleFrame, middleInnerDrawable!).Frame!.Value;
                                }
                                else
                                {
                                    innerFrame = DrawableResource(frame, placementDrawable).Frame!.Value;
                                }
                                var placed = (LinearGradientBrush.Resource)ShapeResource(innerFrame, follower).Fill!;
                                RectShape.Resource directResource = frame.Objects.OfType<RectShape.Resource>()
                                    .SingleOrDefault(resource => ReferenceEquals(resource.RequireOriginal(), directShape))
                                    ?? throw new AssertionException(
                                        $"{combination}: no direct shape in the outer frame of {frame.Objects.Length} objects.");
                                var direct = (LinearGradientBrush.Resource)directResource.Fill!;
                                Assert.Multiple(() =>
                                {
                                    Assert.That(placed.Opacity, Is.EqualTo(direct.Opacity).Within(0.01),
                                        $"{combination}: opacity");
                                    Assert.That(placed.Transform!.Matrix.M31, Is.EqualTo(direct.Transform!.Matrix.M31).Within(0.01),
                                        $"{combination}: transform");
                                    Assert.That(placed.GradientStops[0].Offset, Is.EqualTo(direct.GradientStops[0].Offset).Within(0.001f),
                                        $"{combination}: gradient stop");
                                });
                            }
                        }
    }

    [Test]
    public void A_delayed_effect_of_a_placement_object_runs_its_copies_on_the_placement_clock()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { FilterEffect = { Value = new OpacityEffect() } };
        SceneInput input = AddInput(inner, "Effect", sceneHolder, nameof(RectShape.FilterEffect));
        var delay = new DelayAnimationEffect
        {
            Delay = { Value = 500 },
            Effect =
            {
                Expression = new ReferenceExpression<FilterEffect?>(
                    sceneHolder.Id.Value, nameof(RectShape.FilterEffect))
            }
        };
        var shape = new RectShape { FilterEffect = { Value = delay } };
        AddElement(inner, shape, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var outerOpacity = new OpacityEffect();
        outerOpacity.Opacity.SetKeyFrameAnimation(CreateAnimation(0, 100, 4));
        var placementHolder = new RectShape { FilterEffect = { Value = outerOpacity } };
        var (_, drawable) = AddPlacement(outer, inner, Seconds(1), Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.FilterEffect))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(3));
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;
        var delayResource = (DelayAnimationEffect.Resource)ShapeResource(innerFrame, shape).FilterEffect!;
        using (var targets = new EffectTargets { new EffectTarget(), new EffectTarget() })
        using (var effectContext = new FilterEffectContext(new Rect(0, 0, 100, 100)))
        {
            effectContext.ApplyTransactional(delayResource);
            ((IFEItem_Custom)effectContext.GetOrderedItems().Single()).Accepts(new CustomFilterEffectContext(
                targets, new(RenderIntent.Preview, RenderRequestPurpose.Auxiliary)));
        }

        Assert.Multiple(() =>
        {
            Assert.That(delayResource.DelayedResources.Cast<OpacityEffect.Resource>().Select(resource => resource.Opacity),
                Is.EqualTo(new[] { 50f, 37.5f }),
                "At outer 3 s the placement brush is 2 s in; the delayed copy is half a second behind.");
        });
    }

    [Test]
    public void A_continuation_of_a_placement_suffix_runs_at_the_sample_time_on_the_placement_clock()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { FilterEffect = { Value = new StandInProbeEffect() } };
        SceneInput input = AddInput(inner, "Effect", sceneHolder, nameof(RectShape.FilterEffect));
        var prefix = new ContinuationSamplePrefixEffect { SampleTime = Seconds(2) };
        var presenter = new FilterEffectPresenter
        {
            Target = { Expression = new ReferenceExpression<FilterEffect?>(sceneHolder.Id.Value, nameof(RectShape.FilterEffect)) }
        };
        var group = new FilterEffectGroup();
        group.Children.Add(prefix);
        group.Children.Add(presenter);
        var shape = new RectShape { FilterEffect = { Value = group } };
        AddElement(inner, shape, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var probe = new StandInProbeEffect();
        probe.Amount.SetKeyFrameAnimation(CreateAnimation(0, 100, 4));
        var placementHolder = new RectShape { FilterEffect = { Value = probe } };
        var (_, drawable) = AddPlacement(outer, inner, Seconds(2), Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.FilterEffect))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(5));
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;
        FilterEffect.Resource groupResource = ShapeResource(innerFrame, shape).FilterEffect!;
        var bounds = new Rect(0, 0, 8, 8);
        using var program = new FilterEffectContext(bounds);
        program.Apply(groupResource);
        using var target = new CpuRenderTarget(new PixelSize(8, 8));
        target.Value.Canvas.Clear(SKColors.Red);
        using var targets = new EffectTargets { new(target, bounds) };
        using var builder = new SKImageFilterBuilder();
        using var executor = new FilterEffectExecutor(targets, builder, RenderIntent.Delivery,
            RenderRequestPurpose.Frame, null, targetDomain: bounds);
        executor.Apply(program);
        executor.Flush();

        Assert.That(probe.Seen, Is.Not.Empty);
        Assert.Multiple(() =>
        {
            Assert.That(probe.Seen.Last().Time, Is.EqualTo(Seconds(4)),
                "Inner sample time 2 s is outer time 4 s with the placement at 2 s and the frame at 5 s.");
            Assert.That(probe.Seen.Last().Amount, Is.EqualTo(50).Within(0.01),
                "The outer effect's keyframes count from the placed element's start 2 s.");
        });
    }

    [Test]
    public void A_time_controller_target_from_a_placement_runs_on_the_placement_clock()
    {
        Scene inner = NewScene("inner", start: Seconds(5));
        var sceneHolder = new DrawableBrush { Drawable = { Value = new RectShape() } };
        SceneInput input = AddInput(inner, "Target", sceneHolder, nameof(DrawableBrush.Drawable));
        var controller = new DrawableTimeController
        {
            Target =
            {
                Expression = new ReferenceExpression<Drawable?>(
                    sceneHolder.Id.Value, nameof(DrawableBrush.Drawable))
            },
            TimeRange = { Value = new TimeRange(Seconds(5), Seconds(10)) }
        };
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var outerShape = new RectShape();
        outerShape.Opacity.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        var outerBrush = new DrawableBrush { Drawable = { Value = outerShape } };
        var (_, placement) = AddPlacement(outer, inner, Seconds(2), Seconds(10), offset: Seconds(1),
            values: [CreateValue(input.Id.Value, outerBrush, nameof(DrawableBrush.Drawable))]);

        MediaTime innerTime = Seconds(9);
        ObjectSubstitution substitution = placement.CreateSubstitution(inner, Seconds(5) - innerTime, null)!;
        var context = new CompositionContext(innerTime) { Substitution = substitution };
        using var shown = (DrawableTimeController.Resource)controller.ToResource(context);

        Assert.Multiple(() =>
        {
            Assert.That(shown.Target, Is.Not.Null);
            Assert.That(shown.Target!.RequireOriginal(), Is.SameAs(outerShape));
            Assert.That(((RectShape.Resource)shown.Target).Opacity, Is.EqualTo(40).Within(0.01),
                "With AdjustTimeRange off, the controller's own start counts: inner time 9 s - start 5 s = 4 s, matching the direct layout.");
        });
    }

    [Test]
    public void A_node_graph_property_from_a_placement_runs_on_the_placement_clock()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Fill = { Value = new SolidColorBrush() } };
        SceneInput input = AddInput(inner, "Fill", sceneHolder, nameof(RectShape.Fill));
        var probeNode = new FilterEffectNode<StandInBrushProbeEffect>();
        probeNode.Object.Value!.Brush.Expression =
            new ReferenceExpression<Brush?>(sceneHolder.Id.Value, nameof(RectShape.Fill));
        var graph = new NodeGraphFilterEffect();
        var graphInput = new FilterEffectInputNode();
        var graphOutput = new OutputNode();
        graph.Model.Value!.Nodes.AddRange([graphInput, probeNode, graphOutput]);
        graph.Model.Value.Connect(graphOutput.InputPort, graphInput.Output);
        var shape = new RectShape { FilterEffect = { Value = graph } };
        AddElement(inner, shape, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var placementBrush = new SolidColorBrush();
        placementBrush.Opacity.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        var placementHolder = new RectShape { Fill = { Value = placementBrush } };
        var (_, drawable) = AddPlacement(outer, inner, Seconds(2), Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Fill))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(5));
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;
        FilterEffect.Resource graphResource = ShapeResource(innerFrame, shape).FilterEffect!;
        _ = ScaleRecordingTestHelper.MeasureThrough(graphResource.CreateRenderNode(), EffectiveScale.At(1));

        StandInBrushProbeEffect probe = probeNode.Object.Value!;
        Assert.That(probe.Seen, Is.Not.Empty);
        Assert.That(probe.Seen.Last().Opacity, Is.EqualTo(30).Within(0.01),
            "The brush in the node's property counts from the placed element's start 2 s.");
    }

    [Test]
    public void A_sampled_source_with_a_placement_effect_runs_its_prefix_on_the_placement_clock()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { FilterEffect = { Value = new MotionBlur() } };
        SceneInput input = AddInput(inner, "Effect", sceneHolder, nameof(RectShape.FilterEffect));
        var follower = new RectShape
        {
            FilterEffect =
            {
                Expression = new ReferenceExpression<FilterEffect?>(
                    sceneHolder.Id.Value, nameof(RectShape.FilterEffect))
            }
        };
        AddElement(inner, follower, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var probe = new ClockProbeEffect();
        var group = new FilterEffectGroup();
        group.Children.Add(probe);
        group.Children.Add(new MotionBlur { ShutterAngle = { Value = 360 }, Samples = { Value = 4 } });
        var placementHolder = new RectShape { FilterEffect = { Value = group } };
        var (_, drawable) = AddPlacement(outer, inner, Seconds(2), Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.FilterEffect))]);

        using var compositor = CreateCompositor(outer);
        _ = compositor.EvaluateGraphics(Seconds(5));

        Assert.That(probe.Seen, Is.Not.Empty);
        Assert.That(probe.Seen.All(time => Math.Abs((time - Seconds(5)).ToSeconds()) < 0.05), Is.True,
            "The sampled prefix counts from the placed element's start 2 s: "
            + string.Join(", ", probe.Seen.Select(time => time.ToSeconds())));
    }

    [Test]
    public void Placement_value_keyframes_count_from_the_start_of_the_placed_element()
    {
        Scene inner = NewScene("inner", start: Seconds(5));
        var sceneHolder = new RectShape { Width = { Value = 10 } };
        SceneInput input = AddInput(inner, "Width", sceneHolder, nameof(RectShape.Width));
        var follower = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(sceneHolder.Id.Value, nameof(RectShape.Width)) }
        };
        AddElement(inner, follower, Seconds(5), Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var placementHolder = new RectShape();
        placementHolder.Width.SetKeyFrameAnimation(CreateAnimation(100, 500, 4));
        var (_, drawable) = AddPlacement(outer, inner, Seconds(2), Seconds(10), offset: Seconds(1), values: [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Width))]);

        using var compositor = CreateCompositor(outer);
        float first = EvaluateShapeWidth(compositor, drawable, follower, Seconds(3));
        float second = EvaluateShapeWidth(compositor, drawable, follower, Seconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.EqualTo(200), "Local time 1 s counts from the element's start 2 s, not the scene start or offset.");
            Assert.That(second, Is.EqualTo(400), "Local time 3 s counts from the element's start 2 s.");
        });
    }

    [Test]
    public void Scene_input_keyframes_count_from_the_scene_start_beside_a_placement_value()
    {
        Scene inner = NewScene("inner", start: Seconds(5));
        var placedHolder = new RectShape { Width = { Value = 10 } };
        SceneInput placedInput = AddInput(inner, "Placed", placedHolder, nameof(RectShape.Width));
        var sceneHolder = new RectShape { Width = { Value = 0 } };
        SceneInput sceneInput = AddInput(inner, "Scene", sceneHolder, nameof(RectShape.Width));
        sceneHolder.Width.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        var placedFollower = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(placedHolder.Id.Value, nameof(RectShape.Width)) }
        };
        var sceneFollower = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(sceneHolder.Id.Value, nameof(RectShape.Width)) }
        };
        AddElement(inner, placedFollower, Seconds(5), Seconds(10));
        AddElement(inner, sceneFollower, Seconds(5), Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var placementHolder = new RectShape { Width = { Value = 99 } };
        var (_, drawable) = AddPlacement(outer, inner, Seconds(2), Seconds(10), offset: Seconds(1), values: [CreateValue(placedInput.Id.Value, placementHolder, nameof(RectShape.Width))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(3));
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(ShapeResource(innerFrame, placedFollower).Width, Is.EqualTo(99));
            Assert.That(ShapeResource(innerFrame, sceneFollower).Width, Is.EqualTo(70),
                "The scene input is read at scene time (2 + 5 = 7 s), not at the placement's time.");
            Assert.That(sceneInput.Holder.Value, Is.SameAs(sceneHolder));
        });
    }

    [Test]
    public void A_placement_inside_a_placed_scene_follows_the_outer_placement_at_the_outer_time()
    {
        Scene inner = NewScene("inner", start: Seconds(3));
        Scene middle = NewScene("middle", start: Seconds(2));
        Scene outer = NewScene("outer");
        AddProject(outer, middle, inner);

        var innerHolder = new RectShape { Width = { Value = 7 } };
        SceneInput innerInput = AddInput(inner, "Width", innerHolder, nameof(RectShape.Width));
        var innerShape = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(innerHolder.Id.Value, nameof(RectShape.Width)) }
        };
        AddElement(inner, innerShape, Seconds(3), Seconds(15));

        var middleHolder = new RectShape { Width = { Value = 5 } };
        SceneInput middleInput = AddInput(middle, "Width", middleHolder, nameof(RectShape.Width));
        var middleValueHolder = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(middleHolder.Id.Value, nameof(RectShape.Width)) }
        };
        var (_, middleDrawable) = AddPlacement(middle, inner, Seconds(2), Seconds(15), offset: Seconds(1.5), values: [CreateValue(innerInput.Id.Value, middleValueHolder, nameof(RectShape.Width))]);

        var outerValueHolder = new RectShape();
        outerValueHolder.Width.SetKeyFrameAnimation(CreateAnimation(100, 500, 4));
        var (_, outerDrawable) = AddPlacement(outer, middle, Seconds(1), Seconds(15), offset: Seconds(0.5), values: [CreateValue(middleInput.Id.Value, outerValueHolder, nameof(RectShape.Width))]);

        using var compositor = CreateCompositor(outer);
        Assert.Multiple(() =>
        {
            Assert.That(EvaluateInnermostWidth(compositor, outerDrawable, middleDrawable, innerShape, Seconds(4)),
                Is.EqualTo(400), "Outer time 4 s gives local time 3 s on the outer placement's value.");
            Assert.That(EvaluateInnermostWidth(compositor, outerDrawable, middleDrawable, innerShape, Seconds(2)),
                Is.EqualTo(200), "Outer time 2 s gives local time 1 s on the outer placement's value.");
        });
        Assert.That(middleValueHolder.Width.Expression, Is.InstanceOf<ReferenceExpression<float>>());
        Assert.That(((IReferenceExpression)middleValueHolder.Width.Expression!).ObjectId, Is.EqualTo(middleHolder.Id.Value));
    }

    [Test]
    public void A_text_expression_gets_the_placement_value_at_the_frame_and_another_time()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Width = { Value = 10 } };
        SceneInput input = AddInput(inner, "Width", sceneHolder, nameof(RectShape.Width));
        var currentFollower = new RectShape
        {
            Width = { Expression = new StringExpression<float>($"GetProperty<float>(\"{sceneHolder.Id.Value}.Width\")") }
        };
        var timedFollower = new RectShape
        {
            Width = { Expression = new StringExpression<float>($"GetProperty<float>(\"{sceneHolder.Id.Value}.Width\", 1.0)") }
        };
        AddElement(inner, currentFollower, MediaTime.Zero, Seconds(10));
        AddElement(inner, timedFollower, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var placementHolder = new RectShape();
        placementHolder.Width.SetKeyFrameAnimation(CreateAnimation(100, 500, 4));
        var (_, drawable) = AddPlacement(outer, inner, Seconds(2), Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Width))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(5));
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;

        Assert.Multiple(() =>
        {
            Assert.That(ShapeResource(innerFrame, currentFollower).Width, Is.EqualTo(400));
            Assert.That(ShapeResource(innerFrame, timedFollower).Width, Is.EqualTo(200));
        });
    }

    [Test]
    public void A_filter_effect_sampling_its_input_reads_the_placement_keyframes_at_its_sample_times()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Width = { Value = 10 } };
        SceneInput input = AddInput(inner, "Width", sceneHolder, nameof(RectShape.Width));
        var follower = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(sceneHolder.Id.Value, nameof(RectShape.Width)) },
            FilterEffect = { Value = new MotionBlur { ShutterAngle = { Value = 360 }, Samples = { Value = 4 } } }
        };
        AddElement(inner, follower, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var placementHolder = new RectShape();
        placementHolder.Width.SetKeyFrameAnimation(CreateAnimation(100, 500, 4));
        var (_, drawable) = AddPlacement(outer, inner, Seconds(1), Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Width))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(3), new Rational(2, 1));
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;
        RectShape.Resource shape = ShapeResource(innerFrame, follower);
        var blur = (MotionBlur.Resource)shape.FilterEffect!;
        var samples = blur.TimeSamples;

        Assert.That(samples, Has.Count.EqualTo(4));
        Assert.Multiple(() =>
        {
            foreach (FilterEffectInputSample sample in samples)
            {
                float expected = (float)(100 + 100 * sample.Time.ToSeconds());
                Assert.That(((RectShape.Resource)sample.Resource!).Width, Is.EqualTo(expected).Within(0.01),
                    $"Sample at inner time {sample.Time.ToSeconds()} s reads the placement value at the matching outer time.");
            }
        });
    }

    // A delayed effect and a filter graph read their values again while the frame renders, when the evaluation of the
    // placement has returned.
    [Test]
    public void An_effect_that_reads_its_values_while_rendering_gets_the_placement_value_at_its_times()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Opacity = { Value = 10 } };
        SceneInput input = AddInput(inner, "Opacity", sceneHolder, nameof(RectShape.Opacity));
        var opacity = new OpacityEffect
        {
            Opacity = { Expression = new ReferenceExpression<float>(sceneHolder.Id.Value, nameof(RectShape.Opacity)) }
        };
        var delayed = new RectShape
        {
            FilterEffect = { Value = new DelayAnimationEffect { Delay = { Value = 500 }, Effect = { Value = opacity } } }
        };
        var probe = new PropertyProbeNode { Probed = opacity.Opacity };
        var graph = new NodeGraphFilterEffect();
        var graphInput = new FilterEffectInputNode();
        var graphOutput = new OutputNode();
        graph.Model.Value!.Nodes.AddRange([graphInput, probe, graphOutput]);
        graph.Model.Value.Connect(graphOutput.InputPort, graphInput.Output);
        var graphed = new RectShape { FilterEffect = { Value = graph } };
        AddElement(inner, delayed, MediaTime.Zero, Seconds(10));
        AddElement(inner, graphed, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var placementHolder = new RectShape();
        placementHolder.Opacity.SetKeyFrameAnimation(CreateAnimation(0, 100, 4));
        var (_, drawable) = AddPlacement(outer, inner, Seconds(1), Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Opacity))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(3));
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;

        var delayResource = (DelayAnimationEffect.Resource)ShapeResource(innerFrame, delayed).FilterEffect!;
        using (var targets = new EffectTargets { new EffectTarget(), new EffectTarget() })
        using (var effectContext = new FilterEffectContext(new Rect(0, 0, 100, 100)))
        {
            effectContext.ApplyTransactional(delayResource);
            ((IFEItem_Custom)effectContext.GetOrderedItems().Single()).Accepts(new CustomFilterEffectContext(
                targets, new(RenderIntent.Preview, RenderRequestPurpose.Auxiliary)));
        }

        FilterEffect.Resource graphResource = ShapeResource(innerFrame, graphed).FilterEffect!;
        _ = ScaleRecordingTestHelper.MeasureThrough(graphResource.CreateRenderNode(), EffectiveScale.At(1));

        Assert.Multiple(() =>
        {
            Assert.That(delayResource.DelayedResources.Cast<OpacityEffect.Resource>().Select(resource => resource.Opacity),
                Is.EqualTo(new[] { 50f, 37.5f }), "The second copy is half a second behind.");
            Assert.That(probe.Values, Is.Not.Empty.And.All.EqualTo(50f));
        });
    }

    [Test]
    public void A_layer_query_and_a_track_matte_inside_the_placed_scene_show_the_placement_value()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Width = { Value = 10 } };
        SceneInput input = AddInput(inner, "Width", sceneHolder, nameof(RectShape.Width));
        var matteShape = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(sceneHolder.Id.Value, nameof(RectShape.Width)) }
        };
        var targetShape = new RectShape();
        float queriedWidth = -1;
        var capture = new EvaluationCaptureDrawable
        {
            OnEvaluate = context =>
            {
                queriedWidth = context.EvaluationServices!.ReadLayer(1, context.Time,
                    resources => resources.OfType<RectShape.Resource>().Single().Width);
            }
        };
        AddElement(inner, capture, MediaTime.Zero, Seconds(10), zIndex: 0);
        AddElement(inner, matteShape, MediaTime.Zero, Seconds(10), zIndex: 1);
        Element targetElement = AddElement(inner, targetShape, MediaTime.Zero, Seconds(10), zIndex: 2);
        targetElement.MatteSourceKind.Value = MatteSourceKind.Layer;
        targetElement.MatteSourceZIndex.Value = 1;
        targetElement.MatteMode.Value = MatteMode.Alpha;
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var placementHolder = new RectShape { Width = { Value = 77 } };
        var (_, drawable) = AddPlacement(outer, inner, MediaTime.Zero, Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Width))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.Zero);
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;
        var presenter = innerFrame.Objects.OfType<TrackMattePresenter.Resource>().Single();

        Assert.Multiple(() =>
        {
            Assert.That(queriedWidth, Is.EqualTo(77));
            Assert.That(presenter.Matte, Is.Not.Null);
            Assert.That(((RectShape.Resource)presenter.Matte!.Drawables.Single()).Width, Is.EqualTo(77));
        });
    }

    [Test]
    public void A_value_for_a_missing_input_does_nothing_survives_saving_and_works_after_undo()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Width = { Value = 10 } };
        SceneInput input = AddInput(inner, "Width", sceneHolder, nameof(RectShape.Width));
        var follower = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(sceneHolder.Id.Value, nameof(RectShape.Width)) }
        };
        AddElement(inner, follower, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var placementHolder = new RectShape { Width = { Value = 99 } };
        Guid valueId;
        var (_, drawable) = AddPlacement(outer, inner, MediaTime.Zero, Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Width))]);
        valueId = drawable.InputValues.Single().Id.Value;

        using var compositor = CreateCompositor(outer);
        Assert.That(EvaluateShapeWidth(compositor, drawable, follower, MediaTime.Zero), Is.EqualTo(99));

        using var history = new HistoryHarness(inner);
        Assert.That(SceneInputOperations.Delete(inner, input, MediaTime.Zero), Is.Empty);
        history.History.Commit(CommandNames.DeleteSceneInput);

        Assert.That(EvaluateShapeWidth(compositor, drawable, follower, MediaTime.Zero), Is.EqualTo(10),
            "A value whose input the scene does not have does nothing.");

        JsonObject saved = SerializeScene(outer);
        JsonObject savedValue = FindDrawableJson(saved, drawable.Id.Value)[nameof(SceneDrawable.InputValues)]![0]!.AsObject();
        var loadedOuter = (Scene)CoreSerializer.DeserializeFromJsonObject(saved, typeof(Scene));
        SceneDrawable loadedDrawable = loadedOuter.Children.Single().Objects.OfType<SceneDrawable>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(savedValue[nameof(SceneInputValue.InputId)]!.GetValue<string>(), Is.EqualTo(input.Id.Value.ToString()));
            Assert.That(loadedDrawable.InputValues, Has.Count.EqualTo(1));
            Assert.That(loadedDrawable.InputValues[0].Id.Value, Is.EqualTo(valueId));
            Assert.That(loadedDrawable.InputValues[0].InputId.Value, Is.EqualTo(input.Id.Value));
            Assert.That(((RectShape)loadedDrawable.InputValues[0].Holder.Value!).Width.Value, Is.EqualTo(99));
        });

        Assert.That(history.History.Undo(), Is.True);
        Assert.That(EvaluateShapeWidth(compositor, drawable, follower, MediaTime.Zero), Is.EqualTo(99),
            "The value applies again when the input comes back.");
    }

    [Test]
    public void A_value_with_a_missing_holder_type_does_nothing_and_the_scene_value_shows()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Width = { Value = 10 } };
        SceneInput input = AddInput(inner, "Width", sceneHolder, nameof(RectShape.Width));
        var follower = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(sceneHolder.Id.Value, nameof(RectShape.Width)) }
        };
        AddElement(inner, follower, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var placementHolder = new RectShape { Width = { Value = 99 } };
        var (_, drawable) = AddPlacement(outer, inner, MediaTime.Zero, Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Width))]);

        JsonObject saved = SerializeScene(outer);
        JsonObject valueJson = FindDrawableJson(saved, drawable.Id.Value)[nameof(SceneDrawable.InputValues)]![0]!.AsObject();
        ((JsonObject)valueJson[nameof(SceneInputContent.Holder)]!)["$type"] = MissingHolderType;
        var loadedOuter = (Scene)CoreSerializer.DeserializeFromJsonObject(saved, typeof(Scene));
        AddProjectItem(inner, loadedOuter);

        using var compositor = CreateCompositor(loadedOuter);
        SceneDrawable loadedDrawable = loadedOuter.Children.Single().Objects.OfType<SceneDrawable>().Single();
        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.Zero);
        CompositionFrame innerFrame = DrawableResource(frame, loadedDrawable).Frame!.Value;
        JsonObject savedAgain = SerializeScene(loadedOuter);
        JsonObject savedHolder = FindDrawableJson(savedAgain, loadedDrawable.Id.Value)
            [nameof(SceneDrawable.InputValues)]![0]![nameof(SceneInputContent.Holder)]!.AsObject();

        Assert.Multiple(() =>
        {
            Assert.That(loadedDrawable.InputValues.Single().Holder.Value, Is.InstanceOf<IFallback>());
            Assert.That(loadedDrawable.InputValues.Single().GetValueProperties(), Is.Empty);
            Assert.That(ShapeResource(innerFrame, follower).Width, Is.EqualTo(10));
            Assert.That(savedHolder["$type"]!.GetValue<string>(), Is.EqualTo(MissingHolderType));
        });
    }

    [Test]
    public void Saving_and_loading_keeps_the_values_and_a_placement_without_values_saves_no_key()
    {
        Scene inner = NewScene("inner");
        Scene outer = NewScene("outer");
        AddProject(outer, inner);
        Guid inputId = Guid.NewGuid();
        var holder = new RectShape();
        holder.Width.SetKeyFrameAnimation(CreateAnimation(10, 110, 10));
        var (_, valuedDrawable) = AddPlacement(outer, inner, MediaTime.Zero, Seconds(10), zIndex: 0, values: [CreateValue(inputId, holder, nameof(RectShape.Width))]);
        var (_, plainDrawable) = AddPlacement(outer, inner, MediaTime.Zero, Seconds(10), zIndex: 1);
        Guid valueId = valuedDrawable.InputValues.Single().Id.Value;
        Guid holderId = holder.Id.Value;

        JsonObject json = SerializeScene(outer);
        JsonObject valuedJson = FindDrawableJson(json, valuedDrawable.Id.Value);
        JsonObject plainJson = FindDrawableJson(json, plainDrawable.Id.Value);
        var loaded = (Scene)CoreSerializer.DeserializeFromJsonObject(json, typeof(Scene));
        SceneDrawable loadedValued = loaded.Children.Single(e => e.ZIndex.Value == 0).Objects.OfType<SceneDrawable>().Single();
        SceneDrawable loadedPlain = loaded.Children.Single(e => e.ZIndex.Value == 1).Objects.OfType<SceneDrawable>().Single();
        SceneInputValue loadedValue = loadedValued.InputValues.Single();
        var loadedHolder = (RectShape)loadedValue.Holder.Value!;

        Assert.Multiple(() =>
        {
            Assert.That(valuedJson.ContainsKey(nameof(SceneDrawable.InputValues)), Is.True);
            Assert.That(plainJson.ContainsKey(nameof(SceneDrawable.InputValues)), Is.False);
            Assert.That(loadedValue.Id.Value, Is.EqualTo(valueId));
            Assert.That(loadedValue.InputId.Value, Is.EqualTo(inputId));
            Assert.That(loadedHolder.Id.Value, Is.EqualTo(holderId));
            Assert.That(loadedHolder.Width.GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(2));
            Assert.That(loadedHolder.Width.Evaluate(new EvaluationContext(Seconds(5))), Is.EqualTo(60));
            Assert.That(loadedPlain.InputValues, Is.Empty);
        });
    }

    [Test]
    public void The_values_are_no_property_that_a_panel_lists()
        => Assert.That(new SceneDrawable().GetDisplayProperties().Select(property => property.Name),
            Has.None.EqualTo(nameof(SceneDrawable.InputValues)).And.Some.EqualTo(nameof(SceneDrawable.OffsetPosition)));

    [Test]
    public void Duplicating_an_element_copies_values_with_new_ids_and_the_same_input()
    {
        Scene scene = NewScene("scene");
        Scene inner = NewScene("inner");
        AddProject(scene, inner);
        Guid inputId = Guid.NewGuid();
        var holder = new RectShape { Width = { Value = 12 } };
        var (element, drawable) = AddPlacement(scene, inner, MediaTime.Zero, Seconds(2),
            [CreateValue(inputId, holder, nameof(RectShape.Width))]);
        SceneInputValue originalValue = drawable.InputValues.Single();
        Guid originalValueId = originalValue.Id.Value;

        ObjectRegenerator.Regenerate(element, out Element copy);

        SceneDrawable copiedDrawable = copy.Objects.OfType<SceneDrawable>().Single();
        SceneInputValue copiedValue = copiedDrawable.InputValues.Single();
        Assert.Multiple(() =>
        {
            Assert.That(copiedDrawable.Id.Value, Is.Not.EqualTo(drawable.Id.Value));
            Assert.That(copiedValue.Id.Value, Is.Not.EqualTo(originalValue.Id.Value));
            Assert.That(copiedValue.InputId.Value, Is.EqualTo(inputId));
            Assert.That(copiedValue.Holder.Value, Is.Not.SameAs(originalValue.Holder.Value));
            Assert.That(copiedValue.Holder.Value!.Id.Value, Is.Not.EqualTo(holder.Id.Value));
            Assert.That(((RectShape)copiedValue.Holder.Value).Width.Value, Is.EqualTo(12));
            Assert.That(drawable.InputValues.Single(), Is.SameAs(originalValue));
        });
    }

    [Test]
    public void Splitting_an_element_shifts_the_keyframes_of_its_values()
    {
        using var harness = new SceneHistoryHarness("scene-input-value-split", duration: Seconds(30));
        var project = new Project();
        _ = new BeutlApplication { Projects = { project } };
        project.Items.Add(harness.Scene);
        Element element = harness.AddElement(MediaTime.Zero, Seconds(4), zIndex: 1);
        var drawable = new SceneDrawable();
        element.AddObject(drawable);
        Guid inputId = Guid.NewGuid();
        var holder = new RectShape();
        holder.Width.SetKeyFrameAnimation(CreateAnimation(10, 50, 4));
        drawable.InputValues.Add(CreateValue(inputId, holder, nameof(RectShape.Width)));
        Guid originalValueId = drawable.InputValues.Single().Id.Value;
        harness.History.Commit("setup");

        var service = new ElementStructureService(
            harness.History, new EditorConfig(), new DecoderRegistry(new()));
        service.Split(harness.Scene, [element], Seconds(2));

        Element back = harness.Scene.Children.Single(child => !ReferenceEquals(child, element));
        SceneDrawable backDrawable = back.Objects.OfType<SceneDrawable>().Single();
        SceneInputValue backValue = backDrawable.InputValues.Single();
        var backHolder = (RectShape)backValue.Holder.Value!;
        var frontHolder = (RectShape)drawable.InputValues.Single().Holder.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(backValue.Id.Value, Is.Not.EqualTo(originalValueId));
            Assert.That(backValue.InputId.Value, Is.EqualTo(inputId));
            Assert.That(backHolder.Id.Value, Is.Not.EqualTo(holder.Id.Value));
            Assert.That(backHolder.Start, Is.EqualTo(Seconds(2)));
            Assert.That(KeyTimes(backHolder), Is.EqualTo(new[] { Seconds(-2), Seconds(2) }));
            Assert.That(KeyTimes(frontHolder), Is.EqualTo(new[] { MediaTime.Zero, Seconds(4) }));
            Assert.That(backHolder.Width.Evaluate(new EvaluationContext(Seconds(2))), Is.EqualTo(30));
            Assert.That(backHolder.Width.Evaluate(new EvaluationContext(Seconds(3))), Is.EqualTo(40));
            Assert.That(frontHolder.Width.Evaluate(new EvaluationContext(Seconds(1))), Is.EqualTo(20));
        });
    }

    [Test]
    public void An_unchanged_frame_keeps_the_drawable_version_and_a_changed_value_raises_it_and_Edited()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Width = { Value = 10 } };
        SceneInput input = AddInput(inner, "Width", sceneHolder, nameof(RectShape.Width));
        var follower = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(sceneHolder.Id.Value, nameof(RectShape.Width)) }
        };
        AddElement(inner, follower, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var placementHolder = new RectShape { Width = { Value = 100 } };
        var (_, drawable) = AddPlacement(outer, inner, MediaTime.Zero, Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Width))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame firstFrame = compositor.EvaluateGraphics(MediaTime.Zero);
        SceneDrawable.Resource resource = DrawableResource(firstFrame, drawable);
        int version = resource.Version;
        Assert.That(ShapeResource(resource.Frame!.Value, follower).Width, Is.EqualTo(100));

        CompositionFrame secondFrame = compositor.EvaluateGraphics(MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(DrawableResource(secondFrame, drawable), Is.SameAs(resource));
            Assert.That(resource.Version, Is.EqualTo(version));
        });

        int edits = 0;
        drawable.Edited += (_, _) => edits++;
        placementHolder.Width.Value = 200;
        Assert.That(edits, Is.GreaterThan(0));

        CompositionFrame thirdFrame = compositor.EvaluateGraphics(MediaTime.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(resource.Version, Is.GreaterThan(version));
            Assert.That(ShapeResource(DrawableResource(thirdFrame, drawable).Frame!.Value, follower).Width, Is.EqualTo(200));
        });

        int changedVersion = resource.Version;
        compositor.EvaluateGraphics(MediaTime.Zero);
        Assert.That(resource.Version, Is.EqualTo(changedVersion));
    }

    [Test]
    public void A_scene_that_contains_itself_with_a_value_ends_and_shows_the_value_in_the_copy()
    {
        Scene scene = NewScene("self");
        var sceneHolder = new RectShape { Width = { Value = 10 } };
        SceneInput input = AddInput(scene, "Width", sceneHolder, nameof(RectShape.Width));
        var follower = new RectShape
        {
            Width = { Expression = new ReferenceExpression<float>(sceneHolder.Id.Value, nameof(RectShape.Width)) }
        };
        AddElement(scene, follower, MediaTime.Zero, Seconds(10), zIndex: 0);
        var placementHolder = new RectShape { Width = { Value = 77 } };
        var (_, drawable) = AddPlacement(scene, scene, MediaTime.Zero, Seconds(10), zIndex: 1, values: [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Width))]);

        using var compositor = CreateCompositor(scene);
        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.Zero);
        CompositionFrame copyFrame = DrawableResource(frame, drawable).Frame!.Value;
        SceneDrawable.Resource deeper = copyFrame.Objects.OfType<SceneDrawable.Resource>().Single();

        Assert.Multiple(() =>
        {
            Assert.That(ShapeResource(frame, follower).Width, Is.EqualTo(10));
            Assert.That(ShapeResource(copyFrame, follower).Width, Is.EqualTo(77));
            Assert.That(deeper.Frame, Is.Null, "The copy draws no further copy of the scene.");
        });
    }

    [Test]
    public void ExternalResourceCollector_and_ProxySourceEnumerator_find_a_placement_values_image()
    {
        string root = Path.Combine(Path.GetTempPath(), $"beutl_input_value_resources_{Guid.NewGuid():N}");
        string projectDir = Path.Combine(root, "project");
        string imageDir = Path.Combine(root, "external");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(imageDir);
        try
        {
            Scene inner = NewScene("inner");
            Scene outer = NewScene("outer");
            outer.Uri = new Uri(Path.Combine(projectDir, "outer.scene"));
            AddProject(outer, inner);
            var imageSource = new ImageSource();
            imageSource.ReadFrom(new Uri(Path.Combine(imageDir, "placement.png")));
            var valueHolder = new SourceImage { Source = { Value = imageSource } };
            var (_, drawable) = AddPlacement(outer, inner, MediaTime.Zero, Seconds(10),
                [CreateValue(Guid.NewGuid(), valueHolder, nameof(SourceImage.Source))]);
            Element element = outer.Children.Single();

            ExternalResourceCollector collector = ExternalResourceCollector.Collect(outer, projectDir);
            IReadOnlySet<string> sceneFiles = ProxySourceEnumerator.EnumerateFileSources(outer);
            IEnumerable<string> elementFiles = ProxySourceEnumerator.EnumerateFileSources(element)
                .Select(source => Path.GetFileName(source.Uri.LocalPath));
            // The frame leaves a value out until the scene has its input.
            string[] RenderedFiles() =>
                [.. ProxySourceEnumerator.EnumerateFileSources(element, skipDisabledElements: true).Select(source => Path.GetFileName(source.Uri.LocalPath))];
            string[] renderedWithoutInput = RenderedFiles();
            IExpression<Scene?>? reference = drawable.ReferencedScene.Expression;
            drawable.ReferencedScene.Expression = Expression.Create<Scene?>("null");
            string[] renderedWithUnknownScene = RenderedFiles();
            drawable.ReferencedScene.Expression = reference;
            SceneInput input = AddInput(inner, "Picture", new SourceImage(), nameof(SourceImage.Source));
            drawable.InputValues.Single().InputId.Value = input.Id.Value;

            Assert.Multiple(() =>
            {
                Assert.That(collector.FileSources, Does.Contain((
                    valueHolder.Id.Value, nameof(SourceImage.Source), imageSource.Uri)));
                Assert.That(sceneFiles.Select(Path.GetFileName), Does.Contain("placement.png"));
                Assert.That(elementFiles, Does.Contain("placement.png"));
                Assert.That(renderedWithoutInput, Is.Empty);
                Assert.That(renderedWithUnknownScene, Is.EqualTo(new[] { "placement.png" }));
                Assert.That(RenderedFiles(), Is.EqualTo(new[] { "placement.png" }));
                Assert.That(drawable.InputValues, Has.Count.EqualTo(1));
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestCase(true, false, false)]
    [TestCase(false, false, false)]
    [TestCase(true, true, false)]
    [TestCase(false, true, false)]
    [TestCase(true, false, true)]
    [TestCase(false, false, true)]
    [TestCase(true, true, true)]
    [TestCase(false, true, true)]
    public void An_expression_runs_the_returned_object_on_its_own_clock(bool standInReadFirst, bool returnStandIn, bool nested)
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Fill = { Value = new SolidColorBrush() } };
        SceneInput input = AddInput(inner, "Fill", sceneHolder, nameof(RectShape.Fill));
        var innerBrush = new SolidColorBrush();
        innerBrush.Opacity.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        var innerHolder = new RectShape { Fill = { Value = innerBrush } };
        AddElement(inner, innerHolder, MediaTime.Zero, Seconds(10));

        string standInPath = $"{sceneHolder.Id.Value}.{nameof(RectShape.Fill)}";
        string innerPath = $"{innerHolder.Id.Value}.{nameof(RectShape.Fill)}";
        string script = (standInReadFirst
            ? $"var standIn = GetProperty<Brush>(\"{standInPath}\"); var inner = GetProperty<Brush>(\"{innerPath}\");"
            : $"var inner = GetProperty<Brush>(\"{innerPath}\"); var standIn = GetProperty<Brush>(\"{standInPath}\");")
            + (returnStandIn ? " return standIn;" : " return inner;");

        var follower = new RectShape();
        if (nested)
        {
            var helper = new RectShape { Fill = { Expression = new StringExpression<Brush?>(script) } };
            AddElement(inner, helper, MediaTime.Zero, Seconds(10));
            follower.Fill.Expression = new ReferenceExpression<Brush?>(helper.Id.Value, nameof(RectShape.Fill));
        }
        else
        {
            follower.Fill.Expression = new StringExpression<Brush?>(script);
        }

        AddElement(inner, follower, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var placementBrush = new SolidColorBrush();
        placementBrush.Opacity.SetKeyFrameAnimation(CreateAnimation(50, 150, 10));
        var placementHolder = new RectShape { Fill = { Value = placementBrush } };
        var (_, drawable) = AddPlacement(outer, inner, Seconds(2), Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Fill))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(5));
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;
        float opacity = ShapeResource(innerFrame, follower).Fill!.Opacity;

        Assert.That(opacity, Is.EqualTo(returnStandIn ? 80 : 30).Within(0.01),
            returnStandIn
                ? "The placement brush counts from the placed element's start 2 s."
                : "The inner brush is not the stand-in object, so it counts from the inner clock 0 s.");
    }

    [TestCase(true)]
    [TestCase(false)]
    public void An_expression_keeps_the_clock_of_each_of_two_stand_in_objects(bool returnDirect)
    {
        Scene inner = NewScene("inner");
        Scene middle = NewScene("middle");
        Scene outer = NewScene("outer");
        AddProject(outer, middle, inner);

        var innerHolderA = new RectShape { Fill = { Value = new SolidColorBrush() } };
        var innerHolderB = new RectShape { Fill = { Value = new SolidColorBrush() } };
        SceneInput inputA = AddInput(inner, "A", innerHolderA, nameof(RectShape.Fill));
        SceneInput inputB = AddInput(inner, "B", innerHolderB, nameof(RectShape.Fill));
        var directBrush = new SolidColorBrush();
        directBrush.Opacity.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        var chainedBrush = new SolidColorBrush();
        chainedBrush.Opacity.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));

        var middleHolder = new RectShape { Fill = { Value = new SolidColorBrush() } };
        SceneInput middleInput = AddInput(middle, "Fill", middleHolder, nameof(RectShape.Fill));
        var directHolder = new RectShape { Fill = { Value = directBrush } };
        var chainedHolder = new RectShape
        {
            Fill = { Expression = new ReferenceExpression<Brush?>(middleHolder.Id.Value, nameof(RectShape.Fill)) }
        };
        var (_, middleDrawable) = AddPlacement(middle, inner, Seconds(2), Seconds(20),
            [
                CreateValue(inputA.Id.Value, directHolder, nameof(RectShape.Fill)),
                CreateValue(inputB.Id.Value, chainedHolder, nameof(RectShape.Fill)),
            ]);

        string directPath = $"{innerHolderA.Id.Value}.{nameof(RectShape.Fill)}";
        string chainedPath = $"{innerHolderB.Id.Value}.{nameof(RectShape.Fill)}";
        string script = returnDirect
            ? $"var direct = GetProperty<Brush>(\"{directPath}\"); var chained = GetProperty<Brush>(\"{chainedPath}\"); return direct;"
            : $"var chained = GetProperty<Brush>(\"{chainedPath}\"); var direct = GetProperty<Brush>(\"{directPath}\"); return chained;";
        var follower = new RectShape { Fill = { Expression = new StringExpression<Brush?>(script) } };
        AddElement(inner, follower, MediaTime.Zero, Seconds(10));

        var outerHolder = new RectShape { Fill = { Value = chainedBrush } };
        var (_, outerDrawable) = AddPlacement(outer, middle, Seconds(2), Seconds(20),
            [CreateValue(middleInput.Id.Value, outerHolder, nameof(RectShape.Fill))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(6));
        CompositionFrame middleFrame = DrawableResource(frame, outerDrawable).Frame!.Value;
        CompositionFrame innerFrame = DrawableResource(middleFrame, middleDrawable).Frame!.Value;
        float opacity = ShapeResource(innerFrame, follower).Fill!.Opacity;

        Assert.That(opacity, Is.EqualTo(returnDirect ? 20 : 40).Within(0.01),
            returnDirect
                ? "The direct placement value is on the middle placement's clock: 2 s in."
                : "The chained value is on the outer placement's clock: 4 s in.");
    }

    [TestCase(false, "1.0")]
    [TestCase(false, "Time - 1.0")]
    [TestCase(true, "1.0")]
    [TestCase(true, "Time - 1.0")]
    public void A_timed_read_of_a_placement_object_ignores_the_read_time_when_the_element_starts_at_0(bool byId, string time)
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Fill = { Value = new SolidColorBrush() } };
        SceneInput input = AddInput(inner, "Fill", sceneHolder, nameof(RectShape.Fill));
        string read = byId
            ? $"GetProperty<Brush>(new Guid(\"{sceneHolder.Id.Value}\"), \"{nameof(RectShape.Fill)}\", {time})"
            : $"GetProperty<Brush>(\"{sceneHolder.Id.Value}.{nameof(RectShape.Fill)}\", {time})";
        var follower = new RectShape { Fill = { Expression = new StringExpression<Brush?>(read) } };
        AddElement(inner, follower, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var placementBrush = new SolidColorBrush();
        placementBrush.Opacity.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        var placementHolder = new RectShape { Fill = { Value = placementBrush } };
        var (_, drawable) = AddPlacement(outer, inner, MediaTime.Zero, Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Fill))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(3));
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;

        Assert.That(ShapeResource(innerFrame, follower).Fill!.Opacity, Is.EqualTo(30).Within(0.01),
            $"{read}: the object is drawn at the frame time 3 s, as in a scene, not at the time of the read.");
    }

    [Test]
    public void An_expression_returning_a_child_of_a_stand_in_object_uses_the_inner_clock()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Fill = { Value = new SolidColorBrush() } };
        SceneInput input = AddInput(inner, "Fill", sceneHolder, nameof(RectShape.Fill));
        var follower = new RectShape
        {
            Transform =
            {
                Expression = new StringExpression<Transform?>(
                    $"var brush = GetProperty<Brush>(\"{sceneHolder.Id.Value}.{nameof(RectShape.Fill)}\") as SolidColorBrush; return brush != null ? brush.Transform.Value : null;")
            }
        };
        AddElement(inner, follower, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var placementBrush = new SolidColorBrush();
        var transform = new TranslateTransform();
        transform.X.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        placementBrush.Transform.Value = transform;
        var placementHolder = new RectShape { Fill = { Value = placementBrush } };
        var (_, drawable) = AddPlacement(outer, inner, Seconds(2), Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Fill))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(5));
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;
        float m31 = ShapeResource(innerFrame, follower).Transform!.Matrix.M31;

        Assert.That(m31, Is.EqualTo(10).Within(0.01),
            "The child transform is not the returned stand-in object, so it stays on the inner clock: 1 s in.");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void A_transform_presenter_targeting_a_placed_transform_runs_on_the_placement_clock(bool insideGroup)
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Transform = { Value = new TranslateTransform() } };
        SceneInput input = AddInput(inner, "Transform", sceneHolder, nameof(RectShape.Transform));
        var presenter = new TransformPresenter
        {
            Target =
            {
                Expression = new ReferenceExpression<Transform?>(
                    sceneHolder.Id.Value, nameof(RectShape.Transform))
            }
        };
        Transform presenterTransform = insideGroup
            ? new TransformGroup { Children = { presenter } }
            : presenter;
        var presenterShape = new RectShape { Transform = { Value = presenterTransform } };
        var directShape = new RectShape
        {
            Transform =
            {
                Expression = new ReferenceExpression<Transform?>(
                    sceneHolder.Id.Value, nameof(RectShape.Transform))
            }
        };
        AddElement(inner, presenterShape, MediaTime.Zero, Seconds(10));
        AddElement(inner, directShape, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var transform = new TranslateTransform();
        transform.X.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        var placementHolder = new RectShape { Transform = { Value = transform } };
        var (_, drawable) = AddPlacement(outer, inner, Seconds(2), Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Transform))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(5));
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;
        float presenterX = ShapeResource(innerFrame, presenterShape).Transform!.Matrix.M31;
        float directX = ShapeResource(innerFrame, directShape).Transform!.Matrix.M31;

        Assert.Multiple(() =>
        {
            Assert.That(directX, Is.EqualTo(30).Within(0.01), "The directly referenced transform moves by 30.");
            Assert.That(presenterX, Is.EqualTo(30).Within(0.01), "The presenter's target moves by 30 too.");
        });
    }

    [Test]
    public void A_transform_presenter_targeting_a_placed_transform_group_runs_on_the_placement_clock()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Transform = { Value = new TranslateTransform() } };
        SceneInput input = AddInput(inner, "Transform", sceneHolder, nameof(RectShape.Transform));
        var presenter = new TransformPresenter
        {
            Target =
            {
                Expression = new ReferenceExpression<Transform?>(
                    sceneHolder.Id.Value, nameof(RectShape.Transform))
            }
        };
        var presenterShape = new RectShape { Transform = { Value = presenter } };
        AddElement(inner, presenterShape, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var transform = new TranslateTransform();
        transform.X.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        var placementTransform = new TransformGroup { Children = { transform } };
        var placementHolder = new RectShape { Transform = { Value = placementTransform } };
        var (_, drawable) = AddPlacement(outer, inner, Seconds(2), Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Transform))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(5));
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;

        Assert.That(ShapeResource(innerFrame, presenterShape).Transform!.Matrix.M31, Is.EqualTo(30).Within(0.01));
    }

    [Test]
    public void A_delay_effect_beside_an_unrelated_placement_value_keeps_its_version_on_an_identical_frame()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Opacity = { Value = 10 } };
        SceneInput input = AddInput(inner, "Opacity", sceneHolder, nameof(RectShape.Opacity));
        var delay = new DelayAnimationEffect
        {
            Delay = { Value = 500 },
            Effect = { Value = new OpacityEffect { Opacity = { Value = 50 } } }
        };
        var shape = new RectShape { FilterEffect = { Value = delay } };
        AddElement(inner, shape, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var placementHolder = new RectShape { Opacity = { Value = 50 } };
        var (_, drawable) = AddPlacement(outer, inner, Seconds(1), Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Opacity))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame first = compositor.EvaluateGraphics(Seconds(3));
        CompositionFrame firstInner = DrawableResource(first, drawable).Frame!.Value;
        var delayResource = (DelayAnimationEffect.Resource)ShapeResource(firstInner, shape).FilterEffect!;
        int version = delayResource.Version;

        CompositionFrame second = compositor.EvaluateGraphics(Seconds(3));
        CompositionFrame secondInner = DrawableResource(second, drawable).Frame!.Value;

        Assert.Multiple(() =>
        {
            Assert.That(ShapeResource(secondInner, shape).FilterEffect, Is.SameAs(delayResource));
            Assert.That(delayResource.Version, Is.EqualTo(version),
                "A fresh substitution with the same stand-ins must not invalidate the delay.");
        });
    }

    [Test]
    public void A_delay_effect_raises_its_version_when_a_value_read_only_by_its_child_changes()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { Opacity = { Value = 10 } };
        SceneInput input = AddInput(inner, "Opacity", sceneHolder, nameof(RectShape.Opacity));
        var child = new OpacityEffect
        {
            Opacity =
            {
                Expression = new ReferenceExpression<float>(sceneHolder.Id.Value, nameof(RectShape.Opacity))
            }
        };
        var delay = new DelayAnimationEffect
        {
            Delay = { Value = 500 },
            Effect = { Value = child }
        };
        var shape = new RectShape { FilterEffect = { Value = delay } };
        AddElement(inner, shape, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var placementHolder = new RectShape { Opacity = { Value = 50 } };
        var (_, drawable) = AddPlacement(outer, inner, Seconds(1), Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.Opacity))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame first = compositor.EvaluateGraphics(Seconds(3));
        CompositionFrame firstInner = DrawableResource(first, drawable).Frame!.Value;
        var delayResource = (DelayAnimationEffect.Resource)ShapeResource(firstInner, shape).FilterEffect!;
        int version = delayResource.Version;

        CompositionFrame second = compositor.EvaluateGraphics(Seconds(3));
        Assert.That(delayResource.Version, Is.EqualTo(version),
            "The same frame with the same placement value keeps the version.");

        placementHolder.Opacity.Value = 80;
        CompositionFrame third = compositor.EvaluateGraphics(Seconds(3));
        CompositionFrame thirdInner = DrawableResource(third, drawable).Frame!.Value;

        Assert.Multiple(() =>
        {
            Assert.That(ShapeResource(thirdInner, shape).FilterEffect, Is.SameAs(delayResource));
            Assert.That(delayResource.Version, Is.GreaterThan(version),
                "A changed placement value read by the delayed child invalidates the delay.");
        });
    }

    [Test]
    public void A_continuation_inside_a_placement_group_keeps_the_sample_time_on_the_placement_clock()
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new RectShape { FilterEffect = { Value = new StandInProbeEffect() } };
        SceneInput input = AddInput(inner, "Effect", sceneHolder, nameof(RectShape.FilterEffect));
        var follower = new RectShape
        {
            FilterEffect =
            {
                Expression = new ReferenceExpression<FilterEffect?>(
                    sceneHolder.Id.Value, nameof(RectShape.FilterEffect))
            }
        };
        AddElement(inner, follower, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);

        var probe = new StandInProbeEffect();
        probe.Amount.SetKeyFrameAnimation(CreateAnimation(0, 100, 4));
        var group = new FilterEffectGroup();
        group.Children.Add(new ContinuationSamplePrefixEffect { SampleTime = Seconds(4) });
        group.Children.Add(probe);
        var placementHolder = new RectShape { FilterEffect = { Value = group } };
        var (_, drawable) = AddPlacement(outer, inner, Seconds(2), Seconds(10),
            [CreateValue(input.Id.Value, placementHolder, nameof(RectShape.FilterEffect))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(5));
        CompositionFrame innerFrame = DrawableResource(frame, drawable).Frame!.Value;
        FilterEffect.Resource groupResource = ShapeResource(innerFrame, follower).FilterEffect!;
        var bounds = new Rect(0, 0, 8, 8);
        using var program = new FilterEffectContext(bounds);
        program.Apply(groupResource);
        using var target = new CpuRenderTarget(new PixelSize(8, 8));
        target.Value.Canvas.Clear(SKColors.Red);
        using var targets = new EffectTargets { new(target, bounds) };
        using var builder = new SKImageFilterBuilder();
        using var executor = new FilterEffectExecutor(targets, builder, RenderIntent.Delivery,
            RenderRequestPurpose.Frame, null, targetDomain: bounds);
        executor.Apply(program);
        executor.Flush();

        Assert.That(probe.Seen, Is.Not.Empty);
        Assert.Multiple(() =>
        {
            Assert.That(probe.Seen.Last().Time, Is.EqualTo(Seconds(4)),
                "The continuation's requested placement time is not shifted by the group's placement offset again.");
            Assert.That(probe.Seen.Last().Amount, Is.EqualTo(50).Within(0.01),
                "The probe counts from the placed element's start 2 s.");
        });
    }

    // The rule: a callback sees the incoming instance on its own clock, so a chain gives every follower the times it
    // gives without a placement, moved to the follower's clock.
    [Test]
    public void Continuations_keep_the_clock_of_the_instance_over_chains_and_placements()
    {
        string?[] controllers = [null, "speed", "reverse", "rate"];
        int index = 0;
        foreach (var steps in Chains())
        {
            string chain = string.Join(",", steps);
            // The flat chain under every time controller, and the chain with its later owners in a group under one.
            var variants = controllers.Select(controller => (Nested: false, Controller: controller))
                .Append((Nested: true, Controller: controllers[index++ % controllers.Length]));
            foreach (var (nested, controller) in variants)
            {
                var baseline = RunContinuationChain(steps, nested, [], false, false, controller);
                if (controller is null && steps.All(step => step is ChainStep.Pass or ChainStep.Shift))
                {
                    double expected = 3 - steps.Select((step, i) => step == ChainStep.Shift ? 1d / (1 << i) : 0).Sum();
                    Assert.That(baseline.Single().Time.ToSeconds(), Is.EqualTo(expected).Within(1e-6),
                        $"{chain} nested={nested}");
                }

                for (int mask = 0; mask < 1 << steps.Length; mask++)
                    foreach (bool followerPlaced in new[] { false, true })
                    {
                        bool[] placed = Enumerable.Range(0, steps.Length).Select(i => (mask & (1 << i)) != 0).ToArray();
                        string label = $"{chain} nested={nested} controller={controller} owners={mask} "
                            + $"followerPlaced={followerPlaced}";
                        var observed = RunContinuationChain(steps, nested, placed, followerPlaced, true, controller);
                        AssertMovedBy(observed, baseline, Seconds(followerPlaced ? 2 : 0), label);
                    }
            }
        }

        static IEnumerable<ChainStep[]> Chains()
        {
            foreach (var first in Enum.GetValues<ChainStep>())
            {
                yield return [first];
                foreach (var second in Enum.GetValues<ChainStep>())
                    yield return [first, second];
            }

            for (int mask = 0; mask < 8; mask++)
                yield return Enumerable.Range(0, 3).Select(i =>
                    (mask & (1 << i)) != 0 ? ChainStep.Shift : ChainStep.Pass).ToArray();
        }
    }

    // A placement inside a placed scene gives a third clock, so the instance is converted between any two of them.
    [Test]
    public void Continuations_convert_the_instance_between_the_clocks_of_nested_placements()
    {
        ChainStep[][] chains =
        [
            [ChainStep.Shift, ChainStep.PassInstance],
            [ChainStep.Shift, ChainStep.ShiftInstance],
            [ChainStep.Shift, ChainStep.Stagger],
            [ChainStep.Stagger, ChainStep.Split],
        ];
        // An effect of the innermost scene, one the middle placement gives, and one the outer placement gives through
        // it run on clocks 0 s, 1 s and 3 s ahead of the innermost scene.
        MediaTime[] ahead = [MediaTime.Zero, Seconds(1), Seconds(3)];

        foreach (var steps in chains)
        {
            var baseline = RunContinuationChain(steps, false, [], false, false);
            for (int first = 0; first < ahead.Length; first++)
                for (int second = 0; second < ahead.Length; second++)
                    for (int follower = 0; follower < ahead.Length; follower++)
                    {
                        string label = $"{string.Join(",", steps)} owners={first},{second} follower={follower}";
                        var observed = RunNestedContinuationChain(steps, [first, second], follower);
                        AssertMovedBy(observed, baseline, ahead[follower], label);
                    }
        }
    }

    // However a resource records a custom effect, its callback sees the instance on the clock of that resource.
    [TestCase(false)]
    [TestCase(true)]
    public void Every_custom_effect_sees_the_instance_on_the_clock_of_the_resource_that_recorded_it(bool followerPlaced)
    {
        Scene inner = NewScene("inner");
        var inputHolder = new RectShape { FilterEffect = { Value = new FilterEffectGroup() } };
        SceneInput input = AddInput(inner, "Effect", inputHolder, nameof(RectShape.FilterEffect));
        var presenter = new FilterEffectPresenter
        {
            Target = { Expression = new ReferenceExpression<FilterEffect?>(inputHolder.Id.Value, nameof(RectShape.FilterEffect)) }
        };
        var owner = new ChainContinuationEffect(1);
        var probe = new EveryCallbackProbeEffect();
        var group = new FilterEffectGroup();
        group.Children.Add(followerPlaced ? owner : presenter);
        group.Children.Add(followerPlaced ? presenter : probe);
        var shape = new RectShape { FilterEffect = { Value = group } };
        AddElement(inner, shape, MediaTime.Zero, Seconds(10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner);
        var valueHolder = new RectShape { FilterEffect = { Value = followerPlaced ? probe : owner } };
        var (_, placement) = AddPlacement(outer, inner, Seconds(2), Seconds(10),
            values: [CreateValue(input.Id.Value, valueHolder, nameof(RectShape.FilterEffect))]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(5));
        CompositionFrame innerFrame = DrawableResource(frame, placement).Frame!.Value;
        // A composition-target effect runs only through the renderer.
        var domain = new Rect(0, 0, 32, 24);
        using var root = new ContainerRenderNode();
        var effectNode = new FilterEffectRenderNode(ShapeResource(innerFrame, shape).FilterEffect!);
        effectNode.AddChild(new RectangleRenderNode(domain, Brushes.Resource.Red, null));
        root.AddChild(effectNode);
        using var renderer = new RenderNodeRenderer(root, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Delivery,
            Purpose = RenderRequestPurpose.Frame,
            TargetDomain = domain,
        }, new CpuRenderTargetFactory());
        using var output = renderer.Rasterize();

        // The owner shifts 1 s back from its own time, which is 3 s in the inner scene and 5 s in the outer one.
        MediaTime sample = Seconds(followerPlaced ? 4 : 2);
        var expected = new FilterEffectInstance(0, 1, sample, Seconds(followerPlaced ? 5 : 3));
        Assert.That(probe.Seen, Is.EqualTo(
            EveryCallbackProbeEffect.Paths.Select(path => (path, sample, (FilterEffectInstance?)expected))));
    }

    // A delayed copy stays on the clock of the effect it copies, so a continuation inside it sees the times it sees in
    // the same group laid out directly in the outer scene.
    [Test]
    public void A_delayed_continuation_in_a_placed_group_matches_the_direct_group()
    {
        using var scope = Assert.EnterMultipleScope();
        foreach (bool childOnly in new[] { false, true })
            foreach (bool shiftBefore in new[] { false, true })
                foreach (ChainStep childStep in new[] { ChainStep.Pass, ChainStep.Shift })
                {
                    string label = $"childOnly={childOnly} shiftBefore={shiftBefore} childStep={childStep}";
                    Assert.That(Run(true, childOnly, shiftBefore, childStep),
                        Is.EqualTo(Run(false, childOnly, shiftBefore, childStep)), label);
                }

        // childOnly places only the effect that the delay copies, and otherwise the whole group.
        static List<(MediaTime Time, FilterEffectInstance? Instance)> Run(
            bool placed, bool childOnly, bool shiftBefore, ChainStep childStep)
        {
            var observer = new StandInProbeEffect();
            var child = new FilterEffectGroup
            {
                Children =
                {
                    new ChainContinuationEffect(childStep == ChainStep.Shift ? 0.25f : null, childStep),
                    observer
                }
            };
            var delay = new DelayAnimationEffect { Delay = { Value = 500 }, Effect = { Value = child } };
            var group = new FilterEffectGroup();
            if (shiftBefore)
                group.Children.Add(new ChainContinuationEffect(1));
            group.Children.Add(delay);
            var shape = new RectShape { FilterEffect = { Value = group } };
            Scene outer = NewScene("outer");
            SceneDrawable? placement = null;
            if (placed)
            {
                Scene inner = NewScene("inner");
                AddProject(outer, inner);
                var inputHolder = new RectShape { FilterEffect = { Value = new FilterEffectGroup() } };
                SceneInput input = AddInput(inner, "Effect", inputHolder, nameof(RectShape.FilterEffect));
                var reference = new ReferenceExpression<FilterEffect?>(inputHolder.Id.Value, nameof(RectShape.FilterEffect));
                var valueHolder = new RectShape();
                if (childOnly)
                {
                    delay.Effect.Expression = reference;
                    valueHolder.FilterEffect.Value = child;
                }
                else
                {
                    shape = new RectShape { FilterEffect = { Expression = reference } };
                    valueHolder.FilterEffect.Value = group;
                }

                AddElement(inner, shape, MediaTime.Zero, Seconds(10));
                (_, placement) = AddPlacement(outer, inner, Seconds(2), Seconds(10),
                    values: [CreateValue(input.Id.Value, valueHolder, nameof(RectShape.FilterEffect))]);
            }
            else
            {
                AddElement(outer, shape, Seconds(2), Seconds(10));
            }

            using var compositor = CreateCompositor(outer);
            CompositionFrame frame = compositor.EvaluateGraphics(Seconds(5));
            if (placement is not null)
                frame = DrawableResource(frame, placement).Frame!.Value;
            // Two targets, so that the second one is delayed.
            ExecuteFilterEffect(ShapeResource(frame, shape).FilterEffect!, targetCount: 2);
            return observer.Callbacks;
        }
    }

    [Test]
    public void Reconciling_an_unchanged_number_without_a_substitution_allocates_nothing()
    {
        var shape = new RectShape { Width = { Value = 10 } };
        using var resource = (RectShape.Resource)shape.ToResource(CompositionContext.Default);
        var context = new CompositionContext(MediaTime.Zero);
        float field = 10;

        void ReconcileNumber()
        {
            bool versionBumped = false;
            ResourceReconciler.ReconcileValue(resource, context, shape.Width, ref field, ref versionBumped);
        }

        for (int i = 0; i < 200; i++)
            ReconcileNumber();

        long before = GC.GetAllocatedBytesForCurrentThread();
        const int Iterations = 2000;
        for (int i = 0; i < Iterations; i++)
            ReconcileNumber();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That(allocated, Is.EqualTo(0),
            $"{Iterations} reconciles of an unchanged number without a substitution allocated {allocated} bytes.");
    }

    [Test]
    public void A_visualizer_of_a_placement_sound_shows_the_same_samples_as_direct()
    {
        const int SampleRate = 44100;
        const int Frames = SampleRate * 10;
        AudioTestWaves.WithTemporaryWave(SampleRate, Frames, i =>
        {
            float level = i / (float)Frames;
            return (level, level);
        }, source =>
        {
            foreach (MediaTime elementStart in new[] { MediaTime.Zero, Seconds(2) })
                foreach (MediaTime innerStart in new[] { MediaTime.Zero, Seconds(5) })
                    foreach (MediaTime offset in new[] { MediaTime.Zero, Seconds(1) })
                        foreach (string kind in new[] { "waveform", "spectrum", "spectrogram" })
                        {
                            string combination =
                                $"kind={kind} start={elementStart.ToSeconds():0}s "
                                + $"innerStart={innerStart.ToSeconds():0}s offset={offset.ToSeconds():0}s";
                            Scene inner = NewScene("inner", start: innerStart);
                            var holder = CreateAudioVisualizer(kind);
                            SceneInput input = AddInput(inner, "Source", holder, nameof(AudioVisualizerDrawable.Source));
                            AudioVisualizerDrawable placed = CreateAudioVisualizer(kind);
                            placed.Source.Expression = new ReferenceExpression<Sound?>(
                                holder.Id.Value, nameof(AudioVisualizerDrawable.Source));
                            AddElement(inner, placed, innerStart, Seconds(20));
                            Scene outer = NewScene("outer");
                            AddProject(outer, inner);

                            AudioVisualizerDrawable placementHolder = CreateAudioVisualizer(kind);
                            placementHolder.TimeRange.Value = new TimeRange(elementStart, Seconds(10));
                            placementHolder.Source.Value = new SourceSound { Source = { Value = source } };
                            SceneDrawable placementDrawable;
                            (_, placementDrawable) = AddPlacement(outer, inner, elementStart, Seconds(10),
                                offset: offset,
                                values:
                                [
                                    CreateValue(input.Id.Value, placementHolder, nameof(AudioVisualizerDrawable.Source))
                                ]);

                            AudioVisualizerDrawable direct = CreateAudioVisualizer(kind);
                            direct.Source.Value = new SourceSound { Source = { Value = source } };
                            AddElement(outer, direct, elementStart, Seconds(10));

                            using var compositor = CreateCompositor(outer);
                            CompositionFrame frame = compositor.EvaluateGraphics(elementStart + Seconds(3));
                            CompositionFrame innerFrame = DrawableResource(frame, placementDrawable).Frame!.Value;
                            var placedResource = FindResource<AudioVisualizerDrawable.Resource>(innerFrame, placed);
                            var directResource = FindResource<AudioVisualizerDrawable.Resource>(frame, direct);

                            Assert.That(placedResource.CachedSampleLength, Is.GreaterThan(0), $"{combination}: no placed samples");
                            Assert.That(directResource.CachedSampleLength, Is.GreaterThan(0), $"{combination}: no direct samples");
                            if (kind == "spectrum")
                            {
                                var placedSpectrum = (AudioSpectrumDrawable.Resource)placedResource;
                                var directSpectrum = (AudioSpectrumDrawable.Resource)directResource;
                                float[] placedBars = placedSpectrum.Bars.ToArray();
                                float[] directBars = directSpectrum.Bars.ToArray();
                                Assert.That(placedBars, Is.EqualTo(directBars).Within(0.01f),
                                    $"{combination}: spectrum bars");
                                Assert.That(placedBars.Max(), Is.GreaterThan(0.01f), $"{combination}: empty bars");
                            }
                            else
                            {
                                float placedLevel = CachedVisualizerSamples(placedResource).Average();
                                float directLevel = CachedVisualizerSamples(directResource).Average();
                                Assert.That(placedLevel, Is.EqualTo(directLevel).Within(0.005f),
                                    $"{combination}: visualizer level {placedLevel} vs direct {directLevel}");
                                Assert.That(directLevel, Is.GreaterThan(0.2f), $"{combination}: direct level is too small");
                            }
                        }
        });
    }

    [Test]
    public void A_spectrum_of_a_placement_sound_holds_peaks_like_the_direct_visualizer()
    {
        const int SampleRate = 44100;
        const int Frames = SampleRate * 10;
        AudioTestWaves.WithTemporaryWave(SampleRate, Frames, i =>
        {
            float level = 1f - i / (float)Frames;
            return (level, level);
        }, source =>
        {
            foreach (MediaTime elementStart in new[] { MediaTime.Zero, Seconds(2) })
                foreach (MediaTime innerStart in new[] { MediaTime.Zero, Seconds(5) })
                    foreach (MediaTime offset in new[] { MediaTime.Zero, Seconds(1) })
                    {
                        string combination =
                            $"start={elementStart.ToSeconds():0}s innerStart={innerStart.ToSeconds():0}s "
                            + $"offset={offset.ToSeconds():0}s";
                        Scene inner = NewScene("inner", start: innerStart);
                        var holder = CreateAudioVisualizer("spectrum");
                        SceneInput input = AddInput(inner, "Source", holder, nameof(AudioVisualizerDrawable.Source));
                        AudioVisualizerDrawable placed = CreateAudioVisualizer("spectrum");
                        placed.Source.Expression = new ReferenceExpression<Sound?>(
                            holder.Id.Value, nameof(AudioVisualizerDrawable.Source));
                        AddElement(inner, placed, innerStart, Seconds(20));
                        Scene outer = NewScene("outer");
                        AddProject(outer, inner);

                        AudioVisualizerDrawable placementHolder = CreateAudioVisualizer("spectrum");
                        placementHolder.TimeRange.Value = new TimeRange(elementStart, Seconds(10));
                        placementHolder.Source.Value = new SourceSound { Source = { Value = source } };
                        SceneDrawable placementDrawable;
                        (_, placementDrawable) = AddPlacement(outer, inner, elementStart, Seconds(10), offset: offset,
                            values:
                            [
                                CreateValue(input.Id.Value, placementHolder, nameof(AudioVisualizerDrawable.Source))
                            ]);

                        AudioVisualizerDrawable direct = CreateAudioVisualizer("spectrum");
                        direct.Source.Value = new SourceSound { Source = { Value = source } };
                        AddElement(outer, direct, elementStart, Seconds(10));

                        using var compositor = CreateCompositor(outer);
                        var frameRate = new Rational(30, 1);
                        for (int second = 1; second <= 3; second++)
                        {
                            MediaTime time = elementStart + Seconds(second);
                            CompositionFrame frame = compositor.EvaluateGraphics(time, frameRate);
                            CompositionFrame innerFrame = DrawableResource(frame, placementDrawable).Frame!.Value;
                            var placedSpectrum = (AudioSpectrumDrawable.Resource)FindResource<AudioVisualizerDrawable.Resource>(innerFrame, placed);
                            var directSpectrum = (AudioSpectrumDrawable.Resource)FindResource<AudioVisualizerDrawable.Resource>(frame, direct);
                            float[] placedBars = placedSpectrum.Bars.ToArray();
                            float[] directBars = directSpectrum.Bars.ToArray();
                            Assert.Multiple(() =>
                            {
                                Assert.That(placedBars, Is.EqualTo(directBars).Within(0.01f),
                                    $"{combination} second={second}: spectrum hold bars");
                                Assert.That(directBars.Max(), Is.GreaterThan(0.05f), $"{combination} second={second}: empty bars");
                            });
                        }
                    }
        });
    }

    [Test]
    public void A_time_controller_target_from_a_placement_matches_the_direct_layout()
    {
        MediaTime placementStart = Seconds(2);
        MediaTime frameTime = Seconds(7);
        MediaTime[] controllerStarts = [MediaTime.Zero, Seconds(3)];
        MediaTime[] placementOffsets = [MediaTime.Zero, Seconds(1)];
        float[] speeds = [100f, 200f];
        bool[] reverses = [false, true];
        float[] frameRates = [0f, 24f];
        bool[] adjusts = [false, true];

        foreach (MediaTime controllerStart in controllerStarts)
            foreach (MediaTime placementOffset in placementOffsets)
                foreach (float speed in speeds)
                    foreach (bool reverse in reverses)
                        foreach (float frameRate in frameRates)
                            foreach (bool adjust in adjusts)
                            {
                                string combination =
                                    $"start={controllerStart.ToSeconds():0}s offset={placementOffset.ToSeconds():0}s "
                                    + $"speed={speed:0} reverse={reverse} frameRate={frameRate:0} adjust={adjust}";
                                Scene inner = NewScene("inner");
                                var sceneHolder = new DrawableBrush { Drawable = { Value = new RectShape() } };
                                SceneInput input = AddInput(inner, "Target", sceneHolder, nameof(DrawableBrush.Drawable));
                                var placedController = CreateTimeController(controllerStart, speed, reverse, frameRate, adjust);
                                placedController.Target.Expression = new ReferenceExpression<Drawable?>(
                                    sceneHolder.Id.Value, nameof(DrawableBrush.Drawable));
                                Scene outer = NewScene("outer");
                                AddProject(outer, inner);

                                var placementTarget = new RectShape();
                                placementTarget.Width.SetKeyFrameAnimation(CreateAnimation(0, 200, 20));
                                var targetHolder = new DrawableBrush { Drawable = { Value = placementTarget } };
                                var (_, placement) = AddPlacement(outer, inner, placementStart, Seconds(10),
                                    offset: placementOffset,
                                    values: [CreateValue(input.Id.Value, targetHolder, nameof(DrawableBrush.Drawable))]);

                                var directTarget = new RectShape();
                                directTarget.Width.SetKeyFrameAnimation(CreateAnimation(0, 200, 20));
                                AddElement(outer, directTarget, placementStart, Seconds(10));
                                MediaTime directControllerStart = placementStart - placementOffset + controllerStart;
                                var directController = CreateTimeController(directControllerStart, speed, reverse, frameRate, adjust);
                                directController.Target.Value = directTarget;

                                MediaTime innerTime = frameTime - placementStart + placementOffset;
                                ObjectSubstitution? substitution =
                                    placement.CreateSubstitution(inner, frameTime - innerTime, null);
                                var placedContext = new CompositionContext(innerTime) { Substitution = substitution };
                                var directContext = new CompositionContext(frameTime);
                                float placedWidth = EvaluateControllerTargetWidth(placedController, placedContext);
                                float directWidth = EvaluateControllerTargetWidth(directController, directContext);

                                Assert.That(placedWidth, Is.EqualTo(directWidth).Within(0.05f),
                                    $"{combination}: placed {placedWidth} vs direct {directWidth}");
                            }
    }

    [TestCase(100f, false)]
    [TestCase(200f, false)]
    [TestCase(100f, true)]
    [TestCase(200f, true)]
    public void A_time_controller_target_from_a_placement_behind_a_motion_blur_matches_direct(float speed, bool adjust)
    {
        Scene inner = NewScene("inner");
        var sceneHolder = new DrawableBrush { Drawable = { Value = new RectShape() } };
        SceneInput input = AddInput(inner, "Target", sceneHolder, nameof(DrawableBrush.Drawable));
        var placedController = new DrawableTimeController
        {
            Target =
            {
                Expression = new ReferenceExpression<Drawable?>(
                    sceneHolder.Id.Value, nameof(DrawableBrush.Drawable))
            },
            Speed = { Value = speed },
            AdjustTimeRange = { Value = adjust },
        };
        var placedShape = new RectShape
        {
            Fill = { Value = new DrawableBrush { Drawable = { Value = placedController } } },
            FilterEffect = { Value = new MotionBlur { ShutterAngle = { Value = 360 }, Samples = { Value = 4 } } },
        };
        AddElement(inner, placedShape, Seconds(3), Seconds(10));

        var directTarget = new RectShape();
        directTarget.Opacity.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        var directScene = NewScene("direct");
        var directController = new DrawableTimeController
        {
            Target = { Value = directTarget },
            Speed = { Value = speed },
            AdjustTimeRange = { Value = adjust },
            TimeRange = { Value = new TimeRange(Seconds(5), Seconds(10)) },
        };
        var directShape = new RectShape
        {
            Fill = { Value = new DrawableBrush { Drawable = { Value = directController } } },
            FilterEffect = { Value = new MotionBlur { ShutterAngle = { Value = 360 }, Samples = { Value = 4 } } },
        };
        AddElement(directScene, directTarget, Seconds(2), Seconds(10));
        AddElement(directScene, directShape, Seconds(5), Seconds(10));

        var placementTarget = new RectShape();
        placementTarget.Opacity.SetKeyFrameAnimation(CreateAnimation(0, 100, 10));
        Scene outer = NewScene("outer");
        AddProject(outer, inner, directScene);
        var outerBrush = new DrawableBrush { Drawable = { Value = placementTarget } };
        var (_, placement) = AddPlacement(outer, inner, Seconds(2), Seconds(10),
            values: [CreateValue(input.Id.Value, outerBrush, nameof(DrawableBrush.Drawable))]);

        using var placedCompositor = CreateCompositor(outer);
        CompositionFrame placedFrame = placedCompositor.EvaluateGraphics(Seconds(7));
        CompositionFrame innerFrame = DrawableResource(placedFrame, placement).Frame!.Value;
        float placedOpacity = ControllerTargetOpacity(innerFrame, placedShape);

        using var directCompositor = CreateCompositor(directScene);
        CompositionFrame directFrame = directCompositor.EvaluateGraphics(Seconds(7));
        float directOpacity = ControllerTargetOpacity(directFrame, directShape);
        float expected = (adjust, speed) switch
        {
            (true, 100f) => 50f,
            (true, _) => 100f,
            (false, 100f) => 20f,
            _ => 40f,
        };

        Assert.Multiple(() =>
        {
            Assert.That(placedOpacity, Is.EqualTo(directOpacity).Within(0.5f),
                $"speed={speed:0} adjust={adjust}: placed {placedOpacity} vs direct {directOpacity}");
            Assert.That(directOpacity, Is.EqualTo(expected).Within(0.5f),
                $"speed={speed:0} adjust={adjust}: the direct layout draws {expected}.");
        });
    }

    private static List<(MediaTime Time, FilterEffectInstance? Instance)> RunContinuationChain(
        IReadOnlyList<ChainStep> steps, bool nested, bool[] ownersPlaced, bool followerPlaced, bool withPlacement,
        string? controller = null)
    {
        Scene inner = NewScene(withPlacement ? "inner" : "baseline");
        Scene outer = withPlacement ? NewScene("outer") : inner;
        if (withPlacement)
            AddProject(outer, inner);

        var values = new List<SceneInputValue>();
        var ownerNodes = new FilterEffect[steps.Count];
        for (int i = 0; i < steps.Count; i++)
        {
            var effect = new ChainContinuationEffect(steps[i] == ChainStep.Shift ? 1f / (1 << i) : null, steps[i]);
            if (withPlacement && i < ownersPlaced.Length && ownersPlaced[i])
            {
                var inputHolder = new RectShape { FilterEffect = { Value = new FilterEffectGroup() } };
                SceneInput input = AddInput(inner, $"Owner{i}", inputHolder, nameof(RectShape.FilterEffect));
                var valueHolder = new RectShape { FilterEffect = { Value = effect } };
                values.Add(CreateValue(input.Id.Value, valueHolder, nameof(RectShape.FilterEffect)));
                ownerNodes[i] = new FilterEffectPresenter
                {
                    Target =
                    {
                        Expression = new ReferenceExpression<FilterEffect?>(
                            inputHolder.Id.Value, nameof(RectShape.FilterEffect))
                    }
                };
            }
            else
            {
                ownerNodes[i] = effect;
            }
        }

        StandInProbeEffect observer;
        FilterEffect followerNode;
        if (withPlacement && followerPlaced)
        {
            var inputHolder = new RectShape { FilterEffect = { Value = new StandInProbeEffect() } };
            SceneInput input = AddInput(inner, "Follower", inputHolder, nameof(RectShape.FilterEffect));
            observer = new StandInProbeEffect();
            var valueHolder = new RectShape { FilterEffect = { Value = observer } };
            values.Add(CreateValue(input.Id.Value, valueHolder, nameof(RectShape.FilterEffect)));
            followerNode = new FilterEffectPresenter
            {
                Target =
                {
                    Expression = new ReferenceExpression<FilterEffect?>(
                        inputHolder.Id.Value, nameof(RectShape.FilterEffect))
                }
            };
        }
        else
        {
            observer = new StandInProbeEffect();
            followerNode = observer;
        }

        var chainGroup = new FilterEffectGroup();
        if (nested && ownerNodes.Length > 1)
        {
            chainGroup.Children.Add(ownerNodes[0]);
            var group = new FilterEffectGroup();
            for (int i = 1; i < ownerNodes.Length; i++)
                group.Children.Add(ownerNodes[i]);
            chainGroup.Children.Add(group);
        }
        else if (nested)
        {
            var group = new FilterEffectGroup();
            group.Children.Add(ownerNodes[0]);
            chainGroup.Children.Add(group);
        }
        else
        {
            foreach (FilterEffect owner in ownerNodes)
                chainGroup.Children.Add(owner);
        }
        chainGroup.Children.Add(followerNode);

        var shape = new RectShape { FilterEffect = { Value = chainGroup } };
        Element element = AddElement(inner, shape, MediaTime.Zero, Seconds(10));
        DrawableTimeController? timeController = controller switch
        {
            "speed" => new DrawableTimeController { Speed = { Value = 200 } },
            "reverse" => new DrawableTimeController { Reverse = { Value = true } },
            "rate" => new DrawableTimeController { FrameRate = { Value = 4 }, Speed = { Value = 130 } },
            _ => null,
        };
        if (timeController is not null)
            element.AddObject(timeController);

        SceneDrawable? placementDrawable = null;
        if (withPlacement)
            (_, placementDrawable) = AddPlacement(outer, inner, Seconds(2), Seconds(10), values: [.. values]);

        using var compositor = CreateCompositor(outer);
        CompositionFrame frame = compositor.EvaluateGraphics(withPlacement ? Seconds(5) : Seconds(3));
        CompositionFrame chainFrame = withPlacement
            ? DrawableResource(frame, placementDrawable!).Frame!.Value
            : frame;
        FilterEffect.Resource resource = timeController is null
            ? ShapeResource(chainFrame, shape).FilterEffect!
            : chainFrame.Objects.OfType<DrawableTimeController.Resource>().Single().Target!.FilterEffect!;
        ExecuteFilterEffect(resource);

        Assert.That(observer.Callbacks, Is.Not.Empty, "The follower ran.");
        return observer.Callbacks;
    }

    // The chain in the innermost of three scenes; level 1 gives an effect from the placement in the middle scene and
    // level 2 from the placement in the outer scene through it.
    private static List<(MediaTime Time, FilterEffectInstance? Instance)> RunNestedContinuationChain(
        IReadOnlyList<ChainStep> steps, int[] ownerLevels, int followerLevel)
    {
        Scene outer = NewScene("outer");
        Scene middle = NewScene("middle");
        Scene inner = NewScene("inner");
        AddProject(outer, middle, inner);
        var middleValues = new List<SceneInputValue>();
        var outerValues = new List<SceneInputValue>();

        FilterEffect Node(FilterEffect effect, string name, int level)
        {
            if (level == 0)
                return effect;

            var innerHolder = new RectShape { FilterEffect = { Value = new FilterEffectGroup() } };
            SceneInput innerInput = AddInput(inner, name, innerHolder, nameof(RectShape.FilterEffect));
            var valueHolder = new RectShape { FilterEffect = { Value = effect } };
            if (level == 2)
            {
                var middleHolder = new RectShape { FilterEffect = { Value = new FilterEffectGroup() } };
                SceneInput middleInput = AddInput(middle, name, middleHolder, nameof(RectShape.FilterEffect));
                outerValues.Add(CreateValue(middleInput.Id.Value, valueHolder, nameof(RectShape.FilterEffect)));
                valueHolder = new RectShape
                {
                    FilterEffect =
                    {
                        Expression = new ReferenceExpression<FilterEffect?>(
                            middleHolder.Id.Value, nameof(RectShape.FilterEffect))
                    }
                };
            }

            middleValues.Add(CreateValue(innerInput.Id.Value, valueHolder, nameof(RectShape.FilterEffect)));
            return new FilterEffectPresenter
            {
                Target =
                {
                    Expression = new ReferenceExpression<FilterEffect?>(
                        innerHolder.Id.Value, nameof(RectShape.FilterEffect))
                }
            };
        }

        var chainGroup = new FilterEffectGroup();
        for (int i = 0; i < steps.Count; i++)
        {
            var owner = new ChainContinuationEffect(steps[i] == ChainStep.Shift ? 1f / (1 << i) : null, steps[i]);
            chainGroup.Children.Add(Node(owner, $"Owner{i}", ownerLevels[i]));
        }

        var observer = new StandInProbeEffect();
        chainGroup.Children.Add(Node(observer, "Follower", followerLevel));
        var shape = new RectShape { FilterEffect = { Value = chainGroup } };
        AddElement(inner, shape, MediaTime.Zero, Seconds(10));
        var (_, middlePlacement) = AddPlacement(middle, inner, Seconds(1), Seconds(10), values: [.. middleValues]);
        var (_, outerPlacement) = AddPlacement(outer, middle, Seconds(2), Seconds(10), values: [.. outerValues]);

        using var compositor = CreateCompositor(outer);
        // 6 s here is 4 s in the middle scene and 3 s in the innermost one.
        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(6));
        CompositionFrame middleFrame = DrawableResource(frame, outerPlacement).Frame!.Value;
        CompositionFrame innerFrame = DrawableResource(middleFrame, middlePlacement).Frame!.Value;
        ExecuteFilterEffect(ShapeResource(innerFrame, shape).FilterEffect!);

        Assert.That(observer.Callbacks, Is.Not.Empty, "The follower ran.");
        return observer.Callbacks;
    }

    private static void AssertMovedBy(
        List<(MediaTime Time, FilterEffectInstance? Instance)> observed,
        List<(MediaTime Time, FilterEffectInstance? Instance)> baseline,
        MediaTime offset, string label)
    {
        Assert.That(observed.Select(x => x.Time.ToSeconds()),
            Is.EqualTo(baseline.Select(x => (x.Time + offset).ToSeconds())).Within(1e-6), label);
        Assert.That(observed.Select(x => x.Instance?.Time),
            Is.EqualTo(baseline.Select(x => x.Instance?.Time + offset)), label);
        Assert.That(observed.Select(x => x.Instance?.OriginTime),
            Is.EqualTo(baseline.Select(x => x.Instance?.OriginTime + offset)), label);
    }

    private static void ExecuteFilterEffect(FilterEffect.Resource resource, int targetCount = 1)
    {
        var bounds = new Rect(0, 0, 8, 8);
        using var program = new FilterEffectContext(bounds);
        program.Apply(resource);
        using var target = new CpuRenderTarget(new PixelSize(8, 8));
        target.Value.Canvas.Clear(SKColors.Red);
        using var targets = new EffectTargets();
        for (int i = 0; i < targetCount; i++)
            targets.Add(new EffectTarget(target, bounds));
        using var builder = new SKImageFilterBuilder();
        using var executor = new FilterEffectExecutor(targets, builder, RenderIntent.Delivery,
            RenderRequestPurpose.Frame, null, targetDomain: bounds);
        executor.Apply(program);
        executor.Flush();
    }

    private static AudioVisualizerDrawable CreateAudioVisualizer(string kind)
        => kind switch
        {
            "waveform" => new AudioWaveformDrawable
            {
                Width = { Value = 320f },
                Height = { Value = 80f },
                WindowSeconds = { Value = 0.2f },
                Fill = { Value = new SolidColorBrush(Colors.White) },
            },
            "spectrum" => new AudioSpectrumDrawable
            {
                Width = { Value = 320f },
                Height = { Value = 80f },
                FftSize = { Value = 256 },
                BarCount = { Value = 16 },
                Smoothing = { Value = 85f },
                FloorDb = { Value = -60f },
                FrequencyScale = { Value = FrequencyScale.Linear },
                Fill = { Value = new SolidColorBrush(Colors.White) },
            },
            "spectrogram" => new AudioSpectrogramDrawable
            {
                Width = { Value = 320f },
                Height = { Value = 80f },
                WindowSeconds = { Value = 0.5f },
                FftSize = { Value = 256 },
                TimeColumns = { Value = 8 },
                FrequencyScale = { Value = FrequencyScale.Linear },
                Fill = { Value = new SolidColorBrush(Colors.White) },
            },
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

    private static float[] CachedVisualizerSamples(AudioVisualizerDrawable.Resource resource)
    {
        var field = typeof(AudioVisualizerDrawable.Resource).GetField(
            "_cachedSamples", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var cache = (float[])field.GetValue(resource)!;
        return cache[..resource.CachedSampleLength];
    }

    private static DrawableTimeController CreateTimeController(
        MediaTime start, float speed, bool reverse, float frameRate, bool adjust)
        => new()
        {
            Speed = { Value = speed },
            Reverse = { Value = reverse },
            FrameRate = { Value = frameRate },
            AdjustTimeRange = { Value = adjust },
            TimeRange = { Value = new TimeRange(start, Seconds(10)) },
        };

    private static float EvaluateControllerTargetWidth(
        DrawableTimeController controller, CompositionContext context)
    {
        using var shown = (DrawableTimeController.Resource)controller.ToResource(context);
        return ((RectShape.Resource)shown.Target!).Width;
    }

    private static float ControllerTargetOpacity(CompositionFrame frame, RectShape shape)
    {
        RectShape.Resource shapeResource = ShapeResource(frame, shape);
        var blur = (MotionBlur.Resource)shapeResource.FilterEffect!;
        Assert.That(blur.TimeSamples, Is.Not.Empty, "The motion blur sampled the shape.");
        return blur.TimeSamples.Average(sample =>
        {
            var sampledShape = (RectShape.Resource)sample.Resource!;
            var brush = (DrawableBrush.Resource)sampledShape.Fill!;
            var controller = (DrawableTimeController.Resource)brush.Drawable!;
            return ((RectShape.Resource)controller.Target!).Opacity;
        });
    }

    private static T FindResource<T>(CompositionFrame frame, EngineObject original)
        where T : EngineObject.Resource
        => frame.Objects.OfType<T>()
            .Single(resource => ReferenceEquals(resource.RequireOriginal(), original));

    private static Scene NewScene(string name, MediaTime? start = null)
    {
        return new Scene(100, 100, name)
        {
            Uri = new Uri(Path.Combine(Path.GetTempPath(), $"beutl_input_value_{name}_{Guid.NewGuid():N}.scene")),
            Start = { Value = start ?? MediaTime.Zero },
            Duration = { Value = Seconds(20) },
        };
    }

    private static Project AddProject(params Scene[] scenes)
    {
        var project = new Project();
        foreach (Scene scene in scenes)
            project.Items.Add(scene);
        _ = new BeutlApplication { Projects = { project } };
        return project;
    }

    private static void AddProjectItem(Scene sibling, Scene scene)
    {
        Project project = sibling.FindHierarchicalParent<Project>() ?? AddProject(sibling);
        project.Items.Add(scene);
    }

    private static SceneInput AddInput(Scene scene, string name, EngineObject holder, params string[] propertyNames)
    {
        var input = new SceneInput { Name = { Value = name } };
        foreach (string propertyName in propertyNames)
            input.PropertyNames.Add(propertyName);
        input.Holder.Value = holder;
        scene.Inputs.Add(input);
        return input;
    }

    private static Element AddElement(Scene scene, EngineObject obj, MediaTime start, MediaTime length, int zIndex = 0)
    {
        var element = new Element
        {
            Start = { Value = start },
            Length = { Value = length },
            ZIndex = { Value = zIndex },
        };
        element.AddObject(obj);
        scene.Children.Add(element);
        return element;
    }

    private static (Element Element, SceneDrawable Drawable) AddPlacement(
        Scene outer, Scene inner, MediaTime start, MediaTime length, SceneInputValue[]? values = null,
        int zIndex = 0, MediaTime? offset = null)
    {
        var drawable = new SceneDrawable
        {
            ReferencedScene = { Expression = SceneReferenceTestHelper.Create(outer, inner) }
        };
        if (offset is { } offsetValue)
            drawable.OffsetPosition.Value = offsetValue;
        Element element = AddElement(outer, drawable, start, length, zIndex);
        foreach (SceneInputValue value in values ?? [])
            drawable.InputValues.Add(value);
        return (element, drawable);
    }

    private static SceneInputValue CreateValue(Guid inputId, EngineObject holder, params string[] propertyNames)
    {
        var value = new SceneInputValue { InputId = { Value = inputId } };
        foreach (string propertyName in propertyNames)
            value.PropertyNames.Add(propertyName);
        value.Holder.Value = holder;
        return value;
    }

    private static readonly DecoderRegistry s_audioDecoders = TestMediaHelper.CreateRegistry();

    private static SceneCompositor CreateCompositor(Scene scene)
        => new(scene, new SceneRenderServices(TestFonts.Manager, s_audioDecoders))
        {
            DisableResourceShare = true,
            ForceOriginalSource = true,
        };

    private static SceneDrawable.Resource DrawableResource(CompositionFrame frame, SceneDrawable drawable)
        => frame.Objects.OfType<SceneDrawable.Resource>()
            .Single(resource => ReferenceEquals(resource.RequireOriginal(), drawable));

    private static RectShape.Resource ShapeResource(CompositionFrame frame, RectShape shape)
        => frame.Objects.OfType<RectShape.Resource>()
            .Single(resource => ReferenceEquals(resource.RequireOriginal(), shape));

    private static float EvaluateShapeWidth(
        SceneCompositor compositor, SceneDrawable drawable, RectShape shape, MediaTime time)
    {
        CompositionFrame frame = compositor.EvaluateGraphics(time);
        return ShapeResource(DrawableResource(frame, drawable).Frame!.Value, shape).Width;
    }

    private static float EvaluateInnermostWidth(
        SceneCompositor compositor, SceneDrawable outerDrawable, SceneDrawable middleDrawable,
        RectShape innerShape, MediaTime time)
    {
        CompositionFrame outerFrame = compositor.EvaluateGraphics(time);
        CompositionFrame middleFrame = DrawableResource(outerFrame, outerDrawable).Frame!.Value;
        CompositionFrame innerFrame = DrawableResource(middleFrame, middleDrawable).Frame!.Value;
        return ShapeResource(innerFrame, innerShape).Width;
    }

    private static KeyFrameAnimation<float> CreateAnimation(float first, float last, double durationSeconds)
    {
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = first },
        });
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = Seconds(durationSeconds) },
            Value = { Value = last },
        });
        return animation;
    }

    private static KeyFrameAnimation<float> CreateKeys(params (double Seconds, float Value)[] keys)
    {
        var animation = new KeyFrameAnimation<float>();
        foreach ((double seconds, float value) in keys)
        {
            animation.KeyFrames.Add(new KeyFrame<float>
            {
                KeyTime = { Value = Seconds(seconds) },
                Value = { Value = value },
            });
        }
        return animation;
    }

    private static LinearGradientBrush CreateRuleBrush(Guid offsetHolderId)
    {
        var brush = new LinearGradientBrush();
        brush.Opacity.SetKeyFrameAnimation(CreateKeys((1, 10), (3, 50), (5, 90)));
        var stop = new GradientStop(Colors.Red, 0)
        {
            Offset = { Expression = new ReferenceExpression<float>(offsetHolderId, nameof(RectShape.Width)) }
        };
        brush.GradientStops.Add(stop);
        brush.GradientStops.Add(new GradientStop(Colors.Blue, 1));
        var transform = new TranslateTransform();
        transform.X.SetKeyFrameAnimation(CreateKeys((1, 10), (3, 50), (5, 90)));
        brush.Transform.Value = transform;
        return brush;
    }

    private static MediaTime[] KeyTimes(RectShape holder)
        => [.. holder.Width.GetKeyFrameAnimation()!.KeyFrames.Select(key => key.KeyTime.Value)];

    private static JsonObject SerializeScene(Scene scene)
        => CoreSerializer.SerializeToJsonObject(scene, new CoreSerializerOptions
        {
            Mode = CoreSerializationMode.EmbedReferencedObjects,
        });

    private static JsonObject FindDrawableJson(JsonObject sceneJson, Guid drawableId)
    {
        foreach (JsonNode? element in sceneJson["Elements"]!.AsArray())
        {
            foreach (JsonNode? obj in element!["Objects"]!.AsArray())
            {
                if (obj is JsonObject objJson && objJson["Id"]!.GetValue<string>() == drawableId.ToString())
                    return objJson;
            }
        }

        throw new AssertionException($"No drawable with Id {drawableId} in the saved scene.");
    }
}

// Reads a property each time the graph runs, as a node reads the values of its ports.
internal sealed partial class PropertyProbeNode : GraphNode
{
    public IExpressionProperty<float>? Probed { get; init; }

    public List<float> Values { get; } = [];

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            PropertyProbeNode node = RequireOriginal();
            node.Values.Add(node.Probed!.Evaluate(context));
        }
    }
}

[SuppressResourceClassGeneration]
internal sealed class StandInProbeEffect : FilterEffect
{
    public List<(MediaTime Time, FilterEffectInstance? Instance)> Callbacks { get; } = [];

    public StandInProbeEffect()
    {
        ScanProperties<StandInProbeEffect>();
    }

    public IExpressionProperty<float> Amount { get; } = Property.CreateAnimatable(0f);

    public List<(MediaTime? Time, float Amount)> Seen { get; } = [];

    public override Resource ToResource(CompositionContext context)
    {
        var resource = new Resource();
        bool versionBumped = true;
        resource.Reconcile(this, context, ref versionBumped);
        return resource;
    }

    public new sealed class Resource : FilterEffect.Resource
    {
        private float _amount;

        public override void Reconcile(EngineObject obj, CompositionContext context, ref bool versionBumped)
        {
            base.Reconcile(obj, context, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, ((StandInProbeEffect)obj).Amount,
                ref _amount, ref versionBumped);
        }

        protected override void ApplyTo(FilterEffectContext context)
        {
            var probe = (StandInProbeEffect)RequireOriginal();
            probe.Seen.Add((EvaluationContext?.Time, _amount));
            context.CustomEffect((probe, time: EvaluationContext!.Time),
                static (state, execution) => state.probe.Callbacks.Add((state.time, execution.Instance)));
        }
    }
}

[SuppressResourceClassGeneration]
internal sealed class ClockProbeEffect : FilterEffect
{
    public List<MediaTime> Seen { get; } = [];

    public override Resource ToResource(CompositionContext context)
    {
        var resource = new Resource();
        bool versionBumped = true;
        resource.Reconcile(this, context, ref versionBumped);
        return resource;
    }

    public new sealed class Resource : FilterEffect.Resource
    {
        public override void Reconcile(EngineObject obj, CompositionContext context, ref bool versionBumped)
        {
            base.Reconcile(obj, context, ref versionBumped);
            ((ClockProbeEffect)obj).Seen.Add(context.Time);
        }

        protected override void ApplyTo(FilterEffectContext context)
        {
        }
    }
}

[SuppressResourceClassGeneration]
internal sealed class StandInBrushProbeEffect : FilterEffect
{
    public StandInBrushProbeEffect()
    {
        ScanProperties<StandInBrushProbeEffect>();
    }

    public IExpressionProperty<Brush?> Brush { get; } = Property.CreateExpression<Brush?>();

    public List<(MediaTime? Time, float Opacity)> Seen { get; } = [];

    public override Resource ToResource(CompositionContext context)
    {
        var resource = new Resource();
        bool versionBumped = true;
        resource.Reconcile(this, context, ref versionBumped);
        return resource;
    }

    public new sealed class Resource : FilterEffect.Resource
    {
        private Brush.Resource? _brush;

        public override void Reconcile(EngineObject obj, CompositionContext context, ref bool versionBumped)
        {
            base.Reconcile(obj, context, ref versionBumped);
            var probe = (StandInBrushProbeEffect)obj;
            ResourceReconciler.ReconcileChild(this, context, probe.Brush, ref _brush, ref versionBumped);
            probe.Seen.Add((EvaluationContext?.Time, _brush?.Opacity ?? -1));
        }

        protected override void ApplyTo(FilterEffectContext context)
        {
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _brush?.Dispose();
                _brush = null;
            }

            base.Dispose(disposing);
        }
    }
}

[SuppressResourceClassGeneration]
internal sealed class ContinuationSamplePrefixEffect : FilterEffect
{
    public MediaTime SampleTime { get; set; }

    public override Resource ToResource(CompositionContext context)
    {
        var resource = new Resource();
        bool versionBumped = true;
        resource.Reconcile(this, context, ref versionBumped);
        return resource;
    }

    public new sealed class Resource : FilterEffect.Resource
    {
        public override bool ControlsContinuation => true;

        protected override void ApplyTo(FilterEffectContext context)
        {
            MediaTime sampleTime = ((ContinuationSamplePrefixEffect)RequireOriginal()).SampleTime;
            context.ContinuationEffect(sampleTime, static (time, execution, continuation) =>
                continuation.ApplyTo(execution.Targets,
                    new FilterEffectInstance(0, 1, time, time)));
        }
    }
}

internal enum ChainStep { Pass, Shift, PassInstance, ShiftInstance, Split, Stagger, OriginOnly }

[SuppressResourceClassGeneration]
internal sealed class ChainContinuationEffect(float? shiftSeconds, ChainStep step = ChainStep.Shift) : FilterEffect
{
    private readonly ChainStep _step = step;
    public float? ShiftSeconds { get; } = shiftSeconds;

    public override Resource ToResource(CompositionContext context)
    {
        var resource = new Resource();
        bool versionBumped = true;
        resource.Reconcile(this, context, ref versionBumped);
        return resource;
    }

    public new sealed class Resource : FilterEffect.Resource
    {
        private MediaTime _time;

        public override bool ControlsContinuation => true;

        public override void Reconcile(EngineObject obj, CompositionContext context, ref bool versionBumped)
        {
            base.Reconcile(obj, context, ref versionBumped);
            _time = context.Time;
        }

        protected override void ApplyTo(FilterEffectContext context)
        {
            var effect = (ChainContinuationEffect)RequireOriginal();
            context.ContinuationEffect((time: _time, shift: effect.ShiftSeconds, step: effect._step),
                static (state, execution, continuation) =>
                {
                    var incoming = execution.Instance;
                    MediaTime clock = incoming?.Time ?? state.time;
                    switch (state.step)
                    {
                        case ChainStep.PassInstance:
                            continuation.ApplyTo(execution.Targets, incoming);
                            return;
                        case ChainStep.ShiftInstance:
                            continuation.ApplyTo(execution.Targets, new FilterEffectInstance(0, 1,
                                clock - MediaTime.FromSeconds(1), incoming?.OriginTime ?? clock));
                            return;
                        case ChainStep.Split:
                        case ChainStep.Stagger:
                            for (int i = 0; i < 2; i++)
                            {
                                MediaTime? sample = state.step == ChainStep.Split
                                    ? incoming?.Time : clock - MediaTime.FromSeconds(0.25 * i);
                                continuation.ApplyTo(execution.Targets,
                                    new FilterEffectInstance(i, 2, sample, incoming?.OriginTime));
                            }
                            return;
                        case ChainStep.OriginOnly:
                            continuation.ApplyTo(execution.Targets, new FilterEffectInstance(0, 1,
                                originTime: incoming?.OriginTime ?? state.time));
                            return;
                    }

                    if (state.shift is null)
                    {
                        continuation.ApplyTo(execution.Targets);
                        return;
                    }

                    FilterEffectInstance template = execution.Instance
                        ?? new FilterEffectInstance(0, 1, state.time, state.time);
                    MediaTime time = state.time - MediaTime.FromSeconds(state.shift.Value);
                    continuation.ApplyTo(execution.Targets,
                        new FilterEffectInstance(template.Index, template.Count, time, template.OriginTime ?? state.time));
                });
        }
    }
}

// Records a custom effect in every way a resource can and notes the instance each callback is handed.
[SuppressResourceClassGeneration]
internal sealed class EveryCallbackProbeEffect : FilterEffect
{
    public static readonly string[] Paths =
    [
        "custom", "custom with bounds", "keeping placement", "keeping placement with bounds", "sampling bounds",
        "composition target", "continuation",
    ];

    public List<(string Path, MediaTime Time, FilterEffectInstance? Instance)> Seen { get; } = [];

    public override Resource ToResource(CompositionContext context)
    {
        var resource = new Resource();
        bool versionBumped = true;
        resource.Reconcile(this, context, ref versionBumped);
        return resource;
    }

    public new sealed class Resource : FilterEffect.Resource
    {
        private MediaTime _time;

        public override bool ControlsContinuation => true;

        public override bool MayAccessTarget => true;

        public override void Reconcile(EngineObject obj, CompositionContext context, ref bool versionBumped)
        {
            base.Reconcile(obj, context, ref versionBumped);
            _time = context.Time;
        }

        protected override void ApplyTo(FilterEffectContext context)
        {
            var probe = (EveryCallbackProbeEffect)RequireOriginal();
            (EveryCallbackProbeEffect Probe, string Path, MediaTime Time) Data(int path) => (probe, Paths[path], _time);
            static void Record(
                (EveryCallbackProbeEffect Probe, string Path, MediaTime Time) data, CustomFilterEffectContext execution)
                => data.Probe.Seen.Add((data.Path, data.Time, execution.Instance));

            context.CustomEffect(Data(0), Record);
            context.CustomEffect(Data(1), Record, static (_, bounds) => bounds);
            context.CustomEffectKeepingPlacement(Data(2), Record);
            context.CustomEffectKeepingPlacement(Data(3), Record, static (_, bounds) => bounds);
            context.CustomEffectWithSamplingBounds(Data(4), Record, static (_, bounds) => bounds);
            context.TargetEffect(Data(5), static (data, execution, _) => Record(data, execution));
            context.ContinuationEffect(Data(6), static (data, execution, continuation) =>
            {
                Record(data, execution);
                continuation.ApplyTo(execution.Targets);
            });
        }
    }
}
