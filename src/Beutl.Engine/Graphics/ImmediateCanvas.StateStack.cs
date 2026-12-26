using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics;

public partial class ImmediateCanvas
{
    /// <summary>
    /// The largest normalized basis dot product <see cref="InflateByOneDevicePixel"/> still reads as
    /// orthogonal.
    /// </summary>
    private const float OrthogonalBasisTolerance = 1e-5f;

    public void Pop(int count = -1)
    {
        VerifyAccess();
        int stateFloor = _executionToken is null ? 0 : _callbackStateFloor;

        if (count < 0)
        {
            while (_states.Count > stateFloor
                   && count < 0
                   && _states.TryPop(out CanvasStateEntry state))
            {
                state.Pop(this);
                count++;
            }
        }
        else
        {
            while (_states.Count > stateFloor
                   && _states.Count >= count
                   && _states.TryPop(out CanvasStateEntry state))
            {
                state.Pop(this);
            }
        }
    }

    private PushedState PushState(in CanvasStateEntry state)
    {
        if (state.IsSaveLayer)
            _activeSaveLayerCount++;
        _states.Push(state);
        return new PushedState(this, _states.Count);
    }

    public PushedState Push()
    {
        VerifyAccess();
        int count = Canvas.Save();

        return PushState(CanvasStateEntry.SKCanvas(count, _currentTransform));
    }

    public PushedState PushLayer(Rect limit = default)
    {
        VerifyAccess();
        VerifyHiddenLayerOperation();
        int count;
        if (limit == default)
        {
            count = Canvas.SaveLayer();
        }
        else
        {
            SKPaint paint = SharedLayerPaint;
            paint.Reset();
            count = Canvas.SaveLayer(limit.ToSKRect(), paint);
        }

        return PushState(CanvasStateEntry.Layer(count, _currentTransform));
    }

    internal PushedState PushPaint(SKPaint paint, Rect? rect = null)
    {
        VerifyAccess();
        VerifyHiddenLayerOperation();
        int count;
        if (rect.HasValue)
        {
            count = Canvas.SaveLayer(rect.Value.ToSKRect(), paint);
        }
        else
        {
            count = Canvas.SaveLayer(paint);
        }

        return PushState(CanvasStateEntry.Layer(count, _currentTransform));
    }

    /// <summary>
    /// Opens a filter's save layer over <paramref name="contentBounds"/> with a one-device-pixel apron, because a
    /// layer that hugs the content loses the coverage of content thinner than a device pixel.
    /// </summary>
    internal PushedState PushFilterLayer(SKPaint paint, Rect contentBounds)
        => PushPaint(paint, InflateByOneDevicePixel(contentBounds, _currentTransform));

    /// <summary>
    /// Widens <paramref name="bounds"/> so <paramref name="transform"/> carries every edge one device pixel from the
    /// content, perpendicular to that edge: the other axis's basis length over the determinant per axis.
    /// </summary>
    internal static Rect InflateByOneDevicePixel(Rect bounds, Matrix transform)
    {
        float devicePerX = MathF.Sqrt((transform.M11 * transform.M11) + (transform.M12 * transform.M12));
        float devicePerY = MathF.Sqrt((transform.M21 * transform.M21) + (transform.M22 * transform.M22));
        if (!float.IsFinite(devicePerX) || devicePerX <= 0
            || !float.IsFinite(devicePerY) || devicePerY <= 0)
        {
            return bounds;
        }

        // Unsheared bases miss orthogonality only by rounding, and the reciprocal form keeps them bit-identical.
        float obliqueness = MathF.Abs((transform.M11 * transform.M21) + (transform.M12 * transform.M22));
        if (obliqueness <= devicePerX * devicePerY * OrthogonalBasisTolerance)
            return bounds.Inflate(new Thickness(1f / devicePerX, 1f / devicePerY));

        float area = MathF.Abs((transform.M11 * transform.M22) - (transform.M12 * transform.M21));
        float horizontal = devicePerY / area;
        float vertical = devicePerX / area;
        // A singular basis has no area to divide by and drives the apron to infinity.
        if (!float.IsFinite(horizontal) || !float.IsFinite(vertical))
            return bounds;

        return bounds.Inflate(new Thickness(horizontal, vertical));
    }

