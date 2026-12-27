using Beutl.Animation;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Audio;
using Beutl.UnitTests.Engine.Graphics.Rendering;

namespace Beutl.UnitTests.Editor;

public class ObjectTemplateTimingTests
{
    [Test]
    public void WaveformSource_PlaysAtDestinationTime()
    {
        const int rate = 44100;
        AudioTestWaves.WithTemporaryWave(rate, rate, _ => (0.25f, 0.25f), source =>
        {
            var sound = new SourceSound { Source = { Value = source } };
            Place(20, 4, 8).Objects.Add(sound);
            var item = ObjectTemplateItem.CreateFromInstance(sound, "sound");
            var copy = (SourceSound)item.CreateInstance()!;
            var parent = Place(5, 4, 3);
            Attach(parent);
            Nest(parent, copy);

            var range = new TimeRange(MediaTime.FromSeconds(5.5), MediaTime.FromSamples(128, rate));
            var context = new CompositionContext(range.Start) { Decoders = TestMediaHelper.CreateRegistry() };
            using var resource = copy.ToResource(context);
            using var composer = new Composer { SampleRate = rate };
            var frame = new CompositionFrame([resource], copy.TimeRange.Value, default, new CompositionEligibility([copy]));
            using var output = composer.Compose(range, frame);
            Assert.That(output, Is.Not.Null);
            Assert.That(output!.GetChannelData(0)[0], Is.EqualTo(0.25f));
        });
    }

    [TestCase(true, 20, 5)]
    [TestCase(false, 20, 5)]
    [TestCase(true, 0, 12)]
    [TestCase(false, 0, 12)]
    public void NestedInstance_FollowsDestinationLikeFreshObject(bool sound, int origin, int destination)
    {
        EngineObject Create() => sound ? new SourceSound() : AnimatedShape();

        var source = Place(origin, 4, 8);
        var original = Create();
        source.Objects.Add(original);
        var item = ObjectTemplateItem.CreateFromInstance(original, "template");
        string saved = item.Json.ToJsonString();

        foreach (int start in new[] { destination, destination + 2 })
        {
            var actual = (EngineObject)item.CreateInstance()!;
            var fresh = Create();
            var parent = Place(start, 4, 3);
            Attach(parent);
            Nest(parent, actual);
            Nest(parent, fresh);
            Check();
            parent.Start.Value = MediaTime.FromSeconds(start + 7);
            parent.Length.Value = MediaTime.FromSeconds(2);
            parent.ZIndex.Value = 1;
            Check();

            void Check()
            {
                Assert.That(fresh.TimeRange.Value, Is.EqualTo(parent.Range));
                Assert.That(fresh.ZIndex.Value, Is.EqualTo(parent.ZIndex.Value));
                foreach (double offset in new[] { -0.5, 0, 0.5, parent.Length.Value.ToSeconds() })
                {
                    var time = parent.Start.Value + MediaTime.FromSeconds(offset);
                    string at = $"start {parent.Start.Value}, offset {offset}";
                    Assert.That(actual.TimeRange.Value.Contains(time), Is.EqualTo(fresh.TimeRange.Value.Contains(time)), at);
                    if (actual is RectShape shape)
                        Assert.That(Width(shape, time), Is.EqualTo(Width((RectShape)fresh, time)), at);
                }

                Assert.That(actual.TimeRange.Value, Is.EqualTo(fresh.TimeRange.Value));
                Assert.That(actual.ZIndex.Value, Is.EqualTo(fresh.ZIndex.Value));
                Assert.That(actual.IsTimeAnchor.Value, Is.False);
            }
        }

        var direct = (EngineObject)item.CreateInstance()!;
        var target = Place(destination, 3, 6);
        target.Objects.Add(direct);
        Assert.That(direct.IsTimeAnchor.Value, Is.True);
        Assert.That(direct.TimeRange.Value, Is.EqualTo(target.Range));
        Assert.That(direct.ZIndex.Value, Is.EqualTo(target.ZIndex.Value));
        Assert.That(item.Json.ToJsonString(), Is.EqualTo(saved));
    }

    [Test]
    public void CreateInstance_ResetsOnlyRootPlacement()
    {
        var group = new DrawableGroup();
        Place(20, 4, 8).Objects.Add(group);
        var child = new RectShape
        {
            IsTimeAnchor = { Value = true },
            TimeRange = { Value = new TimeRange(MediaTime.FromSeconds(2), MediaTime.FromSeconds(3)) },
            ZIndex = { Value = 7 }
        };
        group.Children.Add(child);
        var item = ObjectTemplateItem.CreateFromInstance(group, "group");
        var copy = (DrawableGroup)item.CreateInstance()!;
        var fresh = new DrawableGroup();
        Assert.That(copy.TimeRange.Value, Is.EqualTo(fresh.TimeRange.Value));
        Assert.That(copy.ZIndex.Value, Is.EqualTo(fresh.ZIndex.Value));
        Assert.That(copy.IsTimeAnchor.Value, Is.False);
        var parent = Place(5, 4, 1);
        Attach(parent);
        Nest(parent, copy);
        var nested = copy.Children.Single();
        Assert.That(nested.IsTimeAnchor.Value, Is.True);
        Assert.That(nested.TimeRange.Value, Is.EqualTo(child.TimeRange.Value));
        Assert.That(nested.ZIndex.Value, Is.EqualTo(child.ZIndex.Value));
    }

    private static Element Place(int start, int length, int layer) => new()
    {
        Start = { Value = MediaTime.FromSeconds(start) },
        Length = { Value = MediaTime.FromSeconds(length) },
        ZIndex = { Value = layer }
    };

    private static void Attach(Element element)
    {
        var scene = new Scene(100, 100, "template");
        var application = new BeutlApplication { Projects = { new Project() } };
        application.Projects[0].Items.Add(scene);
        scene.Children.Add(element);
    }

    private static void Nest(Element parent, EngineObject obj)
    {
        if (obj is SourceSound sound)
        {
            var waveform = new AudioWaveformDrawable();
            parent.Objects.Add(waveform);
            waveform.Source.Value = sound;
        }
        else
        {
            var group = new DrawableGroup();
            parent.Objects.Add(group);
            group.Children.Add((Drawable)obj);
        }
    }

    private static RectShape AnimatedShape()
    {
        var shape = new RectShape();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 10 } });
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(4) }, Value = { Value = 90 } });
        shape.Width.SetKeyFrameAnimation(animation);
        return shape;
    }

    private static float Width(RectShape shape, MediaTime time)
    {
        using var resource = (RectShape.Resource)shape.ToResource(new CompositionContext(time));
        return resource.Width;
    }
}
