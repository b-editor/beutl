using System.Runtime.CompilerServices;
using Beutl.Graphics;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics;

[TestFixture]
[NonParallelizable]
public sealed class SurfaceSnapshotTests
{
    [Test]
    public void LeakedLeaseDoesNotRetainItsSnapshotWhileTheSurfaceIsAlive()
    {
        using SKSurface surface = CreateSurface();
        WeakReference reference = TakeLeaked(surface);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.That(reference.IsAlive, Is.False);
        GC.KeepAlive(surface);
    }

    [Test]
    public void DisposedLeaseDoesNotRetainItsSnapshot()
    {
        using SKSurface surface = CreateSurface();
        WeakReference reference = TakeAndDispose(surface);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.That(reference.IsAlive, Is.False);
        GC.KeepAlive(surface);
    }

    [Test]
    public void LeasesOfOneSurfaceShareTheSnapshotUntilTheLastIsDisposed()
    {
        using SKSurface surface = CreateSurface();
        SKImage image;
        using (SurfaceSnapshot.Lease outer = SurfaceSnapshot.Take(surface))
        {
            image = outer.Image;
            using (SurfaceSnapshot.Lease inner = SurfaceSnapshot.Take(surface))
            {
                Assert.That(inner.Image, Is.SameAs(image));
                Assert.That(inner.Image.Handle, Is.Not.EqualTo(nint.Zero));
            }

            Assert.That(outer.Image, Is.SameAs(image));
            Assert.That(outer.Image.Handle, Is.Not.EqualTo(nint.Zero));
        }

        Assert.That(image.Handle, Is.EqualTo(nint.Zero));
    }

    private static SKSurface CreateSurface()
    {
        SKSurface surface = SKSurface.Create(
            new SKImageInfo(4, 4, SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("SKSurface.Create returned null.");
        surface.Canvas.Clear(SKColors.Red);
        return surface;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference TakeLeaked(SKSurface surface)
    {
        SurfaceSnapshot.Lease lease = SurfaceSnapshot.Take(surface);
        return new WeakReference(lease.Image);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference TakeAndDispose(SKSurface surface)
    {
        using SurfaceSnapshot.Lease lease = SurfaceSnapshot.Take(surface);
        return new WeakReference(lease.Image);
    }
}