    public PushedState PushClip(Rect clip, ClipOperation operation = ClipOperation.Intersect)
    {
        VerifyAccess();
        int count = Canvas.Save();
        ClipRect(clip, operation);

        return PushState(CanvasStateEntry.SKCanvas(count, _currentTransform));
    }

    public PushedState PushClip(Geometry.Resource geometry, ClipOperation operation = ClipOperation.Intersect)
    {
        VerifyAccess();
        VerifyCallbackResource(geometry, nameof(geometry));
        int count = Canvas.Save();
        ClipPath(geometry, operation);

        return PushState(CanvasStateEntry.SKCanvas(count, _currentTransform));
    }

    public PushedState PushOpacity(float opacity) => PushOpacity(opacity, bounds: null);

    internal PushedState PushOpacity(float opacity, Rect? bounds)
    {
        VerifyAccess();
        VerifyHiddenLayerOperation();
        float oldOpacity = Opacity;
        Opacity *= opacity;

        if (oldOpacity == 1f && opacity == 1f)
        {
            // Skia sizes an isolation layer from the active clip, and rasterizing into that smaller
            // surface changes antialiased coverage. A fully opaque group is SrcOver-associative, so
            // the layer would only be an identity pass that perturbs coverage.
            return PushState(CanvasStateEntry.SKCanvas(Canvas.Save(), _currentTransform));
        }

        // A float color filter preserves 16-bit opacity; SaveLayer alpha and DstIn masks quantize to 8 bits.
        // SaveLayer copies the paint, so the filter need not outlive this call.
        int count;
        CachedOpacityColorFilter filterLease = AcquireOpacityColorFilter(opacity);
        SKPaint paint = SharedLayerPaint;
        try
        {
            paint.Reset();
            paint.ColorFilter = filterLease.Filter;
            count = SaveLayer(paint, bounds);
        }
        finally
        {
            paint.ColorFilter = null;
            filterLease.Release();
        }

        return PushState(CanvasStateEntry.OpacityState(oldOpacity, count));
    }

    internal PushedState PushDirectOpacity(float opacity)
    {
        VerifyAccess();
        VerifyHiddenLayerOperation();
        float oldOpacity = Opacity;
        Opacity *= opacity;

        if (opacity == 1f)
        {
            return PushState(CanvasStateEntry.DirectOpacityState(
                oldOpacity,
                _directOpacity,
                _directOpacityFilter,
                filterLease: null));
        }

        float? previousDirectOpacity = _directOpacity;
        SKColorFilter? previousFilter = _directOpacityFilter;
        float combinedOpacity = (previousDirectOpacity ?? 1f) * opacity;
        CachedOpacityColorFilter filterLease = AcquireOpacityColorFilter(combinedOpacity);
        _directOpacity = combinedOpacity;
        _directOpacityFilter = filterLease.Filter;
        return PushState(CanvasStateEntry.DirectOpacityState(
            oldOpacity,
            previousDirectOpacity,
            previousFilter,
            filterLease));
    }

    public PushedState PushOpacityMask(Brush.Resource mask, Rect bounds, bool invert = false)
    {
        VerifyAccess();
        VerifyHiddenLayerOperation();
        var paint = new SKPaint();

        int count = Canvas.SaveLayer(paint);
        CreateCanvasBrushConstructor(bounds, mask, (BlendMode)paint.BlendMode, _currentDensity, Canvas.TotalMatrix)
            .ConfigurePaint(paint);
        return PushState(CanvasStateEntry.Mask(count, invert, paint));
    }

