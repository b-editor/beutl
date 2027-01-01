using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Audio;
using Beutl.UnitTests.Engine.Graphics;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;
using static Beutl.UnitTests.TestInfrastructure.TrimTestMedia;

namespace Beutl.UnitTests.Editor.Services;

// A Time Stretch effect takes more or less of the file than the sound's own speed says, which an edit has to count in (#6843).
[TestFixture]
public sealed class StretchedSoundEditTests
{
    private const int Rate = 8000;
    private const double FileSeconds = 16;
    private const float Level = 0.25f;

    private readonly DecoderRegistry _decoders = TestMediaHelper.CreateRegistry();
    private SceneHistoryHarness _harness = null!;
    private ElementStructureService _service = null!;

    [SetUp]
    public void SetUp()
    {
        _harness = new SceneHistoryHarness("beutl_stretched_sound", start: MediaTime.Zero, duration: Seconds(60));
        // Sounds and effects follow the range of their element only below a root.
        var project = new Project();
        new TestHierarchicalRoot().HierarchicalChildren.Add(project);
        project.Items.Add(_harness.Scene);
        _service = new ElementStructureService(_harness.History, new Beutl.Configuration.EditorConfig(), decoders: _decoders);
    }

    [TearDown]
    public void TearDown() => _harness.Dispose();

    // The left channel gets louder evenly, which tells the place in the file. The right one stays at a level, which tells the gain.
    private static void WithSound(Action<SoundSource> body)
        => AudioTestWaves.WithTemporaryWave(Rate, (int)(Rate * FileSeconds), i => (i / (float)(Rate * FileSeconds), Level), body);

    private static SourceSound Sound(SoundSource source, params AudioEffect[] effects)
    {
        var group = new AudioEffectGroup();
        foreach (AudioEffect effect in effects) group.Children.Add(effect);
        return new SourceSound { Source = { Value = source }, OffsetPosition = { Value = Seconds(1) }, Effect = { Value = group } };
    }

    private static TimeStretchEffect Stretch(float speed) => new() { Speed = { Value = speed } };

    private static TimeStretchEffect Stretch(KeyFrameAnimation<float> speed)
    {
        var effect = new TimeStretchEffect();
        effect.Speed.SetKeyFrameAnimation(speed);
        return effect;
    }

    private static DelayEffect Volume(KeyFrameAnimation<float> level)
    {
        var effect = new DelayEffect { WetMix = { Value = 0 }, Feedback = { Value = 0 } };
        effect.DryMix.SetKeyFrameAnimation(level);
        return effect;
    }

    private static KeyFrameAnimation<float> Keys(float from, float to, double start = 0, double end = 4, bool useGlobalClock = false)
    {
        var animation = new KeyFrameAnimation<float> { UseGlobalClock = { Value = useGlobalClock } };
        foreach ((double time, float value) in new[] { (start, from), (end, to) })
        {
            animation.KeyFrames.Add(new KeyFrame<float>
            {
                KeyTime = { Value = Seconds(time) },
                Value = { Value = value },
                Easing = { Value = new LinearEasing() },
            });
        }
        return animation;
    }

    private Element AddElement(params EngineObject[] objects)
    {
        Element element = _harness.AddElement(Seconds(5), Seconds(4));
        foreach (EngineObject obj in objects) element.AddObject(obj);
        _harness.History.Commit("Setup");
        return element;
    }

    private Element Back() => _harness.Scene.Children.MaxBy(element => element.Start.Value)!;

    // The place in the file and the gain that are heard each 50 ms from 5 s on, as the scene plays through.
    private (double Position, double Gain)[] Play(double seconds = 4)
    {
        using var composer = new SceneComposer(
            _harness.Scene, new SceneRenderServices(TestFonts.Manager, _decoders), disableResourceShare: true, forceOriginalSource: true)
        {
            SampleRate = Rate,
        };
        var heard = new List<(double, double)>();
        for (int i = 0; i < seconds * 20; i++)
        {
            using var buffer = composer.Compose(new TimeRange(Seconds(5 + (i / 20d)), Seconds(0.05)))!;
            float left = buffer.GetChannelData(0)[Rate / 40];
            float right = buffer.GetChannelData(1)[Rate / 40];
            heard.Add((right == 0 ? 0 : left / right * Level * FileSeconds, right / Level));
        }
        return [.. heard];
    }

