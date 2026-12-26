using Beutl.Graphics.Backend;
using Beutl.Graphics.Backend.Composite;
using Beutl.Graphics.Backend.Vulkan;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Media;
using Beutl.Threading;
using SkiaSharp;

namespace Beutl.Graphics.Rendering;

public partial class RenderTarget : IDisposable
{
    private static Func<IGraphicsContext?> s_allocationContext = GraphicsContextFactory.GetOrCreateShared;

    // Why the last Create on this thread returned null, which the allocation error carries (#3285).
    [ThreadStatic]
    private static (int Width, int Height, Exception Reason)? t_lastRefusal;

    private readonly SKSurfaceCounter<SKSurface> _surface;
    private readonly SKSurfaceCounter<ITexture2D>? _texture;
    private readonly Dispatcher? _dispatcher;
    private bool _hasTransparentContents;

    private RenderTarget(
        SKSurfaceCounter<SKSurface> surface,
        int width,
        int height,
        SKSurfaceCounter<ITexture2D>? texture = null,
        RenderTargetPixelFormat? knownPixelFormat = null
    )
        : this(surface, width, height, texture, knownPixelFormat, Dispatcher.Current) { }

    private RenderTarget(
        SKSurfaceCounter<SKSurface> surface,
        int width,
        int height,
        SKSurfaceCounter<ITexture2D>? texture,
        RenderTargetPixelFormat? knownPixelFormat,
        Dispatcher? dispatcher
    )
    {
        _surface = surface;
        Width = width;
        Height = height;
        _texture = texture;
        KnownPixelFormat = knownPixelFormat;
        _dispatcher = dispatcher;
    }

    /// <summary>
    /// For subclasses (custom allocations / test doubles). Wraps a raw <paramref name="surface"/>
    /// with no shared texture. The surface is released by <see cref="Dispose()"/> unless a
    /// subclass overrides it.
    /// </summary>
    protected RenderTarget(SKSurface surface, int width, int height)
        : this(new SKSurfaceCounter<SKSurface>(surface), width, height) { }

    ~RenderTarget()
    {
        Dispose(disposing: false);
    }

    internal SKSurface Value
    {
        get
        {
            SKSurface surface = RawValue;
            ITexture2D? texture = _texture?.Value;
            if (texture is ITransparentClearableTexture { HasTransparentContents: true })
            {
                // Value exposes the mutable Skia surface directly. Submit a pending transparent
                // initialization before an unwrapped Canvas operation can overtake that clear.
                texture.PrepareForSkiaRendering();
            }
            _hasTransparentContents = false;
            return surface;
        }
    }

    internal SKSurface RawValue =>
        !IsDisposed ? _surface.Value! : throw new ObjectDisposedException(nameof(RenderTarget));

    public int Width { get; }

    public int Height { get; }

    private int _disposeState;
    public bool IsDisposed
    {
        get => Volatile.Read(ref _disposeState) != 0;
        protected set => Volatile.Write(ref _disposeState, value ? 1 : 0);
    }

    /// <summary>
    /// Whether another live holder shares this instance's backing-surface reference count, so
    /// <see cref="Dispose()"/> drops only this reference instead of releasing the surface.
    /// </summary>
    internal bool SharesSurfaceOwnership => _surface.RefCount > 1;

    internal ITexture2D? Texture => _texture?.Value;

    // Only the engine's own surface creation paths can establish this without reading pixels.
    // Arbitrary surfaces supplied by subclasses and null targets still need format validation.
    internal RenderTargetPixelFormat? KnownPixelFormat { get; }

    /// <summary>
    /// Whether <see cref="Create"/> would attach a new target to a graphics context rather than raster it on
    /// the CPU.
    /// </summary>
    /// <remarks>
    /// Only the render thread attaches, because Skia's GPU context is thread-affine; elsewhere the target is rastered
    /// on the CPU. The resolvers and <see cref="Create"/> all read this, so a budget and its allocation agree.
    /// </remarks>
    internal static bool CreateAttachesToGraphicsContext => RenderThread.Dispatcher.CheckAccess();

    /// <summary>
    /// The context <see cref="Create"/> would attach a new target to out of <paramref name="sharedContext"/>,
    /// or <see langword="null"/> when it would raster that target on the CPU instead.
    /// </summary>
    /// <param name="sharedContext">The shared context that applies where one is reached at all.</param>
    internal static IGraphicsContext? ResolveCreationContext(IGraphicsContext? sharedContext) =>
        CreateAttachesToGraphicsContext ? sharedContext : null;

