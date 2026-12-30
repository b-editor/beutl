using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Logging;
using Beutl.Media;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Graphics.Effects;

public class CustomFilterEffectContext
{
    private static readonly ILogger s_logger = Log.CreateLogger("CustomFilterEffectContext");
    // The device grid offset is always set.
    private readonly FilterEffectExecutionSettings _settings;

    internal CustomFilterEffectContext(EffectTargets targets, FilterEffectExecutionSettings settings)
    {
        Targets = targets;
        _settings = settings.WithDeviceGridOffsetFrom(targets);
    }

    private bool _callbackEnded;
    internal void EndCallback() => _callbackEnded = true;
    internal void ThrowIfCallbackEnded() => ObjectDisposedException.ThrowIf(_callbackEnded, this);

    // Handed to ContinuationEffect and TargetEffect callbacks as arguments.
    internal FilterEffectContinuation? Continuation { get; set; }

    internal CompositionTargetAccess? TargetAccess { get; set; }

    /// <summary>What the targets were made from, when the renderer can vouch for it, or <see langword="null"/>.</summary>
    internal CustomEffectInputSource? InputSource { get; set; }

    /// <summary>
    /// Identifies what the target at <paramref name="index"/> holds, or returns <see langword="null"/> when the renderer
    /// cannot tell.
    /// </summary>
    /// <remarks>
    /// Two equal identities, from this frame or an earlier one, stand for the same pixels: the nodes the target was made
    /// from recorded the same things, and the request laid them on the same pixels. Only a callback with
    /// <see cref="CustomFilterEffectOptions.ReusesWorkForUnchangedInput"/> is given one, and none when something its
    /// targets hold does not follow from the recording, such as a backdrop or a callback without that option. Read it
    /// before replacing the target.
    /// </remarks>
    internal object? GetInputIdentity(int index)
    {
        if (InputSource is not { } source || (uint)index >= (uint)Targets.Count || Targets[index].RenderTarget is null)
            return null;

        return CreateTargetInput(source, index);
    }

    // Each target's GetInputIdentity(int), read up front by a callback that removes or replaces targets as it goes.
    internal object?[] GetInputIdentities()
    {
        var identities = new object?[Targets.Count];
        for (int index = 0; index < identities.Length; index++)
            identities[index] = GetInputIdentity(index);
        return identities;
    }

    /// <summary>
    /// Identifies what all of the targets hold together, as <see cref="GetInputIdentity(int)"/> does for one, or returns
    /// <see langword="null"/> when the renderer cannot tell.
    /// </summary>
    internal object? GetInputIdentity()
    {
        if (InputSource is not { } source || Targets.Count == 0)
            return null;

        var targets = new CustomEffectTargetInput[Targets.Count];
        for (int index = 0; index < targets.Length; index++)
        {
            if (Targets[index].RenderTarget is null)
                return null;

            targets[index] = CreateTargetInput(source, index);
        }

        return new CustomEffectTargetsInput(targets);
    }

    private CustomEffectTargetInput CreateTargetInput(CustomEffectInputSource source, int index)
    {
        EffectTarget target = Targets[index];
        RenderTarget backing = target.RenderTarget!;
        return new CustomEffectTargetInput(
            source,
            WorkingScale,
            DeviceGridOffset,
            index,
            Targets.Count,
            target.Allocation,
            target.Bounds,
            target.OriginalBounds,
            target.CompleteBounds,
            target.ContentBounds,
            target.TextPart,
            new PixelSize(backing.Width, backing.Height),
            target.PreserveImperativeRasterPlacement,
            target.KeepDeviceFootprintOnFlush,
            target.HoldsNoPixel);
    }

    /// <summary>The individual input an enclosing continuation is executing, or null outside one.</summary>
    public FilterEffectInstance? Instance => _settings.Instance;

    internal MediaTime? InstanceClockOffset => _settings.InstanceClockOffset;

    /// <summary>Renders dependencies through the active request, or null when the effect runs outside the renderer.</summary>
    public RenderExecutionContext? ExecutionContext => _settings.ExecutionContext;

    public EffectTargets Targets { get; }

    /// <summary>The render request's output scale <c>s_out</c>, not a ceiling on this effect's working scale.</summary>
    public float OutputScale => _settings.OutputScale;

