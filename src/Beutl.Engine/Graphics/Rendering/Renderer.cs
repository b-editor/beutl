using System.Runtime.CompilerServices;
using Beutl.Composition;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Threading;
using Beutl.Utilities;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Graphics.Rendering;

public class Renderer : IRenderer
{
    private static readonly ILogger s_logger = Log.CreateLogger<Renderer>();

    private readonly ImmediateCanvas _immediateCanvas;
    private readonly RenderTarget _surface;
    private readonly Dispatcher _dispatcher;
    private readonly ConditionalWeakTable<Drawable, Entry> _nodeCache = new();
    private readonly List<Entry> _allCurrentEntries = [];
    private bool _frameContainsScene3D;
    // Every draw reports its warning to the preview; the log gets it only when it changes.
    private string? _loggedWarning;

    private readonly ClearRenderNode _frameClear;
    private readonly CompleteTargetRenderNode _completeTarget;
    private RenderNodeRenderer _frameRenderer;
    private readonly float[] _workingScales;
    private readonly WorkingScaleFallback _workingScaleFallback;
    private RenderCacheOptions _cacheOptions;
    private SKSurface? _exportOutputSurface;
    private BitmapColorSpace? _exportOutputColorSpace;

    private class Entry(DrawableRenderNode node, RenderNodeRenderer renderer, Dispatcher dispatcher) : IDisposable
    {
        private Rect _bounds;
        public bool HasUnknownEffectBounds { get; private set; }

        ~Entry()
        {
            GpuResourceRelease.DispatchFinalizer(
                dispatcher,
                () =>
                {
                    Dispose();
                });
        }

        public DrawableRenderNode Node { get; } = node;

        public RenderNodeRenderer Renderer { get; } = renderer;

        public bool IsDisposed { get; private set; }

        public void InvalidateBounds()
        {
            _bounds = default;
            HasValidBounds = false;
        }

        public Rect GetBounds()
            => HasValidBounds ? _bounds : RecalculateBounds();

        public Rect RecalculateBounds()
        {
            RenderNodeMeasurement measurement = Renderer.Measure();
            _bounds = measurement.QueryBounds;
            HasUnknownEffectBounds = measurement.HasUnknownEffectBounds;
            HasValidBounds = true;
            return _bounds;
        }

        private bool HasValidBounds { get; set; }

        public void Dispose()
        {
            VerifyCleanupAccess(dispatcher);
            if (!IsDisposed)
            {
                IsDisposed = true;
                GC.SuppressFinalize(this);
                Renderer.Dispose();
                Node.Dispose();
            }
        }
    }

    /// <summary>Creates a renderer for one declared purpose.</summary>
    /// <param name="width">The output width in logical units.</param>
    /// <param name="height">The output height in logical units.</param>
    /// <param name="intent">
    /// What the output is for. This is not a hint: it decides whether an intermediate allocation failure
    /// drops the contribution or fails the render, so it has no safe default - a delivery host that let it
    /// default would export a frame missing whatever could not be allocated.
    /// </param>
    /// <param name="renderScale">The output scale applied to the logical size.</param>
    /// <param name="maxWorkingScale">The global upper bound on any intermediate's working density.</param>
    public Renderer(
        int width,
        int height,
        RenderIntent intent,
        float renderScale = 1f,
        float maxWorkingScale = float.PositiveInfinity,
        RenderCacheOptions? cacheOptions = null)
        : this(
            width,
            height,
            intent,
            renderScale,
            maxWorkingScale,
            surface: null,
            cacheOptions: cacheOptions)
    {
    }

    // Test seam: only tests pass a surface, a dispatcher or pool options, so they can render on a CPU target and under a
    // memory limit that a small frame exceeds.
    internal Renderer(
        int width,
        int height,
        RenderIntent intent,
        float renderScale,
        float maxWorkingScale,
        RenderTarget? surface,
        Dispatcher? dispatcher = null,
        RenderCacheOptions? cacheOptions = null,
        RenderTargetPoolOptions? frameTargetPoolOptions = null)
    {
        _cacheOptions = cacheOptions ?? RenderCacheOptions.Default;
        _dispatcher = dispatcher ?? RenderThread.Dispatcher;

        if (!Enum.IsDefined(intent))
        {
            // This constructor owns `surface` from entry.
            surface?.Dispose();
            throw new ArgumentOutOfRangeException(nameof(intent), intent, "Unknown render intent.");
        }

        float outputScale = RenderScaleUtilities.SanitizeOutputScale(renderScale);
        float maxScale = RenderScaleUtilities.SanitizeMaxWorkingScale(maxWorkingScale);
        FrameSize = new PixelSize(width, height);
        OutputScale = outputScale;
        MaxWorkingScale = maxScale;
        Intent = intent;
        DeviceSize = new PixelSize(
            (int)MathF.Ceiling(width * outputScale),
            (int)MathF.Ceiling(height * outputScale));
        _frameClear = new ClearRenderNode(default);
        _completeTarget = new CompleteTargetRenderNode(_frameClear, []);
        _frameRenderer = CreateEntryRenderer(
            _completeTarget,
            RenderRequestPurpose.Frame,
            targetPoolOptions: frameTargetPoolOptions);
        _workingScales = ResolveWorkingScales(outputScale, maxScale);
        _workingScaleFallback = new WorkingScaleFallback(_workingScales.Length, _frameRenderer.MaximumLiveBytes);
        try
        {
            (_immediateCanvas, _surface) = _dispatcher.Invoke(() =>
            {
                RenderTarget? actualSurface = null;
                try
                {
                    actualSurface = surface ?? CreateRootSurface(DeviceSize);
                    if (actualSurface.Width != DeviceSize.Width || actualSurface.Height != DeviceSize.Height)
                    {
                        throw new ArgumentException(
                            "The injected render target must match the renderer device size.",
                            nameof(surface));
                    }

                    var canvas = new ImmediateCanvas(actualSurface, intent, outputScale, maxScale,
                        logicalSize: FrameSize.ToSize(1));
                    return (canvas, actualSurface);
                }
                catch
                {
                    actualSurface?.Dispose();
                    throw;
                }
            });
        }
        catch
        {
            _frameRenderer.Dispose();
            _completeTarget.Dispose();
            _frameClear.Dispose();

            throw;
        }
    }

    /// <summary>Allocates the root output surface, refusing an extent the device cannot attach.</summary>
    /// <remarks>
    /// Unlike a pooled intermediate, the root goes straight to the allocator, so it is measured here before an
    /// over-scaled export reaches the driver as an attachment it may answer with undefined behaviour.
    /// </remarks>
    private static RenderTarget CreateRootSurface(PixelSize deviceSize)
    {
        BufferDimensionBudget budget = BufferDimensionBudget.Resolve(BufferBudgetScope.Allocation);
        if (!budget.Fits(deviceSize))
            throw RenderTargetPool.CreateAllocationFailure(deviceSize, budget.MaxDimension);

        return RenderTarget.Create(deviceSize.Width, deviceSize.Height)
               ?? throw RenderTargetPool.CreateAllocationFailure(deviceSize);
    }