    /// <summary>
    /// The context <see cref="Create"/> would attach a new target to, building one where none is installed
    /// yet, or <see langword="null"/> when it would raster that target on the CPU instead.
    /// </summary>
    /// <remarks>
    /// <see cref="ResolveCreationContext"/> answers out of a context a caller already holds, which before any
    /// GPU work has happened is none at all - and a budget taken from that measures against the engine
    /// ceiling while the allocation right behind it builds a device that may attach less. This asks the same
    /// question <see cref="Create"/> does, so the two cannot answer differently.
    /// </remarks>
    internal static IGraphicsContext? ResolveCreationContextForAllocation() =>
        CreateAttachesToGraphicsContext ? s_allocationContext() : null;

    /// <summary>Installs <paramref name="replacement"/> as the context creator, reporting what it replaced.</summary>
    /// <remarks>
    /// The production creator builds a real device on whatever GPU the suite runs on, so standing in for it
    /// is the only way to pin a sub-ceiling device - and a refusal taken before the allocator is reached
    /// cannot be observed any other way, because nothing allocates for it to have refused.
    /// </remarks>
    internal static Func<IGraphicsContext?> ExchangeAllocationContext(Func<IGraphicsContext?> replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        Func<IGraphicsContext?> previous = s_allocationContext;
        s_allocationContext = replacement;
        return previous;
    }

    /// <summary>
    /// Allocates a render target, or answers <see langword="null"/> when it cannot be made.
    /// </summary>
    /// <remarks>
    /// The calling thread decides the path: on the render thread the target attaches to the shared context and is
    /// bounded by the device, and on any other thread it is rastered on the CPU.
    /// </remarks>
    /// <returns>
    /// The allocated target, or <see langword="null"/> where the extent, the device or the backend refused it.
    /// </returns>
    /// <exception cref="OperationCanceledException">
    /// The render was cancelled. A cancellation is not a refusal, so it propagates and the abandoned request unwinds.
    /// </exception>
    public static RenderTarget? Create(int width, int height)
    {
        t_lastRefusal = null;
        try
        {
            ITexture2D? sharedTexture = null;

            // Asking for the shared context is itself render-thread-bound, so which path runs has to be
            // settled before GetOrCreateShared is reached rather than by what it answers.
            IGraphicsContext? context = CreateAttachesToGraphicsContext ? s_allocationContext() : null;

            SKSurface? surface;
            if (context != null)
            {
                // A driver does not report an over-limit attachment as a failed allocation: SwiftShader
                // builds a framebuffer past its own limit and answers success, MoltenVK aborts the process
                // on a Metal assertion. Neither reaches the catch below, so the extent has to be refused
                // before the allocator is asked. The budget is taken from this context rather than from
                // BufferBudgetScope.Allocation, which would resolve a second one that may answer differently.
                var deviceSize = new PixelSize(width, height);
                if (!BufferDimensionBudget.ForDevice(context).Fits(deviceSize))
                    return Refuse(
                        width,
                        height,
                        new InvalidOperationException("The device cannot attach a target this large.")
                    );

                surface = CreateSharedSurface(context, width, height, out sharedTexture);
            }
            else
            {
                surface = SKSurface.Create(
                    new SKImageInfo(
                        width,
                        height,
                        SKColorType.RgbaF16,
                        SKAlphaType.Premul,
                        SKColorSpace.CreateSrgbLinear()
                    )
                );
            }

            if (surface == null)
                return Refuse(width, height, new InvalidOperationException("Skia made no surface for the target."));

            // Skia refcounts the surface itself and only borrows the image behind it, so the
            // backend texture is the one resource that can outlive its last managed reference.
            var textureRef =
                sharedTexture != null
                    ? new SKSurfaceCounter<ITexture2D>(
                        sharedTexture,
                        deferRelease: true,
                        approximateBytes: (long)width * height * 8
                    )
                    : null;

            var result = new RenderTarget(
                new SKSurfaceCounter<SKSurface>(surface),
                width,
                height,
                textureRef,
                context is null or VulkanContext or CompositeContext
                    ? RenderTargetPixelFormat.LinearPremultipliedRgba16Float
                    : null
            );
            try
            {
                if (!result.HasTransparentContents)
                    result.ClearToTransparent();
            }
            catch
            {
                // The clear submits to the device, so it is the step that fails when the device is
                // already lost - the one time a caller retries every frame. Degrading to null without
                // releasing what the target owns strands a surface and an image per attempt until a
                // finalizer runs, which is the worst moment to be leaking device memory.
                result.Dispose();
                throw;
            }

            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A device that is lost, or one that declines the allocation, surfaces as whatever the driver
            // and the Skia binding raise, so the refusal cannot be caught by type.
            return Refuse(width, height, ex);
        }
    }

