using Beutl.Graphics.Backend;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.Rendering;

/// <summary>
/// Records, plans, and executes one render-node root while retaining reusable plans, programs, and targets.
/// </summary>
/// <remarks>
/// The renderer borrows <see cref="Root"/>, its target factory, render destinations, and returned rasterizations.
/// It owns its plan cache, shader-graph images and pooled targets, and borrows shared compiled programs.
/// Public calls on one instance are synchronous and must not overlap. After <see cref="Dispose"/>, every public
/// rendering or metadata method throws <see cref="ObjectDisposedException"/>.
/// </remarks>
public sealed class RenderNodeRenderer : IDisposable
{
    private readonly RenderTargetPool _targetPool;
    private readonly StructuralPlanCache _structuralPlanCache;
    private readonly RenderProgramCaches _programCaches;
    private RenderCacheDeviceContextIdentity? _programCacheContext;
    private RenderNodeCacheLifecycle? _cacheLifecycle;

    /// <summary>Creates a renderer for a caller-owned root node.</summary>
    /// <param name="root">The non-null caller-owned root recorded for every request.</param>
    /// <param name="defaultRequest">The non-null default request copied for the renderer lifetime.</param>
    /// <param name="targetFactory">
    /// The optional caller-owned factory for renderer-owned intermediate targets, or <see langword="null"/>
    /// to use the engine's current-backend RGBA16F allocator.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="root"/> or <paramref name="defaultRequest"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The configured render intent or request purpose is not defined.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// A configured target domain or requested region is not finite, or the target domain is empty.
    /// </exception>
    public RenderNodeRenderer(
        RenderNode root,
        RenderNodeRenderRequest defaultRequest,
        IRenderTargetFactory? targetFactory = null)
        : this(root, defaultRequest, targetFactory, programCaches: null)
    {
    }

    // A caller supplying an isolated family transfers its ownership to this renderer.
    internal RenderNodeRenderer(
        RenderNode root,
        RenderNodeRenderRequest defaultRequest,
        IRenderTargetFactory? targetFactory,
        RenderProgramCaches? programCaches,
        RenderTargetPoolOptions? targetPoolOptions = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(defaultRequest);

        Root = root;
        DefaultRequest = CopyAndSanitizeRequest(defaultRequest);
        _targetPool = new RenderTargetPool(targetFactory, targetPoolOptions);
        _structuralPlanCache = new StructuralPlanCache();
        _programCaches = programCaches ?? RenderProgramCaches.CreateWithSharedPrograms();
    }

    /// <summary>Gets the caller-owned root node.</summary>
    public RenderNode Root { get; }

    /// <summary>Gets the sanitized default request snapshot owned by this renderer.</summary>
    public RenderNodeRenderRequest DefaultRequest { get; }

    /// <summary>Gets whether this renderer has released its owned state.</summary>
    public bool IsDisposed { get; private set; }

    internal RenderExecutionStatistics LastExecutionStatistics { get; private set; }

    internal StructuralPlanCacheStatistics StructuralPlanCacheStatistics
        => _structuralPlanCache.Statistics;

    internal ProgramCacheStatistics ProgramCacheStatistics => _programCaches.Statistics;

    internal RenderTargetPoolStatistics TargetPoolStatistics => _targetPool.Statistics;

    internal long RetainedShaderGraphImageBytes => _programCaches.ShaderGraphImages?.RetainedBytes ?? 0;

    /// <returns>The bytes held by idle pooled targets. This excludes the separate shader graph image cache.</returns>
    internal long ReleaseRetainedTargets()
    {
        ThrowIfDisposed();
        _programCaches.ShaderGraphImages?.Clear();
        return _targetPool.ReleaseRetainedTargets();
    }