    /// <summary>
    /// Gets the nominal working density. Use <see cref="ResolveTargetDensity"/> or the target scale after clamping.
    /// </summary>
    public float WorkingScale => _settings.WorkingScale;

    /// <summary>Working-scale ceiling forwarded into canvases from <see cref="Open"/>. <c>+Inf</c> = no ceiling.</summary>
    public float MaxWorkingScale => _settings.MaxWorkingScale;

    /// <summary>Gets the request-level delivery region, or <see langword="null"/>.</summary>
    /// <remarks>
    /// The value is not mapped into effect-local space. Use <see cref="Rect.TransformToDeliveredAABB"/> when
    /// bounding a target transform.
    /// </remarks>
    public Rect? TargetDomain => _settings.TargetDomain;

    /// <summary>Gets the budget an allocation from this context is held to, on either axis.</summary>
    /// <remarks>
    /// Resolved per call because the graphics context may become available after this context is created.
    /// </remarks>
    public BufferDimensionBudget Budget => _settings.ResolveBudget();

    /// <summary>Gets the effect-local to composition-device grid translation.</summary>
    public Vector DeviceGridOffset => _settings.DeviceGridOffset.GetValueOrDefault();

    /// <summary>Gets the explicit preview or delivery classification for this execution.</summary>
    public RenderIntent Intent => _settings.Intent;

    /// <summary>Gets the explicit request purpose for this execution.</summary>
    public RenderRequestPurpose Purpose => _settings.Purpose;

    internal RenderTargetLeaseSession? RenderTargetLeaseSession => _settings.RenderTargetLeaseSession;

    internal BrushConstructor CreateBrushConstructor(
        Rect bounds,
        Brush.Resource? brush,
        BlendMode blendMode,
        float scale)
        => new(
            bounds,
            brush,
            blendMode,
            scale,
            MaxWorkingScale,
            Intent,
            _settings.DrawableBrushMaterializer,
            RenderTargetLeaseSession,
            destinationContext: RenderTargetLeaseSession?.GraphicsContext);

    /// <summary>Visits every target in place.</summary>
    /// <remarks>
    /// The callback may mutate the target but must not dispose or keep it. The membership and order of
    /// <see cref="Targets"/> are unchanged.
    /// </remarks>
    public void ForEach(Action<int, EffectTarget> action)
    {
        for (int i = 0; i < Targets.Count; i++)
        {
            EffectTarget target = Targets[i];
            action(i, target);
        }
    }

    /// <summary>Replaces each target with the one the callback returns.</summary>
    /// <remarks>
    /// Returning the same instance keeps it; returning another disposes the original and hands the result to
    /// <see cref="Targets"/>. The callback must dispose neither.
    /// </remarks>
    public void ForEach(Func<int, EffectTarget, EffectTarget> action)
    {
        for (int i = 0; i < Targets.Count; i++)
        {
            Targets[i] = action(i, Targets[i]);
        }
    }

    /// <summary>Replaces each target with the targets the callback returns.</summary>
    /// <remarks>
    /// The callback receives a clone of the target, which it must return or dispose; the original is disposed
    /// afterwards. The returned list must be the callback's own, not <see cref="Targets"/>, and is emptied by
    /// the move, so disposing it later releases nothing.
    /// </remarks>
    public void ForEach(Func<int, EffectTarget, EffectTargets> action)
    {
        for (int i = 0; i < Targets.Count; i++)
        {
            EffectTarget clone = Targets[i].Clone();
            EffectTargets newTargets = action(i, clone);
            if (ReferenceEquals(newTargets, Targets))
            {
                if (clone.Owner is null)
                    clone.Dispose();
                throw new InvalidOperationException(
                    "The callback must return a list of its own, not the context's Targets.");
            }

            int inserted = newTargets.Count;
            Targets.ReplaceAt(i, newTargets);
            i += inserted - 1;
        }
    }

    /// <summary>
    /// Device-buffer dimensions for a logical <paramref name="bounds"/> at density <paramref name="w"/>.
    /// The effect-item custom-effect contract rounds the local buffer's dimensions up at every density so it covers
    /// partly covered edge pixels; a fractional logical origin does not add a rounding pixel.
    /// </summary>
    public static (int Width, int Height) DeviceBufferSize(Rect bounds, float w)
    {
        int width = (int)MathF.Ceiling(bounds.Width * w);
        int height = (int)MathF.Ceiling(bounds.Height * w);
        return (width, height);
    }

