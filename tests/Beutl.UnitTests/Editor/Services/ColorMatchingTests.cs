using System.Numerics;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

// The correction that gives a picture the colors of another one, and the color grading that it is written to.
[TestFixture]
public sealed class ColorMatchingTests
{
    // A blue cast with more than half a stop too little light, as of a camera with another white balance.
    private static readonly Vector3 s_cast = new Vector3(0.62f, 1, 1.75f) * 0.68f;

    [Test]
    public void The_whole_pictures_give_the_cast_and_a_place_in_both_gives_the_light()
    {
        Vector3[] reference = CreatePicture();
        Vector3[] source = [.. reference.Select(static color => color * s_cast)];

        ColorCorrection cast = ColorMatching.MatchCast(source, reference);
        var wall = new Vector3(0.42f, 0.4f, 0.36f);
        ColorCorrection match = ColorMatching.Match([(wall * s_cast, wall)], cast);

        Assert.Multiple(() =>
        {
            Assert.That(cast.Exposure, Is.Zero);
            Assert.That(cast.Gain.X / cast.Gain.Y, Is.EqualTo(1 / 0.62f).Within(3).Percent);
            Assert.That(cast.Gain.Z / cast.Gain.Y, Is.EqualTo(1 / 1.75f).Within(3).Percent);
            Assert.That(ColorMatching.Luminance(match.Gain), Is.EqualTo(1).Within(1e-4), "The light is in the exposure alone.");
            AssertNear(match.Multiplier, Vector3.One / s_cast, 2);
        });
    }

    [Test]
    public void A_place_that_should_be_white_becomes_gray_and_stays_as_light()
    {
        var wall = new Vector3(0.2f, 0.3f, 0.5f);
        // The gain comes after the exposure, the lift and the gamma.
        Vector3 before = ColorMatching.BeforeGain(wall, exposure: 1, lift: new Vector3(0.1f, 0, 0), gamma: new Vector3(1, 1.2f, 1));

        Vector3 balanced = before * ColorMatching.Neutralize(before);

        Assert.Multiple(() =>
        {
            Assert.That(before.X, Is.EqualTo(0.4f + (0.1f * 0.6f)).Within(1e-5));
            AssertNear(balanced, new Vector3(ColorMatching.Luminance(before)), 0.01);
            Assert.That(ColorMatching.Neutralize(Vector3.Zero), Is.EqualTo(Vector3.One), "Black says nothing.");
        });
    }

    [Test]
    public void The_correction_goes_ahead_of_the_effects_and_the_next_one_replaces_it()
    {
        using var scene = new SceneHistoryHarness("color-match");
        Element target = AddPicture(scene.Scene, 1);
        FilterEffectGroup effects = ColorMatchEdits.FindEffects(target)!;
        // A look that the user made, which only sets an exposure.
        var look = new ColorGrading { Exposure = { Value = 1 } };
        effects.Children.Add(look);
        scene.History.Commit("Setup");

        ColorMatchEdits.Apply([target], new ColorCorrection(0.507f, new Vector3(1.46f, 0.91f, 0.5f) / ColorMatching.Luminance(new(1.46f, 0.91f, 0.5f))), scene.History);
        var match = (ColorGrading)effects.Children[0];
        Assert.Multiple(() =>
        {
            Assert.That(effects.Children, Is.EqualTo(new FilterEffect[] { match, look }));
            Assert.That(match.Exposure.Value, Is.EqualTo(0.51f).Within(1e-4));
            Assert.That(ColorMatchEdits.FindEarlierMatch(effects), Is.SameAs(match));
        });

        ColorMatchEdits.Apply([target], new ColorCorrection(-1, new Vector3(0.9f, 1, 1.367f)), scene.History);
        Assert.That(effects.Children, Is.EqualTo(new FilterEffect[] { match, look }));
        Assert.That((match.Exposure.Value, look.Exposure.Value), Is.EqualTo((-1f, 1f)));

        scene.History.Undo();
        Assert.That(match.Exposure.Value, Is.EqualTo(0.51f).Within(1e-4));
        // Once it was changed by hand, it is the user's.
        match.Contrast.Value = 10;
        Assert.That(ColorMatchEdits.FindEarlierMatch(effects), Is.Null);
    }

    [Test]
    public void An_element_takes_the_colors_of_the_one_before_it_and_several_those_of_the_one_that_was_clicked()
    {
        using var harness = new SceneHistoryHarness("color-match-find");
        Scene scene = harness.Scene;
        Element a = AddPicture(scene, 0), b = AddPicture(scene, 4), c = AddPicture(scene, 8), above = AddPicture(scene, 1, layer: 2);
        Element text = Add(scene, new TextBlock(), 12, 0);

        Assert.Multiple(() =>
        {
            Assert.That(ColorMatchEdits.Find(scene, [], c)?.Reference, Is.SameAs(b));
            Assert.That(ColorMatchEdits.Find(scene, [], a)?.Reference, Is.SameAs(above), "Nothing is before it, and this one is at the same time.");
            Assert.That(ColorMatchEdits.Find(scene, [text], text), Is.Null);
            Assert.That(ColorMatchEdits.Find(scene, [text, c, b, a], b)?.Targets, Is.EqualTo(new[] { a, c }));
        });

        // What the output does not show is no reference unless one chooses it.
        b.IsVisibleInOutput.Value = false;
        Assert.That(ColorMatchEdits.Find(scene, [], c)?.Reference, Is.SameAs(a));
        b.IsVisibleInOutput.Value = true;
        a.IsLocked.Value = true;
        Assert.Multiple(() =>
        {
            Assert.That(ColorMatchEdits.Find(scene, [], a), Is.Null);
            Assert.That(ColorMatchEdits.Find(scene, [a, b], a)?.Targets, Is.EqualTo(new[] { b }), "Its colors can still be taken.");
        });
    }

    private static void AssertNear(Vector3 actual, Vector3 expected, double percent)
    {
        Assert.That(actual.X, Is.EqualTo(expected.X).Within(percent).Percent);
        Assert.That(actual.Y, Is.EqualTo(expected.Y).Within(percent).Percent);
        Assert.That(actual.Z, Is.EqualTo(expected.Z).Within(percent).Percent);
    }

    // Mostly dull colors of every lightness, and a few vivid ones.
    private static Vector3[] CreatePicture()
    {
        var random = new Random(7);
        return
        [
            .. Enumerable.Range(0, 4000).Select(i =>
            {
                float light = 0.02f + (0.6f * random.NextSingle());
                float spread = i % 10 == 0 ? 0.9f : 0.15f;
                return new Vector3(Channel(), Channel(), Channel());

                float Channel() => light * (1 + (spread * ((2 * random.NextSingle()) - 1)));
            }),
        ];
    }

    private static Element AddPicture(Scene scene, double start, int layer = 0)
        => Add(scene, new SourceImage { Source = { Value = new ImageSource() } }, start, layer);

    private static Element Add(Scene scene, Drawable drawable, double start, int layer)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(3) },
            ZIndex = { Value = layer },
            Uri = new Uri(scene.Uri!, $"{Guid.NewGuid():N}.belm"),
            Objects = { drawable },
        };
        scene.Children.Add(element);
        return element;
    }
}
