using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Audio.Graph;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Audio;
using Beutl.UnitTests.Engine.Graphics.Rendering;

namespace Beutl.UnitTests.ProjectSystem;

[TestFixture]
public class SceneAudioEvaluationPerformanceTests
{
    private const int SampleRate = 48000;
    private string _tempDir = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Directory.CreateTempSubdirectory("beutl_scene_audio_perf_").FullName;
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Test]
    public void PureGraphicsEdits_DoNotBumpPlaybackVersionOrDisruptAudioContinuity()
    {
        var scene = new Scene(1920, 1080, "graphics-edits")
        {
            Duration = { Value = MediaTime.FromSeconds(10) },
        };
        var brush = new SolidColorBrush(Colors.White);
        var blur = new Blur { Sigma = { Value = new Size(2, 2) } };
        var shape = new RectShape
        {
            Width = { Value = 100 },
            Height = { Value = 100 },
            Fill = { Value = brush },
            FilterEffect = { Value = blur },
        };
        var graphicsElement = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(10) },
            ZIndex = { Value = 2 },
        };
        graphicsElement.AddObject(shape);
        scene.Children.Add(graphicsElement);

        var layer = new TimelineLayer { ZIndex = { Value = 2 } };
        scene.Layers.Add(layer);

        // Shared element holding both a Drawable and a Sound (typical video+audio clip).
        var sharedShape = new RectShape { Width = { Value = 50 }, Height = { Value = 50 } };
        var probeSound = new CountingLatencySound(240);
        var sharedElement = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(10) },
            ZIndex = { Value = 0 },
        };
        sharedElement.AddObject(sharedShape);
        sharedElement.AddObject(probeSound);
        scene.Children.Add(sharedElement);

        using var composer = new SceneComposer(scene, TestFonts.RenderServices, disableResourceShare: true, forceOriginalSource: true)
        {
            SampleRate = SampleRate,
        };

        using (var first = composer.ComposePlayback(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), scene.Duration.Value))
        {
            Assert.That(first, Is.Not.Null);
        }

        Assert.That(composer.HasCompensatedPlayback, Is.True);
        int versionBefore = composer.Compositor.PlaybackVersion;
        int buildsBefore = probeSound.ComposeCount;

        // Exercise a broad set of pure graphics edits mid-playback.
        shape.Width.Value = 200;
        brush.Color.Value = Colors.Red;
        blur.Sigma.Value = new Size(8, 8);
        shape.IsEnabled.Value = false;
        shape.IsEnabled.Value = true;
        sharedShape.Width.Value = 120;
        graphicsElement.Start.Value = MediaTime.FromSeconds(1);
        graphicsElement.Length.Value = MediaTime.FromSeconds(5);
        graphicsElement.ZIndex.Value = 3;
        graphicsElement.IsEnabled.Value = false;
        graphicsElement.IsEnabled.Value = true;
        graphicsElement.IsVisibleInOutput.Value = false;
        graphicsElement.EnterTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(0.5) } };
        graphicsElement.EnterTransition.Value.Duration.Value = MediaTime.FromSeconds(1);
        layer.IsVideoMuted.Value = true;
        layer.IsVideoMuted.Value = false;

        var extraGraphics = new Element
        {
            Start = { Value = MediaTime.FromSeconds(2) },
            Length = { Value = MediaTime.FromSeconds(2) },
            ZIndex = { Value = 4 },
        };
        extraGraphics.AddObject(new RectShape { Width = { Value = 10 }, Height = { Value = 10 } });
        scene.Children.Add(extraGraphics);
        scene.Children.Remove(extraGraphics);

        var lockOnlyLayer = new TimelineLayer { ZIndex = { Value = 9 }, IsLocked = { Value = true } };
        scene.Layers.Add(lockOnlyLayer);
        scene.Layers.Remove(lockOnlyLayer);

        int versionAfter = composer.Compositor.PlaybackVersion;

        using (var second = composer.ComposePlayback(new TimeRange(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1)), scene.Duration.Value))
        {
            Assert.That(second, Is.Not.Null);
        }

        Assert.Multiple(() =>
        {
            Assert.That(versionAfter, Is.EqualTo(versionBefore), "Pure graphics edits must not bump PlaybackVersion.");
            Assert.That(probeSound.ComposeCount, Is.EqualTo(buildsBefore),
                "Audio playback must stay continuous without rebuilding DSP graphs after pure graphics edits.");
        });
    }

    [Test]
    public void AudioAffectingEdits_StillBumpPlaybackVersion()
    {
        var scene = new Scene(1920, 1080, "audio-edits")
        {
            Duration = { Value = MediaTime.FromSeconds(10) },
        };
        var layer = new TimelineLayer { ZIndex = { Value = 0 } };
        scene.Layers.Add(layer);

        var limiter = new LimiterEffect { Lookahead = { Value = 5f }, Threshold = { Value = 0f } };
        var sound = new SourceSound { Effect = { Value = limiter } };
        var audioElement = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(10) },
            ZIndex = { Value = 0 },
        };
        audioElement.AddObject(sound);
        scene.Children.Add(audioElement);

        var sceneInput = new SceneInput
        {
            Holder = { Value = new RectShape { Width = { Value = 10 } } },
            PropertyNames = { nameof(RectShape.Width) },
        };
        scene.Inputs.Add(sceneInput);

        using var compositor = new SceneCompositor(scene, TestFonts.RenderServices);
        _ = compositor.EvaluateAudio(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));

        void AssertEditBumps(string description, Action edit)
        {
            int before = compositor.PlaybackVersion;
            edit();
            Assert.That(compositor.PlaybackVersion, Is.GreaterThan(before), $"{description} must bump PlaybackVersion.");
            // Rebuild eligibility snapshot so subsequent checks run against populated state.
            _ = compositor.EvaluateAudio(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));
        }

        AssertEditBumps("Sound.Gain", () => sound.Gain.Value = 50f);
        AssertEditBumps("LimiterEffect.Lookahead", () => limiter.Lookahead.Value = 10f);
        AssertEditBumps("Sound.IsEnabled", () => sound.IsEnabled.Value = false);
        AssertEditBumps("Sound.IsEnabled re-enable", () => sound.IsEnabled.Value = true);
        AssertEditBumps("Audio element Start", () => audioElement.Start.Value = MediaTime.FromSeconds(1));
        AssertEditBumps("Audio element Length", () => audioElement.Length.Value = MediaTime.FromSeconds(8));
        AssertEditBumps("Audio element ZIndex", () => audioElement.ZIndex.Value = 1);
        AssertEditBumps("Audio element ZIndex restore", () => audioElement.ZIndex.Value = 0);
        AssertEditBumps("Audio element IsEnabled", () => audioElement.IsEnabled.Value = false);
        AssertEditBumps("Audio element IsEnabled restore", () => audioElement.IsEnabled.Value = true);
        AssertEditBumps("TimelineLayer.IsAudioMuted", () => layer.IsAudioMuted.Value = true);
        AssertEditBumps("TimelineLayer.IsAudioMuted restore", () => layer.IsAudioMuted.Value = false);
        AssertEditBumps("TimelineLayer.IsSolo", () => layer.IsSolo.Value = true);
        AssertEditBumps("TimelineLayer.IsSolo restore", () => layer.IsSolo.Value = false);
        AssertEditBumps("TimelineLayer.ZIndex", () => layer.ZIndex.Value = 5);
        AssertEditBumps("TimelineLayer.ZIndex restore", () => layer.ZIndex.Value = 0);
        AssertEditBumps("Scene.MasterVolume", () => scene.MasterVolume.Value = 80f);
        AssertEditBumps("SceneInput holder edit", () => ((RectShape)sceneInput.Holder.Value!).Width.Value = 25f);
        AssertEditBumps("Removing last Sound from Element", () => audioElement.Objects.Remove(sound));
        AssertEditBumps("Adding Sound back to Element", () => audioElement.AddObject(sound));
        AssertEditBumps("Removing audio Element from Scene", () => scene.Children.Remove(audioElement));
        AssertEditBumps("Adding audio Element to Scene", () => scene.Children.Add(audioElement));
    }

    [Test]
    public void GraphicsEdit_WhenAudioUsesExpression_ConservativelyBumpsPlaybackVersion()
    {
        var scene = new Scene(1920, 1080, "expr-audio")
        {
            Duration = { Value = MediaTime.FromSeconds(5) },
        };
        var layer = new TimelineLayer { ZIndex = { Value = 1 } };
        scene.Layers.Add(layer);
        var shape = new RectShape { Width = { Value = 80 }, Height = { Value = 80 } };
        var gfxElement = new Element { Length = { Value = MediaTime.FromSeconds(5) }, ZIndex = { Value = 1 } };
        gfxElement.AddObject(shape);
        scene.Children.Add(gfxElement);

        var sound = new SourceSound();
        sound.Gain.Expression = new ReferenceExpression<float>(shape.Id.Value, nameof(RectShape.Width));
        var audioElement = new Element { Length = { Value = MediaTime.FromSeconds(5) }, ZIndex = { Value = 0 } };
        audioElement.AddObject(sound);
        scene.Children.Add(audioElement);

        using var compositor = new SceneCompositor(scene, TestFonts.RenderServices);
        _ = compositor.EvaluateAudio(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));
        int before = compositor.PlaybackVersion;

        shape.Width.Value = 40;

        Assert.That(compositor.PlaybackVersion, Is.GreaterThan(before),
            "When an audio object uses a dynamic expression, graphics edits must still invalidate playback.");

        _ = compositor.EvaluateAudio(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));
        before = compositor.PlaybackVersion;

        layer.IsVideoMuted.Value = true;

        Assert.That(compositor.PlaybackVersion, Is.GreaterThan(before),
            "An audio expression can read a layer's flags as well.");
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public void ComputePlaybackLatency_SoundGroupAfterASoundInItsElement_AddsTheirLatencies(
        bool withDisabledPortal, bool forEmbeddedScene)
    {
        string[] paths = CreateDistinctWaves(2);
        var scene = new Scene(32, 32, "group-flow")
        {
            Duration = { Value = MediaTime.FromSeconds(2) },
        };
        AddSourceClip(
            scene, paths[0], startSeconds: 0, lengthSeconds: 2, zIndex: 0,
            new LimiterEffect { Lookahead = { Value = 5f }, Threshold = { Value = 0f } });
        Element element = scene.Children[0];
        element.AddObject(new SoundGroup
        {
            Effect = { Value = new LimiterEffect { Lookahead = { Value = 10f }, Threshold = { Value = 0f } } },
        });
        // The group comes with a portal, which evaluates the element as a whole by itself.
        PortalObject portal = element.Objects.OfType<PortalObject>().Single();
        if (withDisabledPortal)
            portal.IsEnabled.Value = false;
        else
            element.Objects.Remove(portal);
        AddSourceClip(scene, paths[1], startSeconds: 0, lengthSeconds: 2, zIndex: 1);

        using var composer = new SceneComposer(
            scene,
            new SceneRenderServices(TestFonts.Manager, new CountingDecoderRegistry().Registry),
            disableResourceShare: true,
            forceOriginalSource: true)
        {
            SampleRate = SampleRate,
        };
        var fullRange = new TimeRange(MediaTime.Zero, scene.Duration.Value);

        int latency = composer.Compositor.ComputePlaybackLatency(
            composer, fullRange, new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), forEmbeddedScene);
        int evaluated = composer.GetPlaybackLatency(composer.Compositor.EvaluateAudio(fullRange), forEmbeddedScene);

        Assert.Multiple(() =>
        {
            Assert.That(latency, Is.EqualTo(720), "5 ms in the sound and 10 ms in the group, at 48 kHz.");
            Assert.That(latency, Is.EqualTo(evaluated));
        });
    }

    // The shortcuts have to find what the evaluated graphs report, whatever effects follow each other.
    [Test]
    public void ComputePlaybackLatency_ForEveryPairOfEffects_MatchesTheEvaluatedGraph(
        [Values(44100, 48000)] int sourceSampleRate, [Values] bool inGroup, [Values] bool besideALimiter,
        [Values] bool forEmbeddedScene)
    {
        (string Name, Func<AudioEffect?> Create)[] effects =
        [
            ("none", () => null),
            ("limiter 5 ms", () => new LimiterEffect { Lookahead = { Value = 5f } }),
            ("limiter 0 ms", () => new LimiterEffect { Lookahead = { Value = 0f } }),
            ("limiter off", () => new LimiterEffect { Lookahead = { Value = 5f }, IsEnabled = { Value = false } }),
            ("limiter animated", CreateAnimatedLimiter),
            ("vibrato", () => new VibratoEffect { Depth = { Value = 5f } }),
            ("vibrato 0", () => new VibratoEffect { Depth = { Value = 0f } }),
            ("resampling", () => new ResamplingEffect()),
            ("time stretch", () => new TimeStretchEffect { Speed = { Value = 50f } }),
            ("compressor", () => new CompressorEffect()),
            ("delay", () => new DelayEffect()),
            ("equalizer", () => new EqualizerEffect()),
            ("fade", () => new FadeEffect()),
            ("gate", () => new GateEffect()),
            ("noise reduction", () => new NoiseReductionEffect()),
            ("pitch shift", () => new PitchShiftEffect()),
            ("ring modulator", () => new RingModulatorEffect()),
            ("ducking", () => new DuckingEffect()),
            ("group", () => new AudioEffectGroup { Children = { new LimiterEffect { Lookahead = { Value = 3f } }, new ResamplingEffect() } }),
            ("custom", () => new FixedLatencyEffect(100)),
        ];
        string path = Path.Combine(_tempDir, "pairs.wav");
        WriteSilentWav(path, sourceSampleRate, channels: 2, sampleCount: sourceSampleRate / 10);
        var differences = new List<string>();
        foreach ((string firstName, Func<AudioEffect?> createFirst) in effects)
        {
            foreach ((string secondName, Func<AudioEffect?> createSecond) in effects)
            {
                var chain = new AudioEffectGroup();
                if (createFirst() is { } first)
                    chain.Children.Add(first);
                if (createSecond() is { } second)
                    chain.Children.Add(second);
                using var composer = CreateChainComposer(path, chain, inGroup, besideALimiter);
                var range = new TimeRange(MediaTime.Zero, composer.Compositor.Scene.Duration.Value);

                int latency = composer.Compositor.ComputePlaybackLatency(composer, range, range, forEmbeddedScene);
                int evaluated = composer.GetPlaybackLatency(composer.Compositor.EvaluateAudio(range), forEmbeddedScene);
                if (latency != evaluated)
                    differences.Add($"{firstName} + {secondName}: {latency}, evaluated {evaluated}");
            }
        }

        Assert.That(differences, Is.Empty);
    }

    private static LimiterEffect CreateAnimatedLimiter()
    {
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 1f } });
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 5f } });
        var limiter = new LimiterEffect();
        limiter.Lookahead.SetKeyFrameAnimation(animation);
        return limiter;
    }

    // The chain plays beside a sound without effects. A limiter of 10 ms next to it makes an embedded scene align its
    // sounds, but hides a shorter latency of the chain otherwise.
    private static SceneComposer CreateChainComposer(string path, AudioEffect chain, bool inGroup, bool besideALimiter)
    {
        var scene = new Scene(32, 32, "pairs") { Duration = { Value = MediaTime.FromSeconds(1) } };
        var range = new TimeRange(MediaTime.Zero, scene.Duration.Value);
        AddSourceClip(scene, path, startSeconds: 0, lengthSeconds: 1, zIndex: 0, inGroup ? null : chain);
        AddSourceClip(
            scene, path, startSeconds: 0, lengthSeconds: 1, zIndex: 1,
            besideALimiter ? new LimiterEffect { Lookahead = { Value = 10f } } : null);
        if (inGroup)
        {
            var source = new SoundSource();
            source.ReadFrom(new Uri(path));
            var group = new SoundGroup { Effect = { Value = chain } };
            group.Children.Add(new SourceSound { Source = { Value = source }, TimeRange = { Value = range } });
            var element = new Element { Length = { Value = range.Duration }, ZIndex = { Value = 2 } };
            element.Objects.Add(group);
            scene.Children.Add(element);
        }

        return new SceneComposer(
            scene,
            new SceneRenderServices(TestFonts.Manager, TestMediaHelper.CreateRegistry()),
            disableResourceShare: true,
            forceOriginalSource: true)
        {
            SampleRate = SampleRate,
        };
    }

    [Test]
    public void ComputePlaybackLatency_EmbeddedGroupWithoutAFixedLatency_IsNotSkipped()
    {
        string[] paths = CreateDistinctWaves(3);
        var scene = new Scene(32, 32, "embedded-vibrato-group")
        {
            Duration = { Value = MediaTime.FromSeconds(2) },
        };
        // Two different fixed latencies, so that no further output is needed to tell that they have to be aligned.
        AddSourceClip(
            scene, paths[0], startSeconds: 0, lengthSeconds: 2, zIndex: 0,
            new LimiterEffect { Lookahead = { Value = 5f }, Threshold = { Value = 0f } });
        AddSourceClip(
            scene, paths[1], startSeconds: 0, lengthSeconds: 2, zIndex: 1,
            new LimiterEffect { Lookahead = { Value = 10f }, Threshold = { Value = 0f } });
        var source = new SoundSource();
        source.ReadFrom(new Uri(paths[2]));
        var group = new SoundGroup { Effect = { Value = new VibratoEffect { Depth = { Value = 5f } } } };
        group.Children.Add(new SourceSound
        {
            Source = { Value = source },
            TimeRange = { Value = new TimeRange(MediaTime.Zero, scene.Duration.Value) },
        });
        var groupElement = new Element { Length = { Value = scene.Duration.Value }, ZIndex = { Value = 2 } };
        // Added without the portal that AddObject puts in front of it.
        groupElement.Objects.Add(group);
        scene.Children.Add(groupElement);

        using var composer = new SceneComposer(
            scene,
            new SceneRenderServices(TestFonts.Manager, new CountingDecoderRegistry().Registry),
            disableResourceShare: true,
            forceOriginalSource: true)
        {
            SampleRate = SampleRate,
        };
        var fullRange = new TimeRange(MediaTime.Zero, scene.Duration.Value);

        int latency = composer.Compositor.ComputePlaybackLatency(
            composer, fullRange, new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), forEmbeddedScene: true);
        int evaluated = composer.GetPlaybackLatency(composer.Compositor.EvaluateAudio(fullRange), forEmbeddedScene: true);

        Assert.Multiple(() =>
        {
            Assert.That(evaluated, Is.Zero);
            Assert.That(latency, Is.EqualTo(evaluated));
        });
    }

    [Test]
    public void NestedScene_FrameSizeEdit_WhenItsAudioUsesAnExpression_BumpsPlaybackVersion()
    {
        var inner = new Scene(64, 48, "inner") { Duration = { Value = MediaTime.FromSeconds(5) } };
        var shape = new RectShape { Width = { Value = 80 } };
        var shapeElement = new Element { Length = { Value = MediaTime.FromSeconds(5) }, ZIndex = { Value = 1 } };
        shapeElement.AddObject(shape);
        inner.Children.Add(shapeElement);
        AddSourceClip(inner, CreateDistinctWaves(1)[0], startSeconds: 0, lengthSeconds: 5, zIndex: 0);
        inner.Children[1].Objects.OfType<SourceSound>().Single().Gain.Expression =
            new ReferenceExpression<float>(shape.Id.Value, nameof(RectShape.Width));

        var outer = new Scene(64, 48, "outer") { Duration = { Value = MediaTime.FromSeconds(5) } };
        var sceneElement = new Element { Length = { Value = MediaTime.FromSeconds(5) } };
        sceneElement.AddObject(new SceneSound { ReferencedScene = { Value = inner } });
        outer.Children.Add(sceneElement);

        using var composer = new SceneComposer(
            outer,
            new SceneRenderServices(TestFonts.Manager, new CountingDecoderRegistry().Registry),
            disableResourceShare: true,
            forceOriginalSource: true)
        {
            SampleRate = SampleRate,
        };
        using AudioBuffer? played = composer.ComposePlayback(
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), outer.Duration.Value);
        int before = composer.Compositor.PlaybackVersion;

        inner.FrameSize.Value = new PixelSize(128, 96);

        Assert.That(composer.Compositor.PlaybackVersion, Is.GreaterThan(before));
    }

    [Test]
    public void NestedScene_PureGraphicsEditNotifiesOuterGraphicsWithoutBumpingAudioPlaybackVersion()
    {
        var inner = new Scene(64, 48, "inner") { Duration = { Value = MediaTime.FromSeconds(5) } };
        var innerShape = new RectShape { Width = { Value = 10 } };
        var innerSound = new SourceSound();
        var innerGfxEl = new Element { Length = { Value = MediaTime.FromSeconds(5) }, ZIndex = { Value = 1 } };
        innerGfxEl.AddObject(innerShape);
        var innerAudioEl = new Element { Length = { Value = MediaTime.FromSeconds(5) }, ZIndex = { Value = 0 } };
        innerAudioEl.AddObject(innerSound);
        inner.Children.Add(innerGfxEl);
        inner.Children.Add(innerAudioEl);

        var outer = new Scene(64, 48, "outer") { Duration = { Value = MediaTime.FromSeconds(5) } };
        var sceneElement = new Element { Length = { Value = MediaTime.FromSeconds(5) } };
        sceneElement.AddObject(new SceneDrawable { ReferencedScene = { Value = inner } });
        sceneElement.AddObject(new SceneSound { ReferencedScene = { Value = inner } });
        outer.Children.Add(sceneElement);

        using var compositor = new SceneCompositor(outer, TestFonts.RenderServices);
        int nestedNotifications = 0;
        compositor.NestedSceneEdited += (_, _) => nestedNotifications++;
        compositor.EvaluateGraphics(MediaTime.Zero);
        compositor.EvaluateAudio(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)));

        int versionBefore = compositor.PlaybackVersion;
        innerShape.Width.Value = 30;
        int versionAfterGraphics = compositor.PlaybackVersion;
        int notificationsAfterGraphics = nestedNotifications;

        innerSound.Gain.Value = 50f;
        int versionAfterAudio = compositor.PlaybackVersion;

        Assert.Multiple(() =>
        {
            Assert.That(notificationsAfterGraphics, Is.GreaterThan(0),
                "Nested pure graphics edits must still fire NestedSceneEdited for video invalidation.");
            Assert.That(versionAfterGraphics, Is.EqualTo(versionBefore),
                "Nested pure graphics edits must not bump outer PlaybackVersion.");
            Assert.That(versionAfterAudio, Is.GreaterThan(versionAfterGraphics),
                "Nested audio edits must bump outer PlaybackVersion.");
        });
    }

    [Test]
    public void ComposePlayback_ZeroLatencyTimeline_DoesNotOpenDistantAudioDecoders()
    {
        const int clipCount = 50;
        var counting = new CountingDecoderRegistry();
        string[] paths = CreateDistinctWaves(clipCount);

        var scene = new Scene(32, 32, "zero-latency-timeline")
        {
            Duration = { Value = MediaTime.FromSeconds(clipCount) },
        };
        for (int i = 0; i < clipCount; i++)
        {
            AudioEffect? effect = (i % 5) switch
            {
                1 => new EqualizerEffect(),
                2 => new CompressorEffect(),
                3 => new DelayEffect(),
                4 => new LimiterEffect { Lookahead = { Value = 0f } },
                _ => null,
            };
            AddSourceClip(scene, paths[i], startSeconds: i, lengthSeconds: 1, zIndex: i % 4, effect);
        }

        using var composer = new SceneComposer(
            scene,
            new SceneRenderServices(TestFonts.Manager, counting.Registry),
            disableResourceShare: true,
            forceOriginalSource: true)
        {
            SampleRate = SampleRate,
        };

        using (var first = composer.ComposePlayback(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), scene.Duration.Value))
        {
            Assert.That(first, Is.Not.Null);
        }
        int opensAfterStart = counting.OpenCount;

        using (var seek = composer.ComposePlayback(new TimeRange(MediaTime.FromSeconds(25), MediaTime.FromSeconds(1)), scene.Duration.Value))
        {
            Assert.That(seek, Is.Not.Null);
        }
        int opensAfterSeek = counting.OpenCount;

        using (var wrap = composer.ComposePlayback(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), scene.Duration.Value))
        {
            Assert.That(wrap, Is.Not.Null);
        }
        int opensAfterWrap = counting.OpenCount;

        Assert.Multiple(() =>
        {
            Assert.That(composer.HasCompensatedPlayback, Is.False);
            Assert.That(opensAfterStart, Is.EqualTo(1), "Playback start must only open the clip at the playhead.");
            Assert.That(opensAfterSeek, Is.EqualTo(2), "Seeking must only open the clip at the seek destination.");
            Assert.That(opensAfterWrap, Is.EqualTo(2), "Loop wrap back to an already cached clip must open no decoders.");
        });
    }

    [Test]
    public void ComposePlayback_MixedTimelineWithSingleDistantLimiter_PreservesAlignmentWithoutOpeningOtherDistantClips()
    {
        const int clipCount = 50;
        var counting = new CountingDecoderRegistry();
        string[] paths = CreateDistinctWaves(clipCount);

        var scene = new Scene(32, 32, "mixed-limiter-timeline")
        {
            Duration = { Value = MediaTime.FromSeconds(clipCount) },
        };
        for (int i = 0; i < clipCount; i++)
        {
            AudioEffect? effect = i == clipCount - 1
                ? new LimiterEffect { Lookahead = { Value = 5f }, Threshold = { Value = 0f } }
                : null;
            AddSourceClip(scene, paths[i], startSeconds: i, lengthSeconds: 1, zIndex: i % 4, effect);
        }

        using var composer = new SceneComposer(
            scene,
            new SceneRenderServices(TestFonts.Manager, counting.Registry),
            disableResourceShare: true,
            forceOriginalSource: true)
        {
            SampleRate = SampleRate,
        };

        // First block reads [0, 1s) + 240 lookahead samples from [1s, 2s) (so clips 0 and 1 play, plus distant limiter clip 49 is probed).
        using (var first = composer.ComposePlayback(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), scene.Duration.Value))
        {
            Assert.That(first, Is.Not.Null);
        }

        Assert.Multiple(() =>
        {
            Assert.That(composer.HasCompensatedPlayback, Is.True,
                "Distant limiter clip must still activate scene-wide playback latency compensation.");
            // Clip 0 + Clip 1 (lookahead into block 2) + 1 temporary probe for distant Clip 49 = 3 opens (not 50!).
            Assert.That(counting.OpenCount, Is.EqualTo(3),
                "47 distant zero-latency clips must not be opened.");
            // Distant clip 49's temporary probe must be disposed immediately, leaving only clips 0 and 1 open.
            Assert.That(counting.ActiveReaders, Is.EqualTo(2),
                "Temporary sample-rate probe for distant limiter clip must be disposed immediately.");
        });
    }

    [Test]
    public void ComposePlayback_ManyLimiterClipsSharingOneFile_OpensFileOnce()
    {
        const int clipCount = 50;
        var counting = new CountingDecoderRegistry();
        string sharedPath = TestMediaHelper.CreateTestAudioFile(sampleRate: SampleRate, channels: 2, durationSeconds: 2.0);

        var scene = new Scene(32, 32, "shared-file-limiter")
        {
            Duration = { Value = MediaTime.FromSeconds(clipCount) },
        };
        for (int i = 0; i < clipCount; i++)
        {
            AddSourceClip(
                scene,
                sharedPath,
                startSeconds: i,
                lengthSeconds: 1,
                zIndex: i % 4,
                new LimiterEffect { Lookahead = { Value = 5f }, Threshold = { Value = 0f } });
        }

        using var composer = new SceneComposer(
            scene,
            new SceneRenderServices(TestFonts.Manager, counting.Registry),
            disableResourceShare: true,
            forceOriginalSource: true)
        {
            SampleRate = SampleRate,
        };

        // Compose a 0.5s block starting at 0s so only clip 0 plays (including its 240-sample lookahead).
        using (var first = composer.ComposePlayback(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(0.5)), scene.Duration.Value))
        {
            Assert.That(first, Is.Not.Null);
        }

        Assert.Multiple(() =>
        {
            Assert.That(composer.HasCompensatedPlayback, Is.True);
            Assert.That(counting.OpenCount, Is.EqualTo(1),
                "49 distant limiter clips referencing the same URI must reuse the probed sample rate without reopening the file.");
        });
    }

    [TestCase(false, 221)]
    [TestCase(true, 220)]
    public void ComposePlayback_CrossSampleRateDistantLimiter_PreservesExactScaledLatency(bool resampleBeforeLimiter, int expectedLatencySamples)
    {
        // A 48 kHz clip with a 5 ms limiter (240 samples at 48 kHz) resampled to 44.1 kHz has
        // Ceiling(240 * 44100 / 48000) = 221 samples of latency; if ResamplingEffect precedes the
        // limiter, the limiter runs at 44.1 kHz and has floor(5 / 1000 * 44100) = 220 samples.
        const int projectRate = 44100;
        const int sourceRate = 48000;
        const int frames = projectRate;
        const int impulseSample = 1000;

        AudioTestWaves.WithTemporaryWave(
            sourceRate,
            sourceRate,
            i =>
            {
                int center = (int)Math.Round(impulseSample * (double)sourceRate / projectRate);
                return i >= center - 8 && i <= center + 8 ? (0.125f, -0.0625f) : (0f, 0f);
            },
            source =>
            {
                var scene = new Scene(32, 32, "cross-rate-limiter")
                {
                    Duration = { Value = MediaTime.FromSeconds(2) },
                };

                var dryElement = new Element
                {
                    Start = { Value = MediaTime.FromSeconds(1) },
                    Length = { Value = MediaTime.FromSeconds(1) },
                    ZIndex = { Value = 0 },
                };
                dryElement.AddObject(new SourceSound { Source = { Value = source } });
                scene.Children.Add(dryElement);

                var group = new AudioEffectGroup();
                if (resampleBeforeLimiter)
                    group.Children.Add(new ResamplingEffect());
                group.Children.Add(new LimiterEffect { Lookahead = { Value = 5f }, Threshold = { Value = 0f } });

                var wetElement = new Element
                {
                    Start = { Value = MediaTime.FromSeconds(1) },
                    Length = { Value = MediaTime.FromSeconds(1) },
                    ZIndex = { Value = 1 },
                };
                wetElement.AddObject(new SourceSound { Source = { Value = source }, Effect = { Value = group } });
                scene.Children.Add(wetElement);

                using var composer = new SceneComposer(
                    scene,
                    new SceneRenderServices(TestFonts.Manager, TestMediaHelper.CreateRegistry()),
                    disableResourceShare: true,
                    forceOriginalSource: true)
                {
                    SampleRate = projectRate,
                };

                int computed = composer.Compositor.ComputePlaybackLatency(
                    composer,
                    new TimeRange(MediaTime.Zero, scene.Duration.Value),
                    new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)),
                    forEmbeddedScene: false);

                Assert.That(computed, Is.EqualTo(expectedLatencySamples));

                // Also verify full playback across block 0 (0..1s) and block 1 (1..2s) aligns the dry and wet peaks.
                using var block0 = composer.ComposePlayback(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), scene.Duration.Value)!;
                using var block1 = composer.ComposePlayback(new TimeRange(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1)), scene.Duration.Value)!;
                Assert.That(block1.SampleCount, Is.EqualTo(frames));
                float[] left = block1.GetChannelData(0).ToArray();
                int peakIndex = Array.IndexOf(left, left.Max());
                Assert.That(peakIndex, Is.InRange(impulseSample - 12, impulseSample + 12));
                Assert.That(left[peakIndex], Is.GreaterThan(0.2f), "Both dry and wet plateaus must align at the same sample.");
            });
    }

    [Test]
    public void ComposePlayback_StandaloneClearPortalSuppressingLimiter_ReturnsZeroLatencyWithoutOpeningIndependentClips()
    {
        var counting = new CountingDecoderRegistry();
        string[] paths = CreateDistinctWaves(10);
        var scene = new Scene(32, 32, "clear-portal")
        {
            Duration = { Value = MediaTime.FromSeconds(10) },
        };

        var clearElement = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(10) },
            ZIndex = { Value = 0 },
        };
        clearElement.AddObject(new PortalObject { Count = { Value = 1 } });
        clearElement.AddObject(new PortalObject { Clear = { Value = true } });
        scene.Children.Add(clearElement);

        // Layer 1 is captured and cleared by the portal on Layer 0.
        AddSourceClip(
            scene,
            paths[0],
            startSeconds: 0,
            lengthSeconds: 10,
            zIndex: 1,
            new LimiterEffect { Lookahead = { Value = 5f }, Threshold = { Value = 0f } });

        // Layers 5+ are distant zero-latency clips independent of the portal.
        for (int i = 1; i < paths.Length; i++)
        {
            AddSourceClip(scene, paths[i], startSeconds: i, lengthSeconds: 1, zIndex: 5);
        }

        using var composer = new SceneComposer(
            scene,
            new SceneRenderServices(TestFonts.Manager, counting.Registry),
            disableResourceShare: true,
            forceOriginalSource: true)
        {
            SampleRate = SampleRate,
        };

        using var first = composer.ComposePlayback(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), scene.Duration.Value);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.Not.Null);
            Assert.That(composer.HasCompensatedPlayback, Is.False,
                "A limiter clip cleared by a portal must not contribute playback latency.");
            // Only the cleared portal's target (path[0]) was opened; none of the 9 distant clips on layer 5 were opened.
            Assert.That(counting.OpenCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void EmbeddedScene_WithManyDryClipsAndOneLimiter_ComputesExactLatencyWithoutOpeningAllDryClips()
    {
        var counting = new CountingDecoderRegistry();
        string[] paths = CreateDistinctWaves(12);
        var inner = new Scene(32, 32, "embedded-mixed")
        {
            Duration = { Value = MediaTime.FromSeconds(12) },
        };
        for (int i = 0; i < 11; i++)
        {
            AddSourceClip(inner, paths[i], startSeconds: i, lengthSeconds: 1, zIndex: i % 4);
        }
        AddSourceClip(
            inner,
            paths[11],
            startSeconds: 11,
            lengthSeconds: 1,
            zIndex: 0,
            new LimiterEffect { Lookahead = { Value = 5f }, Threshold = { Value = 0f } });

        using var innerCompositor = new SceneCompositor(
            inner,
            new SceneRenderServices(TestFonts.Manager, counting.Registry))
        {
            DisableResourceShare = true,
            ForceOriginalSource = true,
        };
        using var embeddedComposer = new SceneComposer(innerCompositor) { SampleRate = SampleRate };

        int latency = innerCompositor.ComputePlaybackLatency(
            embeddedComposer,
            new TimeRange(MediaTime.Zero, inner.Duration.Value),
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)),
            forEmbeddedScene: true);

        Assert.Multiple(() =>
        {
            Assert.That(latency, Is.EqualTo(240));
            // 1 probe for the limiter clip + 1 dry clip to confirm minimum=0 < maximum=240 (10 other dry clips untouched).
            Assert.That(counting.OpenCount, Is.EqualTo(2));
        });
    }

    [Test]
    public void ComposePlayback_ZeroLatencySceneWithTwoHundredClips_MeasuresLatencyInspectionSpeedup()
    {
        const int clipCount = 200;
        var counting = new CountingDecoderRegistry();
        string[] paths = CreateDistinctWaves(50);

        var scene = new Scene(1920, 1080, "perf-comparison")
        {
            Duration = { Value = MediaTime.FromSeconds(clipCount) },
        };
        for (int i = 0; i < clipCount; i++)
        {
            AddSourceClip(scene, paths[i % paths.Length], startSeconds: i, lengthSeconds: 1, zIndex: i % 4);
        }

        var fullRange = new TimeRange(MediaTime.Zero, scene.Duration.Value);
        var firstBlock = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));

        // Measure optimized path on a fresh composer.
        using var fastComposer = new SceneComposer(
            scene,
            new SceneRenderServices(TestFonts.Manager, counting.Registry),
            disableResourceShare: true,
            forceOriginalSource: true)
        {
            SampleRate = SampleRate,
        };

        var sw = Stopwatch.StartNew();
        int fastLatency = fastComposer.Compositor.ComputePlaybackLatency(fastComposer, fullRange, firstBlock, forEmbeddedScene: false);
        double fastColdMs = sw.Elapsed.TotalMilliseconds;
        int fastOpens = counting.OpenCount;

        sw.Restart();
        int fastWarmLatency = fastComposer.Compositor.ComputePlaybackLatency(fastComposer, fullRange, firstBlock, forEmbeddedScene: false);
        double fastWarmMs = sw.Elapsed.TotalMilliseconds;

        // Measure legacy full-remaining-scene path on a separate fresh composer for apples-to-apples comparison.
        var legacyCounting = new CountingDecoderRegistry();
        using var legacyComposer = new SceneComposer(
            scene,
            new SceneRenderServices(TestFonts.Manager, legacyCounting.Registry),
            disableResourceShare: true,
            forceOriginalSource: true)
        {
            SampleRate = SampleRate,
        };

        sw.Restart();
        int legacyLatency = legacyComposer.GetPlaybackLatency(legacyComposer.Compositor.EvaluateAudio(fullRange), forEmbeddedScene: false);
        double legacyColdMs = sw.Elapsed.TotalMilliseconds;
        int legacyOpens = legacyCounting.OpenCount;

        TestContext.Out.WriteLine(
            $"200 clips latency inspection: optimized cold={fastColdMs:F3}ms warm={fastWarmMs:F3}ms opens={fastOpens}; "
            + $"legacy EvaluateAudio(0..sceneEnd) cold={legacyColdMs:F3}ms opens={legacyOpens}");

        Assert.Multiple(() =>
        {
            Assert.That(fastLatency, Is.EqualTo(legacyLatency));
            Assert.That(fastWarmLatency, Is.EqualTo(legacyLatency));
            Assert.That(fastOpens, Is.EqualTo(0), "Optimized latency inspection must open zero decoders for zero-latency clips.");
            Assert.That(legacyOpens, Is.EqualTo(clipCount), "Legacy full-scene evaluation opened every clip in the remaining timeline.");
        });
    }

    private string[] CreateDistinctWaves(int count)
    {
        var paths = new string[count];
        for (int i = 0; i < count; i++)
        {
            string path = Path.Combine(_tempDir, $"clip_{i:D4}.wav");
            WriteSilentWav(path, SampleRate, channels: 2, sampleCount: SampleRate / 10);
            paths[i] = path;
        }
        return paths;
    }

    private static void WriteSilentWav(string path, int sampleRate, int channels, int sampleCount)
    {
        int bitsPerSample = 16;
        int blockAlign = channels * (bitsPerSample / 8);
        int byteRate = sampleRate * blockAlign;
        int dataSize = sampleCount * blockAlign;

        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataSize);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)channels);
        bw.Write(sampleRate);
        bw.Write(byteRate);
        bw.Write((short)blockAlign);
        bw.Write((short)bitsPerSample);
        bw.Write("data"u8);
        bw.Write(dataSize);
        fs.SetLength(44 + dataSize);
    }

    private static void AddSourceClip(
        Scene scene,
        string wavPath,
        double startSeconds,
        double lengthSeconds,
        int zIndex,
        AudioEffect? effect = null)
    {
        var source = new SoundSource();
        source.ReadFrom(new Uri(wavPath));
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(startSeconds) },
            Length = { Value = MediaTime.FromSeconds(lengthSeconds) },
            ZIndex = { Value = zIndex },
        };
        element.AddObject(new SourceSound
        {
            Source = { Value = source },
            Effect = { Value = effect },
        });
        scene.Children.Add(element);
    }

    private sealed class CountingDecoderRegistry
    {
        private readonly Counter _counter = new();

        public CountingDecoderRegistry()
        {
            Registry = new DecoderRegistry(new());
            Registry.Register(new CountingDecoderInfo(new TestDecoderInfo(), _counter));
            Registry.Register(new CountingDecoderInfo(BuiltInDecoders.Wave, _counter));
        }

        public DecoderRegistry Registry { get; }

        public int OpenCount => Volatile.Read(ref _counter.OpenCount);

        public int ActiveReaders => Volatile.Read(ref _counter.ActiveReaders);

        internal sealed class Counter
        {
            public int OpenCount;
            public int ActiveReaders;
        }
    }

    private sealed class CountingDecoderInfo(IDecoderInfo inner, CountingDecoderRegistry.Counter counter) : IDecoderInfo
    {
        public string Name => inner.Name;

        public IEnumerable<string> VideoExtensions() => inner.VideoExtensions();

        public IEnumerable<string> AudioExtensions() => inner.AudioExtensions();

        public MediaReader? Open(string file, MediaOptions options)
        {
            MediaReader? reader = inner.Open(file, options);
            if (reader is null)
                return null;

            Interlocked.Increment(ref counter.OpenCount);
            Interlocked.Increment(ref counter.ActiveReaders);
            return new TrackingMediaReader(reader, () => Interlocked.Decrement(ref counter.ActiveReaders));
        }
    }

    private sealed class TrackingMediaReader(MediaReader inner, Action onDisposed) : MediaReader
    {
        private int _disposed;

        public override VideoStreamInfo VideoInfo => inner.VideoInfo;

        public override AudioStreamInfo AudioInfo => inner.AudioInfo;

        public override bool HasVideo => inner.HasVideo;

        public override bool HasAudio => inner.HasAudio;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image) => inner.ReadVideo(frame, out image);

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound) => inner.ReadAudio(start, length, out sound);

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                if (disposing)
                    inner.Dispose();
                onDisposed();
            }

            base.Dispose(disposing);
        }
    }

}

internal sealed partial class CountingLatencySound : Sound
{
    private readonly int _latencySamples;

    public CountingLatencySound(int latencySamples)
    {
        _latencySamples = latencySamples;
        ScanProperties<CountingLatencySound>();
    }

    public int ComposeCount { get; private set; }

    public override void Compose(AudioContext context, Sound.Resource resource)
    {
        ComposeCount++;
        context.MarkAsOutput(context.AddNode(new FixedNode(_latencySamples)));
    }

    public partial class Resource
    {
        public override SoundSource.Resource? GetSoundSource() => null;
    }

    private sealed class FixedNode(int latencySamples) : AudioNode
    {
        public override int GetLatencySamples(int sampleRate) => latencySamples;

        public override AudioBuffer Process(AudioProcessContext context)
            => new(context.SampleRate, 2, context.GetSampleCount());
    }
}