    private static RenderTarget? Refuse(int width, int height, Exception reason)
    {
        t_lastRefusal = (width, height, reason);
        return null;
    }

    internal static RenderTarget? CreateUnpooled(PixelSize deviceSize, RenderTargetLeaseSession? session) =>
        session is null ? Create(deviceSize.Width, deviceSize.Height) : session.TryCreateUnpooled(deviceSize);

    internal void TrackLiveBytes(RenderTargetLeaseSession session, long byteSize) =>
        _surface.TrackLiveBytes(session, byteSize);

    // Why the last Create of this size on this thread returned null, if it did; taking it clears it.
    internal static Exception? TakeRefusalReason(PixelSize size)
    {
        (int Width, int Height, Exception Reason)? refusal = t_lastRefusal;
        t_lastRefusal = null;
        return refusal is { } last && last.Width == size.Width && last.Height == size.Height ? last.Reason : null;
    }

    /// <summary>
    /// Creates the backend texture and its Skia surface, releasing both when initialization fails.
    /// </summary>
    /// <remarks>
    /// The backend texture has no finalizer, so escaping this method before the texture reaches a
    /// <see cref="RenderTarget"/> strands its image, view and device memory for the life of the process.
    /// </remarks>
    /// <returns>
    /// The surface wrapping a new backend texture, or <see langword="null"/> when the backend declined to
    /// wrap it, in which case the texture has already been released.
    /// </returns>
    internal static SKSurface? CreateSharedSurface(
        IGraphicsContext context,
        int width,
        int height,
        out ITexture2D? texture
    )
    {
        ITexture2D createdTexture = context.CreateTexture2D(width, height, TextureFormat.RGBA16Float);
        texture = createdTexture;
        SKSurface? surface = null;
        try
        {
            surface = createdTexture.CreateSkiaSurface();
            if (surface is null)
            {
                // The backend texture is the one resource here that outlives its last managed reference, so
                // a wrap the driver declined has to release it rather than leave it to a finalizer.
                createdTexture.Dispose();
                texture = null;
                return null;
            }

            // Surface wrapping marks Skia access. Record initialization afterwards so an
            // untouched snapshot still observes and submits the backend clear.
            if (createdTexture is ITransparentClearableTexture clearableTexture)
                clearableTexture.ClearToTransparent();

            return surface;
        }
        catch
        {
            // The surface only borrows the backend image, so it has to go first — the same order
            // Release uses.
            try
            {
                surface?.Dispose();
            }
            finally
            {
                createdTexture.Dispose();
            }

            throw;
        }
    }

    public static RenderTarget CreateNull(int width, int height)
    {
        var surface = SKSurface.CreateNull(width, height);
        return new RenderTarget(new SKSurfaceCounter<SKSurface>(surface), width, height);
    }

    public static RenderTarget GetRenderTarget(ImmediateCanvas canvas)
    {
        canvas.VerifyAccess();
        return canvas._renderTarget.ShallowCopy();
    }

    public Bitmap Snapshot()
    {
        VerifyAccess();
        PrepareForSampling(RenderTargetSamplingIntent.CpuReadback);
        var result = CreateUninitializedSnapshotBitmap();
        return ReadInto(result);
    }

    /// <summary>
    /// Reads the current surface directly into a one-byte-per-pixel alpha bitmap.
    /// </summary>
    /// <remarks>
    /// The GPU backend converts the render target's RgbaF16 pixels to Alpha8 during readback, so
    /// callers that inspect only coverage avoid transferring and converting the color channels.
    /// This is a synchronous CPU readback and waits for submitted rendering to complete.
    /// </remarks>
    public Bitmap SnapshotAlpha()
    {
        VerifyAccess();
        PrepareForSampling(RenderTargetSamplingIntent.CpuReadback);
        var result = Bitmap.CreateUninitialized(
            Width,
            Height,
            BitmapColorType.Alpha8,
            BitmapAlphaType.Premul,
            BitmapColorSpace.LinearSrgb
        );
        return ReadInto(result);
    }