    /// <summary>Synchronously renders the selected root stream into a borrowed destination.</summary>
    /// <param name="destination">The non-null caller-owned destination canvas.</param>
    /// <param name="requestOptions">
    /// A complete request, or <see langword="null"/> to use <see cref="DefaultRequest"/>.
    /// The destination supplies output scale and target domain; its maximum working scale clamps this request.
    /// </param>
    /// <remarks>
    /// The call preserves the destination's active transform, clip, opacity, blend mode, density, and ownership.
    /// A singular active transform completes value-only self-bounded work as a successful no-op. Domain-independent
    /// target effects still execute for ordering, while work that requires the destination's root target domain
    /// remains invalid because no inverse domain exists. The call does not close, dispose, flush, submit, clear, or
    /// snapshot the destination implicitly. Expanded execution preserves rectangular clips exactly. Because Skia
    /// does not expose the active clip path, a non-rectangular destination clip is reproduced conservatively by its
    /// device bounding box; the destination's original clip still constrains the final commit.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="destination"/> is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException">This renderer or <paramref name="destination"/> is disposed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The request purpose is reserved for metadata-only measurement or hit testing.
    /// </exception>
    public void Render(
        ImmediateCanvas destination,
        RenderNodeRenderRequest? requestOptions = null) => Render(destination, requestOptions, default);

    /// <summary>Renders a request, allowing cancellation between render fragments.</summary>
    public void Render(
        ImmediateCanvas destination,
        RenderNodeRenderRequest? requestOptions,
        CancellationToken cancellationToken)
        => RenderWithDiagnostics(destination, requestOptions, cancellationToken);

    internal PreviewRenderDiagnostics RenderWithDiagnostics(
        ImmediateCanvas destination,
        RenderNodeRenderRequest? requestOptions,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RenderExecutionCallbackGuard.ThrowIfRendererLaunchForbidden();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(destination);
        ObjectDisposedException.ThrowIf(destination.IsDisposed, destination);
        RenderNodeRenderRequest effectiveRequest = ResolveRequest(requestOptions);
        // The canvas says what its surface is for; the request says what this call is for. Delivery is the
        // stricter of the two - it fails on an allocation a preview would drop - so a delivery canvas is
        // never written by a request that would silently leave content out of it. The working-scale ceiling
        // below reconciles the pair the same way, by taking the lower of them rather than the request's
        // alone.
        if (destination.Intent == RenderIntent.Delivery
            && effectiveRequest.Intent != RenderIntent.Delivery)
        {
            effectiveRequest = effectiveRequest with { Intent = RenderIntent.Delivery };
        }

        ThrowIfInvalidExecutionPurpose(effectiveRequest.Purpose);

        bool hasExplicitEmptySelection = effectiveRequest.RequestedRegion is { } requested
                                         && (requested.Width == 0 || requested.Height == 0);
        float maxWorkingScale = MathF.Min(effectiveRequest.MaxWorkingScale, destination.MaxWorkingScale);
        bool hasInvertibleDestination = TryResolveDestinationTargetDomain(destination, out Rect resolvedTargetDomain);
        Rect? targetDomain = hasInvertibleDestination ? resolvedTargetDomain : null;
        RenderTargetLeaseSession targets = _targetPool.BeginSession(
            effectiveRequest.Intent,
            destination._renderTarget);
        targets.OutputDensity = destination.Density;
        CompiledRenderRequest? request = null;
        RenderRequestOwner? owner = null;
        RenderNodeCacheLifecycle? cacheLifecycle = null;
        try
        {
            cacheLifecycle = effectiveRequest.ManageCacheLifecycle ? BeginCacheLifecycle() : null;
            request = RecordAndCompile(
                effectiveRequest.Purpose,
                destination.Density,
                maxWorkingScale,
                targetDomain,
                targets,
                effectiveRequest,
                DeviceGridAlignment.ResolveLogicalOffset(destination));
            owner = request.Request.Options.Owner;
            var executor = new RenderRequestExecutor(
                targets,
                _programCaches,
                cancellationToken: cancellationToken);
            if (!hasInvertibleDestination && !request.Measurement.HasTargetEffects)
            {
                executor.CompleteNoOp(request);
            }
            else if (hasExplicitEmptySelection)
            {
                executor.CompleteEmptySelection(request);
            }
            else if (request.ExecutionTargetBounds == request.SelectedOutputBounds)
            {
                executor.Execute(request, destination);
            }
            else
            {
                if (destination.HasActiveSaveLayer)
                {
                    throw new InvalidOperationException(
                        "Expanded render execution cannot copy a destination while an ImmediateCanvas SaveLayer scope is active. Close the layer before rendering the expanded request.");
                }

                ExecuteWithExpandedTarget(
                    request,
                    destination,
                    targets,
                    executor,
                    maxWorkingScale);
            }
            LastExecutionStatistics = executor.Statistics;
        }
        catch (Exception ex)
        {
            owner?.RecordPrimaryFailure(ex);
            cacheLifecycle?.Release();
            throw;
        }
        finally
        {
            request?.Dispose();
            targets.Dispose();
        }

        try
        {
            owner?.ThrowIfFailed();
            targets.ThrowIfCleanupFailed();
        }
        catch
        {
            cacheLifecycle?.Release();
            throw;
        }

        cacheLifecycle?.CompleteSuccessfully(
            effectiveRequest.Purpose is RenderRequestPurpose.Frame or RenderRequestPurpose.CacheWarmup);
        return owner?.PreviewDiagnostics ?? default;
    }