    /// <summary>
    /// Gets the canonical composition-device footprint allocated for logical bounds at a concrete density.
    /// The origin is retained because fractional logical positions can add a rounding pixel to the buffer.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="w"/> is non-finite or not positive.
    /// </exception>
    public static PixelRect DeviceBufferBounds(Rect bounds, float w)
    {
        if (!float.IsFinite(w) || w <= 0)
            throw new ArgumentOutOfRangeException(nameof(w), w, "Buffer density must be positive and finite.");

        return PixelRect.FromRect(bounds, w);
    }

    // The device pixel a buffer starts in, given the one its edge falls in. Bounds laid on whole device pixels come
    // back from effect-local space a few units in the last place off them, and an edge that short of the next pixel
    // starts there, or a target described by its raster would be drawn a pixel early. The allowance grows with the
    // coordinate but stays under a pixel, so an edge on a pixel boundary stays on it however far out it lies.
    internal static int StartPastRounding(int pixel, float edge, float w)
    {
        double device = (double)edge * w;
        double allowance = Math.Min(0.25, Math.Max(1e-4, Math.Abs(device) * 1e-6));
        return pixel + 1 - device <= allowance ? pixel + 1 : pixel;
    }

    /// <summary>
    /// Grows <paramref name="bounds"/> outward until each of its edges lies a whole number of device pixels at
    /// <paramref name="w"/> from the same edge of <paramref name="content"/>.
    /// </summary>
    /// <remarks>
    /// A target made at the grown bounds holds the content at a whole-pixel offset, so a copy of it lands pixel for
    /// pixel, and bounds laid on the device grid stay on it. An edge of <paramref name="bounds"/> inside the content
    /// moves out to the content's. The size is the content's plus the growth, so a whole-pixel size stays whole: the
    /// distance between the grown edges can round below it, and rounding the buffer up keeps its last column at every
    /// density.
    /// </remarks>
    internal static Rect GrowToWholePixels(Rect content, Rect bounds, float w)
    {
        float left = WholePixels(content.Left - bounds.Left, w);
        float top = WholePixels(content.Top - bounds.Top, w);
        float right = WholePixels(bounds.Right - content.Right, w);
        float bottom = WholePixels(bounds.Bottom - content.Bottom, w);
        return new Rect(
            content.X - left,
            content.Y - top,
            content.Width + left + right,
            content.Height + top + bottom);
    }

    // The fewest whole device pixels that cover a logical distance, allowing for its rounding.
    private static float WholePixels(float distance, float w)
        => distance <= 0 ? 0 : MathF.Max(0, MathF.Ceiling(distance * w - 1e-3f)) / w;

    /// <summary>
    /// The density <see cref="CreateTarget"/> will allocate for <paramref name="bounds"/>,
    /// after applying the effect-item per-buffer dimension clamp.
    /// </summary>
    public float ResolveTargetDensity(Rect bounds)
        => Budget.ClampWorkingScale(new Rect(default, bounds.Size), WorkingScale);

    /// <summary>
    /// Creates a target for the requested logical bounds at the resolved working density.
    /// </summary>
    /// <remarks>
    /// If allocation fails, <see cref="RenderIntent.Preview"/> logs the failure and returns an empty
    /// target, while <see cref="RenderIntent.Delivery"/> throws. Bounds that hold no whole device pixel are not a
    /// failure: their target has a pixel to draw into, and it is left out of the effect's result.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The allocation failed during a <see cref="RenderIntent.Delivery"/> render.
    /// </exception>
    public EffectTarget CreateTarget(Rect bounds)
        => CreateTargetCore(bounds);

    internal EffectTarget CreateTarget(Rect bounds, EffectTarget source, float? deviceAlignedScale = null)
    {
        EffectTarget target = CreateTargetCore(bounds, deviceAlignedScale: deviceAlignedScale);
        target.TextPart = source.TextPart;
        return target;
    }

    // Native shader passes initialize their own attachment and can reuse render-owned pooled targets.
    internal EffectTarget CreateNativeTarget(Rect bounds)
        => CreateTargetCore(bounds, native: true);