    public PushedState PushTransform(Matrix matrix, TransformOperator transformOperator = TransformOperator.Prepend)
    {
        VerifyAccess();
        Matrix prevTransform = _currentTransform;
        int count = Canvas.Save();

        if (transformOperator == TransformOperator.Prepend)
        {
            Transform = Transform.Prepend(matrix);
        }
        else if (transformOperator == TransformOperator.Append)
        {
            // Append composes after the scene's own transform, not after the base CTM the target's density
            // lives in: appending a translation has to move content the same logical distance whatever
            // density the frame is rendered at, and Set already draws the same line.
            Transform = _currentBaseTransform.TryInvert(out Matrix inverseBase)
                ? Transform.Append(inverseBase).Append(matrix).Append(_currentBaseTransform)
                : Transform.Append(matrix);
        }
        else
        {
            // Set re-applies the current base CTM so the canvas stays in the right coordinate space.
            Transform = _currentBaseTransform.Prepend(matrix);
        }

        return PushState(CanvasStateEntry.SKCanvas(count, prevTransform));
    }

    /// <summary>
    /// Enter absolute device space (CTM = identity, <see cref="Density"/> = 1) for the lifetime
    /// of the returned state. Restored on dispose.
    /// </summary>
    public PushedState PushDeviceSpace()
    {
        VerifyAccess();

        if (_currentDensity == 1f && _currentTransform.IsIdentity && _currentBaseTransform.IsIdentity)
        {
            return PushState(CanvasStateEntry.NoOp());
        }

        int count = Canvas.Save();
        CanvasStateEntry state = CanvasStateEntry.DeviceSpace(
            count, _currentDensity, _currentTransform, _currentBaseTransform);

        Canvas.SetMatrix((SKMatrix44)Matrix.Identity.ToSKMatrix());
        _currentTransform = Matrix.Identity;
        _currentDensity = 1f;
        _currentBaseTransform = Matrix.Identity;

        return PushState(state);
    }

    public PushedState PushBlendMode(BlendMode blendMode) => PushBlendMode(blendMode, bounds: null);

    internal PushedState PushBlendMode(BlendMode blendMode, Rect? bounds)
    {
        VerifyAccess();
        VerifyHiddenLayerOperation();
        BlendMode tmp = BlendMode;
        bool previousProductRectangleCoverage = _productRectangleCoverage;
        BlendMode = blendMode;
        _productRectangleCoverage = blendMode == BlendMode.DstIn;
        SKPaint paint = SharedLayerPaint;
        paint.Reset();
        paint.BlendMode = (SKBlendMode)blendMode;

        int count = SaveLayer(paint, bounds);
        return PushState(CanvasStateEntry.BlendModeState(
            tmp,
            previousProductRectangleCoverage,
            count));
    }

    // A layer bounded to the content one device pixel out, or unbounded without bounds.
    private int SaveLayer(SKPaint paint, Rect? bounds)
        => bounds is { } rect
            ? Canvas.SaveLayer(InflateByOneDevicePixel(rect, _currentTransform).ToSKRect(), paint)
            : Canvas.SaveLayer(paint);

    internal PushedState PushDirectBlendMode(BlendMode blendMode)
    {
        VerifyAccess();
        int count = Canvas.Save();
        BlendMode previousBlendMode = BlendMode;
        BlendMode? previousDirectBlendMode = _directBlendMode;
        BlendMode = blendMode;
        _directBlendMode = blendMode;
        return PushState(CanvasStateEntry.DirectBlendModeState(
            previousBlendMode,
            previousDirectBlendMode,
            count,
            _currentTransform));
    }