    private static void ExecuteWithExpandedTarget(
        CompiledRenderRequest request,
        ImmediateCanvas destination,
        RenderTargetLeaseSession targets,
        RenderRequestExecutor executor,
        float maxWorkingScale)
    {
        RenderTargetLease? executionLease = null;
        ImmediateCanvas? executionCanvas = null;
        IDisposable? destinationClip = null;

        void FinalizeExternalResources()
        {
            IDisposable? clipToDispose = destinationClip;
            destinationClip = null;
            ImmediateCanvas? canvasToDispose = executionCanvas;
            executionCanvas = null;
            RenderTargetLease? leaseToDispose = executionLease;
            executionLease = null;
            DisposeExecutionResources(clipToDispose, canvasToDispose, leaseToDispose);
        }

        try
        {
            executionLease = targets.TryAcquire(destination.DeviceSize);
            if (executionLease is null)
                return;

            SKRectI destinationDeviceClip = destination.Canvas.DeviceClipBounds;
            var executionLogicalSize = new Size(
                destination.DeviceSize.Width / destination.Density,
                destination.DeviceSize.Height / destination.Density);
            executionCanvas = ImmediateCanvas.CreateExecutorManaged(
                executionLease.Target,
                destination.Density,
                maxWorkingScale,
                executionLogicalSize,
                request.Request.Options.Intent,
                destination.DeviceOrigin);
            executionCanvas.Transform = destination.Transform;
            using (executionCanvas.PushDeviceSpace())
            using (SurfaceSnapshot.Lease priorTarget = SurfaceSnapshot.Take(destination._renderTarget.Value))
            using (var copyPaint = new SKPaint { BlendMode = SKBlendMode.Src })
            {
                executionCanvas.Canvas.DrawImage(priorTarget.Image, 0, 0, SKSamplingOptions.Default, copyPaint);
            }

            destinationClip = PushExpandedDestinationClip(executionCanvas, destinationDeviceClip);
            executionCanvas.Opacity = destination.Opacity;
            executionCanvas.BlendMode = destination.BlendMode;
            executor.Execute(
                request,
                executionCanvas,
                () => CommitExpandedTarget(
                    executionCanvas,
                    destination,
                    request.SelectedOutputBounds),
                request.ExecutionTargetBounds,
                FinalizeExternalResources);
        }
        finally
        {
            DisposeExecutionResources(
                destinationClip,
                executionCanvas,
                executionLease);
        }
    }