    /// <summary>
    /// Fills a bitmap this method owns, releasing it if the readback fails.
    /// </summary>
    /// <remarks>
    /// A failed readback is a device-loss symptom retried per frame, so the bitmap is released rather than left to a
    /// finalizer. <see cref="SnapshotInto(Bitmap)"/> does not go through here: its destination is the caller's.
    /// </remarks>
    private Bitmap ReadInto(Bitmap result)
    {
        try
        {
            ReadPixelsInto(result);
        }
        catch
        {
            result.Dispose();
            throw;
        }

        return result;
    }

    /// <summary>
    /// Allocates a bitmap in the exact format <see cref="Snapshot()"/> produces
    /// (RgbaF16/Premul/LinearSrgb at the render target size). The single source of truth for that
    /// format — callers pre-allocating a destination for <see cref="SnapshotInto(Bitmap)"/> should use
    /// this instead of hardcoding it, so the destination cannot drift out of sync with the surface.
    /// </summary>
    public Bitmap CreateSnapshotBitmap() =>
        new(Width, Height, BitmapColorType.RgbaF16, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb);

    private Bitmap CreateUninitializedSnapshotBitmap() =>
        Bitmap.CreateUninitialized(
            Width,
            Height,
            BitmapColorType.RgbaF16,
            BitmapAlphaType.Premul,
            BitmapColorSpace.LinearSrgb
        );

    /// <summary>
    /// Reads the current surface into an existing <paramref name="destination"/> bitmap so
    /// repeat-snapshot callers (e.g. onion-skin compositing) can reuse one scratch bitmap and avoid
    /// Large Object Heap churn. The destination must match the render target size and be in the same
    /// RgbaF16/Premul/LinearSrgb format produced by <see cref="Snapshot()"/>.
    /// </summary>
    public void SnapshotInto(Bitmap destination)
    {
        VerifyAccess();
        ArgumentNullException.ThrowIfNull(destination);
        if (destination.Width != Width || destination.Height != Height)
        {
            throw new ArgumentException(
                $"Destination bitmap size ({destination.Width}x{destination.Height}) must match the render target size ({Width}x{Height}).",
                nameof(destination)
            );
        }

        // Keep the reusable full-color snapshot contract exact even though Skia can convert during
        // ReadPixels; alpha-only callers use SnapshotAlpha instead.
        if (
            destination.ColorType != BitmapColorType.RgbaF16
            || destination.AlphaType != BitmapAlphaType.Premul
            || !destination.ColorSpace.Equals(BitmapColorSpace.LinearSrgb)
        )
        {
            throw new ArgumentException(
                "Destination bitmap must be RgbaF16/Premul/LinearSrgb to match the render target surface format.",
                nameof(destination)
            );
        }

        PrepareForSampling(RenderTargetSamplingIntent.CpuReadback);
        ReadPixelsInto(destination);
    }

    /// <summary>
    /// Reads the current surface back without making the calling thread wait for the GPU.
    /// </summary>
    /// <returns>
    /// A task that completes with the pixels <see cref="Snapshot()"/> would have returned when this was called, in the
    /// same RgbaF16/Premul/LinearSrgb format.
    /// </returns>
    /// <remarks>
    /// The read is queued behind the rendering submitted so far, so drawing into this target afterwards does not change
    /// what it returns. A GPU context reports a finished read only when it is polled, so until the read completes the
    /// dispatcher that owns this target polls it between its other work; if that dispatcher shuts down first, the task
    /// fails with <see cref="OperationCanceledException"/>. Where Skia cannot transfer asynchronously, as for a surface
    /// rastered on the CPU, or no dispatcher owns this target to poll on, the task has already completed when this
    /// returns. Nothing checks the thread a target no dispatcher owns is used on, so as with <see cref="Snapshot()"/>
    /// the caller has to be on the thread that owns its context.
    /// </remarks>
    public Task<Bitmap> SnapshotAsync() => SnapshotAsync(drainReclaimOnCompletion: false);

    internal Task<Bitmap> SnapshotAsync(bool drainReclaimOnCompletion)
    {
        VerifyAccess();
        PrepareForSampling(RenderTargetSamplingIntent.AsyncCpuReadback);
        return ReadSurfaceAsync(
            _surface.Value!,
            CreateUninitializedSnapshotBitmap(),
            _dispatcher,
            drainReclaimOnCompletion
        );
    }