    /// <summary>
    /// Scales a premultiplied layer by a float opacity without Skia's 8-bit step. A color-matrix filter would clamp
    /// to [0, 1] and crush the out-of-range values an RGBA16F layer may carry.
    /// </summary>
    private static SKRuntimeEffect CreateOpacityScaleEffect()
    {
        const string source =
            """
            uniform half opacity;

            half4 main(half4 color)
            {
                return color * opacity;
            }
            """;
        return SKRuntimeEffect.CreateColorFilter(source, out string? errorText)
               ?? throw new InvalidOperationException(
                   $"Failed to compile the opacity scale color filter: {errorText}");
    }

    private const int MaxCachedOpacityColorFilters = 256;

    private static readonly Lock s_opacityColorFilterLock = new();
    private static readonly Dictionary<int, CachedOpacityColorFilter> s_opacityColorFilters = new(32);
    private static readonly LinkedList<CachedOpacityColorFilter> s_opacityColorFilterLru = new();

    internal sealed class CachedOpacityColorFilter(int key, SKColorFilter filter)
    {
        private int _refCount = 2; // 1 for cache + 1 for the creating caller

        public int Key { get; } = key;

        public SKColorFilter Filter { get; } = filter;

        public LinkedListNode<CachedOpacityColorFilter>? LruNode { get; set; }

        public bool TryAddRef()
        {
            int current = Volatile.Read(ref _refCount);
            while (current > 0)
            {
                int observed = Interlocked.CompareExchange(ref _refCount, current + 1, current);
                if (observed == current)
                    return true;
                current = observed;
            }

            return false;
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                Filter.Dispose();
            }
        }
    }

    /// <summary>
    /// Acquires a reference-counted float-precision opacity color filter from a bounded shared LRU cache.
    /// Evicted filters stay alive until all active callers release them, then dispose deterministically.
    /// </summary>
    private static CachedOpacityColorFilter AcquireOpacityColorFilter(float opacity)
    {
        int key = BitConverter.SingleToInt32Bits(opacity);
        lock (s_opacityColorFilterLock)
        {
            if (s_opacityColorFilters.TryGetValue(key, out CachedOpacityColorFilter? cached)
                && cached.TryAddRef())
            {
                MoveToLruHead(cached);
                return cached;
            }
        }

        SKColorFilter created = CreateOpacityColorFilter(opacity);
        CachedOpacityColorFilter? evicted = null;
        CachedOpacityColorFilter result;
        bool disposeCreated = false;

        lock (s_opacityColorFilterLock)
        {
            if (s_opacityColorFilters.TryGetValue(key, out CachedOpacityColorFilter? existing)
                && existing.TryAddRef())
            {
                MoveToLruHead(existing);
                result = existing;
                disposeCreated = true;
            }
            else
            {
                var entry = new CachedOpacityColorFilter(key, created);
                entry.LruNode = s_opacityColorFilterLru.AddFirst(entry);
                s_opacityColorFilters[key] = entry;
                result = entry;

                if (s_opacityColorFilters.Count > MaxCachedOpacityColorFilters
                    && s_opacityColorFilterLru.Last is { } tailNode)
                {
                    evicted = tailNode.Value;
                    s_opacityColorFilterLru.RemoveLast();
                    evicted.LruNode = null;
                    s_opacityColorFilters.Remove(evicted.Key);
                }
            }
        }

        if (disposeCreated)
            created.Dispose();
        evicted?.Release();
        return result;

        static void MoveToLruHead(CachedOpacityColorFilter entry)
        {
            if (entry.LruNode is { } node && node != s_opacityColorFilterLru.First)
            {
                s_opacityColorFilterLru.Remove(node);
                s_opacityColorFilterLru.AddFirst(node);
            }
        }
    }

    /// <summary>Builds the float-precision group-opacity color filter for one normalized opacity.</summary>
    private static SKColorFilter CreateOpacityColorFilter(float opacity)
    {
        using var uniforms = new SKRuntimeEffectUniforms(s_opacityScaleEffect.Value)
        {
            { "opacity", opacity },
        };
        return s_opacityScaleEffect.Value.MakeColorFilter(uniforms);
    }
}