    private static IDisposable PushExpandedDestinationClip(
        ImmediateCanvas executionCanvas,
        SKRectI destinationDeviceClip)
    {
        Matrix transform = executionCanvas.Transform;
        executionCanvas.Transform = Matrix.Identity;
        try
        {
            return executionCanvas.PushClip(new Rect(
                destinationDeviceClip.Left,
                destinationDeviceClip.Top,
                destinationDeviceClip.Width,
                destinationDeviceClip.Height));
        }
        finally
        {
            executionCanvas.Transform = transform;
        }
    }

    private static void CommitExpandedTarget(
        ImmediateCanvas executionCanvas,
        ImmediateCanvas destination,
        Rect selectedOutputBounds)
    {
        if (selectedOutputBounds.Width == 0 || selectedOutputBounds.Height == 0)
            return;

        using SurfaceSnapshot.Lease completedSnapshot = SurfaceSnapshot.Take(executionCanvas._renderTarget.Value);
        SKImage completedTarget = completedSnapshot.Image;
        using (destination.PushClip(selectedOutputBounds))
        using (destination.PushDeviceSpace())
        using (var commitPaint = new SKPaint { BlendMode = SKBlendMode.Src })
        {
            destination.Canvas.DrawImage(completedTarget, 0, 0, SKSamplingOptions.Default, commitPaint);
        }
    }

    /// <summary>Synchronously rasterizes the selected output into a new caller-owned result.</summary>
    /// <returns>
    /// A non-null disposable result. Its bitmap is null only for a successful empty selection and remains valid
    /// after this renderer is disposed.
    /// </returns>
    /// <remarks>
    /// The result exclusively owns its bitmap; callers dispose the result rather than the bitmap. A non-empty
    /// result reports the device-pixel-aligned cover of the selected output, so its bounds scaled by
    /// <see cref="RenderNodeRenderRequest.OutputScale"/> are exactly the returned bitmap's pixel extent and
    /// origin.
    /// </remarks>
    /// <param name="requestOptions">
    /// A complete request, or <see langword="null"/> to use <see cref="DefaultRequest"/>.
    /// </param>
    /// <exception cref="ObjectDisposedException">This renderer is disposed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The request purpose is reserved for metadata-only measurement or hit testing.
    /// </exception>
    public RenderNodeRasterization Rasterize(RenderNodeRenderRequest? requestOptions = null)
        => Rasterize(requestOptions, executionTargetBudget: null);

