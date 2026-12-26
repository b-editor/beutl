using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;
using static Beutl.UnitTests.TestInfrastructure.TrimTestMedia;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
[NonParallelizable]
public class TrimSpeedTests
{
    private readonly DecoderRegistry _decoders = TestMediaHelper.CreateRegistry();

    private GlobalConfiguration _testConfiguration = new();

    private SceneHistoryHarness _harness = null!;
    private Scene _scene = null!;
    private HistoryManager _history = null!;
    private ElementSlipService _slip = null!;
    private ElementResizeService _resize = null!;
    private ClampResizeToOriginalLengthScope _clamp = null!;

    [SetUp]
    public void Setup()
    {
        _testConfiguration = new();
        _harness = new SceneHistoryHarness(
            "beutl_trim_speed",
            start: MediaTime.Zero,
            duration: MediaTime.FromSeconds(30)
        );
        _scene = _harness.Scene;
        _history = _harness.History;
        _slip = new ElementSlipService(_history, decoders: _decoders);
        _resize = new ElementResizeService(_history, _testConfiguration.EditorConfig, decoders: _decoders);
        _clamp = new ClampResizeToOriginalLengthScope(_testConfiguration.EditorConfig, true);
    }

    [TearDown]
    public void TearDown()
    {
        _clamp.Dispose();
        _harness.Dispose();
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Slip_GroupedMixedSpeeds_ApplyTheSameClampedTimelineDelta(bool reverseOrder)
    {
        Element fastElement = AddElement(5, 2, zIndex: 0);
        Element slowElement = AddElement(5, 2, zIndex: 1);
        Element normalElement = AddElement(5, 2, zIndex: 2);
        var fast = AddMedia(fastElement, nameof(SourceVideo), 200);
        var slow = AddMedia(slowElement, nameof(SourceSound), 50, offsetSeconds: 0.75, durationSeconds: 2);
        var normal = AddMedia(normalElement, nameof(SceneSound), 100, offsetSeconds: 2);
        Element[] elements = reverseOrder
            ? [normalElement, slowElement, fastElement]
            : [fastElement, slowElement, normalElement];
        int before = _history.UndoCount;

        // The slow clip has 2 - 0.75 - (2 * 0.5) = 0.25s source headroom:
        // every selected element must take +0.5s, even though the source deltas differ.
        bool applied = _slip.Slip(_scene, elements, MediaTime.FromSeconds(3));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(fast.Offset.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(slow.Offset.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(normal.Offset.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
            foreach (Element element in elements)
            {
                Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
                Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            }
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [TestCase(nameof(SourceVideo), false, 1.05d)]
    [TestCase(nameof(SourceVideo), true, 1.55d)]
    [TestCase(nameof(SourceSound), false, 1.05d)]
    [TestCase(nameof(SourceSound), true, 1.55d)]
    [TestCase(nameof(SceneSound), false, 1.05d)]
    [TestCase(nameof(SceneSound), true, 1.55d)]
    public void Slip_AnimatedSpeed_IntegratesFromElementStart(
        string mediaType,
        bool useGlobalClock,
        double expectedSourceDelta
    )
    {
        Element element = AddElement(5, 2);
        var media = AddMedia(element, mediaType, 50, offsetSeconds: 1);
        media.Speed.SetKeyFrameAnimation(CreateSpeedRamp(useGlobalClock));

        // speed(t) / 100 = 1 + t/10: integral 0..1 = 1.05 (local), 5..6 = 1.55 (global).
        bool applied = _slip.Slip(_scene, [element], MediaTime.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(media.Offset.Value.ToSeconds(), Is.EqualTo(1 + expectedSourceDelta).Within(0.005));
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        });
    }

    [TestCase(nameof(SourceVideo), false, 1.05d)]
    [TestCase(nameof(SourceVideo), true, 1.55d)]
    [TestCase(nameof(SourceSound), false, 1.05d)]
    [TestCase(nameof(SourceSound), true, 1.55d)]
    [TestCase(nameof(SceneSound), false, 1.05d)]
    [TestCase(nameof(SceneSound), true, 1.55d)]
    public void Roll_AnimatedBackSpeed_IntegratesFromOriginalElementStart(
        string mediaType,
        bool useGlobalClock,
        double expectedSourceDelta
    )
    {
        Element front = AddElement(3, 2);
        Element back = AddElement(5, 3);
        var media = AddMedia(back, mediaType, 50, offsetSeconds: 1);
        media.Speed.SetKeyFrameAnimation(CreateSpeedRamp(useGlobalClock));

        // Use the original start at 5s for global 5..6, not the updated start at 6s.
        // The local curve always uses 0..1, whose integral is 1.05s.
        bool applied = _resize.Roll(_scene, [new ElementTrimPair(front, back)], MediaTime.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(media.Offset.Value.ToSeconds(), Is.EqualTo(1 + expectedSourceDelta).Within(0.005));
            Assert.That(front.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(front.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(back.Start.Value, Is.EqualTo(MediaTime.FromSeconds(6)));
            Assert.That(back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(back.Range.End, Is.EqualTo(MediaTime.FromSeconds(8)));
        });
    }

    [TestCase(nameof(SourceVideo))]
    [TestCase(nameof(SourceSound))]
    [TestCase(nameof(SceneSound))]
    public void Slip_BackwardAcrossNegativeLocalKeys_IntegratesPreroll(string mediaType)
    {
        Element element = AddElement(5, 2);
        var media = AddMedia(element, mediaType, 100, offsetSeconds: 2);
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(-1) },
                Value = { Value = 100 },
                Easing = { Value = new LinearEasing() },
            }
        );
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(1) },
                Value = { Value = 200 },
                Easing = { Value = new LinearEasing() },
            }
        );
        media.Speed.SetKeyFrameAnimation(animation);

        Assert.That(_slip.Slip(_scene, [element], MediaTime.FromSeconds(-0.5)), Is.True);
        // Integral of 1.5 + 0.5t over -0.5..0 is 0.6875 seconds of source.
        Assert.That(media.Offset.Value.ToSeconds(), Is.EqualTo(1.3125).Within(0.005));
    }

