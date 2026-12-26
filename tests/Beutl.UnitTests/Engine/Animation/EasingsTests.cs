using Beutl.Animation;
using Beutl.Animation.Easings;

namespace Beutl.UnitTests.Engine.Animation;

public class EasingsTests
{
    [Test]
    [TestCase(0f, 0f)]
    [TestCase(0.25f, 0.25f)]
    [TestCase(0.5f, 0.5f)]
    [TestCase(0.75f, 0.75f)]
    [TestCase(1f, 1f)]
    public void LinearEasing_IsIdentity(float progress, float expected)
    {
        var easing = new LinearEasing();
        Assert.That(easing.Ease(progress), Is.EqualTo(expected).Within(1e-6));
    }

    [Test]
    [TestCase(0f, 0f)]
    [TestCase(0.99f, 0f)]
    [TestCase(1f, 1f)]
    [TestCase(1.5f, 1f)]
    public void HoldEasing_StaysAtZeroUntilEnd(float progress, float expected)
    {
        var easing = new HoldEasing();
        Assert.That(easing.Ease(progress), Is.EqualTo(expected));
    }

    private static readonly Easing[] s_easings =
    [
        .. typeof(Easing)
            .Assembly.GetTypes()
            .Where(static type =>
                type.IsPublic
                && !type.IsAbstract
                && typeof(Easing).IsAssignableFrom(type)
                && type.GetConstructor(Type.EmptyTypes) is not null
            )
            .Select(static type => (Easing)Activator.CreateInstance(type)!),
    ];

    [Test, TestCaseSource(nameof(s_easings))]
    public void Easing_AtZero_IsZero(Easing easing)
    {
        Assert.That(easing.Ease(0f), Is.EqualTo(0f).Within(1e-3));
    }

    [Test, TestCaseSource(nameof(s_easings))]
    public void Easing_AtOne_IsOne(Easing easing)
    {
        Assert.That(easing.Ease(1f), Is.EqualTo(1f).Within(1e-3));
    }

    [Test]
    public void SplineEasing_DefaultsToLinear()
    {
        var easing = new SplineEasing();
        Assert.That(easing.Ease(0.5f), Is.EqualTo(0.5f).Within(1e-3));
    }

    [Test]
    public void SplineEasing_FiresChangedOnControlPointChange()
    {
        var easing = new SplineEasing();
        int count = 0;
        easing.Changed += (_, _) => count++;

        easing.X1 = 0.25f;
        easing.Y1 = 0.5f;
        easing.X2 = 0.75f;
        easing.Y2 = 0.5f;

        Assert.That(count, Is.EqualTo(4));
    }

    [Test]
    public void SplineEasing_FromKeySplineUsesProvidedSpline()
    {
        var keySpline = new KeySpline(0.25f, 0.1f, 0.25f, 1f);
        var easing = new SplineEasing(keySpline);

        Assert.That(easing.Ease(0.5f), Is.EqualTo(keySpline.GetSplineProgress(0.5f)).Within(1e-5));
    }

    [Test]
    public void SplineEasing_InvalidX1_Throws()
    {
        var easing = new SplineEasing();
        Assert.Throws<ArgumentException>(() => easing.X1 = -0.1f);
    }

    public sealed class DerivedSplineEasing() : SplineEasing(0.25f, 0.1f, 0.25f, 1f);

    public sealed class StatefulSplineEasing(float x1, float y1, float x2, float y2) : SplineEasing(x1, y1, x2, y2);

    [Test]
    public void SplineEasing_Copy_CreatesIndependentInstanceOfSubclass()
    {
        var source = new DerivedSplineEasing();

        Easing copied = source.Copy();

        Assert.Multiple(() =>
        {
            Assert.That(copied, Is.TypeOf<DerivedSplineEasing>());
            Assert.That(copied, Is.Not.SameAs(source));
            Assert.That(source.ValuesEqual(copied), Is.True);
        });

        var copy = (DerivedSplineEasing)copied;
        copy.X1 = 0.5f;
        copy.Y1 = 0.6f;
        copy.X2 = 0.7f;
        copy.Y2 = 0.8f;

        Assert.Multiple(() =>
        {
            Assert.That(source.X1, Is.EqualTo(0.25f));
            Assert.That(source.Y1, Is.EqualTo(0.1f));
            Assert.That(source.X2, Is.EqualTo(0.25f));
            Assert.That(source.Y2, Is.EqualTo(1f));
            Assert.That(source.ValuesEqual(copy), Is.False);
        });
    }

    [Test]
    public void SplineEasing_Copy_ReturnsItselfWhenSubclassCannotBeConstructedWithoutArguments()
    {
        var source = new StatefulSplineEasing(0.25f, 0.1f, 0.25f, 1f);

        Assert.That(source.Copy(), Is.SameAs(source));
    }
}