    private EffectTarget CreateTargetCore(Rect bounds, bool native = false, float? deviceAlignedScale = null)
    {
        bool coverEdgePixels = deviceAlignedScale.HasValue;
        float w = deviceAlignedScale ?? WorkingScale;
        // Re-clamp at allocation site: bounds may exceed what node-level clamps saw, and planning's budget
        // is the engine ceiling rather than what this device can attach.
        BufferDimensionBudget budget = Budget;
        Rect onDevice = bounds.Translate(DeviceGridOffset);
        float fit = coverEdgePixels
            ? budget.ClampWorkingScaleToExactFootprint(onDevice, w)
            : budget.ClampWorkingScale(new Rect(default, bounds.Size), w);
        if (fit < w)
        {
            s_logger.LogWarning(
                "CreateTarget clamped the working scale {From} -> {To} to keep the buffer within the {Limit} px GPU axis limit (bounds {Bounds}). Use the returned target's Scale for output device math, not context.WorkingScale.",
                w, fit, budget.MaxDimension, bounds);
            w = fit;
        }

        // Projected edges can cover a fraction of a pixel at either end. Preserve the complete device footprint.
        if (coverEdgePixels)
            return AllocateTarget(bounds, w, DeviceBufferBounds(onDevice, w), native, coverEdgePixels: true);

        PixelPoint covering = DeviceBufferBounds(onDevice, w).Position;
        var deviceOrigin = new PixelPoint(
            StartPastRounding(covering.X, onDevice.X, w),
            StartPastRounding(covering.Y, onDevice.Y, w));
        (int width, int height) = DeviceBufferSize(bounds, w);
        // Bounds under a pixel wide round up at every density; only a zero extent holds no whole pixel, as when an
        // animated size passes through zero. No backend can attach that, and a refused allocation would fail the
        // delivery or keep the unprocessed source.
        bool holdsNoPixel = bounds.Width >= 0 && bounds.Height >= 0 && (width == 0 || height == 0);
        var deviceBounds = new PixelRect(
            deviceOrigin,
            holdsNoPixel ? new PixelSize(Math.Max(width, 1), Math.Max(height, 1)) : new PixelSize(width, height));
        EffectTarget target = AllocateTarget(bounds, w, deviceBounds, native);
        target.HoldsNoPixel = holdsNoPixel;
        return target;
    }

    /// <summary>
    /// Creates a replacement target with the source's complete physical footprint and current
    /// logical placement. Use this for same-bounds raster effects so fractional-origin pixels and
    /// raster aprons are preserved.
    /// </summary>
    /// <remarks>
    /// An unmaterialized or unbounded <paramref name="source"/> is a legitimate skip and returns an
    /// empty target for either intent. If the replacement allocation itself fails,
    /// <see cref="RenderIntent.Preview"/> logs the failure and returns an empty target so the caller
    /// can keep the source, while <see cref="RenderIntent.Delivery"/> throws.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The replacement allocation failed during a <see cref="RenderIntent.Delivery"/> render.
    /// </exception>
    public EffectTarget CreateTargetLike(EffectTarget source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.IsMaterialized)
            return new EffectTarget();

        EffectTarget? replacement = AllocateReplacement(source);
        if (replacement != null)
        {
            return replacement;
        }