    internal RenderNodeRasterization Rasterize(
        RenderNodeRenderRequest? requestOptions, BufferDimensionBudget? executionTargetBudget)
    {
        RenderExecutionCallbackGuard.ThrowIfRendererLaunchForbidden();
        ThrowIfDisposed();
        RenderNodeRenderRequest effectiveRequest = ResolveRequest(requestOptions);
        ThrowIfInvalidExecutionPurpose(effectiveRequest.Purpose);
        CompiledRenderRequest? request = null;
        RenderRequestOwner? owner = null;
        RenderNodeCacheLifecycle? cacheLifecycle = null;
        RenderTargetLeaseSession? targets = null;
        RenderTargetLease? rootLease = null;
        ImmediateCanvas? canvas = null;
        Bitmap? bitmap = null;
        Rect selectedBounds = default;
        try
        {
            targets = _targetPool.BeginSession(effectiveRequest.Intent);
            cacheLifecycle = effectiveRequest.ManageCacheLifecycle ? BeginCacheLifecycle() : null;
            request = RecordAndCompile(
                effectiveRequest.Purpose,
                effectiveRequest.OutputScale,
                effectiveRequest.MaxWorkingScale,
                effectiveRequest.TargetDomain,
                targets,
                effectiveRequest);
            owner = request.Request.Options.Owner;
            selectedBounds = request.SelectedOutputBounds;
            if (selectedBounds.Width != 0 && selectedBounds.Height != 0)
            {
                PixelRect deviceBounds = PixelRect.FromRect(
                    request.ExecutionTargetBounds,
                    effectiveRequest.OutputScale);
                if (executionTargetBudget is { } budget && !budget.Fits(deviceBounds.Size))
                    throw RenderTargetPool.CreateAllocationFailure(deviceBounds.Size, budget.MaxDimension);

                PixelRect selectedDeviceBounds = PixelRect.FromRect(selectedBounds, effectiveRequest.OutputScale);
                selectedBounds = selectedDeviceBounds.ToRect(effectiveRequest.OutputScale);
                Rect rasterBounds = deviceBounds.ToRect(effectiveRequest.OutputScale);
                rootLease = targets.Acquire(deviceBounds.Size);
                canvas = ImmediateCanvas.CreateExecutorManaged(
                    rootLease.Target,
                    effectiveRequest.OutputScale,
                    effectiveRequest.MaxWorkingScale,
                    rasterBounds.Size,
                    effectiveRequest.Intent,
                    deviceBounds.Position);

                IDisposable? transform = canvas.PushTransform(
                    Matrix.CreateTranslation(-rasterBounds.X, -rasterBounds.Y));

                IDisposable?[] TakeExternalResources()
                {
                    IDisposable? transformToDispose = transform;
                    transform = null;
                    ImmediateCanvas? canvasToDispose = canvas;
                    canvas = null;
                    RenderTargetLease? leaseToDispose = rootLease;
                    rootLease = null;
                    return [transformToDispose, canvasToDispose, leaseToDispose];
                }

                void FinalizeExternalResources()
                    => DisposeExecutionResources(TakeExternalResources());

                bool snapshotCompleted = false;
                try
                {
                    var executor = new RenderRequestExecutor(targets, _programCaches);
                    executor.Execute(
                        request,
                        canvas,
                        () =>
                        {
                            IDisposable? transformToDispose = transform;
                            transform = null;
                            transformToDispose?.Dispose();
                            var selectedSubset = new PixelRect(
                                selectedDeviceBounds.X - deviceBounds.X,
                                selectedDeviceBounds.Y - deviceBounds.Y,
                                selectedDeviceBounds.Width,
                                selectedDeviceBounds.Height);
                            Bitmap complete = rootLease.Target.Snapshot();
                            snapshotCompleted = true;
                            bitmap = TakeRasterizationBitmap(complete, selectedSubset);
                        },
                        request.ExecutionTargetBounds,
                        FinalizeExternalResources);
                    LastExecutionStatistics = executor.Statistics;
                }
                finally
                {
                    FinalizeExternalResources();
                    if (snapshotCompleted)
                        targets.ReleaseRetainedGpuSamplingLeasesAfterSync();
                }
            }
            else
            {
                var executor = new RenderRequestExecutor(targets, _programCaches);
                executor.CompleteEmptySelection(request);
                LastExecutionStatistics = executor.Statistics;
            }
        }
        catch (Exception ex)
        {
            owner?.RecordPrimaryFailure(ex);
            cacheLifecycle?.Release();
            bitmap?.Dispose();
            throw;
        }
        finally
        {
            canvas?.Dispose();
            rootLease?.Dispose();
            request?.Dispose();
            targets?.Dispose();
        }

        try
        {
            owner?.ThrowIfFailed();
            targets?.ThrowIfCleanupFailed();
            cacheLifecycle?.CompleteSuccessfully(
                effectiveRequest.Purpose is RenderRequestPurpose.Frame or RenderRequestPurpose.CacheWarmup);

            return new RenderNodeRasterization(selectedBounds, effectiveRequest.OutputScale, bitmap);
        }
        catch
        {
            cacheLifecycle?.Release();
            bitmap?.Dispose();
            throw;
        }
    }

    private RenderNodeCacheLifecycle BeginCacheLifecycle()
    {
        // Calls on one renderer never overlap, so the lifecycle is free unless a request re-enters this renderer.
        RenderNodeCacheLifecycle lifecycle = _cacheLifecycle ??= new RenderNodeCacheLifecycle();
        if (lifecycle.IsActive)
            lifecycle = new RenderNodeCacheLifecycle();

        lifecycle.Begin(Root);
        return lifecycle;
    }

