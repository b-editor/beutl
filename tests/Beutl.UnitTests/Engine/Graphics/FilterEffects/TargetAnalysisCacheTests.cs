using Beutl.Graphics.Effects;

namespace Beutl.UnitTests.Engine.Graphics.FilterEffects;

// Effects that find something in their targets, such as an outline, keep it in a TargetAnalysisCache for as long as the
// renderer can tell a target holds what it held. Only that identity decides: nothing is kept to compare pixels with.
[TestFixture]
public sealed class TargetAnalysisCacheTests
{
    private sealed record Identity(int Frame);

    private sealed class Found : IDisposable
    {
        public bool IsDisposed { get; private set; }

        public void Dispose() => IsDisposed = true;
    }

    private static Func<Found> NotAnalysed
        => static () => throw new AssertionException("the target was analysed again");

    // The renderer makes a new identity for every frame, so an equal one is the one the target had.
    [Test]
    public void A_target_with_an_equal_identity_is_not_analysed_again()
    {
        using var cache = new TargetAnalysisCache<Found>();

        Found first = cache.GetOrAnalyze(0, new Identity(1), () => new Found());
        Found second = cache.GetOrAnalyze(0, new Identity(1), NotAnalysed);

        Assert.Multiple(() =>
        {
            Assert.That(second, Is.SameAs(first));
            Assert.That(first.IsDisposed, Is.False);
            Assert.That(cache.Analyses, Is.EqualTo(1));
        });
    }

    [Test]
    public void A_target_with_another_identity_is_analysed_again_and_what_it_had_is_disposed()
    {
        using var cache = new TargetAnalysisCache<Found>();

        Found first = cache.GetOrAnalyze(0, new Identity(1), () => new Found());
        Found second = cache.GetOrAnalyze(0, new Identity(2), () => new Found());

        Assert.Multiple(() =>
        {
            Assert.That(second, Is.Not.SameAs(first));
            Assert.That(first.IsDisposed, Is.True);
            Assert.That(second.IsDisposed, Is.False);
            Assert.That(cache.Analyses, Is.EqualTo(2));
        });
    }

    // Without an identity the renderer cannot tell what a target holds, so what was found in it is never used again.
    [Test]
    public void A_target_without_an_identity_is_analysed_every_time()
    {
        using var cache = new TargetAnalysisCache<Found>();

        Found first = cache.GetOrAnalyze(0, null, () => new Found());
        Found second = cache.GetOrAnalyze(0, null, () => new Found());
        Found third = cache.GetOrAnalyze(0, new Identity(1), () => new Found());

        Assert.Multiple(() =>
        {
            Assert.That(second, Is.Not.SameAs(first));
            Assert.That(third, Is.Not.SameAs(second));
            Assert.That(first.IsDisposed && second.IsDisposed, Is.True);
            Assert.That(cache.Analyses, Is.EqualTo(3));
        });
    }

    [Test]
    public void Each_target_keeps_its_own_and_those_past_the_count_are_dropped()
    {
        using var cache = new TargetAnalysisCache<Found>();

        Found first = cache.GetOrAnalyze(0, new Identity(1), () => new Found());
        Found second = cache.GetOrAnalyze(1, new Identity(1), () => new Found());
        Assert.That(cache.GetOrAnalyze(0, new Identity(1), NotAnalysed), Is.SameAs(first));
        Assert.That(cache.GetOrAnalyze(1, new Identity(1), NotAnalysed), Is.SameAs(second));

        cache.Trim(1);

        Assert.Multiple(() =>
        {
            Assert.That(second.IsDisposed, Is.True);
            Assert.That(cache.GetOrAnalyze(0, new Identity(1), NotAnalysed), Is.SameAs(first));
            Assert.That(cache.GetOrAnalyze(1, new Identity(1), () => new Found()), Is.Not.SameAs(second));
            Assert.That(cache.Analyses, Is.EqualTo(3));
        });
    }

    [Test]
    public void Disposing_the_cache_disposes_what_it_holds()
    {
        var cache = new TargetAnalysisCache<Found>();
        Found first = cache.GetOrAnalyze(0, new Identity(1), () => new Found());
        // A target past the end leaves the ones between without an entry.
        Found third = cache.GetOrAnalyze(2, new Identity(1), () => new Found());

        cache.Dispose();

        Assert.That(first.IsDisposed && third.IsDisposed, Is.True);
    }
}
