using Beutl;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Audio.Effects;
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
    // before the cut, as on main; #6320 and #6352 also keep their under-controller differences on main,
    // so those cases are not required here.
    [TestCase("card", -31, "controller", "one", 15)]
    [TestCase("card", 0, "innerStep", "two", 0)]
    [TestCase("card", -40, "outerStep", "batch", 0)]
    [TestCase("card with group", -40, "innerStep", "one", 0)]
    [TestCase("card with group", 20, "outerStep", "two", 15)]
    [TestCase("card with group", -31, "controller", "batch", 0)]
    [TestCase("card with decorator", -31, "outerStep", "one", 15)]
    [TestCase("card with decorator", 20, "controller", "two", 0)]
    [TestCase("card with decorator", -40, "innerStep", "batch", 0)]
    [TestCase("card with brush", 0, "outerStep", "one", 0)]
    [TestCase("card with brush", -40, "controller", "two", 15)]
    [TestCase("card with brush", -31, "innerStep", "batch", 0)]
    [TestCase("Group3D", -40, "controller", "one", 0)]
    [TestCase("Group3D", 20, "innerStep", "two", 0)]
    [TestCase("Group3D", -31, "outerStep", "batch", 15)]
    [TestCase("Group3D in Group3D", -31, "innerStep", "one", 0)]
    [TestCase("Group3D in Group3D", 20, "outerStep", "two", 15)]
    [TestCase("Group3D in Group3D", -40, "controller", "batch", 0)]
    [TestCase("Extrusion3D", 0, "innerStep", "one", 0)]
    [TestCase("Extrusion3D", -40, "outerStep", "two", 15)]
    [TestCase("Extrusion3D", -31, "controller", "batch", 0)]
    [TestCase("card through flow", -40, "outerStep", "one", 15)]
    [TestCase("card through flow", -31, "outerStep", "two", 0)]
    [TestCase("card through flow", 20, "innerStep", "batch", 0)]
    [TestCase("3D scene in card", 0, "controller", "one", 0)]
    [TestCase("3D scene in card", -31, "innerStep", "two", 15)]
    [TestCase("3D scene in card", -40, "outerStep", "batch", 0)]
    public void SplitPlayback_ThreeDimensionScenes(string layout, int offset, string retime, string cut, int innerStart)
    {
        var rate = new Rational(30);
        var start = MediaTime.FromSeconds(5);
        MediaTime F(int frames) => MediaTime.FromFrames(frames, rate);
        var times = FramesFrom(start, 0, 120, rate);

        (double[] Starts, bool[] Drawn, (MediaTime? Time, bool Visible, double Start, bool Drawn)[] Held) ReadFrames()
        {
            var held = new List<(MediaTime?, bool, double, bool)>();
            var live = ReadSceneFrames(times, frame =>
            {
                var roots = frame.Objects.OfType<Drawable.Resource>();
                var current = roots.SelectMany(Descendants).OfType<SceneDrawable.Resource>().Single();
                if (retime == "controller") return current;

                // The held input is evaluated separately. A Scene3D fed through the flow can hold
                // no card even before the cut, so compare the sample clock even for an empty input.
                Drawable.Resource target = retime == "innerStep" ? current : roots.OfType<Scene3D.Resource>().Single();
                var sample = ((SteppedMotion.Resource)target.FilterEffect!).Sample;
                var picture = sample?.Resource is { } resource
                    ? Descendants(resource).OfType<SceneDrawable.Resource>().SingleOrDefault()?.Frame
                    : null;
                bool visible = sample is { IsVisible: true };
                held.Add((sample?.Time, visible, picture?.Time.Start.ToSeconds() ?? double.NaN,
                    visible && picture is { Objects.Length: > 0 }));
                return current;
            });
            return (live.Starts, live.Drawn, [.. held]);
        }

        PutSceneInAProject();
        Scene inner = CreateInnerScene(MediaTime.Zero, F(innerStart));
        var scene = new SceneDrawable { OffsetPosition = { Value = F(offset) } };
        scene.ReferencedScene.Expression = SceneReferenceTestHelper.Create(_harness.Scene, inner);
        EngineObject[] objects = ArrangeSceneInThreeDimensions(layout, scene);
        Element element = AddElement(start, F(120), objects);
        switch (retime)
        {
            case "controller":
                element.Objects.Add(new DrawableTimeController { FrameRate = { Value = 4f } });
                break;
            case "innerStep":
                scene.FilterEffect.Value = new SteppedMotion { FrameRate = { Value = 4f } };
                break;
            case "outerStep":
                objects.OfType<Scene3D>().Single().FilterEffect.Value = new SteppedMotion { FrameRate = { Value = 4f } };
                break;
            default:
                throw new ArgumentException(nameof(retime));
        }

        var uncut = ReadFrames();
        var first = start + F(31);
        var second = start + F(62);
        if (cut == "batch")
            new SilenceSplitService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders)
                .Apply(_harness.Scene, element, [new TimeRange(first, second - first)], SilenceSplitMode.SplitOnly, false);
        else
        {
            _service.Split(_harness.Scene, [element], first);
            if (cut == "two") _service.Split(_harness.Scene, [Back()], second);
        }

        var after = ReadFrames();
        string label = $"{layout}, offset {offset} frames, {retime}, {cut}, inner starts at frame {innerStart}";
        Assert.Multiple(() =>
        {
            Assert.That(_harness.Scene.Children, Has.Count.EqualTo(cut == "one" ? 2 : 3), label);
            Assert.That(uncut.Drawn.Any(static drawn => drawn), Is.True, label);
            Assert.That(after.Starts, Is.EqualTo(uncut.Starts).Within(1e-6), label);
            Assert.That(after.Held, Is.EqualTo(uncut.Held), label);
            Assert.That(after.Drawn, Is.EqualTo(uncut.Drawn), label);
        });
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

    // What a cut leaves for the frame rate is no part of a loop or a hold that the piece gets afterwards.
    [Test]
    public void Split_PieceThatWasGivenALoopOrAHold_PlaysOnAsItWas([Values("loop", "hold", "hold, first cut between frames")] string kind)
    {
        bool loops = kind == "loop";
        bool betweenFrames = kind.Contains("between");
        var controller = new DrawableTimeController { FrameRate = { Value = 4 } };
        Element element = AddVideoUnder(controller);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 0, 120, new Rational(30));
        _service.Split(_harness.Scene, [element], times[betweenFrames ? 33 : 45]);
        DrawableTimeController back = BackObject<DrawableTimeController>(Back());
        back.OffsetPosition.Value = MediaTime.FromSeconds(loops ? 0 : -1);
        back.Speed.Value = loops ? 200 : 100;
        back.Loop.Value = loops;
        back.HoldFirstFrame.Value = !loops;
        double[] before = VideoPositions(times);

        _service.Split(_harness.Scene, [Back()], times[90]);

        // The controller's frames of the last piece can start anew then, but nothing before the cut changes.
        int end = betweenFrames ? 90 : 120;
        Assert.That(VideoPositions(times[..end]), Is.EqualTo(before[..end]).Within(1e-6));
    }

    // A portal can bring in one clip after the other, and a cut is in one of them (#6601). One that is hidden or muted is not played.
    [Test]
    public void Split_ControllerOfClipsInARow_PlaysThemOn([Values("reverse", "last", "speed 50")] string kind,
        [Values("shown", "hidden", "muted")] string first)
    {
        PutSceneInAProject();
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(8));
        element.AddObject(new DrawableTimeController
        {
            AdjustTimeRange = { Value = true },
            Speed = { Value = kind == "speed 50" ? 50 : kind == "last" ? 200 : 100 },
            Reverse = { Value = kind == "reverse" },
            HoldLastFrame = { Value = kind == "last" },
        });
        element.Objects.OfType<PortalObject>().Single().Count.Value = 5;
        Element[] clips = [.. new[] { (1, 1), (2, 4), (6, 3) }.Select(clip =>
            _harness.AddElement(MediaTime.FromSeconds(clip.Item1), MediaTime.FromSeconds(clip.Item2), 1))];
        foreach (Element clip in clips) clip.AddObject(CreateGroupedVideo(offset: 5));
        Element cut = clips[1];
        MediaTime[] times = FramesFrom(MediaTime.FromSeconds(1), 0, 240, new Rational(30));
        if (first != "shown")
        {
            foreach (Element clip in clips[1..]) _harness.Scene.Children.Remove(clip);
            clips[0].Length.Value = MediaTime.FromSeconds(6);
            clips[0].ZIndex.Value = 2;
            cut = _harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(4), 1);
            cut.AddObject(CreateGroupedVideo());
            cut.IsVisibleInOutput.Value = first != "hidden";
            times = times[..180];
            if (first == "muted")
            {
                _harness.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 }, IsVideoMuted = { Value = true } });
                cut = clips[0];
            }
        }
        double[] uncut = VideoPositions(times);

        _service.Split(_harness.Scene, [element, cut], MediaTime.FromSeconds(4));

        Assert.That(VideoPositions(times), Is.EqualTo(uncut).Within(1e-6));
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

    // Under a frame-rate controller a cut keeps every sample, inside a step and on its grid.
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
        foreach (int cut in (int[])[47, 45])
        {
            _service.Split(_harness.Scene, [element], MediaTime.FromFrames(cut, fps));
            // The piece in front of the cut shows its own frames.
            Assert.That(Read()[(cut - 45)..], Is.EqualTo(uncut[(cut - 45)..]), $"Cut at frame {cut}");
            _harness.History.Undo();
        }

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

    // Where each sample of the first sampling effect on screen reads its source, down to the source pictures, and null
    // for a transparent sample.
    private MediaTime?[][] TrailPositions(MediaTime[] times)
    {
        using var compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
        return times.Select(time =>
        {
            var objects = compositor.EvaluateGraphics(time, new Rational(30)).Objects;
            var root = objects.OfType<DrawableTimeController.Resource>().SingleOrDefault()
                ?? objects.OfType<Drawable.Resource>().Single();
            var effect = Descendants(root).OfType<Drawable.Resource>().Select(d => d.FilterEffect)
                .First(f => f is Echo.Resource or MotionBlur.Resource or FilterEffectGroup.Resource { Children.Count: > 0 });
            return SamplingEffectInputs(effect!).Select(x => x.Position).ToArray();
        }).ToArray();
    }

    private static string Describe(MediaTime?[] samples)
        => $"{samples.Count(p => p != null)} of {samples.Length} visible, {string.Join(" ", samples.Select(p => p?.ToSeconds().ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) ?? "-"))}";

    // After any split, every sample of every frame of every piece has the visibility and the source position that it had
    // in the uncut element (#6321, #6372).
    [Test]
    public void Split_EveryPieceKeepsTheUncutPictures()
    {
        PutSceneInAProject();
        var fps = new Rational(30);
        string[] layouts = ["video", "group", "both", "controller", "target", "controllerBoth"];
        string[] effects = ["positive", "negative", "start", "center", "end", "mix", "echoBlur", "negativeBlur", "blurEcho", "stepEcho"];
        // The element is 12 frames long. The copies reach 6 frames past the frame shown and Motion Blur up to 8, so a cut at
        // frame 10 is nearer to the uncut end than they reach. Frame 10 is on Stepped Motion's 12 fps grid and frame 4 is not
        // (#6447). Comparing after each cut covers one cut at either place and two cuts in either order.
        int[][] sequences = [[4, 10], [10, 4]];
        static Echo Copies(float interval) => new() { Interval = { Value = interval }, Count = { Value = 3 } };
        var failures = new List<string>();
        // Every effect and placement runs both sequences, with the start and the speeds taking turns. Undo puts the uncut
        // element back for the next one.
        for (int i = 0; i < effects.Length; i++)
            for (int j = 0; j < layouts.Length; j++)
            {
                string layout = layouts[j];
                string kind = effects[i];
                var start = MediaTime.FromSeconds((i + j) % 2 * 5);
                float speed = (i / 2 + j) % 2 == 0 ? 100 : 50;
                float clock = (i + j / 2) % 2 == 0 ? 100 : 200;
                var video = CreateGroupedVideo(speed);
                var controller = new DrawableTimeController { Speed = { Value = clock } };
                var group = new DrawableGroup();
                if (layout is "group" or "both") group.Children.Add(video);
                Drawable owner = layout switch
                {
                    "group" or "both" => group,
                    "controller" or "controllerBoth" => controller,
                    _ => video
                };
                var blur = new MotionBlur { ShutterAngle = { Value = 3600 }, Samples = { Value = 2 } };
                if (kind == "start") blur.ShutterPosition.Value = ShutterPosition.Start;
                if (kind == "end") blur.ShutterPosition.Value = ShutterPosition.End;
                if (kind == "mix") blur.SourceMix.Value = 50;
                owner.FilterEffect.Value = kind switch
                {
                    "positive" => Copies(0.1f),
                    "negative" => Copies(-0.1f),
                    "echoBlur" => new FilterEffectGroup { Children = { Copies(0.1f), blur } },
                    "negativeBlur" => new FilterEffectGroup { Children = { Copies(-0.1f), blur } },
                    "blurEcho" => new FilterEffectGroup { Children = { blur, Copies(0.1f) } },
                    "stepEcho" => new FilterEffectGroup { Children = { new SteppedMotion(), Copies(0.1f) } },
                    _ => blur
                };
                if (layout is "both" or "controllerBoth") video.FilterEffect.Value = Copies(0.1f);
                AddElement(start, MediaTime.FromFrames(12, fps), layout switch
                {
                    "group" or "both" => [group],
                    "video" => [video],
                    _ => [video, controller]
                });
                _harness.History.Commit("Setup");
                var times = FramesFrom(start, 0, 12, fps);
                var expected = TrailPositions(times);
                foreach (int[] cuts in sequences)
                {
                    for (int n = 1; n <= cuts.Length; n++)
                    {
                        var cut = times[cuts[n - 1]];
                        var piece = _harness.Scene.Children.Single(e => e.Range.Contains(cut));
                        _service.Split(_harness.Scene, [piece], cut);
                        string label = $"{layout}, {kind}, start {start.ToSeconds()} s, speed {speed}, controller {clock}, cuts {string.Join(",", cuts[..n])}";
                        Assert.That(_harness.Scene.Children, Has.Count.EqualTo(n + 1), label);
                        var actual = TrailPositions(times);
                        for (int frame = 0; frame < times.Length; frame++)
                        {
                            if (!actual[frame].SequenceEqual(expected[frame]))
                            {
                                failures.Add($"{label}, frame {frame}: {Describe(expected[frame])} became {Describe(actual[frame])}");
                            }
                        }
                    }
                    foreach (int _ in cuts) _harness.History.Undo();
                    Assert.That(_harness.Scene.Children, Has.Count.EqualTo(1));
                }
                _harness.Scene.Children.Clear();
            }
        Assert.That(failures, Is.Empty, $"{failures.Count} changed frames:\n{string.Join("\n", failures)}");
    }

    // A reference draws the effect of A on B, which keeps its own time, so splitting A alone changes no sample of B. The
    // front piece of A, and a presenter of the drawable of A, still sample as the uncut A did before the cut.
    [Test]
    public void Split_ElementsThatReferToTheEffectKeepTheirSamples()
    {
        PutSceneInAProject();
        var fps = new Rational(30);
        var failures = new List<string>();
        // A is 12 frames long and is cut at frame 5, as above. B is shorter or longer than A.
        var combinations =
            from expression in new[] { false, true }
            from blur in new[] { false, true }
            from place in new[] { "video", "group", "effect group" }
            from length in new[] { 8, 16 }
            from seconds in new[] { 0, 5 }
            select (expression, blur, place, length, seconds);
        foreach (var (expression, blur, place, length, seconds) in combinations)
        {
            FilterEffect effect = blur
                ? new MotionBlur { ShutterAngle = { Value = 3600 }, Samples = { Value = 2 } }
                : new Echo { Interval = { Value = 0.1f }, Count = { Value = 3 } };
            var source = CreateGroupedVideo();
            source.FilterEffect.Value = effect;
            Element a = AddElement(MediaTime.Zero, MediaTime.FromFrames(12, fps), source);

            var reference = new FilterEffectPresenter();
            if (expression) reference.Target.Expression = Expression.CreateReference<FilterEffect>(effect.Id.Value);
            else reference.Target.Value = effect;
            var video = CreateGroupedVideo(offset: 1);
            Drawable referring = place == "group" ? new DrawableGroup { Children = { video } } : video;
            referring.FilterEffect.Value = place == "effect group"
                ? new FilterEffectGroup { Children = { reference } }
                : reference;
            var start = MediaTime.FromSeconds(seconds);
            _harness.AddElement(start, MediaTime.FromFrames(length, fps), 1).AddObject(referring);

            var presenter = new DrawablePresenter();
            presenter.Target.Expression = Expression.CreateReference<Drawable>(source.Id.Value);
            _harness.AddElement(MediaTime.Zero, MediaTime.FromFrames(12, fps), 2).AddObject(presenter);
            _harness.History.Commit("Setup");

            (string Name, Drawable Drawable, MediaTime[] Times)[] views =
            [
                ("B", referring, FramesFrom(start, 0, length, fps)),
                ("the front piece of A", source, FramesFrom(MediaTime.Zero, 0, 5, fps)),
                ("the presenter", presenter, FramesFrom(MediaTime.Zero, 0, 5, fps)),
            ];
            var expected = views.Select(view => Samples(view.Drawable, view.Times)).ToArray();

            _service.Split(_harness.Scene, [a], MediaTime.FromFrames(5, fps));

            for (int v = 0; v < views.Length; v++)
            {
                var actual = Samples(views[v].Drawable, views[v].Times);
                for (int frame = 0; frame < actual.Length; frame++)
                {
                    if (!actual[frame].SequenceEqual(expected[v][frame]))
                    {
                        failures.Add($"{(blur ? "Motion Blur" : "Echo")} referred to by "
                            + $"{(expression ? "expression" : "value")} on the {place} of B, {length} frames long at "
                            + $"{seconds} s: {views[v].Name}, frame {frame}: {Describe(expected[v][frame])} became "
                            + Describe(actual[frame]));
                    }
                }
            }
            _harness.Scene.Children.Clear();
        }

        Assert.That(failures, Is.Empty, $"{failures.Count} changed frames:\n{string.Join("\n", failures)}");

        MediaTime?[][] Samples(Drawable drawable, MediaTime[] times)
        {
            using var compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
            return times.Select(time =>
            {
                var shown = compositor.EvaluateGraphics(time, fps).Objects.OfType<Drawable.Resource>()
                    .Single(item => item.GetOriginal() == drawable);
                if (shown is DrawablePresenter.Resource { Target: { } target }) shown = target;
                return SamplingEffectInputs(Sampling(shown.FilterEffect!)).Select(x => x.Position).ToArray();
            }).ToArray();
        }

        static FilterEffect.Resource Sampling(FilterEffect.Resource effect) => effect switch
        {
            FilterEffectPresenter.Resource presenter => Sampling(presenter.Target!),
            FilterEffectGroup.Resource group => Sampling(group.Children.Single()),
            _ => effect
        };
    }

    private static Echo LaterEcho(float interval = 0.1f) => new() { Interval = { Value = interval } };

    // The two rows of #6372: the copies after the cut were transparent in the front piece.
    [TestCase(false)]
    [TestCase(true)]
    public void Split_LaterPicturesMatchBeforeCut(bool blur)
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        video.FilterEffect.Value = blur ? new MotionBlur { ShutterAngle = { Value = 3600 } } : LaterEcho();
        var element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), video);
        var fps = new Rational(30);
        var times = FramesFrom(MediaTime.Zero, 0, 45, fps);
        var expected = TrailPositions(times);
        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(45, fps));
        var actual = TrailPositions(times);
        var changed = Enumerable.Range(0, 45).Where(i => !expected[i].SequenceEqual(actual[i])).ToArray();
        TestContext.Out.WriteLine($"Frame 44 uncut: {Describe(expected[44])}");
        TestContext.Out.WriteLine($"Frame 44 front piece: {Describe(actual[44])}");
        TestContext.Out.WriteLine($"Frames changed: {string.Join(", ", changed)}");
        Assert.That(changed, Is.Empty);
    }

    // Samples exactly at the cut and exactly at the uncut element's end, and one flick before each.
    [Test]
    public void Split_SamplesAtTheCutAndTheUncutEnd([Values(0, 5)] int seconds)
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        video.FilterEffect.Value = LaterEcho(0.25f);
        var start = MediaTime.FromSeconds(seconds);
        Element element = AddElement(start, MediaTime.FromSeconds(2), video);
        // At the first time the second copy is at the cut and the fourth at the uncut end; at the second, one flick
        // before each.
        MediaTime atCut = start + MediaTime.FromSeconds(1.25);
        MediaTime[] times = [atCut, atCut - new MediaTime(1)];
        var expected = TrailPositions(times);
        Assert.That(expected.Select(samples => samples.Count(p => p != null)), Is.EqualTo(new[] { 3, 4 }));

        _service.Split(_harness.Scene, [element], start + MediaTime.FromSeconds(1.5));

        Assert.That(TrailPositions(times), Is.EqualTo(expected));
    }

    // A child that keeps its own start and range keeps them through a split, so its samples stay as they were.
    [Test]
    public void Split_AnchoredChild_ShowsItsUncutSamples([Values] bool groupEffect)
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        video.FilterEffect.Value = LaterEcho();
        var group = new DrawableGroup { Children = { video } };
        if (groupEffect) group.FilterEffect.Value = LaterEcho();
        AddElement(MediaTime.Zero, MediaTime.FromSeconds(2), group);
        video.IsTimeAnchor.Value = true;
        video.TimeRange.Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1.6));
        var times = FramesFrom(MediaTime.Zero, 0, 60, new Rational(30));
        var expected = TrailPositions(times);
        Assert.That(expected.SelectMany(samples => samples), Has.Some.Null);

        _service.Split(_harness.Scene, [_harness.Scene.Children.Single()], MediaTime.FromSeconds(1.5));

        Assert.That(TrailPositions(times), Is.EqualTo(expected));
    }

    // Dragging the end keeps the content in place, so the uncut end stays where it was.
    [Test]
    public void Split_TrailAfterDraggingTheFrontEnd_MatchesTheUncutElement()
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        // The copies reach 0.75 s past the frame shown, so the frames from 1.25 s sample past the uncut end.
        video.FilterEffect.Value = LaterEcho(0.25f);
        var fps = new Rational(30);
        var start = MediaTime.FromSeconds(5);
        Element front = AddElement(start, MediaTime.FromSeconds(2), video);
        var times = FramesFrom(start, 0, 45, fps);
        var uncut = TrailPositions(times);
        _service.Split(_harness.Scene, [front], start + MediaTime.FromSeconds(1.5));
        _harness.Scene.Children.Remove(Back());
        _harness.History.Commit("Remove the back piece");
        var resize = new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders);

        void DragEndTo(double length)
        {
            resize.Resize(_harness.Scene, [new(front, start, MediaTime.FromSeconds(length), front.ZIndex.Value)]);
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(length)));
        }

        Assert.That(TrailPositions(times), Is.EqualTo(uncut), "after the split");

        // Past the uncut end the longer piece shows its own content, so only the frames that sample before it compare.
        DragEndTo(2.5);
        Assert.That(TrailPositions(times[..38]), Is.EqualTo(uncut[..38]), "dragged past the uncut end");

        DragEndTo(1.2);
        Assert.That(TrailPositions(times[..36]), Is.EqualTo(uncut[..36]), "dragged inwards");

        DragEndTo(1.5);
        Assert.That(TrailPositions(times), Is.EqualTo(uncut), "dragged back to the cut");

        // Split again, the longer of the stored end and the piece's own counts.
        DragEndTo(2.5);
        var all = FramesFrom(start, 0, 75, fps);
        var dragged = TrailPositions(all);
        _service.Split(_harness.Scene, [front], start + MediaTime.FromSeconds(1.6));
        Assert.That(TrailPositions(all), Is.EqualTo(dragged), "split again past the uncut end");
    }

    // Rolling or sliding the start of a piece keeps its content in place, so its uncut end stays where it was. A slide
    // moves a middle element with its content.
    [TestCase("roll")]
    [TestCase("rollBack")]
    [TestCase("slideStart")]
    [TestCase("slideMiddle")]
    public void Split_TrailAfterMovingTheStartOfAMiddlePiece_MatchesTheUncutElement(string edit)
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        video.FilterEffect.Value = LaterEcho(0.25f);
        var fps = new Rational(30);
        var start = MediaTime.FromSeconds(5);
        var scene = _harness.Scene;
        Element first = AddElement(start, MediaTime.FromSeconds(2), video);
        var times = FramesFrom(start, 0, 60, fps);
        var uncut = TrailPositions(times);
        foreach (double cut in new[] { 0.5, 0.7, 1.4 })
        {
            var piece = scene.Children.Single(e => e.Range.Contains(start + MediaTime.FromSeconds(cut)));
            _service.Split(scene, [piece], start + MediaTime.FromSeconds(cut));
        }

        Element Piece(double at) => scene.Children.Single(e => e.Start.Value == start + MediaTime.FromSeconds(at));
        Element before = Piece(0.5), middle = Piece(0.7), after = Piece(1.4);
        Assert.That(TrailPositions(times), Is.EqualTo(uncut), "after the splits");
        var resize = new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders);
        var delta = MediaTime.FromFrames(edit == "rollBack" ? -4 : 6, fps);
        Element? moved = null;
        switch (edit)
        {
            case "roll" or "rollBack":
                Assert.That(resize.Roll(scene, [new(before, middle)], delta), Is.True);
                break;
            case "slideStart":
                Assert.That(resize.Slide(scene, [new ElementSlideLane(first, [before], middle)], delta), Is.True);
                moved = before;
                break;
            case "slideMiddle":
                Assert.That(resize.Slide(scene, [new ElementSlideLane(before, [middle], after)], delta), Is.True);
                moved = middle;
                break;
        }

        // A moved piece shows what it showed, later or earlier by the move; every other frame stays as in the uncut element.
        var expected = times.Select((time, frame)
            => moved?.Range.Contains(time) == true ? uncut[frame - 6] : uncut[frame]).ToArray();
        Assert.That(TrailPositions(times), Is.EqualTo(expected));
        _harness.History.Undo();
        Assert.That(TrailPositions(times), Is.EqualTo(uncut), "after undo");
    }

    // A roll of the cut keeps the content of both pieces in place, so no frame changes.
    [TestCase(9)]
    [TestCase(-24)]
    public void Split_TrailAfterRollingTheCut_MatchesTheUncutElement(int frames)
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        video.FilterEffect.Value = LaterEcho(0.25f);
        var fps = new Rational(30);
        var start = MediaTime.FromSeconds(5);
        Element front = AddElement(start, MediaTime.FromSeconds(2), video);
        var times = FramesFrom(start, 0, 60, fps);
        var uncut = TrailPositions(times);
        _service.Split(_harness.Scene, [front], start + MediaTime.FromSeconds(1.5));
        var resize = new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders);

        Assert.That(resize.Roll(_harness.Scene, [new(front, Back())], MediaTime.FromFrames(frames, fps)), Is.True);

        Assert.That(TrailPositions(times), Is.EqualTo(uncut));
    }

    // Every piece but the last saves how far the uncut element ran; undo, redo and a reload give it back.
    [TestCase(false)]
    [TestCase(true)]
    public void Split_Trail_SavesTheUncutEndOfEveryPieceButTheLast(bool blur)
    {
        var shape = new RectShape { FilterEffect = { Value = blur ? new MotionBlur() : LaterEcho() } };
        var element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), shape);
        _harness.History.Commit("Setup");
        const string key = nameof(Echo.UncutDuration);
        static string Saved(Element piece) => CoreSerializer.SerializeToJsonObject(piece).ToString();
        static MediaTime Uncut(Element piece)
            => ((IUncutEndInput)BackObject<RectShape>(piece).FilterEffect.Value!).UncutDuration.Value;
        Element FirstPiece() => _harness.Scene.Children.MinBy(e => e.Start.Value)!;
        Assert.That(Saved(element), Does.Not.Contain(key), "never split");

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1.5));

        Assert.That(Uncut(element), Is.EqualTo(MediaTime.FromSeconds(4)), "front piece");
        Assert.That(Saved(Back()), Does.Not.Contain(key), "last piece");
        var restored = (Element)CoreSerializer.DeserializeFromJsonObject(
            CoreSerializer.SerializeToJsonObject(element), typeof(Element));
        Assert.That(Uncut(restored), Is.EqualTo(MediaTime.FromSeconds(4)), "reloaded");

        _harness.History.Undo();
        Assert.That(_harness.Scene.Children, Has.Count.EqualTo(1));
        Assert.That(Saved(_harness.Scene.Children.Single()), Does.Not.Contain(key), "undone");
        _harness.History.Redo();
        Assert.That(Uncut(FirstPiece()), Is.EqualTo(MediaTime.FromSeconds(4)), "redone");

        // The new middle piece keeps the uncut end, the new last piece saves nothing.
        _service.Split(_harness.Scene, [FirstPiece()], MediaTime.FromSeconds(0.5));
        var ordered = _harness.Scene.Children.OrderBy(e => e.Start.Value).ToArray();
        Assert.That(Uncut(ordered[0]), Is.EqualTo(MediaTime.FromSeconds(4)));
        Assert.That(Uncut(ordered[1]), Is.EqualTo(MediaTime.FromSeconds(3.5)));
        Assert.That(Saved(ordered[2]), Does.Not.Contain(key));

        // Dragged out to the uncut end and split again, the part that reaches that end saves nothing.
        _harness.Scene.Children.Remove(ordered[2]);
        _harness.History.Commit("Remove the last piece");
        new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders)
            .Resize(_harness.Scene, [new(ordered[1], ordered[1].Start.Value, MediaTime.FromSeconds(3.5), ordered[1].ZIndex.Value)]);
        _service.Split(_harness.Scene, [ordered[1]], MediaTime.FromSeconds(2));
        Assert.That(Uncut(ordered[1]), Is.EqualTo(MediaTime.FromSeconds(3.5)));
        Assert.That(Saved(Back()), Does.Not.Contain(key));
    }

    // An element that was trimmed but never split shows nothing past its end, and saves nothing new.
    [Test]
    public void Split_Trail_ATrimmedElementStillShowsNothingPastItsEnd()
    {
        PutSceneInAProject();
        var video = CreateGroupedVideo();
        video.FilterEffect.Value = LaterEcho(0.25f);
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(2), video);
        _harness.History.Commit("Setup");
        var resize = new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders);
        resize.Resize(_harness.Scene, [new(element, MediaTime.Zero, MediaTime.FromSeconds(1.5), element.ZIndex.Value)]);

        var samples = TrailPositions([MediaTime.FromSeconds(1.25)])[0];

        Assert.That(samples.Select(p => p != null), Is.EqualTo(new[] { true, false, false, false }));
        Assert.That(CoreSerializer.SerializeToJsonObject(element).ToString(), Does.Not.Contain(nameof(Echo.UncutDuration)));
    }

    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public void Split_TrailOnMovingShape_PreservesLocalTransformAndPixels(bool later)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            PutSceneInAProject();
            var move = new TranslateTransform();
            // All four copies are inside the 100 px frame, before the shown frame or after it.
            MotionBlurTests.Animate(move.X, later ? -248 : -192, later ? 80 : 112);
            var shape = new RectShape
            {
                Width = { Value = 12 },
                Height = { Value = 64 },
                Fill = { Value = new SolidColorBrush(Colors.White) },
                Transform = { Value = move },
                FilterEffect = { Value = later ? LaterEcho() : new Echo() }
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
            // Later copies are compared on the last frame of the front piece, earlier ones on the first of the back.
            var shown = later ? MediaTime.FromFrames(44, new Rational(30)) : cut;
            using Bitmap expected = Render(out var before);
            Assert.That(before, Has.Length.EqualTo(4));
            _service.Split(_harness.Scene, [element], cut);
            using Bitmap actual = Render(out var after);
            if (later && Environment.GetEnvironmentVariable("BEUTL_HEADLESS_CAPTURE_DIR") is { Length: > 0 } directory)
            {
                expected.Save(Path.Combine(directory, "uncut.png"));
                actual.Save(Path.Combine(directory, "split.png"));
            }
            Assert.That(after, Is.EqualTo(before));
            Assert.That(ImageMetrics.MaximumAbsoluteErrorPerChannel(expected, actual), Is.EqualTo(default(RgbaMaximumError)));

            Bitmap Render(out float[] positions)
            {
                using var renderer = new SceneRenderer(_harness.Scene, new SceneRenderServices(TestFonts.Manager, _decoders), RenderIntent.Delivery);
                var frame = renderer.Compositor.EvaluateGraphics(shown, new Rational(30, 1));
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
        var actual = Read();
        for (int i = 0; i < times.Length; i++)
            Assert.That(actual[i].Select(sample => sample.Position.ToSeconds()),
                Is.EqualTo(uncut[i].Select(sample => sample.Position.ToSeconds())).Within(1e-6), $"Frame {frame + i}");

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
            foreach (var drawable in Descendants(sample.Resource!).OfType<Drawable.Resource>())
            {
                if (drawable.FilterEffect is { } inner)
                    foreach (var item in SamplingEffectInputs(inner)) yield return item;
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
    // With key frames, the video's speed goes on from before the back piece as well (#6447).
    [TestCase(false, "0.75", 30, false)]
    [TestCase(true, "0.75", 30, false)]
    [TestCase(false, "10", 31, false)]
    [TestCase(true, "10", 31, false)]
    [TestCase(false, "10", 31, true)]
    [TestCase(false, "10", 31, false, true)]
    public void Split_ControllerFrameRate_ShowsTheFramesTheUncutClipShowed(
        bool expression, string frameRate, int cutFrame, bool reverse, bool isKeyed = false)
    {
        var controller = new DrawableTimeController { Speed = { Value = 200f }, Reverse = { Value = reverse } };
        if (expression) controller.FrameRate.Expression = Expression.Create<float>(frameRate);
        else controller.FrameRate.Value = float.Parse(frameRate, System.Globalization.CultureInfo.InvariantCulture);
        Element element = AddVideoUnder(controller);
        if (isKeyed)
        {
            element.Objects.OfType<SourceVideo>().Single().Speed.SetKeyFrameAnimation(new KeyFrameAnimation<float>
            {
                KeyFrames =
                {
                    new KeyFrame<float> { Value = { Value = 100 } },
                    new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(10) }, Value = { Value = 200 } },
                },
            });
        }
        var rate = new Rational(30);
        // Played in reverse at 200%, the 4 s clip reaches the video's start at 2 s, past which the uncut clip reads the end.
        int end = reverse ? 60 : 120;
        MediaTime[] times = [.. Enumerable.Range(cutFrame, end - cutFrame).Select(frame => MediaTime.FromFrames(frame, rate))];
        double[] uncut = ComposedPositions(times);

        _service.Split(_harness.Scene, [element], MediaTime.FromFrames(cutFrame, rate));

        Assert.That(ComposedPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    // At 70 % the controller's clock reaches some steps a flick short, as playback cuts fractions off.
    [Test]
    public void Split_SteppedMotionUnderAController_HoldsThePicturesTheUncutClipHeld([Values(70f, 200f)] float speed)
    {
        Element element = AddVideoUnder(new DrawableTimeController { Speed = { Value = speed } });
        element.Objects.OfType<SourceVideo>().Single().FilterEffect.Value = new SteppedMotion();
        MediaTime[] times = FramesFrom(MediaTime.Zero, 10, 120, new Rational(30));
        double[] uncut = Read();

        _service.Split(_harness.Scene, [element], times[0]);

        Assert.That(Read(), Is.EqualTo(uncut).Within(1e-6));

        double[] Read()
        {
            using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
            return [.. times.Select(time =>
            {
                var root = compositor.EvaluateGraphics(time).Objects.OfType<Drawable.Resource>().Single();
                var step = (SteppedMotion.Resource)SingleResource<SourceVideo.Resource>(root).FilterEffect!;
                var video = (SourceVideo.Resource)step.Sample!.Resource!;
                return (video.RequestedPosition + video.OffsetPosition).ToSeconds();
            })];
        }
    }

    // #6322: the right edge follows the pointer up to the end of the file, and a loop has none.
    [TestCase("offset -1", 15, 60.5)]
    [TestCase("own start", 0, 60.5)]
    [TestCase("loop, frame rate 4", 31, null)]
    [TestCase("loop, offset -1", 45, null)]
    [TestCase("loop, keyed speed", 0, null)]
    public void TheLongestLengthEndsWithTheFile(string kind, int cutFrame, double? expected)
    {
        bool loops = kind.StartsWith("loop", StringComparison.Ordinal);
        var video = new SourceVideo { Source = { Value = TrimTestMedia.CreateVideoSource(loops ? 10 : 60) }, IsLoop = { Value = loops } };
        if (kind == "loop, keyed speed") video.Speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(false));
        EngineObject[] objects = [video];
        if (kind.Contains("offset")) objects = [video, new DrawableTimeController { OffsetPosition = { Value = MediaTime.FromSeconds(-1) } }];
        if (kind.Contains("frame rate")) objects = [video, new DrawableTimeController { FrameRate = { Value = 4 } }];
        if (kind == "own start") objects = [new DrawableGroup { Children = { video } }];
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), objects);
        if (kind == "own start")
        {
            video.IsTimeAnchor.Value = true;
            video.TimeRange.Value = new TimeRange(MediaTime.FromSeconds(1.5), MediaTime.FromSeconds(4));
            video.OffsetPosition.Value = MediaTime.FromSeconds(1);
        }

        if (cutFrame > 0)
        {
            _service.Split(_harness.Scene, [element], MediaTime.FromFrames(cutFrame, new Rational(30)));
            element = Back();
        }

        SlippableMedia.ResizeConstraints constraints = SlippableMedia.CreateResizeConstraints(element, _decoders);
        Assert.That(constraints.GetMaximumDuration()?.ToSeconds(), expected is { } seconds ? Is.EqualTo(seconds).Within(1e-6) : Is.Null);
        Assert.That(constraints.ClampLength(MediaTime.FromSeconds(90)).ToSeconds(), Is.EqualTo(expected ?? 90).Within(1e-6));
        if (loops) Assert.That(new ElementSlipService(_harness.History, _decoders).Slip(_harness.Scene, [element], MediaTime.FromSeconds(0.5)), Is.True);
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
    public void Split_DecoratedGroupedSceneDrawableWithNegativeOffset_ShowsTheSameFramesAsTheUncutElement()
    {
        var rate = new Rational(30);
        AssertSplitKeepsSceneFrames(
            static scene => new DrawableGroup { Children = { new DrawableDecorator { Children = { scene } } } },
            MediaTime.FromFrames(-31, rate), 4f, 31, rate);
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

    // Reverse, Loop and the holds depend on the length that a cut changes, a keyed speed on the time before it (#6320, #6352, #6562).
    // The pieces play what the uncut clip played there, also the content of the video beside it in a group, and at a second cut.
    [TestCase("offset -1, first")]
    [TestCase("offset -1, loop")]
    [TestCase("offset -1, keyed speed")]
    [TestCase("speed 200, loop")]
    [TestCase("speed 200, last")]
    [TestCase("speed 0, reverse")]
    [TestCase("reverse")]
    [TestCase("reverse, loop")]
    [TestCase("speed 200, reverse, loop, frame rate")]
    [TestCase("keyed speed, reverse, last")]
    [TestCase("keyed speed inside reverse")]
    [TestCase("global keys, speed 200, loop")]
    [TestCase("source expression, speed 200")]
    [TestCase("offset -1, video speed on the scene clock, from 0 s")]
    [TestCase("offset -1, controller keys, loop, from 0 s")]
    public void Split_TimeControllerThatDependsOnTheClip_PlaysOnAsTheUncutClip(string kind)
    {
        PutSceneInAProject();
        SourceVideo video = CreateGroupedVideo(offset: 5);
        var shape = new RectShape();
        KeyFrameAnimation<float> width = TrimTestMedia.CreateSpeedRamp(useGlobalClock: kind.Contains("global keys"));
        shape.Width.SetKeyFrameAnimation(width);
        if (kind.Contains("scene clock")) video.Speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(useGlobalClock: true));
        if (kind.Contains("source expression")) video.OffsetPosition.Expression = Expression.Create<MediaTime>("TimeSpan.FromSeconds(3)");
        var controller = new DrawableTimeController
        {
            OffsetPosition = { Value = MediaTime.FromSeconds(kind.Contains("offset -1") ? -1 : 0) },
            Speed = { Value = kind.Contains("speed 200") ? 200 : kind.Contains("speed 0") ? 0 : 100 },
            FrameRate = { Value = kind.Contains("frame rate") ? 7 : 0 },
            Loop = { Value = kind.Contains("loop") },
            Reverse = { Value = kind.Contains("reverse") && !kind.Contains("inside") },
            HoldFirstFrame = { Value = kind.Contains("first") },
            HoldLastFrame = { Value = kind.Contains("last") },
        };
        if (kind.Contains("keyed speed")) controller.Speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(useGlobalClock: false));
        if (kind.Contains("controller keys")) controller.Speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(useGlobalClock: true));
        Element element = AddElement(MediaTime.FromSeconds(kind.Contains("from 0 s") ? 0 : 1), MediaTime.FromSeconds(4),
            new DrawableGroup { Children = { video, shape } });
        element.Objects.Add(controller);
        if (kind.Contains("inside")) element.Objects.Add(new DrawableTimeController { Reverse = { Value = true } });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(element.Start.Value, 0, 120, rate);
        double[] positions = VideoPositions(times);
        float[] widths = ShapeWidths(times);
        _harness.History.Commit("Setup");

        // One cut in the wait of an offset, one after it.
        _service.Split(_harness.Scene, [element], times[15]);
        AssertSame();
        _service.Split(_harness.Scene, [Back()], times[46]);
        AssertSame();
        foreach (Element piece in _harness.Scene.Children.ToArray())
        {
            _harness.Scene.Children.Remove(piece);
            _harness.Scene.Children.Add((Element)CoreSerializer.DeserializeFromJsonObject(CoreSerializer.SerializeToJsonObject(piece), typeof(Element)));
        }
        AssertSame();

        void AssertSame() => Assert.Multiple(() =>
        {
            Assert.That(VideoPositions(times), Is.EqualTo(positions).Within(1e-6));
            Assert.That(ShapeWidths(times), Is.EqualTo(widths).Within(1e-3));
        });
    }

    // Nothing in these elements plays a file, so only the controller tells how far the cut moves them (#6320).
    [Test]
    public void Split_ControllerWithoutMedia_ShowsWhatTheUncutClipShowed([Values("emitter", "shape")] string kind)
    {
        PutSceneInAProject();
        var shape = new RectShape();
        shape.Width.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(useGlobalClock: false));
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4),
            kind == "shape" ? shape : CreateEmitter(MediaTime.FromSeconds(3)));
        element.Objects.Add(new DrawableTimeController
        {
            OffsetPosition = { Value = MediaTime.FromSeconds(kind == "shape" ? 0 : -1) },
            Speed = { Value = kind == "shape" ? 200 : 100 },
        });
        MediaTime[] times = FramesFrom(MediaTime.Zero, 45, 120, new Rational(30));
        float[] uncut = Read();

        _service.Split(_harness.Scene, [element], times[0]);

        Assert.That(Read(), Is.EqualTo(uncut).Within(1e-3));

        float[] Read() => kind == "shape" ? ShapeWidths(times) : [.. ParticleCounts(times).Select(count => (float)count)];
    }

    // A roll and a trim of the start in place leave the pictures where they are, also of a piece whose controller plays on.
    [Test]
    public void Trim_CutUnderAControllerThatPlaysOn_KeepsThePictures([Values("loop", "reverse", "keyed speed, last")] string kind, [Values(-10, 10)] int frames,
        [Values] bool rolls)
    {
        var controller = new DrawableTimeController
        {
            Speed = { Value = kind == "loop" ? 200 : 100 },
            Loop = { Value = kind == "loop" },
            Reverse = { Value = kind == "reverse" },
            HoldLastFrame = { Value = kind.Contains("last") },
        };
        if (kind.Contains("keyed")) controller.Speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(useGlobalClock: false));
        Element element = AddVideoUnder(controller);
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.Zero, 0, 120, rate);
        double[] uncut = VideoPositions(times);
        _service.Split(_harness.Scene, [element], times[46]);

        var resize = new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders);
        Element back = Back();
        if (!rolls) _harness.Scene.Children.Remove(element);
        bool moved = rolls ? resize.Roll(_harness.Scene, [new ElementTrimPair(element, back)], MediaTime.FromFrames(frames, rate))
            : resize.TrimStart(_harness.Scene, back, MediaTime.FromFrames(frames, rate));

        int first = rolls ? 0 : 46 + frames;
        Assert.That(moved, Is.True);
        Assert.That(VideoPositions(times[first..]), Is.EqualTo(uncut[first..]).Within(1e-6));
    }

    // The layer that a controller plays through a portal is another element, which can be cut with it, without it or not at all (#6601).
    // Each piece of it goes on as the uncut layer, also in a group.
    [Test]
    public void Split_ControllerOfAnotherLayer_PlaysTheLayerOn(
        [Values("controller", "layer", "both", "controller, then both")] string cuts,
        [Values("speed 200", "loop", "reverse", "reverse in a group", "frame rate", "keyed speed, from the target")] string kind)
    {
        PutSceneInAProject();
        (Element element, Element layer) = AddLayerUnderAController(new DrawableTimeController
        {
            Speed = { Value = kind is "speed 200" or "loop" ? 200 : 100 },
            Loop = { Value = kind == "loop" },
            Reverse = { Value = kind.Contains("reverse") },
            FrameRate = { Value = kind == "frame rate" ? 7 : 0 },
            AdjustTimeRange = { Value = kind.Contains("target") },
        });
        if (kind.Contains("group")) element.Objects.Insert(1, new DrawableGroup());
        if (kind.Contains("keyed"))
            BackObject<DrawableTimeController>(element).Speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(useGlobalClock: false));
        // A group shows nothing of the layer before its start.
        MediaTime[] times = FramesFrom(MediaTime.FromSeconds(1), kind.Contains("group") ? 45 : 15, kind.Contains("group") ? 75 : 120, new Rational(30));
        double[] uncut = VideoPositions(times);

        if (cuts.StartsWith("controller")) _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(2.1));
        if (cuts == "layer") _service.Split(_harness.Scene, [layer], MediaTime.FromSeconds(2.1));
        if (cuts.Contains("both")) _service.Split(_harness.Scene, [_harness.Scene.Children.Last(e => e.ZIndex.Value == 0), layer], MediaTime.FromSeconds(2.6));

        Assert.That(_harness.Scene.Children, Has.Count.EqualTo(cuts.Contains("then") ? 5 : cuts == "both" ? 4 : 3));
        Assert.That(VideoPositions(times), Is.EqualTo(uncut).Within(1e-6));
        foreach (Element piece in _harness.Scene.Children.ToArray())
        {
            _harness.Scene.Children.Remove(piece);
            _harness.Scene.Children.Add((Element)CoreSerializer.DeserializeFromJsonObject(CoreSerializer.SerializeToJsonObject(piece), typeof(Element)));
        }
        Assert.That(VideoPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    [TestCase("group of a portal between them")]
    [TestCase("expression for the layers")]
    public void Split_LayerThatAControllerReachesIndirectly_PlaysOn(string kind)
    {
        PutSceneInAProject();
        (Element element, Element layer) = AddLayerUnderAController(new DrawableTimeController { Speed = { Value = 200 }, Loop = { Value = true } });
        PortalObject portal = element.Objects.OfType<PortalObject>().Single();
        if (kind.Contains("group"))
        {
            portal.Count.Value = 1;
            Element between = _harness.AddElement(layer.Start.Value, layer.Length.Value, 1);
            between.Objects.Replace([new PortalObject { Count = { Value = 1 } }, new DrawableGroup()]);
            layer.ZIndex.Value = 2;
        }
        else
        {
            // No layer where the layer starts, and one from then on.
            portal.Count.Value = 0;
            portal.Count.Expression = Expression.Create<int>("Time > 0.6 ? 1 : 0");
        }

        MediaTime[] times = FramesFrom(MediaTime.FromSeconds(1), 30, 120, new Rational(30));
        double[] uncut = VideoPositions(times);

        _service.Split(_harness.Scene, [layer], MediaTime.FromSeconds(2.6));

        Assert.That(VideoPositions(times), Is.EqualTo(uncut).Within(1e-6));
    }

    [Test]
    public void Split_EmitterThatAControllerOfAnotherLayerPlays_EmitsOn([Values] bool inGroup, [Values] bool cutsBoth)
    {
        PutSceneInAProject();
        (Element element, Element layer) = AddLayerUnderAController(new DrawableTimeController { Speed = { Value = 200 } });
        if (inGroup) element.Objects.Insert(1, new DrawableGroup());
        layer.Objects.Replace([CreateEmitter(MediaTime.Zero)]);
        // A group shows the layer up to its end.
        MediaTime[] times = FramesFrom(MediaTime.FromSeconds(1), inGroup ? 35 : 15, inGroup ? 65 : 120, new Rational(30));
        int[] uncut = ParticleCounts(times);

        _service.Split(_harness.Scene, cutsBoth ? [element, layer] : [layer], MediaTime.FromSeconds(2.6));

        Assert.That(_harness.Scene.Children, Has.Count.EqualTo(cutsBoth ? 4 : 3));
        Assert.That(ParticleCounts(times), Is.EqualTo(uncut));
    }

    [Test]
    public void Trim_CutOfALayerUnderAController_KeepsThePictures([Values] bool cutsBoth, [Values] bool rolls, [Values] bool fromTarget)
    {
        PutSceneInAProject();
        (Element element, Element layer) = AddLayerUnderAController(new DrawableTimeController
        {
            Speed = { Value = 50 },
            Reverse = { Value = true },
            AdjustTimeRange = { Value = fromTarget },
        });
        var rate = new Rational(30);
        MediaTime[] times = FramesFrom(MediaTime.FromSeconds(1), 15, 120, rate);
        double[] uncut = VideoPositions(times);
        _service.Split(_harness.Scene, cutsBoth ? [element, layer] : [layer], times[31]);
        var resize = new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders);
        Element Piece(int zIndex) => _harness.Scene.Children.Single(e => e.ZIndex.Value == zIndex && e.Start.Value == times[31]);

        ElementTrimPair[] pairs = cutsBoth ? [new(element, Piece(0)), new(layer, Piece(1))] : [new(layer, Piece(1))];
        bool moved = rolls ? resize.Roll(_harness.Scene, pairs, MediaTime.FromFrames(10, rate))
            : resize.TrimStart(_harness.Scene, Piece(1), MediaTime.FromFrames(10, rate));

        Assert.That(moved, Is.True);
        int[] shown = [.. Enumerable.Range(0, times.Length).Where(i => rolls || i < 31 || i >= 41)];
        Assert.That(VideoPositions([.. shown.Select(i => times[i])]), Is.EqualTo(shown.Select(i => uncut[i])).Within(1e-6));
    }

    // Only a cut under a controller of another element saves what the element was.
    [Test]
    public void Split_ElementWithoutAControllerBesideIt_SavesNoUncutLength()
    {
        Element element = AddElement(MediaTime.Zero, MediaTime.FromSeconds(4), CreateGroupedVideo());

        _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(1));

        Assert.That(_harness.Scene.Children.Select(piece => CoreSerializer.SerializeToJsonObject(piece).ContainsKey(nameof(Element.UncutLength))),
            Is.EqualTo(new[] { false, false }));
    }

    private (Element Element, Element Layer) AddLayerUnderAController(DrawableTimeController controller)
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(4));
        element.AddObject(controller);
        element.Objects.OfType<PortalObject>().Single().Count.Value = 5;
        Element layer = _harness.AddElement(MediaTime.FromSeconds(1.5), MediaTime.FromSeconds(4), 1);
        layer.AddObject(CreateGroupedVideo(offset: 5));
        return (element, layer);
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
        return CachedSamples(visualizer);
    }

    // CachedSampleSpan is protected, so read the array behind it.
    private static float[] CachedSamples(AudioVisualizerDrawable.Resource visualizer)
    {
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
    // The times count from the element's start. Around the cut, the visualizer's window reaches over it.
    private void AssertSplitKeepsTheSamples(EngineObject[] objects, double[] times, double cutAt = 1, double length = 4)
    {
        if (_harness.Scene.FindHierarchicalParent<Project>() == null) PutSceneInAProject();
        Element element = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(length), objects);
        MediaTime[] at = [.. times.Concat([cutAt - 0.02, cutAt, cutAt + 0.02]).Select(time => element.Start.Value + MediaTime.FromSeconds(time))];
        float[][] uncut = [.. at.Select(ComposedSamples)];

        _service.Split(_harness.Scene, [element], element.Start.Value + MediaTime.FromSeconds(cutAt));

        AssertComposes(at, uncut);
    }

    [TestCase(typeof(AudioWaveformDrawable), 4, new[] { 1.2, 2.0, 3.0 })]
    [TestCase(typeof(AudioSpectrumDrawable), 4, new[] { 1.2, 2.0, 3.0 })]
    // The spectrogram reaches back four seconds.
    [TestCase(typeof(AudioSpectrogramDrawable), 8, new[] { 2.0, 5.1, 7.0 })]
    public void Split_AudioVisualizer_ComposesTheSamplesItComposedUncut(Type type, double length, double[] times)
        => WithRampSound(source =>
        {
            var visualizer = (AudioVisualizerDrawable)Activator.CreateInstance(type)!;
            visualizer.Source.Value = RampSound(source);
            AssertSplitKeepsTheSamples([visualizer], times, length: length);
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
    public void Split_VisualizerSoundsOfTwoSpeedsInASoundGroup_EachContinueAtTheCut()
        => WithRampSound(source => AssertSplitKeepsTheSamples(
            [Waveform(new SoundGroup { Children = { RampSound(source, 200), RampSound(source, 50) } })], [1.2, 2, 3]));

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

    [Test]
    public void Split_VisualizerOfASceneSound_ContinuesAtTheCut()
        => WithRampSound(source => AssertSplitKeepsTheSamples([Waveform(CreateSceneSound(source))], [1.2, 2, 3]));

    private SceneSound CreateSceneSound(SoundSource source)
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
        return sound;
    }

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

    // The sound a visualizer holds gives the element no original length, and limits neither a roll nor a resize.
    [Test]
    public void RollAndResize_OfAVisualizerAlone_AreNotLimitedByItsSound()
        => WithRampSound(source =>
        {
            SourceSound sound = RampSound(source);
            Element front = AddElement(MediaTime.Zero, MediaTime.FromSeconds(1), new RectShape());
            Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(3), Waveform(sound));
            var resize = new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders);

            Assert.That(SlippableMedia.HasOriginalDuration(element, _decoders), Is.False);
            Assert.That(SlippableMedia.GetOriginalDuration(element, _decoders), Is.Null);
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

    // A piece draws the sound on both sides of a cut, which its window reaches, as the uncut element does (#6448). The reach of the
    // spectrogram, the peaks that the spectrum holds, and the sound ahead that the waveform shows all cross the cut.
    [TestCase("waveform", "sound", "")]
    [TestCase("spectrogram", "sound", "")]
    [TestCase("spectrum", "sound that gets quiet at the cut", "")]
    [TestCase("waveform", "speed keys", "")]
    [TestCase("waveform", "group", "")]
    [TestCase("waveform", "scene", "")]
    [TestCase("waveform", "reference", "")]
    [TestCase("waveform", "sound", "slow")]
    [TestCase("waveform", "sound", "reverse")]
    [TestCase("waveform", "sound", "frame rate")]
    [TestCase("waveform", "sound", "another element's")]
    public void Split_AudioVisualizer_ShowsEachFrameAsUncut(string kind, string soundKind, string controllerKind)
        => WithRampSound(source =>
        {
            PutSceneInAProject();
            var visualizer = kind switch
            {
                "waveform" => (AudioVisualizerDrawable)new AudioWaveformDrawable(),
                "spectrum" => new AudioSpectrumDrawable(),
                _ => new AudioSpectrogramDrawable { WindowSeconds = { Value = 1 } },
            };
            Sound sound = CreateSound();
            List<EngineObject> objects = [visualizer];
            if (soundKind == "reference")
            {
                visualizer.Source.Expression = new ReferenceExpression<Sound?>(sound.Id.Value);
                objects.Add(sound);
            }
            else visualizer.Source.Value = sound;
            MediaTime start = MediaTime.FromSeconds(5);
            MediaTime length = MediaTime.FromSeconds(3);
            if (controllerKind == "another element's")
            {
                AddElement(start, length, new PortalObject { Count = { Value = 1 } }, new DrawableTimeController { Speed = { Value = 50 } });
                _harness.AddElement(start, length, zIndex: 1).AddObject(visualizer);
            }
            else
            {
                if (controllerKind != "") objects.Add(CreateController());
                AddElement(start, length, [.. objects]);
            }

            var rate = new Rational(30);
            MediaTime[] times = [.. FramesFrom(start, 0, 90, rate).Where((_, i) => i % 7 == 0 || Math.Abs(i - 30) < 4 || Math.Abs(i - 60) < 4)];
            _harness.History.Commit("Setup");
            float[][] uncut = Shown();
            Cut(30);
            float[][] once = Shown();
            Cut(60);
            float[][] twice = Shown();
            _harness.History.Undo();
            float[][] undone = Shown();

            Assert.Multiple(() =>
            {
                Assert.That(uncut.Count(static frame => frame.Any(static value => value > 0)), Is.GreaterThan(times.Length * 0.9));
                AssertSame(once, "after a cut");
                AssertSame(twice, "after two cuts");
                AssertSame(undone, "after an undo");
            });

            void Cut(int frame)
            {
                MediaTime at = start + MediaTime.FromFrames(frame, rate);
                _service.Split(_harness.Scene, [.. _harness.Scene.Children.Where(
                    item => item.Range.Contains(at) && item.Objects.Any(static obj => obj is AudioVisualizerDrawable))], at);
            }

            void AssertSame(float[][] shown, string when)
            {
                for (int i = 0; i < times.Length; i++)
                    Assert.That(shown[i], Is.EqualTo(uncut[i]).Within(1e-5f), $"Frame {(times[i] - start).ToFrame(rate, MidpointRounding.AwayFromZero)} {when}.");
            }

            float[][] Shown()
            {
                using SceneCompositor compositor = TrimTestMedia.CreateCompositor(_harness.Scene);
                return [.. times.Select(time =>
                {
                    var shown = compositor.EvaluateGraphics(time).Objects.OfType<Drawable.Resource>().SelectMany(Descendants)
                        .OfType<AudioVisualizerDrawable.Resource>().Single();
                    return shown is AudioSpectrumDrawable.Resource bars ? bars.Bars.ToArray() : CachedSamples(shown);
                })];
            }

            Sound CreateSound()
            {
                SourceSound made = RampSound(source);
                switch (soundKind)
                {
                    case "sound that gets quiet at the cut":
                        made.Gain.SetKeyFrameAnimation(new KeyFrameAnimation<float>
                        {
                            KeyFrames =
                            {
                                new KeyFrame<float> { Value = { Value = 100 } },
                                new KeyFrame<float>
                                {
                                    KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 1 }, Easing = { Value = new HoldEasing() },
                                },
                            },
                        });
                        break;
                    case "speed keys":
                        made.Speed.SetKeyFrameAnimation(TrimTestMedia.CreateSpeedRamp(useGlobalClock: false));
                        break;
                    case "group":
                        return new SoundGroup { Children = { RampSound(source, 200), new SoundGroup { Children = { RampSound(source, 50) } } } };
                    case "scene":
                        return CreateSceneSound(source);
                }
                return made;
            }

            DrawableTimeController CreateController()
            {
                var made = new DrawableTimeController();
                switch (controllerKind)
                {
                    case "slow": made.Speed.Value = 50; break;
                    case "reverse": made.Reverse.Value = true; break;
                    case "frame rate": made.FrameRate.Value = 4; break;
                }
                return made;
            }
        });

    // A source has no sound before its beginning, which a piece that was slipped can ask for. The rest of the window is drawn.
    [Test]
    public void Split_VisualizerWhoseSoundThenStartsAtTheCut_DrawsItFromThere()
        => WithRampSound(source =>
        {
            PutSceneInAProject();
            Element element = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(4),
                new AudioSpectrogramDrawable { WindowSeconds = { Value = 1 }, Source = { Value = RampSound(source) } });
            _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(6));
            BackObject<AudioSpectrogramDrawable>(Back()).Source.Value!.OffsetPosition.Value = MediaTime.Zero;

            float[] samples = ComposedSamples(MediaTime.FromSeconds(6.25));
            Assert.Multiple(() =>
            {
                Assert.That(samples[..(samples.Length * 3 / 4 - 1)], Is.All.Zero);
                Assert.That(samples[(samples.Length * 3 / 4 + 1)..], Is.All.GreaterThan(0f));
            });
        });

    // Only a cut goes on with the sound before it. An element whose start was trimmed still begins with silence (#6448).
    [Test]
    public void TrimmedVisualizer_BeginsWithSilence()
        => WithRampSound(source =>
        {
            PutSceneInAProject();
            Element element = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(4), Waveform(RampSound(source)));
            new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders).Resize(_harness.Scene,
                [new ElementResizeRequest(element, MediaTime.FromSeconds(6), MediaTime.FromSeconds(3), 0)]);

            float[] samples = ComposedSamples(MediaTime.FromSeconds(6));
            Assert.Multiple(() =>
            {
                Assert.That(samples[..(samples.Length / 2 - 1)], Is.All.Zero);
                Assert.That(samples[(samples.Length / 2 + 1)..], Is.All.GreaterThan(0f));
            });
        });

    // The effect reads the file as closely as 20 ms, so the samples are not the same to the bit. The back piece was 0.25 s off or more (#6843).
    [TestCase(150f, false, false)]
    [TestCase(50f, false, false)]
    [TestCase(150f, true, false)]
    [TestCase(150f, false, true)]
    [TestCase(150f, true, true)]
    public void Split_VisualizerOfAStretchedSound_GoesOnAtTheCut(float speed, bool keyed, bool slow)
        => WithRampSound(source =>
        {
            PutSceneInAProject();
            var stretch = new TimeStretchEffect { Speed = { Value = speed } };
            if (keyed)
            {
                var keys = new KeyFrameAnimation<float>();
                keys.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 100 } });
                keys.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(2) }, Value = { Value = 300 }, Easing = { Value = new LinearEasing() } });
                stretch.Speed.SetKeyFrameAnimation(keys);
            }
            SourceSound sound = RampSound(source);
            sound.Effect.Value = stretch;
            EngineObject[] objects = slow ? [Waveform(sound), new DrawableTimeController { Speed = { Value = 50f } }] : [Waveform(sound)];
            Element element = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(4), objects);
            MediaTime[] times = [.. Enumerable.Range(0, 16).Select(i => MediaTime.FromSeconds(6.3 + (i / 30d))), MediaTime.FromSeconds(8)];
            float[][] uncut = [.. times.Select(ComposedSamples)];

            _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(6.5));

            Assert.Multiple(() =>
            {
                for (int i = 0; i < times.Length; i++)
                    Assert.That(ComposedSamples(times[i]), Is.EqualTo(uncut[i]).Within(0.05f / 12), $"At {times[i]}.");
            });
        });

    // A roll of the cut keeps what each side draws, under a time controller too.
    [TestCase(false, 9)]
    [TestCase(false, -9)]
    [TestCase(true, 9)]
    [TestCase(true, -9)]
    public void RollOfACut_BetweenVisualizers_KeepsEachFrame(bool slow, int frames)
        => WithRampSound(source =>
        {
            PutSceneInAProject();
            EngineObject[] objects = [Waveform(RampSound(source))];
            if (slow) objects = [.. objects, new DrawableTimeController { Speed = { Value = 50 } }];
            Element front = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(4), objects);
            var rate = new Rational(30);
            MediaTime[] times = FramesFrom(MediaTime.FromSeconds(6), frames - 3, frames + 4, rate);
            float[][] uncut = [.. times.Select(ComposedSamples)];
            _service.Split(_harness.Scene, [front], MediaTime.FromSeconds(6));

            new ElementResizeService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders)
                .Roll(_harness.Scene, [new ElementTrimPair(front, Back())], MediaTime.FromFrames(frames, rate));

            Assert.That(Back().Start.Value, Is.EqualTo(MediaTime.FromSeconds(6) + MediaTime.FromFrames(frames, rate)));
            AssertComposes(times, uncut);
        });

    // The fade-out of a piece ends at the end of the piece, as the one that is heard does, and not where the uncut element ends.
    [Test]
    public void Split_VisualizerSoundWithAFadeOut_FadesOutAtTheEndOfEachPiece()
        => WithRampSound(source =>
        {
            PutSceneInAProject();
            SourceSound sound = RampSound(source);
            sound.Effect.Value = new Beutl.Audio.Effects.FadeEffect { FadeOut = { Value = MediaTime.FromSeconds(0.5) } };
            Element element = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(4), Waveform(sound));
            _service.Split(_harness.Scene, [element], MediaTime.FromSeconds(6));

            float[] samples = ComposedSamples(MediaTime.FromFrames(179, new Rational(30)));
            float[] peaks = [.. samples.Chunk(samples.Length / 10).Select(static chunk => chunk.Max())];
            Assert.Multiple(() =>
            {
                Assert.That(peaks[..8], Is.Ordered.Descending);
                Assert.That(peaks[0], Is.GreaterThan(0f));
                Assert.That(peaks[^1], Is.Zero);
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