    internal static Bitmap TakeRasterizationBitmap(Bitmap complete, PixelRect selectedSubset)
    {
        ArgumentNullException.ThrowIfNull(complete);
        complete.ThrowIfDisposed();

        if (selectedSubset == new PixelRect(0, 0, complete.Width, complete.Height))
            return complete;

        try
        {
            return complete.ExtractSubset(selectedSubset);
        }
        finally
        {
            complete.Dispose();
        }
    }

    /// <summary>Resolves request-wide output and query metadata without executing deferred work.</summary>
    /// <returns>The resolved measurement.</returns>
    /// <remarks>This call performs no pixel callback, target allocation, readback, or cache publication.</remarks>
    /// <param name="requestOptions">
    /// A complete request, or <see langword="null"/> to use <see cref="DefaultRequest"/>.
    /// </param>
    /// <exception cref="ObjectDisposedException">This renderer is disposed.</exception>
    public RenderNodeMeasurement Measure(RenderNodeRenderRequest? requestOptions = null)
    {
        RenderExecutionCallbackGuard.ThrowIfRendererLaunchForbidden();
        ThrowIfDisposed();
        return MeasureCore(Root, ResolveRequest(requestOptions));
    }

    internal static RenderNodeMeasurement Measure(RenderNode root, RenderNodeRenderRequest requestOptions)
    {
        RenderExecutionCallbackGuard.ThrowIfRendererLaunchForbidden();
        ArgumentNullException.ThrowIfNull(root);
        return MeasureCore(root, CopyAndSanitizeRequest(requestOptions));
    }

    private static RenderNodeMeasurement MeasureCore(RenderNode root, RenderNodeRenderRequest effectiveRequest)
    {
        RenderRequest request = CreateRequest(
            RenderRequestPurpose.Bounds,
            effectiveRequest.OutputScale,
            effectiveRequest.MaxWorkingScale,
            effectiveRequest.TargetDomain,
            effectiveRequest);
        RenderRequestOwner owner = request.Options.Owner;
        RenderNodeMeasurement measurement = default;
        try
        {
            var recorder = new RenderRequestRecorder(request);
            RecordedRenderGraph graph = recorder.Record(root);
            measurement = new RenderRequestCompiler().ResolveMetadata(request, graph);
            request.CompleteMetadataOnly();
        }
        finally
        {
            request.Dispose();
        }

        owner.ThrowIfFailed();
        return measurement;
    }

    /// <summary>Tests the root at a logical point using recorded CPU-only metadata.</summary>
    /// <param name="point">The point in root request coordinates.</param>
    /// <param name="requestOptions">
    /// A complete request, or <see langword="null"/> to use <see cref="DefaultRequest"/>.
    /// </param>
    /// <returns><see langword="true"/> when a published fragment is hit.</returns>
    /// <remarks>This call performs no pixel callback, target allocation, or readback.</remarks>
    /// <exception cref="ObjectDisposedException">This renderer is disposed.</exception>
    public bool HitTest(Point point, RenderNodeRenderRequest? requestOptions = null)
    {
        RenderExecutionCallbackGuard.ThrowIfRendererLaunchForbidden();
        ThrowIfDisposed();
        return HitTestCore(Root, point, ResolveRequest(requestOptions));
    }

    internal static bool HitTest(RenderNode root, Point point, RenderNodeRenderRequest requestOptions)
    {
        RenderExecutionCallbackGuard.ThrowIfRendererLaunchForbidden();
        ArgumentNullException.ThrowIfNull(root);
        return HitTestCore(root, point, CopyAndSanitizeRequest(requestOptions));
    }

