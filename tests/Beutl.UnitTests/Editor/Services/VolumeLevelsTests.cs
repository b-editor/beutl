using Beutl.Animation;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

// Elements that are brought to one loudness, with files that are read as in the app.
[TestFixture]
public sealed class VolumeLevelsTests
{
    private string _folder = null!;
    private DecoderRegistry _decoders = null!;
    private SceneHistoryHarness _scene = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Directory.CreateTempSubdirectory("beutl-volume-levels-").FullName;
        _decoders = TestMediaHelper.CreateRegistry();
        _scene = new SceneHistoryHarness("volume-levels");
    }

    [TearDown]
    public void TearDown()
    {
        _scene.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Test]
    public async Task The_cuts_of_a_recording_get_one_change_and_keep_their_differences()
    {
        Element a = Add("a.wav", 0.3, start: 0), quietB = Add("b.wav", 0.05, start: 4, offset: 0), loudB = Add("b.wav", 0.1, start: 8, offset: 0);
        ((Sound)loudB.Objects[0]).Gain.Value = 200;
        using VolumeLevels levels = Open(a, quietB, loudB);

        VolumeResult result = (await LevelAsync(levels, a))!;

        Assert.That(result.Changes.Keys, Is.EquivalentTo(new[] { quietB, loudB }));
        Assert.That(result.Changes[quietB], Is.EqualTo(result.Changes[loudB]));
        await levels.MeasureAsync(null, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(levels.GetLoudness([quietB, loudB]), Is.EqualTo(levels.GetLoudness([a])!.Value).Within(0.3));
            Assert.That(levels.GetLoudness([loudB]) - levels.GetLoudness([quietB]), Is.EqualTo(20 * Math.Log10(2)).Within(0.1));
        }

        _scene.History.Undo();
        Assert.That((GainOf(quietB), GainOf(loudB)), Is.EqualTo((100f, 200f)), "one step");
    }

    // As a question from far away and its answer.
    [Test]
    public async Task Cuts_of_one_recording_alone_are_brought_to_each_other()
    {
        Element answer = Add("a.wav", 0.3, start: 0), question = Add("a.wav", 0.3, start: 4), shout = Add("a.wav", 0.3, start: 8);
        ((Sound)question.Objects[0]).Gain.Value = 10;
        // Far above 0 dB, where the mix would cut it off.
        ((Sound)shout.Objects[0]).Gain.Value = 1500;
        using VolumeLevels levels = Open(answer, question, shout);

        VolumeResult result = (await LevelAsync(levels, answer))!;

        Assert.That(result.Changes.Keys, Is.EquivalentTo(new[] { question, shout }));
        Assert.That(GainOf(question), Is.EqualTo(100).Within(1));
        Assert.That(GainOf(shout), Is.EqualTo(100).Within(1));
    }

    [Test]
    public async Task What_gets_above_0_dB_gets_a_limiter()
    {
        Element a = Add("a.wav", 0.3, start: 0), knock = Add("b.wav", 0.1, start: 4, knock: 0.9), plain = Add("c.wav", 0.1, start: 8);
        using VolumeLevels levels = Open(a, knock, plain);

        VolumeResult result = (await LevelAsync(levels, VolumeTarget.Average with { Lufs = -14 }))!;

        Assert.That(result.Limited, Is.EqualTo(1));
        var effects = (AudioEffectGroup)((Sound)knock.Objects[0]).Effect.Value!;
        Assert.That(effects.Children.Single(), Is.TypeOf<LimiterEffect>());
        Assert.That(((AudioEffectGroup)((Sound)plain.Objects[0]).Effect.Value!).Children, Is.Empty);
        // The knock hardly counts as voice. It would take 3.4 dB from the change otherwise.
        Assert.That(result.Changes[knock], Is.EqualTo(result.Changes[plain]).Within(1.3));
        await levels.MeasureAsync(null, CancellationToken.None);
        Assert.That(levels.GetPeakDb(new VolumeChange(new VolumeGroup(null, [knock]), null, 0)), Is.LessThan(0));
    }

    [Test]
    public async Task A_compressor_gets_what_it_takes_to_reach_the_target()
    {
        Element a = Add("a.wav", 0.3, start: 0), b = Add("b.wav", 0.1, start: 4);
        ((AudioEffectGroup)((Sound)b.Objects[0]).Effect.Value!).Children.Add(
            new CompressorEffect { Threshold = { Value = -18 }, Ratio = { Value = 3 } });
        using VolumeLevels levels = Open(a, b);
        await levels.MeasureAsync(null, CancellationToken.None);
        double difference = levels.GetLoudness([a])!.Value - levels.GetLoudness([b])!.Value;

        VolumeResult result = (await LevelAsync(levels, a))!;

        Assert.That(result.Changes[b], Is.GreaterThan(difference + 1.5));
        await levels.MeasureAsync(null, CancellationToken.None);
        Assert.That(levels.GetLoudness([b]), Is.EqualTo(levels.GetLoudness([a])!.Value).Within(0.5));
    }

    [Test]
    public async Task A_sound_in_a_group_gets_the_change_once()
    {
        Element a = Add("a.wav", 0.3, start: 0), b = Add("b.wav", 0.1, start: 4);
        b.Objects.Add(new SoundGroup());
        _scene.History.Commit("Setup");
        using VolumeLevels levels = Open(a, b);

        await LevelAsync(levels, a);

        await levels.MeasureAsync(null, CancellationToken.None);
        Assert.That(levels.GetLoudness([b]), Is.EqualTo(levels.GetLoudness([a])!.Value).Within(0.3));
    }

    [Test]
    public async Task One_that_is_deleted_while_its_effects_are_tried_stays_as_it_was()
    {
        Element a = Add("a.wav", 0.3, start: 0), b = Add("b.wav", 0.1, start: 4), c = Add("c.wav", 0.1, start: 8);
        foreach (Element element in new[] { b, c })
            ((AudioEffectGroup)((Sound)element.Objects[0]).Effect.Value!).Children.Add(new CompressorEffect());
        using VolumeLevels levels = Open(a, b, c);
        // The first half is what is measured before. The effects of b are tried first.
        var progress = new OnProgress(value =>
        {
            if (value > 0.5) _scene.Scene.Children.Remove(c);
        });

        VolumeResult result = (await levels.LevelAsync(
            VolumeLevels.Group([a, b, c]), new VolumeTarget(Lufs: -14), _scene.History, progress, CancellationToken.None))!;

        Assert.That((result.Changes.ContainsKey(b), result.Changes.ContainsKey(c), GainOf(c)), Is.EqualTo((true, false, 100f)));
    }

    [Test]
    public async Task Keyframes_keep_their_shape_and_what_cannot_change_is_counted()
    {
        Element a = Add("a.wav", 0.3, start: 0), animated = Add("b.wav", 0.1, start: 4), locked = Add("c.wav", 0.1, start: 8);
        Element silent = Add("d.wav", 0, start: 12), blip = Add("e.wav", 0.1, start: 16, length: 0.3);
        ((Sound)animated.Objects[0]).Gain.Expression = new KeyFrameAnimation<float>
        {
            KeyFrames =
            {
                new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 50 } },
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(3) }, Value = { Value = 100 } },
            },
        };
        locked.IsLocked.Value = true;
        _scene.History.Commit("Setup");
        using VolumeLevels levels = Open(a, animated, locked, silent, blip);

        VolumeResult result = (await LevelAsync(levels, a))!;

        Assert.That((result.Changes.Keys.Single(), result.Skipped), Is.EqualTo((animated, 3)));
        float[] values = [.. ((IKeyFrameAnimation)((Sound)animated.Objects[0]).Gain.GetKeyFrameAnimation()!).KeyFrames
            .Cast<KeyFrame<float>>().Select(keyFrame => keyFrame.Value.Value)];
        Assert.That(values[0], Is.GreaterThan(100));
        Assert.That(values[1] / values[0], Is.EqualTo(2).Within(0.001));
        Assert.That(await LevelAsync(levels, silent), Is.Null, "nothing to compare with");
    }

    [Test]
    public async Task Only_an_edit_that_can_be_heard_is_measured_again()
    {
        Element a = Add("a.wav", 0.3, start: 0), b = Add("b.wav", 0.1, start: 4);
        using VolumeLevels levels = Open(a, b);
        await levels.MeasureAsync(null, CancellationToken.None);

        b.Start.Value = MediaTime.FromSeconds(6);
        b.ZIndex.Value = 3;
        Assert.That(levels.IsMeasured, Is.True);

        ((Sound)b.Objects[0]).Gain.Value = 50;
        Assert.That(levels.IsMeasured, Is.False);

        // Such keyframes give another volume at another time.
        ((Sound)b.Objects[0]).Gain.Expression = new KeyFrameAnimation<float> { UseGlobalClock = { Value = true } };
        await levels.MeasureAsync(null, CancellationToken.None);
        b.Start.Value = MediaTime.FromSeconds(8);
        Assert.That(levels.IsMeasured, Is.False);
        _scene.Scene.Children.Remove(b);
        Assert.That(levels.IsMeasured, Is.True, "one that is gone is not missed");
    }

    private VolumeLevels Open(params Element[] elements) => new(_scene.Scene, elements, TestFonts.Manager, _decoders);

    private Task<VolumeResult?> LevelAsync(VolumeLevels levels, Element reference)
        => LevelAsync(levels, new VolumeTarget(VolumeLevels.Group(levels.Elements).First(group => group.Elements.Contains(reference))));

    private Task<VolumeResult?> LevelAsync(VolumeLevels levels, VolumeTarget target)
        => levels.LevelAsync(VolumeLevels.Group(levels.Elements), target, _scene.History, null, CancellationToken.None);

    private sealed class OnProgress(Action<double> action) : IProgress<double>
    {
        public void Report(double value) => action(value);
    }

    private static float GainOf(Element element) => ((Sound)element.Objects[0]).Gain.Value;

    // A tone that swells as speech does, for 3 seconds. A knock is a click of 20 ms in the middle.
    private Element Add(string name, double level, double start, double offset = 0, double length = 3, double knock = 0)
    {
        string file = Path.Combine(_folder, name);
        if (!File.Exists(file)) Write(file, level, knock);
        Element element = _scene.AddElement(MediaTime.FromSeconds(start), MediaTime.FromSeconds(length));
        element.Objects.Add(new SourceSound
        {
            Source = { Value = SoundSource.Open(file) },
            OffsetPosition = { Value = MediaTime.FromSeconds(offset) },
        });
        _scene.History.Commit("Setup");
        return element;
    }

    private static void Write(string path, double level, double knock)
    {
        const int Rate = 44100, Samples = Rate * 3;
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + (Samples * 2));
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(Rate);
        writer.Write(Rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(Samples * 2);
        for (int i = 0; i < Samples; i++)
        {
            double at = (double)i / Rate;
            double sample = level * (0.35 + (0.65 * Math.Pow(Math.Sin(Math.PI * at * 2.3), 2))) * Math.Sin(2 * Math.PI * 330 * at);
            if (at is >= 1.5 and < 1.52) sample += knock * Math.Sin(2 * Math.PI * 180 * at);
            writer.Write((short)(short.MaxValue * Math.Clamp(sample, -1, 1)));
        }
    }
}
