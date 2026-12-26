using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.Engine.Expressions;

[TestFixture]
public class ExpressionMotionHelperTests
{
    private static ExpressionGlobals Globals() => new(TestHelper.CreateExpressionContext(MediaTime.Zero));

    [TestCase(0.0)]
    [TestCase(-1.0)]
    public void Spring_BeforeTheRelease_IsZero(double t)
    {
        Assert.That(Globals().Spring(t), Is.Zero);
    }

    [Test]
    public void Spring_FollowsTheDampedOscillator()
    {
        // Mass 1, stiffness 100 and damping 10 give omega 10 and zeta 0.5, so
        // x(t) = 1 + e^(-5t) * (-cos(wd t) - 5 / wd * sin(wd t)) with wd = 10 * sqrt(0.75).
        double wd = 10 * Math.Sqrt(0.75);
        foreach (double t in new[] { 0.05, 0.2, 0.5 })
        {
            double expected = 1 + Math.Exp(-5 * t) * (-Math.Cos(wd * t) - 5 / wd * Math.Sin(wd * t));
            Assert.That(Globals().Spring(t), Is.EqualTo(expected).Within(1e-12), $"t = {t}");
        }
    }

    [Test]
    public void Spring_MatchesSpringEasingOverASegmentOfOneSecond()
    {
        // The easing adds a blend that brings it to exactly 1 at the end of the segment. The blend is never larger than
        // the oscillator's distance from 1 at that end.
        var easing = new SpringEasing(1, 60, 4, 0);
        ExpressionGlobals globals = Globals();
        double gap = Math.Abs(1 - globals.Spring(1, 1, 60, 4, 0));
        for (int i = 1; i < 10; i++)
        {
            double t = i / 10.0;
            Assert.That(
                easing.Ease((float)t),
                Is.EqualTo(globals.Spring(t, 1, 60, 4, 0)).Within(gap + 1e-6),
                $"t = {t}"
            );
        }
    }

    [Test]
    public void Spring_SettlesAtOne()
    {
        Assert.That(Globals().Spring(5), Is.EqualTo(1).Within(1e-9));
    }

    [Test]
    public void Spring_WithHeavyDamping_RisesWithoutOvershooting()
    {
        ExpressionGlobals globals = Globals();
        double previous = 0;
        for (int i = 1; i <= 50; i++)
        {
            double value = globals.Spring(i / 10.0, damping: 40);
            Assert.That(value, Is.GreaterThanOrEqualTo(previous).And.LessThanOrEqualTo(1), $"t = {i / 10.0}");
            previous = value;
        }
    }

    [TestCase(0, 100, 10, 0)]
    [TestCase(1, 0, 10, 0)]
    [TestCase(1, 100, -1, 0)]
    [TestCase(1, 100, 10, double.NaN)]
    public void Spring_RejectsParametersOutOfRange(
        double mass,
        double stiffness,
        double damping,
        double initialVelocity
    )
    {
        Assert.That(
            () => Globals().Spring(0.5, mass, stiffness, damping, initialVelocity),
            Throws.TypeOf<ExpressionException>()
        );
    }

    [Test]
    public void Ease_GivesWhatTheEasingGives_WhateverTheCase()
    {
        double expected = new CubicEaseOut().Ease(0.3f);

        Assert.That(Globals().Ease("CubicEaseOut", 0.3), Is.EqualTo(expected));
        Assert.That(Globals().Ease(" cubiceaseout ", 0.3), Is.EqualTo(expected));
    }

    [TestCase(-0.5, 0.0)]
    [TestCase(1.5, 1.0)]
    public void Ease_ClampsTheProgress(double x, double expected)
    {
        Assert.That(Globals().Ease("SineEaseInOut", x), Is.EqualTo(expected).Within(1e-6));
    }

    [Test]
    public void Ease_RejectsANameThatIsNoEasing()
    {
        Assert.That(
            () => Globals().Ease("Bouncy", 0.5),
            Throws.TypeOf<ExpressionException>().With.Message.Contains("Bouncy")
        );
    }

