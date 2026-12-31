using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Audio.Graph;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Audio;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.ProjectSystem;

// What a placed sound gives to the inputs of its scene.
[TestFixture]
public class SceneSoundInputValueTests
{
    private const int Rate = 48000;

    [Test]
    public void Each_placement_plays_its_own_values_and_the_scene_keeps_its_own()
    {
        WithTone(0.5f, loud => WithTone(0.25f, quiet =>
        {
            (Scene inner, SourceSound holder, SceneInput volume) = SceneWithVolume(loud);
            var file = new SourceSound { Source = { Value = loud } };
            SceneInput music = AddInput(inner, file, nameof(SourceSound.Source));
            ((SourceSound)inner.Children[0].Objects[0]).Source.Expression = Link<SoundSource?>(file, nameof(SourceSound.Source));
            Scene outer = NewScene();
            AddPlacement(outer, inner, start: 0, length: 1);
            AddPlacement(outer, inner, start: 1, length: 1, Value(volume, new SourceSound { Gain = { Value = 50 } }, nameof(Sound.Gain)));
            AddPlacement(outer, inner, start: 2, length: 1, Value(music, new SourceSound { Source = { Value = quiet } }, nameof(SourceSound.Source)));

            using SceneComposer composer = CreateComposer(outer);
            Assert.Multiple(() =>
            {
                Assert.That(LevelAt(composer, 0.5), Is.EqualTo(0.5f).Within(1e-3), "The scene's own values.");
                Assert.That(LevelAt(composer, 1.5), Is.EqualTo(0.25f).Within(1e-3), "Half the volume.");
                Assert.That(LevelAt(composer, 2.5), Is.EqualTo(0.25f).Within(1e-3), "Another file.");
                Assert.That(holder.Gain.Value, Is.EqualTo(100));
            });
        }));
    }

    // At local time t the volume is 10 * t percent, whatever moment of the scene plays then.
    [TestCase("normal")]
    [TestCase("double")]
    [TestCase("keyframes")]
    [TestCase("expression")]
    public void Keyframes_count_from_the_start_of_the_placed_element_at_any_speed(string speed)
    {
        WithTone(0.5f, source =>
        {
            (Scene inner, _, SceneInput volume) = SceneWithVolume(source);
            inner.Start.Value = Seconds(3);
            var holder = new SourceSound();
            holder.Gain.SetKeyFrameAnimation(Movement((0, 0), (10, 100)));
            Scene outer = NewScene();
            SceneSound sound = AddPlacement(outer, inner, start: 2, length: 8, Value(volume, holder, nameof(Sound.Gain)));
            sound.OffsetPosition.Value = Seconds(1);
            switch (speed)
            {
                case "double":
                    sound.Speed.Value = 200;
                    break;
                case "keyframes":
                    sound.Speed.SetKeyFrameAnimation(Movement((0, 50), (4, 250)));
                    break;
                case "expression":
                    sound.Speed.Expression = Expression.Create<float>("150");
                    break;
            }

            using SceneComposer composer = CreateComposer(outer);
            Assert.Multiple(() =>
            {
                foreach (double local in new[] { 1d, 3d, 6d })
                    Assert.That(LevelAt(composer, 2 + local), Is.EqualTo(0.05f * local).Within(2e-3), $"Local time {local} s.");
            });
        });
    }

    [Test]
    public void A_placement_in_a_placed_scene_passes_on_what_the_outer_one_gives()
    {
        WithTone(0.5f, source =>
        {
            (Scene inner, _, SceneInput innerVolume) = SceneWithVolume(source);
            Scene middle = NewScene();
            var middleHolder = new SourceSound();
            SceneInput middleVolume = AddInput(middle, middleHolder, nameof(Sound.Gain));
            var passedOn = new SourceSound { Gain = { Expression = Link<float>(middleHolder, nameof(Sound.Gain)) } };
            AddPlacement(middle, inner, start: 1, length: 10, Value(innerVolume, passedOn, nameof(Sound.Gain)));
            var holder = new SourceSound();
            holder.Gain.SetKeyFrameAnimation(Movement((0, 0), (10, 100)));
            Scene outer = NewScene();
            AddPlacement(outer, middle, start: 2, length: 8, Value(middleVolume, holder, nameof(Sound.Gain)));

            using SceneComposer composer = CreateComposer(outer);
            Assert.That(LevelAt(composer, 6), Is.EqualTo(0.2f).Within(2e-3), "4 s after the start of the outer element.");
        });
    }

    // A limiter reads ahead, so a part of the next block is there before the edit.
    [Test]
    public void An_edited_value_is_heard_from_the_next_block_on()
    {
        WithTone(0.5f, source =>
        {
            (Scene inner, _, SceneInput volume) = SceneWithVolume(source);
            inner.Children[0].Objects.OfType<SourceSound>().Single().Effect.Value = new LimiterEffect { Threshold = { Value = 0 } };
            var holder = new SourceSound { Gain = { Value = 50 } };
            Scene outer = NewScene();
            SceneSound sound = AddPlacement(outer, inner, start: 0, length: 10, Value(volume, holder, nameof(Sound.Gain)));
            using SceneComposer composer = CreateComposer(outer);
            MediaTime end = outer.Duration.Value;

            using AudioBuffer first = composer.ComposePlayback(new TimeRange(Seconds(0), Seconds(1)), end)!;
            holder.Gain.Value = 20;
            using AudioBuffer second = composer.ComposePlayback(new TimeRange(Seconds(1), Seconds(1)), end)!;
            sound.InputValues.Clear();
            using AudioBuffer third = composer.ComposePlayback(new TimeRange(Seconds(2), Seconds(1)), end)!;

            Assert.Multiple(() =>
            {
                Assert.That(first.GetChannelData(0)[Rate / 2], Is.EqualTo(0.25f).Within(1e-3));
                Assert.That(second.GetChannelData(0)[Rate / 2], Is.EqualTo(0.1f).Within(1e-3));
                Assert.That(third.GetChannelData(0)[Rate / 2], Is.EqualTo(0.5f).Within(1e-3));
            });
        });
    }