    private static void AssertSounds((double Position, double Gain)[] actual, (double Position, double Gain)[] expected)
    {
        Assert.Multiple(() =>
        {
            Assert.That(expected.Select(item => item.Gain), Has.All.GreaterThan(0.01));
            // The effect follows a speed that changes to within the 20 ms that it reads at a time.
            Assert.That(actual.Select(item => item.Position), Is.EqualTo(expected.Select(item => item.Position)).Within(0.05));
            Assert.That(actual.Select(item => item.Gain), Is.EqualTo(expected.Select(item => item.Gain)).Within(0.01));
        });
    }

    private static EngineObject[] Create(string kind, SoundSource source)
    {
        SourceSound sound;
        switch (kind)
        {
            case "faster":
                return [Sound(source, Stretch(150))];
            case "slower":
                return [Sound(source, Stretch(50))];
            case "with a speed of its own":
                sound = Sound(source, Stretch(150));
                sound.Speed.Value = 200;
                return [sound];
            case "keyed":
                return [Sound(source, Stretch(Keys(50, 200)))];
            case "keyed past its limits":
                return [Sound(source, Stretch(Keys(0, 300)))];
            case "keyed on the scene":
                return [Sound(source, Stretch(Keys(50, 200, 5, 9, useGlobalClock: true)))];
            case "keyed speed before it":
                sound = Sound(source, Stretch(150));
                sound.Speed.SetKeyFrameAnimation(Keys(50, 150, 1, 5));
                return [sound];
            case "keyed gain before it":
                sound = Sound(source, Stretch(150));
                sound.Gain.SetKeyFrameAnimation(Keys(20, 100, 1, 5));
                return [sound];
            case "keyed effects around it":
                return [Sound(source, Volume(Keys(20, 100, 1, 5)), Stretch(150), Volume(Keys(100, 50)))];
            case "two and one that is off":
                TimeStretchEffect off = Stretch(300);
                off.IsEnabled.Value = false;
                return
                [
                    Sound(source, Volume(Keys(20, 100, 1, 5)), Stretch(Keys(50, 150, 1, 3)), off,
                        new AudioEffectGroup { Children = { Volume(Keys(100, 40, 1, 3)), Stretch(80) } }, Volume(Keys(40, 100))),
                ];
            case "an expression":
                var effect = new TimeStretchEffect();
                effect.Speed.Expression = new StringExpression<float>("75f * 2");
                return [Sound(source, effect)];
            case "of a faster group":
                sound = Sound(source, Volume(Keys(20, 100, 1, 6)));
                return [new SoundGroup { Children = { new SoundGroup { Children = { sound }, Effect = { Value = Stretch(125) } } }, Effect = { Value = Stretch(120) } }];
            case "of a group":
                sound = Sound(source, Volume(Keys(20, 100, 1, 3)));
                sound.Speed.Value = 150;
                var group = new SoundGroup { Children = { sound }, Effect = { Value = Stretch(75) } };
                group.Gain.SetKeyFrameAnimation(Keys(50, 100, 1, 3));
                return [group];
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    [Test]
    public void A_cut_does_not_change_what_is_heard(
        [Values("faster", "slower", "with a speed of its own", "keyed", "keyed past its limits", "keyed on the scene", "keyed speed before it",
            "keyed gain before it", "keyed effects around it", "two and one that is off", "an expression", "of a group", "of a faster group")] string kind)
        => WithSound(source =>
        {
            Element element = AddElement(Create(kind, source));
            var uncut = Play();

            _service.Split(_harness.Scene, [element], Seconds(6.35));
            AssertSounds(Play(), uncut);
            _service.Split(_harness.Scene, [Back()], Seconds(7.7));
            AssertSounds(Play(), uncut);
        });

    [Test]
    public void A_cut_is_undone_and_redone()
        => WithSound(source =>
        {
            SourceSound sound = Sound(source, Volume(Keys(20, 100, 1, 5)), Stretch(150), Volume(Keys(100, 50)));
            Element element = AddElement(sound);
            var uncut = Play();
            MediaTime offset = sound.OffsetPosition.Value;

            _service.Split(_harness.Scene, [element], Seconds(6.35));
            _harness.History.Undo();
            Assert.That((_harness.Scene.Children.Count, sound.OffsetPosition.Value), Is.EqualTo((1, offset)));
            AssertSounds(Play(), uncut);
            _harness.History.Redo();
            Assert.That(_harness.Scene.Children, Has.Count.EqualTo(2));
            AssertSounds(Play(), uncut);
        });

    // A group that plays faster needs more of its sounds than the element lasts, and a fade at their end is where the group ends (#6850).
    [TestCase(150f)]
    [TestCase(75f)]
    public void A_group_plays_its_sounds_to_its_end_at_any_speed(float speed)
        => WithSound(source =>
        {
            SourceSound sound = Sound(source);
            AddElement(new SoundGroup { Children = { sound }, Effect = { Value = Stretch(speed) } });
            var heard = Play();
            sound.Effect.Value = new FadeEffect { FadeOut = { Value = Seconds(1) } };
            var fading = Play();

            Assert.Multiple(() =>
            {
                Assert.That(heard.Select(item => item.Position), Is.EqualTo(Enumerable.Range(0, 80).Select(i => 1 + ((i + 0.5) / 20 * speed / 100))).Within(0.03));
                Assert.That(heard.Select(item => item.Gain), Has.All.EqualTo(1).Within(0.01));
                Assert.That(fading[^2].Gain, Is.EqualTo(0.1).Within(0.1), "It has gone out at the end,");
                Assert.That(fading[(int)(80 - (20 / (speed / 100)) - 4)].Gain, Is.EqualTo(1).Within(0.01), "and not before.");
            });
        });

    [TestCase("faster")]
    [TestCase("with a speed of its own")]
    [TestCase("keyed")]
    public void Taking_out_silence_leaves_the_rest_as_it_was(string kind)
        => WithSound(source =>
        {
            Element element = AddElement(Create(kind, source));
            var uncut = Play();

            new SilenceSplitService(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders).Apply(
                _harness.Scene, element, [new TimeRange(Seconds(6), Seconds(0.5)), new TimeRange(Seconds(7), Seconds(1))], SilenceSplitMode.SplitOnly, false);

            Assert.That(_harness.Scene.Children, Has.Count.EqualTo(5));
            AssertSounds(Play(), uncut);
        });

    // Where the start of an element moves over its sound, the rest stays as it is. Keys count from the new start, as for any other property.
    [TestCase("faster", 1.5)]
    [TestCase("slower", 0.5)]
    [TestCase("with a speed of its own", 3)]
    [TestCase("an expression", 0)]
    public void A_roll_leaves_what_is_heard_after_it_as_it_was(string kind, double speed)
        => WithSound(source =>
        {
            Element before = _harness.AddElement(Seconds(2), Seconds(3));
            EngineObject[] objects = Create(kind, source);
            Element element = AddElement(objects);
            var uncut = Play();

            bool rolled = Resize().Roll(_harness.Scene, [new ElementTrimPair(before, element)], Seconds(1));

            // An expression can give another speed at any time, so what it has played cannot be told for good.
            Assert.That(rolled, Is.EqualTo(speed > 0));
            if (!rolled) return;
            Assert.That(((SourceSound)objects[0]).OffsetPosition.Value.ToSeconds(), Is.EqualTo(1 + speed).Within(1e-6));
            AssertSounds(Play()[20..], uncut[20..]);
        });

    [TestCase("faster", 1.5)]
    [TestCase("slower", 0.5)]
    [TestCase("with a speed of its own", 3)]
    [TestCase("keyed", 0.6875)]
    public void A_slip_moves_the_sound_by_what_it_plays_in_that_time(string kind, double seconds)
        => WithSound(source =>
        {
            EngineObject[] objects = Create(kind, source);
            Element element = AddElement(objects);

            Assert.That(new ElementSlipService(_harness.History, _decoders).Slip(_harness.Scene, [element], Seconds(1)));

            Assert.That(((SourceSound)objects[0]).OffsetPosition.Value.ToSeconds(), Is.EqualTo(1 + seconds).Within(1e-6));
        });

    // 15 of the 16 seconds are after the offset.
    [TestCase("faster", 10)]
    [TestCase("slower", 30)]
    [TestCase("with a speed of its own", 5)]
    [TestCase("of a faster group", 10)]
    public void An_element_is_no_longer_than_its_sound_lasts(string kind, double seconds)
        => WithSound(source =>
        {
            Element element = AddElement(Create(kind, source));

            Assert.That(SlippableMedia.GetOriginalDuration(element, _decoders)!.Value.ToSeconds(), Is.EqualTo(seconds).Within(0.001));
            Resize().Resize(_harness.Scene, [new ElementResizeRequest(element, element.Start.Value, Seconds(40), 0)]);
            Assert.That(element.Length.Value.ToSeconds(), Is.EqualTo(seconds).Within(0.001));
        });

    private ElementResizeService Resize() => new(_harness.History, new Beutl.Configuration.EditorConfig(), _decoders);
}