    [Test]
    public void Marker_CountsOnTheSameClockAsTime()
    {
        // The element starts at 1 s and the marker is at 3 s, 2 s into the element.
        (Scene scene, _, _) = CreateScene("Marker(\"hit\") * 10");
        using var compositor = new SceneCompositor(scene, TestFonts.RenderServices);

        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.FromSeconds(2));

        Assert.That(((RectShape.Resource)frame.Objects[0]).Opacity, Is.EqualTo(20));
    }

    [Test]
    public void Marker_FollowsTheMarkerWhenItMoves()
    {
        (Scene scene, _, SceneMarker marker) = CreateScene("Marker(\"hit\") * 10");
        using var compositor = new SceneCompositor(scene, TestFonts.RenderServices);
        compositor.EvaluateGraphics(MediaTime.FromSeconds(2));

        marker.Time.Value = MediaTime.FromSeconds(4.5);
        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.FromSeconds(2));

        Assert.That(((RectShape.Resource)frame.Objects[0]).Opacity, Is.EqualTo(35));
    }

    [Test]
    public void Marker_WithoutAMarkerOfThatName_KeepsTheValue()
    {
        (Scene scene, RectShape shape, _) = CreateScene("Marker(\"missing\") * 10");
        shape.Opacity.Value = 75;
        using var compositor = new SceneCompositor(scene, TestFonts.RenderServices);

        CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.FromSeconds(2));

        Assert.That(((RectShape.Resource)frame.Objects[0]).Opacity, Is.EqualTo(75));
    }

    [Test]
    public void Marker_OutsideAScene_Throws()
    {
        Assert.That(() => Globals().Marker("hit"), Throws.TypeOf<ExpressionException>());
    }

    [Test]
    public void TryGetMarkerTime_TakesTheEarliestMarkerOfThatName()
    {
        var scene = new Scene();
        scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(4), "hit"));
        scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(2), "hit"));
        scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(1), "Hit"));

        Assert.That(((IMarkerSource)scene).TryGetMarkerTime("hit", out MediaTime time), Is.True);
        Assert.That(time, Is.EqualTo(MediaTime.FromSeconds(2)));
        Assert.That(((IMarkerSource)scene).TryGetMarkerTime("beat", out _), Is.False);
    }

    [Test]
    public void Scene_RaisesEditedForMarkerChanges_OnlyOnceAnExpressionHasReadAMarker()
    {
        var scene = new Scene();
        var marker = new SceneMarker(MediaTime.FromSeconds(1), "hit");
        scene.Markers.Add(marker);
        int edits = 0;
        scene.Edited += (_, _) => edits++;

        marker.Time.Value = MediaTime.FromSeconds(2);
        Assert.That(edits, Is.Zero);
        Assert.That(scene.TimingAffectsRender, Is.False);

        Assert.That(((IMarkerSource)scene).TryGetMarkerTime("hit", out MediaTime time), Is.True);
        Assert.That(time, Is.EqualTo(MediaTime.FromSeconds(2)));
        Assert.That(scene.TimingAffectsRender, Is.True);

        marker.Time.Value = MediaTime.FromSeconds(3);
        marker.Name.Value = "beat";
        scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(4), "end"));
        scene.Markers.Remove(marker);

        Assert.That(edits, Is.EqualTo(4));
        Assert.That(((IMarkerSource)scene).TryGetMarkerTime("beat", out _), Is.False);
        Assert.That(((IMarkerSource)scene).TryGetMarkerTime("end", out MediaTime end), Is.True);
        Assert.That(end, Is.EqualTo(MediaTime.FromSeconds(4)));
    }

    private static (Scene Scene, RectShape Shape, SceneMarker Marker) CreateScene(string opacityExpression)
    {
        var scene = new Scene { Duration = { Value = MediaTime.FromSeconds(6) } };
        var marker = new SceneMarker(MediaTime.FromSeconds(3), "hit");
        scene.Markers.Add(marker);
        var shape = new RectShape();
        shape.Opacity.Expression = new StringExpression<float>(opacityExpression);
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(1) },
            Length = { Value = MediaTime.FromSeconds(5) },
        };
        element.Objects.Add(shape);
        scene.Children.Add(element);
        return (scene, shape, marker);
    }
}
