using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.Rendering;

public class SnapshotBackdropRenderNode : RenderNode, IBackdrop, IBuiltInBackdropCaptureSink
{
    private readonly Lock _sync = new();
    private BackdropCapture? _fallback;
    private RenderTarget? _spareGpuTarget;
    private bool _disposed;

    public override void Process(RenderNodeContext context)
    {
        context.DisableRenderCache();
        context.Publish(context.BuiltInBackdropCapture(this));
    }

    public void Draw(ImmediateCanvas canvas)
    {
        RenderTarget? gpuCopy = null;
        Bitmap? bitmap = null;
        float density;
        lock (_sync)
        {
            if (_disposed || _fallback is not { } fallback)
                return;

            density = fallback.Density;
            if (fallback.GpuTarget is { IsDisposed: false } gpuTarget)
            {
                gpuCopy = gpuTarget.ShallowCopy();
            }
            else if (fallback.Bitmap is { IsDisposed: false } cpuBitmap)
            {
                bitmap = cpuBitmap;
            }
            else
            {
                return;
            }
        }

        if (gpuCopy is not null)
        {
            try
            {
                if (canvas.CanDrawGpuTargetDirectly(gpuCopy))
                {
                    if (density == 1f)
                    {
                        canvas.DrawRenderTargetWithoutFlush(gpuCopy, default);
                    }
                    else
                    {
                        var dest = new Rect(
                            0,
                            0,
                            gpuCopy.Width / density,
                            gpuCopy.Height / density);
                        canvas.DrawRenderTargetScaledWithoutFlush(gpuCopy, dest);
                    }

                    return;
                }

                using Bitmap snapshot = gpuCopy.SnapshotOnOwningDispatcher();
                DrawBitmapFallback(canvas, snapshot, density);
                return;
            }
            finally
            {
                gpuCopy.Dispose();
            }
        }

        if (bitmap is { IsDisposed: false })
        {
            DrawBitmapFallback(canvas, bitmap, density);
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
        RenderTarget? spare;
        lock (_sync)
        {
            if (_disposed || IsDisposed)
                return null;

            spare = _spareGpuTarget;
            _spareGpuTarget = null;
        }

        if (spare is not null)
        {
            if (!spare.IsDisposed
                && !spare.SharesSurfaceOwnership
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
        bool shouldDispose = false;
        lock (_sync)
        {
            if (_disposed
                || IsDisposed
                || target.IsDisposed
                || target.SharesSurfaceOwnership
                || _spareGpuTarget is not null)
            {
                shouldDispose = true;
            }
            else
            {
                _spareGpuTarget = target;
            }
        }

        if (shouldDispose)
            target.Dispose();
    }

    internal bool TryCommitGpuBackdropCapture(RenderTarget gpuTarget, float density)
    {
        ArgumentNullException.ThrowIfNull(gpuTarget);
        if (!float.IsFinite(density) || density <= 0f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(density),
                density,
                "Capture density must be positive and finite.");
        }

        return TryCommitCapture(new BackdropCapture(Bitmap: null, gpuTarget, density));
    }

    bool IBuiltInBackdropCaptureSink.TryCommitBackdropCapture(Bitmap bitmap, float density)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (!float.IsFinite(density) || density <= 0f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(density),
                density,
                "Capture density must be positive and finite.");
        }

        return TryCommitCapture(new BackdropCapture(bitmap, GpuTarget: null, density));
    }

    private bool TryCommitCapture(BackdropCapture next)
    {
        Bitmap? bitmapToDispose = null;
        RenderTarget? gpuToDispose = null;
        lock (_sync)
        {
            if (_disposed || IsDisposed)
                return false;

            BackdropCapture? previous = _fallback;
            _fallback = next;
            if (previous is not null)
            {
                bitmapToDispose = previous.Bitmap;
                if (previous.GpuTarget is { } prevGpu)
                {
                    if (!prevGpu.IsDisposed
                        && !prevGpu.SharesSurfaceOwnership
                        && _spareGpuTarget is null)
                    {
                        _spareGpuTarget = prevGpu;
                    }
                    else
                    {
                        gpuToDispose = prevGpu;
                    }
                }
            }
        }

        bitmapToDispose?.Dispose();
        gpuToDispose?.Dispose();
        return true;
    }

    protected override void OnDispose(bool disposing)
    {
        base.OnDispose(disposing);
        BackdropCapture? previous;
        RenderTarget? spare;
        lock (_sync)
        {
            _disposed = true;
            previous = _fallback;
            _fallback = null;
            spare = _spareGpuTarget;
            _spareGpuTarget = null;
        }

        previous?.Dispose();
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