    [TestCase(nameof(SourceVideo), false)]
    [TestCase(nameof(SourceVideo), true)]
    [TestCase(nameof(SourceSound), false)]
    [TestCase(nameof(SourceSound), true)]
    [TestCase(nameof(SceneSound), false)]
    [TestCase(nameof(SceneSound), true)]
    public void Trim_DecreasingLocalSpeed_ClampsInteriorDeltaAndMatchesPreview(string mediaType, bool slide)
    {
        Element front = AddElement(0, 4);
        Element? middle = slide ? AddElement(4, 1) : null;
        Element back = AddElement(slide ? 5 : 4, 4);
        MediaTime originalStart = back.Start.Value;
        MediaTime originalEnd = back.Range.End;
        var media = AddMedia(back, mediaType, 300, durationSeconds: 9);
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.Zero },
                Value = { Value = 300 },
                Easing = { Value = new LinearEasing() },
            }
        );
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(4) },
                Value = { Value = 100 },
                Easing = { Value = new LinearEasing() },
            }
        );
        media.Speed.SetKeyFrameAnimation(animation);
        MediaTime requested = MediaTime.FromSeconds(2);
        var constraints = ElementResizeService.CreateTrimConstraints(
            _scene,
            [new ElementTrimPair(front, back)],
            _testConfiguration.EditorConfig,
            decoders: _decoders
        );
        MediaTime preview = constraints.Clamp(requested);

        bool applied = slide
            ? _resize.Slide(_scene, [new ElementSlideLane(front, [middle!], back)], requested)
            : _resize.Roll(_scene, [new ElementTrimPair(front, back)], requested);

        MediaTime sourceEnd;
        if (back.Objects[0] is SourceVideo video)
        {
            using var resource = (SourceVideo.Resource)
                video.ToResource(new CompositionContext(back.Range.End) { Decoders = _decoders });
            sourceEnd = resource.RequestedPosition + resource.OffsetPosition;
        }
        else
        {
            using var integrator = new SpeedIntegrator();
            integrator.EnsureCache(animation);
            sourceEnd = media.Offset.Value + integrator.Integrate(back.Length.Value, animation);
        }

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(
                preview.ToSeconds(),
                Is.InRange(0.5, 0.6),
                "Safe endpoint deltas must not hide the unsafe 2s interior request."
            );
            Assert.That(back.Start.Value - originalStart, Is.EqualTo(preview));
            Assert.That(back.Range.End, Is.EqualTo(originalEnd));
            Assert.That(sourceEnd, Is.LessThanOrEqualTo(MediaTime.FromSeconds(9)));
        });
    }

    [Test]
    public void Roll_SharedSourceWithIncompatibleController_PreviewAndCommitBothRefuse()
    {
        Element frontA = AddElement(0, 2, 0);
        Element backA = AddElement(2, 3, 0);
        Element frontB = AddElement(0, 2, 1);
        Element backB = AddElement(2, 3, 1);
        var video = new SourceVideo();
        backA.Objects.Add(video);
        var presenter = new DrawablePresenter { Target = { Value = video } };
        backB.Objects.Add(presenter);
        backB.Objects.Add(new DrawableTimeController { Speed = { Value = 200 } });
        ElementTrimPair[] pairs = [new(frontA, backA), new(frontB, backB)];
        int before = _history.UndoCount;

        MediaTime preview = ElementResizeService
            .CreateTrimConstraints(_scene, pairs, _testConfiguration.EditorConfig, decoders: _decoders)
            .Clamp(MediaTime.FromSeconds(1));
        bool applied = _resize.Roll(_scene, pairs, MediaTime.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(preview, Is.EqualTo(MediaTime.Zero));
            Assert.That(applied, Is.False);
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(backA.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(backB.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [TestCase(nameof(SourceVideo))]
    [TestCase(nameof(SourceSound))]
    [TestCase(nameof(SceneSound))]
    public void Slide_GlobalAnimatedMiddle_ClampsMovedWindowWithoutChangingOffset(string mediaType)
    {
        Element front = AddElement(0, 5);
        Element middle = AddElement(5, 2);
        Element back = AddElement(7, 4);
        var media = AddMedia(middle, mediaType, 100, durationSeconds: 5);
        var animation = new KeyFrameAnimation<float> { UseGlobalClock = { Value = true } };
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.Zero },
                Value = { Value = 100 },
                Easing = { Value = new LinearEasing() },
            }
        );
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(10) },
                Value = { Value = 300 },
                Easing = { Value = new LinearEasing() },
            }
        );
        media.Speed.SetKeyFrameAnimation(animation);
        MediaTime requested = MediaTime.FromSeconds(2);
        MediaTime preview = ElementResizeService
            .CreateTrimConstraints(
                _scene,
                [new ElementTrimPair(front, back)],
                _testConfiguration.EditorConfig,
                _decoders,
                [middle]
            )
            .Clamp(requested);

        Assert.That(_resize.Slide(_scene, [new ElementSlideLane(front, [middle], back)], requested), Is.True);

        MediaTime sourceEnd;
        if (middle.Objects[0] is SourceVideo video)
        {
            using var resource = (SourceVideo.Resource)
                video.ToResource(new CompositionContext(middle.Range.End) { Decoders = _decoders });
            sourceEnd = resource.RequestedPosition + resource.OffsetPosition;
        }
        else
        {
            using var mapping = new AudioSpeedMapping { Speed = media.Speed };
            mapping.Configure(44100);
            sourceEnd = media.Offset.Value + mapping.MapOutputTimeToSource(middle.Length.Value);
        }

        Assert.Multiple(() =>
        {
            Assert.That(preview.ToSeconds(), Is.InRange(1.49, 1.52));
            Assert.That(middle.Start.Value - MediaTime.FromSeconds(5), Is.EqualTo(preview));
            Assert.That(middle.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(media.Offset.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(sourceEnd, Is.LessThanOrEqualTo(MediaTime.FromSeconds(5)));
            Assert.That(back.Range.End, Is.EqualTo(MediaTime.FromSeconds(11)));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void OriginalDuration_LongGlobalAudioCurve_BoundsInterpolationWork(bool customEasing)
    {
        Element element = AddElement(600, 2);
        var sound = new SceneSound
        {
            ReferencedScene = { Value = new Scene { Duration = { Value = MediaTime.FromSeconds(900) } } },
        };
        var easing = new CountingEasing();
        var animation = new KeyFrameAnimation<float> { UseGlobalClock = { Value = true } };
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 100 } });
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(1200) },
                Value = { Value = 300 },
                Easing = { Value = customEasing ? easing : new LinearEasing() },
            }
        );
        sound.Speed.SetKeyFrameAnimation(animation);
        element.Objects.Add(sound);
        MediaTime? maximum = null;

        Assert.DoesNotThrow(() =>
            maximum = SlippableMedia.CreateResizeConstraints(element, decoders: _decoders).GetMaximumDuration()
        );
        Assert.Multiple(() =>
        {
            Assert.That(easing.Calls, Is.LessThan(20000));
            Assert.That(maximum?.ToSeconds(), Is.EqualTo(customEasing ? 300 : Math.Sqrt(2520000) - 1200).Within(0.002));
        });
    }

    [Test]
    public void Resize_CustomNarrowSpeedPeak_UsesDeclaredBounds()
    {
        Element element = AddElement(0, 2);
        var sound = new SceneSound
        {
            ReferencedScene = { Value = new Scene { Duration = { Value = MediaTime.FromSeconds(300) } } },
        };
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 100 } });
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(1000) },
                Value = { Value = 200 },
                Easing = { Value = new NarrowPeakEasing() },
            }
        );
        sound.Speed.SetKeyFrameAnimation(animation);
        element.Objects.Add(sound);
        _resize.Resize(_scene, [new(element, element.Start.Value, MediaTime.FromSeconds(250), 0)]);
        using var playback = new SpeedIntegrator();
        playback.EnsureCache(animation);
        Assert.That(
            playback.Integrate(element.Length.Value, animation),
            Is.LessThanOrEqualTo(MediaTime.FromSeconds(300))
        );
    }

    [Test]
    public void Roll_GlobalAudioAtSourceEnd_AllowsNominallyPreservedWindow()
    {
        Element front = AddElement(0, 2);
        Element back = AddElement(2, 2);
        var animation = CreateSpeedRamp(useGlobalClock: true);
        using var playback = new SpeedIntegrator();
        playback.EnsureCache(animation);
        MediaTime duration =
            playback.Integrate(back.Range.End, animation) - playback.Integrate(back.Start.Value, animation);
        var sound = new SceneSound { ReferencedScene = { Value = new Scene { Duration = { Value = duration } } } };
        sound.Speed.SetKeyFrameAnimation(animation);
        back.Objects.Add(sound);
        Assert.That(_resize.Roll(_scene, [new(front, back)], MediaTime.FromSeconds(0.5)), Is.True);
        Assert.That(back.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
        Assert.That(back.Range.End, Is.EqualTo(MediaTime.FromSeconds(4)));
    }

    [TestCase("slip")]
    [TestCase("roll")]
    [TestCase("slide")]
    public void Trim_CustomNarrowSpeedPeak_DoesNotWriteAnUncertainOffset(string mode)
    {
        Element front = AddElement(0, 1);
        Element middle = AddElement(1, 1);
        Element back = AddElement(2, 300);
        var sound = new SceneSound
        {
            ReferencedScene = { Value = new Scene { Duration = { Value = MediaTime.FromSeconds(100000) } } },
        };
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 100 } });
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(1000) },
                Value = { Value = 200 },
                Easing = { Value = new NarrowPeakEasing() },
            }
        );
        sound.Speed.SetKeyFrameAnimation(animation);
        back.Objects.Add(sound);
        using var playback = new SpeedIntegrator();
        playback.EnsureCache(animation);
        Assert.That(playback.Integrate(MediaTime.FromSeconds(250), animation).ToSeconds(), Is.GreaterThan(340));
        int history = _history.UndoCount;

        bool applied = mode switch
        {
            "slip" => _slip.Slip(_scene, [back], MediaTime.FromSeconds(250)),
            "roll" => _resize.Roll(_scene, [new(middle, back)], MediaTime.FromSeconds(250)),
            _ => _resize.Slide(_scene, [new(front, [middle], back)], MediaTime.FromSeconds(250)),
        };

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.False);
            Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(back.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(back.Length.Value, Is.EqualTo(MediaTime.FromSeconds(300)));
            Assert.That(_history.UndoCount, Is.EqualTo(history));
        });
    }

    [Test]
    public void Resize_PureMoveWithGlobalSpeed_PreservesDuration()
    {
        Element element = AddElement(0, 2);
        var sound = new SceneSound
        {
            ReferencedScene = { Value = new Scene { Duration = { Value = MediaTime.FromSeconds(3) } } },
        };
        sound.Speed.SetKeyFrameAnimation(CreateSpeedRamp(useGlobalClock: true));
        element.Objects.Add(sound);

        _resize.Resize(_scene, [new(element, MediaTime.FromSeconds(8), element.Length.Value, 0)]);

        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(8)));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
        });
    }

    [TestCase(nameof(SourceSound), false)]
    [TestCase(nameof(SourceSound), true)]
    [TestCase(nameof(SceneSound), false)]
    [TestCase(nameof(SceneSound), true)]
    public void AudioSourceExpression_RejectsOffsetWritesButAllowsResize(string mediaType, bool hasStoredSource)
    {
        // Reference expressions resolve below the scene's hierarchy root.
        ((IModifiableHierarchical)new TestHierarchicalRoot()).AddChild(_scene);
        Element element = AddElement(0, 0.5);
        Element providerElement = AddElement(5, 0.5);
        Sound sound;
        if (mediaType == nameof(SourceSound))
        {
            var shortSource = new SoundSource();
            shortSource.ReadFrom(new Uri(TestMediaHelper.CreateTestAudioFile(durationSeconds: 1)));
            var provider = new SourceSound { Source = { Value = shortSource } };
            providerElement.Objects.Add(provider);
            var source = new SourceSound();
            if (hasStoredSource)
            {
                var stored = new SoundSource();
                stored.ReadFrom(new Uri(TestMediaHelper.CreateTestAudioFile(durationSeconds: 10)));
                source.Source.Value = stored;
            }
            source.Source.Expression = new ReferenceExpression<SoundSource?>(
                provider.Id.Value,
                nameof(SourceSound.Source)
            );
            element.Objects.Add(source);
            using var resource = (SourceSound.Resource)
                source.ToResource(new CompositionContext(MediaTime.Zero) { Decoders = _decoders });
            Assert.That(resource.Source!.Duration, Is.EqualTo(MediaTime.FromSeconds(1)));
            sound = source;
        }
        else
        {
            var provider = new SceneSound
            {
                ReferencedScene = { Value = new Scene { Duration = { Value = MediaTime.FromSeconds(1) } } },
            };
            providerElement.Objects.Add(provider);
            var source = new SceneSound();
            if (hasStoredSource)
                source.ReferencedScene.Value = new Scene { Duration = { Value = MediaTime.FromSeconds(10) } };
            source.ReferencedScene.Expression = new ReferenceExpression<Scene?>(
                provider.Id.Value,
                nameof(SceneSound.ReferencedScene)
            );
            element.Objects.Add(source);
            using var resource = (SceneSound.Resource)
                source.ToResource(new CompositionContext(MediaTime.Zero) { Decoders = _decoders });
            Assert.That(resource.ReferencedScene!.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            sound = source;
        }

        Assert.That(_slip.Slip(_scene, [element], MediaTime.FromSeconds(2)), Is.False);
        _resize.Resize(_scene, [new(element, element.Start.Value, MediaTime.FromSeconds(2), 0)]);
        Assert.Multiple(() =>
        {
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
        });
    }

    private sealed class NarrowPeakEasing : Easing
    {
        public override float Ease(float progress) => progress is >= 0.1995f and < 0.2005f ? 100 : 0;

        public override bool TryGetOutputRange(out float minimum, out float maximum)
        {
            minimum = 0;
            maximum = 100;
            return true;
        }
    }

    private sealed class CountingEasing : Easing
    {
        public int Calls { get; private set; }

        public override float Ease(float progress)
        {
            if (++Calls > 100000)
                throw new InvalidOperationException("Interactive integration exceeded its evaluation budget.");
            return progress;
        }

        public override bool TryGetOutputRange(out float minimum, out float maximum)
        {
            minimum = 0;
            maximum = 1;
            return true;
        }
    }

    private Element AddElement(double startSeconds, double lengthSeconds, int zIndex = 0) =>
        _harness.AddElement(MediaTime.FromSeconds(startSeconds), MediaTime.FromSeconds(lengthSeconds), zIndex);
}