    internal static Task<Bitmap> ReadSurfaceAsync(
        SKSurface surface,
        Bitmap destination,
        Dispatcher? dispatcher,
        bool drainReclaimOnCompletion = false
    )
    {
        var readback = new SurfaceReadback(destination);
        try
        {
            surface.RequestReadPixels(
                readback.Info,
                new SKRectI(0, 0, destination.Width, destination.Height),
                readback.Complete
            );
            if (readback.Completion.IsCompleted)
                return readback.Completion;

            if (surface.Context is GRContext context && dispatcher is not null)
            {
                // Complete any previously submitted async readbacks that have already finished on the GPU
                // before queuing the next submit, avoiding unnecessary timer polling latency during streams.
                context.CheckAsyncWorkCompletion();
                if (
                    drainReclaimOnCompletion
                    && ReferenceEquals(context, GraphicsContextFactory.SharedContext?.SkiaContext)
                )
                {
                    readback.SetReclaimWatermark(GpuResourceReclaimQueue.CaptureWatermark());
                }

                // The read joined the work recorded for this surface; submitting starts the GPU on it.
                context.Submit(synchronous: false);
                readback.PollUntilComplete(dispatcher, context.CheckAsyncWorkCompletion, () =>
                    context.Handle == IntPtr.Zero
                );
            }
            else
            {
                // Without a direct context, or a dispatcher that owns this target to poll one on, a synchronous flush
                // on the calling thread runs the finished callback instead. That thread has already flushed this
                // surface and requested the read above, so it is the one known to own the context; the render thread
                // need not be.
                surface.Flush(true, true);
                if (!readback.Completion.IsCompleted)
                    readback.Fail(new InvalidOperationException("The render target surface read did not complete."));
            }
        }
        catch (Exception ex)
        {
            // Until the task hands the destination out, nothing else disposes it.
            readback.Fail(ex);
            throw;
        }

        return readback.Completion;
    }

    private void ReadPixelsInto(Bitmap destination)
    {
        SKImageInfo readInfo = destination.SKBitmap.Info;
        if (!_surface.Value!.ReadPixels(readInfo, destination.Data, destination.RowBytes, 0, 0))
        {
            // Readback failed; the destination still holds stale pixels. Throw rather than
            // silently compositing them.
            throw new InvalidOperationException(
                "Failed to read the render target surface into the destination bitmap."
            );
        }
    }

    public RenderTarget ShallowCopy()
    {
        _surface.AddRef();
        _texture?.AddRef();
        return new RenderTarget(_surface, Width, Height, _texture, KnownPixelFormat, _dispatcher)
        {
            _hasTransparentContents = _hasTransparentContents,
        };
    }

    internal bool CheckAccess() => _dispatcher is null || _dispatcher.CheckAccess();

    internal Bitmap SnapshotOnOwningDispatcher() =>
        _dispatcher is { } dispatcher && !dispatcher.CheckAccess() ? dispatcher.Invoke(Snapshot) : Snapshot();

    public void VerifyAccess()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        _dispatcher?.VerifyAccess();
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Releases the backing surface and texture. Subclasses (custom allocations / test doubles)
    /// override this to customize disposal semantics; an override must call
    /// <see langword="base"/>.<see cref="Dispose(bool)"/>, or the object stays finalizable and the
    /// finalizer re-enters the override. When <paramref name="disposing"/> is <see langword="false"/>
    /// (finalizer-driven), overrides must not throw and must not touch finalized managed state.
    /// </summary>
    protected virtual void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;

        // Skia's GPU context is thread-affine, so the surface and its shared texture have to be
        // released on the dispatcher that allocated them — releasing from another thread corrupts
        // the context and faults the render thread later.
        SKSurfaceCounter<SKSurface> surface = _surface;
        SKSurfaceCounter<ITexture2D>? texture = _texture;

        if (!disposing)
        {
            GpuResourceRelease.DispatchFinalizer(_dispatcher, () => Release(surface, texture));
            return;
        }

