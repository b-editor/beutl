using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.Rendering;

public class SnapshotBackdropRenderNode : RenderNode, IBackdrop, IBuiltInBackdropCaptureSink
{
    private BackdropCapture? _fallback;
    private RenderTarget? _spareGpuTarget;

    public override void Process(RenderNodeContext context)
    {
        context.DisableRenderCache();
        context.Publish(context.BuiltInBackdropCapture(this));
    }

    public void Draw(ImmediateCanvas canvas)
    {
        BackdropCapture? fallback = Volatile.Read(ref _fallback);
        if (fallback is null)
            return;

        if (fallback.GpuTarget is { IsDisposed: false } gpuTarget)
        {
            if (canvas.CanDrawGpuTargetDirectly(gpuTarget))
            {
                if (fallback.Density == 1f)
                {
                    canvas.DrawRenderTargetWithoutFlush(gpuTarget, default);
                }
                else
                {
                    var dest = new Rect(
                        0,
                        0,
                        gpuTarget.Width / fallback.Density,
                        gpuTarget.Height / fallback.Density);
                    canvas.DrawRenderTargetScaledWithoutFlush(gpuTarget, dest);
                }

                return;
            }

            using Bitmap snapshot = gpuTarget.Snapshot();
            DrawBitmapFallback(canvas, snapshot, fallback.Density);
            return;
        }

        if (fallback.Bitmap is { IsDisposed: false } bitmap)
        {
            DrawBitmapFallback(canvas, bitmap, fallback.Density);
        }
    }

    private static void DrawBitmapFallback(ImmediateCanvas canvas, Bitmap bitmap, float density)
    {
        // Un-scale by the capture's density, not the replay canvas's density.
        if (density == 1f)
        {
            canvas.DrawBitmap(bitmap, Brushes.Resource.White, null);
        }
        else
        {
            var dest = new Rect(
                0,
                0,
                bitmap.Width / density,
                bitmap.Height / density);
            canvas.DrawBitmapScaled(bitmap, dest, Brushes.Resource.White);
        }
    }

    internal RenderTarget? AcquireStagingGpuTarget(int width, int height, GRRecordingContext context)
    {
        if (IsDisposed)
            return null;

        RenderTarget? spare = Interlocked.Exchange(ref _spareGpuTarget, null);
        if (spare is not null)
        {
            if (!spare.IsDisposed
                && spare.Width == width
                && spare.Height == height
                && spare.RawValue.Context is { } spareContext
                && spareContext.Handle == context.Handle)
            {
                return spare;
            }

            spare.Dispose();
        }

        return RenderTarget.Create(width, height);
    }

    internal void ReturnUnusedStagingGpuTarget(RenderTarget target)
    {
        if (IsDisposed || target.IsDisposed)
        {
            target.Dispose();
            return;
        }

        if (Interlocked.CompareExchange(ref _spareGpuTarget, target, null) is not null)
        {
            target.Dispose();
        }
    }

    internal bool TryCommitGpuBackdropCapture(RenderTarget gpuTarget, float density)
    {
        ArgumentNullException.ThrowIfNull(gpuTarget);
        if (IsDisposed)
            return false;

        if (!float.IsFinite(density) || density <= 0f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(density),
                density,
                "Capture density must be positive and finite.");
        }

        var next = new BackdropCapture(Bitmap: null, gpuTarget, density);
        BackdropCapture? previous = Interlocked.Exchange(ref _fallback, next);
        ReleaseReplacedFallback(previous);
        return true;
    }

    bool IBuiltInBackdropCaptureSink.TryCommitBackdropCapture(Bitmap bitmap, float density)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (IsDisposed)
            return false;

        if (!float.IsFinite(density) || density <= 0f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(density),
                density,
                "Capture density must be positive and finite.");
        }

        var next = new BackdropCapture(bitmap, GpuTarget: null, density);
        BackdropCapture? previous = Interlocked.Exchange(ref _fallback, next);
        ReleaseReplacedFallback(previous);
        return true;
    }

    private void ReleaseReplacedFallback(BackdropCapture? previous)
    {
        if (previous is null)
            return;

        previous.Bitmap?.Dispose();
        if (previous.GpuTarget is { } prevGpu)
            ReturnUnusedStagingGpuTarget(prevGpu);
    }

    protected override void OnDispose(bool disposing)
    {
        base.OnDispose(disposing);
        BackdropCapture? previous = Interlocked.Exchange(ref _fallback, null);
        previous?.Dispose();
        RenderTarget? spare = Interlocked.Exchange(ref _spareGpuTarget, null);
        spare?.Dispose();
    }

    private sealed record BackdropCapture(Bitmap? Bitmap, RenderTarget? GpuTarget, float Density) : IDisposable
    {
        public void Dispose()
        {
            Bitmap?.Dispose();
            GpuTarget?.Dispose();
        }
    }
}
