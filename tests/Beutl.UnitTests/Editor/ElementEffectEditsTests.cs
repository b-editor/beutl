using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Primitives;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class ElementEffectEditsTests
{
    private SceneHistoryHarness _harness = null!;

    [SetUp]
    public void SetUp() => _harness = new SceneHistoryHarness("beutl_effect_edits");

    [TearDown]
    public void TearDown() => _harness.Dispose();

    [Test]
    public void An_effect_goes_after_those_that_are_there_and_is_undone_in_one_step()
    {
        var first = new RectShape { FilterEffect = { Value = new Blur() } };
        var second = new TextBlock();
        Element[] elements = [Add(first), Add(second)];

        bool added = Add<Invert>(elements, KnownLibraryItemFormats.FilterEffect);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.True);
            Assert.That(Effects(first), Is.EqualTo(new[] { typeof(Blur), typeof(Invert) }));
            Assert.That(Effects(second), Is.EqualTo(new[] { typeof(Invert) }));
        });

        _harness.History.Undo();

        Assert.Multiple(() =>
        {
            Assert.That(first.FilterEffect.Value, Is.TypeOf<Blur>());
            Assert.That(Effects(second), Is.Empty);
        });
    }

    [Test]
    public void An_effect_for_characters_takes_the_text_apart_in_the_same_step()
    {
        var text = new TextBlock();
        var shape = new RectShape();
        var parts = new TextBlock { FilterEffect = { Value = new PartsSplitEffect() } };
        var computed = new TextBlock { SplitByCharacters = { Expression = Expression.Create<bool>("false") } };
        Element[] elements = [Add(text), Add(shape), Add(parts), Add(computed)];

        foreach (Type type in new[] { typeof(DelayAnimationEffect), typeof(RangeAnimatorEffect), typeof(TextOnPathEffect) })
        {
            ElementEffectEdits.Add(elements, KnownLibraryItemFormats.FilterEffect, type, null, null, _harness.History);
            Assert.Multiple(() =>
            {
                Assert.That(text.SplitByCharacters.Value, Is.True, type.Name);
                Assert.That(Effects(shape), Is.EqualTo(new[] { type }));
                Assert.That(parts.SplitByCharacters.Value, Is.False, "An effect before it makes parts.");
                Assert.That(computed.SplitByCharacters.Value, Is.False, "The expression decides.");
            });

            _harness.History.Undo();
            Assert.That((text.SplitByCharacters.Value, Effects(text).Count()), Is.EqualTo((false, 0)), type.Name);
        }

        Add<Blur>(elements, KnownLibraryItemFormats.FilterEffect);
        Assert.That(text.SplitByCharacters.Value, Is.False, "A blur takes the text in one piece.");
    }

    [Test]
    public void A_group_takes_the_text_apart_for_an_effect_in_it()
    {
        Assert.Multiple(() =>
        {
            Assert.That(TakesApart(new Blur(), new RangeAnimatorEffect()), Is.True);
            Assert.That(TakesApart(new PartsSplitEffect(), new RangeAnimatorEffect()), Is.False, "The group makes parts itself.");
            Assert.That(TakesApart(new RangeAnimatorEffect(), new PartsSplitEffect()), Is.True, "The parts are made after it.");
            Assert.That(TakesApart(new PartsSplitEffect { IsEnabled = { Value = false } }, new RangeAnimatorEffect()), Is.True, "It is off.");
            Assert.That(TakesApart(new Blur()), Is.False);
        });

        static bool TakesApart(params FilterEffect[] effects)
        {
            var added = new FilterEffectGroup();
            added.Children.AddRange(effects);
            var all = new FilterEffectGroup();
            all.Children.Add(added);
            var text = new TextBlock { FilterEffect = { Value = all } };
            TextSplitting.TurnOnFor(added);
            return text.SplitByCharacters.Value;
        }
    }

    [Test]
    public void An_audio_effect_goes_on_what_is_heard()
    {
        var sound = new SourceSound();
        Element heard = Add(sound), seen = Add(new RectShape());

        bool added = Add<CompressorEffect>([heard, seen], KnownLibraryItemFormats.AudioEffect);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.True);
            Assert.That(((AudioEffectGroup)sound.Effect.Value!).Children.Single(), Is.TypeOf<CompressorEffect>());
            Assert.That(ElementEffectEdits.FindTarget(seen, KnownLibraryItemFormats.AudioEffect), Is.Null);
            Assert.That(ElementEffectEdits.FindTarget(heard, KnownLibraryItemFormats.FilterEffect), Is.Null);
        });
    }

    [Test]
    public void A_transform_goes_into_the_order_that_the_placement_fields_need()
    {
        var shape = new RectShape();

        bool added = Add<RotationTransform>([Add(shape)], KnownLibraryItemFormats.Transform);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.True);
            Assert.That(shape.Transform.Value, Is.TypeOf<TransformGroup>());
            Assert.That(((TransformGroup)shape.Transform.Value!).Children, Has.Some.TypeOf<RotationTransform>());
        });
    }

    // A 3D scene draws the solids before it in its element, so it takes the effect for them.
    [Test]
    public void The_object_that_takes_in_the_others_takes_the_effect()
    {
        var scene = new Scene3D();
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        element.AddObject(new RectShape());
        element.AddObject(new Cube3D());
        element.AddObject(scene);

        Assert.That(ElementEffectEdits.FindTarget(element, KnownLibraryItemFormats.FilterEffect), Is.SameAs(scene));
    }

    [Test]
    public void A_locked_element_and_an_expression_are_left_alone()
    {
        var locked = new RectShape();
        Element lockedElement = Add(locked);
        lockedElement.IsLocked.Value = true;
        var computed = new RectShape();
        computed.FilterEffect.Expression = Expression.Create<FilterEffect?>("null");
        Element computedElement = Add(computed);
        _harness.History.Commit();
        int steps = _harness.History.UndoCount;

        bool added = Add<Blur>([lockedElement, computedElement], KnownLibraryItemFormats.FilterEffect);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.False);
            Assert.That(ElementEffectEdits.IsComputed(computedElement, KnownLibraryItemFormats.FilterEffect), Is.True);
            Assert.That(ElementEffectEdits.IsComputed(computedElement, KnownLibraryItemFormats.Transform), Is.False);
            Assert.That(ElementEffectEdits.IsComputed(lockedElement, KnownLibraryItemFormats.FilterEffect), Is.False);
            Assert.That(Effects(locked), Is.Empty);
            Assert.That(computed.FilterEffect.HasExpression, Is.True);
            Assert.That(_harness.History.UndoCount, Is.EqualTo(steps), "Nothing changed, so there is no step to undo.");
        });
    }

    private bool Add<T>(IEnumerable<Element> elements, string format)
        => ElementEffectEdits.Add(elements, format, typeof(T), null, null, _harness.History);

    private Element Add(EngineObject obj)
    {
        Element element = _harness.AddElement(_harness.Scene.Children.Count);
        element.AddObject(obj);
        _harness.History.Commit();
        return element;
    }

    private static IEnumerable<Type> Effects(Drawable drawable)
        => ((FilterEffectGroup)drawable.FilterEffect.Value!).Children.Select(effect => effect.GetType());
}
