using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

[TestFixture]
public class OpacityColorFilterCacheTests
{
    [Test]
    public void PushDirectOpacity_EvictingActiveOuterFilter_RemainsValidUntilPop()
    {
        using var target = new CpuRenderTarget(new PixelSize(16, 16));
        using var canvas = new ImmediateCanvas(target, RenderIntent.Preview);

        // Hold an active outer direct-opacity filter across > 256 distinct fade opacities that force LRU eviction.
        using (canvas.PushDirectOpacity(0.5f))
        {
            for (int i = 1; i <= 320; i++)
            {
                float transient = i / 321f;
                using (canvas.PushDirectOpacity(transient))
                {
                    canvas.DrawRectangle(new Rect(0, 0, 4, 4), Brushes.Resource.White, null);
                }
            }

            // Outer filter must still be alive and produce ~0.5 alpha on white over transparent.
            canvas.Clear(Colors.Transparent);
            canvas.DrawRectangle(new Rect(0, 0, 16, 16), Brushes.Resource.White, null);
        }

        using Bitmap snap = target.Snapshot();
        ReadOnlySpan<ushort> row = snap.GetRow<ushort>(8);
        float alpha = (float)BitConverter.UInt16BitsToHalf(row[8 * 4 + 3]);
        Assert.That(alpha, Is.EqualTo(0.5f).Within(0.02f));
    }

    [Test]
    public async Task PushDirectOpacity_ConcurrentThreadsEvictingCache_DoNotFault()
    {
        Task[] workers = Enumerable
            .Range(0, 4)
            .Select(workerId =>
                Task.Run(() =>
                {
                    using var target = new CpuRenderTarget(new PixelSize(8, 8));
                    using var canvas = ImmediateCanvas.CreateExecutorManaged(
                        target,
                        density: 1f,
                        maxWorkingScale: float.PositiveInfinity,
                        logicalSize: new Size(8, 8),
                        intent: RenderIntent.Preview
                    );
                    for (int i = 1; i <= 400; i++)
                    {
                        float opacity = ((workerId * 97 + i) % 350 + 1) / 351f;
                        using (canvas.PushDirectOpacity(opacity))
                        {
                            canvas.DrawRectangle(new Rect(0, 0, 8, 8), Brushes.Resource.White, null);
                        }
                    }
                })
            )
            .ToArray();

        await Task.WhenAll(workers);
    }
}
