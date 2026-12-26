using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Audio.Effects;
using Beutl.Audio.Graph;
using Beutl.Audio.Graph.Nodes;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Serialization;
using Beutl.Services;
using static Beutl.UnitTests.Engine.Audio.AudioTestWaves;

namespace Beutl.UnitTests.Engine.Audio;

[TestFixture]
public class FadeEffectTests
{
    private const int SampleRate = 48000;
    private const int Window = 4800;

    private static double ExpectedCurve(FadeCurve curve, double progress)
    {
        double t = Math.Clamp(progress, 0, 1);
        return curve switch
        {
            FadeCurve.Exponential => t * t,
            FadeCurve.Logarithmic => Math.Log(1 + t) / Math.Log(2),
            FadeCurve.SCurve => t * t * (3 - 2 * t),
            _ => t,
        };
    }

    private static FadeEffect CreateFade(
        double fadeInSeconds,
        double fadeOutSeconds,
        FadeCurve curve = FadeCurve.Linear
    ) =>
        new()
        {
            FadeIn = { Value = MediaTime.FromSeconds(fadeInSeconds) },
            FadeOut = { Value = MediaTime.FromSeconds(fadeOutSeconds) },
            Curve = { Value = curve },
        };

    private static LimiterEffect CreateTransparentLimiter() =>
        new()
        {
            Threshold = { Value = 0 },
            Lookahead = { Value = 10 },
            Release = { Value = LimiterParameters.DefaultReleaseMs },
            MakeupGain = { Value = 0 },
        };

    private static AudioEffectGroup GroupWith(params AudioEffect[] effects)
    {
        var group = new AudioEffectGroup();
        foreach (AudioEffect effect in effects)
            group.Children.Add(effect);

        return group;
    }