    // The copy that the first edit starts from sounds as the scene does.
    [Test]
    public void Keyframes_of_the_scene_are_taken_at_the_times_at_which_they_play()
    {
        Scene inner = NewScene();
        inner.Start.Value = Seconds(3);
        var holder = new SourceSound();
        holder.Gain.SetKeyFrameAnimation(Movement((4, 0), (8, 100)));
        SceneInput volume = AddInput(inner, holder, nameof(Sound.Gain));
        Scene outer = NewScene();
        SceneSound sound = AddPlacement(outer, inner, start: 5, length: 10);
        sound.Speed.Value = 200;
        SceneInputValue value = Value(volume, new SourceSound(), nameof(Sound.Gain));

        SceneInputOperations.TakeSceneValue(sound, inner, volume, value, Seconds(6));

        var taken = (SourceSound)value.Holder.Value!;
        Assert.That(taken.Gain.GetKeyFrameAnimation()!.KeyFrames.Select(key => key.KeyTime.Value.ToSeconds()), Is.EqualTo(new[] { 0.5, 2.5 }));
    }

    [Test]
    public void Values_are_saved_only_when_there_are_any()
    {
        var sound = new SceneSound();
        Assert.That(CoreSerializer.SerializeToJsonObject(sound).ContainsKey(nameof(SceneSound.InputValues)), Is.False);

        var input = new SceneInput();
        sound.InputValues.Add(Value(input, new SourceSound { Gain = { Value = 40 } }, nameof(Sound.Gain)));
        JsonObject json = CoreSerializer.SerializeToJsonObject(sound);
        var restored = (SceneSound)CoreSerializer.DeserializeFromJsonObject(json, typeof(SceneSound));

        SceneInputValue value = restored.InputValues.Single();
        Assert.Multiple(() =>
        {
            Assert.That(value.InputId.Value, Is.EqualTo(input.Id.Value));
            Assert.That(((SourceSound)value.Holder.Value!).Gain.Value, Is.EqualTo(40));
        });
    }

    private static MediaTime Seconds(double value) => MediaTime.FromSeconds(value);

    private static void WithTone(float level, Action<SoundSource> test)
        => AudioTestWaves.WithTemporaryWave(Rate, 30 * Rate, _ => (level, level), test);

    private static float LevelAt(SceneComposer composer, double time)
    {
        // From a while before, as the volume and the speed are read for whole blocks.
        using AudioBuffer buffer = composer.Compose(new TimeRange(Seconds(time - 0.1), Seconds(0.2)))!;
        return buffer.GetChannelData(0)[Rate / 10];
    }

    private static SceneComposer CreateComposer(Scene scene)
        => new(scene, new SceneRenderServices(TestFonts.Manager, TestMediaHelper.CreateRegistry()), disableResourceShare: true, forceOriginalSource: true)
        {
            SampleRate = Rate
        };

    private static Scene NewScene() => new(100, 100, "scene") { Duration = { Value = Seconds(20) } };

    // A scene that plays source from its beginning, at the volume of an input.
    private static (Scene Scene, SourceSound Holder, SceneInput Input) SceneWithVolume(SoundSource source)
    {
        Scene scene = NewScene();
        var holder = new SourceSound();
        SceneInput input = AddInput(scene, holder, nameof(Sound.Gain));
        var sound = new SourceSound { Source = { Value = source }, Gain = { Expression = Link<float>(holder, nameof(Sound.Gain)) } };
        AddElement(scene, sound, start: 0, length: 30);
        return (scene, holder, input);
    }

    private static ReferenceExpression<T> Link<T>(EngineObject holder, string name) => new(holder.Id.Value, name);

    private static SceneInput AddInput(Scene scene, EngineObject holder, string property)
    {
        var input = new SceneInput();
        input.PropertyNames.Add(property);
        input.Holder.Value = holder;
        scene.Inputs.Add(input);
        return input;
    }

    private static void AddElement(Scene scene, EngineObject content, double start, double length)
    {
        var element = new Element { Start = { Value = Seconds(start) }, Length = { Value = Seconds(length) } };
        element.AddObject(content);
        scene.Children.Add(element);
    }

    private static SceneSound AddPlacement(Scene outer, Scene inner, double start, double length, params SceneInputValue[] values)
    {
        var sound = new SceneSound { ReferencedScene = { Expression = SceneReferenceTestHelper.Create(outer, inner) } };
        AddElement(outer, sound, start, length);
        foreach (SceneInputValue value in values)
            sound.InputValues.Add(value);
        return sound;
    }

    private static SceneInputValue Value(SceneInput input, EngineObject holder, string property)
    {
        var value = new SceneInputValue { InputId = { Value = input.Id.Value } };
        value.PropertyNames.Add(property);
        value.Holder.Value = holder;
        return value;
    }

    private static KeyFrameAnimation<float> Movement(params (double Time, float Value)[] keys)
    {
        var animation = new KeyFrameAnimation<float>();
        foreach ((double time, float value) in keys)
        {
            animation.KeyFrames.Add(new KeyFrame<float>
            {
                KeyTime = { Value = Seconds(time) },
                Value = { Value = value },
                Easing = { Value = new LinearEasing() }
            });
        }

        return animation;
    }
}