    private static bool HitTestCore(RenderNode root, Point point, RenderNodeRenderRequest effectiveRequest)
    {
        // Both bound what the request can actually put on screen: a finite TargetDomain clips the resolved
        // output the same way it clips rasterization, so a point outside either one names content this
        // request cannot render.
        bool pointIsRenderable = (effectiveRequest.RequestedRegion is not { } requested
                                  || (requested.Width > 0
                                      && requested.Height > 0
                                      && requested.Contains(point)))
                                 && (effectiveRequest.TargetDomain is not { } domain
                                     || domain.Contains(point));

        RenderRequest request = CreateRequest(
            RenderRequestPurpose.HitTest,
            effectiveRequest.OutputScale,
            effectiveRequest.MaxWorkingScale,
            effectiveRequest.TargetDomain,
            effectiveRequest);
        RenderRequestOwner owner = request.Options.Owner;
        bool result = false;
        try
        {
            var recorder = new RenderRequestRecorder(request);
            RecordedRenderGraph graph = recorder.Record(root);
            var compiler = new RenderRequestCompiler();
            _ = compiler.ResolveMetadata(request, graph);
            if (pointIsRenderable)
            {
                var roots = RenderRequestCompiler.ResolveRoots(graph);
                for (int index = roots.Length - 1; index >= 0; index--)
                {
                    if (roots[index].HitTest(point))
                    {
                        result = true;
                        break;
                    }
                }
            }

            request.CompleteMetadataOnly();
        }
        finally
        {
            request.Dispose();
        }

        owner.ThrowIfFailed();
        return result;
    }

    /// <summary>Releases renderer-owned plans, shader-graph images, and pooled targets.</summary>
    /// <remarks>
    /// Disposal is idempotent. It does not dispose the root, root cache, target factory, destinations,
    /// or previously returned rasterizations.
    /// </remarks>
    public void Dispose()
    {
        if (IsDisposed)
            return;

        IsDisposed = true;
        _cacheLifecycle = null;
        _targetPool.Dispose();
        _programCaches.Dispose();
        _structuralPlanCache.Dispose();
    }

    private CompiledRenderRequest RecordAndCompile(
        RenderRequestPurpose purpose,
        float outputScale,
        float maxWorkingScale,
        Rect? targetDomain,
        RenderTargetLeaseSession targets,
        RenderNodeRenderRequest renderRequest,
        Vector deviceGridOffset = default)
    {
        ArgumentNullException.ThrowIfNull(targets);
        RenderRequest request = CreateRequest(
            purpose,
            outputScale,
            maxWorkingScale,
            targetDomain,
            renderRequest);
        try
        {
            SynchronizeProgramCacheContext(targets);
            // Ages the graph images once per request, as the target pool behind targets ages its targets.
            _programCaches.ShaderGraphImages?.BeginRequest();
            var recorder = new RenderRequestRecorder(request);
            RecordedRenderGraph graph = recorder.Record(Root);
            bool allowPersistentLookup = renderRequest.CacheOptions.IsEnabled
                                         && purpose is not (RenderRequestPurpose.Bounds or RenderRequestPurpose.HitTest);
            bool allowCapturePublication = allowPersistentLookup
                                           && purpose is RenderRequestPurpose.Frame or RenderRequestPurpose.CacheWarmup;
            var cacheContext = new RenderCacheResolutionContext(
                RenderCacheFormatIdentity.LinearPremultipliedRgba16Float,
                targets.CacheDeviceContextIdentity,
                allowPersistentLookup,
                allowCapturePublication,
                deviceGridOffset);
            SkslBackendBudget shaderBudget = SkslBackendBudgetResolver.Resolve(
                targets.ExternalTarget?.RawValue.Context?.Backend);
            return new RenderRequestCompiler(
                    _structuralPlanCache,
                    cacheContext,
                    allowPersistentLookup ? RenderNodeCacheLookup.Instance : null)
                .Compile(request, graph, shaderBudget);
        }
        catch
        {
            request.Dispose();
            throw;
        }
    }

    private void SynchronizeProgramCacheContext(RenderTargetLeaseSession targets)
    {
        RenderCacheDeviceContextIdentity current = targets.ProgramCacheDeviceContextIdentity;
        if (_programCacheContext is { } previous && previous != current)
        {
            _programCaches.EvictContext(previous.DeviceIdentity, previous.ContextIdentity);
        }

        _programCacheContext = current;
    }

