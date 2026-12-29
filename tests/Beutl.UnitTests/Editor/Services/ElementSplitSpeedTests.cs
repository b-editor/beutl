using Beutl;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Particles;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Audio;
using Beutl.UnitTests.Engine.Graphics;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public sealed class ElementSplitSpeedTests
{
    private readonly DecoderRegistry _decoders = TestMediaHelper.CreateRegistry();

    private SceneHistoryHarness _harness = null!;
    private ElementStructureService _service = null!;

    [SetUp]
    public void SetUp()
    {
        _harness = new SceneHistoryHarness("beutl_split_speed", start: MediaTime.Zero,
            duration: MediaTime.FromSeconds(60));
        _service = new ElementStructureService(_harness.History, new Beutl.Configuration.EditorConfig(), decoders: _decoders);
    }

    [TearDown]
    public void TearDown() => _harness.Dispose();

    private Element AddElement(MediaTime start, MediaTime length, params EngineObject[] objects)
    {
        Element element = _harness.AddElement(start, length);
        foreach (EngineObject obj in objects)
            element.AddObject(obj);
        return element;
    }

    [Test]
    public void SplitPlayback_ThreeDimensions([Range(0, 5)] int layout, [Values] bool batch)
    {
        PutSceneInAProject();
        var start = MediaTime.FromSeconds(5);
        var video = CreateGroupedVideo(125, 0.25);
        var card = new DrawableObject3D();
        if (layout != 5) card.Children.Add(layout == 1 ? new DrawableGroup { Children = { video } } : video);
        var scene = new Scene3D();
        if (layout == 2) scene.Objects.Add(new Group3D { Children = { card } });
        else if (layout == 3)
        {
            card.Children.Clear();
            scene.Objects.Add(new Extrusion3D { Children = { video } });
        }
        else if (layout < 4) scene.Objects.Add(card);
        Element element = AddElement(start, MediaTime.FromSeconds(4), layout switch
        {
            4 => [card, scene],
            5 => [video, card, scene],
            _ => [scene]
        });
        _harness.History.Commit("Setup");
        var times = FramesFrom(start, 0, 120, new Rational(30));
        var before = VideoPositions(times);
        string savedBefore = SavedElements();
        var cut = MediaTime.FromSeconds(6);
        if (batch)
            new SilenceSplitService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders)
                .Apply(_harness.Scene, element, [new TimeRange(cut, MediaTime.FromSeconds(1))], SilenceSplitMode.SplitOnly, false);
        else
        {
            _service.Split(_harness.Scene, [element], cut);
            _service.Split(_harness.Scene, [Back()], MediaTime.FromSeconds(7));
        }
        var cutPositions = VideoPositions(times);
        string savedCut = SavedElements();
        Assert.Multiple(() =>
        {
            Assert.That(_harness.Scene.Children.Count, Is.EqualTo(3));
            Assert.That(cutPositions, Is.EqualTo(before));
        });

        int steps = batch ? 1 : 2;
        for (int i = 0; i < steps; i++) _harness.History.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(SavedElements(), Is.EqualTo(savedBefore));
            Assert.That(VideoPositions(times), Is.EqualTo(before));
        });

        for (int i = 0; i < steps; i++) _harness.History.Redo();
        Assert.Multiple(() =>
        {
            Assert.That(SavedElements(), Is.EqualTo(savedCut));
            Assert.That(VideoPositions(times), Is.EqualTo(cutPositions));
        });
    }

    // Every frame, and whether the scene shows anything, stays the uncut element's for scenes in 3D containers.
    // A card given through the flow is left out under the frame rate controller because it shows nothing even
    // before the cut, as on main; #6447, #6320 and #6352 also keep their under-controller differences on main,
    // so those cases are not required here.
    [Test]
    public void SplitPlayback_ThreeDimensionScenes()
    {
        var rate = new Rational(30);
        var start = MediaTime.FromSeconds(5);
        MediaTime F(int frames) => MediaTime.FromFrames(frames, rate);
        string[] layouts =
        [
            "card", "card with group", "card with decorator", "card with brush",
            "Group3D", "Group3D in Group3D", "Extrusion3D", "card through flow", "3D scene in card"
        ];
        int[] offsets = [-31, -40, 0, 20];
        int[] innerStarts = [0, 15];
        (string Name, Action<Element, SceneDrawable, EngineObject[]> Apply)[] retimes =
        [
            ("4fps controller", (element, _, _) =>
                element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } })),
            ("SteppedMotion on scene", (_, scene, _) =>
                scene.FilterEffect.Value = new SteppedMotion { FrameRate = { Value = 4f } }),
            ("SteppedMotion on Scene3D", (_, _, objects) =>
                objects.OfType<Scene3D>().Last().FilterEffect.Value = new SteppedMotion { FrameRate = { Value = 4f } }),
        ];
        (string Name, Action<Scene, Element, MediaTime, MediaTime> Cut)[] cuts =
        [
            ("one cut", (scene, element, cut, _) => _service.Split(scene, [element], cut)),
            ("two cuts", (scene, element, cut, second) =>
            {
                _service.Split(scene, [element], cut);
                _service.Split(scene, [Back()], second);
            }),
            ("batch silence split", (scene, element, cut, second) =>
                new SilenceSplitService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders)
                    .Apply(scene, element, [new TimeRange(cut, second - cut)], SilenceSplitMode.SplitOnly, false)),
        ];

        static SceneDrawable.Resource FindScene(CompositionFrame frame)
        {
            foreach (Drawable.Resource root in frame.Objects.OfType<Drawable.Resource>())
                foreach (EngineObject.Resource resource in Descendants(root))
                    if (resource is SceneDrawable.Resource scene)
                        return scene;
            throw new InvalidOperationException("The frame shows no SceneDrawable.");
        }

        Assert.Multiple(() =>
        {
            for (int layoutIndex = 0; layoutIndex < layouts.Length; layoutIndex++)
            {
                string layout = layouts[layoutIndex];
                int layoutGroup = layoutIndex / 3;
                for (int variant = 0; variant < 3; variant++)
                {
                    int positiveVariant = (4 - layoutIndex % 3) % 3;
                    int offset = variant == positiveVariant
                        ? offsets[2 + (layoutIndex % 2)]
                        : offsets[(layoutIndex + (variant < positiveVariant ? variant : variant - 1)) % 2];
                    int retimeIndex = (layoutIndex + variant) % retimes.Length;
                    // A card given through the flow is left out under the frame rate controller.
                    if (layout == "card through flow" && retimes[retimeIndex].Name == "4fps controller")
                        retimeIndex = 1 + ((layoutIndex + variant) & 1);
                    int cutIndex = (layoutGroup + variant) % cuts.Length;
                    int innerStart = innerStarts[(layoutIndex + variant) & 1];
                    string label = $"{layout}, offset {offset} frames, {retimes[retimeIndex].Name}, " +
                                   $"{cuts[cutIndex].Name}, inner starts at frame {innerStart}";

                    var outerHarness = _harness;
                    var outerService = _service;
                    _harness = new SceneHistoryHarness("beutl_split_speed_3d_scene", start: MediaTime.Zero,
                        duration: MediaTime.FromSeconds(60));
                    _service = new ElementStructureService(_harness.History, new Beutl.Configuration.EditorConfig(),
                        decoders: _decoders);
                    try
                    {
                        PutSceneInAProject();
                        Scene inner = CreateInnerScene(MediaTime.Zero, F(innerStart));
                        var scene = new SceneDrawable { OffsetPosition = { Value = F(offset) } };
                        scene.ReferencedScene.Expression = SceneReferenceTestHelper.Create(_harness.Scene, inner);
                        EngineObject[] objects = ArrangeSceneInThreeDimensions(layout, scene);
                        Element element = AddElement(start, MediaTime.FromFrames(120, rate), objects);
                        retimes[retimeIndex].Apply(element, scene, objects);
                        MediaTime[] times = FramesFrom(start, 0, 120, rate);
                        var uncut = ReadSceneFrames(times, FindScene);

                        cuts[cutIndex].Cut(_harness.Scene, element, start + F(31), start + F(62));
                        var after = ReadSceneFrames(times, FindScene);
                        Assert.That(_harness.Scene.Children,
                            Has.Count.EqualTo(cuts[cutIndex].Name == "one cut" ? 2 : 3), label);
                        Assert.That(uncut.Drawn.Any(static drawn => drawn), Is.True, label);
                        Assert.That(after.Starts, Is.EqualTo(uncut.Starts).Within(1e-6), label);
                        Assert.That(after.Drawn, Is.EqualTo(uncut.Drawn), label);
                    }
                    finally
                    {
                        _harness.Dispose();
                        _harness = outerHarness;
                        _service = outerService;
                    }
                }
            }
        });
    }

    [Test]
    public void SplitPlayback_AnchoredCardKeepsItsSubtree()
    {
        var moving = new RectShape { FilterEffect = { Value = new SteppedMotion() } };
        var fixedVideo = CreateGroupedVideo(offset: 1);
        fixedVideo.FilterEffect.Value = new SteppedMotion();
        var anchored = new DrawableObject3D { Children = { fixedVideo } };
        var scene = new Scene3D { Objects = { new DrawableObject3D { Children = { moving } }, anchored } };
        Element element = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(4), scene);
        anchored.IsTimeAnchor.Value = true;
        anchored.TimeRange.Value = TimeRange.FromSeconds(2, 9);
        new CutDetectionService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders)
            .ApplySplit(_harness.Scene, element, [MediaTime.FromSeconds(6), MediaTime.FromSeconds(7)], false);
        var back = BackObject<Scene3D>(Back());
        var first = ((DrawableObject3D)back.Objects[0]).Children[0];
        var second = (SourceVideo)((DrawableObject3D)back.Objects[1]).Children[0];
        Assert.That(((SteppedMotion)first.FilterEffect.Value!).GridOffset.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        Assert.That(second.Start, Is.EqualTo(fixedVideo.Start));
        Assert.That(second.OffsetPosition.Value, Is.EqualTo(fixedVideo.OffsetPosition.Value));
        Assert.That(((SteppedMotion)second.FilterEffect.Value!).GridOffset.Value, Is.EqualTo(MediaTime.Zero));
    }

    private static T BackObject<T>(Element back) where T : class
        => back.Objects.OfType<T>().Single();

    private string SavedElements()
        => string.Join("\n", _harness.Scene.Children
            .OrderBy(element => element.Start.Value)
            .Select(element => CoreSerializer.SerializeToJsonObject(element).ToString()));

    private static EngineObject[] ArrangeSceneInThreeDimensions(string layout, SceneDrawable scene)
    {
        static DrawableObject3D Card(Drawable child) => new() { Children = { child } };
        static Scene3D In(Object3D child) => new() { Objects = { child } };

        return layout switch
        {
            "card" => [In(Card(scene))],
            "card with group" => [In(Card(new DrawableGroup { Children = { scene } }))],
            "card with decorator" => [In(Card(new DrawableDecorator { Children = { scene } }))],
            "card with brush" => [In(Card(new RectShape { Fill = { Value = new DrawableBrush(scene) } }))],
            "Group3D" => [In(new Group3D { Children = { Card(scene) } })],
            "Group3D in Group3D" => [In(new Group3D { Children = { new Group3D { Children = { Card(scene) } } } })],
            "Extrusion3D" => [In(new Extrusion3D { Children = { scene } })],
            "card through flow" => [Card(scene), new Scene3D()],
            "3D scene in card" => [In(Card(new Scene3D { Objects = { Card(scene) } }))],
            _ => throw new ArgumentException($"Unknown layout {layout}.", nameof(layout)),
        };
    }

    [TestCase(200f, 2.0)]
    [TestCase(50f, 0.5)]
    [TestCase(100f, 1.0)]
    [TestCase(0f, 0.0)]
    public void Split_ConstantSpeedSound_AdvancesTheBackOffsetByTheSourceIntegral(float speed, double expected)
    {
        var sound = new SourceSound { Speed = { Value = speed } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2), sound);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.Multiple(() =>
        {
            Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(BackObject<SourceSound>(back).OffsetPosition.Value,
                Is.EqualTo(MediaTime.FromSeconds(expected)));
        });
    }

    [TestCase(200f, 2.0)]
    [TestCase(50f, 0.5)]
    [TestCase(0f, 0.0)]
    public void Split_ConstantSpeedVideo_AdvancesTheBackOffsetByTheSourceIntegral(float speed, double expected)
    {
        var video = new SourceVideo { Speed = { Value = speed } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2), video);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.That(BackObject<SourceVideo>(back).OffsetPosition.Value,
            Is.EqualTo(MediaTime.FromSeconds(expected)));
    }

    [Test]
    public void Split_UsesTheForwardDurationFromTheElementStart()
    {
        var sound = new SourceSound { Speed = { Value = 200f } };
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), sound);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(2));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.That(BackObject<SourceSound>(back).OffsetPosition.Value,
            Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    [Test]
    public void Split_AddsTheIntegralToAnExistingOffset()
    {
        var sound = new SourceSound
        {
            Speed = { Value = 200f },
            OffsetPosition = { Value = MediaTime.FromSeconds(3) },
        };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2), sound);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.That(BackObject<SourceSound>(back).OffsetPosition.Value,
            Is.EqualTo(MediaTime.FromSeconds(5)));
    }

    [TestCase(nameof(SourceVideo), false, 1.05d)]
    [TestCase(nameof(SourceVideo), true, 1.55d)]
    [TestCase(nameof(SourceSound), false, 1.05d)]
    [TestCase(nameof(SourceSound), true, 1.55d)]
    public void Split_AnimatedSpeed_IntegratesFromTheOriginalElementStart(
        string mediaType, bool useGlobalClock, double expected)
    {
        EngineObject media = mediaType == nameof(SourceVideo) ? new SourceVideo() : new SourceSound();
        IProperty<float> speed = media switch
        {
            SourceVideo video => video.Speed,
            SourceSound sound => sound.Speed,
            _ => throw new ArgumentOutOfRangeException(nameof(mediaType)),
        };
        Element element = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2), media);
        speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(useGlobalClock));

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(6));

        Element back = _harness.Scene.Children.Single(child => child != element);
        MediaTime offset = mediaType == nameof(SourceVideo)
            ? BackObject<SourceVideo>(back).OffsetPosition.Value
            : BackObject<SourceSound>(back).OffsetPosition.Value;
        Assert.That(offset.ToSeconds(), Is.EqualTo(expected).Within(0.005));
    }

    [Test]
    public void Split_SourceUnderATimeController_UsesTheControllerMapping()
    {
        var video = new SourceVideo();
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2), video);
        element.Objects.Add(new DrawableTimeController { Speed = { Value = 200f } });

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.That(BackObject<SourceVideo>(back).OffsetPosition.Value,
            Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    [TestCase(100f, 0.0)]
    [TestCase(0f, 1.0)]
    public void Split_ReverseController_CompensatesForTheBackDuration(float speed, double expectedOffset)
    {
        var video = new SourceVideo();
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        element.Objects.Add(new DrawableTimeController
        {
            Speed = { Value = speed },
            Reverse = { Value = true },
        });

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        SourceVideo backVideo = BackObject<SourceVideo>(back);
        using var resource = (SourceVideo.Resource)backVideo.ToResource(
            new CompositionContext(back.Range.Start + MediaTime.FromSeconds(3)) { Decoders = _decoders, Fonts = TestFonts.Manager });
        Assert.Multiple(() =>
        {
            Assert.That(backVideo.OffsetPosition.Value.ToSeconds(),
                Is.EqualTo(expectedOffset).Within(0.005));
            Assert.That((resource.RequestedPosition + resource.OffsetPosition).ToSeconds(),
                Is.EqualTo(3 + expectedOffset).Within(0.005));
        });
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void Split_SceneDrawable_PreservesExistingOffsetUnderATimeController(bool batch, bool referenceExpression)
    {
        var drawable = new SceneDrawable { OffsetPosition = { Value = MediaTime.FromSeconds(1) } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), drawable);
        if (referenceExpression)
            drawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(_harness.Scene, new Scene());
        element.Objects.Add(new DrawableTimeController { Speed = { Value = 200f } });

        if (batch)
            new SilenceSplitService(_harness.History, new Beutl.Configuration.EditorConfig(), decoders: _decoders).Apply(_harness.Scene, element,
                [new TimeRange(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1))], SilenceSplitMode.DeleteSilence, false);
        else
            _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(2));

        Element back = _harness.Scene.Children.Single(child => child != element);
        var copied = BackObject<SceneDrawable>(back);
        Assert.That(copied.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
        ObjectRegenerator.Regenerate(back, out Element roundTrip);
        Assert.That(BackObject<SceneDrawable>(roundTrip).OffsetPosition.Value, Is.EqualTo(copied.OffsetPosition.Value));
        Assert.That(drawable.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
    }

    // The editor stores a scene reference as an expression, which must not drop the speed from the cut (#3642).
    [TestCase(false, 200f, 2.0)]
    [TestCase(false, 50f, 0.5)]
    [TestCase(true, 200f, 2.0)]
    public void Split_SceneSoundReferencingAScene_AdvancesTheBackOffsetByTheSourceIntegral(
        bool batch, float speed, double expected)
    {
        var sound = new SceneSound { Speed = { Value = speed } };
        sound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(_harness.Scene, new Scene());
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2), sound);

        if (batch)
            new SilenceSplitService(_harness.History, new Beutl.Configuration.EditorConfig(), decoders: _decoders).Apply(_harness.Scene, element,
                [new TimeRange(MediaTime.FromSeconds(0.5), MediaTime.FromSeconds(0.5))], SilenceSplitMode.DeleteSilence, false);
        else
            _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.Multiple(() =>
        {
            Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(BackObject<SceneSound>(back).OffsetPosition.Value,
                Is.EqualTo(MediaTime.FromSeconds(expected)));
        });
    }

    // A source type needs nothing but the contract for its cut to follow its speed.
    [Test]
    public void Split_ASourceImplementingOnlyTheContract_AdvancesTheBackOffsetByTheSourceIntegral()
    {
        var sound = new ContractOnlySound { Speed = { Value = 200f } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2), sound);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.That(BackObject<ContractOnlySound>(back).OffsetPosition.Value,
            Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    [Test]
    public void Split_LoopingVideo_KeepsTheWrappedSourcePosition()
    {
        var video = new SourceVideo
        {
            Source = { Value = TrimTestMedia.CreateVideoSource(2) },
            IsLoop = { Value = true },
            Speed = { Value = 300f },
        };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2), video);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        SourceVideo backVideo = BackObject<SourceVideo>(back);
        using var resource = (SourceVideo.Resource)backVideo.ToResource(
            new CompositionContext(back.Range.Start) { Decoders = _decoders, Fonts = TestFonts.Manager });
        Assert.Multiple(() =>
        {
            Assert.That(backVideo.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(resource.RequestedPosition + resource.OffsetPosition,
                Is.EqualTo(MediaTime.FromSeconds(1)));
        });
    }

    // The back half's offset can pass one cycle of the source. The loop reads it wrapped, so playback continues at the cut.
    [Test]
    public void Split_LoopingVideoWithAnOffset_ContinuesFromTheCut()
    {
        var video = new SourceVideo
        {
            Source = { Value = TrimTestMedia.CreateVideoSource(2) },
            IsLoop = { Value = true },
            Speed = { Value = 300f },
            OffsetPosition = { Value = MediaTime.FromSeconds(1.5) },
        };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2), video);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        SourceVideo backVideo = BackObject<SourceVideo>(back);
        using var resource = (SourceVideo.Resource)backVideo.ToResource(
            new CompositionContext(back.Range.Start) { Decoders = _decoders, Fonts = TestFonts.Manager });
        Assert.Multiple(() =>
        {
            Assert.That(backVideo.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
            Assert.That(resource.RequestedPosition + resource.OffsetPosition,
                Is.EqualTo(MediaTime.FromSeconds(0.5)));
        });
    }

    [Test]
    public void Split_AnimatedSpeedUnderAController_MatchesPlaybackAfterTheCut()
    {
        var video = new SourceVideo();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = 100 },
            Easing = { Value = new LinearEasing() },
        });
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(4) },
            Value = { Value = 140 },
            Easing = { Value = new LinearEasing() },
        });
        video.Speed.SetKeyFrameAnimation(animation);
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        element.Objects.Add(new DrawableTimeController { Speed = { Value = 200f } });

        using var original = (SourceVideo.Resource)video.ToResource(
            new CompositionContext(MediaTime.FromSeconds(3)) { Decoders = _decoders, Fonts = TestFonts.Manager });
        MediaTime before = original.RequestedPosition + original.OffsetPosition;

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        SourceVideo backVideo = BackObject<SourceVideo>(back);
        using var after = (SourceVideo.Resource)backVideo.ToResource(
            new CompositionContext(back.Range.Start + MediaTime.FromSeconds(1)) { Decoders = _decoders, Fonts = TestFonts.Manager });

        Assert.That((after.RequestedPosition + after.OffsetPosition).ToSeconds(),
            Is.EqualTo(before.ToSeconds()).Within(0.01));
    }

    [Test]
    public void Split_BrushVideoContinues()
    {
        PutSceneInAProject();
        var video = new SourceVideo();
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), new RectShape { Fill = { Value = new DrawableBrush(video) } });
        var cut = MediaTime.FromSeconds(1);
        var before = PlaybackPosition(video, cut);
        Assert.That(before, Is.EqualTo(cut));
        _service.Split(_harness.Scene, [element], cut);
        var shape = BackObject<RectShape>(_harness.Scene.Children.Single(child => child != element));
        var copy = (SourceVideo)((DrawableBrush)shape.Fill.Value!).Drawable.Value!;
        Assert.That(PlaybackPosition(copy, cut), Is.EqualTo(before));
    }

    private static Drawable Paint(string layout, Drawable media)
    {
        var brush = new DrawableBrush(layout == "inner group" ? new DrawableGroup { Children = { media } } : media);
        Pen Outline() => new() { Brush = { Value = brush } };
        RectShape Filled() => new() { Fill = { Value = brush } };
        return layout switch
        {
            "fill" => Filled(),
            "text" => new TextBlock { Fill = { Value = brush } },
            "pen" => new RectShape { Pen = { Value = Outline() } },
            "text pen" => new TextBlock { Pen = { Value = Outline() } },
            "inner group" => Filled(),
            "group" => new DrawableGroup { Children = { Filled() } },
            "decorator" => new DrawableDecorator { Children = { Filled() } },
            "nested" => new RectShape { Fill = { Value = new DrawableBrush(Filled()) } },
            "waveform" => new AudioWaveformDrawable { Fill = { Value = brush } },
            "blend" => new RectShape { FilterEffect = { Value = new BlendEffect { Brush = { Value = brush } } } },
            "shadow" => new RectShape { FilterEffect = { Value = new FlatShadow { Brush = { Value = brush } } } },
            "map" => new RectShape { FilterEffect = { Value = new DisplacementMapEffect { DisplacementMap = { Value = brush } } } },
            "stroke" => new RectShape
            {
                FilterEffect = { Value = new FilterEffectGroup
                { Children = { new StrokeEffect { Pen = { Value = Outline() } } } } }
            },
            _ => throw new ArgumentException(layout)
        };
    }

    private static SourceVideo BrushVideo(Element element)
        => ChildObjects.Walk(element).OfType<SourceVideo>().Single();

    [TestCase("fill")]
    [TestCase("text")]
    [TestCase("pen")]
    [TestCase("text pen")]
    [TestCase("inner group")]
    [TestCase("group")]
    [TestCase("decorator")]
    [TestCase("nested")]
    [TestCase("waveform")]
    [TestCase("blend")]
    [TestCase("shadow")]
    [TestCase("map")]
    [TestCase("stroke")]
    public void BrushEdits_PreserveSampledFramesAcrossLayouts(string layout)
    {
        PutSceneInAProject();
        var rate = new Rational(8);
        var source = TrimTestMedia.CreateVideoSource(12);
        for (int i = 0; i < 3; i++)
        {
            var start = MediaTime.FromSeconds(i % 2 * 2);
            float speed = new[] { 100f, 50f, 200f }[i];
            var offset = MediaTime.FromSeconds(i % 2 * 0.5);
            var video = new SourceVideo
            {
                Source = { Value = source },
                Speed = { Value = speed },
                IsLoop = { Value = i == 1 },
                OffsetPosition = { Value = offset }
            };
            var element = AddElement(start, MediaTime.FromSeconds(2), Paint(layout, video));
            element.IsEnabled.Value = i != 1;
            _harness.History.Commit();
            int cut = new[] { 1, 15, 8 }[i];
            string label = $"{layout}, {start}, {speed}%, {offset}, loop={video.IsLoop.Value}, cut={cut}";
            var times = FramesFrom(start, 0, 16, rate);
            var before = times.Select(t => PlaybackPosition(video, t)).ToArray();
            _service.Split(_harness.Scene, [element], times[cut]);
            var back = _harness.Scene.Children.Single(e => e != element);
            var copy = BrushVideo(back);
            Assert.That(times.Skip(cut).Select(t => PlaybackPosition(copy, t)), Is.EqualTo(before.Skip(cut)), label);
            _harness.History.Undo();
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(offset), label);
            _harness.History.Redo();
            back = _harness.Scene.Children.Single(e => e != element);
            var resize = new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders);
            int move = cut == 15 ? -1 : 1;
            Assert.That(resize.Roll(_harness.Scene, [new(element, back)], MediaTime.FromFrames(move, rate)), Is.True, label);
            copy = BrushVideo(back);
            Assert.That(times.Skip(cut + move).Select(t => PlaybackPosition(copy, t)), Is.EqualTo(before.Skip(cut + move)), label);
            _harness.History.Undo();
            _harness.History.Undo();
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(offset), label);

            var direct = new SourceVideo
            {
                Source = { Value = source },
                Speed = { Value = speed },
                IsLoop = { Value = video.IsLoop.Value },
                OffsetPosition = { Value = offset }
            };
            element.AddObject(direct);
            _harness.History.Commit();
            var slip = new ElementSlipService(_harness.History, decoders: _decoders);
            Assert.That(slip.Slip(_harness.Scene, [element], MediaTime.FromSeconds(0.5)), Is.True, label);
            Assert.That(times.Select(t => PlaybackPosition(video, t)), Is.EqualTo(times.Select(t => PlaybackPosition(direct, t))), label);
            _harness.History.Undo();
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(offset), label);
            Assert.That(direct.OffsetPosition.Value, Is.EqualTo(offset), label);
            _harness.Scene.Children.Remove(element);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void BrushSlip_ClampsAndRestoresBothStreams(bool direct)
    {
        PutSceneInAProject();
        var video = TrimTestMedia.CreateVideo(5);
        Drawable host = direct ? TrimTestMedia.CreateVideo(8) : new RectShape();
        host.FilterEffect.Value = new BlendEffect { Brush = { Value = new DrawableBrush(video) } };
        var element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), host);
        _harness.History.Commit();
        var slip = new ElementSlipService(_harness.History, decoders: _decoders);
        Assert.That(SlippableMedia.HasOriginalDuration(element, _decoders), Is.EqualTo(direct));
        Assert.That(SlippableMedia.GetOriginalDuration(element, _decoders),
            Is.EqualTo(direct ? MediaTime.FromSeconds(8) : null));
        Assert.That(slip.Slip(_harness.Scene, [element], MediaTime.FromSeconds(3)), Is.True);
        foreach (var stream in ElementStructureService.OwnedSplittables(element).OfType<SourceVideo>())
            Assert.That(PlaybackPosition(stream, MediaTime.Zero), Is.EqualTo(MediaTime.FromSeconds(1)));
        _harness.History.Undo();
        Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
        _harness.History.Redo();
        Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        _harness.History.Undo();
        var config = new Beutl.Configuration.EditorConfig { ClampResizeToOriginalLength = { Value = true } };
        new ElementResizeService(_harness.History, config, _decoders).Resize(_harness.Scene,
            [new(element, MediaTime.Zero, MediaTime.FromSeconds(9), 0)]);
        Assert.That(element.Length.Value, Is.EqualTo(direct ? MediaTime.FromSeconds(8) : MediaTime.FromSeconds(9)));

        var cut = MediaTime.FromSeconds(2);
        var before = ElementStructureService.OwnedSplittables(element).OfType<SourceVideo>()
            .Select(stream => PlaybackPosition(stream, cut)).ToArray();
        _service.Split(_harness.Scene, [element], cut);
        var back = _harness.Scene.Children.Single(e => e != element);
        var after = ElementStructureService.OwnedSplittables(back).OfType<SourceVideo>()
            .Select(stream => PlaybackPosition(stream, cut)).ToArray();
        Assert.That(after, Is.EqualTo(before));
    }

    [TestCase("text")]
    [TestCase("stroke")]
    public void Resize_TextOrShapeWithABrushVideo_IsNotClampedByTheBrush(string kind)
    {
        PutSceneInAProject();
        var video = TrimTestMedia.CreateVideo(5);
        Drawable host = kind == "text"
            ? new TextBlock { Fill = { Value = new DrawableBrush(video) } }
            : new RectShape
            {
                FilterEffect =
                {
                    Value = new StrokeEffect
                    {
                        Pen = { Value = new Pen { Brush = { Value = new DrawableBrush(video) } } }
                    }
                }
            };
        var element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), host);
        Assert.Multiple(() =>
        {
            Assert.That(SlippableMedia.HasOriginalDuration(element, _decoders), Is.False);
            Assert.That(SlippableMedia.GetOriginalDuration(element, _decoders), Is.Null);
        });
        var config = new Beutl.Configuration.EditorConfig { ClampResizeToOriginalLength = { Value = true } };
        new ElementResizeService(_harness.History, config, _decoders).Resize(_harness.Scene,
            [new(element, MediaTime.Zero, MediaTime.FromSeconds(10), 0)]);
        Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(10)));
    }

    [Test]
    public void DisplacementMapSceneDepthSource_SkipsResizeBoundsButKeepsSplitInSync()
    {
        PutSceneInAProject();
        var video = TrimTestMedia.CreateVideo(5, 200);
        var map = new DisplacementMapEffect
        {
            MapSource = { Value = DisplacementMapSource.SceneDepth },
            DisplacementMap = { Value = new DrawableBrush(video) }
        };
        var element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), new RectShape { FilterEffect = { Value = map } });
        Assert.That(SlippableMedia.HasOriginalDuration(element, _decoders), Is.False);
        var cut = MediaTime.FromSeconds(1);
        var before = PlaybackPosition(video, cut);
        _service.Split(_harness.Scene, [element], cut);
        var back = _harness.Scene.Children.Single(e => e != element);
        Assert.That(PlaybackPosition(BrushVideo(back), cut), Is.EqualTo(before));
    }

    [Test]
    public void SilenceSplit_BrushVideoContinuesAtBothCuts()
    {
        PutSceneInAProject();
        var video = TrimTestMedia.CreateVideo(12, 200);
        var element = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(4), Paint("stroke", video));
        MediaTime[] times = [MediaTime.FromSeconds(6.25), MediaTime.FromSeconds(7)];
        var before = times.Select(t => PlaybackPosition(video, t)).ToArray();
        new SilenceSplitService(_harness.History, new Beutl.Configuration.EditorConfig(), decoders: _decoders).Apply(
            _harness.Scene, element, [new TimeRange(MediaTime.FromSeconds(6), MediaTime.FromSeconds(0.5))],
            SilenceSplitMode.SplitOnly, false);
        Assert.That(_harness.Scene.Children, Has.Count.EqualTo(3));
        Assert.That(times.Select(t => PlaybackPosition(BrushVideo(_harness.Scene.Children.Single(e => e.Range.Contains(t))), t)),
            Is.EqualTo(before));
    }

    [TestCase(-1.02)]
    [TestCase(-0.5)]
    [TestCase(0)]
    [TestCase(0.5)]
    public void Split_BrushSceneContinuesWithoutAnEarlyFirstFrame(double offset)
    {
        Scene inner = CreateInnerScene(MediaTime.Zero, MediaTime.Zero);
        AssertSplitKeepsBrushSceneFrames(CreateBrushShape(inner, MediaTime.FromSeconds(offset)), 4f, 31);
    }


    [TestCase("fill")]
    [TestCase("pen")]
    [TestCase("filter")]
    [TestCase("drawable")]
    public void BrushExpression_DoesNotMoveStoredMediaOrBlockDirectSlip(string property)
    {
        var video = TrimTestMedia.CreateVideo(8);
        var brush = new DrawableBrush(video);
        var host = new RectShape();
        switch (property)
        {
            case "fill":
                host.Fill.Value = brush;
                host.Fill.Expression = Expression.CreateReference<Brush>(Guid.NewGuid());
                break;
            case "pen":
                host.Pen.Value = new Pen { Brush = { Value = brush } };
                host.Pen.Expression = Expression.CreateReference<Pen>(Guid.NewGuid());
                break;
            case "filter":
                host.FilterEffect.Value = new BlendEffect { Brush = { Value = brush } };
                host.FilterEffect.Expression = Expression.CreateReference<FilterEffect>(Guid.NewGuid());
                break;
            default:
                host.Fill.Value = brush;
                brush.Drawable.Expression = Expression.CreateReference<Drawable>(Guid.NewGuid());
                break;
        }
        var direct = TrimTestMedia.CreateVideo(8);
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), direct, host);
        Assert.That(ElementStructureService.OwnedSplittables(element), Does.Not.Contain(video));
        var slip = new ElementSlipService(_harness.History, decoders: _decoders);
        Assert.That(slip.Slip(_harness.Scene, [element], MediaTime.FromSeconds(1)), Is.True);
        Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
        Assert.That(direct.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public void BrushTiming_AnchorsStopTraversalAndDisabledStreamsStayInSync(int index)
    {
        PutSceneInAProject();
        var video = TrimTestMedia.CreateVideo(8);
        var brush = new DrawableBrush(video);
        var pen = new Pen { Brush = { Value = brush } };
        var stroke = new StrokeEffect { Pen = { Value = pen } };
        var element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), new RectShape { FilterEffect = { Value = stroke } });
        EngineObject[] path = [stroke, pen, brush, video];
        var input = path[index];
        input.IsTimeAnchor.Value = true;
        Assert.That(ElementStructureService.OwnedSplittables(element), Does.Not.Contain(video));
        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(2));
        var anchoredBack = _harness.Scene.Children.Single(e => e != element);
        var anchoredBackShape = BackObject<RectShape>(anchoredBack);
        var anchoredBackVideo = (SourceVideo)((DrawableBrush)((StrokeEffect)anchoredBackShape.FilterEffect.Value!).Pen.Value!.Brush.Value!).Drawable.Value!;
        Assert.That(anchoredBackVideo.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
        _harness.History.Undo();
        input.IsTimeAnchor.Value = false;
        input.IsEnabled.Value = false;
        Assert.That(SlippableMedia.HasOriginalDuration(element, _decoders), Is.False);
        var slip = new ElementSlipService(_harness.History, decoders: _decoders);
        Assert.That(slip.Slip(_harness.Scene, [element], MediaTime.FromSeconds(1)), Is.True);
        var cut = MediaTime.FromSeconds(2);
        var before = PlaybackPosition(video, cut);
        _service.Split(_harness.Scene, [element], cut);
        Assert.That(PlaybackPosition(BrushVideo(_harness.Scene.Children.Single(e => e != element)), cut), Is.EqualTo(before));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void BrushPresenter_SplitDoesNotEditAnotherElement(bool useExpression)
    {
        PutSceneInAProject();
        var video = TrimTestMedia.CreateVideo(8);
        var brush = new DrawableBrush(video);
        _harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), zIndex: 1)
            .AddObject(new RectShape { Fill = { Value = brush } });
        var presenter = new BrushPresenter();
        if (useExpression)
            presenter.Target.Expression = Expression.CreateReference<Brush>(brush.Id.Value);
        else
            presenter.Target.Value = brush;
        var element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), new RectShape { Fill = { Value = presenter } });
        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));
        Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
    }

    [Test]
    public void BrushPresenter_IsIgnoredAndCyclesDoNotHang()
    {
        PutSceneInAProject();
        var video = TrimTestMedia.CreateVideo(8, 200);
        var brush = new DrawableBrush(video);
        var presenter = new BrushPresenter { Target = { Value = brush } };
        var element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), new RectShape
        {
            Fill = { Value = brush },
            Pen = { Value = new Pen { Brush = { Value = presenter } } }
        });
        Assert.That(SlippableMedia.Collect(element, _decoders), Has.Count.EqualTo(1));
        Assert.That(BrushVideo(element), Is.SameAs(video));
        Assert.That(ElementStructureService.CollectSplitTargets(element, [video], null, _decoders).ContainsKey(video), Is.True);
        var cut = MediaTime.FromSeconds(1);
        var before = PlaybackPosition(video, cut);
        _service.Split(_harness.Scene, [element], cut);
        var back = _harness.Scene.Children.Single(e => e != element);
        Assert.That(PlaybackPosition(BrushVideo(back), cut), Is.EqualTo(before));
        _harness.History.Undo();

        presenter.Target.Value = presenter;
        Assert.That(SlippableMedia.Collect(element, _decoders), Has.Count.EqualTo(1));
    }

    [Test]
    public void BrushDuplicatePaths_AllowSameClockAndRejectDifferent()
    {
        PutSceneInAProject();
        var video = TrimTestMedia.CreateVideo(8, 200);
        var shape = new RectShape
        {
            Fill = { Value = new DrawableBrush(video) },
            Pen = { Value = new Pen { Brush = { Value = new DrawableBrush(video) } } }
        };
        var element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), shape);
        Assert.Multiple(() =>
        {
            Assert.That(SlippableMedia.Collect(element, _decoders), Has.Count.EqualTo(2));
            Assert.That(ElementStructureService.OwnedSplittables(element).OfType<SourceVideo>().Count(), Is.EqualTo(1));
            Assert.That(ElementStructureService.CollectSplitTargets(element, [video], null, _decoders).ContainsKey(video), Is.True);
        });

        // A second path through a different controller clock still reports a conflict.
        element.AddObject(new DrawableTimeController { Speed = { Value = 50f } });
        element.AddObject(new RectShape { Fill = { Value = new DrawableBrush(video) } });
        Assert.That(ElementStructureService.CollectSplitTargets(element, [video], null, _decoders).ContainsKey(video), Is.False);
    }

    [TestCase("effect")]
    [TestCase("effect group")]
    [TestCase("fill")]
    [TestCase("pen")]
    [TestCase("drawable")]
    [TestCase("fill other")]
    [TestCase("effect other")]
    [TestCase("text fill")]
    [TestCase("text effect")]
    [TestCase("deep:fill/direct")]
    [TestCase("deep:fill/group")]
    [TestCase("deep:fill/decorator")]
    [TestCase("deep:fill/controller")]
    [TestCase("deep:fill/controller group")]
    [TestCase("deep:fill/3D card")]
    [TestCase("deep:pen/direct")]
    [TestCase("deep:pen/group")]
    [TestCase("deep:pen/decorator")]
    [TestCase("deep:pen/controller")]
    [TestCase("deep:pen/controller group")]
    [TestCase("deep:pen/3D card")]
    [TestCase("deep:effect brush/direct")]
    [TestCase("deep:effect brush/group")]
    [TestCase("deep:effect brush/decorator")]
    [TestCase("deep:effect brush/controller")]
    [TestCase("deep:effect brush/controller group")]
    [TestCase("deep:effect brush/3D card")]
    [TestCase("deep:text fill/group")]
    [TestCase("deep:text pen/group")]
    [TestCase("deep:text effect/group")]
    public void PresenterEdits_MatchTheSameElementWithoutPresenter(string kind)
    {
        PutSceneInAProject();
        var source = TrimTestMedia.CreateVideoSource(30);
        foreach (bool controllerOff in new[] { false, true })
        {
            foreach (string op in new[] { "slip", "roll front", "roll back", "slide" })
            {
                foreach (int direction in new[] { 1, -1 })
                {
                    EditOutcome baseline = RunPresenterEdit(source, kind, withPresenter: false, useExpression: false,
                        controllerOff, op, direction);
                    foreach (bool useExpression in new[] { false, true })
                    {
                        string label = $"{kind}, expression={useExpression}, controllerOff={controllerOff}, {op}, {direction:+0;-0} s";
                        EditOutcome candidate = RunPresenterEdit(source, kind, withPresenter: true, useExpression,
                            controllerOff, op, direction);
                        Assert.That(candidate with { ForeignOffset = default }, Is.EqualTo(baseline with { ForeignOffset = default }), label);
                        if (kind is "fill other" or "effect other" || kind.StartsWith("deep:", StringComparison.Ordinal))
                            Assert.That(candidate.ForeignOffset, Is.EqualTo(MediaTime.FromSeconds(2)), label);
                    }
                }
            }
        }
    }

    [TestCase("video", "none")]
    [TestCase("video", "speed")]
    [TestCase("video", "reverse")]
    [TestCase("video", "frameRate")]
    [TestCase("scene", "none")]
    [TestCase("scene", "speed")]
    [TestCase("scene", "reverse")]
    [TestCase("scene", "frameRate")]
    public void Split_NestedTimeBearingPaint_KeepsSampledFrames(string media, string controller)
    {
        PutSceneInAProject();
        var source = TrimTestMedia.CreateVideoSource(30);
        var host = new SourceVideo
        {
            Source = { Value = source },
            OffsetPosition = { Value = MediaTime.FromSeconds(0.5) }
        };
        host.Speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(false));
        bool scenePaint = media == "scene";
        Drawable paint;
        if (scenePaint)
        {
            Scene inner = CreateInnerScene(MediaTime.Zero, MediaTime.Zero);
            var scene = new SceneDrawable
            {
                OffsetPosition = { Value = MediaTime.FromSeconds(0.5) }
            };
            scene.ReferencedScene.Expression = SceneReferenceTestHelper.Create(_harness.Scene, inner);
            paint = scene;
        }
        else
        {
            var inner = new SourceVideo
            {
                Source = { Value = source },
                OffsetPosition = { Value = MediaTime.FromSeconds(1.5) }
            };
            inner.Speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(false));
            paint = inner;
        }

        host.FilterEffect.Value = new BlendEffect { Brush = { Value = new DrawableBrush(paint) } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), host);
        if (controller == "speed")
            element.Objects.Add(new DrawableTimeController { Speed = { Value = 150f } });
        else if (controller == "reverse")
            element.Objects.Add(new DrawableTimeController { Reverse = { Value = true } });
        else if (controller == "frameRate")
            element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });

        var rate = new Rational(30);
        MediaTime[] times = [.. new[] { 62, 75, 90, 105, 118 }.Select(frame => MediaTime.FromFrames(frame, rate))];
        // A frame-counting controller keeps its frame grid when the cut falls on one of its frames.
        MediaTime cut = controller == "frameRate" ? MediaTime.FromSeconds(2) : MediaTime.FromSeconds(61 / 30d);
        string label = $"{media} in a brush effect, controller {controller}";
        NestedSamples before = SampleNestedPaint(times, scenePaint);
        _service.Split(_harness.Scene, [element], cut);
        NestedSamples after = SampleNestedPaint(times, scenePaint);
        Assert.Multiple(() =>
        {
            Assert.That(after.Host, Is.EqualTo(before.Host).Within(1e-4), $"{label}: host video");
            if (scenePaint)
            {
                Assert.That(after.PaintedSceneStart, Is.EqualTo(before.PaintedSceneStart).Within(1e-6), $"{label}: brush scene start");
                Assert.That(after.PaintedSceneDrawn, Is.EqualTo(before.PaintedSceneDrawn), $"{label}: brush scene drawn");
            }
            else
            {
                Assert.That(after.PaintedVideo, Is.EqualTo(before.PaintedVideo).Within(1e-4), $"{label}: brush video");
            }
        });
    }

    [Test]
    public void ShiftLocalKeyFrames_AppliesOnlyTheDeltaLeftAfterAnAncestorShift()
    {
        var source = TrimTestMedia.CreateVideoSource(30);
        var host = NewVideo(source, 0.5);
        host.Speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(false));
        var inner = NewVideo(source, 1.5);
        inner.Speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(false));
        host.FilterEffect.Value = new BlendEffect { Brush = { Value = new DrawableBrush(inner) } };
        (double Outer, double Inner)[] cases = [(1, 1), (1, 3), (1, 0), (-2, -1)];
        foreach ((double outerSeconds, double innerSeconds) in cases)
        {
            var outerAnimation = TrimTestMedia.CreateSpeedRamp(false);
            var innerAnimation = TrimTestMedia.CreateSpeedRamp(false);
            host.Speed.SetKeyFrameAnimation(outerAnimation);
            inner.Speed.SetKeyFrameAnimation(innerAnimation);
            var applied = new Dictionary<IKeyFrameAnimation, MediaTime>(ReferenceEqualityComparer.Instance);
            MediaTime outerDelta = MediaTime.FromSeconds(outerSeconds);
            MediaTime innerDelta = MediaTime.FromSeconds(innerSeconds);
            string label = $"outer {outerSeconds} s, inner {innerSeconds} s";

            ElementStructureService.ShiftLocalKeyFrames(host, outerDelta, applied);
            ElementStructureService.ShiftLocalKeyFrames(inner, innerDelta, applied);

            Assert.That(outerAnimation.KeyFrames.Select(key => key.KeyTime.Value.ToSeconds()),
                Is.EqualTo(new[] { outerSeconds, 10 + outerSeconds }).Within(1e-9), $"{label}: host keys");
            Assert.That(innerAnimation.KeyFrames.Select(key => key.KeyTime.Value.ToSeconds()),
                Is.EqualTo(new[] { innerSeconds, 10 + innerSeconds }).Within(1e-9), $"{label}: brush keys");
        }
    }

    [TestCase("video with effect brush")]
    [TestCase("shape then video")]
    [TestCase("video then shape")]
    [TestCase("group shape then video")]
    [TestCase("group video then shape")]
    public void SlipReadout_FirstTargetIsTheElementVideoNotItsBrushVideo(string kind)
    {
        var source = TrimTestMedia.CreateVideoSource(30);
        var host = new SourceVideo
        {
            Source = { Value = source },
            OffsetPosition = { Value = MediaTime.FromSeconds(10) }
        };
        var painted = new SourceVideo
        {
            Source = { Value = source },
            OffsetPosition = { Value = MediaTime.FromSeconds(2) }
        };
        var shape = new RectShape { Fill = { Value = new DrawableBrush(painted) } };
        EngineObject[] objects;
        switch (kind)
        {
            case "video with effect brush":
                host.FilterEffect.Value = new BlendEffect { Brush = { Value = new DrawableBrush(painted) } };
                objects = [host];
                break;
            case "shape then video":
                objects = [shape, host];
                break;
            case "video then shape":
                objects = [host, shape];
                break;
            case "group shape then video":
                objects = [new DrawableGroup { Children = { shape, host } }];
                break;
            case "group video then shape":
                objects = [new DrawableGroup { Children = { host, shape } }];
                break;
            default:
                throw new ArgumentException(kind);
        }
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), objects);

        List<SlippableMedia.Target> targets = SlippableMedia.Collect(element, _decoders);

        Assert.Multiple(() =>
        {
            Assert.That(targets, Has.Count.EqualTo(2), kind);
            Assert.That(targets[0].Offset, Is.SameAs(host.OffsetPosition), kind);
            Assert.That(targets[1].Offset, Is.SameAs(painted.OffsetPosition), kind);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Split_AnchoredSoundInSoundGroup_KeepsItsKeyFrames(bool silenceSplit)
    {
        PutSceneInAProject();
        var sound = new SourceSound();
        sound.Speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(false));
        sound.Gain.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(false));
        sound.IsTimeAnchor.Value = true;
        var ownRange = TimeRange.FromSeconds(2, 6);
        sound.TimeRange.Value = ownRange;
        sound.ZIndex.Value = 5;
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(10), new SoundGroup { Children = { sound } });
        MediaTime[] speedBefore = [.. sound.Speed.GetKeyFrameAnimation()!.KeyFrames.Select(key => key.KeyTime.Value)];
        MediaTime[] gainBefore = [.. sound.Gain.GetKeyFrameAnimation()!.KeyFrames.Select(key => key.KeyTime.Value)];

        if (silenceSplit)
            new SilenceSplitService(_harness.History, new Beutl.Configuration.EditorConfig(), decoders: _decoders).Apply(
                _harness.Scene, element, [new TimeRange(MediaTime.FromSeconds(3), MediaTime.FromSeconds(1))],
                SilenceSplitMode.SplitOnly, false);
        else
            _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(3));

        Element[] pieces = [.. _harness.Scene.Children.OrderBy(piece => piece.Start.Value)];
        Assert.That(pieces, Has.Length.EqualTo(silenceSplit ? 3 : 2));
        foreach (Element piece in pieces)
        {
            var copy = (SourceSound)((SoundGroup)piece.Objects.OfType<SoundGroup>().Single()).Children.Single();
            string label = $"{(silenceSplit ? "silence split" : "split")}, piece at {piece.Start.Value.ToSeconds()} s";
            Assert.Multiple(() =>
            {
                Assert.That(copy.TimeRange.Value, Is.EqualTo(ownRange), label);
                Assert.That(copy.ZIndex.Value, Is.EqualTo(5), label);
                Assert.That(copy.Speed.GetKeyFrameAnimation()!.KeyFrames.Select(key => key.KeyTime.Value),
                    Is.EqualTo(speedBefore), $"{label}: speed");
                Assert.That(copy.Gain.GetKeyFrameAnimation()!.KeyFrames.Select(key => key.KeyTime.Value),
                    Is.EqualTo(gainBefore), $"{label}: gain");
            });
        }
    }

    [Test]
    public void Split_AnchoredSteppedMotion_KeepsItsGridOffsetAndOwnTiming()
    {
        PutSceneInAProject();
        var step = new SteppedMotion { FrameRate = { Value = 2f }, IsTimeAnchor = { Value = true } };
        var ownRange = TimeRange.FromSeconds(2, 6);
        step.TimeRange.Value = ownRange;
        step.ZIndex.Value = 4;
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(10), new RectShape { FilterEffect = { Value = step } });
        Assert.That(step.GridOffset.Value, Is.EqualTo(MediaTime.Zero));

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(3));

        Element back = _harness.Scene.Children.Single(piece => piece != element);
        var copy = (SteppedMotion)BackObject<RectShape>(back).FilterEffect.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(step.GridOffset.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(copy.GridOffset.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(copy.TimeRange.Value, Is.EqualTo(ownRange));
            Assert.That(copy.ZIndex.Value, Is.EqualTo(4));
        });
    }

    [TestCase(150f, false, false, 0f)]
    [TestCase(100f, true, false, 0f)]
    [TestCase(150f, false, true, 4f)]
    [TestCase(100f, false, false, 4f)]
    public void Split_BrushUnderController_PreservesEverySample(float speed, bool reverse, bool loop, float fps)
    {
        PutSceneInAProject();
        var start = MediaTime.FromSeconds(2);
        var group = new DrawableGroup { Children = { CreateGroupedVideo(200, 0.5), Paint("fill", CreateGroupedVideo(200, 0.5)) } };
        var element = AddElement(start, MediaTime.FromSeconds(4), group,
            new DrawableTimeController
            {
                Speed = { Value = speed },
                Reverse = { Value = reverse },
                Loop = { Value = loop },
                FrameRate = { Value = fps }
            });
        var times = FramesFrom(start, 31, 120, new Rational(30));
        MediaTime[] Sample()
        {
            using var compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
            return times.Select(time =>
            {
                var root = compositor.EvaluateGraphics(time).Objects.OfType<Drawable.Resource>().Single();
                var positions = Descendants(root).OfType<SourceVideo.Resource>().Select(r => r.RequestedPosition + r.OffsetPosition).ToArray();
                Assert.That(positions, Has.Length.EqualTo(2));
                Assert.That(positions[1], Is.EqualTo(positions[0]), $"At {time}");
                return positions[1];
            }).ToArray();
        }
        var before = Sample();
        _service.Split(_harness.Scene, [element], times[0]);
        // A controller loop uses the edited duration as its period. Compare both paths
        // to each other across wraps, and to the uncut samples for fixed clocks.
        var after = Sample();
        if (!loop) Assert.That(after, Is.EqualTo(before));
        var back = _harness.Scene.Children.Single(e => e != element);
        _service.Split(_harness.Scene, [back], times[30]);
        after = Sample();
        if (!loop) Assert.That(after[30..], Is.EqualTo(before[30..]));
    }


    private sealed record EditOutcome(bool Applied, int UndoEntries, string Elements, MediaTime ForeignOffset);

    private sealed record NestedSamples(double[] Host, double[] PaintedVideo, double[] PaintedSceneStart, bool[] PaintedSceneDrawn);

    private static SourceVideo NewVideo(VideoSource source, double offsetSeconds)
        => new()
        {
            Source = { Value = source },
            OffsetPosition = { Value = MediaTime.FromSeconds(offsetSeconds) }
        };

    private static string ElementState(Element element)
        => $"{element.Start.Value.Flicks}:{element.Length.Value.Flicks}:{string.Join(",", ChildObjects.Walk(element)
            .OfType<SourceVideo>()
            .Select(video => video.OffsetPosition.Value.Flicks))}";

    private EditOutcome RunPresenterEdit(VideoSource source, string kind, bool withPresenter, bool useExpression,
        bool controllerOff, string op, int direction)
    {
        var provider = _harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(30), zIndex: 50);
        var providerShape = new RectShape();
        SourceVideo? foreign = null;
        EngineObject? target = null;
        bool deep = kind.StartsWith("deep:", StringComparison.Ordinal);
        string deepSlot = string.Empty;
        string deepDepth = string.Empty;
        if (deep)
        {
            string spec = kind["deep:".Length..];
            int slash = spec.IndexOf('/');
            deepSlot = spec[..slash];
            deepDepth = spec[(slash + 1)..];
        }
        if (withPresenter)
        {
            if (deep)
            {
                foreign = NewVideo(source, 2);
                provider.AddObject(foreign);
                target = foreign;
            }
            else
            {
                switch (kind)
                {
                    case "effect":
                    case "effect group":
                    case "text effect":
                        target = new Blur();
                        providerShape.FilterEffect.Value = (FilterEffect)target;
                        provider.AddObject(providerShape);
                        break;
                    case "fill":
                    case "pen":
                    case "text fill":
                        target = new SolidColorBrush(Colors.Red);
                        providerShape.Fill.Value = (Brush)target;
                        provider.AddObject(providerShape);
                        break;
                    case "drawable":
                        target = new RectShape();
                        provider.AddObject(target);
                        break;
                    case "fill other":
                        foreign = NewVideo(source, 2);
                        target = new DrawableBrush(foreign);
                        providerShape.Fill.Value = (Brush)target;
                        provider.AddObject(providerShape);
                        break;
                    case "effect other":
                        foreign = NewVideo(source, 2);
                        target = new BlendEffect { Brush = { Value = new DrawableBrush(foreign) } };
                        providerShape.FilterEffect.Value = (FilterEffect)target;
                        provider.AddObject(providerShape);
                        break;
                    default:
                        throw new ArgumentException(kind);
                }
            }
        }

        BrushPresenter MakeBrushPresenter(Brush brush)
        {
            var presenter = new BrushPresenter();
            if (useExpression)
                presenter.Target.Expression = Expression.CreateReference<Brush>(brush.Id.Value);
            else
                presenter.Target.Value = brush;
            return presenter;
        }

        FilterEffectPresenter MakeEffectPresenter(FilterEffect effect)
        {
            var presenter = new FilterEffectPresenter();
            if (useExpression)
                presenter.Target.Expression = Expression.CreateReference<FilterEffect>(effect.Id.Value);
            else
                presenter.Target.Value = effect;
            return presenter;
        }

        DrawablePresenter MakeDrawablePresenter(Drawable drawable)
        {
            var presenter = new DrawablePresenter();
            if (useExpression)
                presenter.Target.Expression = Expression.CreateReference<Drawable>(drawable.Id.Value);
            else
                presenter.Target.Value = drawable;
            return presenter;
        }

        Drawable MakeRetimer(Drawable drawable)
        {
            var controller = new DrawableTimeController { Speed = { Value = 100f } };
            if (useExpression)
                controller.Target.Expression = Expression.CreateReference<Drawable>(drawable.Id.Value);
            else
                controller.Target.Value = drawable;
            return controller;
        }

        Drawable MakeDeepPaint(string depth, Drawable drawable)
        {
            return depth switch
            {
                "direct" => MakeDrawablePresenter(drawable),
                "group" => new DrawableGroup { Children = { MakeDrawablePresenter(drawable) } },
                "decorator" => new DrawableDecorator { Children = { MakeDrawablePresenter(drawable) } },
                "controller" => MakeRetimer(drawable),
                "controller group" => new DrawableGroup { Children = { MakeRetimer(drawable) } },
                "3D card" => new Scene3D
                {
                    Objects = { new DrawableObject3D { Children = { MakeDrawablePresenter(drawable) } } }
                },
                _ => throw new ArgumentException(depth)
            };
        }

        var objects = new List<EngineObject>();
        if (deep && deepSlot.StartsWith("text ", StringComparison.Ordinal))
        {
            if (!withPresenter)
            {
                objects.Add(new TextBlock());
            }
            else
            {
                Drawable paint = MakeDeepPaint(deepDepth, (Drawable)target!);
                var brush = new DrawableBrush(paint);
                objects.Add(deepSlot switch
                {
                    "text fill" => new TextBlock { Fill = { Value = brush } },
                    "text pen" => new TextBlock { Pen = { Value = new Pen { Brush = { Value = brush } } } },
                    "text effect" => new TextBlock { FilterEffect = { Value = new BlendEffect { Brush = { Value = brush } } } },
                    _ => throw new ArgumentException(kind)
                });
            }
        }
        else if (kind is "text fill" or "text effect")
        {
            if (kind == "text fill")
            {
                objects.Add(withPresenter
                    ? new TextBlock { Fill = { Value = MakeBrushPresenter((Brush)target!) } }
                    : new TextBlock());
            }
            else
            {
                objects.Add(withPresenter
                    ? new TextBlock { FilterEffect = { Value = MakeEffectPresenter((FilterEffect)target!) } }
                    : new TextBlock());
            }
        }
        else
        {
            SourceVideo direct = NewVideo(source, 3);
            if (deep)
            {
                if (!withPresenter)
                {
                    if (deepSlot is "fill" or "pen")
                        objects.Add(new RectShape());
                }
                else
                {
                    Drawable paint = MakeDeepPaint(deepDepth, (Drawable)target!);
                    var brush = new DrawableBrush(paint);
                    switch (deepSlot)
                    {
                        case "fill":
                            objects.Add(new RectShape { Fill = { Value = brush } });
                            break;
                        case "pen":
                            objects.Add(new RectShape { Pen = { Value = new Pen { Brush = { Value = brush } } } });
                            break;
                        case "effect brush":
                            direct.FilterEffect.Value = new BlendEffect { Brush = { Value = brush } };
                            break;
                        default:
                            throw new ArgumentException(kind);
                    }
                }
            }
            else
            {
                switch (kind)
                {
                    case "effect":
                    case "effect other":
                        if (withPresenter)
                            direct.FilterEffect.Value = MakeEffectPresenter((FilterEffect)target!);
                        break;
                    case "effect group":
                        if (withPresenter)
                        {
                            direct.FilterEffect.Value = new FilterEffectGroup
                            {
                                Children = { new Blur(), MakeEffectPresenter((FilterEffect)target!) }
                            };
                        }
                        break;
                    case "fill":
                    case "fill other":
                        objects.Add(withPresenter
                            ? new RectShape { Fill = { Value = MakeBrushPresenter((Brush)target!) } }
                            : new RectShape());
                        break;
                    case "pen":
                        objects.Add(withPresenter
                            ? new RectShape { Pen = { Value = new Pen { Brush = { Value = MakeBrushPresenter((Brush)target!) } } } }
                            : new RectShape());
                        break;
                    case "drawable":
                        objects.Add(withPresenter
                            ? new RectShape { Fill = { Value = new DrawableBrush(MakeDrawablePresenter((Drawable)target!)) } }
                            : new RectShape());
                        break;
                    default:
                        throw new ArgumentException(kind);
                }
            }
            objects.Insert(0, direct);
        }

        var created = new List<Element>();
        Element AddScenario(Element element)
        {
            created.Add(element);
            foreach (EngineObject obj in objects) element.AddObject(obj);
            if (controllerOff)
                element.Objects.Add(new DrawableTimeController { IsEnabled = { Value = false }, Speed = { Value = 100f } });
            return element;
        }

        Element front = null!, middle = null!, back = null!;
        switch (op)
        {
            case "slip":
                AddScenario(_harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), zIndex: 1));
                break;
            case "roll front":
                front = AddScenario(_harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), zIndex: 1));
                back = _harness.AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(4), zIndex: 1);
                created.Add(back);
                back.AddObject(NewVideo(source, 3));
                break;
            case "roll back":
                front = _harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), zIndex: 1);
                created.Add(front);
                front.AddObject(NewVideo(source, 3));
                back = AddScenario(_harness.AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(4), zIndex: 1));
                break;
            case "slide":
                front = _harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), zIndex: 1);
                created.Add(front);
                front.AddObject(NewVideo(source, 3));
                middle = AddScenario(_harness.AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(4), zIndex: 1));
                back = _harness.AddElement(MediaTime.FromSeconds(8), MediaTime.FromSeconds(4), zIndex: 1);
                created.Add(back);
                back.AddObject(NewVideo(source, 3));
                break;
            default:
                throw new ArgumentException(op);
        }

        _harness.History.Commit();
        int undoBefore = _harness.History.UndoCount;
        MediaTime delta = MediaTime.FromSeconds(direction);
        var resize = new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders);
        bool applied = op switch
        {
            "slip" => new ElementSlipService(_harness.History, decoders: _decoders).Slip(_harness.Scene, [created[0]], delta),
            "roll front" or "roll back" => resize.Roll(_harness.Scene, [new ElementTrimPair(front, back)], delta),
            "slide" => resize.Slide(_harness.Scene, [new ElementSlideLane(front, [middle], back)], delta),
            _ => throw new ArgumentException(op)
        };
        int undoEntries = _harness.History.UndoCount - undoBefore;
        var outcome = new EditOutcome(applied, undoEntries,
            string.Join("|", created.Select(ElementState)), foreign?.OffsetPosition.Value ?? MediaTime.Zero);

        for (int i = 0; i < undoEntries; i++) _harness.History.Undo();
        foreach (Element element in created) _harness.Scene.Children.Remove(element);
        _harness.Scene.Children.Remove(provider);
        return outcome;
    }

    private NestedSamples SampleNestedPaint(MediaTime[] times, bool scenePaint)
    {
        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        var host = new List<double>();
        var paintedVideo = new List<double>();
        var paintedSceneStart = new List<double>();
        var paintedSceneDrawn = new List<bool>();
        foreach (MediaTime time in times)
        {
            CompositionFrame frame = compositor.EvaluateGraphics(time);
            var root = (SourceVideo.Resource)UnwrapDrawable(frame.Objects.OfType<Drawable.Resource>().Single());
            host.Add((root.RequestedPosition + root.OffsetPosition).ToSeconds());
            var blend = (BlendEffect.Resource)root.FilterEffect!;
            var brush = (DrawableBrush.Resource)blend.Brush!;
            Drawable.Resource painted = UnwrapDrawable(brush.Drawable!);
            if (scenePaint)
            {
                var scene = (SceneDrawable.Resource)painted;
                paintedSceneStart.Add(scene.Frame is { } shown ? shown.Time.Start.ToSeconds() : double.NaN);
                paintedSceneDrawn.Add(scene.Frame is { Objects.Length: > 0 });
            }
            else
            {
                var video = (SourceVideo.Resource)painted;
                paintedVideo.Add((video.RequestedPosition + video.OffsetPosition).ToSeconds());
            }
        }
        return new NestedSamples([.. host], [.. paintedVideo], [.. paintedSceneStart], [.. paintedSceneDrawn]);
    }

    private static Drawable.Resource UnwrapDrawable(EngineObject.Resource resource)
    {
        while (resource is DrawableTimeController.Resource controller && controller.Target is { } target)
            resource = target;
        return (Drawable.Resource)resource;
    }

    private static MediaTime PlaybackPosition(SourceVideo video, MediaTime time)
    {
        using var resource = (SourceVideo.Resource)video.ToResource(new CompositionContext(time) { Decoders = TestMediaHelper.CreateRegistry(), Fonts = TestFonts.Manager });
        return resource.RequestedPosition + resource.OffsetPosition;
    }

    // Playback multiplies the elapsed time by what the expression gives, whatever speed is stored (#3851).
    [Test]
    public void Split_VideoSpeedExpression_MatchesPlaybackAfterTheCut()
    {
        var video = new SourceVideo { Speed = { Value = 300f } };
        video.Speed.Expression = Expression.Create<float>("200");
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        MediaTime before = PlaybackPosition(video, MediaTime.FromSeconds(3));

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.That(PlaybackPosition(BackObject<SourceVideo>(back), back.Range.Start + MediaTime.FromSeconds(2)).ToSeconds(),
            Is.EqualTo(before.ToSeconds()).Within(0.01));
    }

    // The back piece plays what the uncut clip played after the cut. The test decoder's 440 Hz sine looks the same a
    // whole second away, so this plays a ramp that differs at every position.
    [Test]
    public void Split_SoundSpeedExpression_PlaysOnAcrossTheCut()
    {
        const int rate = 44100;
        const int frames = rate * 4;
        AudioTestWaves.WithTemporaryWave(rate, frames, i => ((float)i / frames, 0f), source =>
        {
            var sound = new SourceSound { Source = { Value = source } };
            sound.Speed.Expression = Expression.Create<float>("200");
            Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2), sound);
            var afterTheCut = new TimeRange(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1));
            float[] uncut = Play(afterTheCut);

            _service.Split(_harness.Scene, [element], afterTheCut.Start);

            Assert.Multiple(() =>
            {
                // Half a second into the window, 1.5 s at 200% is three seconds up the four-second ramp.
                Assert.That(uncut[rate / 2], Is.EqualTo(0.75f).Within(0.001f));
                Assert.That(Play(afterTheCut), Is.EqualTo(uncut).Within(1e-6f));
            });
        });

        float[] Play(TimeRange range)
        {
            using var compositor = new SceneCompositor(_harness.Scene, new SceneRenderServices(TestFonts.Manager, _decoders));
            using var composer = new Composer { SampleRate = rate };
            using AudioBuffer? buffer = composer.Compose(range, compositor.EvaluateAudio(range));
            return buffer!.GetChannelData(0).ToArray();
        }
    }

    // Under a controller the video plays the time the controller maps the cut to, so that is when the expression is read.
    [Test]
    public void Split_ChangingVideoSpeedExpressionUnderAController_ContinuesFromTheCut()
    {
        var video = new SourceVideo();
        video.Speed.Expression = Expression.Create<float>("100 + 100 * Time");
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        element.Objects.Add(new DrawableTimeController { Speed = { Value = 200f } });
        MediaTime atTheCut = PlaybackPosition(video, MediaTime.FromSeconds(2));

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.That(BackObject<SourceVideo>(back).OffsetPosition.Value.ToSeconds(), Is.EqualTo(atTheCut.ToSeconds()).Within(0.01));
    }

    // A controller's offset starts the back piece partway into its own clock, where its expression gives another value
    // than the original did at the cut.
    [Test]
    public void Split_ChangingVideoSpeedExpressionUnderAnOffsetController_ContinuesFromTheCut()
    {
        var video = new SourceVideo();
        video.Speed.Expression = Expression.Create<float>("100 + 100 * Time");
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        element.Objects.Add(new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(1) } });
        MediaTime atTheCut = PlaybackPosition(video, MediaTime.FromSeconds(2));

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.That(PlaybackPosition(BackObject<SourceVideo>(back), MediaTime.FromSeconds(2)).ToSeconds(),
            Is.EqualTo(atTheCut.ToSeconds()).Within(0.01));
    }

    // That read happens while the back piece is new, and a speed that reads another clip finds nothing outside the scene.
    [Test]
    public void SilenceSplit_SpeedReadingAnotherClipUnderAnOffsetController_PlaysOnAcrossTheCut()
    {
        var provider = new SourceSound { Speed = { Value = 200f } };
        Element providerElement = AddElement(MediaTime.FromSeconds(10), MediaTime.FromSeconds(1), provider);
        var video = new SourceVideo();
        video.Speed.Expression = new ReferenceExpression<float>(provider.Id.Value, nameof(Sound.Speed));
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        element.Objects.Add(new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(1) } });
        // Half a second after the last cut, at 3 s, which the controller's offset moves on by a second.
        MediaTime uncut = PlaybackPosition(video, MediaTime.FromSeconds(4.5));

        new SilenceSplitService(_harness.History, new Beutl.Configuration.EditorConfig(), decoders: _decoders).Apply(_harness.Scene, element,
            [new TimeRange(MediaTime.FromSeconds(2), MediaTime.FromSeconds(1))], SilenceSplitMode.DeleteSilence, false);

        Element back = _harness.Scene.Children.Single(child => child != element && child != providerElement);
        Assert.That(PlaybackPosition(BackObject<SourceVideo>(back), MediaTime.FromSeconds(4.5)).ToSeconds(),
            Is.EqualTo(uncut.ToSeconds()).Within(0.01));
    }

    private static SourceVideo.Resource AsVideo(EngineObject.Resource resource)
    {
        while (true)
        {
            switch (resource)
            {
                case DrawableTimeController.Resource controller:
                    resource = controller.Target!;
                    break;
                case DrawableGroup.Resource group:
                    resource = group.Children.Single();
                    break;
                case DrawableDecorator.Resource decorator:
                    resource = decorator.Children.Single();
                    break;
                case SourceVideo.Resource video:
                    return video;
                default:
                    throw new InvalidOperationException($"Unexpected resource {resource.GetType().Name}.");
            }
        }
    }

    // Where the compositor plays the video, through any time controllers.
    private MediaTime ComposedPosition(MediaTime time)
    {
        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        var video = AsVideo(compositor.EvaluateGraphics(time).Objects.OfType<Drawable.Resource>().Single());
        return video.RequestedPosition + video.OffsetPosition;
    }

    private Element AddVideoUnderASpeedExpression(
        IExpression<float> speed, double offset = 0, SourceVideo? video = null, bool reverse = false)
    {
        video ??= new SourceVideo { Source = { Value = TrimTestMedia.CreateVideoSource(60) } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        var controller = new DrawableTimeController
        {
            Speed = { Value = 300f },
            OffsetPosition = { Value = MediaTime.FromSeconds(offset) },
            Reverse = { Value = reverse },
        };
        controller.Speed.Expression = speed;
        element.Objects.Add(controller);
        return element;
    }

    // A controller multiplies the time it has played by what its expression gives, which continues from the cut (#3860).
    // A script that fails or gives no finite value plays the stored speed.
    [TestCase("200", 0, 2)]
    [TestCase("100 + 100 * Time", 0, 2)]
    [TestCase("100 + 100 * Time", 1, 4)]
    [TestCase("this does not compile", 0, 3)]
    [TestCase("float.NaN", 0, 3)]
    public void Split_ControllerSpeedExpression_ContinuesFromTheCut(string speed, double offset, double position)
    {
        Element element = AddVideoUnderASpeedExpression(Expression.Create<float>(speed), offset);
        MediaTime cut = MediaTime.FromSeconds(1);
        Assert.That(ComposedPosition(cut).ToSeconds(), Is.EqualTo(position).Within(0.01), "Before the cut.");

        _service.Split(_harness.Scene, [element], cut);

        Assert.That(ComposedPosition(cut).ToSeconds(), Is.EqualTo(position).Within(0.01), "After the cut.");
    }

    [Test]
    public void Split_ConstantControllerSpeedExpression_PlaysOnAsIfUncut()
    {
        Element element = AddVideoUnderASpeedExpression(Expression.Create<float>("200"));
        MediaTime later = MediaTime.FromSeconds(3);
        MediaTime uncut = ComposedPosition(later);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Assert.That(ComposedPosition(later).ToSeconds(), Is.EqualTo(uncut.ToSeconds()).Within(0.01));
    }

    [Test]
    public void Split_VideoAndControllerSpeedExpressions_ContinueFromTheCut()
    {
        var video = new SourceVideo { Source = { Value = TrimTestMedia.CreateVideoSource(60) } };
        video.Speed.Expression = Expression.Create<float>("100 + 100 * Time");
        Element element = AddVideoUnderASpeedExpression(Expression.Create<float>("200"), video: video);
        MediaTime cut = MediaTime.FromSeconds(1);
        // The controller plays the video's second 2, where its own expression gives 300%.
        Assert.That(ComposedPosition(cut).ToSeconds(), Is.EqualTo(6).Within(0.01), "Before the cut.");

        _service.Split(_harness.Scene, [element], cut);

        Assert.That(ComposedPosition(cut).ToSeconds(), Is.EqualTo(6).Within(0.01), "After the cut.");
    }

    // The video's keyframes keep their place in what the controller plays, which the expression decides.
    [Test]
    public void Split_AnimatedSpeedUnderAControllerSpeedExpression_MatchesPlaybackAfterTheCut()
    {
        var video = new SourceVideo { Source = { Value = TrimTestMedia.CreateVideoSource(60) } };
        video.Speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(useGlobalClock: false));
        Element element = AddVideoUnderASpeedExpression(Expression.Create<float>("200"), video: video);
        MediaTime later = MediaTime.FromSeconds(3);
        MediaTime uncut = ComposedPosition(later);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Assert.That(ComposedPosition(later).ToSeconds(), Is.EqualTo(uncut.ToSeconds()).Within(0.01));
    }

    [Test]
    public void Split_ReverseControllerSpeedExpression_ContinuesFromTheCut()
    {
        Element element = AddVideoUnderASpeedExpression(Expression.Create<float>("200"), reverse: true);
        MediaTime cut = MediaTime.FromSeconds(1);
        Assert.That(ComposedPosition(cut).ToSeconds(), Is.EqualTo(2).Within(0.01), "Before the cut.");

        _service.Split(_harness.Scene, [element], cut);

        Assert.That(ComposedPosition(cut).ToSeconds(), Is.EqualTo(2).Within(0.01), "After the cut.");
    }

    // The outer controller plays second 1 at 200%, and so the inner one reads its expression at second 2, not at second 1.
    [Test]
    public void Split_TwoControllerSpeedExpressions_ContinueFromTheCut()
    {
        Element element = AddVideoUnderASpeedExpression(Expression.Create<float>("100 + 50 * Time"));
        var outer = new DrawableTimeController();
        outer.Speed.Expression = Expression.Create<float>("100 + 100 * Time");
        element.Objects.Add(outer);
        MediaTime cut = MediaTime.FromSeconds(1);
        Assert.That(ComposedPosition(cut).ToSeconds(), Is.EqualTo(4).Within(0.01), "Before the cut.");

        _service.Split(_harness.Scene, [element], cut);

        Assert.That(ComposedPosition(cut).ToSeconds(), Is.EqualTo(4).Within(0.01), "After the cut.");
    }

    // With no time played, the back piece's controller has no use for its value, which therefore cannot undo the cut.
    [Test]
    public void Split_ControllerSpeedExpressionUndefinedWhereTheBackPieceStarts_ContinuesAtItsValueAtTheCut()
    {
        Element element = AddVideoUnderASpeedExpression(Expression.Create<float>("Time == 0 ? float.NaN : 200"));

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.That(BackObject<SourceVideo>(back).OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    // An expression with no finite value falls back to the stored speed, so that has to have none either.
    [Test]
    public void Split_ControllerSpeedWithoutAFiniteValue_ShiftsByLocalTime()
    {
        var video = new SourceVideo { Source = { Value = TrimTestMedia.CreateVideoSource(60) } };
        Element element = AddVideoUnderASpeedExpression(Expression.Create<float>("float.NaN"), video: video);
        element.Objects.OfType<DrawableTimeController>().Single().Speed.Value = float.NaN;

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.That(BackObject<SourceVideo>(back).OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
    }

    // The offset starts the back piece partway into the controller's clock, where it reads the other clip.
    [Test]
    public void SilenceSplit_ControllerSpeedReadingAnotherClip_PlaysOnAcrossTheCut()
    {
        var provider = new SourceSound { Speed = { Value = 200f } };
        AddElement(MediaTime.FromSeconds(10), MediaTime.FromSeconds(1), provider);
        Element element = AddVideoUnderASpeedExpression(
            new ReferenceExpression<float>(provider.Id.Value, nameof(Sound.Speed)), offset: 1);
        MediaTime later = MediaTime.FromSeconds(3.5);
        MediaTime uncut = ComposedPosition(later);

        new SilenceSplitService(_harness.History, new Beutl.Configuration.EditorConfig(), decoders: _decoders).Apply(_harness.Scene, element,
            [new TimeRange(MediaTime.FromSeconds(2), MediaTime.FromSeconds(1))], SilenceSplitMode.DeleteSilence, false);

        Assert.That(ComposedPosition(later).ToSeconds(), Is.EqualTo(uncut.ToSeconds()).Within(0.01));
    }

    private Element AddVideoUnder(params DrawableTimeController[] controllers)
    {
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4),
            new SourceVideo { Source = { Value = TrimTestMedia.CreateVideoSource(60) } });
        foreach (DrawableTimeController controller in controllers)
            element.Objects.Add(controller);
        return element;
    }

    private static void SetExpression(DrawableTimeController controller, string property, string expression)
    {
        switch (property)
        {
            case "OffsetPosition": controller.OffsetPosition.Expression = Expression.Create<MediaTime>(expression); break;
            case "AdjustTimeRange": controller.AdjustTimeRange.Expression = Expression.Create<bool>(expression); break;
            case "Reverse": controller.Reverse.Expression = Expression.Create<bool>(expression); break;
            case "Loop": controller.Loop.Expression = Expression.Create<bool>(expression); break;
            case "HoldFirstFrame": controller.HoldFirstFrame.Expression = Expression.Create<bool>(expression); break;
            case "HoldLastFrame": controller.HoldLastFrame.Expression = Expression.Create<bool>(expression); break;
            case "FrameRate": controller.FrameRate.Expression = Expression.Create<float>(expression); break;
        }
    }

    // A controller's other expressions read like its speed's, at the cut and where the back piece starts, and leave the
    // stored speed in force (#3890). A script that fails plays the stored offset. AdjustTimeRange changes no position
    // here, because the controller and the video share the clip's clock.
    [TestCase("OffsetPosition", "TimeSpan.FromSeconds(3)", 1, 8)]
    [TestCase("OffsetPosition", "TimeSpan.FromSeconds(Time)", 1, 4)]
    [TestCase("OffsetPosition", "this does not compile", 1, 8, 3)]
    [TestCase("AdjustTimeRange", "true", 1, 2)]
    [TestCase("Reverse", "true", 1, 2)]
    [TestCase("Reverse", "Time >= 0.5", 1.5, 1)]
    [TestCase("Loop", "true", 3, 2)]
    [TestCase("HoldFirstFrame", "true", 1, 0, -2)]
    [TestCase("HoldLastFrame", "true", 3, 4)]
    [TestCase("FrameRate", "0.75", 1, 1.333)]
    public void Split_ControllerExpression_ContinuesFromTheCut(string property, string expression, double cutAt, double position, double offset = 0)
    {
        var controller = new DrawableTimeController
        {
            Speed = { Value = 200f },
            OffsetPosition = { Value = MediaTime.FromSeconds(offset) },
        };
        SetExpression(controller, property, expression);
        Element element = AddVideoUnder(controller);
        MediaTime cut = MediaTime.FromSeconds(cutAt);
        Assert.That(ComposedPosition(cut).ToSeconds(), Is.EqualTo(position).Within(0.01), "Before the cut.");

        _service.Split(_harness.Scene, [element], cut);

        Assert.That(ComposedPosition(cut).ToSeconds(), Is.EqualTo(position).Within(0.01), "After the cut.");
    }

    [TestCase("OffsetPosition", "TimeSpan.FromSeconds(3)")]
    [TestCase("Reverse", "true")]
    public void Split_ConstantControllerExpression_PlaysOnAsIfUncut(string property, string expression)
    {
        var controller = new DrawableTimeController { Speed = { Value = 200f } };
        SetExpression(controller, property, expression);
        Element element = AddVideoUnder(controller);
        MediaTime later = MediaTime.FromSeconds(3);
        MediaTime uncut = ComposedPosition(later);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Assert.That(ComposedPosition(later).ToSeconds(), Is.EqualTo(uncut.ToSeconds()).Within(0.01));
    }

    // The back piece holds and shows what the uncut clip did, with a fixed rate or key frames on it (#4913).
    [TestCase(false)]
    [TestCase(true)]
    public void Split_SteppedMotion_HoldsTheTimesTheUncutClipHeld(bool keyframed)
    {
        // Key frames count from their element's start only in a scene of a project, as in the app.
        var project = new Project();
        new TestHierarchicalRoot().HierarchicalChildren.Add(project);
        project.Items.Add(_harness.Scene);
        var effect = new SteppedMotion { FrameRate = { Value = 12f } };
        if (keyframed)
        {
            var animation = new KeyFrameAnimation<float>();
            animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 12f }, Easing = { Value = new LinearEasing() } });
            animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(3) }, Value = { Value = 5f }, Easing = { Value = new LinearEasing() } });
            effect.FrameRate.SetKeyFrameAnimation(animation);
        }
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), new RectShape { FilterEffect = { Value = effect } });
        var rate = new Rational(30);
        MediaTime[] times = [.. Enumerable.Range(31, 89).Select(frame => MediaTime.FromFrames(frame, rate))];
        (MediaTime, bool)[] uncut = SteppedMotionSamples(times);

        // 1.033 s is off the 12 fps grid.
        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(31, rate));

        Assert.That(SteppedMotionSamples(times), Is.EqualTo(uncut));
    }

    // A step held from before the back piece's start reads the video where the uncut clip read it, not from its end.
    [Test]
    public void Split_SteppedMotionOnVideo_HoldsTheSourceTimesTheUncutClipHeld()
    {
        var video = new SourceVideo
        {
            Source = { Value = TrimTestMedia.CreateVideoSource(10) },
            FilterEffect = { Value = new SteppedMotion { FrameRate = { Value = 2f } } },
        };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(10), video);
        MediaTime[] times = [MediaTime.FromSeconds(1.2), MediaTime.FromSeconds(1.4), MediaTime.FromSeconds(1.6)];
        MediaTime[] uncut = HeldVideoPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1.1));

        Assert.Multiple(() =>
        {
            Assert.That(uncut, Is.EqualTo(new[] { MediaTime.FromSeconds(1), MediaTime.FromSeconds(1), MediaTime.FromSeconds(1.5) }));
            Assert.That(HeldVideoPositions(times), Is.EqualTo(uncut));
        });
    }

    // A clip no split continued keeps today's mapping when a time controller shifts its video back before its start.
    [Test]
    public void SteppedMotionOnAVideoShiftedBackByATimeController_KeepsTheEndRelativeTime()
    {
        var video = new SourceVideo
        {
            Source = { Value = TrimTestMedia.CreateVideoSource(10) },
            FilterEffect = { Value = new SteppedMotion { FrameRate = { Value = 2f } } },
        };
        var controller = new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-2) } };
        AddElement(MediaTime.Zero, MediaTime.FromSeconds(10), video, controller);

        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        var controlled = compositor.EvaluateGraphics(MediaTime.FromSeconds(1.1)).Objects.OfType<DrawableTimeController.Resource>().Single();
        var target = (SourceVideo.Resource)controlled.Target!;
        FilterEffectInputSample sample = ((SteppedMotion.Resource)target.FilterEffect!).Sample!;
        var held = (SourceVideo.Resource)sample.Resource!;

        Assert.Multiple(() =>
        {
            Assert.That(sample.Time, Is.EqualTo(MediaTime.FromSeconds(-1)));
            Assert.That(held.RequestedPosition + held.OffsetPosition, Is.EqualTo(MediaTime.FromSeconds(9)));
        });
    }

    // A split moves the grid only where the drawable moves with the cut: not for a child keeping its own start.
    [Test]
    public void Split_SteppedMotion_ShiftsTheGridOnlyWhereTheDrawableMovesWithTheCut()
    {
        var follower = new RectShape { FilterEffect = { Value = new SteppedMotion() } };
        var anchored = new RectShape { FilterEffect = { Value = new SteppedMotion() } };
        var decorated = new RectShape { FilterEffect = { Value = new SteppedMotion() } };
        var group = new DrawableGroup { Children = { follower, anchored, new DrawableDecorator { Children = { decorated } } } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        anchored.IsTimeAnchor.Value = true;
        anchored.TimeRange.Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(4));

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1.1));

        var back = BackObject<DrawableGroup>(_harness.Scene.Children.Single(child => child != element));
        Assert.Multiple(() =>
        {
            Assert.That(GridOffset(back.Children[0]), Is.EqualTo(MediaTime.FromSeconds(1.1)));
            Assert.That(back.Children[1].Start, Is.EqualTo(MediaTime.Zero));
            Assert.That(GridOffset(back.Children[1]), Is.EqualTo(MediaTime.Zero));
            Assert.That(GridOffset(((DrawableDecorator)back.Children[2]).Children[0]), Is.EqualTo(MediaTime.FromSeconds(1.1)));
        });

        static MediaTime GridOffset(Drawable drawable) => ((SteppedMotion)drawable.FilterEffect.Value!).GridOffset.Value;
    }

    [TestCase("echo", 45)]
    [TestCase("controller", 45)]
    [TestCase("blur", 45)]
    [TestCase("wide", 3)]
    [TestCase("echo", 3)]
    [TestCase("controller", 3)]
    [TestCase("controller", 3, 200)]
    [TestCase("controller", 45, 200)]
    [TestCase("controller", 45, 50)]
    [TestCase("controller", 9, 50)]
    [TestCase("controller", 15, 100, -1)]
    [TestCase("controller", 45, 100, -1)]
    [TestCase("controller", 45, 100, 0, 4)]
    [TestCase("outer", 45)]
    [TestCase("group", 45)]
    [TestCase("child", 45)]
    [TestCase("anchor", 45)]
    [TestCase("wide", 45)]
    [TestCase("mix", 45)]
    [TestCase("twice", 45)]
    [TestCase("chain", 45)]
    [TestCase("chain", 3)]
    [TestCase("chain", 3, 200)]
    [TestCase("chain", 3, 50)]
    [TestCase("chain", 1)]
    [TestCase("chain", 1, 200)]
    [TestCase("chain", 1, 50)]
    [TestCase("stepChain", 1)]
    [TestCase("triple", 1)]
    [TestCase("triple", 1, 200)]
    [TestCase("triple", 1, 50)]
    [TestCase("keyedBlur", 45)]
    [TestCase("flat", 45)]
    [TestCase("ramp", 45)]
    public void Split_TrailMatchesEveryUncutSample(string kind, int cut, float speed = 100, double offset = 0, float rate = 0)
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        var controller = new DrawableTimeController
        {
            Speed = { Value = speed },
            OffsetPosition = { Value = MediaTime.FromSeconds(offset) },
            FrameRate = { Value = rate }
        };
        if (kind is "flat" or "ramp" or "keyedBlur")
        {
            var keys = TrimTestMedia.CreateSpeedRamp(false);
            if (kind == "flat") ((KeyFrame<float>)keys.KeyFrames[1]).Value.Value = 100;
            video.Speed.SetKeyFrameAnimation(keys);
        }
        var group = new DrawableGroup();
        if (kind is "group" or "child" or "anchor") group.Children.Add(video);
        Drawable owner = kind switch { "outer" => controller, "group" => group, _ => video };
        owner.FilterEffect.Value = kind switch
        {
            "blur" or "keyedBlur" => new MotionBlur(),
            "mix" => new MotionBlur { SourceMix = { Value = 50 } },
            "wide" => new MotionBlur { ShutterAngle = { Value = 3600 }, ShutterPosition = { Value = ShutterPosition.End } },
            "stepChain" => new FilterEffectGroup { Children = { new Echo(), new SteppedMotion() } },
            "triple" => new FilterEffectGroup { Children = { new Echo(), new MotionBlur(), new MotionBlur() } },
            "chain" => new FilterEffectGroup { Children = { new Echo(), new MotionBlur() } },
            _ => new Echo()
        };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), kind switch
        {
            "controller" or "outer" => [video, controller],
            _ when speed != 100 => [video, controller],
            "group" or "child" or "anchor" => [group],
            _ => [video]
        });
        var fps = new Rational(30, 1);
        if (kind == "anchor")
        {
            video.IsTimeAnchor.Value = true;
            video.TimeRange.Value = element.Range;
        }
        var times = FramesFrom(MediaTime.Zero, cut, 120, fps);
        var expected = Read();
        if (kind == "twice")
        {
            _service.Split(_harness.Scene, [element], MediaTime.FromFrames(cut - 2, fps));
            element = Back();
        }
        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(cut, fps));
        Assert.That(Read(), Is.EqualTo(expected));
        if (kind == "anchor")
        {
            var child = BackObject<DrawableGroup>(Back()).Children.Single();
            Assert.That(((Echo)child.FilterEffect.Value!).ContinuedDuration.Value, Is.EqualTo(MediaTime.Zero));
        }

        MediaTime?[][] Read()
        {
            using var compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
            return times.Select(time =>
            {
                var objects = compositor.EvaluateGraphics(time, fps).Objects;
                var root = objects.OfType<DrawableTimeController.Resource>().SingleOrDefault()
                    ?? objects.OfType<Drawable.Resource>().Single();
                var effect = Descendants(root).OfType<Drawable.Resource>().Select(d => d.FilterEffect)
                    .Single(f => f is Echo.Resource or MotionBlur.Resource or FilterEffectGroup.Resource { Children.Count: > 0 });
                return Positions(effect!).ToArray();
            }).ToArray();
        }

        static IEnumerable<MediaTime?> Positions(FilterEffect.Resource effect, int? index = null)
        {
            if (effect is FilterEffectGroup.Resource group)
            {
                index ??= group.Children.Count - 1;
                effect = group.Children[index.Value];
            }
            IEnumerable<FilterEffectInputSample> samples = effect switch
            {
                Echo.Resource echo => echo.TimeSamples.Select(x => x.Sample),
                SteppedMotion.Resource step => [step.Sample!],
                MotionBlur.Resource blur => blur.TimeSamples,
                _ => throw new InvalidOperationException()
            };
            foreach (var sample in samples)
            {
                if (!sample.IsVisible)
                {
                    yield return null;
                    continue;
                }

                var source = SingleResource<SourceVideo.Resource>(sample.Resource!);
                yield return source.RequestedPosition + source.OffsetPosition;
                if (index > 0)
                {
                    foreach (var position in Positions(source.FilterEffect!, index - 1)) yield return position;
                }
            }
        }
    }

    // An effect in front of Echo or Motion Blur that samples by itself keeps the continued trail for every sample
    // taken before the cut. The main copy one or two frames after a cut inside a step is wrong on origin/main too,
    // so samples at or after the cut are left out.
    [TestCase("stepEcho", false, 45)]
    [TestCase("stepEcho", false, 46)]
    [TestCase("stepEcho", true, 45)]
    [TestCase("stepEcho", true, 46)]
    [TestCase("stepBlur", false, 45)]
    [TestCase("stepBlur", false, 46)]
    [TestCase("mixEcho", false, 45)]
    [TestCase("mixEcho", false, 46)]
    public void Split_TrailThroughSamplingEffect_MatchesEveryUncutSampleBeforeTheCut(
        string chain, bool ramp, int cutFrame)
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        var keys = TrimTestMedia.CreateSpeedRamp(false);
        if (!ramp) ((KeyFrame<float>)keys.KeyFrames[1]).Value.Value = 100;
        video.Speed.SetKeyFrameAnimation(keys);
        video.FilterEffect.Value = chain switch
        {
            "stepEcho" => new FilterEffectGroup { Children = { new SteppedMotion(), new Echo() } },
            "stepBlur" => new FilterEffectGroup { Children = { new SteppedMotion(), new MotionBlur() } },
            "mixEcho" => new FilterEffectGroup
            {
                Children = { new MotionBlur { SourceMix = { Value = 50 } }, new Echo() }
            },
            _ => throw new InvalidOperationException()
        };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        var fps = new Rational(30);
        MediaTime cut = MediaTime.FromFrames(cutFrame, fps);
        MediaTime[] times = FramesFrom(MediaTime.Zero, cutFrame, 120, fps);
        var expected = Read();
        _service.Split(_harness.Scene, [element], cut);
        var actual = Read();
        for (int i = 0; i < times.Length; i++)
        {
            Assert.That(actual[i], Is.EqualTo(expected[i]),
                $"Frame {cutFrame + i}, chain {chain}, ramp {ramp}");
        }

        (MediaTime Time, MediaTime? Position)[][] Read()
        {
            using var compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
            return times.Select(time =>
            {
                var objects = compositor.EvaluateGraphics(time, fps).Objects;
                var root = objects.OfType<Drawable.Resource>().Single();
                var effect = Descendants(root).OfType<Drawable.Resource>().Select(d => d.FilterEffect)
                    .Single(f => f is Echo.Resource or MotionBlur.Resource or FilterEffectGroup.Resource { Children.Count: > 0 });
                return SamplingEffectInputs(effect!, cut).ToArray();
            }).ToArray();
        }
    }

    // Under a frame-rate controller a cut inside a step keeps the main picture at the step the uncut element showed,
    // and a cut on its grid keeps every sample.
    [TestCase(false)]
    [TestCase(true)]
    public void Split_TrailUnderAFrameRateController_KeepsTheStepAtTheCut(bool blur)
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        var keys = TrimTestMedia.CreateSpeedRamp(false);
        ((KeyFrame<float>)keys.KeyFrames[1]).Value.Value = 100;
        video.Speed.SetKeyFrameAnimation(keys);
        video.FilterEffect.Value = blur ? new MotionBlur() : new Echo();
        var controller = new DrawableTimeController { FrameRate = { Value = 8f } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video, controller);
        _harness.History.Commit("Setup");
        var fps = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 45, 120, fps);
        var uncut = Read();
        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(47, fps));
        var actual = Read();
        const int at47 = 47 - 45;
        const int at48 = 48 - 45;
        MediaTime oneAndAHalfSeconds = MediaTime.FromSeconds(1.5);
        if (blur)
        {
            Assert.Multiple(() =>
            {
                Assert.That(actual[at47], Has.All.Matches<(MediaTime Time, MediaTime Position)>(
                    x => x.Position == oneAndAHalfSeconds), "Frame 47 main copy");
                Assert.That(actual[at48], Has.All.Matches<(MediaTime Time, MediaTime Position)>(
                    x => x.Position == oneAndAHalfSeconds), "Frame 48 main copy");
            });
        }
        else
        {
            Assert.Multiple(() =>
            {
                Assert.That(actual[at47][0].Position, Is.EqualTo(oneAndAHalfSeconds), "Frame 47 main copy");
                Assert.That(actual[at48][0].Position, Is.EqualTo(oneAndAHalfSeconds), "Frame 48 main copy");
            });
        }

        _harness.History.Undo();
        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(45, fps));
        Assert.That(Read(), Is.EqualTo(uncut));

        (MediaTime Time, MediaTime Position)[][] Read()
        {
            using var compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
            return times.Select(time =>
            {
                var root = compositor.EvaluateGraphics(time, fps).Objects.OfType<DrawableTimeController.Resource>().Single();
                var source = SingleResource<SourceVideo.Resource>(root);
                IEnumerable<FilterEffectInputSample> samples = source.FilterEffect switch
                {
                    Echo.Resource echo => echo.TimeSamples.Select(x => x.Sample),
                    MotionBlur.Resource motion => motion.TimeSamples,
                    _ => throw new InvalidOperationException()
                };
                return samples.Select(sample =>
                {
                    var picture = (SourceVideo.Resource)sample.Resource!;
                    return (sample.Time, picture.RequestedPosition + picture.OffsetPosition);
                }).ToArray();
            }).ToArray();
        }
    }

    // A plain video and one with only Stepped Motion keep the clamped playback of 71939a47f under a frame-rate
    // controller whose cut falls inside a step.
    [TestCase(false)]
    [TestCase(true)]
    public void Split_PlainAndSteppedVideoUnderAFrameRateController_KeepTodaysPlayback(bool stepped)
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        var keys = TrimTestMedia.CreateSpeedRamp(false);
        ((KeyFrame<float>)keys.KeyFrames[1]).Value.Value = 100;
        video.Speed.SetKeyFrameAnimation(keys);
        if (stepped) video.FilterEffect.Value = new SteppedMotion();
        var controller = new DrawableTimeController { FrameRate = { Value = 8f } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video, controller);
        var fps = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 47, 120, fps);
        MediaTime[] sampleTimes = ReadSampleTimes();
        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(47, fps));
        Element back = Back();
        SourceVideo backVideo = BackObject<SourceVideo>(back);
        var shifted = (KeyFrameAnimation<float>)backVideo.Speed.GetKeyFrameAnimation()!;
        using var integral = new SpeedIntegrator();
        MediaTime[] actual = ReadPositions();
        for (int i = 0; i < times.Length; i++)
        {
            MediaTime local = sampleTimes[i] - back.Start.Value;
            MediaTime expected = backVideo.OffsetPosition.Value + integral.Integrate(local, shifted);
            Assert.That(actual[i], Is.EqualTo(expected),
                $"Frame {47 + i}, stepped {stepped}, actual {actual[i].ToSeconds()}s expected {expected.ToSeconds()}s");
        }

        Assert.That(actual[0].ToSeconds(), Is.EqualTo(1.5).Within(1e-6), "Frame 47");
        Assert.That(actual[1].ToSeconds(), Is.EqualTo(1.5).Within(1e-6), "Frame 48");

        MediaTime[] ReadSampleTimes()
        {
            using var compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
            return times.Select(time =>
            {
                var root = compositor.EvaluateGraphics(time, fps).Objects.OfType<DrawableTimeController.Resource>().Single();
                var source = SingleResource<SourceVideo.Resource>(root);
                if (!stepped) return source.RequestedPosition + source.OffsetPosition;
                var step = (SteppedMotion.Resource)source.FilterEffect!;
                return step.Sample!.Time;
            }).ToArray();
        }

        MediaTime[] ReadPositions()
        {
            using var compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
            return times.Select(time =>
            {
                var root = compositor.EvaluateGraphics(time, fps).Objects.OfType<DrawableTimeController.Resource>().Single();
                var source = SingleResource<SourceVideo.Resource>(root);
                if (stepped)
                {
                    var step = (SteppedMotion.Resource)source.FilterEffect!;
                    source = (SourceVideo.Resource)step.Sample!.Resource!;
                }
                return source.RequestedPosition + source.OffsetPosition;
            }).ToArray();
        }
    }

    // With keyed speed, Echo or Motion Blur on the controller itself keeps the trail at the cut, as 71939a47f does:
    // the main copy equals the uncut one at the cut frame, and no sample is further from the uncut one than that
    // cut picture is.
    [TestCase("echo", "wait", 45)]
    [TestCase("blur", "wait", 45)]
    [TestCase("echo", "frameRate", 47)]
    [TestCase("blur", "frameRate", 47)]
    public void Split_EffectOnController_KeyedSpeed_KeepsTheCutPicture(
        string effectName, string mode, int cutFrame)
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        var keys = TrimTestMedia.CreateSpeedRamp(false);
        ((KeyFrame<float>)keys.KeyFrames[1]).Value.Value = 100;
        video.Speed.SetKeyFrameAnimation(keys);
        var controller = new DrawableTimeController();
        if (mode == "wait") controller.OffsetPosition.Value = MediaTime.FromSeconds(-1);
        else controller.FrameRate.Value = 8f;
        controller.FilterEffect.Value = effectName == "echo" ? new Echo() : new MotionBlur();
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video, controller);
        var fps = new Rational(30);
        MediaTime cut = MediaTime.FromFrames(cutFrame, fps);
        MediaTime[] times = FramesFrom(MediaTime.Zero, cutFrame, 120, fps);
        var uncut = Read();
        _service.Split(_harness.Scene, [element], cut);
        var actual = Read();
        MediaTime cutPicture = MainCopy(effectName, actual[0]);
        Assert.That(cutPicture, Is.EqualTo(MainCopy(effectName, uncut[0])),
            $"Frame {cutFrame}, {effectName} on controller, {mode}");
        for (int i = 0; i < times.Length; i++)
        {
            for (int j = 0; j < uncut[i].Length; j++)
            {
                MediaTime original = uncut[i][j].Position!.Value;
                MediaTime position = actual[i][j].Position!.Value;
                Assert.That(Math.Abs((position - original).Flicks),
                    Is.LessThanOrEqualTo(Math.Abs((cutPicture - original).Flicks)),
                    $"Frame {cutFrame + i}, sample {j}, {effectName} on controller, {mode}");
            }
        }

        (MediaTime Time, MediaTime? Position)[][] Read()
        {
            using var compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
            return times.Select(time =>
            {
                var root = compositor.EvaluateGraphics(time, fps).Objects.OfType<DrawableTimeController.Resource>().Single();
                var effect = Descendants(root).OfType<Drawable.Resource>().Select(d => d.FilterEffect)
                    .Single(f => f is Echo.Resource or MotionBlur.Resource);
                return SamplingEffectInputs(effect!).ToArray();
            }).ToArray();
        }

        static MediaTime MainCopy(string effectName, (MediaTime Time, MediaTime? Position)[] samples)
        {
            if (effectName == "echo") return samples[0].Position!.Value;
            long sum = samples.Sum(x => x.Position!.Value.Flicks);
            return new MediaTime(sum / samples.Length);
        }
    }

    // Echo and Motion Blur on the controller itself with a constant video speed (no speed keys) match the uncut
    // element under a wait and a frame-rate controller, on and off the frame grid.
    [TestCase("echo", "wait", 100f, 15)]
    [TestCase("echo", "wait", 100f, 45)]
    [TestCase("echo", "wait", 200f, 15)]
    [TestCase("echo", "wait", 200f, 45)]
    [TestCase("blur", "wait", 100f, 15)]
    [TestCase("blur", "wait", 100f, 45)]
    [TestCase("blur", "wait", 200f, 15)]
    [TestCase("blur", "wait", 200f, 45)]
    [TestCase("echo", "frameRate", 100f, 45)]
    [TestCase("echo", "frameRate", 100f, 47)]
    [TestCase("echo", "frameRate", 200f, 45)]
    [TestCase("echo", "frameRate", 200f, 47)]
    [TestCase("blur", "frameRate", 100f, 45)]
    [TestCase("blur", "frameRate", 100f, 47)]
    [TestCase("blur", "frameRate", 200f, 45)]
    [TestCase("blur", "frameRate", 200f, 47)]
    public void Split_EffectOnControllerWithoutSpeedKeys_MatchesUncut(
        string effectName, string mode, float speed, int cutFrame)
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo(speed: speed);
        var controller = new DrawableTimeController();
        if (mode == "wait") controller.OffsetPosition.Value = MediaTime.FromSeconds(-1);
        else controller.FrameRate.Value = 8f;
        controller.FilterEffect.Value = effectName == "echo" ? new Echo() : new MotionBlur();
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video, controller);
        var fps = new Rational(30);
        MediaTime cut = MediaTime.FromFrames(cutFrame, fps);
        MediaTime[] times = FramesFrom(MediaTime.Zero, cutFrame, 120, fps);
        var expected = Read();
        _service.Split(_harness.Scene, [element], cut);
        var actual = Read();
        for (int i = 0; i < times.Length; i++)
        {
            for (int j = 0; j < expected[i].Length; j++)
            {
                // 71939a47f does not reach the uncut value only where the split reads a few negative flicks and the
                // uncut element reads the same position back from the end of the file; pin the non-negative samples.
                if (actual[i][j].Position is { } position && position < MediaTime.Zero) continue;
                Assert.That(actual[i][j], Is.EqualTo(expected[i][j]),
                    $"Frame {cutFrame + i}, sample {j}, {effectName} on controller, {mode}, speed {speed}");
            }
        }

        (MediaTime Time, MediaTime? Position)[][] Read()
        {
            using var compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
            return times.Select(time =>
            {
                var root = compositor.EvaluateGraphics(time, fps).Objects.OfType<DrawableTimeController.Resource>().Single();
                var effect = Descendants(root).OfType<Drawable.Resource>().Select(d => d.FilterEffect)
                    .Single(f => f is Echo.Resource or MotionBlur.Resource);
                return SamplingEffectInputs(effect!).ToArray();
            }).ToArray();
        }
    }

    // Stepped Motion alone on keyed video holds the picture at the cut for the two frames its stepped time is before
    // the cut. The split values are those of 71939a47f.
    [TestCase(false)]
    [TestCase(true)]
    public void Split_SteppedMotionWithoutController_KeepsTheClippedStepAtTheCut(bool ramp)
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        var keys = TrimTestMedia.CreateSpeedRamp(false);
        if (!ramp) ((KeyFrame<float>)keys.KeyFrames[1]).Value.Value = 100;
        video.Speed.SetKeyFrameAnimation(keys);
        video.FilterEffect.Value = new SteppedMotion();
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        var fps = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 46, 120, fps);
        MediaTime[] uncut = HeldVideoPositions(times);
        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(46, fps));
        MediaTime[] actual = HeldVideoPositions(times);
        MediaTime clipped = new MediaTime(ramp ? 1164867200L : 1081920000L);
        Assert.Multiple(() =>
        {
            Assert.That(actual[..2], Is.EqualTo(new[] { clipped, clipped }), "Frames 46 and 47");
            Assert.That(actual[2..], Is.EqualTo(uncut[2..]), "Frames 48 to 119");
        });
    }

    [Test]
    [NonParallelizable]
    public void Split_TrailOnMovingShape_PreservesLocalTransformAndPixels()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            PutSceneInAProject();
            var move = new TranslateTransform();
            MotionBlurTests.Animate(move.X, -192, 112);
            var shape = new RectShape
            {
                Width = { Value = 12 },
                Height = { Value = 64 },
                Fill = { Value = new SolidColorBrush(Colors.White) },
                Transform = { Value = move },
                FilterEffect = { Value = new Echo() }
            };
            var background = _harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), 0);
            background.AddObject(new RectShape
            {
                Width = { Value = 100 },
                Height = { Value = 100 },
                Fill = { Value = new SolidColorBrush(Colors.Black) }
            });
            var element = _harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), 1);
            element.AddObject(shape);
            var cut = MediaTime.FromSeconds(1.5);
            using Bitmap expected = Render(out var before);
            Assert.That(before, Has.Length.EqualTo(4));
            _service.Split(_harness.Scene, [element], cut);
            using Bitmap actual = Render(out var after);
            Assert.That(after, Is.EqualTo(before));
            Assert.That(ImageMetrics.MaximumAbsoluteErrorPerChannel(expected, actual), Is.EqualTo(default(RgbaMaximumError)));

            Bitmap Render(out float[] positions)
            {
                using var renderer = new SceneRenderer(_harness.Scene, new SceneRenderServices(TestFonts.Manager, _decoders), RenderIntent.Delivery);
                var frame = renderer.Compositor.EvaluateGraphics(cut, new Rational(30, 1));
                var rect = frame.Objects.OfType<RectShape.Resource>().Single(x => x.FilterEffect is Echo.Resource);
                var echo = (Echo.Resource)rect.FilterEffect!;
                positions = echo.TimeSamples.Where(x => x.Sample.IsVisible)
                    .Select(x => x.Sample.Resource!.Transform!.Matrix.M31).ToArray();
                renderer.Render(frame);
                return renderer.Snapshot();
            }
        });
    }

    [Test]
    public void Split_KeyedVideoInControllerWait(
        [Values("plain", "echo", "blur", "step")] string effect, [Values] bool ramp, [Values(15, 45)] int frame)
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        var keys = TrimTestMedia.CreateSpeedRamp(false);
        if (!ramp) ((KeyFrame<float>)keys.KeyFrames[1]).Value.Value = 100;
        video.Speed.SetKeyFrameAnimation(keys);
        video.FilterEffect.Value = effect switch
        {
            "echo" => new Echo(),
            "blur" => new MotionBlur(),
            "step" => new SteppedMotion(),
            _ => null
        };
        var wait = MediaTime.FromSeconds(1);
        var controller = new DrawableTimeController { OffsetPosition = { Value = -wait } };
        var element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video, controller);
        var fps = new Rational(30);
        var times = FramesFrom(MediaTime.Zero, frame, 120, fps);
        var cut = times[0];
        var uncut = Read();
        _service.Split(_harness.Scene, [element], cut);
        var back = BackObject<SourceVideo>(Back());
        var shifted = (KeyFrameAnimation<float>)back.Speed.GetKeyFrameAnimation()!;
        using var integral = new SpeedIntegrator();
        // The split measures the offset with negative local times clamped to zero.
        // Until the controller reaches the new start, playback used to hold this picture.
        var offset = integral.Integrate(cut - wait, keys);
        Assert.That(back.OffsetPosition.Value, Is.EqualTo(offset));
        var actual = Read();
        for (int i = 0; i < times.Length; i++)
        {
            for (int j = 0; j < actual[i].Length; j++)
            {
                var (time, position) = actual[i][j];
                var baseline = offset + integral.Integrate(time - cut, shifted);
                var original = uncut[i][j].Position;
                if (effect is "plain" or "step" || baseline == original)
                    Assert.That(position, Is.EqualTo(baseline), $"Frame {frame + i}, sample {j}");
                else
                    Assert.That(Math.Abs((position - original).Flicks), Is.LessThanOrEqualTo(Math.Abs((baseline - original).Flicks)),
                        $"Frame {frame + i}, sample {j}, position {position}, uncut {original}");
            }
        }

        (MediaTime Time, MediaTime Position)[][] Read()
        {
            using var compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
            return times.Select(time =>
            {
                var root = compositor.EvaluateGraphics(time, fps).Objects.OfType<DrawableTimeController.Resource>().Single();
                var source = SingleResource<SourceVideo.Resource>(root);
                if (source.FilterEffect == null)
                    return new[] { (time - wait, source.RequestedPosition + source.OffsetPosition) };
                IEnumerable<FilterEffectInputSample> samples = source.FilterEffect switch
                {
                    Echo.Resource echo => echo.TimeSamples.Select(x => x.Sample),
                    MotionBlur.Resource blur => blur.TimeSamples,
                    SteppedMotion.Resource step => [step.Sample!],
                    _ => throw new InvalidOperationException()
                };
                return samples.Select(sample =>
                {
                    var picture = (SourceVideo.Resource)sample.Resource!;
                    return (sample.Time, picture.RequestedPosition + picture.OffsetPosition);
                }).ToArray();
            }).ToArray();
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Split_PortalTrailUsesItsOwnLaneAfterAllElementsMove(bool slide)
    {
        PutSceneInAProject();
        var scene = _harness.Scene;
        var start = MediaTime.FromSeconds(5);
        var cut = MediaTime.FromSeconds(6.5);
        var video = CreateGroupedVideo(offset: slide ? 3 : 2);
        video.FilterEffect.Value = new Echo();
        var portal = new PortalObject { Count = { Value = 1 }, Clear = { Value = !slide } };
        var controller = new DrawableTimeController
        {
            Speed = { Value = slide ? 200 : 100 },
            OffsetPosition = { Value = MediaTime.FromSeconds(0.5) }
        };
        var upper = AddElement(start, MediaTime.FromSeconds(4), slide ? [portal, video, controller] : [portal, controller]);
        var lower = _harness.AddElement(start, MediaTime.FromSeconds(4), 1);
        lower.AddObject(slide ? new SourceSound { OffsetPosition = { Value = MediaTime.FromSeconds(3) } } : video);
        _harness.History.Commit("Setup");
        var resize = new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders);
        if (slide) _service.Split(scene, [upper, lower], MediaTime.FromSeconds(6));
        _service.Split(scene, [Last(0), Last(1)], cut);
        var first = Last(0);
        var second = Last(1);
        var echo = (Echo)BackObject<SourceVideo>(slide ? first : second).FilterEffect.Value!;
        var before = MediaTime.FromSeconds(slide ? 3 : 1.5);
        Assert.That(echo.ContinuedDuration.Value, Is.EqualTo(before));
        var delta = MediaTime.FromSeconds(slide ? -0.2 : 0.2);
        if (slide)
        {
            Element Middle(int layer) => scene.Children.Single(e => e.Start.Value == MediaTime.FromSeconds(6) && e.ZIndex.Value == layer);
            Assert.That(resize.Slide(scene, [new ElementSlideLane(upper, [Middle(0)], first),
                new ElementSlideLane(lower, [Middle(1)], second)], delta), Is.True);
        }
        else
        {
            Assert.That(resize.Roll(scene, [new(upper, first), new(lower, second)], delta), Is.True);
        }

        Assert.That(first.Start.Value, Is.EqualTo(cut + delta));
        Assert.That(echo.ContinuedDuration.Value, Is.EqualTo(MediaTime.FromSeconds(slide ? 2.6 : 1.7)));
        _harness.History.Undo();
        Assert.That(first.Start.Value, Is.EqualTo(cut));
        Assert.That(second.Start.Value, Is.EqualTo(cut));
        Assert.That(echo.ContinuedDuration.Value, Is.EqualTo(before));

        Element Last(int layer) => scene.Children.Where(e => e.ZIndex.Value == layer).MaxBy(e => e.Start.Value)!;
    }

    // Zero selects a plain video rolled to or past its original start. The keyed controller ramps from 160%.
    [TestCase(0, 0)]
    [TestCase(0, -0.5)]
    [TestCase(200, 0)]
    [TestCase(50, 0)]
    [TestCase(200, 0, true)]
    [TestCase(200, 0.05)]
    [TestCase(160, 0)]
    public void Split_TrailAfterMovingCut(int speed, double offset, bool slide = false)
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        video.FilterEffect.Value = new Echo { Count = { Value = 7 } };
        var scene = _harness.Scene;
        var start = MediaTime.FromSeconds(5);
        var cut = start + MediaTime.FromSeconds(speed == 0 ? 1.5 : 0.1);
        var target = speed == 0 ? cut : start + MediaTime.FromFrames(slide ? 7 : speed == 50 ? 5 : 6, new Rational(30));
        var controller = new DrawableTimeController
        {
            Speed = { Value = speed },
            OffsetPosition = { Value = MediaTime.FromSeconds(offset) }
        };
        if (speed == 160)
        {
            var keys = TrimTestMedia.CreateSpeedRamp(false);
            ((KeyFrame<float>)keys.KeyFrames[0]).Value.Value = speed;
            controller.Speed.SetKeyFrameAnimation(keys);
        }
        if (speed == 0) video.OffsetPosition.Value = MediaTime.FromSeconds(3);
        var front = AddElement(start, MediaTime.FromSeconds(4), speed == 0 ? [video] : [video, controller]);
        _harness.History.Commit("Setup");
        var expected = Read(target);
        _service.Split(scene, [front], cut);
        var back = Back();
        var resize = new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders);
        if (speed == 0)
        {
            resize.Resize(scene, [new(front, start - MediaTime.FromSeconds(1), MediaTime.FromSeconds(2.5), front.ZIndex.Value)]);
            Roll(start + MediaTime.FromSeconds(offset));
        }
        Element? middle = null;
        if (slide)
        {
            middle = back;
            _service.Split(scene, [middle], cut + MediaTime.FromFrames(1, new Rational(30)));
            back = Back();
        }

        var previousStart = back.Start.Value;
        var previousDuration = History(back);
        if (middle != null)
        {
            Assert.That(resize.Slide(scene, [new ElementSlideLane(front, [middle], back)], target - back.Start.Value), Is.True);
        }
        else
        {
            Roll(target);
        }
        Assert.That(back.Start.Value, Is.EqualTo(target));
        Assert.That(Read(target), Is.EqualTo(expected));
        _harness.History.Undo();
        Assert.That(back.Start.Value, Is.EqualTo(previousStart));
        Assert.That(History(back), Is.EqualTo(previousDuration));
        if (speed == 0)
        {
            var json = CoreSerializer.SerializeToJsonObject(back);
            var restored = (Element)CoreSerializer.DeserializeFromJsonObject(json, typeof(Element));
            Assert.That(History(restored), Is.EqualTo(previousDuration));
            _service.Split(scene, [back], target);
            Assert.That(History(Back()), Is.EqualTo(target - start));
            Assert.That(Read(target), Is.EqualTo(expected));

            var second = MediaTime.FromSeconds(1);
            var previous = AddElement(MediaTime.Zero, second, new RectShape());
            var unsplit = AddElement(second, second, new RectShape { FilterEffect = { Value = new Echo() } });
            _harness.History.Commit("Add neighbours");
            Assert.That(resize.Roll(scene, [new(previous, unsplit)], MediaTime.FromSeconds(0.1)), Is.True);
            Assert.That(CoreSerializer.SerializeToJsonObject(unsplit).ToString(), Does.Not.Contain(nameof(Echo.ContinuedDuration)));
        }

        static MediaTime History(Element piece)
            => ((Echo)BackObject<SourceVideo>(piece).FilterEffect.Value!).ContinuedDuration.Value;

        void Roll(MediaTime time)
        {
            Assert.That(resize.Roll(scene, [new(front, back)], time - back.Start.Value), Is.True);
            Assert.That(back.Start.Value, Is.EqualTo(time));
        }

        long?[] Read(MediaTime time)
        {
            using var compositor = TrimTestMedia.CreateCompositor(scene);
            var objects = compositor.EvaluateGraphics(time).Objects;
            var source = speed == 0 ? objects.OfType<SourceVideo.Resource>().Single()
                : SingleResource<SourceVideo.Resource>(objects.OfType<DrawableTimeController.Resource>().Single());
            return ((Echo.Resource)source.FilterEffect!).TimeSamples.Select(x =>
                x.Sample.IsVisible && x.Sample.Resource is SourceVideo.Resource sample
                    ? (sample.RequestedPosition + sample.OffsetPosition).Flicks : (long?)null).ToArray();
        }
    }

    [TestCase("drag")]
    [TestCase("ripple")]
    [TestCase("dragBack")]
    [TestCase("roll")]
    [TestCase("rollBack")]
    [TestCase("rollIn")]
    [TestCase("slide")]
    public void Split_TrailAfterLeftEdgeEdit_MatchesSourcePictures(string edit)
    {
        var video = CreateGroupedVideo();
        video.FilterEffect.Value = new Echo();
        var scene = _harness.Scene;
        var start = MediaTime.FromSeconds(5);
        var duration = MediaTime.FromSeconds(4);
        var cut = start + MediaTime.FromSeconds(edit == "rollIn" ? 0.1 : 1.5);
        var firstFrame = start + MediaTime.FromFrames(1, new Rational(30));
        var early = start + MediaTime.FromSeconds(0.1);
        var later = early + MediaTime.FromSeconds(1);
        var slideCut = start + MediaTime.FromSeconds(1.6);
        var slideStart = start + MediaTime.FromFrames(4, new Rational(30));
        var front = AddElement(start, duration, video);
        _harness.History.Commit("Setup");
        var atCut = Read(cut);
        var atFirstFrame = Read(firstFrame);
        var atEarly = Read(early);
        var atLater = Read(later);
        var atSlideCut = Read(slideCut);
        var atSlideStart = Read(slideStart);
        _service.Split(scene, [front], cut);
        Element back = Back();
        var resize = new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders);
        MediaTime expectedStart = start;
        MediaTime?[] expected = atCut;
        switch (edit)
        {
            case "roll":
                RollTo(firstFrame);
                expectedStart = firstFrame;
                expected = atFirstFrame;
                break;
            case "rollBack":
                RollTo(early);
                Assert.That(Read(early), Is.EqualTo(atEarly));
                RollTo(cut);
                expectedStart = cut;
                break;
            case "rollIn":
                RollTo(later);
                expectedStart = later;
                expected = atLater;
                break;
            case "slide":
                Element middle = back;
                _service.Split(scene, [middle], slideCut);
                back = Back();
                Assert.That(resize.Slide(scene, [new ElementSlideLane(front, [middle], back)], slideStart - slideCut), Is.True);
                expectedStart = slideStart;
                expected = atSlideStart;
                break;
            default:
                if (edit != "ripple")
                {
                    scene.Children.Remove(front);
                    _harness.History.Commit("Remove front");
                }
                resize.Resize(scene, [new(back, start, duration, back.ZIndex.Value)], ripple: edit == "ripple");
                if (edit == "ripple") Assert.That(front.Range.End, Is.EqualTo(start));
                if (edit == "dragBack")
                {
                    resize.Resize(scene, [new(back, cut, start + duration - cut, back.ZIndex.Value)]);
                    expectedStart = cut;
                }
                break;
        }
        Assert.That(back.Start.Value, Is.EqualTo(expectedStart));
        Assert.That(Read(expectedStart), Is.EqualTo(expected));
        _harness.History.Undo();
        var undoStart = edit switch { "rollBack" => early, "dragBack" => start, "slide" => slideCut, _ => cut };
        Assert.That(back.Start.Value, Is.EqualTo(undoStart));
        MediaTime?[] undoExpected = edit switch { "rollBack" => atEarly, "slide" => atSlideCut, _ => atCut };
        Assert.That(Read(undoStart), Is.EqualTo(undoExpected));

        void RollTo(MediaTime time)
            => Assert.That(resize.Roll(scene, [new(front, back)], time - back.Start.Value), Is.True);

        MediaTime?[] Read(MediaTime time)
        {
            using var compositor = TrimTestMedia.CreateCompositor(scene);
            var source = (SourceVideo.Resource)compositor.EvaluateGraphics(time).Objects.Single();
            return ((Echo.Resource)source.FilterEffect!).TimeSamples.Select(x =>
                x.Sample.IsVisible && x.Sample.Resource is SourceVideo.Resource sample
                    ? sample.RequestedPosition + sample.OffsetPosition : (MediaTime?)null).ToArray();
        }
    }

    // Each cut rounds the duration, so two cuts in the wait can leave it a flick short of the controller's clock.
    [TestCase(2, 5)]
    [TestCase(10, 15)]
    public void Split_TrailUnderAController_BeginsOnItsFrameAfterTwoCutsInTheWait(int first, int second)
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        video.FilterEffect.Value = new Echo();
        var controller = new DrawableTimeController
        {
            Speed = { Value = 66.7f },
            OffsetPosition = { Value = MediaTime.FromSeconds(-1) }
        };
        var fps = new Rational(30, 1);
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video, controller);
        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(first, fps));
        _service.Split(_harness.Scene, [Back()], MediaTime.FromFrames(second, fps));

        using var compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        var root = compositor.EvaluateGraphics(MediaTime.FromSeconds(1), fps).Objects.OfType<DrawableTimeController.Resource>().Single();
        var echo = (Echo.Resource)SingleResource<SourceVideo.Resource>(root).FilterEffect!;
        var current = SingleResource<SourceVideo.Resource>(echo.TimeSamples[0].Sample.Resource!);
        Assert.That((current.RequestedPosition + current.OffsetPosition).Flicks, Is.EqualTo(0).Within(2));
    }

    [Test]
    public void Split_Trail_RespectsOriginalStartToTheFlick()
    {
        var video = CreateGroupedVideo();
        video.FilterEffect.Value = new Echo { Interval = { Value = -0.25f } };
        var element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        var cut = MediaTime.FromSeconds(0.25);
        MediaTime[] times = [cut, cut + new MediaTime(1), cut + cut - new MediaTime(1), cut + cut];
        var expected = Read();
        _service.Split(_harness.Scene, [element], cut);
        Assert.That(Read(), Is.EqualTo(expected));

        MediaTime?[][] Read()
        {
            using var compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
            return times.Select(time =>
            {
                var video = (SourceVideo.Resource)compositor.EvaluateGraphics(time).Objects.Single();
                return ((Echo.Resource)video.FilterEffect!).TimeSamples.Select(x =>
                    x.Sample.IsVisible && x.Sample.Resource is SourceVideo.Resource source
                        ? source.RequestedPosition + source.OffsetPosition : (MediaTime?)null).ToArray();
            }).ToArray();
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Split_Trail_OnlyBackPieceSavesItsHistory(bool blur)
    {
        var shape = new RectShape { FilterEffect = { Value = blur ? new MotionBlur() : new Echo() } };
        var element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), shape);
        _harness.History.Commit("Setup");
        const string key = nameof(Echo.ContinuedDuration);
        Assert.That(CoreSerializer.SerializeToJsonObject(element).ToString(), Does.Not.Contain(key));
        var cut = MediaTime.FromSeconds(1.5);
        _service.Split(_harness.Scene, [element], cut);
        Assert.That(CoreSerializer.SerializeToJsonObject(element).ToString(), Does.Not.Contain(key));
        var json = CoreSerializer.SerializeToJsonObject(Back());
        Assert.That(json.ToString(), Does.Contain(key));
        var restored = (Element)CoreSerializer.DeserializeFromJsonObject(json, typeof(Element));
        Assert.That(Duration(restored), Is.EqualTo(cut));
        _harness.History.Undo();
        Assert.That(_harness.Scene.Children, Has.Count.EqualTo(1));
        _harness.History.Redo();
        Assert.That(Duration(Back()), Is.EqualTo(cut));

        static MediaTime Duration(Element piece)
            => ((IContinuedInput)BackObject<RectShape>(piece).FilterEffect.Value!).ContinuedDuration.Value;
    }

    private static IEnumerable<FilterEffectInputSample> SamplingEffectSamples(FilterEffect.Resource effect)
    {
        switch (effect)
        {
            case Echo.Resource echo:
                return echo.TimeSamples.Select(x => x.Sample);
            case MotionBlur.Resource blur:
                var sourceSample = (FilterEffectInputSample?)typeof(MotionBlur.Resource)
                    .GetField("_sourceSample", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(blur);
                return sourceSample == null ? blur.TimeSamples : [.. blur.TimeSamples, sourceSample];
            case SteppedMotion.Resource step:
                return step.Sample is { } sample ? [sample] : [];
            default:
                throw new InvalidOperationException($"Unexpected effect {effect.GetType().Name}.");
        }
    }

    // Every sample of the effect chain down to the source pictures. Samples whose time is at or after before are
    // skipped at the outermost effect, keeping a main copy that does not continue.
    private static IEnumerable<(MediaTime Time, MediaTime? Position)> SamplingEffectInputs(
        FilterEffect.Resource effect, MediaTime? before = null)
    {
        if (effect is FilterEffectGroup.Resource group)
        {
            if (group.Children.Count == 0) yield break;
            effect = group.Children[^1];
        }

        foreach (FilterEffectInputSample sample in SamplingEffectSamples(effect))
        {
            if (before is { } limit && sample.Time >= limit) continue;
            foreach (var item in SampleTree(sample)) yield return item;
        }

        static IEnumerable<(MediaTime Time, MediaTime? Position)> SampleTree(FilterEffectInputSample sample)
        {
            if (!sample.IsVisible)
            {
                yield return (sample.Time, null);
                yield break;
            }

            var source = SingleResource<SourceVideo.Resource>(sample.Resource!);
            yield return (sample.Time, source.RequestedPosition + source.OffsetPosition);
            if (source.FilterEffect is not null)
            {
                foreach (var item in SamplingEffectInputs(source.FilterEffect)) yield return item;
            }
        }
    }

    // The source time of the video sample that Stepped Motion holds at each of the times.
    private MediaTime[] HeldVideoPositions(MediaTime[] times)
    {
        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        return [.. times.Select(time =>
        {
            var video = (Drawable.Resource)compositor.EvaluateGraphics(time).Objects.Single();
            var held = (SourceVideo.Resource)((SteppedMotion.Resource)video.FilterEffect!).Sample!.Resource!;
            return held.RequestedPosition + held.OffsetPosition;
        })];
    }

    // The time the Stepped Motion of the clip playing at each of the times holds, and whether it shows its content.
    private (MediaTime Time, bool Visible)[] SteppedMotionSamples(MediaTime[] times)
    {
        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        return [.. times.Select(time =>
        {
            var shape = (Drawable.Resource)compositor.EvaluateGraphics(time).Objects.Single();
            FilterEffectInputSample sample = ((SteppedMotion.Resource)shape.FilterEffect!).Sample!;
            return (sample.Time, sample.IsVisible);
        })];
    }

    // The back piece's controller counts frames where the uncut clip's did, stored or expression rate, forward or reversed (#3894).
    [TestCase(false, "0.75", 30, false)]
    [TestCase(true, "0.75", 30, false)]
    [TestCase(false, "10", 31, false)]
    [TestCase(true, "10", 31, false)]
    [TestCase(false, "10", 31, true)]
    public void Split_ControllerFrameRate_ShowsTheFramesTheUncutClipShowed(bool expression, string frameRate, int cutFrame, bool reverse)
    {
        var controller = new DrawableTimeController { Speed = { Value = 200f }, Reverse = { Value = reverse } };
        if (expression) controller.FrameRate.Expression = Expression.Create<float>(frameRate);
        else controller.FrameRate.Value = float.Parse(frameRate, System.Globalization.CultureInfo.InvariantCulture);
        Element element = AddVideoUnder(controller);
        var rate = new Rational(30);
        // Played in reverse at 200%, the 4 s clip reaches the video's start at 2 s, past which the uncut clip reads the end.
        int end = reverse ? 60 : 120;
        MediaTime[] times = [.. Enumerable.Range(cutFrame, end - cutFrame).Select(frame => MediaTime.FromFrames(frame, rate))];
        double[] uncut = ComposedPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(cutFrame, rate));

        Assert.That(ComposedPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    // A clip no split touched keeps today's frames, also where its controller plays from before its start.
    [Test]
    public void ControllerFrameRate_OnAnUnsplitClipShiftedBack_KeepsTodaysFrames()
    {
        AddVideoUnder(new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-2) }, FrameRate = { Value = 2f } });

        Assert.That(ComposedPositions([MediaTime.FromSeconds(1.1), MediaTime.FromSeconds(2.6)]), Is.EqualTo(new[] { 59, 0.5 }).Within(1e-6));
    }

    // The source position, in seconds, that the clip playing at each of the times shows.
    private double[] ComposedPositions(MediaTime[] times)
    {
        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        return [.. times.Select(time =>
        {
            var video = AsVideo(compositor.EvaluateGraphics(time).Objects.OfType<Drawable.Resource>().Single());
            return (video.RequestedPosition + video.OffsetPosition).ToSeconds();
        })];
    }

    // The source position that the video of the active element shows at each of the times.
    private double[] VideoPositions(MediaTime[] times, Func<SourceVideo, bool>? select = null)
    {
        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        return [.. times.Select(time =>
        {
            var root = compositor.EvaluateGraphics(time).Objects.OfType<Drawable.Resource>().Single();
            SourceVideo.Resource video = select is null
                ? SingleResource<SourceVideo.Resource>(root)
                : Descendants(root).OfType<SourceVideo.Resource>()
                    .Single(item => select(item.GetOriginal()!));
            return (video.RequestedPosition + video.OffsetPosition).ToSeconds();
        })];
    }

    // The width the shape beside the video has at each of the times.
    private float[] ShapeWidths(MediaTime[] times)
    {
        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        return [.. times.Select(time =>
        {
            var root = compositor.EvaluateGraphics(time).Objects.OfType<Drawable.Resource>().Single();
            return SingleResource<RectShape.Resource>(root).Width;
        })];
    }

    // The outer controller plays second 1 at 200%, and so the inner one reads its expression at second 2, not at second 1.
    [Test]
    public void Split_ExpressionOnAnInnerController_ContinuesFromTheCut()
    {
        var inner = new DrawableTimeController();
        inner.OffsetPosition.Expression = Expression.Create<MediaTime>("TimeSpan.FromSeconds(Time)");
        Element element = AddVideoUnder(inner, new DrawableTimeController { Speed = { Value = 200f } });
        MediaTime cut = MediaTime.FromSeconds(1);
        Assert.That(ComposedPosition(cut).ToSeconds(), Is.EqualTo(4).Within(0.01), "Before the cut.");

        _service.Split(_harness.Scene, [element], cut);

        Assert.That(ComposedPosition(cut).ToSeconds(), Is.EqualTo(4).Within(0.01), "After the cut.");
    }

    // The back piece reads the other clip where it starts, which only a piece in the scene can do.
    [Test]
    public void SilenceSplit_ControllerOffsetReadingAnotherClip_PlaysOnAcrossTheCut()
    {
        var provider = new SourceSound { OffsetPosition = { Value = MediaTime.FromSeconds(1) } };
        AddElement(MediaTime.FromSeconds(10), MediaTime.FromSeconds(1), provider);
        var controller = new DrawableTimeController { Speed = { Value = 200f } };
        controller.OffsetPosition.Expression = new ReferenceExpression<MediaTime>(provider.Id.Value, nameof(SourceSound.OffsetPosition));
        Element element = AddVideoUnder(controller);
        MediaTime later = MediaTime.FromSeconds(3.5);
        MediaTime uncut = ComposedPosition(later);

        new SilenceSplitService(_harness.History, new Beutl.Configuration.EditorConfig(), decoders: _decoders).Apply(_harness.Scene, element,
            [new TimeRange(MediaTime.FromSeconds(2), MediaTime.FromSeconds(1))], SilenceSplitMode.DeleteSilence, false);

        Assert.That(ComposedPosition(later).ToSeconds(), Is.EqualTo(uncut.ToSeconds()).Within(0.01));
    }

    [Test]
    public void Split_LoopingVideoWithASpeedExpression_KeepsTheWrappedSourcePosition()
    {
        var video = new SourceVideo
        {
            Source = { Value = TrimTestMedia.CreateVideoSource(2) },
            IsLoop = { Value = true },
        };
        video.Speed.Expression = Expression.Create<float>("250");
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2), video);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.That(PlaybackPosition(BackObject<SourceVideo>(back), back.Range.Start).ToSeconds(), Is.EqualTo(0.5).Within(0.01));
    }

    // A child anchored in time keeps its own clock through the cut, so nothing moves it, at any speed.
    [Test]
    public void Split_AnchoredChildWithASpeedExpression_KeepsItsOffset()
    {
        var child = new SourceSound { IsTimeAnchor = { Value = true }, TimeRange = { Value = TimeRange.FromSeconds(2, 4) } };
        child.Speed.Expression = Expression.Create<float>("200");
        var group = new SoundGroup();
        group.Children.Add(child);
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(10), group);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(3));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.That(BackObject<SoundGroup>(back).Children.Single().OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
    }

    [Test]
    public void Split_ControllerWithCloselySpacedSpeedKeys_KeepsTheirOrder()
    {
        var video = new SourceVideo();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = 100 },
        });
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(0.25) },
            Value = { Value = 200 },
        });
        video.Speed.SetKeyFrameAnimation(animation);
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        element.Objects.Add(new DrawableTimeController { Speed = { Value = 50f } });

        Assert.DoesNotThrow(() => _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1)));

        Element back = _harness.Scene.Children.Single(child => child != element);
        IList<IKeyFrame> keys = BackObject<SourceVideo>(back).Speed.GetKeyFrameAnimation()!.KeyFrames;
        Assert.That(keys.Select(key => key.KeyTime.Value),
            Is.EqualTo(new[] { MediaTime.FromSeconds(-0.5), MediaTime.FromSeconds(-0.25) }));
    }

    [Test]
    public void Split_SourcesWithDifferentSpeeds_EachUsesItsOwnIntegral()
    {
        var sound = new SourceSound { Speed = { Value = 200f } };
        var video = new SourceVideo { Speed = { Value = 50f } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2), sound, video);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.Multiple(() =>
        {
            Assert.That(BackObject<SourceSound>(back).OffsetPosition.Value,
                Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(BackObject<SourceVideo>(back).OffsetPosition.Value,
                Is.EqualTo(MediaTime.FromSeconds(0.5)));
        });
    }

    private static SourceVideo CreateGroupedVideo(float speed = 100f, double offset = 0)
        => new()
        {
            Source = { Value = TrimTestMedia.CreateVideoSource(60) },
            Speed = { Value = speed },
            OffsetPosition = { Value = MediaTime.FromSeconds(offset) },
        };

    private static ParticleEmitter CreateEmitter(MediaTime prewarm)
        => new()
        {
            Seed = { Value = 2112 },
            EmissionRate = { Value = 60f },
            Lifetime = { Value = 2f },
            PrewarmDuration = { Value = prewarm },
        };

    private static MediaTime[] FramesFrom(MediaTime start, int firstFrame, int endFrame, Rational rate)
        => [.. Enumerable.Range(firstFrame, endFrame - firstFrame)
            .Select(frame => start + MediaTime.FromFrames(frame, rate))];

    private int[] ParticleCounts(MediaTime[] times)
    {
        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        return [.. times.Select(time =>
        {
            CompositionFrame frame = compositor.EvaluateGraphics(time);
            ParticleEmitter.Resource emitter = SingleResource<ParticleEmitter.Resource>(
                frame.Objects.OfType<Drawable.Resource>().Single());
            return emitter.GetAliveParticles().Length;
        })];
    }

    private int SampledParticleCount(MediaTime time)
    {
        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        CompositionFrame frame = compositor.EvaluateGraphics(time);
        var drawable = frame.Objects.OfType<Drawable.Resource>().Single();
        var stepped = (SteppedMotion.Resource)drawable.FilterEffect!;
        return SingleResource<ParticleEmitter.Resource>(stepped.Sample!.Resource!).GetAliveParticles().Length;
    }

    private Scene CreateInnerScene(MediaTime start, MediaTime elementStart)
    {
        var scene = new Scene(100, 100, "inner")
        {
            Uri = new Uri(Path.Combine(_harness.BasePath, "inner.scene")),
            Start = { Value = start },
            Duration = { Value = MediaTime.FromSeconds(10) },
        };
        var element = new Element
        {
            Start = { Value = elementStart },
            Length = { Value = MediaTime.FromSeconds(10) },
            Uri = new Uri(Path.Combine(_harness.BasePath, $"{Guid.NewGuid():N}.inner.belm")),
        };
        element.AddObject(new RectShape());
        scene.Children.Add(element);
        return scene;
    }

    private RectShape CreateBrushShape(Scene inner, MediaTime? offset = null)
    {
        var scene = new SceneDrawable();
        if (offset is { } value)
            scene.OffsetPosition.Value = value;
        scene.ReferencedScene.Expression = SceneReferenceTestHelper.Create(_harness.Scene, inner);
        return new RectShape { Fill = { Value = new DrawableBrush(scene) } };
    }

    private static SceneDrawable.Resource BrushScene(CompositionFrame frame)
    {
        DrawableBrush.Resource brush = SingleResource<DrawableBrush.Resource>(frame.Objects.OfType<Drawable.Resource>().Single());
        return (SceneDrawable.Resource)brush.Drawable!;
    }

    private double[] SceneFrameStarts(MediaTime[] times, bool inBrush)
    {
        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        return [.. times.Select(time =>
        {
            CompositionFrame frame = compositor.EvaluateGraphics(time);
            SceneDrawable.Resource scene = inBrush
                ? BrushScene(frame)
                : SingleResource<SceneDrawable.Resource>(frame.Objects.OfType<Drawable.Resource>().Single());
            return scene.Frame!.Value.Time.Start.ToSeconds();
        })];
    }

    private (double Time, bool HasObjects)[] SceneFrames(MediaTime[] times)
    {
        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        return [.. times.Select(time =>
        {
            CompositionFrame frame = compositor.EvaluateGraphics(time);
            SceneDrawable.Resource scene = SingleResource<SceneDrawable.Resource>(
                frame.Objects.OfType<Drawable.Resource>().Single());
            CompositionFrame? shown = scene.Frame;
            return (shown is { } present ? present.Time.Start.ToSeconds() : double.NaN,
                shown is { } inner && inner.Objects.Length > 0);
        })];
    }

    private static T SingleResource<T>(EngineObject.Resource resource) where T : EngineObject.Resource
        => Descendants(resource).OfType<T>().Single();

    private static IEnumerable<EngineObject.Resource> Descendants(EngineObject.Resource resource)
    {
        yield return resource;
        switch (resource)
        {
            case Scene3D.Resource scene:
                foreach (var item in scene.Objects)
                    foreach (var child in Descendants(item)) yield return child;
                break;
            case Group3D.Resource group3D:
                foreach (var item in group3D.Children)
                    foreach (var child in Descendants(item)) yield return child;
                break;
            case DrawableObject3D.Resource card:
                foreach (var item in card.Children)
                    foreach (var child in Descendants(item)) yield return child;
                break;
            case Extrusion3D.Resource extrusion:
                foreach (var item in extrusion.Children)
                    foreach (var child in Descendants(item)) yield return child;
                break;
            case DrawableTimeController.Resource controller when controller.Target is { } target:
                foreach (EngineObject.Resource child in Descendants(target))
                    yield return child;
                break;
            case DrawableGroup.Resource group:
                foreach (Drawable.Resource item in group.Children)
                    foreach (EngineObject.Resource child in Descendants(item))
                        yield return child;
                break;
            case DrawableDecorator.Resource decorator:
                foreach (Drawable.Resource item in decorator.Children)
                    foreach (EngineObject.Resource child in Descendants(item))
                        yield return child;
                break;
            case Shape.Resource shape when shape.Fill is { } fill:
                foreach (EngineObject.Resource child in Descendants(fill))
                    yield return child;
                break;
            case DrawableBrush.Resource brush when brush.Drawable is { } drawable:
                foreach (EngineObject.Resource child in Descendants(drawable))
                    yield return child;
                break;
            case DrawablePresenter.Resource presenter when presenter.Target is { } presented:
                foreach (EngineObject.Resource child in Descendants(presented))
                    yield return child;
                break;
        }
    }

    private static SourceVideo ChildVideo(Drawable container) => container switch
    {
        DrawableGroup group => (SourceVideo)group.Children.Single(),
        DrawableDecorator decorator => (SourceVideo)decorator.Children.Single(),
        _ => throw new InvalidOperationException($"Unexpected container {container.GetType().Name}."),
    };

    private void PutSceneInAProject()
    {
        var project = new Project();
        new TestHierarchicalRoot().HierarchicalChildren.Add(project);
        project.Items.Add(_harness.Scene);
    }

    private static SourceVideo BackVideo(Element back)
    {
        Drawable container = back.Objects.OfType<DrawableGroup>().SingleOrDefault()
                             ?? (Drawable?)back.Objects.OfType<DrawableDecorator>().SingleOrDefault()
                             ?? throw new InvalidOperationException("No grouped drawable.");
        return ChildVideo(container);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Split_GroupedOrDecoratedVideo_ContinuesAtTheCut(bool decorator)
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        Drawable container = decorator
            ? new DrawableDecorator { Children = { video } }
            : new DrawableGroup { Children = { video } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), container);
        MediaTime[] times = [.. new[] { 31, 45, 60, 90, 119 }
            .Select(frame => MediaTime.FromFrames(frame, new Rational(30)))];
        double[] uncut = ComposedPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Drawable backContainer = decorator
            ? BackObject<DrawableDecorator>(back)
            : BackObject<DrawableGroup>(back);
        Assert.Multiple(() =>
        {
            Assert.That(ComposedPositions(times), Is.EqualTo(uncut).Within(1e-6));
            Assert.That(ChildVideo(backContainer).OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        });
    }

    [Test]
    public void Split_GroupedVideoOnALaterElement_ContinuesAtTheCut()
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        var group = new DrawableGroup { Children = { video } };
        Element element = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(4), group);
        MediaTime[] times = [MediaTime.FromSeconds(6.5), MediaTime.FromSeconds(7), MediaTime.FromSeconds(8)];
        double[] uncut = ComposedPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(6));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.Multiple(() =>
        {
            Assert.That(BackVideo(back).OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(ComposedPositions(times), Is.EqualTo(uncut).Within(1e-6));
        });
    }

    [Test]
    public void Split_GroupedVideoWithOffsetAndSpeed_ContinuesAtTheCut()
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo(speed: 200f, offset: 1);
        var group = new DrawableGroup { Children = { video } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        MediaTime[] times = [MediaTime.FromSeconds(1.5), MediaTime.FromSeconds(2.5), MediaTime.FromSeconds(3.5)];
        double[] uncut = ComposedPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.Multiple(() =>
        {
            Assert.That(BackVideo(back).OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(ComposedPositions(times), Is.EqualTo(uncut).Within(1e-6));
        });
    }

    [Test]
    public void Split_GroupedVideoWithLocalSpeedKeys_ContinuesAtTheCut()
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        video.Speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(useGlobalClock: false));
        var group = new DrawableGroup { Children = { video } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        MediaTime[] times = [MediaTime.FromSeconds(1.5), MediaTime.FromSeconds(2.5), MediaTime.FromSeconds(3.5)];
        double[] uncut = ComposedPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.Multiple(() =>
        {
            Assert.That(BackVideo(back).OffsetPosition.Value.ToSeconds(), Is.EqualTo(1.05).Within(0.005));
            Assert.That(ComposedPositions(times), Is.EqualTo(uncut).Within(1e-6));
        });
    }

    [Test]
    public void Split_VideoDeeplyNestedInGroups_ContinuesAtTheCut()
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo(speed: 200f);
        var inner = new DrawableGroup { Children = { video } };
        var decorator = new DrawableDecorator { Children = { inner } };
        var outer = new DrawableGroup { Children = { decorator } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), outer);
        MediaTime[] times = [MediaTime.FromSeconds(1.5), MediaTime.FromSeconds(2.5), MediaTime.FromSeconds(3.5)];
        double[] uncut = ComposedPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        var backOuter = BackObject<DrawableGroup>(back);
        var backInner = (DrawableGroup)((DrawableDecorator)backOuter.Children.Single()).Children.Single();
        var backVideo = (SourceVideo)backInner.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(backVideo.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(ComposedPositions(times), Is.EqualTo(uncut).Within(1e-6));
        });
    }

    [Test]
    public void Split_GroupUnderATimeController_ContinuesAtTheCut()
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        var group = new DrawableGroup { Children = { video } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { Speed = { Value = 200f } });
        MediaTime[] times = [MediaTime.FromSeconds(1.5), MediaTime.FromSeconds(2.5), MediaTime.FromSeconds(3.5)];
        double[] uncut = ComposedPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Assert.That(ComposedPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    [Test]
    public void Split_GroupUnderAFrameRateController_ShowsTheFramesTheUncutClipShowed()
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        var group = new DrawableGroup { Children = { video } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController
        {
            Speed = { Value = 200f },
            FrameRate = { Value = 10f },
        });
        var rate = new Rational(30);
        MediaTime[] times = [.. new[] { 31, 32, 35, 40, 45, 60, 90, 119 }
            .Select(frame => MediaTime.FromFrames(frame, rate))];
        double[] uncut = ComposedPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(31, rate));

        Assert.That(ComposedPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    // The Issue's case: the controller frame under way at the cut keeps its prewarmed particles after the split (#6276).
    [Test]
    public void Split_GroupUnderAFrameRateController_KeepsPrewarmedParticlesAlive()
    {
        PutSceneInAProject();
        var emitter = CreateEmitter(MediaTime.FromSeconds(3));
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), emitter } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 31, 120, rate);
        int steady = ParticleCounts(times).Min();

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(31, rate));

        Element back = _harness.Scene.Children.Single(child => child != element);
        int[] after = ParticleCounts(times);
        Assert.Multiple(() =>
        {
            Assert.That(BackObject<DrawableTimeController>(back).GridOffset.Value, Is.GreaterThan(MediaTime.Zero));
            Assert.That(steady, Is.GreaterThan(0));
            Assert.That(after, Is.All.GreaterThanOrEqualTo(steady));
        });
    }

    // The video before the group is consumed as a flow input; the controller still drives the group and its emitter.
    [Test]
    public void Split_FlowVideoAndPrewarmedEmitterUnderAFrameRateController_KeepsParticlesAlive()
    {
        PutSceneInAProject();
        var emitter = CreateEmitter(MediaTime.FromSeconds(3));
        var group = new DrawableGroup { Children = { emitter } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), CreateGroupedVideo(), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 31, 120, rate);
        int steady = ParticleCounts(times).Min();

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(31, rate));

        Element back = _harness.Scene.Children.Single(child => child != element);
        SourceVideo backVideo = BackObject<SourceVideo>(back);
        DrawableGroup backGroup = BackObject<DrawableGroup>(back);
        var backEmitter = (ParticleEmitter)backGroup.Children.Single();
        int[] after = ParticleCounts(times);
        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        var controller = (DrawableTimeController.Resource)compositor.EvaluateGraphics(MediaTime.FromFrames(31, rate))
            .Objects.OfType<Drawable.Resource>().Single();
        var target = (DrawableGroup.Resource)controller.Target!;
        Assert.Multiple(() =>
        {
            Assert.That(BackObject<DrawableTimeController>(back).GridOffset.Value, Is.GreaterThan(MediaTime.Zero));
            Assert.That(target.Children.OfType<SourceVideo.Resource>().Single().RequireOriginal(), Is.SameAs(backVideo));
            Assert.That(target.Children.OfType<ParticleEmitter.Resource>().Single().RequireOriginal(), Is.SameAs(backEmitter));
            Assert.That(steady, Is.GreaterThan(0));
            Assert.That(after, Is.All.GreaterThanOrEqualTo(steady));
        });
    }

    [Test]
    public void Split_LaterElementUnderAFrameRate10Controller_KeepsPrewarmedParticlesAlive()
    {
        PutSceneInAProject();
        var emitter = CreateEmitter(MediaTime.FromSeconds(3));
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), emitter } };
        MediaTime start = MediaTime.FromSeconds(5);
        Element element = AddElement(start, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 10f } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(start, 31, 120, rate);
        int steady = ParticleCounts(times).Min();

        _service.Split(_harness.Scene, [element], start + MediaTime.FromFrames(31, rate));

        Element back = _harness.Scene.Children.Single(child => child != element);
        int[] after = ParticleCounts(times);
        Assert.Multiple(() =>
        {
            Assert.That(BackObject<DrawableTimeController>(back).GridOffset.Value, Is.GreaterThan(MediaTime.Zero));
            Assert.That(steady, Is.GreaterThan(0));
            Assert.That(after, Is.All.GreaterThanOrEqualTo(steady));
        });
    }

    [Test]
    public void Split_PrewarmZeroEmitterUnderAFrameRateController_StaysEmptyBeforeTheStart()
    {
        PutSceneInAProject();
        var emitter = CreateEmitter(MediaTime.Zero);
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), emitter } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 31, 120, rate);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(31, rate));

        int[] beforeStart = ParticleCounts(times[..7]);
        int[] afterStart = ParticleCounts(times[7..]);
        Assert.Multiple(() =>
        {
            Assert.That(beforeStart, Is.All.EqualTo(0));
            Assert.That(afterStart, Is.All.GreaterThan(0));
        });
    }

    // A child keeping its own later start is not the drawable the controller mapped before its start.
    [Test]
    public void Split_AnchoredEmitterAfterTheCut_StaysEmptyUntilItsOwnStart()
    {
        PutSceneInAProject();
        var emitter = CreateEmitter(MediaTime.FromSeconds(3));
        emitter.IsTimeAnchor.Value = true;
        emitter.TimeRange.Value = new TimeRange(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2));
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), emitter } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });
        var rate = new Rational(30);
        MediaTime[] beforeOwnStart = FramesFrom(MediaTime.Zero, 31, 60, rate);
        MediaTime[] fromOwnStart = FramesFrom(MediaTime.Zero, 60, 120, rate);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(31, rate));

        Assert.Multiple(() =>
        {
            Assert.That(ParticleCounts(beforeOwnStart), Is.All.EqualTo(0));
            Assert.That(ParticleCounts(fromOwnStart), Is.All.GreaterThan(0));
        });
    }

    // A child anchored in time keeps its own start through the cut, also when that start is the cut.
    [TestCase(false)]
    [TestCase(true)]
    public void Split_EmitterKeepingItsStartAtTheCut_StaysEmptyUntilThatStart(bool inAnAnchoredGroup)
    {
        PutSceneInAProject();
        var rate = new Rational(30);
        MediaTime cut = MediaTime.FromFrames(31, rate);
        var emitter = CreateEmitter(MediaTime.FromSeconds(3));
        Drawable anchored = inAnAnchoredGroup ? new DrawableGroup { Children = { emitter } } : emitter;
        anchored.IsTimeAnchor.Value = true;
        anchored.TimeRange.Value = new TimeRange(cut, MediaTime.FromSeconds(2));
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), anchored } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });
        MediaTime[] times = FramesFrom(MediaTime.Zero, 31, 120, rate);
        int[] uncut = ParticleCounts(times);

        _service.Split(_harness.Scene, [element], cut);

        Assert.Multiple(() =>
        {
            // The controller samples second 1 until frame 38, before the start the emitter keeps.
            Assert.That(uncut[..7], Is.All.EqualTo(0));
            Assert.That(ParticleCounts(times), Is.EqualTo(uncut));
        });
    }

    [Test]
    public void UnsplitEmitterShiftedBackByAFrameRateController_StaysEmptyBeforeTheStart()
    {
        PutSceneInAProject();
        var emitter = CreateEmitter(MediaTime.FromSeconds(3));
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), emitter } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController
        {
            OffsetPosition = { Value = MediaTime.FromSeconds(-2) },
            FrameRate = { Value = 4f },
        });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 0, 120, rate);

        Assert.Multiple(() =>
        {
            Assert.That(ParticleCounts(times[..60]), Is.All.EqualTo(0));
            Assert.That(ParticleCounts(times[60..]), Is.All.GreaterThan(0));
        });
    }

    // Stepped Motion holds a sample from before the back piece's start; the sampled emitter keeps its prewarmed particles.
    [Test]
    public void Split_GroupUnderSteppedMotion_KeepsSampledPrewarmedParticlesAlive()
    {
        PutSceneInAProject();
        var emitter = CreateEmitter(MediaTime.FromSeconds(3));
        var group = new DrawableGroup
        {
            FilterEffect = { Value = new SteppedMotion { FrameRate = { Value = 2f } } },
            Children = { CreateGroupedVideo(), emitter },
        };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        var rate = new Rational(30);
        MediaTime sampleTime = MediaTime.FromSeconds(1.1);
        int steady = SampledParticleCount(sampleTime);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(31, rate));

        Assert.Multiple(() =>
        {
            Assert.That(steady, Is.GreaterThan(0));
            Assert.That(SampledParticleCount(sampleTime), Is.GreaterThanOrEqualTo(steady));
        });
    }

    // The element anchors the drawable Stepped Motion samples, and moves it with the cut.
    [Test]
    public void Split_PrewarmedEmitterUnderItsOwnSteppedMotion_KeepsSampledParticlesAlive()
    {
        PutSceneInAProject();
        var emitter = CreateEmitter(MediaTime.FromSeconds(3));
        emitter.FilterEffect.Value = new SteppedMotion { FrameRate = { Value = 2f } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), emitter);
        var rate = new Rational(30);
        MediaTime sampleTime = MediaTime.FromSeconds(1.1);
        int steady = SampledParticleCount(sampleTime);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(31, rate));

        Assert.Multiple(() =>
        {
            Assert.That(steady, Is.GreaterThan(0));
            Assert.That(SampledParticleCount(sampleTime), Is.GreaterThanOrEqualTo(steady));
        });
    }

    [Test]
    public void Split_SteppedMotionOverAnEmitterKeepingItsStartAtTheCut_SamplesItEmpty()
    {
        PutSceneInAProject();
        var rate = new Rational(30);
        MediaTime cut = MediaTime.FromFrames(31, rate);
        var emitter = CreateEmitter(MediaTime.FromSeconds(3));
        emitter.IsTimeAnchor.Value = true;
        emitter.TimeRange.Value = new TimeRange(cut, MediaTime.FromSeconds(2));
        var group = new DrawableGroup
        {
            FilterEffect = { Value = new SteppedMotion { FrameRate = { Value = 2f } } },
            Children = { CreateGroupedVideo(), emitter },
        };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        // Held at second 1, before the start the emitter keeps.
        MediaTime sampleTime = MediaTime.FromSeconds(1.1);
        int uncut = SampledParticleCount(sampleTime);

        _service.Split(_harness.Scene, [element], cut);

        Assert.Multiple(() =>
        {
            Assert.That(uncut, Is.Zero);
            Assert.That(SampledParticleCount(sampleTime), Is.Zero);
        });
    }

    [Test]
    public void Split_Undo_ReturnsTheParticleCountsFromBeforeTheSplit()
    {
        PutSceneInAProject();
        var emitter = CreateEmitter(MediaTime.FromSeconds(3));
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), emitter } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 31, 120, rate);
        int[] before = ParticleCounts(times);
        _harness.History.Commit("Setup");

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(31, rate));
        _ = ParticleCounts(times);
        _harness.History.Undo();

        Assert.That(ParticleCounts(times), Is.EqualTo(before));
    }

    // A scene in a brush keeps its frame content from the cut on, through the controller frame that began before it.
    [Test]
    public void Split_BrushSceneUnderAFrameRateController_ShowsItsContentFromTheCut()
    {
        Scene inner = CreateInnerScene(MediaTime.Zero, MediaTime.Zero);
        RectShape shape = CreateBrushShape(inner);
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), shape } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 31, 120, rate);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(31, rate));

        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        Assert.Multiple(() =>
        {
            foreach (MediaTime time in times)
            {
                SceneDrawable.Resource scene = BrushScene(compositor.EvaluateGraphics(time));
                Assert.That(scene.Frame?.Objects, Is.Not.Null.And.Not.Empty, $"At {time.ToSeconds()}s.");
            }
        });
    }

    [Test]
    public void Split_BrushSceneWithANonZeroStart_ShowsItsContentFromTheCut()
    {
        MediaTime start = MediaTime.FromSeconds(5);
        Scene inner = CreateInnerScene(start, start);
        RectShape shape = CreateBrushShape(inner);
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), shape } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 31, 120, rate);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(31, rate));

        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        Assert.Multiple(() =>
        {
            foreach (MediaTime time in times)
            {
                SceneDrawable.Resource scene = BrushScene(compositor.EvaluateGraphics(time));
                Assert.That(scene.Frame?.Objects, Is.Not.Null.And.Not.Empty, $"At {time.ToSeconds()}s.");
            }
        });
    }

    [TestCase(-1)]
    [TestCase(-2)]
    [TestCase(2)]
    public void Split_BrushSceneWithAnOffset_ShowsTheUncutControllerFrame(int seconds)
    {
        MediaTime offset = MediaTime.FromSeconds(seconds);
        Scene inner = CreateInnerScene(MediaTime.Zero, seconds > 0 ? offset : MediaTime.Zero);
        RectShape shape = CreateBrushShape(inner, offset);
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), shape } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 31, 38, rate);
        var uncut = ReadSceneFrames(times, BrushScene);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(31, rate));

        var after = ReadSceneFrames(times, BrushScene);
        Assert.Multiple(() =>
        {
            Assert.That(after.Starts, Is.EqualTo(uncut.Starts).Within(1e-4));
            Assert.That(after.Drawn, Is.EqualTo(uncut.Drawn));
            if (seconds == -2) Assert.That(after.Drawn, Is.All.False);
            if (seconds > 0) Assert.That(after.Drawn, Is.All.True);
        });
    }

    // An expression gives an offset that already counts from the cut, or one that depends on the time it is read at.
    [TestCase("TimeSpan.FromSeconds(Start)")]
    [TestCase("TimeSpan.FromSeconds(Time + 2 * Start)")]
    public void Split_BrushSceneWithAnExpressionThatCountsFromTheCut_ShowsTheFramesTheUncutElementShowed(string expression)
    {
        Scene inner = CreateInnerScene(MediaTime.Zero, MediaTime.Zero);
        RectShape shape = CreateBrushShape(inner);
        var scene = (SceneDrawable)((DrawableBrush)shape.Fill.Value!).Drawable.Value!;
        scene.OffsetPosition.Expression = Expression.Create<MediaTime>(expression);
        AssertSplitKeepsBrushSceneFrames(shape, frameRate: 2f, cutFrame: 40);
    }

    // The marker lies on the cut, or partway into the controller frame under way at it, so the scene begins there.
    [TestCase(31.0)]
    [TestCase(30.5)]
    public void Split_BrushSceneStartingAtAMarker_ShowsTheFramesTheUncutElementShowed(double markerFrame)
    {
        _harness.Scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(markerFrame / 30), "hit"));
        Scene inner = CreateInnerScene(MediaTime.Zero, MediaTime.Zero);
        RectShape shape = CreateBrushShape(inner);
        var scene = (SceneDrawable)((DrawableBrush)shape.Fill.Value!).Drawable.Value!;
        scene.OffsetPosition.Expression = Expression.Create<MediaTime>("TimeSpan.FromSeconds(-Marker(\"hit\"))");
        AssertSplitKeepsBrushSceneFrames(shape, frameRate: 4f, cutFrame: 31);
    }

    // While #6275 is open, moving the back piece's offset by hand is how a fill goes on as before the cut.
    [Test]
    public void Split_BrushSceneWithAnOffsetMovedByHand_ShowsTheFramesTheUncutElementShowed()
    {
        var rate = new Rational(30);
        MediaTime cut = MediaTime.FromFrames(40, rate);
        Scene inner = CreateInnerScene(MediaTime.Zero, MediaTime.Zero);
        RectShape shape = CreateBrushShape(inner);
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), shape } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 2f } });
        MediaTime[] times = FramesFrom(MediaTime.Zero, 40, 120, rate);
        var uncut = ReadSceneFrames(times, BrushScene);

        _service.Split(_harness.Scene, [element], cut);
        Element back = _harness.Scene.Children.Single(child => child != element);
        RectShape backShape = BackObject<DrawableGroup>(back).Children.OfType<RectShape>().Single();
        var backScene = (SceneDrawable)((DrawableBrush)backShape.Fill.Value!).Drawable.Value!;
        backScene.OffsetPosition.Value = cut;

        var after = ReadSceneFrames(times, BrushScene);
        Assert.Multiple(() =>
        {
            Assert.That(after.Starts, Is.EqualTo(uncut.Starts).Within(1e-6));
            Assert.That(after.Drawn, Is.EqualTo(uncut.Drawn));
        });
    }

    // A presenter shows what another element holds, which this element's cut did not move.
    [TestCase(false)]
    [TestCase(true)]
    public void Split_PresenterOfAnotherElementsEmitter_StaysEmptyUntilThatElementStarts(bool inABrush)
    {
        PutSceneInAProject();
        var rate = new Rational(30);
        MediaTime cut = MediaTime.FromFrames(31, rate);
        var emitter = CreateEmitter(MediaTime.FromSeconds(3));
        _harness.AddElement(cut, MediaTime.FromSeconds(3), zIndex: 1).AddObject(emitter);
        var presenter = new DrawablePresenter();
        presenter.Target.Expression = Expression.CreateReference<Drawable>(emitter.Id.Value);
        Drawable shown = inABrush ? new RectShape { Fill = { Value = new DrawableBrush(presenter) } } : presenter;
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), shown } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });
        MediaTime[] times = FramesFrom(MediaTime.Zero, 31, 120, rate);
        int[] uncut = ShownParticleCounts(times);

        _service.Split(_harness.Scene, [element], cut);

        Assert.Multiple(() =>
        {
            // The controller samples second 1 until frame 38, before the other element starts.
            Assert.That(uncut[..7], Is.All.EqualTo(0));
            Assert.That(uncut[7..], Is.All.GreaterThan(0));
            Assert.That(ShownParticleCounts(times), Is.EqualTo(uncut));
        });
    }

    [Test]
    public void Split_PresenterOfAnotherElementsBrushScene_ShowsTheFramesTheUncutElementShowed()
    {
        var rate = new Rational(30);
        MediaTime cut = MediaTime.FromFrames(31, rate);
        Scene inner = CreateInnerScene(MediaTime.Zero, MediaTime.Zero);
        RectShape shape = CreateBrushShape(inner);
        _harness.AddElement(cut, MediaTime.FromSeconds(3), zIndex: 1).AddObject(shape);
        var presenter = new DrawablePresenter();
        presenter.Target.Expression = Expression.CreateReference<Drawable>(shape.Id.Value);
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), presenter } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });
        MediaTime[] times = FramesFrom(MediaTime.Zero, 31, 120, rate);
        static SceneDrawable.Resource PresentedScene(CompositionFrame frame)
            => SingleResource<SceneDrawable.Resource>(frame.Objects.OfType<DrawableTimeController.Resource>().Single());
        var uncut = ReadSceneFrames(times, PresentedScene);

        _service.Split(_harness.Scene, [element], cut);

        var after = ReadSceneFrames(times, PresentedScene);
        Assert.Multiple(() =>
        {
            Assert.That(uncut.Drawn[..7], Is.All.False);
            Assert.That(after.Starts, Is.EqualTo(uncut.Starts).Within(1e-6));
            Assert.That(after.Drawn, Is.EqualTo(uncut.Drawn));
        });
    }

    [Test]
    public void Split_SteppedMotionOverAPresenterOfAnotherElementsEmitter_SamplesItEmpty()
    {
        PutSceneInAProject();
        var rate = new Rational(30);
        MediaTime cut = MediaTime.FromFrames(31, rate);
        var emitter = CreateEmitter(MediaTime.FromSeconds(3));
        _harness.AddElement(cut, MediaTime.FromSeconds(3), zIndex: 1).AddObject(emitter);
        var presenter = new DrawablePresenter { FilterEffect = { Value = new SteppedMotion { FrameRate = { Value = 2f } } } };
        presenter.Target.Expression = Expression.CreateReference<Drawable>(emitter.Id.Value);
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), presenter);
        // Held at second 1, before the other element starts.
        MediaTime sampleTime = MediaTime.FromSeconds(1.1);
        int SampledCount()
        {
            using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
            var drawable = compositor.EvaluateGraphics(sampleTime).Objects.OfType<DrawablePresenter.Resource>().Single();
            var stepped = (SteppedMotion.Resource)drawable.FilterEffect!;
            return SingleResource<ParticleEmitter.Resource>(stepped.Sample!.Resource!).GetAliveParticles().Length;
        }

        int uncut = SampledCount();
        _service.Split(_harness.Scene, [element], cut);

        Assert.Multiple(() =>
        {
            Assert.That(uncut, Is.Zero);
            Assert.That(SampledCount(), Is.Zero);
        });
    }

    // A split does not move the offset of a particle's drawable; the held first picture shows its content from the cut (#6276).
    [Test]
    public void Split_SceneTheCutDoesNotMove_ShowsItsContentFromTheCut()
    {
        Scene inner = CreateInnerScene(MediaTime.Zero, MediaTime.Zero);
        var scene = new SceneDrawable();
        scene.ReferencedScene.Expression = SceneReferenceTestHelper.Create(_harness.Scene, inner);
        Drawable holder = new ParticleEmitter { ParticleDrawable = { Value = scene } };
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), holder } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 31, 38, rate);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(31, rate));

        var shown = ReadSceneFrames(times, frame =>
        {
            var controller = frame.Objects.OfType<DrawableTimeController.Resource>().Single();
            var resources = Descendants(controller).ToArray();
            return (SceneDrawable.Resource)resources.OfType<ParticleEmitter.Resource>().Single().ParticleDrawable!;
        });
        Assert.That(shown.Drawn, Is.All.True);
    }

    private void AssertSplitKeepsBrushSceneFrames(RectShape shape, float frameRate, int cutFrame)
    {
        var rate = new Rational(30);
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), shape } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = frameRate } });
        MediaTime[] times = FramesFrom(MediaTime.Zero, cutFrame, 120, rate);
        var uncut = ReadSceneFrames(times, BrushScene);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(cutFrame, rate));

        var after = ReadSceneFrames(times, BrushScene);
        Assert.Multiple(() =>
        {
            Assert.That(after.Starts, Is.EqualTo(uncut.Starts).Within(1e-6));
            Assert.That(after.Drawn, Is.EqualTo(uncut.Drawn));
        });
    }

    private (double[] Starts, bool[] Drawn) ReadSceneFrames(
        MediaTime[] times, Func<CompositionFrame, SceneDrawable.Resource> find)
    {
        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        CompositionFrame?[] frames = [.. times.Select(time => find(compositor.EvaluateGraphics(time)).Frame)];
        return ([.. frames.Select(frame => frame?.Time.Start.ToSeconds() ?? double.NaN)],
            [.. frames.Select(frame => frame is { Objects.Length: > 0 })]);
    }

    // The counts of the emitter that the split element's controller shows, not of the other element's own.
    private int[] ShownParticleCounts(MediaTime[] times)
    {
        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        return [.. times.Select(time =>
        {
            CompositionFrame frame = compositor.EvaluateGraphics(time);
            ParticleEmitter.Resource emitter = SingleResource<ParticleEmitter.Resource>(
                frame.Objects.OfType<DrawableTimeController.Resource>().Single());
            return emitter.GetAliveParticles().Length;
        })];
    }

    // An inner controller that counts from its target's start shows another element's content on that element's clock,
    // which the cut did not move. One that counts from its own start counts from the back piece's.
    [TestCase(true)]
    [TestCase(false)]
    public void Split_NestedControllerOfAnotherElementsEmitter_ShowsTheParticlesTheUncutElementShowed(bool adjustTimeRange)
    {
        PutSceneInAProject();
        var rate = new Rational(30);
        MediaTime cut = MediaTime.FromFrames(31, rate);
        var emitter = CreateEmitter(MediaTime.FromSeconds(3));
        _harness.AddElement(cut, MediaTime.FromSeconds(3), zIndex: 1).AddObject(emitter);
        var inner = new DrawableTimeController { AdjustTimeRange = { Value = adjustTimeRange } };
        inner.Target.Expression = Expression.CreateReference<Drawable>(emitter.Id.Value);
        var shape = new RectShape { Fill = { Value = new DrawableBrush(inner) } };
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), shape } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });
        MediaTime[] times = FramesFrom(MediaTime.Zero, 31, 120, rate);
        int[] uncut = ShownParticleCounts(times);

        _service.Split(_harness.Scene, [element], cut);

        Assert.Multiple(() =>
        {
            // The controller samples second 1 until frame 38, before the other element starts.
            Assert.That(uncut[..7].All(count => count == 0), Is.EqualTo(adjustTimeRange));
            Assert.That(ShownParticleCounts(times), Is.EqualTo(uncut));
        });
    }

    [Test]
    public void Split_BrushSceneInAShapeKeepingItsStartAtTheCut_ShowsTheSameFramesAsTheUncutElement()
    {
        var rate = new Rational(30);
        MediaTime cut = MediaTime.FromFrames(31, rate);
        Scene inner = CreateInnerScene(MediaTime.Zero, MediaTime.Zero);
        RectShape shape = CreateBrushShape(inner);
        shape.IsTimeAnchor.Value = true;
        shape.TimeRange.Value = new TimeRange(cut, MediaTime.FromSeconds(2));
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), shape } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });
        MediaTime[] times = FramesFrom(MediaTime.Zero, 31, 120, rate);
        var uncut = SceneFrames(times);

        _service.Split(_harness.Scene, [element], cut);

        Assert.That(SceneFrames(times), Is.EqualTo(uncut));
    }

    // An expression's offset is not held. This one reads the local time, which is negative before the back starts.
    [Test]
    public void Split_BrushSceneWithAnOffsetExpression_IsReadAsWrittenBeforeTheBackStarts()
    {
        Scene inner = CreateInnerScene(MediaTime.Zero, MediaTime.Zero);
        var scene = new SceneDrawable();
        scene.OffsetPosition.Expression = Expression.Create<MediaTime>("TimeSpan.FromSeconds(Time)");
        scene.ReferencedScene.Expression = SceneReferenceTestHelper.Create(_harness.Scene, inner);
        var shape = new RectShape { Fill = { Value = new DrawableBrush(scene) } };
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), shape } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 31, 38, rate);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(31, rate));

        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        // The controller samples second 1, a thirtieth before the back piece, and the expression reads that time.
        double sampled = -2.0 / 30;
        Assert.Multiple(() =>
        {
            foreach (MediaTime time in times)
            {
                SceneDrawable.Resource resource = BrushScene(compositor.EvaluateGraphics(time));
                Assert.That(resource.Frame!.Value.Time.Start.ToSeconds(), Is.EqualTo(sampled).Within(1e-4),
                    $"At {time.ToSeconds()}s.");
                Assert.That(resource.Frame!.Value.Objects, Is.Empty, $"At {time.ToSeconds()}s.");
            }
        });
    }

    [Test]
    public void Split_GroupedSceneDrawable_ShowsTheSameTimesAsBeforeTheSplit()
    {
        Scene inner = CreateInnerScene(MediaTime.Zero, MediaTime.Zero);
        var sceneDrawable = new SceneDrawable();
        sceneDrawable.ReferencedScene.Expression = SceneReferenceTestHelper.Create(_harness.Scene, inner);
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), sceneDrawable } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 31, 120, rate);
        double[] uncut = SceneFrameStarts(times, inBrush: false);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(31, rate));

        Assert.That(SceneFrameStarts(times, inBrush: false), Is.EqualTo(uncut).Within(1e-6));
    }

    [Test]
    public void Split_SceneDrawableWithNegativeOffset_ShowsTheSameFramesAsTheUncutElement()
    {
        var rate = new Rational(30);
        AssertSplitKeepsSceneFrames(static scene => scene, MediaTime.FromFrames(-31, rate), 4f, 31, rate);
    }

    [Test]
    public void Split_GroupedSceneDrawableWithNegativeOffset_ShowsTheSameFramesAsTheUncutElement()
    {
        var rate = new Rational(30);
        AssertSplitKeepsSceneFrames(
            static scene => new DrawableGroup { Children = { scene } },
            MediaTime.FromFrames(-31, rate), 4f, 31, rate);
    }

    [Test]
    public void Split_DecoratedGroupedSceneDrawableWithNegativeOffset_ShowsTheSameFramesAsTheUncutElement()
    {
        var rate = new Rational(30);
        AssertSplitKeepsSceneFrames(
            static scene => new DrawableGroup { Children = { new DrawableDecorator { Children = { scene } } } },
            MediaTime.FromFrames(-31, rate), 4f, 31, rate);
    }

    [Test]
    public void Split_SceneDrawableWithNegativeOffsetNotEndingAtTheCut_ShowsTheSameFramesAsTheUncutElement()
    {
        var rate = new Rational(30);
        AssertSplitKeepsSceneFrames(static scene => scene, MediaTime.FromFrames(-40, rate), 2f, 31, rate);
    }

    private void AssertSplitKeepsSceneFrames(
        Func<SceneDrawable, EngineObject> arrange, MediaTime offset, float frameRate, int cutFrame, Rational rate)
    {
        Scene inner = CreateInnerScene(MediaTime.Zero, MediaTime.Zero);
        var scene = new SceneDrawable { OffsetPosition = { Value = offset } };
        scene.ReferencedScene.Expression = SceneReferenceTestHelper.Create(_harness.Scene, inner);
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), arrange(scene));
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = frameRate } });
        MediaTime[] times = FramesFrom(MediaTime.Zero, cutFrame, 120, rate);
        var uncut = SceneFrames(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(cutFrame, rate));

        Assert.That(SceneFrames(times), Is.EqualTo(uncut));
    }

    [Test]
    public void UnsplitBrushSceneShiftedBackByAFrameRateController_HasNothingBeforeTheStart()
    {
        Scene inner = CreateInnerScene(MediaTime.Zero, MediaTime.Zero);
        RectShape shape = CreateBrushShape(inner);
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), shape } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController
        {
            OffsetPosition = { Value = MediaTime.FromSeconds(-2) },
            FrameRate = { Value = 4f },
        });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 0, 120, rate);

        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        Assert.Multiple(() =>
        {
            foreach (MediaTime time in times[..60])
            {
                SceneDrawable.Resource scene = BrushScene(compositor.EvaluateGraphics(time));
                Assert.That(scene.Frame?.Objects, Is.Null.Or.Empty, $"At {time.ToSeconds()}s.");
            }
            SceneDrawable.Resource started = BrushScene(compositor.EvaluateGraphics(times[60]));
            Assert.That(started.Frame?.Objects, Is.Not.Null.And.Not.Empty, $"At {times[60].ToSeconds()}s.");
        });
    }

    [Test]
    public void Split_GroupedVideosWithDifferentSpeeds_EachContinuesAtItsOwnRate()
    {
        PutSceneInAProject();
        var fast = CreateGroupedVideo(speed: 200f);
        var slow = CreateGroupedVideo(speed: 50f);
        var group = new DrawableGroup { Children = { fast, slow } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2), group);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        var backChildren = (DrawableGroup)back.Objects.OfType<DrawableGroup>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(((SourceVideo)backChildren.Children[0]).OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(((SourceVideo)backChildren.Children[1]).OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
        });
    }

    [Test]
    public void Split_GroupedAnchoredVideo_KeepsItsOffsetAndRange()
    {
        PutSceneInAProject();
        var anchored = CreateGroupedVideo(offset: 1);
        anchored.IsTimeAnchor.Value = true;
        anchored.TimeRange.Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(4));
        var following = CreateGroupedVideo();
        var group = new DrawableGroup { Children = { anchored, following } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        var backChildren = (DrawableGroup)back.Objects.OfType<DrawableGroup>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(((SourceVideo)backChildren.Children[0]).OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(((SourceVideo)backChildren.Children[0]).TimeRange.Value,
                Is.EqualTo(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(4))));
            Assert.That(((SourceVideo)backChildren.Children[1]).OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(((SourceVideo)backChildren.Children[1]).TimeRange.Value,
                Is.EqualTo(new TimeRange(MediaTime.FromSeconds(1), MediaTime.FromSeconds(3))));
        });
    }

    [Test]
    public void Split_VideoInAnAnchoredGroup_KeepsItsOffset()
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo(offset: 1);
        var inner = new DrawableGroup { Children = { video } };
        inner.IsTimeAnchor.Value = true;
        inner.TimeRange.Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(4));
        var outer = new DrawableGroup { Children = { inner } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), outer);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        var backOuter = (DrawableGroup)back.Objects.OfType<DrawableGroup>().Single();
        var backInner = (DrawableGroup)backOuter.Children.Single();
        var backVideo = (SourceVideo)backInner.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(backVideo.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(backInner.TimeRange.Value, Is.EqualTo(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(4))));
            Assert.That(backVideo.TimeRange.Value, Is.EqualTo(backInner.TimeRange.Value));
        });
    }

    [Test]
    public void Split_VideoBeforeGroupAndVideoInsideGroup_EachContinuesOnce()
    {
        PutSceneInAProject();
        var flowVideo = CreateGroupedVideo(speed: 200f);
        var groupedVideo = CreateGroupedVideo(speed: 200f);
        var group = new DrawableGroup { Children = { groupedVideo } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), flowVideo, group);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        var backFlow = (SourceVideo)back.Objects.OfType<SourceVideo>().Single();
        var backGrouped = (SourceVideo)((DrawableGroup)back.Objects.OfType<DrawableGroup>().Single()).Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(backFlow.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(backGrouped.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        });
    }

    [Test]
    public void Split_GroupedVideoBackPieceAgain_ContinuesAtTheSecondCut()
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo(speed: 200f);
        var group = new DrawableGroup { Children = { video } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));
        Element back = _harness.Scene.Children.Single(child => child != element);

        _service.Split(_harness.Scene, [back], MediaTime.FromSeconds(2));

        Element second = _harness.Scene.Children.Single(child => child != element && child != back);
        Assert.Multiple(() =>
        {
            Assert.That(BackVideo(second).OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
            Assert.That(ComposedPositions([MediaTime.FromSeconds(2.5), MediaTime.FromSeconds(3.5)]),
                Is.EqualTo(new[] { 5.0, 7.0 }).Within(1e-6));
        });
    }

    // A video under a negative offset controller keeps its place in the file across a split (#6296).
    [TestCase(15)]
    [TestCase(30)]
    [TestCase(45)]
    public void Split_VideoUnderANegativeOffsetController_ContinuesFromTheCut(int cutFrame)
    {
        var video = new SourceVideo { Source = { Value = TrimTestMedia.CreateVideoSource(60) } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        element.Objects.Add(new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-1) } });
        var rate = new Rational(30);
        MediaTime[] times = [.. Enumerable.Range(cutFrame, 120 - cutFrame)
            .Select(frame => MediaTime.FromFrames(frame, rate))];
        double[] uncut = ComposedPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(cutFrame, rate));

        Assert.That(ComposedPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    [TestCase(50f, 15)]
    [TestCase(200f, 15)]
    [TestCase(33.3f, 15)]
    [TestCase(50f, 30)]
    [TestCase(200f, 30)]
    [TestCase(33.3f, 30)]
    [TestCase(50f, 45)]
    [TestCase(200f, 45)]
    [TestCase(33.3f, 45)]
    public void Split_VideoUnderANegativeOffsetSpeedController_ContinuesFromTheCut(float speed, int cutFrame)
    {
        var video = new SourceVideo { Source = { Value = TrimTestMedia.CreateVideoSource(60) } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        element.Objects.Add(new DrawableTimeController
        {
            OffsetPosition = { Value = MediaTime.FromSeconds(-1) },
            Speed = { Value = speed },
        });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, cutFrame, 120, rate);
        double[] uncut = VideoPositions(times);
        int startIndex = Array.FindIndex(times, time => time >= MediaTime.FromSeconds(1));
        if (cutFrame == 15)
            Assert.That(uncut[startIndex], Is.EqualTo(0).Within(1e-6), "The uncut clip begins at its start.");

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(cutFrame, rate));

        double[] after = VideoPositions(times);
        Assert.Multiple(() =>
        {
            Assert.That(after, Is.EqualTo(uncut).Within(1e-6));
            if (cutFrame == 15)
                Assert.That(after[startIndex], Is.EqualTo(0).Within(1e-6), "The first frame shows the start, not the end of the file.");
        });
    }

    [TestCase(15)]
    [TestCase(30)]
    [TestCase(45)]
    public void Split_GroupedVideoUnderANegativeOffsetController_ContinuesFromTheCut(int cutFrame)
    {
        PutSceneInAProject();
        var group = new DrawableGroup { Children = { CreateGroupedVideo() } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-1) } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, cutFrame, 120, rate);
        double[] uncut = VideoPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(cutFrame, rate));

        Assert.That(VideoPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    [TestCase(200f, 2.0, 45)]
    [TestCase(200f, -2.0, 45)]
    [TestCase(50f, 1.0, 15)]
    [TestCase(50f, -1.0, 15)]
    public void Split_GroupedVideoWithOwnSpeedAndOffsetUnderANegativeOffsetController_ContinuesFromTheCut(
        float speed, double offset, int cutFrame)
    {
        PutSceneInAProject();
        var group = new DrawableGroup { Children = { CreateGroupedVideo(speed, offset) } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-1) } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, cutFrame, 120, rate);
        double[] uncut = VideoPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(cutFrame, rate));

        Assert.That(VideoPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    [TestCase(15)]
    [TestCase(45)]
    public void Split_LoopingVideoUnderANegativeOffsetController_ContinuesFromTheCut(int cutFrame)
    {
        var video = new SourceVideo
        {
            Source = { Value = TrimTestMedia.CreateVideoSource(60) },
            IsLoop = { Value = true },
        };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        element.Objects.Add(new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-1) } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, cutFrame, 120, rate);
        double[] uncut = VideoPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(cutFrame, rate));

        Assert.That(VideoPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    [TestCase(16)]
    [TestCase(31)]
    public void Split_FrameRateControllerWithNegativeOffsetOffTheGrid_ContinuesFromTheCut(int cutFrame)
    {
        var video = new SourceVideo { Source = { Value = TrimTestMedia.CreateVideoSource(60) } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        element.Objects.Add(new DrawableTimeController
        {
            OffsetPosition = { Value = MediaTime.FromSeconds(-1) },
            FrameRate = { Value = 4f },
        });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, cutFrame, 120, rate);
        double[] uncut = VideoPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(cutFrame, rate));

        Assert.That(VideoPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    [TestCase(false, 15)]
    [TestCase(false, 45)]
    [TestCase(true, 15)]
    [TestCase(true, 45)]
    public void Split_NestedControllersWithNegativeOffset_ContinueFromTheCut(bool onOuter, int cutFrame)
    {
        var inner = new DrawableTimeController();
        var outer = new DrawableTimeController();
        (onOuter ? outer : inner).OffsetPosition.Value = MediaTime.FromSeconds(-1);
        Element element = AddVideoUnder(inner, outer);
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, cutFrame, 120, rate);
        double[] uncut = VideoPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(cutFrame, rate));

        Assert.That(VideoPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    [Test]
    public void Split_NestedControllersWithFractionalOffsets_DoesNotFlashTheEndAtTheFirstFrame()
    {
        var rate = new Rational(30);
        const float outerSpeed = 33.3f;
        MediaTime innerOffset = MediaTime.FromSeconds(-(10 / 30d) * ((double)outerSpeed / 100d));
        var inner = new DrawableTimeController { OffsetPosition = { Value = innerOffset } };
        var outer = new DrawableTimeController { Speed = { Value = outerSpeed } };
        Element element = AddVideoUnder(inner, outer);
        MediaTime[] times = [MediaTime.FromFrames(10, rate)];
        double[] uncut = VideoPositions(times);
        Assert.That(uncut[0], Is.EqualTo(0).Within(1e-6));

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(3, rate));

        Assert.That(VideoPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    [TestCase(15)]
    [TestCase(45)]
    [TestCase(75)]
    public void Split_NestedControllersBothWithNegativeOffsets_ContinueFromTheCut(int cutFrame)
    {
        var inner = new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-1) } };
        var outer = new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-1) } };
        Element element = AddVideoUnder(inner, outer);
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, cutFrame, 120, rate);
        double[] uncut = VideoPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(cutFrame, rate));

        Assert.That(VideoPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Split_NestedControllersWithDifferentNegativeOffsetsAndFrameRate_ContinueFromTheCut(bool frameRateOnOuter)
    {
        var inner = new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-0.5) } };
        var outer = new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-1) } };
        (frameRateOnOuter ? outer : inner).FrameRate.Value = 4f;
        Element element = AddVideoUnder(inner, outer);
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 36, 120, rate);
        double[] uncut = VideoPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(36, rate));

        Assert.That(VideoPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    [TestCase(15, 45)]
    [TestCase(45, 75)]
    public void Split_NestedControllersBothWithNegativeOffsets_BackPieceAgainContinuesFromTheCut(
        int firstCutFrame, int secondCutFrame)
    {
        var inner = new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-1) } };
        var outer = new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-1) } };
        Element element = AddVideoUnder(inner, outer);
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, secondCutFrame, 120, rate);
        double[] uncut = VideoPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(firstCutFrame, rate));
        Element back = _harness.Scene.Children.Single(child => child != element);
        _service.Split(_harness.Scene, [back], MediaTime.FromFrames(secondCutFrame, rate));

        Assert.That(VideoPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    [TestCase(60)]
    [TestCase(90)]
    public void Split_BackPieceAgainUnderANegativeOffsetController_ContinuesFromTheCut(int secondCutFrame)
    {
        var video = new SourceVideo { Source = { Value = TrimTestMedia.CreateVideoSource(60) } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        element.Objects.Add(new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-1) } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, secondCutFrame, 120, rate);
        double[] uncut = VideoPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(45, rate));
        Element back = _harness.Scene.Children.Single(child => child != element);
        _service.Split(_harness.Scene, [back], MediaTime.FromFrames(secondCutFrame, rate));

        Assert.That(VideoPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    [Test]
    public void SilenceSplit_VideoUnderANegativeOffsetController_ContinuesFromTheCut()
    {
        var video = new SourceVideo { Source = { Value = TrimTestMedia.CreateVideoSource(60) } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        element.Objects.Add(new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-1) } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 75, 120, rate);
        double[] uncut = VideoPositions(times);

        new SilenceSplitService(_harness.History, new Beutl.Configuration.EditorConfig(), decoders: _decoders).Apply(
            _harness.Scene, element, [new TimeRange(MediaTime.FromSeconds(1.5), MediaTime.FromSeconds(1))],
            SilenceSplitMode.DeleteSilence, false);

        Assert.That(VideoPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    [Test]
    public void Split_ControllerOffsetExpressionOfNegativeOneSecond_ContinuesFromTheCut()
    {
        var video = new SourceVideo { Source = { Value = TrimTestMedia.CreateVideoSource(60) } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        var controller = new DrawableTimeController();
        controller.OffsetPosition.Expression = Expression.Create<MediaTime>("TimeSpan.FromSeconds(-1)");
        element.Objects.Add(controller);
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 45, 120, rate);
        double[] uncut = VideoPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(45, rate));

        Assert.That(VideoPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    [TestCase(1.25)]
    [TestCase(1.5)]
    [TestCase(1.75)]
    public void Split_AnchoredVideoInGroupUnderNegativeOffsetController_ShowsTheUncutPositions(double ownStart)
    {
        PutSceneInAProject();
        var anchored = CreateGroupedVideo();
        anchored.IsTimeAnchor.Value = true;
        anchored.TimeRange.Value = new TimeRange(MediaTime.FromSeconds(ownStart), MediaTime.FromSeconds(4));
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), anchored } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-1) } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 45, 120, rate);
        bool IsAnchored(SourceVideo item) => item.IsTimeAnchor.Value;
        double[] uncut = VideoPositions(times, IsAnchored);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(45, rate));

        Assert.That(VideoPositions(times, IsAnchored), Is.EqualTo(uncut).Within(1e-6));
    }

    [Test]
    public void Slip_AfterSplitWithAnchoredVideoUnderNegativeOffsetController_StaysInsideFile()
    {
        PutSceneInAProject();
        MediaTime cut = MediaTime.FromSeconds(1.5);
        var anchored = CreateGroupedVideo();
        anchored.IsTimeAnchor.Value = true;
        anchored.TimeRange.Value = new TimeRange(cut, MediaTime.FromSeconds(4));
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), anchored } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-1) } });
        _service.Split(_harness.Scene, [element], cut);
        Element back = _harness.Scene.Children.Single(child => child != element);
        var slip = new ElementSlipService(_harness.History, decoders: _decoders);

        slip.Slip(_harness.Scene, [back], MediaTime.FromSeconds(0.5));

        double position = VideoPositions([MediaTime.FromSeconds(2.4)], item => item.IsTimeAnchor.Value).Single();
        Assert.That(position, Is.InRange(0d, 60d));
    }

    [Test]
    public void Split_AnchoredVideoStartingAtTheCutUnderAFrameRateController_ShowsTheUncutPositions()
    {
        PutSceneInAProject();
        var rate = new Rational(30);
        MediaTime cut = MediaTime.FromFrames(31, rate);
        var anchored = CreateGroupedVideo();
        anchored.IsTimeAnchor.Value = true;
        anchored.TimeRange.Value = new TimeRange(cut, MediaTime.FromSeconds(4));
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), anchored } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });
        MediaTime[] times = FramesFrom(MediaTime.Zero, 31, 60, rate);
        bool IsAnchored(SourceVideo item) => item.IsTimeAnchor.Value;
        double[] uncut = VideoPositions(times, IsAnchored);

        _service.Split(_harness.Scene, [element], cut);

        Assert.That(VideoPositions(times, IsAnchored), Is.EqualTo(uncut).Within(1e-6));
    }

    [Test]
    public void Split_ShapeKeyFramesBesideVideoUnderNegativeOffsetController_KeepTheirValues()
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        var shape = new RectShape();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = 10f },
            Easing = { Value = new LinearEasing() },
        });
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(4) },
            Value = { Value = 410f },
            Easing = { Value = new LinearEasing() },
        });
        shape.Width.SetKeyFrameAnimation(animation);
        var group = new DrawableGroup { Children = { video, shape } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-1) } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 45, 120, rate);
        float[] uncut = ShapeWidths(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(45, rate));

        Assert.That(ShapeWidths(times), Is.EqualTo(uncut).Within(1e-4));
    }

    [TestCase(45)]
    [TestCase(15)]
    public void Split_PrewarmedEmitterBesideVideoUnderNegativeOffsetController_KeepsItsTime(int cutFrame)
    {
        PutSceneInAProject();
        var emitter = CreateEmitter(MediaTime.FromSeconds(3));
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), emitter } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-1) } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, cutFrame, 120, rate);
        int[] uncut = ParticleCounts(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(cutFrame, rate));

        int[] after = ParticleCounts(times);
        if (cutFrame == 45)
        {
            Assert.Multiple(() =>
            {
                Assert.That(uncut[0], Is.GreaterThan(0));
                Assert.That(after[..8], Is.All.GreaterThan(0));
            });
        }
        else
        {
            Assert.Multiple(() =>
            {
                Assert.That(uncut[..15], Is.All.Zero);
                Assert.That(after[..15], Is.All.Zero);
                Assert.That(after[15], Is.GreaterThan(0));
            });
        }
    }

    [Test]
    public void Split_BrushSceneBesideVideoUnderNegativeOffsetController_IsNotEmptyRightAfterTheCut()
    {
        Scene inner = CreateInnerScene(MediaTime.Zero, MediaTime.Zero);
        RectShape shape = CreateBrushShape(inner);
        var group = new DrawableGroup { Children = { CreateGroupedVideo(), shape } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        element.Objects.Add(new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-1) } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 45, 60, rate);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1.5));

        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        Assert.Multiple(() =>
        {
            foreach (MediaTime time in times)
            {
                SceneDrawable.Resource scene = BrushScene(compositor.EvaluateGraphics(time));
                Assert.That(scene.Frame?.Objects, Is.Not.Null.And.Not.Empty, $"At {time.ToSeconds()}s.");
            }
        });
    }

    [TestCase(0.0)]
    [TestCase(1.0)]
    public void Split_ControllerWithoutNegativeOffset_LeavesGridOffsetAtZero(double offset)
    {
        var video = new SourceVideo { Source = { Value = TrimTestMedia.CreateVideoSource(60) } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        element.Objects.Add(new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(offset) } });

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1.5));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.That(BackObject<DrawableTimeController>(back).GridOffset.Value, Is.EqualTo(MediaTime.Zero));
    }

    [Test]
    public void Split_HoldFirstFrameControllerWithNegativeOffset_GivesTodaysPositions()
    {
        var video = new SourceVideo { Source = { Value = TrimTestMedia.CreateVideoSource(60) } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        element.Objects.Add(new DrawableTimeController
        {
            OffsetPosition = { Value = MediaTime.FromSeconds(-1) },
            HoldFirstFrame = { Value = true },
        });
        var rate = new Rational(30);
        MediaTime[] times = [.. FramesFrom(MediaTime.Zero, 45, 120, rate)
            .Where((time, index) => index % 15 == 0)];
        double[] expected = [0.5, 0.5, 0.5, 1.0, 1.5];

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1.5));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.Multiple(() =>
        {
            Assert.That(BackObject<DrawableTimeController>(back).GridOffset.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(VideoPositions(times), Is.EqualTo(expected).Within(1e-6));
        });
    }

    [Test]
    public void Split_LoopControllerWithNegativeOffset_GivesTodaysPositions()
    {
        var video = new SourceVideo { Source = { Value = TrimTestMedia.CreateVideoSource(60) } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        element.Objects.Add(new DrawableTimeController
        {
            OffsetPosition = { Value = MediaTime.FromSeconds(-1) },
            Loop = { Value = true },
        });
        var rate = new Rational(30);
        int[] frames = [45, 60, 72, 75, 78, 90, 117];
        MediaTime[] times = [.. frames.Select(frame => MediaTime.FromFrames(frame, rate))];
        double[] expected = [0.5, 1.0, 1.4, -1.0, -0.9, -0.5, 0.4];

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1.5));

        Element back = _harness.Scene.Children.Single(child => child != element);
        Assert.Multiple(() =>
        {
            Assert.That(BackObject<DrawableTimeController>(back).GridOffset.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(VideoPositions(times), Is.EqualTo(expected).Within(1e-6));
        });
    }

    [Test]
    public void Split_VideoUnderANegativeOffsetControllerUndoAndRedo_RestorePositions()
    {
        var video = new SourceVideo { Source = { Value = TrimTestMedia.CreateVideoSource(60) } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        var controller = new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-1) } };
        element.Objects.Add(controller);
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 45, 120, rate);
        double[] before = VideoPositions(times);
        _harness.History.Commit("Setup");

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(45, rate));
        Element back = _harness.Scene.Children.Single(child => child != element);
        MediaTime gridOffset = BackObject<DrawableTimeController>(back).GridOffset.Value;
        Assert.That(gridOffset, Is.GreaterThan(MediaTime.Zero));
        Assert.That(VideoPositions(times), Is.EqualTo(before).Within(1e-6));

        _harness.History.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(_harness.Scene.Children, Is.EqualTo(new[] { element }));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
            Assert.That(controller.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(-1)));
            Assert.That(controller.GridOffset.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(VideoPositions(times), Is.EqualTo(before).Within(1e-6));
        });

        _harness.History.Redo();
        Element redone = _harness.Scene.Children.Single(child => child != element);
        Assert.Multiple(() =>
        {
            Assert.That(BackObject<DrawableTimeController>(redone).GridOffset.Value, Is.EqualTo(gridOffset));
            Assert.That(VideoPositions(times), Is.EqualTo(before).Within(1e-6));
        });
    }

    [Test]
    public void Split_GroupedVideoUndoAndRedo_RestoreAndRepeatOffsets()
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo(speed: 200f, offset: 1);
        var group = new DrawableGroup { Children = { video } };
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), group);
        _harness.History.Commit("Setup");

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Element back = _harness.Scene.Children.Single(child => child != element);
        MediaTime offset = BackVideo(back).OffsetPosition.Value;
        Assert.That(offset, Is.EqualTo(MediaTime.FromSeconds(3)));
        _harness.History.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(_harness.Scene.Children, Is.EqualTo(new[] { element }));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        });
        _harness.History.Redo();
        Element redone = _harness.Scene.Children.Single(child => child != element);
        Assert.That(BackVideo(redone).OffsetPosition.Value, Is.EqualTo(offset));
    }

    // An audio visualizer draws the sound its Source holds, which goes on across a cut like any other source of the
    // element (#6295). The sound of these tests gets louder evenly, so what a visualizer composes shows the part it reads.
    private const int RampRate = 44100;

    private static void WithRampSound(Action<SoundSource> body)
        => AudioTestWaves.WithTemporaryWave(RampRate, RampRate * 12, i => ((float)i / (RampRate * 12), 0f), body);

    private static SourceSound RampSound(SoundSource source, float speed = 100f)
        => new() { Source = { Value = source }, Speed = { Value = speed } };

    private static AudioWaveformDrawable Waveform(Sound? sound) => new() { Source = { Value = sound } };

    private Element Back() => _harness.Scene.Children.MaxBy(element => element.Start.Value)!;

    // What the only visualizer on screen composed at the time, through whatever holds it.
    private float[] ComposedSamples(MediaTime time)
    {
        using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        var visualizer = SingleResource<AudioVisualizerDrawable.Resource>(
            compositor.EvaluateGraphics(time).Objects.OfType<Drawable.Resource>().Single());
        // CachedSampleSpan is protected, so read the array behind it.
        var cache = (float[])typeof(AudioVisualizerDrawable.Resource)
            .GetField("_cachedSamples", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(visualizer)!;
        return cache[..visualizer.CachedSampleLength];
    }

    private void AssertComposes(MediaTime[] times, float[][] expected)
    {
        Assert.Multiple(() =>
        {
            for (int i = 0; i < times.Length; i++)
            {
                Assert.That(expected[i], Has.Some.GreaterThan(0f), $"Silent at {times[i]}.");
                // Where a speed puts a sample between two of the file's, it may round to either, about 1e-6 apart here.
                Assert.That(ComposedSamples(times[i]), Is.EqualTo(expected[i]).Within(2e-6f), $"At {times[i]}.");
            }
        });
    }

    // Cuts an element that starts at 5 s and expects its visualizer to compose at each later time what it composed uncut.
    // Each time, counted from the element's start, is late enough that the visualizer's whole window is after the cut.
    private void AssertSplitKeepsTheSamples(EngineObject[] objects, double[] times, double cutAt = 1, double length = 4)
    {
        if (_harness.Scene.FindHierarchicalParent<Project>() == null) PutSceneInAProject();
        Element element = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(length), objects);
        MediaTime[] at = [.. times.Select(time => element.Start.Value + MediaTime.FromSeconds(time))];
        float[][] uncut = [.. at.Select(ComposedSamples)];

        _service.Split(_harness.Scene, [element], element.Start.Value + MediaTime.FromSeconds(cutAt));

        AssertComposes(at, uncut);
    }

    [TestCase(typeof(AudioWaveformDrawable), 4, new[] { 1.2, 2.0, 3.0 })]
    [TestCase(typeof(AudioSpectrumDrawable), 4, new[] { 1.2, 2.0, 3.0 })]
    // The spectrogram reaches back four seconds.
    [TestCase(typeof(AudioSpectrogramDrawable), 8, new[] { 5.1, 6.0, 7.0 })]
    public void Split_AudioVisualizer_ComposesTheSamplesItComposedUncut(Type type, double length, double[] times)
        => WithRampSound(source =>
        {
            var visualizer = (AudioVisualizerDrawable)Activator.CreateInstance(type)!;
            visualizer.Source.Value = RampSound(source);
            AssertSplitKeepsTheSamples([visualizer], times, length: length);
        });

    [TestCase(200f)]
    [TestCase(50f)]
    public void Split_VisualizerSoundAtAnotherSpeed_ContinuesAtTheCut(float speed)
        => WithRampSound(source => AssertSplitKeepsTheSamples([Waveform(RampSound(source, speed))], [1.2, 2, 3]));

    [Test]
    public void Split_VisualizerSoundWithLocalSpeedKeys_ContinuesAtTheCut()
        => WithRampSound(source =>
        {
            SourceSound sound = RampSound(source);
            sound.Speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(useGlobalClock: false));
            AssertSplitKeepsTheSamples([Waveform(sound)], [1.2, 2, 3]);
        });

    [Test]
    public void Split_VisualizerSoundWithASpeedExpression_ContinuesAtTheCut()
        => WithRampSound(source =>
        {
            SourceSound sound = RampSound(source);
            sound.Speed.Expression = Expression.Create<float>("200");
            AssertSplitKeepsTheSamples([Waveform(sound)], [1.2, 2, 3]);
        });

    [Test]
    public void Split_VisualizerSoundWithAnOffset_ContinuesAtTheCut()
        => WithRampSound(source =>
        {
            SourceSound sound = RampSound(source);
            sound.OffsetPosition.Value = MediaTime.FromSeconds(1);
            AssertSplitKeepsTheSamples([Waveform(sound)], [1.2, 2, 3]);
        });

    [Test]
    public void Split_VisualizerSoundInASoundGroup_ContinuesAtTheCut()
        => WithRampSound(source => AssertSplitKeepsTheSamples(
            [Waveform(new SoundGroup { Children = { RampSound(source, 200) } })], [1.2, 2, 3]));

    [Test]
    public void Split_VisualizerSoundsOfTwoSpeedsInASoundGroup_EachContinueAtTheCut()
        => WithRampSound(source => AssertSplitKeepsTheSamples(
            [Waveform(new SoundGroup { Children = { RampSound(source, 200), RampSound(source, 50) } })], [1.2, 2, 3]));

    [Test]
    public void Split_VisualizerSoundInNestedSoundGroups_ContinuesAtTheCut()
        => WithRampSound(source => AssertSplitKeepsTheSamples(
            [Waveform(new SoundGroup { Children = { new SoundGroup { Children = { RampSound(source, 200) } } } })],
            [1.2, 2, 3]));

    [Test]
    public void Split_VisualizerInADrawableGroup_ContinuesAtTheCut()
        => WithRampSound(source => AssertSplitKeepsTheSamples(
            [new DrawableGroup { Children = { Waveform(RampSound(source, 200)) } }], [1.2, 2, 3]));

    [Test]
    public void Split_VisualizerInADrawableDecorator_ContinuesAtTheCut()
        => WithRampSound(source => AssertSplitKeepsTheSamples(
            [new DrawableDecorator { Children = { Waveform(RampSound(source, 200)) } }], [1.2, 2, 3]));

    [Test]
    public void Split_VisualizerInNestedDrawableGroups_ContinuesAtTheCut()
        => WithRampSound(source => AssertSplitKeepsTheSamples(
            [new DrawableGroup { Children = { new DrawableGroup { Children = { Waveform(RampSound(source, 200)) } } } }],
            [1.2, 2, 3]));

    // The times are where the controller puts the whole window after the cut and before the sound ends.
    [Test]
    public void Split_VisualizerUnderAFasterTimeController_ContinuesAtTheCut()
        => WithRampSound(source => AssertSplitKeepsTheSamples(
            [Waveform(RampSound(source)), new DrawableTimeController { Speed = { Value = 200f } }], [1.2, 1.5, 1.9]));

    // In reverse, the back piece plays the first part of the sound's own timeline, so at a constant speed nothing has to
    // move. A speed that changes over time has to stay where it was on that timeline.
    [TestCase(false)]
    [TestCase(true)]
    public void Split_VisualizerUnderAReverseTimeController_ContinuesAtTheCut(bool speedKeys)
        => WithRampSound(source =>
        {
            SourceSound sound = RampSound(source);
            if (speedKeys) sound.Speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(useGlobalClock: false));
            AssertSplitKeepsTheSamples(
                [Waveform(sound), new DrawableTimeController { Reverse = { Value = true } }], [1.2, 2, 3]);
        });

    // The controller counts frames of a quarter second, and the cut falls inside one. The first whole frame after it
    // starts 1.25 s after the element's start, and the visualizer draws the time of that frame until 1.5 s.
    [Test]
    public void Split_VisualizerUnderAFrameRateTimeController_ContinuesAtTheCut()
        => WithRampSound(source => AssertSplitKeepsTheSamples(
            [Waveform(RampSound(source)), new DrawableTimeController { FrameRate = { Value = 4f } }],
            [1.25, 1.4, 2, 3], cutAt: 34d / 30));

    [Test]
    public void Split_VisualizerOfASceneSound_ContinuesAtTheCut()
        => WithRampSound(source =>
        {
            var inner = new Scene(100, 100, "inner")
            {
                Uri = new Uri(Path.Combine(_harness.BasePath, "inner.scene")),
                Duration = { Value = MediaTime.FromSeconds(12) },
            };
            var element = new Element
            {
                Length = { Value = MediaTime.FromSeconds(12) },
                Uri = new Uri(Path.Combine(_harness.BasePath, $"{Guid.NewGuid():N}.inner.belm")),
            };
            element.AddObject(RampSound(source));
            inner.Children.Add(element);
            var sound = new SceneSound { Speed = { Value = 200f } };
            sound.ReferencedScene.Expression = SceneReferenceTestHelper.Create(_harness.Scene, inner);

            AssertSplitKeepsTheSamples([Waveform(sound)], [1.2, 2, 3]);
        });

    [Test]
    public void Split_VisualizerSoundSplitAgain_ContinuesAtBothCutsThroughUndoAndRedo()
        => WithRampSound(source =>
        {
            PutSceneInAProject();
            var sounds = new SoundGroup
            {
                Children = { RampSound(source, 200), new SoundGroup { Children = { RampSound(source, 50) } } },
            };
            Element element = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(4), Waveform(sounds));
            _harness.History.Commit("Setup");
            // Times in the two pieces after the first cut, past both cuts' windows.
            MediaTime[] times = [MediaTime.FromSeconds(6.25), MediaTime.FromSeconds(7.25), MediaTime.FromSeconds(8)];
            float[][] uncut = [.. times.Select(ComposedSamples)];

            _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(6));
            AssertOffsets(fast: 2, slow: 0.5);
            _service.Split(_harness.Scene, [Back()], MediaTime.FromSeconds(7));
            AssertOffsets(fast: 4, slow: 1);
            AssertComposes(times, uncut);

            _harness.History.Undo();
            AssertOffsets(fast: 2, slow: 0.5);
            _harness.History.Undo();
            AssertOffsets(fast: 0, slow: 0);
            AssertComposes(times, uncut);
            _harness.History.Redo();
            _harness.History.Redo();
            AssertOffsets(fast: 4, slow: 1);
            AssertComposes(times, uncut);

            void AssertOffsets(double fast, double slow)
            {
                var outer = (SoundGroup)BackObject<AudioWaveformDrawable>(Back()).Source.Value!;
                var nested = (SoundGroup)outer.Children[1];
                Assert.That(outer.Children[0].OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(fast)));
                Assert.That(nested.Children[0].OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(slow)));
                Assert.That(nested.Children[0].TimeRange.Value, Is.EqualTo(Back().Range));
            }
        });

    [Test]
    public void SilenceSplit_VisualizerSound_ContinuesAtEachCut()
        => WithRampSound(source =>
        {
            PutSceneInAProject();
            Element element = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(4), Waveform(RampSound(source, 200)));
            MediaTime[] times = [MediaTime.FromSeconds(6.25), MediaTime.FromSeconds(7), MediaTime.FromSeconds(8)];
            float[][] uncut = [.. times.Select(ComposedSamples)];

            new SilenceSplitService(_harness.History, new Beutl.Configuration.EditorConfig(), decoders: _decoders).Apply(
                _harness.Scene, element, [new TimeRange(MediaTime.FromSeconds(6), MediaTime.FromSeconds(0.5))],
                SilenceSplitMode.SplitOnly, false);

            Assert.That(_harness.Scene.Children, Has.Count.EqualTo(3));
            AssertComposes(times, uncut);
        });

    // The sound another element plays does not move, and neither does a sound that Source stores beside the expression.
    [TestCase(false)]
    [TestCase(true)]
    public void Split_VisualizerOfAnotherElementsSound_MovesNoOffset(bool storesASoundBesideTheExpression)
        => WithRampSound(source =>
        {
            SourceSound external = RampSound(source, 200);
            SourceSound stored = RampSound(source);
            _harness.AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(4), zIndex: 1).AddObject(external);
            AudioWaveformDrawable visualizer = Waveform(storesASoundBesideTheExpression ? stored : null);
            visualizer.Source.Expression = new ReferenceExpression<Sound?>(external.Id.Value);

            AssertSplitKeepsTheSamples([visualizer], [1.2, 2, 3]);

            var back = BackObject<AudioWaveformDrawable>(Back()).Source.Value;
            Assert.Multiple(() =>
            {
                Assert.That(external.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
                Assert.That(stored.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
                Assert.That(back?.OffsetPosition.Value, Is.EqualTo(storesASoundBesideTheExpression ? MediaTime.Zero : (MediaTime?)null));
            });
        });

    [Test]
    public void Split_VisualizerOfASoundInTheSameElement_MovesItOnce()
        => WithRampSound(source =>
        {
            SourceSound sound = RampSound(source, 200);
            AudioWaveformDrawable visualizer = Waveform(null);
            visualizer.Source.Expression = new ReferenceExpression<Sound?>(sound.Id.Value);

            AssertSplitKeepsTheSamples([sound, visualizer], [1.2, 2, 3]);

            Assert.That(BackObject<SourceSound>(Back()).OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        });

    // A sound that keeps a range of its own does not move with the element.
    [Test]
    public void Split_VisualizerOfAnAnchoredSound_KeepsItsOffsetAndRange()
        => WithRampSound(source =>
        {
            var range = new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(4));
            SourceSound sound = RampSound(source);
            sound.OffsetPosition.Value = MediaTime.FromSeconds(1);
            sound.IsTimeAnchor.Value = true;
            sound.TimeRange.Value = range;

            AssertSplitKeepsTheSamples([Waveform(sound)], [1.2, 2, 3]);

            var back = (SourceSound)BackObject<AudioWaveformDrawable>(Back()).Source.Value!;
            Assert.Multiple(() =>
            {
                Assert.That(back.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
                Assert.That(back.TimeRange.Value, Is.EqualTo(range));
            });
        });

    // Without a controller, a split has nothing to move in an anchored sound anyway. Under one it leaves the sound too,
    // as it leaves an anchored drawable.
    [Test]
    public void Split_VisualizerOfAnAnchoredSoundUnderATimeController_LeavesItsOffset()
    {
        PutSceneInAProject();
        var range = new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(4));
        var sound = new SourceSound
        {
            OffsetPosition = { Value = MediaTime.FromSeconds(1) },
            IsTimeAnchor = { Value = true },
            TimeRange = { Value = range },
        };
        Element element = AddElement(range.Start, range.Duration, Waveform(sound));
        element.AddObject(new DrawableTimeController { Speed = { Value = 200f } });

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(6));

        var back = (SourceSound)BackObject<AudioWaveformDrawable>(Back()).Source.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(back.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(back.TimeRange.Value, Is.EqualTo(range));
        });
    }

    [Test]
    public void Split_VisualizerWithoutASound_LeavesItWithoutOne()
    {
        PutSceneInAProject();
        Element element = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(4), Waveform(null));

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(6));

        Assert.That(BackObject<AudioWaveformDrawable>(Back()).Source.Value, Is.Null);
    }

    // A disabled visualizer or sound composes nothing to compare, so only the offset shows where it goes on: at 2 s, as
    // when it is enabled.
    [TestCase(false, true)]
    [TestCase(true, false)]
    public void Split_DisabledVisualizerOrSound_MovesTheSoundAsAnEnabledOne(bool visualizerEnabled, bool soundEnabled)
    {
        PutSceneInAProject();
        var sound = new SourceSound { Speed = { Value = 200f }, IsEnabled = { Value = soundEnabled } };
        var visualizer = Waveform(sound);
        visualizer.IsEnabled.Value = visualizerEnabled;
        Element element = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(4), visualizer);

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(6));

        Assert.That(BackObject<AudioWaveformDrawable>(Back()).Source.Value!.OffsetPosition.Value,
            Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    // Only a split follows the sound a visualizer holds. Slip, roll and resize treat the visualizer as before, so its
    // sound stays where it is and gives the element no original length.
    [Test]
    public void SlipRollAndResize_OfAVisualizerAlone_LeaveItsSoundAsItIs()
        => WithRampSound(source =>
        {
            SourceSound sound = RampSound(source);
            Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(1), new RectShape());
            Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(3), Waveform(sound));
            var slip = new ElementSlipService(_harness.History, decoders: _decoders);
            var resize = new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders);

            Assert.That(SlippableMedia.HasOriginalDuration(element, _decoders), Is.False);
            Assert.That(SlippableMedia.GetOriginalDuration(element, _decoders), Is.Null);
            Assert.That(slip.Slip(_harness.Scene, [element], MediaTime.FromSeconds(1)), Is.False);
            // Rolls the in point before the start of the sound, and resizes past its twelve seconds.
            Assert.That(
                resize.Roll(_harness.Scene, [new ElementTrimPair(front, element)], MediaTime.FromSeconds(-0.5)), Is.True);
            resize.Resize(_harness.Scene,
                [new ElementResizeRequest(element, element.Start.Value, MediaTime.FromSeconds(20), 0)]);

            Assert.Multiple(() =>
            {
                Assert.That(element.Range,
                    Is.EqualTo(new TimeRange(MediaTime.FromSeconds(0.5), MediaTime.FromSeconds(20))));
                Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
            });
        });
}

// Stands in for an extension's source: Sound supplies the offset and speed, and the type adds only its length.
public sealed partial class ContractOnlySound : Sound, ITimeMappedSource
{
    public ContractOnlySound() => ScanProperties<ContractOnlySound>();

    MediaTime? ITimeMappedSource.GetSourceDuration(Beutl.Media.Decoding.DecoderRegistry? decoders) => MediaTime.FromSeconds(10);

    public partial class Resource
    {
        public override SoundSource.Resource? GetSoundSource() => null;
    }
}

public sealed partial class ContractOnlyVideo : SourceVideo
{
    public ContractOnlyVideo() => ScanProperties<ContractOnlyVideo>();
}