    [Test]
    public void Defaults_are_zero_fades_with_a_linear_curve()
    {
        var effect = new FadeEffect();

        Assert.Multiple(() =>
        {
            Assert.That(effect.FadeIn.Name, Is.EqualTo(nameof(FadeEffect.FadeIn)));
            Assert.That(effect.FadeIn.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(effect.FadeOut.Name, Is.EqualTo(nameof(FadeEffect.FadeOut)));
            Assert.That(effect.FadeOut.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(effect.Curve.Name, Is.EqualTo(nameof(FadeEffect.Curve)));
            Assert.That(effect.Curve.Value, Is.EqualTo(FadeCurve.Linear));
        });
    }

    [Test]
    public void Negative_fade_lengths_reset_to_zero()
    {
        var effect = new FadeEffect();
        effect.FadeIn.Value = MediaTime.FromSeconds(0.5);
        effect.FadeOut.Value = MediaTime.FromSeconds(0.5);

        effect.FadeIn.Value = MediaTime.FromSeconds(-1);
        effect.FadeOut.Value = MediaTime.FromSeconds(-1);

        Assert.Multiple(() =>
        {
            Assert.That(effect.FadeIn.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(effect.FadeOut.Value, Is.EqualTo(MediaTime.Zero));
        });
    }

    [TestCase(FadeCurve.Linear)]
    [TestCase(FadeCurve.Exponential)]
    [TestCase(FadeCurve.Logarithmic)]
    [TestCase(FadeCurve.SCurve)]
    public void Every_curve_shapes_the_fade_in_and_the_fade_out(FadeCurve curve)
    {
        const int clip = SampleRate;
        const int fade = Window;
        float[] output = RunChain([CreateFade(0.1, 0.1, curve)], _ => 0.5f, clip, clip);

        Assert.Multiple(() =>
        {
            Assert.That(output[0], Is.EqualTo(0f), "the fade-in starts at silence");
            Assert.That(output[fade / 2], Is.EqualTo(0.5 * ExpectedCurve(curve, 0.5)).Within(0.0005f));
            Assert.That(
                output[fade - 1],
                Is.EqualTo(0.5 * ExpectedCurve(curve, (fade - 1) / (double)fade)).Within(0.0005f)
            );
            Assert.That(output[fade], Is.EqualTo(0.5f).Within(0.0001f), "the fade-in ends at unity");
            Assert.That(output[clip / 2], Is.EqualTo(0.5f).Within(0.0001f), "the middle is untouched");
            Assert.That(output[clip - fade], Is.EqualTo(0.5f).Within(0.0001f), "the fade-out starts at unity");
            Assert.That(output[clip - fade / 2], Is.EqualTo(0.5 * ExpectedCurve(curve, 0.5)).Within(0.0005f));
            Assert.That(output[^1], Is.EqualTo(0.5 * ExpectedCurve(curve, 1.0 / fade)).Within(0.0005f));
            Assert.That(output[^1], Is.LessThan(0.01f), "the fade-out lands near silence");

            float previous = output[clip - fade];
            for (int i = clip - fade + 480; i < clip; i += 480)
            {
                Assert.That(output[i], Is.LessThan(previous), $"the fade-out does not rise again at {i}");
                previous = output[i];
            }
        });
    }

    [Test]
    public void Fade_gain_depends_on_clip_position_not_on_chunk_history()
    {
        // Seeking straight into the middle of the fade-in: no earlier chunk ran, yet the gain is the curve's.
        const int clip = SampleRate;
        using var context = new AudioContext(SampleRate, 2);
        AudioNode node = CreateFade(0.1, 0.1).CreateNode(context, context.AddNode(new FunctionSource(_ => 0.5f)));

        using AudioBuffer buffer = node.Process(
            AudioTestContexts.AtSample(Window / 2, Window, SampleRate, MediaTime.FromSamples(clip, SampleRate))
        );

        Assert.That(buffer.GetChannelData(0)[0], Is.EqualTo(0.25f).Within(0.0005f));
        Assert.That(buffer.GetChannelData(1)[0], Is.EqualTo(0.25f).Within(0.0005f), "both channels fade together");
    }

    [Test]
    public void Overlapping_fades_scale_proportionally_and_meet_without_a_jump()
    {
        // A 0.1 s clip with 0.1 s fades on both sides becomes two 0.05 s fades.
        const int clip = Window;
        float[] output = RunChain([CreateFade(0.1, 0.1)], _ => 0.5f, clip, clip);

        Assert.Multiple(() =>
        {
            Assert.That(output[0], Is.EqualTo(0f));
            Assert.That(output[1200], Is.EqualTo(0.25f).Within(0.0005f));
            Assert.That(output[2399], Is.EqualTo(0.5 * 2399 / 2400.0).Within(0.0005f));
            Assert.That(output[2400], Is.EqualTo(0.5f).Within(0.0005f), "the fades meet at unity instead of crossing");
            Assert.That(Math.Abs(output[2400] - output[2399]), Is.LessThan(0.001f), "no abrupt jump where they meet");
            Assert.That(output[3600], Is.EqualTo(0.25f).Within(0.0005f));
            Assert.That(output[^1], Is.LessThan(0.001f));

            // Uneven overlap keeps the same proportions: 0.08 + 0.04 over a 0.06 clip halves both.
            float[] uneven = RunChain([CreateFade(0.08, 0.04)], _ => 0.5f, 2880, 2880);
            Assert.That(uneven[960], Is.EqualTo(0.25f).Within(0.0005f));
            Assert.That(uneven[1920], Is.EqualTo(0.5f).Within(0.0005f));
            Assert.That(uneven[2400], Is.EqualTo(0.25f).Within(0.0005f));
            Assert.That(uneven[^1], Is.LessThan(0.001f));
        });
    }

    [Test]
    public void Fade_sample_resolution_scales_only_past_the_clip_length()
    {
        Assert.Multiple(() =>
        {
            Assert.That(FadeNode.ResolveFadeSamples(4800, 4800, 4800), Is.EqualTo((2400L, 2400L)));
            Assert.That(FadeNode.ResolveFadeSamples(100, 50, 300), Is.EqualTo((100L, 50L)));
            Assert.That(FadeNode.ResolveFadeSamples(0, 100, 50), Is.EqualTo((0L, 50L)));
            Assert.That(FadeNode.ResolveFadeSamples(100, 0, 50), Is.EqualTo((50L, 0L)));
            Assert.That(FadeNode.ResolveFadeSamples(-5, 10, 100), Is.EqualTo((0L, 10L)));
        });
    }

    [Test]
    public void Zero_fades_pass_the_audio_through_unchanged()
    {
        static float Source(long sample) => (sample % 7) * 0.1f - 0.3f;

        float[] output = RunChain([CreateFade(0, 0)], Source, Window * 2, Window * 2);

        Assert.That(output, Is.EqualTo(Enumerable.Range(0, Window * 2).Select(i => Source(i)).ToArray()));
    }

    [Test]
    public void Unknown_clip_length_passes_the_audio_through()
    {
        float[] output = RunChain([CreateFade(0.1, 0.1)], _ => 0.5f, Window, clipSamples: 0);

        Assert.That(output, Has.All.EqualTo(0.5f));
    }

    [Test]
    public void The_fallback_clip_duration_fades_out_without_a_process_end()
    {
        var effect = CreateFade(0, 0.05);
        effect.TimeRange.Value = new TimeRange(MediaTime.Zero, MediaTime.FromSamples(Window, SampleRate));

        float[] output = RunChain([effect], _ => 0.5f, Window, Window, useClipEnd: false);

        Assert.Multiple(() =>
        {
            Assert.That(output[0], Is.EqualTo(0.5f).Within(0.0001f), "no fade-in was asked for");
            Assert.That(output[3600], Is.EqualTo(0.25f).Within(0.0005f));
            Assert.That(output[^1], Is.LessThan(0.001f));
        });
    }

    [Test]
    public void A_disabled_fade_passes_through_and_adds_no_latency()
    {
        var disabled = CreateFade(0.1, 0.1);
        disabled.IsEnabled.Value = false;
        using var context = new AudioContext(SampleRate, 2);
        AudioNode input = context.AddNode(new FunctionSource(_ => 0.5f));

        float[] grouped = RunChain([GroupWith(disabled)], _ => 0.5f, Window, Window);

        Assert.Multiple(() =>
        {
            Assert.That(
                disabled.CreateNode(context, input),
                Is.SameAs(input),
                "a direct call on a disabled effect is a pass-through, as the group treats it"
            );
            Assert.That(grouped, Has.All.EqualTo(0.5f), "the group skips the disabled fade entirely");
            Assert.That(disabled.GetLatencySamples(SampleRate, 7), Is.EqualTo(7));
            Assert.That(
                CreateFade(0.1, 0.1).GetLatencySamples(SampleRate, 7),
                Is.EqualTo(7),
                "an enabled fade holds nothing back either"
            );
        });
    }

    [Test]
    public void Fade_inside_a_sounds_effect_group_fades_at_the_clip_boundaries()
    {
        WithTemporaryWave(
            SampleRate,
            SampleRate,
            i => (0.5f, 0.5f),
            source =>
            {
                float[] reference = ComposeSound(source, null);
                var fade = GroupWith(CreateFade(0.1, 0.1));
                float[] faded = ComposeSound(source, fade);

                Assert.Multiple(() =>
                {
                    Assert.That(
                        reference[SampleRate / 2],
                        Is.EqualTo(0.5f).Within(0.001f),
                        "the unfaded reference is audible"
                    );
                    Assert.That(faded[0], Is.EqualTo(0f).Within(0.001f));
                    Assert.That(faded[Window / 2], Is.EqualTo(0.25f).Within(0.001f));
                    Assert.That(faded[Window], Is.EqualTo(0.5f).Within(0.001f));
                    Assert.That(faded[SampleRate / 2], Is.EqualTo(0.5f).Within(0.001f));
                    Assert.That(faded[SampleRate - Window / 2], Is.EqualTo(0.25f).Within(0.001f));
                    Assert.That(faded[^1], Is.LessThan(0.001f));
                });
            }
        );
    }

    // The limiter delays the audio by its lookahead; the fade must follow that delayed content, so the
    // drained tail keeps fading instead of being cut at the clip end or played dry.
    [Test]
    public void Fade_after_a_limiter_aligns_to_the_delayed_audio_and_keeps_the_tail()
    {
        const int clip = Window;
        const int lookahead = SampleRate / 100;

        float[] reference = RunChain([CreateTransparentLimiter()], _ => 0.5f, clip + lookahead, clip);
        Assert.Multiple(() =>
        {
            Assert.That(reference[lookahead - 1], Is.EqualTo(0f), "the delay line starts empty");
            Assert.That(
                reference[lookahead],
                Is.EqualTo(0.5f).Within(0.0001f),
                "the unfaded reference is audible once delayed"
            );
        });

        using var context = new AudioContext(SampleRate, 2);
        AudioNode node = CreateTransparentLimiter().CreateNode(context, context.AddNode(new FunctionSource(_ => 0.5f)));
        node = CreateFade(0.05, 0.05).CreateNode(context, node);

        float[] live;
        using (
            AudioBuffer buffer = node.Process(
                AudioTestContexts.AtSample(0, clip, SampleRate, MediaTime.FromSamples(clip, SampleRate))
            )
        )
        {
            live = buffer.GetChannelData(0).ToArray();
        }

        using AudioBuffer tailBuffer = node.Flush(AudioTestContexts.AtSample(clip, lookahead, SampleRate));
        float[] tail = tailBuffer.GetChannelData(0).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(
                live[lookahead],
                Is.EqualTo(0f).Within(0.0001f),
                "the first audible sample starts the fade-in instead of jumping in mid-fade"
            );
            Assert.That(live[lookahead + 1200], Is.EqualTo(0.25f).Within(0.0005f));
            Assert.That(live[lookahead + 2400], Is.EqualTo(0.5f).Within(0.0005f));
            Assert.That(live[^1], Is.EqualTo(0.5 * (1 - 1919 / 2400.0)).Within(0.0005f));
            Assert.That(tail[0], Is.GreaterThan(0.04f), "the drained tail is not cut at the clip end");
            Assert.That(tail[0], Is.GreaterThan(tail[lookahead / 2]));
            Assert.That(tail[lookahead / 2], Is.GreaterThan(tail[^1]));
            Assert.That(tail[^1], Is.LessThan(0.001f), "the tail finishes the fade-out at silence");
        });
    }

    [Test]
    public void Fade_after_a_limiter_inside_a_sound_follows_the_delayed_audio()
    {
        const int lookahead = SampleRate / 100;
        WithTemporaryWave(
            SampleRate,
            SampleRate,
            i => (0.5f, 0.5f),
            source =>
            {
                float[] reference = ComposeSound(source, GroupWith(CreateTransparentLimiter()));
                float[] faded = ComposeSound(source, GroupWith(CreateTransparentLimiter(), CreateFade(0.1, 0.1)));

                Assert.Multiple(() =>
                {
                    Assert.That(
                        reference[lookahead],
                        Is.EqualTo(0.5f).Within(0.001f),
                        "the unfaded reference is audible once delayed"
                    );
                    Assert.That(
                        faded[lookahead],
                        Is.EqualTo(0f).Within(0.001f),
                        "the first audible sample starts the fade-in"
                    );
                    Assert.That(faded[lookahead + Window / 2], Is.EqualTo(0.25f).Within(0.001f));
                    Assert.That(faded[SampleRate / 2], Is.EqualTo(0.5f).Within(0.001f));
                });
            }
        );
    }

    [Test]
    public void Process_failure_after_output_allocation_disposes_the_output()
    {
        using var node = new FadeNode
        {
            FadeIn = Property.CreateExpression(MediaTime.FromSeconds(0.1)),
            FadeOut = Property.CreateExpression(MediaTime.FromSeconds(0.1)),
            Curve = Property.CreateExpression(FadeCurve.Linear),
            ClipDuration = MediaTime.FromSeconds(1),
        };
        node.AddInput(new DisposedInputNode(SampleRate, 2, 16));

        Assert.Throws<ObjectDisposedException>(() =>
            node.Process(AudioTestContexts.AtSample(0, 16, SampleRate, MediaTime.FromSeconds(1)))
        );

        Assert.That(
            node.OutputBuffersDisposedAfterFailure,
            Is.EqualTo(1),
            "The node owns a newly allocated output until Process returns it to the caller."
        );
    }

    [Test]
    public void Serialization_preserves_the_fades_and_the_curve()
    {
        var group = GroupWith(CreateFade(0.25, 0.5, FadeCurve.SCurve));

        var json = CoreSerializer.SerializeToJsonObject(group);
        var restored = (AudioEffectGroup)CoreSerializer.DeserializeFromJsonObject(json, typeof(AudioEffectGroup));
        var restoredFade = (FadeEffect)restored.Children.Single();

        Assert.Multiple(() =>
        {
            Assert.That(restoredFade.FadeIn.Value, Is.EqualTo(MediaTime.FromSeconds(0.25)));
            Assert.That(restoredFade.FadeOut.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
            Assert.That(restoredFade.Curve.Value, Is.EqualTo(FadeCurve.SCurve));
        });
    }

    // The MCP get_schema tool reads the same library registration and property metadata exercised here;
    // the schema generator suite itself runs in Beutl.AgentToolkit.Tests.
    [Test]
    public void Library_and_property_metadata_discover_FadeEffect_and_FadeCurve_cleanly()
    {
        using var library = new LibraryService();
        LibraryRegistrar.RegisterAll(library);

        SingleTypeLibraryItem fadeItem = Flatten(library.Items)
            .OfType<SingleTypeLibraryItem>()
            .Single(item => item.ImplementationType == typeof(FadeEffect));

        var effect = new FadeEffect();
        IProperty FadeProperty(string name) => effect.Properties.Single(property => property.Name == name);
        List<string> DisplayedNames(FadeCurve[] curves) =>
            curves
                .Select(curve =>
                    typeof(FadeCurve).GetField(curve.ToString())!.GetCustomAttribute<DisplayAttribute>()!.GetName()!
                )
                .ToList();

        Assert.Multiple(() =>
        {
            Assert.That(
                library.GetTypesFromFormat(KnownLibraryItemFormats.AudioEffect),
                Does.Contain(typeof(FadeEffect))
            );
            Assert.That(fadeItem.DisplayName, Is.EqualTo(AudioStrings.FadeEffect));
            Assert.That(fadeItem.Description, Is.EqualTo(AudioStrings.FadeEffect_LibraryDescription));

            Assert.That(FadeProperty(nameof(FadeEffect.FadeIn)).ValueType, Is.EqualTo(typeof(MediaTime)));
            Assert.That(FadeProperty(nameof(FadeEffect.FadeOut)).ValueType, Is.EqualTo(typeof(MediaTime)));
            Assert.That(FadeProperty(nameof(FadeEffect.Curve)).ValueType, Is.EqualTo(typeof(FadeCurve)));

            foreach (
                (string propertyName, string expectedName, string expectedDescription) in new[]
                {
                    (
                        nameof(FadeEffect.FadeIn),
                        AudioStrings.FadeEffect_FadeIn,
                        AudioStrings.FadeEffect_FadeIn_Description
                    ),
                    (
                        nameof(FadeEffect.FadeOut),
                        AudioStrings.FadeEffect_FadeOut,
                        AudioStrings.FadeEffect_FadeOut_Description
                    ),
                    (
                        nameof(FadeEffect.Curve),
                        AudioStrings.FadeEffect_Curve,
                        AudioStrings.FadeEffect_Curve_Description
                    ),
                }
            )
            {
                DisplayAttribute display = FadeProperty(propertyName)
                    .GetAttributes()!
                    .OfType<DisplayAttribute>()
                    .Single();
                Assert.That(display.GetName(), Is.EqualTo(expectedName), propertyName);
                Assert.That(display.GetDescription(), Is.EqualTo(expectedDescription), propertyName);
            }

            Assert.That(
                Enum.GetNames<FadeCurve>(),
                Is.EqualTo(
                    new[]
                    {
                        nameof(FadeCurve.Linear),
                        nameof(FadeCurve.Exponential),
                        nameof(FadeCurve.Logarithmic),
                        nameof(FadeCurve.SCurve),
                    }
                )
            );
            Assert.That(
                DisplayedNames(Enum.GetValues<FadeCurve>()),
                Is.EqualTo(
                    new[]
                    {
                        AudioStrings.FadeCurve_Linear,
                        AudioStrings.FadeCurve_Exponential,
                        AudioStrings.FadeCurve_Logarithmic,
                        AudioStrings.FadeCurve_SCurve,
                    }
                )
            );
        });

        CultureInfo previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja");
        try
        {
            Assert.That(
                DisplayedNames(Enum.GetValues<FadeCurve>()),
                Is.EqualTo(new[] { "線形", "指数", "対数", "S字カーブ" })
            );
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }

        static IEnumerable<LibraryItem> Flatten(IEnumerable<LibraryItem> items)
        {
            foreach (LibraryItem item in items)
            {
                yield return item;
                if (item is GroupLibraryItem group)
                {
                    foreach (LibraryItem child in Flatten(group.Items))
                        yield return child;
                }
            }
        }
    }

    private static float[] RunChain(
        IReadOnlyList<AudioEffect> effects,
        Func<long, float> source,
        int count,
        int clipSamples,
        int window = Window,
        bool useClipEnd = true
    )
    {
        using var context = new AudioContext(SampleRate, 2);
        AudioNode node = context.AddNode(new FunctionSource(source));
        foreach (AudioEffect effect in effects)
            node = effect.CreateNode(context, node);

        var output = new float[count];
        for (int start = 0; start < count; start += window)
        {
            int part = Math.Min(window, count - start);
            using AudioBuffer buffer = node.Process(
                AudioTestContexts.AtSample(
                    start,
                    part,
                    SampleRate,
                    useClipEnd ? MediaTime.FromSamples(clipSamples, SampleRate) : null
                )
            );
            buffer.GetChannelData(0).CopyTo(output.AsSpan(start, part));
        }

        return output;
    }

    private static float[] ComposeSound(SoundSource source, AudioEffect? effect)
    {
        var sound = new SourceSound
        {
            TimeRange = { Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)) },
            Source = { Value = source },
        };
        if (effect != null)
            sound.Effect.Value = effect;

        using var resource = sound.ToResource(
            new CompositionContext(MediaTime.Zero)
            {
                Decoders = Beutl.UnitTests.Engine.Graphics.Rendering.TestMediaHelper.CreateRegistry(),
            }
        );
        using var composer = new Composer { SampleRate = SampleRate };
        var range = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));
        var frame = new CompositionFrame(
            ImmutableArray.Create<EngineObject.Resource>(resource),
            range,
            default,
            new CompositionEligibility([sound])
        );
        using AudioBuffer? output = composer.Compose(range, frame);
        Assert.That(output, Is.Not.Null);
        return output!.GetChannelData(0).ToArray();
    }

    private sealed class FunctionSource(Func<long, float> sample) : AudioNode
    {
        public override AudioBuffer Process(AudioProcessContext context)
        {
            long start = (long)Math.Round(context.TimeRange.Start.ToSeconds() * context.SampleRate);
            int count = context.GetSampleCount();
            var buffer = new AudioBuffer(context.SampleRate, 2, count);
            for (int channel = 0; channel < 2; channel++)
            {
                Span<float> data = buffer.GetChannelData(channel);
                for (int i = 0; i < count; i++)
                    data[i] = sample(start + i);
            }

            return RecordProcessedOutput(buffer);
        }
    }

    private sealed class DisposedInputNode(int sampleRate, int channels, int count) : AudioNode
    {
        public override AudioBuffer Process(AudioProcessContext context)
        {
            var buffer = new AudioBuffer(sampleRate, channels, count);
            buffer.Dispose();
            return buffer;
        }
    }
}
