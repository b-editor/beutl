using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Audio.VoiceIsolation;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Audio;

namespace Beutl.UnitTests.Editor;

// What an export waits for before it mixes voices that are isolated.
[TestFixture]
public class VoiceIsolationPreparationTests
{
    private static readonly TimeRange s_range = new(MediaTime.Zero, MediaTime.FromSeconds(10));

    [Test]
    public void Only_elements_that_play_isolated_voices_in_the_range_need_the_model()
    {
        Element voice = CreateElement(0, NoiseReductionKeep.VoiceOnly);
        Element others = CreateElement(1, NoiseReductionKeep.OtherSounds);
        Element later = CreateElement(12, NoiseReductionKeep.VoiceOnly);
        Element off = CreateElement(2, NoiseReductionKeep.VoiceOnly);
        off.IsEnabled.Value = false;
        Element without = CreateElement(3, NoiseReductionKeep.VoiceOnly);
        ((AudioEffectGroup)((SourceSound)without.Objects[0]).Effect.Value!).Children[0].IsEnabled.Value = false;
        var scene = new Scene();
        foreach (Element element in new[] { voice, others, later, off, without })
            scene.Children.Add(element);

        Assert.That(VoiceIsolationPreparation.FindElements(scene, s_range), Is.EqualTo(new[] { voice }));
    }

    [Test]
    public async Task An_export_asks_for_the_model_when_it_needs_it_and_says_whether_it_has_come()
    {
        var voices = new TestVoiceIsolation { IsInstalled = false };
        var decoders = new DecoderRegistry(new ExtensionConfig()) { VoiceIsolation = voices };
        var scene = new Scene();
        scene.Children.Add(CreateElement(0, NoiseReductionKeep.OtherSounds));

        bool isUnneeded = await VoiceIsolationPreparation.PrepareAsync(scene, s_range, decoders, null, CancellationToken.None);
        scene.Children.Add(CreateElement(0, NoiseReductionKeep.VoiceOnly));
        bool isMissing = await VoiceIsolationPreparation.PrepareAsync(scene, s_range, decoders, null, CancellationToken.None);
        bool isThere = await VoiceIsolationPreparation.PrepareAsync(scene, s_range, decoders, null, CancellationToken.None);

        Assert.That((isUnneeded, isMissing, isThere, voices.Prepared), Is.EqualTo((false, true, false, 2)));
    }

    [Test]
    public async Task An_export_does_not_start_with_a_model_that_is_there_but_cannot_be_loaded()
    {
        var decoders = new DecoderRegistry(new ExtensionConfig()) { VoiceIsolation = new TestVoiceIsolation { CanLoad = false } };
        var scene = new Scene();
        scene.Children.Add(CreateElement(0, NoiseReductionKeep.VoiceOnly));

        await Assert.ThrowsAsync<VoiceIsolationException>(
            () => VoiceIsolationPreparation.PrepareAsync(scene, s_range, decoders, null, CancellationToken.None));
    }

    private static Element CreateElement(double start, NoiseReductionKeep keep)
    {
        var sound = new SourceSound();
        ((AudioEffectGroup)sound.Effect.Value!).Children.Add(new NoiseReductionEffect { Keep = { Value = keep } });
        return new Element
        {
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(1) },
            Objects = { sound },
        };
    }
}