    ~Renderer()
    {
        // A finalizer must never throw or release render-owned resources from the finalizer thread.
        if (Interlocked.CompareExchange(ref _disposeClaimed, 1, 0) != 0)
            return;

        try
        {
            OnDispose(false);
        }
        catch (Exception ex)
        {
            s_logger.LogDebug(ex, "Renderer finalizer: OnDispose threw during last-resort disposal");
        }

        try
        {
            DispatchFinalizerRenderResourceCleanup();
        }
        catch (Exception ex)
        {
            s_logger.LogDebug(ex, "Renderer finalizer: cleanup dispatch threw during last-resort disposal");
        }
    }

    private int _disposeClaimed;

    public bool IsDisposed => Volatile.Read(ref _disposeClaimed) != 0;

    public bool IsGraphicsRendering { get; private set; }

    public RenderCacheOptions CacheOptions
    {
        get => _cacheOptions;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            GpuResourceRelease.RunRequired(_dispatcher, () => SetCacheOptionsCore(value));
        }
    }

    public MediaTime Time { get; internal set; }

    public PixelSize FrameSize { get; }

    /// <summary>Output scale <c>s_out</c> (device px per logical unit). <see cref="FrameSize"/> stays logical.</summary>
    public float OutputScale { get; }

    /// <summary>Working-scale ceiling. Preview: <c>2 * s_out</c>; export: <c>+Inf</c>.</summary>
    public float MaxWorkingScale { get; }

    /// <summary>
    /// Intent applied to every request this renderer issues. <see cref="RenderIntent.Preview"/> drops a
    /// contribution whose intermediate target cannot be allocated; <see cref="RenderIntent.Delivery"/>
    /// fails the render instead, so a delivery-grade output never silently loses content.
    /// </summary>
    public RenderIntent Intent { get; }

    /// <summary>
    /// The physical backing-surface size, <c>ceil(FrameSize × OutputScale)</c>.
    /// Ceiling preserves fractional edge pixels; only place OutputScale sizes a surface.
    /// </summary>
    public PixelSize DeviceSize { get; }

    internal RenderIntent FrameRequestIntent
        => _frameRenderer.DefaultRequest.Intent;

    internal StructuralPlanCacheStatistics FrameStructuralPlanCacheStatistics
        => _frameRenderer.StructuralPlanCacheStatistics;

    internal ProgramCacheStatistics FrameProgramCacheStatistics
        => _frameRenderer.ProgramCacheStatistics;

    internal RenderTargetPoolStatistics FrameTargetPoolStatistics
        => _frameRenderer.TargetPoolStatistics;

    internal long RetainedRenderTargetBytes
        => _frameRenderer.TargetPoolStatistics.RetainedBytes
           + _nodeCache.Sum(static pair => pair.Value.Renderer.TargetPoolStatistics.RetainedBytes);

    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _disposeClaimed, 1, 0) != 0)
            return;

        GC.SuppressFinalize(this);
        OnDispose(true);
        GpuResourceRelease.Run(_dispatcher, DisposeRenderResourcesCore);
    }

    private static void VerifyCleanupAccess(Dispatcher dispatcher)
    {
        if (!dispatcher.CheckAccess() && !dispatcher.HasShutdownFinished)
        {
            dispatcher.VerifyAccess();
        }
    }

    private void DisposeRenderResourcesCore()
    {
        VerifyCleanupAccess(_dispatcher);
        _completeTarget?.UpdateRoots([]);
        _frameRenderer?.Dispose();
        _completeTarget?.Dispose();
        _frameClear?.Dispose();
        _immediateCanvas?.Dispose();
        _exportOutputSurface?.Dispose();
        _exportOutputSurface = null;
        _exportOutputColorSpace = null;
        _surface?.Dispose();
        ClearEntryCachesCore();
        DisposeAllEntriesCore();
    }

    /// <summary>Releases resources owned by a derived renderer.</summary>
    /// <param name="disposing">
    /// <c>true</c> when called synchronously by <see cref="Dispose"/>; <c>false</c> when called by the finalizer.
    /// </param>
    /// <remarks>
    /// <see cref="IsDisposed"/> is already <c>true</c> when this method is called. The <c>true</c> path runs
    /// inline and synchronously on the thread calling <see cref="Dispose"/>. The <c>false</c> path runs inline
    /// on the finalizer thread before render-resource cleanup is dispatched, and must not access
    /// render-thread-affine resources.
    /// </remarks>
    protected virtual void OnDispose(bool disposing)
    {
    }

    public void Render(CompositionFrame frame) => RenderWithDiagnostics(frame);

    internal PreviewRenderDiagnostics RenderWithDiagnostics(CompositionFrame frame)
    {
        _dispatcher.VerifyAccess();
        frame.CancellationToken.ThrowIfCancellationRequested();
        if (IsGraphicsRendering)
            return default;

        try
        {
            IsGraphicsRendering = true;
            Time = frame.Time.Start;
            using (_immediateCanvas.Push())
            {
                return RenderObjects(frame);
            }
        }
        finally
        {
            IsGraphicsRendering = false;
        }
    }

    private PreviewRenderDiagnostics RenderObjects(CompositionFrame frame)
    {
        var pendingEntries = new List<Entry>();
        PreviewRenderDiagnostics diagnostics;
        try
        {
            PrepareEntries(frame, pendingEntries);

            _completeTarget.UpdateRoots(pendingEntries.Select(static entry => (RenderNode)entry.Node));
            diagnostics = RenderRoots(frame.CancellationToken);
        }
        finally
        {
            ClearFrame();
        }

        InvalidateEntryBounds(pendingEntries);
        _allCurrentEntries.AddRange(pendingEntries);
        _frameContainsScene3D = frame.ContainsScene3D;
        if (diagnostics.Warning != _loggedWarning)
        {
            _loggedWarning = diagnostics.Warning;
            if (diagnostics.Warning is { } warning)
                s_logger.LogWarning("A preview render reported a warning. {Reason}", warning);
        }

        return diagnostics;
    }

    // The working densities a frame is drawn at, relative to the output's or to a lower ceiling, when its targets do not fit
    // in memory together.
    // Each takes about half the memory of the one before it.
    private static readonly float[] s_reducedDensities = [1f, 0.7f, 0.5f, 0.35f, 0.25f, 0.18f, 0.125f];

    /// <summary>
    /// Renders the frame, and draws a delivery frame whose targets exceed the request's memory limit again with coarser
    /// intermediates.
    /// </summary>
    /// <remarks>
    /// An effect that needs all of its input, such as an outline, gets it whole however far it reaches past the frame, and
    /// several such inputs can be too much together. A preview leaves that work out; a delivery would fail the export over a
    /// few frames, so they are drawn softer instead. A frame that does not fit at the lowest density still fails.
    /// The next frame starts at the density it can be expected to fit at, instead of failing at the higher ones first.
    /// </remarks>
    private PreviewRenderDiagnostics RenderRoots(CancellationToken cancellationToken)
    {
        if (Intent != RenderIntent.Delivery)
            return _frameRenderer.RenderWithDiagnostics(_immediateCanvas, null, cancellationToken);

        int first = _workingScaleFallback.First;
        for (int step = first; ; step++)
        {
            FrameAttempts++;
            try
            {
                PreviewRenderDiagnostics diagnostics = _frameRenderer.RenderWithDiagnostics(
                    _immediateCanvas,
                    step == 0 ? null : _frameRenderer.DefaultRequest with { MaxWorkingScale = _workingScales[step] },
                    cancellationToken);
                _workingScaleFallback.Succeeded(first, step, _frameRenderer.LastRequestPeakLiveBytes);
                return diagnostics;
            }
            catch (Exception ex) when (step < _workingScales.Length - 1
                                       && ExceptionHelpers.Find<RenderTargetAllocationException>(ex)
                                           is { IsBudgetRefusal: true, MaxDimension: null })
            {
                _workingScaleFallback.Failed(step, ExceptionHelpers.Find<RenderTargetAllocationException>(ex)!.NeededBytes);
                s_logger.LogWarning(ex,
                    "The frame at {Time} exceeds the memory limit of its render targets. Drawing it again with a working scale of at most {Density}.",
                    Time, _workingScales[step + 1]);
            }
        }
    }

    /// <summary>How often a delivery frame was tried, failures included.</summary>
    internal int FrameAttempts { get; private set; }

    private static float[] ResolveWorkingScales(float outputScale, float maxWorkingScale)
    {
        float highest = MathF.Min(maxWorkingScale, outputScale);
        // Under a ceiling no higher than the output's density, the first attempt is already the first of these.
        IEnumerable<float> reduced = s_reducedDensities
            .Skip(maxWorkingScale > outputScale ? 0 : 1)
            .Select(density => highest * density);
        return [maxWorkingScale, .. reduced];
    }

    private void PrepareEntries(CompositionFrame frame, List<Entry> destination)
    {
        foreach (var obj in frame.Objects)
        {
            frame.CancellationToken.ThrowIfCancellationRequested();
            if (obj is not Drawable.Resource drawableResource)
                continue;

            destination.Add(PrepareDrawable(drawableResource));
        }
    }

    private static void InvalidateEntryBounds(List<Entry> entries)
    {
        foreach (Entry entry in entries)
        {
            entry.InvalidateBounds();
        }
    }

    private Entry PrepareDrawable(Drawable.Resource resource)
    {
        Drawable drawable = resource.RequireOriginal();
        Entry entry;
        bool shouldRender;

        if (!_nodeCache.TryGetValue(drawable, out entry!))
        {
            AddDetachedHandler(drawable);
            entry = CreateEntry(resource);
            _nodeCache.Add(drawable, entry);
            shouldRender = true;
        }
        else
        {
            shouldRender = entry.Node.Update(resource) || entry.Node.HasChanges;
        }

        if (shouldRender)
        {
            try
            {
                using var ctx = new GraphicsContext2D(entry.Node, FrameSize.ToSize(1), OutputScale);
                resource.Render(ctx);
            }
            catch
            {
                entry.Node.MarkChanged();
                throw;
            }
        }

        return entry;
    }

    private Entry CreateEntry(Drawable.Resource resource)
    {
        var node = new DrawableRenderNode(resource);
        try
        {
            return new Entry(node, CreateEntryRenderer(node), _dispatcher);
        }
        catch
        {
            node.Dispose();
            throw;
        }
    }

    private RenderNodeRenderer CreateEntryRenderer(
        RenderNode node,
        RenderRequestPurpose purpose = RenderRequestPurpose.Auxiliary,
        RenderCacheOptions? cacheOptions = null,
        Rect? targetDomain = null,
        RenderTargetPoolOptions? targetPoolOptions = null)
        => new(
            node,
            new RenderNodeRenderRequest
            {
                Intent = Intent,
                TargetDomain = targetDomain ?? new Rect(default, FrameSize.ToSize(1)),
                OutputScale = OutputScale,
                MaxWorkingScale = MaxWorkingScale,
                CacheOptions = cacheOptions ?? CacheOptions,
                Purpose = purpose,
            },
            targetFactory: null,
            programCaches: null,
            targetPoolOptions: targetPoolOptions);

    private void AddDetachedHandler(Drawable drawable)
    {
        var weakRef = new WeakReference<Renderer>(this);
        Dispatcher dispatcher = _dispatcher;

        void Handler(object? sender, HierarchyAttachmentEventArgs e)
        {
            if (sender is not Drawable senderDrawable) return;

            senderDrawable.DetachedFromHierarchy -= Handler;
            if (dispatcher.HasShutdownStarted)
            {
                return;
            }

            var drawableRef = new WeakReference<Drawable>(senderDrawable);

            // Detaching happens on the edit thread, but the entry's cache is GPU state owned by the
            // render thread. Queued rather than awaited so an edit never blocks behind a frame.
            dispatcher.Dispatch(() =>
            {
                if (!weakRef.TryGetTarget(out Renderer? renderer)
                    || !drawableRef.TryGetTarget(out Drawable? detachedDrawable))
                {
                    return;
                }

                try
                {
                    renderer.EvictEntryCore(detachedDrawable);
                }
                catch (Exception ex)
                {
                    s_logger.LogWarning(ex, "Failed to dispose a detached drawable's render entry");
                }
            });
        }

        drawable.DetachedFromHierarchy += Handler;
    }

    private void EvictEntryCore(Drawable drawable)
    {
        _dispatcher.VerifyAccess();
        if (_nodeCache.TryGetValue(drawable, out Entry? entry))
        {
            _nodeCache.Remove(drawable);
            entry.Dispose();
        }
    }

    private void ClearFrame()
    {
        _allCurrentEntries.Clear();
    }

    public void UpdateFrame(CompositionFrame frame)
    {
        _dispatcher.VerifyAccess();
        Time = frame.Time.Start;
        ClearFrame();
        var pendingEntries = new List<Entry>();

        PrepareEntries(frame, pendingEntries);
        InvalidateEntryBounds(pendingEntries);
        _allCurrentEntries.AddRange(pendingEntries);
        _frameContainsScene3D = frame.ContainsScene3D;
    }

    public Drawable? HitTest(CompositionFrame frame, Point point)
    {
        _dispatcher.VerifyAccess();
        UpdateFrame(frame);

        for (int i = _allCurrentEntries.Count - 1; i >= 0; i--)
        {
            Entry entry = _allCurrentEntries[i];
            // Same scale pair as the render pass to avoid thrashing scale-stateful nodes.
            if (entry.Renderer.HitTest(point))
            {
                Drawable.Resource? hit = entry.Node.Drawable?.Resource;
                // A presenter's source may cover more than its content. Select an actual drawable,
                // continuing to the layers beneath when only the matte was under the pointer.
                if (HitTestPresented(entry.Node, hit, point) is { } drawable)
                    return drawable;
            }
        }

        return null;
    }

    // Everything at the point, from the top down. What a group holds comes before the group itself, and a text counts with all
    // of its box.
    internal IReadOnlyList<Drawable> HitTestAll(CompositionFrame frame, Point point)
    {
        _dispatcher.VerifyAccess();
        UpdateFrame(frame);

        var hits = new List<Drawable>();
        for (int i = _allCurrentEntries.Count - 1; i >= 0; i--)
        {
            Entry entry = _allCurrentEntries[i];
            // Places what a group holds.
            entry.GetBounds();
            AddHits(entry.Node, point, entry.Renderer.HitTest(point));
        }

        return hits;

        void AddHits(DrawableRenderNode node, Point local, bool isHit)
        {
            if (node.Drawable?.Resource is not { } resource) return;
            if (resource is IContentPresenter presenter)
            {
                if (isHit) AddPresentedHits(node, presenter, local);
                return;
            }

            foreach ((DrawableRenderNode held, RenderNode[] path) in FindHeldNodes(node, []).Reverse())
                AddMappedHits(held, path, local);

            if (resource.GetOriginal() is { } drawable && (isHit || (resource.IsHitByBox && IsInBox(drawable)))) hits.Add(drawable);
        }

        void AddPresentedHits(DrawableRenderNode node, IContentPresenter presenter, Point local)
        {
            int count = hits.Count;
            var children = new Dictionary<Drawable.Resource, (DrawableRenderNode Node, RenderNode[] Path)>(
                ReferenceEqualityComparer.Instance);
            CollectDrawableNodes(node, [], children);
            foreach (Drawable.Resource content in presenter.PresentedSides.SelectMany(side => side.Reverse()))
            {
                if (children.TryGetValue(content, out (DrawableRenderNode Node, RenderNode[] Path) child))
                    AddMappedHits(child.Node, child.Path, local);
            }

            if (hits.Count == count && presenter.UnhitTarget is { } target) hits.Add(target);
        }

        void AddMappedHits(DrawableRenderNode node, RenderNode[] path, Point outer)
        {
            if (MapIntoDrawable(outer, path) is not { } local) return;

            // The point is in the frame, but a group can have moved what is there from beside it.
            Rect domain = new Rect(default, FrameSize.ToSize(1)).Union(new Rect(local, new Size(1, 1)));
            using RenderNodeRenderer renderer = CreateEntryRenderer(node, targetDomain: domain);
            AddHits(node, local, renderer.HitTest(local));
        }

        bool IsInBox(Drawable drawable)
            => GetLocalBoundary(drawable) is var (box, transform)
                && transform.TryInvert(out Matrix inverse)
                && box.Contains(inverse.Transform(point));

        // Those that the container draws itself, each with the nodes above it, outermost first.
        static IEnumerable<(DrawableRenderNode Node, RenderNode[] Path)> FindHeldNodes(ContainerRenderNode container, RenderNode[] path)
            => container.Children.SelectMany(child => child switch
            {
                DrawableRenderNode node => [(node, path)],
                ContainerRenderNode inner => FindHeldNodes(inner, [.. path, inner]),
                _ => Enumerable.Empty<(DrawableRenderNode, RenderNode[])>(),
            });
    }

    // Select a presenter's content, including a matte inside a transition. A transition tries the
    // incoming side first, mapping the point through each side's transforms and clips.
    private Drawable? HitTestPresented(DrawableRenderNode node, Drawable.Resource? resource, Point point)
    {
        if (resource is not IContentPresenter presenter)
            return resource?.GetOriginal();

        var children = new Dictionary<Drawable.Resource, (DrawableRenderNode Node, RenderNode[] Path)>(
            ReferenceEqualityComparer.Instance);
        CollectDrawableNodes(node, [], children);
        foreach (IReadOnlyList<Drawable.Resource> side in presenter.PresentedSides)
        {
            for (int i = side.Count - 1; i >= 0; i--)
            {
                if (!children.TryGetValue(side[i], out (DrawableRenderNode Node, RenderNode[] Path) child)
                    || MapIntoDrawable(point, child.Path) is not { } local)
                {
                    continue;
                }

                using RenderNodeRenderer renderer = CreateEntryRenderer(child.Node);
                if (renderer.HitTest(local) && HitTestPresented(child.Node, side[i], local) is { } hit)
                {
                    return hit;
                }
            }
        }

        return presenter.UnhitTarget;
    }

    // Each drawable node with the container nodes above it, outermost first.
    private static void CollectDrawableNodes(
        ContainerRenderNode container,
        List<RenderNode> path,
        Dictionary<Drawable.Resource, (DrawableRenderNode Node, RenderNode[] Path)> nodes)
    {
        foreach (RenderNode child in container.Children)
        {
            if (child is DrawableRenderNode { Drawable.Resource: { } resource } drawable)
            {
                nodes.TryAdd(resource, (drawable, [.. path]));
                if (resource is IContentPresenter)
                {
                    path.Add(drawable);
                    CollectDrawableNodes(drawable, path, nodes);
                    path.RemoveAt(path.Count - 1);
                }
            }
            else if (child is ContainerRenderNode inner)
            {
                path.Add(inner);
                CollectDrawableNodes(inner, path, nodes);
                path.RemoveAt(path.Count - 1);
            }
        }
    }

    // The node an active transition draws drawable with, and the container nodes above it, outermost first.
    // Null when no transition draws it.
    private (DrawableRenderNode Node, RenderNode[] Path)? FindTransitionedNode(Drawable drawable)
    {
        foreach (Entry entry in _allCurrentEntries)
        {
            if (entry.Node.Drawable?.Resource is not IContentPresenter) continue;

            var children = new Dictionary<Drawable.Resource, (DrawableRenderNode Node, RenderNode[] Path)>(
                ReferenceEqualityComparer.Instance);
            CollectDrawableNodes(entry.Node, [], children);
            foreach (KeyValuePair<Drawable.Resource, (DrawableRenderNode Node, RenderNode[] Path)> child in children)
            {
                if (ReferenceEquals(child.Key.GetOriginal(), drawable))
                {
                    return child.Value;
                }
            }
        }

        return null;
    }

    // The node another entry, such as a group's, draws drawable with, and the container nodes above it, outermost
    // first. Null when no entry draws it inside itself.
    private (Entry Owner, DrawableRenderNode Node, RenderNode[] Path)? FindNestedNode(Drawable drawable)
    {
        var path = new List<RenderNode>();
        foreach (Entry entry in _allCurrentEntries)
        {
            if (Find(entry.Node) is { } node) return (entry, node, [.. path]);
        }

        return null;

        DrawableRenderNode? Find(ContainerRenderNode container)
        {
            foreach (RenderNode child in container.Children)
            {
                if (child is DrawableRenderNode { Drawable.Resource: { } resource } node
                    && ReferenceEquals(resource.GetOriginal(), drawable))
                {
                    return node;
                }

                if (child is ContainerRenderNode inner)
                {
                    path.Add(inner);
                    if (Find(inner) is { } found) return found;
                    path.RemoveAt(path.Count - 1);
                }
            }

            return null;
        }
    }

    private static Rect MapOutOfDrawable(Rect bounds, RenderNode[] path, Matrix? initialTransform = null)
    {
        Matrix pending = initialTransform ?? Matrix.Identity;
        bool hasPending = initialTransform.HasValue;
        for (int i = path.Length - 1; i >= 0; i--)
        {
            switch (path[i])
            {
                case RectClipRenderNode { Operation: ClipOperation.Intersect } clip:
                    if (hasPending)
                    {
                        bounds = bounds.TransformToAABB(pending);
                        pending = Matrix.Identity;
                        hasPending = false;
                    }

                    bounds = bounds.Intersect(clip.Clip);
                    break;
                case TransformRenderNode { TransformOperator: TransformOperator.Prepend } transform:
                    pending *= transform.Transform;
                    hasPending = true;
                    break;
                case DrawableGroup.CustomTransformRenderNode group:
                    pending *= group.Matrix;
                    hasPending = true;
                    break;
            }
        }

        if (hasPending)
        {
            bounds = bounds.TransformToAABB(pending);
        }

        return bounds;
    }

    // The bounds of drawable as a group or decorator draws it: measured on its own and mapped out through the
    // transforms above it. Null when no entry draws it inside itself.
    private Rect? GetNestedBoundary(Drawable drawable, out bool unknown)
    {
        unknown = false;
        if (FindMeasuredNestedNode(drawable) is not { } child) return null;

        // Compose the drawable's own affine transform with enclosing group/decorator transforms before computing
        // an axis-aligned bounding box so canceling rotations (e.g. +45° inside -45°) do not inflate the result.
        if (child.Node.Children is [BlendModeRenderNode
            {
                Children: [TransformRenderNode { TransformOperator: TransformOperator.Prepend } localTransform],
            }]
            && !localTransform.Transform.ContainsPerspective())
        {
            Rect localBounds = default;
            bool hasBounds = false;
            foreach (RenderNode content in localTransform.Children)
            {
                using RenderNodeRenderer contentRenderer = CreateEntryRenderer(content);
                RenderNodeMeasurement measurement = contentRenderer.Measure();
                if (measurement.HasUnknownEffectBounds)
                {
                    unknown = true;
                    return null;
                }
                if (!measurement.HasFragments) continue;
                localBounds = hasBounds ? localBounds.Union(measurement.QueryBounds) : measurement.QueryBounds;
                hasBounds = true;
            }

            if (hasBounds)
            {
                return MapOutOfDrawable(localBounds, child.Path, localTransform.Transform);
            }
        }

        return MeasureOutOfDrawable(child.Node, child.Path, out unknown);
    }

    // FindNestedNode, after the owning entry has measured once when a group's CustomTransformRenderNode lies above:
    // that node reads bounds recorded when its owning entry is measured or rendered.
    private (DrawableRenderNode Node, RenderNode[] Path)? FindMeasuredNestedNode(Drawable drawable)
    {
        if (FindNestedNode(drawable) is not { } nested) return null;

        if (Array.Exists(nested.Path, static node => node is DrawableGroup.CustomTransformRenderNode))
        {
            nested.Owner.GetBounds();
        }

        return (nested.Node, [nested.Owner.Node, .. nested.Path]);
    }

    private Rect? MeasureOutOfDrawable(DrawableRenderNode node, RenderNode[] path, out bool unknown)
    {
        using RenderNodeRenderer renderer = CreateEntryRenderer(node);
        RenderNodeMeasurement measurement = renderer.Measure();
        unknown = measurement.HasUnknownEffectBounds;
        return unknown ? null : MapOutOfDrawable(measurement.QueryBounds, path);
    }

    // Maps a point into the space a drawable is drawn in through the transforms above it, or returns null
    // when a clip or mask above it hides that point.
    private static Point? MapIntoDrawable(Point point, RenderNode[] path)
    {
        foreach (RenderNode node in path)
        {
            switch (node)
            {
                case TransformRenderNode { TransformOperator: TransformOperator.Prepend } transform:
                    if (!transform.Transform.TryInvert(out Matrix inverse)) return null;
                    point = inverse.Transform(point);
                    break;
                case DrawableGroup.CustomTransformRenderNode group:
                    if (!group.Matrix.TryInvert(out Matrix outOfGroup)) return null;
                    point = outOfGroup.Transform(point);
                    break;
                case RectClipRenderNode clip
                    when clip.Clip.Contains(point) != (clip.Operation == ClipOperation.Intersect):
                    return null;
                case GeometryClipRenderNode { Clip: { } geometry } clip
                    when geometry.Resource.FillContains(point) != (clip.Operation == ClipOperation.Intersect):
                    return null;
                case OpacityMaskRenderNode mask when mask.HidesPoint(point):
                    return null;
            }
        }

        return point;
    }

    public Rect[] GetBoundaries(int zIndex) => GetBoundariesCore(zIndex, recalculate: false);

    /// <summary>Gets the drawable's bounds, or null when it is absent or an effect needs to draw to determine them.</summary>
    public Rect? GetBoundary(Drawable drawable) => GetBoundary(drawable, out _);

    internal Rect? GetBoundary(Drawable drawable, out bool unknown)
    {
        _dispatcher.VerifyAccess();
        // A drawable inside an active transition is drawn by the transition's presenter, so it has no entry
        // of its own in this frame.
        if (FindTransitionedNode(drawable) is { } transitioned)
        {
            return MeasureOutOfDrawable(transitioned.Node, transitioned.Path, out unknown);
        }

        bool staleEntry = false;
        if (_nodeCache.TryGetValue(drawable, out Entry? entry))
        {
            if (_allCurrentEntries.Contains(entry))
            {
                Rect bounds = entry.GetBounds();
                unknown = entry.HasUnknownEffectBounds;
                return unknown ? null : bounds;
            }

            staleEntry = true;
        }

        // A group or decorator draws its children inside its own entry. This still resolves a drawable whose
        // cached entry is stale because it moved into a group after it was last drawn on its own.
        Rect? nested = GetNestedBoundary(drawable, out unknown);
        if (unknown || nested.HasValue)
        {
            return nested;
        }

        if (staleEntry)
        {
            // An entry exists but is not included in the current frame (stale). Suggests a draw-lifecycle mismatch.
            if (s_logger.IsEnabled(LogLevel.Debug))
            {
                s_logger.LogDebug(
                    "GetBoundary: stale entry for {DrawableType}#{DrawableHash:X} (cached but not in current frame).",
                    drawable.GetType().Name, RuntimeHelpers.GetHashCode(drawable));
            }
        }
        // Cache miss that also occurs in normal operation (not yet drawn or already evicted).
        else if (s_logger.IsEnabled(LogLevel.Trace))
        {
            s_logger.LogTrace(
                "GetBoundary: drawable {DrawableType}#{DrawableHash:X} not in render-node cache.",
                drawable.GetType().Name, RuntimeHelpers.GetHashCode(drawable));
        }

        return null;
    }

    /// <summary>
    /// Gets the current-frame bounds of a drawable in its own space, inside the transform it is drawn under, with
    /// the matrix that places that space in the frame.
    /// </summary>
    /// <returns>
    /// <see langword="null"/> when the drawable is not in the current frame, draws nothing, does not draw its
    /// content under a transform of its own the way <see cref="Drawable.Resource.RenderCore"/> does, or is drawn under a
    /// perspective transform that takes part of the box past its camera plane.
    /// </returns>
    /// <remarks>
    /// The bounds are what <see cref="GetBoundary"/> measures before the transform maps them, so the box they make
    /// turns with a rotated drawable and its axis-aligned extent is that boundary. Content sized by the frame it
    /// draws into rather than by itself, such as an effect without bounds of its own, has no such box: its boundary
    /// is the frame however the drawable is transformed, so the drawable's layout box is returned for it instead. A
    /// drawable an active transition or a group draws is placed through their transforms too; the transition's clips
    /// are not applied.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The caller does not have render-thread access.</exception>
    internal (Rect Bounds, Matrix Transform)? GetLocalBoundary(Drawable drawable)
        => GetLocalBoundary(drawable, allowDirectContent: false);

    internal Drawable.Resource? TryGetRenderedDrawableResource(Drawable drawable)
    {
        _dispatcher.VerifyAccess();
        if (_nodeCache.TryGetValue(drawable, out Entry? entry)
            && _allCurrentEntries.Contains(entry)
            && entry.Node.Drawable?.Resource is { IsDisposed: false } resource)
        {
            return resource;
        }

        if (FindTransitionedNode(drawable) is { Node.Drawable.Resource: { IsDisposed: false } transitioned })
        {
            return transitioned;
        }

        if (FindNestedNode(drawable) is { Node.Drawable.Resource: { IsDisposed: false } nested })
        {
            return nested;
        }

        return null;
    }

    internal (Rect Bounds, Matrix Transform)? GetLocalBoundary(
        Drawable drawable,
        bool allowDirectContent,
        Size? precomputedLocalSize = null)
    {
        _dispatcher.VerifyAccess();
        if (FindMeasuredNode(drawable) is not { } drawn) return null;

        IReadOnlyList<RenderNode> contents;
        Matrix localMatrix;
        // Drawable.Resource.RenderCore pushes the blend mode, then the transform its content is drawn under.
        if (drawn.Node.Children is [BlendModeRenderNode
            {
                Children: [TransformRenderNode { TransformOperator: TransformOperator.Prepend } transform],
            }])
        {
            contents = transform.Children;
            localMatrix = transform.Transform;
        }
        else if (allowDirectContent && drawn.Node.Drawable?.Resource is { RecordsContentInParentSpace: true })
        {
            contents = drawn.Node.Children;
            localMatrix = Matrix.Identity;
        }
        else
        {
            return null;
        }

        Rect frame = new(default, FrameSize.ToSize(1));
        (Rect bounds, Rect shiftedBounds) = MeasureContentPair(frame.Translate(new Vector(frame.Width, frame.Height)));
        if (!HasArea(bounds)) return null;

        // Content sized by the frame answers any frame with that frame. Measured against a frame moved off its own,
        // it gives other bounds, and its box would snap back to the frame after every scale.
        if (shiftedBounds != bounds)
        {
            if (precomputedLocalSize is { } localSize)
            {
                bounds = new Rect(localSize);
            }
            else
            {
                if (drawn.Node.Drawable?.Resource is not { } resource) return null;
                bounds = new Rect(resource.Measure(frame.Size));
            }
            if (!HasArea(bounds)) return null;
        }

        Matrix outerMatrix = Matrix.Identity;
        foreach (RenderNode node in drawn.Path)
        {
            if (node is TransformRenderNode { TransformOperator: TransformOperator.Prepend } outer)
            {
                outerMatrix = outer.Transform * outerMatrix;
            }
            else if (node is DrawableGroup.CustomTransformRenderNode group)
            {
                outerMatrix = group.Matrix * outerMatrix;
            }
        }

        // A perspective transform maps the corners onto the quad drawn between them only while all of them stay in
        // front of its camera plane. A corner past it is reflected through the origin, where GetBoundary clips.
        Matrix matrix = localMatrix * outerMatrix;
        if (matrix.ContainsPerspective())
        {
            foreach (Point corner in (ReadOnlySpan<Point>)[bounds.TopLeft, bounds.TopRight, bounds.BottomRight, bounds.BottomLeft])
            {
                if (!(matrix.GetTransformDivisor(corner) >= Rect.DefaultNearPlane)) return null;
            }
        }

        return (bounds, matrix);

        // Reuse one RenderNodeRenderer per child across both domains instead of creating and disposing two.
        (Rect Bounds, Rect ShiftedBounds) MeasureContentPair(Rect shiftedDomain)
        {
            Rect measured = default;
            Rect shifted = default;
            foreach (RenderNode content in contents)
            {
                using RenderNodeRenderer renderer = CreateEntryRenderer(content, targetDomain: null);
                measured = measured.Union(renderer.Measure().QueryBounds);
                shifted = shifted.Union(renderer.Measure(renderer.DefaultRequest with { TargetDomain = shiftedDomain }).QueryBounds);
            }

            return (measured, shifted);
        }

        static bool HasArea(Rect rect)
            => RenderRectValidation.IsFiniteNonNegative(rect) && rect.Width > 0 && rect.Height > 0;
    }

    // The matrices that drawable is drawn under in the current frame, from the outermost to its own. Null when it is not in the
    // frame, or does not draw under a transform of its own.
    internal DrawnTransform[]? GetDrawnTransforms(Drawable drawable)
    {
        _dispatcher.VerifyAccess();
        if (FindMeasuredNode(drawable) is not { } drawn || ReadDrawnTransforms(drawn.Node) is not [{ IsGroup: false } own]) return null;

        var way = new HashSet<RenderNode>(drawn.Path, ReferenceEqualityComparer.Instance) { drawn.Node };
        var transforms = new List<DrawnTransform>();
        DrawableRenderNode? holder = null;
        foreach (RenderNode node in drawn.Path)
        {
            switch (node)
            {
                case DrawableRenderNode outer:
                    holder = outer;
                    break;
                case DrawableGroup.CustomTransformRenderNode group:
                    transforms.Add(ReadDrawnTransform(holder?.Drawable?.Resource, group) with
                    {
                        Others = [.. FindHeldNodes(group).SelectMany(held => ReadDrawnTransforms(held, way))],
                    });
                    break;
                case TransformRenderNode { TransformOperator: TransformOperator.Prepend } transform:
                    transforms.Add(ReadDrawnTransform(
                        holder is not null && FindTransformNodes(holder).Contains(transform) ? holder.Drawable?.Resource : null, transform));
                    break;
            }
        }

        return [.. transforms, own];

        static IEnumerable<DrawableRenderNode> FindHeldNodes(ContainerRenderNode container)
            => container.Children.SelectMany(child => child switch
            {
                DrawableRenderNode node => [node],
                ContainerRenderNode inner => FindHeldNodes(inner),
                _ => [],
            });
    }

    // Drawable.Resource.RenderCore pushes the blend mode, then the transform its content is drawn under. A decorator does so for each
    // drawable in it.
    private static IEnumerable<RenderNode> FindTransformNodes(DrawableRenderNode node)
        => node.Children.OfType<BlendModeRenderNode>().Where(blend => blend.Children.Count == 1).Select(blend => blend.Children[0]);

    // The transforms of the drawable itself, without those it is in. Of a drawable among except, only those of its other branches.
    private DrawnTransform[] ReadDrawnTransforms(DrawableRenderNode node, HashSet<RenderNode>? except = null)
        => except?.Contains(node) == true && !FindTransformNodes(node).Any(except.Contains)
            ? []
            : [.. FindTransformNodes(node).Where(item => except?.Contains(item) != true)
                .Select(item => ReadDrawnTransform(node.Drawable?.Resource, item)).OfType<DrawnTransform>()];

    // It is of no drawable when resource is null.
    private DrawnTransform? ReadDrawnTransform(Drawable.Resource? resource, RenderNode node)
        => node switch
        {
            DrawableGroup.CustomTransformRenderNode group => ReadDrawnTransform(resource, group),
            TransformRenderNode { TransformOperator: TransformOperator.Prepend } transform => ReadDrawnTransform(resource, transform),
            _ => null,
        };

    private static DrawnTransform ReadDrawnTransform(Drawable.Resource? resource, DrawableGroup.CustomTransformRenderNode node)
        => new(resource?.GetOriginal(), node.Matrix)
        {
            Transform = node.Transform?.Resource.Matrix ?? Matrix.Identity,
            TransformOrigin = node.TransformOrigin,
            Bounds = node.Bounds.Value,
            IsGroup = true,
        };

    private DrawnTransform ReadDrawnTransform(Drawable.Resource? resource, TransformRenderNode node)
    {
        if (resource is null) return new DrawnTransform(null, node.Transform);

        Rect bounds = default;
        foreach (RenderNode content in node.Children)
        {
            using RenderNodeRenderer renderer = CreateEntryRenderer(content, targetDomain: null);
            bounds = bounds.Union(renderer.Measure().QueryBounds);
        }

        // The origin is within what the drawable measures, and what it draws can go beyond.
        Point origin = resource.TransformOrigin.ToPixels(resource.Measure(FrameSize.ToSize(1)));
        return new DrawnTransform(resource.GetOriginal(), node.Transform)
        {
            Transform = resource.Transform?.Matrix ?? Matrix.Identity,
            TransformOrigin = new RelativePoint(origin, RelativeUnit.Absolute),
            Bounds = bounds,
        };
    }

    private (DrawableRenderNode Node, RenderNode[] Path)? FindMeasuredNode(Drawable drawable)
        => FindTransitionedNode(drawable)
            ?? (_nodeCache.TryGetValue(drawable, out Entry? entry) && _allCurrentEntries.Contains(entry)
                ? (entry.Node, [])
                : FindMeasuredNestedNode(drawable));

    /// <summary>Recalculates and caches current-frame bounds for drawables at the specified z-index.</summary>
    /// <remarks>This method must be called on the render thread.</remarks>
    /// <exception cref="InvalidOperationException">The caller does not have render-thread access.</exception>
    public Rect[] RecalculateBoundaries(int zIndex) => GetBoundariesCore(zIndex, recalculate: true);

    private Rect[] GetBoundariesCore(int zIndex, bool recalculate)
    {
        _dispatcher.VerifyAccess();
        return [.. _allCurrentEntries
            .Where(e => e.Node.Drawable?.Resource.RequireOriginal().ZIndex.Value == zIndex)
            .Select(e => recalculate ? e.RecalculateBounds() : e.GetBounds())];
    }

    public DrawableRenderNode? FindRenderNode(Drawable drawable)
    {
        _dispatcher.VerifyAccess();
        if (_nodeCache.TryGetValue(drawable, out Entry? entry))
        {
            return entry.Node;
        }

        foreach (var item in _nodeCache)
        {
            if (item.Value.Node is not ContainerRenderNode container) continue;

            var result = FindChildRenderNode(container, drawable);
            if (result != null)
                return result;
        }

        return null;
    }

    private static DrawableRenderNode? FindChildRenderNode(ContainerRenderNode container, Drawable drawable)
    {
        foreach (var child in container.Children)
        {
            // A drawable node is a container too, so it is compared before the nodes it holds are searched.
            if (child is DrawableRenderNode childDrawable &&
                childDrawable.Drawable?.Resource.GetOriginal() == drawable)
            {
                return childDrawable;
            }

            if (child is ContainerRenderNode childContainer)
            {
                var result = FindChildRenderNode(childContainer, drawable);
                if (result != null)
                    return result;
            }
        }

        return null;
    }

    public Bitmap Snapshot()
    {
        _dispatcher.VerifyAccess();
        return _surface.Snapshot();
    }

    // A cached 3D preview may contain a handle even after its selection changed. Replay 3D frames
    // without gizmos, preserving both the editor surface and preview allocation-failure behavior.
    internal Bitmap? SnapshotWithoutGizmos()
    {
        _dispatcher.VerifyAccess();
        if (!_frameContainsScene3D && !_allCurrentEntries.Any(entry => ContainsScene3DNode(entry.Node)))
            return null;

        _completeTarget.UpdateRoots(_allCurrentEntries.Select(static entry => (RenderNode)entry.Node));
        using var raster = _frameRenderer.Rasterize(_frameRenderer.DefaultRequest with
        {
            SuppressGizmos = true,
            // Editor output caches may contain handles; do not read or replace them for this replay.
            CacheOptions = RenderCacheOptions.Disabled,
            ManageCacheLifecycle = false,
            Purpose = RenderRequestPurpose.Auxiliary,
            RequestedRegion = new Rect(default, FrameSize.ToSize(1)),
        });
        return raster.Bitmap!.Clone();

        static bool ContainsScene3DNode(RenderNode node)
        {
            // Also support render nodes supplied directly, outside composition reconciliation.
            if (node is Graphics3D.Scene3DRenderNode)
                return true;

            foreach (RenderNode child in node.ChildNodes)
                if (ContainsScene3DNode(child))
                    return true;
            return false;
        }
    }

    /// <summary>
    /// Reads the current surface into an existing <paramref name="destination"/> bitmap, reusing it
    /// instead of allocating a fresh snapshot. See <see cref="RenderTarget.SnapshotInto(Bitmap)"/>.
    /// </summary>
    public void SnapshotInto(Bitmap destination)
    {
        _dispatcher.VerifyAccess();
        _surface.SnapshotInto(destination);
    }

    /// <summary>
    /// Reads the current surface back without waiting for the GPU. See <see cref="RenderTarget.SnapshotAsync()"/>.
    /// </summary>
    public Task<Bitmap> SnapshotAsync()
    {
        _dispatcher.VerifyAccess();
        return _surface.SnapshotAsync();
    }

    // As SnapshotAsync(), and with drainReclaimOnCompletion the render targets that drawing the frame deferred are
    // released as soon as the read completes. A caller that reads frame after frame wants that, so that they do not
    // pile up until the queue's next full flush.
    internal Task<Bitmap> SnapshotAsync(bool drainReclaimOnCompletion)
    {
        _dispatcher.VerifyAccess();
        return _surface.SnapshotAsync(drainReclaimOnCompletion);
    }

    /// <summary>
    /// Reads the rendered frame back at <see cref="FrameSize"/>, performing supersample downscaling and optional
    /// linear-F16 to SDR <see cref="BitmapColorType.Bgra8888"/> conversion with dithering on the GPU prior to
    /// async readback whenever backed by a GPU context.
    /// </summary>
    internal Task<Bitmap> SnapshotExportFrameAsync(BitmapColorSpace? sdrTargetColorSpace)
    {
        _dispatcher.VerifyAccess();
        bool needsDownscale = DeviceSize != FrameSize;
        if (!needsDownscale && sdrTargetColorSpace is null)
            return _surface.SnapshotAsync(drainReclaimOnCompletion: true);

        if (_surface.RawValue.Context is GRContext grContext)
        {
            SKSurface? exportSurface = GetOrCreateExportOutputSurface(grContext, sdrTargetColorSpace);
            if (exportSurface is not null)
            {
                _surface.PrepareBackendForSkiaSampling();
                using SKImage? srcImage = _surface.Value.Snapshot();
                if (srcImage is not null)
                {
                    SKSamplingOptions sampling = needsDownscale
                        ? SupersampleDownscaler.SamplingFor(OutputScale)
                        : SKSamplingOptions.Default;
                    using var paint = new SKPaint
                    {
                        BlendMode = SKBlendMode.Src,
                        IsDither = sdrTargetColorSpace is not null,
                    };
                    exportSurface.Canvas.DrawImage(
                        srcImage,
                        new SKRect(0, 0, FrameSize.Width, FrameSize.Height),
                        sampling,
                        paint);

                    Bitmap destination = sdrTargetColorSpace is not null
                        ? Bitmap.CreateUninitialized(
                            FrameSize.Width,
                            FrameSize.Height,
                            BitmapColorType.Bgra8888,
                            BitmapAlphaType.Premul,
                            sdrTargetColorSpace)
                        : Bitmap.CreateUninitialized(
                            FrameSize.Width,
                            FrameSize.Height,
                            BitmapColorType.RgbaF16,
                            BitmapAlphaType.Premul,
                            BitmapColorSpace.LinearSrgb);

                    return RenderTarget.ReadSurfaceAsync(
                        exportSurface,
                        destination,
                        _dispatcher,
                        drainReclaimOnCompletion: true);
                }
            }
        }

        // CPU fallback (or GPU surface allocation failure): downscale / convert off-GPU.
        Task<Bitmap> rawTask = _surface.SnapshotAsync(drainReclaimOnCompletion: true);
        return FinalizeExportFrameOnCpuAsync(rawTask, FrameSize, OutputScale, sdrTargetColorSpace);
    }

    private SKSurface? GetOrCreateExportOutputSurface(GRContext grContext, BitmapColorSpace? sdrTargetColorSpace)
    {
        if (_exportOutputSurface is not null && Equals(_exportOutputColorSpace, sdrTargetColorSpace))
            return _exportOutputSurface;

        _exportOutputSurface?.Dispose();
        _exportOutputSurface = null;
        _exportOutputColorSpace = null;

        SKImageInfo info = sdrTargetColorSpace is not null
            ? new SKImageInfo(
                FrameSize.Width,
                FrameSize.Height,
                SKColorType.Bgra8888,
                SKAlphaType.Premul,
                sdrTargetColorSpace.SKColorSpace)
            : new SKImageInfo(
                FrameSize.Width,
                FrameSize.Height,
                SKColorType.RgbaF16,
                SKAlphaType.Premul,
                SKColorSpace.CreateSrgbLinear());

        _exportOutputSurface = SKSurface.Create(grContext, budgeted: false, info);
        if (_exportOutputSurface is not null)
        {
            GpuResourceRelease.FreedByOwner(_exportOutputSurface);
            _exportOutputColorSpace = sdrTargetColorSpace;
        }
        return _exportOutputSurface;
    }

    private static async Task<Bitmap> FinalizeExportFrameOnCpuAsync(
        Task<Bitmap> rawTask,
        PixelSize frameSize,
        float outputScale,
        BitmapColorSpace? sdrTargetColorSpace)
    {
        Bitmap snapshot = await rawTask.ConfigureAwait(false);
        Bitmap current = snapshot;
        try
        {
            Bitmap downscaled = SupersampleDownscaler.ToFrameSize(current, frameSize, outputScale);
            if (!ReferenceEquals(downscaled, current))
            {
                current.Dispose();
                current = downscaled;
            }

            if (sdrTargetColorSpace is not null)
            {
                Bitmap converted = current.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, sdrTargetColorSpace);
                current.Dispose();
                current = converted;
            }

            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Allocates a bitmap in the format <see cref="Snapshot()"/> produces, suitable as a reusable
    /// destination for <see cref="SnapshotInto(Bitmap)"/>. See <see cref="RenderTarget.CreateSnapshotBitmap()"/>.
    /// </summary>
    public Bitmap CreateSnapshotBitmap() => _surface.CreateSnapshotBitmap();

    /// <summary>
    /// Releases reusable intermediate render targets retained by this renderer.
    /// </summary>
    /// <returns>The number of pooled target bytes released.</returns>
    /// <remarks>
    /// Call this between frames on long-running delivery renders to bound backend memory. The current
    /// output surface and compiled render plans remain intact, so the next frame only recreates the
    /// intermediate targets it needs.
    /// </remarks>
    public long ReleaseRetainedRenderTargets()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return GpuResourceRelease.RunRequired(_dispatcher, ReleaseRetainedRenderTargetsCore);
    }

    private long ReleaseRetainedRenderTargetsCore()
    {
        _dispatcher.VerifyAccess();
        // Flush and drain deferred GPU lease returns first so targets deferred across async-readback
        // frames return to their pools before eviction rather than repopulating the pool afterwards.
        if (GraphicsContextFactory.SharedContext is { } syncContext)
        {
            syncContext.SkiaContext.Flush(submit: true, synchronous: true);
            GpuResourceReclaimQueue.DrainAfterContextSync();
        }

        long released = _frameRenderer.ReleaseRetainedTargets();
        foreach (KeyValuePair<Drawable, Entry> pair in _nodeCache)
        {
            released = checked(released + pair.Value.Renderer.ReleaseRetainedTargets());
        }

        if (released > 0 && GraphicsContextFactory.SharedContext is { } context)
        {
            // Pool slots wrap textures Beutl owns. Finish queued work before destroying them.
            // The released byte count says nothing about the scratch resources in Skia's shared
            // cache, so let Skia manage that cache within its own budget.
            context.SkiaContext.Flush(submit: true, synchronous: true);
            GpuResourceReclaimQueue.DrainAfterContextSync();
        }

        return released;
    }

    /// <summary>Clears this renderer's owned caches. Shared compiled programs remain available to other renderers.</summary>
    public void ClearAllCaches()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        GpuResourceRelease.RunRequired(_dispatcher, ClearAllCachesCore);
    }

    private void SetCacheOptionsCore(RenderCacheOptions value)
    {
        ResetAllCachesCore(value, updateCacheOptions: true);
    }

    private void ClearAllCachesCore()
    {
        ResetAllCachesCore(_cacheOptions, updateCacheOptions: false);
    }

    private void ResetAllCachesCore(RenderCacheOptions cacheOptions, bool updateCacheOptions)
    {
        _dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        _completeTarget.UpdateRoots([]);
        RenderNodeRenderer replacement = CreateEntryRenderer(
            _completeTarget,
            RenderRequestPurpose.Frame,
            cacheOptions);
        RenderNodeRenderer previous = _frameRenderer;
        _frameRenderer = replacement;
        if (updateCacheOptions)
            _cacheOptions = cacheOptions;
        previous.Dispose();
        ClearEntryCachesCore();
    }

    private void ClearEntryCachesCore()
    {
        VerifyCleanupAccess(_dispatcher);
        var entries = _nodeCache.ToArray();
        _nodeCache.Clear();
        _allCurrentEntries.Clear();
        DisposeEntries(entries);
    }

    private void DisposeAllEntriesCore()
    {
        VerifyCleanupAccess(_dispatcher);
        var entries = _nodeCache.ToArray();
        _nodeCache.Clear();
        DisposeEntries(entries);
    }

    private static void DisposeEntries(KeyValuePair<Drawable, Entry>[] entries)
    {
        foreach (var item in entries)
        {
            item.Value.Dispose();
        }
    }

    private void DispatchFinalizerRenderResourceCleanup()
    {
        GpuResourceRelease.DispatchFinalizer(_dispatcher, () =>
        {
            try
            {
                DisposeRenderResourcesCore();
            }
            catch (Exception ex)
            {
                s_logger.LogDebug(
                    ex,
                    "Renderer finalizer: render resource cleanup threw during last-resort disposal");
            }
        });
    }

    public static ImmediateCanvas GetInternalCanvas(Renderer renderer)
    {
        return renderer._immediateCanvas;
    }
}
