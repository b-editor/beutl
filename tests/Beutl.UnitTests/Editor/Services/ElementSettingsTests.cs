using Beutl.Animation;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Mattes;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public sealed class ElementSettingsTests
{
    private static readonly SettingKind[] s_all = Enum.GetValues<SettingKind>();

    private GroupTestTimeline _timeline = null!;

    [SetUp]
    public void SetUp() => _timeline = new GroupTestTimeline("other@9 0-1");

    [TearDown]
    public void TearDown() => _timeline.Dispose();

    // As the clipboard has it: a copy in no scene.
    private Element Copy(EngineObject content)
    {
        var copied = new CopiedElement();
        Element element = _timeline.Add($"source@{_timeline.Scene.Children.Count} 0-4", content);
        copied.Set(CoreSerializer.SerializeToJsonString(element));
        return copied.Read()!;
    }

    private Element Add(EngineObject content) => _timeline.Add($"target@{_timeline.Scene.Children.Count} 5-8", content);

    private static SettingKind[] KindsOf(Element source, params Element[] targets)
        => [.. ElementSettings.GetParts(source, targets).Select(part => part.Kind)];

    private static FilterEffectGroup Group(params FilterEffect[] effects)
    {
        var group = new FilterEffectGroup();
        group.Children.AddRange(effects);
        return group;
    }

    private static string Effects(Element element) => string.Join(", ", ((element.Objects[0] as Drawable)!.FilterEffect.Value switch
    {
        FilterEffectGroup group => group.Children,
        { } single => (IEnumerable<FilterEffect>)[single],
        _ => [],
    }).Select(effect => effect is Brightness brightness ? $"Brightness {brightness.Amount.Value}" : effect.GetType().Name));

    [Test]
    public void What_both_have_is_offered_in_the_order_of_the_panel()
    {
        Element video = Copy(new SourceVideo { FilterEffect = { Value = new Blur() } });
        Element text = Copy(new TextBlock());
        Element sound = Copy(new SourceSound { Effect = { Value = new DelayEffect() } });
        Assert.Multiple(() =>
        {
            Assert.That(KindsOf(video, Add(new SourceVideo())),
                Is.EqualTo(new[] { SettingKind.Placement, SettingKind.Appearance, SettingKind.Effects, SettingKind.Speed }));
            Assert.That(KindsOf(video, Add(new TextBlock())),
                Is.EqualTo(new[] { SettingKind.Placement, SettingKind.Appearance, SettingKind.Effects }));
            Assert.That(KindsOf(text, Add(new TextBlock())),
                Is.EqualTo(new[] { SettingKind.Text, SettingKind.Placement, SettingKind.Appearance }), "without effects there is nothing to paste of them");
            Assert.That(KindsOf(text, Add(new SourceVideo()), Add(new TextBlock())), Does.Contain(SettingKind.Text), "one of them can take it");
            Assert.That(KindsOf(sound, Add(new SourceSound())),
                Is.EqualTo(new[] { SettingKind.Volume, SettingKind.Effects, SettingKind.Speed }));
            Assert.That(KindsOf(sound, Add(new TextBlock())), Is.Empty);
        });
    }

    [Test]
    public void The_look_of_a_text_goes_and_its_words_stay()
    {
        Element source = Copy(new TextBlock
        {
            Text = { Value = "From" },
            Size = { Value = 52 },
            Fill = { Value = new SolidColorBrush(Colors.Yellow) },
            Pen = { Value = new Pen { Thickness = { Value = 12 } } },
            FontVariations = { new FontVariation("wdth", 75) },
            Opacity = { Value = 40 },
        });
        var text = new TextBlock { Text = { Value = "To" }, Size = { Value = 36 } };
        Element target = Add(text);

        ElementSettings.Paste(source, [target], [SettingKind.Text]);

        Assert.Multiple(() =>
        {
            Assert.That(text.Text.Value, Is.EqualTo("To"));
            Assert.That(text.Size.Value, Is.EqualTo(52));
            Assert.That((text.Fill.Value as SolidColorBrush)?.Color.Value, Is.EqualTo(Colors.Yellow));
            Assert.That(text.Pen.Value?.Thickness.Value, Is.EqualTo(12));
            Assert.That(text.FontVariations.Select(axis => (axis.Axis.Value, axis.Value.Value)), Is.EqualTo(new[] { ("wdth", 75f) }));
            Assert.That(text.Opacity.Value, Is.EqualTo(100), "that is another kind");
        });
    }

    [Test]
    public void What_an_element_shows_and_when_stays_with_all_kinds()
    {
        Element source = Copy(new SourceVideo
        {
            OffsetPosition = { Value = MediaTime.FromSeconds(3) },
            Speed = { Value = 50 },
            IsLoop = { Value = true },
            DeinterlaceMode = { Value = DeinterlaceMode.On },
        });
        var video = new SourceVideo { OffsetPosition = { Value = MediaTime.FromSeconds(1) } };
        Element target = Add(video);

        ElementSettings.Paste(source, [target], s_all);

        Assert.Multiple(() =>
        {
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That((video.Speed.Value, video.IsLoop.Value), Is.EqualTo((50f, true)));
            Assert.That(video.DeinterlaceMode.Value, Is.EqualTo(DeinterlaceMode.Off), "that is about the file");
            Assert.That((target.Start.Value, target.Length.Value), Is.EqualTo((MediaTime.FromSeconds(5), MediaTime.FromSeconds(3))));
            Assert.That(target.Name.Value, Is.EqualTo("target"));
        });
    }

    [Test]
    public void Keyframes_keep_their_times_and_each_element_has_its_own()
    {
        var scale = new ScaleTransform();
        scale.Scale.SetPropertyAnimation(new KeyFrameAnimation<float>
        {
            KeyFrames =
            {
                new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 100 } },
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(2) }, Value = { Value = 118 } },
            },
        });
        Element source = Copy(new RectShape { Transform = { Value = new TransformGroup { Children = { scale } } } });
        var first = new RectShape { Opacity = { Value = 30 } };
        var second = new EllipseShape();
        first.Opacity.SetPropertyAnimation(new KeyFrameAnimation<float>());

        ElementSettings.Paste(source, [Add(first), Add(second)], [SettingKind.Placement, SettingKind.Appearance]);

        ScaleTransform[] scales = [.. new Shape[] { first, second }.Select(shape => (ScaleTransform)((TransformGroup)shape.Transform.Value!).Children[0])];
        Assert.Multiple(() =>
        {
            foreach (ScaleTransform pasted in scales)
            {
                Assert.That(((KeyFrameAnimation<float>)pasted.Scale.GetPropertyAnimation()!).KeyFrames.Select(key => (key.KeyTime.Value, ((KeyFrame<float>)key).Value.Value)),
                    Is.EqualTo(new[] { (MediaTime.Zero, 100f), (MediaTime.FromSeconds(2), 118f) }));
            }

            Assert.That(scales[0].Id.Value, Is.Not.EqualTo(scales[1].Id.Value));
            Assert.That(first.Opacity.GetPropertyAnimation(), Is.Null, "the source has none there");
            Assert.That(first.Opacity.Value, Is.EqualTo(100));
        });
    }

    [Test]
    public void An_effect_takes_the_place_of_the_one_of_its_kind_and_the_others_stay()
    {
        Element source = Copy(new RectShape { FilterEffect = { Value = Group(new Brightness { Amount = { Value = 80 } }, new Vignette()) } });
        Element[] targets =
        [
            Add(new RectShape { FilterEffect = { Value = Group(new Blur(), new Brightness(), new Invert()) } }),
            Add(new RectShape { FilterEffect = { Value = new Blur() } }),
            Add(new RectShape { FilterEffect = { Value = new Brightness() } }),
            Add(new TextBlock()),
        ];

        // A second time changes nothing.
        for (int i = 0; i < 2; i++)
        {
            ElementSettings.Paste(source, targets, [SettingKind.Effects]);
            Assert.That(targets.Select(Effects), Is.EqualTo(new[]
            {
                "Blur, Brightness 80, Invert, Vignette",
                "Blur, Brightness 80, Vignette",
                "Brightness 80, Vignette",
                "Brightness 80, Vignette",
            }));
        }
    }

    [Test]
    public void Effects_of_a_group_that_is_off_are_pasted_off()
    {
        FilterEffectGroup off = Group(new Vignette());
        off.IsEnabled.Value = false;
        var target = new RectShape { FilterEffect = { Value = Group(new Blur()) } };

        ElementSettings.Paste(Copy(new RectShape { FilterEffect = { Value = off } }), [Add(target)], [SettingKind.Effects]);

        Assert.That(((FilterEffectGroup)target.FilterEffect.Value!).Children.Select(effect => effect.IsEnabled.Value),
            Is.EqualTo(new[] { true, false }));
    }

    [Test]
    public void Two_scripts_are_the_same_effect_only_while_they_say_the_same()
    {
        Element source = Copy(new RectShape { FilterEffect = { Value = new SKSLScriptEffect { Script = { Value = "a" } } } });
        var target = new RectShape { FilterEffect = { Value = Group(new SKSLScriptEffect { Script = { Value = "b" } }) } };
        Element element = Add(target);

        ElementSettings.Paste(source, [element], [SettingKind.Effects]);
        ElementSettings.Paste(source, [element], [SettingKind.Effects]);

        Assert.That(((FilterEffectGroup)target.FilterEffect.Value!).Children.Cast<SKSLScriptEffect>().Select(effect => effect.Script.Value),
            Is.EqualTo(new[] { "b", "a" }));
    }

    // What was painted in one video says nothing about another one.
    [TestCase(false)]
    [TestCase(true)]
    public void What_was_painted_in_a_video_stays_with_that_video(bool inAGroupOfTheEffects)
    {
        static BackgroundRemoval Create(float x, float feather) => new()
        {
            Feather = { Value = feather },
            Strokes = { Value = new BackgroundRemovalStrokes([new BackgroundRemovalStroke(0, true, 0.1f, 0.1f, 0, [new Point(x, 0.5f)])]) },
        };
        FilterEffectGroup Hold(BackgroundRemoval effect) => inAGroupOfTheEffects ? Group(Group(effect)) : Group(effect);
        static BackgroundRemoval Find(FilterEffect effect)
            => effect is FilterEffectGroup group ? Find(group.Children.Single()) : (BackgroundRemoval)effect;
        Element source = Copy(new SourceVideo { FilterEffect = { Value = Hold(Create(0.2f, 7)) } });
        var painted = new SourceVideo { FilterEffect = { Value = Hold(Create(0.8f, 1)) } };
        var plain = new SourceVideo();

        ElementSettings.Paste(source, [Add(painted), Add(plain)], [SettingKind.Effects]);

        BackgroundRemoval[] pasted = [.. new[] { painted, plain }.Select(video => Find(video.FilterEffect.Value!))];
        Assert.Multiple(() =>
        {
            Assert.That(pasted.Select(effect => effect.Feather.Value), Is.EqualTo(new[] { 7f, 7f }));
            Assert.That(pasted[0].Strokes.Value.Single().Points[0].X, Is.EqualTo(0.8f).Within(1e-4));
            Assert.That(pasted[1].Strokes.Value, Is.Empty);
        });
    }

    // #6749: how much of the media was played before a piece of a split element, and how much of it follows, is not that of another element.
    [TestCase(typeof(Echo))]
    [TestCase(typeof(MotionBlur))]
    public void Where_a_split_element_was_cut_stays_with_it(Type type)
    {
        SourceVideo Create(double continued, double uncut)
        {
            var effect = (IUncutEndInput)Activator.CreateInstance(type)!;
            effect.ContinuedDuration.Value = MediaTime.FromSeconds(continued);
            effect.UncutDuration.Value = MediaTime.FromSeconds(uncut);
            return new SourceVideo { FilterEffect = { Value = Group((FilterEffect)effect) } };
        }

        Element front = Copy(Create(0, 4)), back = Copy(Create(0.8, 0));
        var pieces = new[] { Create(1.5, 3), new SourceVideo() };

        foreach (Element source in new[] { front, back })
        {
            ElementSettings.Paste(source, pieces.Select(Add).ToArray(), [SettingKind.Effects]);

            Assert.That(pieces.Select(video => (IUncutEndInput)((FilterEffectGroup)video.FilterEffect.Value!).Children.Single())
                    .Select(effect => (effect.ContinuedDuration.Value.ToSeconds(), effect.UncutDuration.Value.ToSeconds())),
                Is.EqualTo(new[] { (1.5, 3.0), (0.0, 0.0) }));
        }
    }

    [Test]
    public void Undo_takes_all_of_it_back_in_one_step()
    {
        Element source = Copy(new RectShape { Opacity = { Value = 40 }, FilterEffect = { Value = Group(new Brightness { Amount = { Value = 80 } }, new Vignette()) } });
        Element[] targets = [Add(new RectShape { FilterEffect = { Value = new Brightness() } }), Add(new RectShape())];
        _timeline.History.Commit("Setup");
        int before = _timeline.History.UndoCount;

        ElementSettings.Paste(source, targets, s_all);
        _timeline.History.Commit(CommandNames.PasteSettings);
        string pasted = string.Join(" | ", targets.Select(Effects));
        _timeline.History.Undo();

        Assert.Multiple(() =>
        {
            Assert.That(_timeline.History.UndoCount, Is.EqualTo(before));
            Assert.That(pasted, Is.EqualTo("Brightness 80, Vignette | Brightness 80, Vignette"));
            Assert.That(targets.Select(Effects), Is.EqualTo(new[] { "Brightness 100", "" }));
            Assert.That(targets.Select(target => ((RectShape)target.Objects[0]).Opacity.Value), Is.EqualTo(new[] { 100f, 100f }));
        });

        _timeline.History.Redo();
        Assert.That(string.Join(" | ", targets.Select(Effects)), Is.EqualTo(pasted));
    }
}
