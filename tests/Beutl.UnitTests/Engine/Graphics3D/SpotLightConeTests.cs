using Beutl.Composition;
using Beutl.Graphics3D.Lighting;

namespace Beutl.UnitTests.Engine.Graphics3D;

[TestFixture]
public sealed class SpotLightConeTests
{
    [TestCase(30f, 30f)]
    [TestCase(45f, 30f)]
    public void InnerConeNotNarrowerThanOuter_GivesAHardEdgeAtTheOuterCone(float inner, float outer)
    {
        LightData data = Create(inner, outer);

        Assert.Multiple(() =>
        {
            Assert.That(data.InnerCutoff, Is.GreaterThan(data.OuterCutoff));
            Assert.That(Effect(data, 0), Is.EqualTo(1f));
            Assert.That(Effect(data, outer - 1), Is.EqualTo(1f));
            Assert.That(Effect(data, outer + 1), Is.EqualTo(0f));
            Assert.That(Effect(data, 120), Is.EqualTo(0f));
        });
    }

    [Test]
    public void NarrowerInnerCone_KeepsBothAngles()
    {
        LightData data = Create(10, 30);

        Assert.That(data.InnerCutoff, Is.EqualTo(Cos(10)));
        Assert.That(data.OuterCutoff, Is.EqualTo(Cos(30)));
    }

    private static LightData Create(float inner, float outer)
    {
        var light = new SpotLight3D { InnerConeAngle = { Value = inner }, OuterConeAngle = { Value = outer } };
        using var resource = (SpotLight3D.Resource)light.ToResource(CompositionContext.Default);
        return LightData.FromSpot(resource);
    }

    // As the lighting shader computes it.
    private static float Effect(LightData data, float angle)
        => Math.Clamp((Cos(angle) - data.OuterCutoff) / (data.InnerCutoff - data.OuterCutoff), 0f, 1f);

    private static float Cos(float degrees) => MathF.Cos(degrees * MathF.PI / 180f);
}