        GpuResourceRelease.Run(_dispatcher, () => Release(surface, texture));
    }

    private static void Release(SKSurfaceCounter<SKSurface> surface, SKSurfaceCounter<ITexture2D>? texture)
    {
        try
        {
            surface.Release();
        }
        finally
        {
            texture?.Release();
        }
    }

    internal void BeginDraw()
    {
        VerifyAccess();

        _hasTransparentContents = false;
        _texture?.Value?.PrepareForSkiaRendering();
    }

    internal void PrepareBackendForSkiaSampling()
    {
        VerifyAccess();
        _texture?.Value?.PrepareForSkiaSampling(requireCompletion: false);
    }

    internal bool HasTransparentContents =>
        _texture?.Value is ITransparentClearableTexture clearableTexture
            ? clearableTexture.HasTransparentContents
            : _hasTransparentContents;

    internal void ClearToTransparent()
    {
        VerifyAccess();
        BeginDraw();
        _surface.Value!.Canvas.Clear(SKColors.Transparent);

        // Leave the clear deferred in Skia's task graph so subsequent Skia draws coalesce it into
        // LOAD_OP_CLEAR without an extra queue submit. Native Vulkan/Metal interop paths flush
        // Skia automatically on texture transition (VulkanTexture2D.TransitionTo / MetalVulkanTexture2D.TransitionTo)
        // and PrepareForSampling(BackendInterop).
        _hasTransparentContents = true;

        // HasTransparentContents prefers the backend's record when there is one, and the clear above went
        // through Skia, which the backend cannot observe. Telling it here is what keeps a reused pooled
        // target from being cleared a second time by the next caller that wants a blank one.
        if (_texture?.Value is ITransparentClearableTexture clearableTexture)
            clearableTexture.MarkContentsTransparent();
    }

    internal void PrepareForSampling(RenderTargetSamplingIntent intent)
    {
        VerifyAccess();

        bool waitForCompletion = !intent.CanSubmitWithoutCompletion(_surface.Value!.Context);
        ITexture2D? texture = _texture?.Value;

        if (intent.RequiresBackendInterop && texture is { RequiresSkiaFlushForBackendInterop: false })
        {
            // A backend-produced target can remain in the same recording batch. There is no Skia
            // work to submit between consecutive native passes.
            texture.PrepareForSampling();

            if (texture is ITransparentClearableTexture { HasTransparentContents: true })
            {
                // A clear-only target can be exposed directly, with no following native pass to
                // submit its initialization. Preserve the completion boundary for that exposure,
                // then restore Vulkan ownership without consuming a second recording batch.
                texture.PrepareForSkiaSampling(requireCompletion: true);
                texture.PrepareForSampling();
                ImmediateCanvas.RecordFlush(ImmediateCanvasFlushKind.PrepareForSampling);
            }
            return;
        }

        if (intent.RequiresBackendInterop && texture is VulkanTexture2D { OrdersSkiaWritesOnGpu: true } shared)
        {
            // Where Skia shares the backend's Vulkan queue, submitting its work ahead of the backend's next batch
            // replaces the completion wait.
            _surface.Value!.Flush(true, false);
            ImmediateCanvas.RecordFlush(ImmediateCanvasFlushKind.PrepareForSamplingSubmit);
            _hasTransparentContents = false;
            shared.PrepareForSampling();
            return;
        }

        if (!intent.RequiresBackendInterop)
        {
            // Submit backend writes before Skia records a dependent read. CPU readback waits here;
            // same-context GPU sampling relies on queue order and does not stall the CPU.
            texture?.PrepareForSkiaSampling(waitForCompletion);
        }

        // A context-wide flush is a superset of this surface's, so reclaiming deferred targets here
        // replaces the surface flush instead of adding a second submit - but only when this sampling
        // intent already requires CPU synchronization and flushed this surface's own context.
        // Non-blocking intents leave the queue to the next synchronizing flush or budget cap.
        if (!waitForCompletion || !GpuResourceReclaimQueue.FlushAndDrain(_surface.Value!.Context))
        {
            _surface.Value!.Flush(true, waitForCompletion);
        }

        ImmediateCanvas.RecordFlush(
            waitForCompletion
                ? ImmediateCanvasFlushKind.PrepareForSampling
                : ImmediateCanvasFlushKind.PrepareForSamplingSubmit
        );
        if (intent.RequiresBackendInterop)
        {
            // The caller is about to touch the texture through the backend, which does not route
            // through BeginDraw, so the transparency tracking cannot survive it.
            _hasTransparentContents = false;
            texture?.PrepareForSampling();
        }
    }
}