    private static RenderRequest CreateRequest(
        RenderRequestPurpose purpose,
        float outputScale,
        float maxWorkingScale,
        Rect? targetDomain,
        RenderNodeRenderRequest renderRequest)
        => new(new RenderRequestOptions(
            renderRequest.Intent,
            purpose,
            targetDomain,
            renderRequest.RequestedRegion,
            outputScale,
            maxWorkingScale,
            renderRequest.CacheOptions,
            renderRequest.FusionMode,
            supports3DRendering: renderRequest.Supports3DRendering
                                 ?? GraphicsContextFactory.Predict3DRenderingSupport(),
            device3DExtentBudget: renderRequest.Device3DExtentBudget
                                  ?? GraphicsContextFactory.Predict3DExtentBudget(),
            suppressGizmos: renderRequest.SuppressGizmos)
        {
            RequireVideoAlpha = renderRequest.RequireVideoAlpha,
        });

    private RenderNodeRenderRequest ResolveRequest(RenderNodeRenderRequest? request)
        => request is null
            ? DefaultRequest
            : CopyAndSanitizeRequest(request);

    private static RenderNodeRenderRequest CopyAndSanitizeRequest(RenderNodeRenderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.CacheOptions);
        if (!Enum.IsDefined(request.Intent))
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                request.Intent,
                "The render intent is not defined.");
        }
        if (!Enum.IsDefined(request.Purpose))
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                request.Purpose,
                "The render request purpose is not defined.");
        }

        ValidateTargetDomain(request.TargetDomain);
        ValidateRequestedRegion(request.RequestedRegion);
        return request with
        {
            OutputScale = RenderScaleUtilities.SanitizeOutputScale(request.OutputScale),
            MaxWorkingScale = RenderScaleUtilities.SanitizeMaxWorkingScale(request.MaxWorkingScale),
        };
    }

    private static void ThrowIfInvalidExecutionPurpose(RenderRequestPurpose purpose)
    {
        if (purpose is not (RenderRequestPurpose.Frame
            or RenderRequestPurpose.CacheWarmup
            or RenderRequestPurpose.Auxiliary))
        {
            throw new ArgumentOutOfRangeException(
                nameof(purpose),
                purpose,
                "Render and Rasterize require Frame, CacheWarmup, or Auxiliary purpose.");
        }
    }

    private static bool TryResolveDestinationTargetDomain(ImmediateCanvas destination, out Rect domain)
    {
        Matrix rootToViewport = destination.Transform.Append(
            Matrix.CreateScale(1 / destination.Density, 1 / destination.Density));
        if (!rootToViewport.TryInvert(out Matrix inverse))
        {
            domain = default;
            return false;
        }

        Size viewportSize = destination.Density == 1f && destination.SurfaceDensity != 1f
            ? destination.DeviceSize.ToSize(1)
            : destination.LogicalSize;
        domain = new Rect(default, viewportSize).TransformToAABB(inverse);
        if (!RenderRectValidation.IsFiniteNonNegative(domain)
            || domain.Width == 0
            || domain.Height == 0)
        {
            throw new InvalidOperationException(
                "The destination's active transform did not produce a finite non-empty root target domain.");
        }

        return true;
    }

    private static void DisposeExecutionResources(params IDisposable?[] resources)
    {
        foreach (IDisposable? resource in resources)
            resource?.Dispose();
    }

    private static void ValidateTargetDomain(Rect? domain)
    {
        if (domain is not { } value)
            return;

        if (!RenderRectValidation.IsFiniteNonNegative(value)
            || value.Width == 0
            || value.Height == 0)
        {
            throw new ArgumentException(
                "A target domain must be finite and non-empty.",
                nameof(domain));
        }
    }

    private static void ValidateRequestedRegion(Rect? region)
    {
        if (region is { } value && !RenderRectValidation.IsFiniteNonNegative(value))
        {
            throw new ArgumentException(
                "A requested region must be finite and have non-negative dimensions.",
                nameof(region));
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
    }
}
