using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Media;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

[TestFixture]
public sealed class MappedInputReadbackIntentTests
{
    [Test]
    public void DeliveryReadbackFailureFailsRegardlessOfTheWorkingScaleCeiling()
    {
        Assert.That(
            () =>
                CustomFilterEffectContext.ThrowIfDeliveryReadbackFailure(
                    RenderIntent.Delivery,
                    new PixelRect(0, 0, 4, 3)
                ),
            Throws
                .TypeOf<InvalidOperationException>()
                .With.Message.Contains("4x3 px")
                .And.Message.Contains("delivery render fails")
        );
    }

    [Test]
    public void PreviewReadbackFailureDegradesRegardlessOfTheWorkingScaleCeiling()
    {
        Assert.That(
            () =>
                CustomFilterEffectContext.ThrowIfDeliveryReadbackFailure(
                    RenderIntent.Preview,
                    new PixelRect(0, 0, 4, 3)
                ),
            Throws.Nothing
        );
    }

    [TestCase(RenderIntent.Preview)]
    [TestCase(RenderIntent.Delivery)]
    public void UnreadableSourceSkipsTheShaderAndDropsThePreviewFrame(RenderIntent intent)
    {
        using var factory = new FailureTestTargetFactory();
        using var pool = new RenderTargetPool(factory);
        using RenderTargetLeaseSession session = pool.BeginSession(intent);
        using RenderTarget unreadable = RenderTarget.CreateNull(4, 3);
        using var targets = new EffectTargets { new EffectTarget(unreadable, new Rect(0, 0, 4, 3)) };
        CustomFilterEffectContext context = CreateContext(targets, intent, session);
        using EffectTarget destination = context.CreateTargetLike(targets[0]);
        bool ran = false;
        bool Sample() => context.UseMappedInputShader(targets[0], destination, 0, (_, _) => ran = true);

        if (intent == RenderIntent.Delivery)
            Assert.That(
                Sample,
                Throws.TypeOf<InvalidOperationException>().With.Message.Contains("delivery render fails")
            );
        else
            Assert.That(Sample(), Is.False);

        Assert.Multiple(() =>
        {
            Assert.That(ran, Is.False);
            Assert.That(session.ContentDropObserved, Is.EqualTo(intent == RenderIntent.Preview));
        });
    }

    [Test]
    public void PreviewReplacementAllocationFailureKeepsTheSource()
    {
        using EffectTarget source = CreateUnallocatableSourceTarget();
        using var targets = new EffectTargets { source.Clone() };
        var context = CreateContext(targets, RenderIntent.Preview);
        EffectTarget original = targets[0];
        using EffectTarget replacement = context.CreateTargetLike(original);

        Assert.That(replacement.IsEmpty, Is.True);
        Assert.That(targets[0], Is.SameAs(original));
        Assert.That(original.RenderTarget, Is.Not.Null);
    }

    [Test]
    public void DeliveryReplacementAllocationFailureIncludesTheDeviceFootprint()
    {
        using EffectTarget source = CreateUnallocatableSourceTarget();
        using var targets = new EffectTargets { source.Clone() };
        var context = CreateContext(targets, RenderIntent.Delivery);
        EffectTarget original = targets[0];

        Assert.That(
            () => context.CreateTargetLike(original),
            Throws
                .TypeOf<InvalidOperationException>()
                .With.Message.Contains($"{int.MaxValue}x3 px")
                .And.Message.Contains("delivery render fails")
        );
        Assert.That(targets[0], Is.SameAs(original));
        Assert.That(original.RenderTarget, Is.Not.Null);
    }

    [Test]
    public void DeliveryUnmaterializedSourceIsALegitimateSkip()
    {
        using var targets = new EffectTargets { new EffectTarget() };
        var context = CreateContext(targets, RenderIntent.Delivery);
        using EffectTarget replacement = context.CreateTargetLike(targets[0]);

        Assert.That(replacement.IsEmpty, Is.True);
    }

    [Test]
    public void LayerEffectPreviewAllocationFailureKeepsTheSource()
    {
        using var factory = new FailureTestTargetFactory(failAt: 0);
        using var pool = new RenderTargetPool(factory);
        using RenderTargetLeaseSession session = pool.BeginSession(RenderIntent.Preview);
        var bounds = new Rect(0, 0, 1, 1);
        using var source = new CpuRenderTarget(new PixelSize(1, 1));
        using var targets = new EffectTargets { new EffectTarget(source, bounds) };
        EffectTarget original = targets[0];

        Assert.That(
            () => ApplyCustomDirect(new LayerEffect(), bounds, targets, RenderIntent.Preview, session),
            Throws.Nothing
        );
        Assert.That(factory.CreateCalls, Is.EqualTo(1));
        Assert.That(targets[0], Is.SameAs(original));
        Assert.That(original.RenderTarget, Is.Not.Null);
    }

    private static void ApplyCustomDirect(
        FilterEffect effect,
        Rect bounds,
        EffectTargets targets,
        RenderIntent intent,
        RenderTargetLeaseSession session
    )
    {
        using FilterEffect.Resource resource = effect.ToResource(CompositionContext.Default);
        using var recording = new FilterEffectContext(bounds, outputScale: 1f, workingScale: 1f);
        recording.ApplyTransactional(resource);
        IFEItem_Custom item = recording.GetOrderedItems().OfType<IFEItem_Custom>().Single();
        item.Accepts(CreateContext(targets, intent, session));
    }

    private static CustomFilterEffectContext CreateContext(
        EffectTargets targets,
        RenderIntent intent,
        RenderTargetLeaseSession? session = null
    ) =>
        new(
            targets,
            new FilterEffectExecutionSettings(intent, RenderRequestPurpose.Auxiliary)
            {
                OutputScale = 1f,
                WorkingScale = 1f,
                MaxWorkingScale = 1f,
                RenderTargetLeaseSession = session,
            }
        );

    private static EffectTarget CreateUnallocatableSourceTarget()
    {
        using var target = new CpuRenderTarget(new PixelSize(int.MaxValue, 3));
        return new EffectTarget(target, new Rect(0, 0, 4, 3));
    }

    private sealed class CpuRenderTarget(PixelSize size)
        : RenderTarget(
            SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(1, 1))
                ?? throw new InvalidOperationException("Could not create a test surface."),
            size.Width,
            size.Height
        );
}