        EffectTargetAllocation.FailDeliveryOrDrop(
            Intent,
            RenderTargetLeaseSession,
            $"Custom-effect replacement target allocation failed ({source.Placement.DeviceBounds.Width}x{source.Placement.DeviceBounds.Height} px, "
            + $"target density {source.Placement.Scale.Value}, bounds {source.Bounds}); "
            + "the delivery render fails instead of shipping an unprocessed frame.");
        s_logger.LogWarning(
            "Custom-effect replacement target allocation failed ({Width}x{Height} px, target density {TargetDensity}, bounds {Bounds}); returning an empty target so the preview can keep the source pixels.",
            source.Placement.DeviceBounds.Width,
            source.Placement.DeviceBounds.Height,
            source.Placement.Scale.Value,
            source.Bounds);
        return new EffectTarget();
    }

    /// <remarks>
    /// A declined allocation leaves the caller holding the unfiltered source, and the request is told it
    /// dropped content. Without that, an executor can publish the unfiltered frame into a persistent
    /// render-node cache or a backdrop snapshot, and a later hit keeps bypassing the effect long after the
    /// factory recovered. This reaches only a preview: a lease session declines by throwing under
    /// <see cref="RenderIntent.Delivery"/>, so a delivery render fails before it gets here.
    /// </remarks>
    internal EffectTarget CreateNativeTargetLike(EffectTarget source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (RenderTargetLeaseSession is null)
            return CreateTargetLike(source);
        if (!source.IsMaterialized)
            return new EffectTarget();

        // Every consumer of this target is a full-frame shader pass: its load op either clears the
        // attachment or the shader provably writes every pixel, so the pool's own clear - and the two
        // layout transitions around it - would be undone before anything read them.
        EffectTarget? replacement = AllocateReplacement(source, native: true);
        if (replacement != null)
            return replacement;

        s_logger.LogWarning(
            "Native custom-effect replacement target allocation failed ({Width}x{Height} px, target density {TargetDensity}, bounds {Bounds}); returning an empty target so the preview can keep the source pixels.",
            source.Placement.DeviceBounds.Width,
            source.Placement.DeviceBounds.Height,
            source.Placement.Scale.Value,
            source.Bounds);
        RenderTargetLeaseSession.MarkContentDropped();
        return new EffectTarget();
    }

    /// <summary>
    /// Allocates a same-footprint replacement for <paramref name="source"/> and reports a declined allocation
    /// as <see langword="null"/>.
    /// </summary>
    private EffectTarget? AllocateReplacement(EffectTarget source, bool native = false)
    {
        PixelSize size = source.Placement.DeviceBounds.Size;
        RenderTargetLeaseSession? leaseSession = RenderTargetLeaseSession;
        if (leaseSession is not null)
        {
            RenderTargetLease? lease = leaseSession.TryAcquire(size, clearContents: !native);
            if (lease is null)
                return null;

            try
            {
                return source.CreateReplacement(lease);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        using RenderTarget? renderTarget = RenderTarget.CreateUnpooled(size, leaseSession);
        return renderTarget is null ? null : source.CreateReplacement(renderTarget);
    }

    internal NativeFilterTextureLease? TryAcquireNativeScratchTexture(
        IGraphicsContext graphicsContext,
        int width,
        int height)
    {
        ArgumentNullException.ThrowIfNull(graphicsContext);
        NativeFilterTextureLease lease;
        if (RenderTargetLeaseSession is null)
        {
            lease = NativeFilterTextureLease.Own(
                graphicsContext.CreateTexture2D(width, height, TextureFormat.RGBA16Float));
        }
        else
        {
            var size = new PixelSize(width, height);
            RenderTargetLease? renderTargetLease = RenderTargetLeaseSession.TryAcquire(size);
            if (renderTargetLease is null)
            {
                RenderTargetLeaseSession.MarkContentDropped();
                return null;
            }

            ITexture2D? texture = renderTargetLease.Target.Texture;
            if (texture is null
                || texture.Width != width
                || texture.Height != height
                || texture.Format != TextureFormat.RGBA16Float)
            {
                renderTargetLease.Dispose();
                throw new InvalidOperationException(
                    "A native filter scratch lease requires an exact-size RGBA16F GPU texture.");
            }

            lease = NativeFilterTextureLease.Lease(texture, renderTargetLease);
        }

        try
        {
            if (lease.Texture is not ITransparentClearableTexture clearableTexture)
            {
                throw new InvalidOperationException(
                    "A native filter scratch texture must support an ordered transparent clear.");
            }

            clearableTexture.ClearToTransparent();
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Wraps a caller-created target as a replacement with the source's logical placement,
    /// density, physical footprint, device-grid alignment, and effect-item placement mode.
    /// </summary>
    /// <remarks>
    /// The returned effect target owns a shallow copy; the caller retains ownership of
    /// <paramref name="renderTarget"/>.
    /// </remarks>
    public EffectTarget CreateReplacement(
        EffectTarget source,
        RenderTarget renderTarget)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(renderTarget);
        RequireMaterialized(source, nameof(source));
        if (renderTarget.Width != source.Placement.DeviceBounds.Width
            || renderTarget.Height != source.Placement.DeviceBounds.Height)
        {
            throw new ArgumentException(
                $"The replacement render target must match the source device footprint "
                + $"{source.Placement.DeviceBounds.Width}x{source.Placement.DeviceBounds.Height}.",
                nameof(renderTarget));
        }

        return source.CreateReplacement(renderTarget);
    }

    /// <summary>
    /// Creates a child shader that maps destination backing-buffer coordinates to the source
    /// target's current physical raster placement.
    /// </summary>
    /// <remarks>The caller owns and must dispose the returned shader.</remarks>
    public SKShader CreateMappedInputShader(
        EffectTarget source,
        EffectTarget destination,
        SKShader sourceShader)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(sourceShader);
        RequireMaterialized(source, nameof(source));
        RequireMaterialized(destination, nameof(destination));

        return sourceShader.WithLocalMatrix(
            RasterShaderMapping.CreateLocalMatrix(
                destination.Placement.Scale.Value,
                source.Placement.Scale.Value,
                destination.Placement.RasterBounds,
                source.Placement.RasterBounds));
    }

    /// <summary>
    /// Supplies a borrowed GPU-backed snapshot shader for a materialized source, mapped into the
    /// destination's backing-buffer coordinates.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when <paramref name="use"/> ran. <see langword="false"/> when the source
    /// could not be read back under <see cref="RenderIntent.Preview"/>: the callback never ran, so the
    /// caller must keep its source target instead of committing a destination it never painted.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// The source could not be read back under <see cref="RenderIntent.Delivery"/>.
    /// </exception>
    /// <remarks>
    /// The shader and its backing image are valid only during <paramref name="use"/>. The callback must
    /// complete every draw that references the shader and must not retain or dispose it.
    /// </remarks>
    public bool UseMappedInputShader<TState>(
        EffectTarget source,
        EffectTarget destination,
        TState state,
        Action<TState, SKShader> use,
        SKShaderTileMode x = SKShaderTileMode.Decal,
        SKShaderTileMode y = SKShaderTileMode.Decal)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(use);
        if (!Enum.IsDefined(x))
            throw new ArgumentOutOfRangeException(nameof(x), x, "The shader tile mode is invalid.");
        if (!Enum.IsDefined(y))
            throw new ArgumentOutOfRangeException(nameof(y), y, "The shader tile mode is invalid.");
        RenderTarget sourceTarget = RequireMaterialized(source, nameof(source));
        if (sourceTarget.RawValue is null)
            throw new ArgumentException("The source target has no backing surface to sample.", nameof(source));
        RenderTarget destinationTarget = RequireMaterialized(destination, nameof(destination));

        sourceTarget.PrepareForSampling(
            RenderTargetSamplingIntent.SameContextTextureSampling(destinationTarget.RawValue.Context));
        using SurfaceSnapshot.Lease? sourceSnapshot = SurfaceSnapshot.TryTake(sourceTarget.Value);
        if (sourceSnapshot is null)
            return ReportSamplingFailure(source.Placement.DeviceBounds, s_logger);

        using SKShader sourceShader = sourceSnapshot.Image.ToShader(x, y);
        using SKShader mappedShader = CreateMappedInputShader(source, destination, sourceShader);
        use(state, mappedShader);
        return true;
    }

    /// <summary>Returns the backing target of <paramref name="target"/>, which must also have a concrete scale.</summary>
    /// <exception cref="ArgumentException">The target has no backing target or an unbounded scale.</exception>
    private static RenderTarget RequireMaterialized(EffectTarget target, string parameterName)
    {
        if (target.RenderTarget is not { } renderTarget || target.Placement.Scale.IsUnbounded)
        {
            throw new ArgumentException(
                $"The {parameterName} must have a materialized target and concrete scale.",
                parameterName);
        }

        return renderTarget;
    }

    // The intent alone decides degrade-vs-fail, independently of the working-scale ceiling:
    // a delivery render must not ship a frame the effect was never applied to.
    internal static void ThrowIfDeliveryReadbackFailure(RenderIntent intent, PixelRect footprint)
    {
        if (intent == RenderIntent.Delivery)
        {
            throw new InvalidOperationException(
                $"The source surface could not be snapshotted for sampling ({footprint.Width}x{footprint.Height} px); "
                + "the delivery render fails instead of shipping an unfiltered frame.");
        }
    }

    // A warp that could not sample its source keeps the source pixels in a preview and drops the frame from caches.
    internal bool ReportSamplingFailure(PixelRect footprint, ILogger logger)
    {
        ThrowIfDeliveryReadbackFailure(Intent, footprint);
        RenderTargetLeaseSession?.MarkContentDropped();
        logger.LogWarning("Could not sample the source surface; the preview keeps the source pixels.");
        return false;
    }

    private EffectTarget AllocateTarget(
        Rect bounds,
        float density,
        PixelRect deviceBounds,
        bool native = false,
        bool coverEdgePixels = false)
    {
        Vector effectItemGridOffset = coverEdgePixels
            ? DeviceGridOffset
            : deviceBounds.ToRect(density).Position - bounds.Position;
        EffectTarget? allocated = EffectTargetAllocation.Allocate(
            RenderTargetLeaseSession,
            bounds,
            density,
            deviceBounds,
            effectItemGridOffset,
            preserveImperativeRasterPlacement: !coverEdgePixels,
            clearContents: !native);
        if (allocated != null)
        {
            allocated.KeepDeviceFootprintOnFlush = coverEdgePixels;
            return allocated;
        }
        else
        {
            s_logger.LogWarning(
                "Custom-effect target allocation failed ({Width}x{Height} px, w {WorkingScale}, bounds {Bounds}); preview returns an empty target, delivery render fails fast.",
                deviceBounds.Width, deviceBounds.Height, density, bounds);

            EffectTargetAllocation.FailDeliveryOrDrop(
                Intent,
                RenderTargetLeaseSession,
                $"Custom-effect target allocation failed ({deviceBounds.Width}x{deviceBounds.Height} px, "
                + $"w {density}, bounds {bounds}); the delivery render fails instead of shipping an incomplete frame.");
            return new EffectTarget();
        }
    }

    /// <summary>
    /// Opens an <see cref="ImmediateCanvas"/> over <paramref name="target"/>'s buffer.
    /// Throws if the target is empty. <see cref="CreateTarget"/> can return an empty target after a
    /// Preview allocation failure; Delivery allocation failures are thrown by <see cref="CreateTarget"/>.
    /// </summary>
    public ImmediateCanvas Open(EffectTarget target)
    {
        if (target.RenderTarget == null)
        {
            throw new InvalidOperationException(
                "Cannot Open an empty EffectTarget — its buffer allocation failed (see the preceding " +
                "CreateTarget warning for the size/cause). The effect fails visibly rather than rendering partially.");
        }

        // Prefer the target's concrete Scale (may be clamped below WorkingScale by CreateTarget).
        float density = target.Placement.Scale.IsUnbounded ? WorkingScale : target.Placement.Scale.Value;
        return _settings.CreateCanvas(target.RenderTarget, density, target.Bounds.Size);
    }

    /// <summary>
    /// Creates a <see cref="FilterEffectExecutor"/> that belongs to the render this callback is running
    /// inside, so a nested filter pipeline allocates its intermediates from the same place
    /// <see cref="Targets"/> came from.
    /// </summary>
    /// <remarks>
    /// The executor takes over the running render's lease session and this context's settings. The caller
    /// disposes it, and <paramref name="targets"/> and <paramref name="builder"/> stay the caller's.
    /// </remarks>
    /// <param name="targets">The targets the nested pipeline reads and replaces.</param>
    /// <param name="builder">The Skia filter builder the nested pipeline accumulates into.</param>
    public FilterEffectExecutor CreateExecutor(EffectTargets targets, SKImageFilterBuilder builder)
        => CreateExecutor(targets, builder, Instance);

    // A continuation executes for the individual input it was handed, which need not be this context's.
    internal FilterEffectExecutor CreateExecutor(
        EffectTargets targets,
        SKImageFilterBuilder builder,
        FilterEffectInstance? instance)
    {
        ThrowIfCallbackEnded();
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(builder);

        return new FilterEffectExecutor(targets, builder, _settings with { Instance = instance });
    }

    internal FilterEffectExecutor CreateContinuationExecutor(
        EffectTargets targets,
        SKImageFilterBuilder builder,
        FilterEffectInstance? instance,
        MediaTime? instanceClockOffset,
        MediaTime continuationClockOffset)
    {
        ThrowIfCallbackEnded();
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(builder);

        return new FilterEffectExecutor(targets, builder, _settings with
        {
            Instance = instance,
            InstanceClockOffset = instanceClockOffset,
            ContinuationClockOffset = continuationClockOffset,
        });
    }
}
