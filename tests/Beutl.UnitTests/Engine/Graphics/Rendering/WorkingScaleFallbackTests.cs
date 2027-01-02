using Beutl.Graphics.Rendering;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

[TestFixture]
public sealed class WorkingScaleFallbackTests
{
    [Test]
    public void AFinerScaleIsTriedAgain_OnceTheFramesShrankEnough()
    {
        var fallback = new WorkingScaleFallback(4, maximumBytes: 100);
        Draw(fallback, first: 0, drawnAt: 2, peak: 80, 200, 110);

        Assert.That(fallback.First, Is.EqualTo(2));
        // 110 * 76 / 80 bytes are still too many, 110 * 70 / 80 are not.
        Draw(fallback, first: 2, drawnAt: 2, peak: 76);
        Assert.That(fallback.First, Is.EqualTo(2));
        Draw(fallback, first: 2, drawnAt: 2, peak: 70);
        Assert.That(fallback.First, Is.EqualTo(1));
        // The finest scale needs twice the limit still.
        Draw(fallback, first: 1, drawnAt: 1, peak: 90);
        Assert.That(fallback.First, Is.EqualTo(1));
    }

    [Test]
    public void TheCoarsestScaleIsTried_ThoughItFailedToo()
    {
        var fallback = new WorkingScaleFallback(2, maximumBytes: 100);
        fallback.Failed(0, 400);
        fallback.Failed(1, 200);

        Assert.That(fallback.First, Is.EqualTo(1));
    }

    [Test]
    public void AnEmptyFrame_StartsOverAtTheFinestScale()
    {
        var fallback = new WorkingScaleFallback(3, maximumBytes: 100);
        Draw(fallback, first: 0, drawnAt: 1, peak: 50, 110);
        Draw(fallback, first: 1, drawnAt: 1, peak: 0);

        Assert.That(fallback.First, Is.Zero);
    }

    private static void Draw(WorkingScaleFallback fallback, int first, int drawnAt, long peak, params double[] refusals)
    {
        Assert.That(fallback.First, Is.EqualTo(first));
        for (int i = 0; i < refusals.Length; i++)
            fallback.Failed(first + i, refusals[i]);
        fallback.Succeeded(first, drawnAt, peak);
    }
}
