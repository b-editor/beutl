using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using SkiaSharp;

namespace Beutl.ViewModels;

public partial class PlayerViewModel
{
    // Guarded by _renderRequestLock. Scene edits can request one follow-up while a preview is in flight.
    private bool _previewRenderScheduled;
    private bool _previewEditPending;
    private int _nodePreviewPending;
    // An edit of a nested scene changed the shown frame while this editor was not on screen. Used on the UI thread only.
    private bool _nestedEditPending;
    // Precomputed on RenderThread at the end of RenderPreviewFrame so PlayerView.UpdateTransformHandles never blocks UI.
    private PrecomputedOverlayGeometry? _precomputedOverlayGeometry;

    internal Func<Element, Drawable?>? OverlayDrawableResolver { get; set; }

    internal sealed record PrecomputedOverlayGeometry(
        Drawable Target,
        MediaTime Time,
        bool AllowLayoutFallback,
        (Rect LocalBounds, Matrix UserMatrix, Point PivotLocal)? Geometry);

    internal bool TryGetPrecomputedOverlayGeometry(
        Drawable target,
        MediaTime time,
        bool allowLayoutFallback,
        out (Rect LocalBounds, Matrix UserMatrix, Point PivotLocal)? geometry)
    {
        PrecomputedOverlayGeometry? snapshot = Volatile.Read(ref _precomputedOverlayGeometry);
        if (snapshot is not null
            && ReferenceEquals(snapshot.Target, target)
            && snapshot.Time == time
            && snapshot.AllowLayoutFallback == allowLayoutFallback)
        {
            geometry = snapshot.Geometry;
            return true;
        }

        geometry = null;
        return false;
    }

    // Both displayed images retain their own reference; the caller still owns the supplied frames.
    private void UpdateImage(Ref<Bitmap> source, Ref<Bitmap>? cleanSource, MediaTime time, long playbackId = 0,
        IEditingStageProvider? editingStage = null, GraphEditingFrame? graphEditingFrame = null,
        EffectComparisonFrame? comparison = null)
    {
        lock (_cleanPreviewLock)
        {
            _cleanPreviewTime = time;
            _cleanPreviewPlaybackId = playbackId;
            ReplaceImage(CleanPreviewImage, _cleanPreviewEnabled ? cleanSource : null);
        }

        _graphEditingFrame = graphEditingFrame;
        if (comparison is not null)
            UpdateEffectComparisonImage(source, comparison);
        ReplaceImage(PreviewImage, source);
        ShownEditingStage.Value = editingStage;

        PreviewInvalidated?.Invoke(this, EventArgs.Empty);
    }

    private static void ReplaceImage(ReactivePropertySlim<Ref<Bitmap>?> target, Ref<Bitmap>? source)
    {
        var previous = target.Value;
        target.Value = source?.Clone();
        previous?.Dispose();
    }

    internal bool ApplyPlaybackRenderFailure(
        BufferedPlayer.RenderFailure failure,
        Rational rate,
        Func<bool> isCurrent)
    {
        ArgumentNullException.ThrowIfNull(failure);
        ArgumentNullException.ThrowIfNull(isCurrent);
        if (Scene is null || !isCurrent())
            return false;

        _editorClock.Seek(MediaTime.FromFrames(failure.Frame, rate));
        ShownFrameCache.CurrentFrame = failure.Frame;
        UpdatePreviewRenderStatus(MessageStrings.FrameDrawingException, default, isCurrent);
        IsPlaying.Value = false;
        return true;
    }

    private void UpdatePreviewRenderStatus(string? error, PreviewRenderDiagnostics diagnostics, Func<bool> isCurrent)
    {
        if (!isCurrent())
            return;

        long version = Interlocked.Increment(ref _previewRenderStatusIssuedVersion);

        void Update()
        {
            // A queued update may run after this view model was disposed or its render/playback
            // request was superseded. Keep the status scoped to the preview that still owns it.
            // Invalid newer updates do not advance the applied version, so they cannot suppress
            // an older update that is still valid for the current request.
            if (Scene is not null
                && isCurrent()
                && version > _previewRenderStatusAppliedVersion)
            {
                _previewRenderStatusAppliedVersion = version;
                _previewRenderError.Value = error;
                _previewRenderWarning.Value = diagnostics.Warning;
                _isPreviewWorkingScaleClamped.Value = diagnostics.IsWorkingScaleClamped;
            }
        }

        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Update();
        }
        else
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(
                Update,
                Avalonia.Threading.DispatcherPriority.Background);
        }
    }

    // Re-render the current frame into the viewport. Used when something outside the normal edit /
    // playback path (e.g. a PreviewSourceMode switch) invalidates the shown frame while paused.
    public void QueuePreviewRender() => QueueRender();

    // Raised once the preview needs linear light, which frames read ahead from an 8-bit cache do not have.
    internal event EventHandler? LinearLightRequired;

    internal void NotifyLinearLightRequired() => LinearLightRequired?.Invoke(this, EventArgs.Empty);

    private void QueueRender(bool coalesceSceneEdits = false)
    {
        // What changes the frame that is shown can have dropped others.
        Rest();
        CancellationTokenSource? previousCts;
        lock (_renderRequestLock)
        {
            if (_isDisposing || _isPausing)
                return;

            // Fast drags can outpace rendering. Keep the current render and fold the newer scene edits
            // into one follow-up, so the preview can keep presenting frames while the pointer moves.
            if (coalesceSceneEdits && _cts is not null && _previewRenderScheduled)
            {
                _previewEditPending = true;
                return;
            }

            previousCts = _cts;
            _cts = new CancellationTokenSource();
            SchedulePreviewRender(_cts.Token);
        }

        if (previousCts is not null)
        {
            try
            {
                previousCts.Cancel();
            }
            finally
            {
                previousCts.Dispose();
            }
        }
    }

    // Called with _renderRequestLock held. The UI handoff shares the lock with pause and teardown.
    private void SchedulePreviewRender(CancellationToken token)
    {
        _previewRenderScheduled = true;
        _previewEditPending = false;
        Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            () =>
            {
                lock (_renderRequestLock)
                {
                    if (_isDisposing || _isPausing || _cts?.Token != token)
                        return;

                    // This render already includes edits that arrived before the handoff.
                    _previewEditPending = false;
                    _nestedEditPending = false;
                    try
                    {
                        RenderOnRenderThread(token);
                    }
                    catch
                    {
                        _previewRenderScheduled = false;
                        throw;
                    }
                }
            },
            Avalonia.Threading.DispatcherPriority.Background,
            token);
    }

    private void CompletePreviewRender(CancellationToken token)
    {
        lock (_renderRequestLock)
        {
            if (_cts?.Token != token)
                return;

            _previewRenderScheduled = false;
            if (_previewEditPending && !_isDisposing && !_isPausing)
                SchedulePreviewRender(token);
        }
    }

    private void RenderOnRenderThread(CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return;

        // Read the onion-skin settings here on the UI thread; reading them on the render thread would race their
        // UI-thread writes.
        EditorConfig editorConfig = EditViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig;
        bool onionEnabled = editorConfig.IsOnionSkinEnabled.Value;
        int onionPrevCount = editorConfig.OnionSkinPrevCount.Value;
        int onionNextCount = editorConfig.OnionSkinNextCount.Value;
        float onionPrevOpacity = editorConfig.OnionSkinPrevOpacity.Value;
        float onionNextOpacity = editorConfig.OnionSkinNextOpacity.Value;
        EffectComparisonTarget? comparison = ComparisonTarget;
        EffectComparisonCapture? capture = comparison is null ? null : GetComparisonCapture(comparison);
        IEditingStageProvider? stage = IsPlaybackActive || comparison is not null ? null : _editingStageEffect.Value;
        IReadOnlySet<EngineObject>? disabledEffects = GetEditingStageDisabledEffects(stage);
        (Drawable Target, bool AllowLayoutFallback)? overlayTarget = ResolvePrecomputeOverlayTarget();
        RenderThread.Dispatcher.Dispatch(
            () => RenderPreviewFrame(
                token, onionEnabled, onionPrevCount, onionNextCount, onionPrevOpacity, onionNextOpacity,
                stage, disabledEffects, capture, overlayTarget),
            ct: token);
    }

    private (Drawable Target, bool AllowLayoutFallback)? ResolvePrecomputeOverlayTarget()
    {
        if (IsPlaybackActive || !AreEditingHandlesShown.Value)
            return null;

        Func<Element, Drawable?> resolveDrawable = OverlayDrawableResolver
            ?? (element => element.Objects.OfType<Drawable>().FirstOrDefault());
        return ResolveOverlayTarget(resolveDrawable) is { } target ? (target.Drawable, target.Provider is not null) : null;
    }

    // The selected element and the drawable whose transform handles show at the current time, or null when none.
    internal (Element Element, Drawable Drawable, IEditingHandleProvider? Provider, MediaTime Time)? ResolveOverlayTarget(
        Func<Element, Drawable?> resolveDrawable)
    {
        var selection = EditViewModel.GetRequiredService<Beutl.Editor.Services.IEditorSelection>();
        object? selected = selection.SelectedObject.Value;
        Element? element = selected as Element
            ?? (selected as IHierarchical)?.FindHierarchicalParent<Element>();
        if (element is null)
            return null;

        MediaTime time = _editorClock.CurrentTime.Value.RoundToFrame(GetFrameRate(), MidpointRounding.AwayFromZero);
        if (time < element.Start.Value || time >= element.Range.End)
            return null;

        var provider = selected as IEditingHandleProvider;
        Drawable? drawable = provider is null
            ? resolveDrawable(element)
            : selected as Drawable ?? (selected as IHierarchical)?.FindHierarchicalParent<Drawable>();
        return drawable is not null ? (element, drawable, provider, time) : null;
    }

    // Runs on the render thread, with the settings RenderOnRenderThread read on the UI thread.
    private void RenderPreviewFrame(
        CancellationToken token,
        bool onionEnabled,
        int onionPrevCount,
        int onionNextCount,
        float onionPrevOpacity,
        float onionNextOpacity,
        IEditingStageProvider? stage,
        IReadOnlySet<EngineObject>? disabledEffects,
        EffectComparisonCapture? comparison,
        (Drawable Target, bool AllowLayoutFallback)? overlayTarget)
    {
        int frame = 0;
        bool useOnionSkin = false;
        int onionSampleCount = 0;
        try
        {
            SceneCopyPreview? copy = _sceneCopy;
            SceneRenderer renderer = copy?.Renderer ?? EditViewModel.Renderer.Value;
            FrameCacheManager cacheManager = copy?.FrameCache ?? EditViewModel.FrameCacheManager.Value;
            // Mid-swap the properties can briefly expose a disposed instance (the pair is
            // replaced as two swaps, renderer first). Bail out — the cache swap queues a fresh
            // render once both halves are in place.
            if (renderer is not { IsDisposed: false, IsGraphicsRendering: false }
                || cacheManager.IsDisposed)
                return;
            if (Scene is not { } scene || comparison is not null && !ReferenceEquals(comparison.Target, ComparisonTarget))
                return;

            Rational rate = GetFrameRate();
            MediaTime time = _editorClock.CurrentTime.Value;
            frame = (int)time.ToFrame(rate, MidpointRounding.AwayFromZero);
            time = MediaTime.FromFrames(frame, rate);
            EffectComparisonRenderScene? renderScene = comparison is null ? null : GetComparisonRenderScene(renderer, comparison);
            SceneRenderer drawingRenderer = renderScene?.Renderer ?? renderer;
            Scene drawingScene = renderScene?.Renderer.Compositor.Scene ?? scene;
            // A side contributes nothing when its opacity is 0, so fold opacity into the
            // effective count. When both sides are invisible useOnionSkin stays false and
            // the empty-samples fallback below routes through the cheaper cache-aware path.
            int effectivePrevCount = onionPrevOpacity > 0f ? onionPrevCount : 0;
            int effectiveNextCount = onionNextOpacity > 0f ? onionNextCount : 0;
            // The comparison's before side shows the frame without the compared effect, so an
            // onion skin drawn there would show the effect over it. Leave onion skin out entirely.
            useOnionSkin = onionEnabled
                && comparison is null
                && copy is null
                && !IsPlaying.Value
                && (effectivePrevCount > 0 || effectiveNextCount > 0);

            IReadOnlyList<OnionSkinSample> onionSamples = [];
            if (useOnionSkin)
            {
                onionSamples = OnionSkinHelper.EnumerateOnionSkinTimes(
                    frame, drawingScene.Start.Value, drawingScene.Duration.Value, rate,
                    effectivePrevCount, effectiveNextCount,
                    onionPrevOpacity, onionNextOpacity);
                onionSampleCount = onionSamples.Count;
                if (onionSamples.Count == 0)
                {
                    // Range clamp emptied everything — fall back to the cache-aware path
                    // instead of taking the heavier (cache-less) onion branch for nothing.
                    _logger.LogDebug(
                        "Onion skin enabled but no samples in range at frame {Frame}; using normal preview.",
                        frame);
                    useOnionSkin = false;
                }
            }

            using EffectComparisonFrame? comparisonFrame = renderScene is null ? null : RenderComparisonBefore(renderScene, time);
            // A cached frame skips filter execution, including its deferred monitor pictures.
            bool refreshNodes = Interlocked.Exchange(ref _nodePreviewPending, 0) != 0;
            // The clean output is for watching, so it keeps the effects that the editing stage hides.
            using Ref<Bitmap>? wholeChainClean = disabledEffects is null
                ? null
                : RenderWholeChainCleanFrame(drawingRenderer, cacheManager, time, frame, !refreshNodes && _isOnScreen.Value);
            if (refreshNodes && wholeChainClean is null && (renderScene is not null || disabledEffects is not null))
            {
                // Comparison draws a copy whose nodes have no viewers, and an editing stage disables later effects.
                // Run the live filters for their monitor readbacks before the staged render updates the renderer.
                renderer.RenderWithDiagnostics(renderer.Compositor.EvaluateGraphics(time));
            }
            using Ref<Bitmap> bitmapRef = GetPreviewFrame(drawingRenderer, cacheManager, time, frame, disabledEffects, stage as FilterEffect,
                useCache: !refreshNodes && _isOnScreen.Value && !useOnionSkin && disabledEffects is null && comparison is null,
                out GraphEditingFrame? graphEditingFrame, out PreviewRenderDiagnostics diagnostics);
            copy?.Measure(frame, time);
            Bitmap bitmap = bitmapRef.Value;
            using Ref<Bitmap>? cleanFrame = wholeChainClean is not null ? null
                : useOnionSkin ? CopyCleanFrame(drawingRenderer, bitmap)
                : CreatePlaybackCleanFrame(drawingRenderer, bitmapRef);
            if (useOnionSkin)
            {
                using var canvas = new SKCanvas(bitmap.SKBitmap);
                DrawOnionSkin(drawingRenderer, canvas, time, frame, onionSamples, disabledEffects, token);
            }

            if (token.IsCancellationRequested)
                return;

            if (comparisonFrame is not null && !IsCurrentComparisonRender(token, comparisonFrame.Target))
                return;

            // The tool handles query the live drawables' geometry. Prepare it before UpdateImage raises
            // PreviewInvalidated so the UI thread can apply precomputed overlay geometry without blocking.
            if (comparisonFrame is not null && (IsMoveMode.Value || IsCameraMode.Value))
                renderer.UpdateFrame(renderer.Compositor.EvaluateGraphics(time));

            if (overlayTarget is { } target)
            {
                (Rect LocalBounds, Matrix UserMatrix, Point PivotLocal)? geometry = ComputeOverlayGeometryOnRenderThread(
                    renderer, target.Target, scene.FrameSize.Value.ToSize(1.0f), time, target.AllowLayoutFallback);
                Volatile.Write(
                    ref _precomputedOverlayGeometry,
                    new PrecomputedOverlayGeometry(target.Target, time, target.AllowLayoutFallback, geometry));
            }
            else
            {
                Volatile.Write(ref _precomputedOverlayGeometry, null);
            }

            UpdateImage(bitmapRef, wholeChainClean ?? cleanFrame, time, editingStage: disabledEffects is null ? null : stage,
                graphEditingFrame: graphEditingFrame, comparison: comparisonFrame);

            // Dispose と並走した場合に AfterRendered が破棄されている可能性があるためトークンを確認する
            if (!token.IsCancellationRequested)
            {
                AfterRendered.OnNext(Unit.Default);
                UpdatePreviewRenderStatus(error: null, diagnostics, () => !token.IsCancellationRequested);
            }
        }
        catch (ObjectDisposedException) when (token.IsCancellationRequested)
        {
            // Dispose 中のレースで AfterRendered などが破棄された場合のみ無視する。
            // 通常再生中の予期しない ObjectDisposedException は下の catch で表面化させる。
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "An exception occurred while drawing the frame. onionSkin={UseOnionSkin}, sampleCount={Count}, frame={Frame}.",
                useOnionSkin, onionSampleCount, frame);
            UpdatePreviewRenderStatus(MessageStrings.FrameDrawingException, default,
                () => !token.IsCancellationRequested);
        }
        finally
        {
            CompletePreviewRender(token);
        }
    }

    private (Rect LocalBounds, Matrix UserMatrix, Point PivotLocal)? ComputeOverlayGeometryOnRenderThread(
        SceneRenderer renderer,
        Drawable target,
        Size availableSize,
        MediaTime ctxTime,
        bool allowLayoutFallback)
    {
        try
        {
            if (!TryGetOverlayBounds(renderer, target, allowLayoutFallback, out Rect? bounds))
                return null;

            Drawable.Resource? renderedResource = renderer.Time == ctxTime
                ? renderer.TryGetRenderedDrawableResource(target)
                : null;
            Drawable.Resource? ownedResource = null;
            try
            {
                Drawable.Resource resource = renderedResource
                    ?? (ownedResource = target.ToResource(new CompositionContext(ctxTime)
                    {
                        Fonts = renderer.Compositor.Fonts,
                        Decoders = renderer.Compositor.Decoders,
                    }));

                return MeasureOverlayGeometry(renderer, target, resource, bounds, availableSize, allowLayoutFallback);
            }
            finally
            {
                ownedResource?.Dispose();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            _logger.LogDebug(ex, "Failed to precompute overlay geometry for {DrawableType}.", target.GetType().Name);
            return null;
        }
    }

    internal static bool TryGetOverlayBounds(SceneRenderer renderer, Drawable target, bool allowLayoutFallback, out Rect? bounds)
    {
        bounds = renderer.GetBoundary(target, out bool unknownEffectBounds);
        // An effect with draw-time bounds still has a drawable in this frame. GetLocalBoundary
        // can place its handles using the drawable's layout box and the transform it drew under.
        return allowLayoutFallback || unknownEffectBounds || bounds is { Width: > 0, Height: > 0 };
    }

    // The overlay box of target from its evaluated resource and the renderer's boundary of it. Render thread only.
    internal static (Rect LocalBounds, Matrix UserMatrix, Point PivotLocal)? MeasureOverlayGeometry(
        SceneRenderer renderer,
        Drawable target,
        Drawable.Resource resource,
        Rect? bounds,
        Size availableSize,
        bool allowLayoutFallback)
    {
        Size localSize = resource.Measure(availableSize);
        if (localSize.Width <= 0 || localSize.Height <= 0)
            return null;

        Point pivot = resource.TransformOrigin.ToPixels(localSize);

        // The box is what the drawable draws (glyph extents, effects, offset geometry), measured inside its
        // transform: it turns with the drawable, and its axis-aligned extent is the boundary drawn in the frame.
        if (renderer.GetLocalBoundary(target, allowDirectContent: allowLayoutFallback, precomputedLocalSize: localSize) is { } drawn)
        {
            return (WidenToLines(resource, drawn.Bounds), drawn.Transform, pivot);
        }

        // A drawable that does not draw under a transform of its own gets its layout box instead. userMatrix
        // omits FilterEffect-induced offsets; align against rendered bounds.
        Matrix userMatrix = resource.GetTransformMatrix(availableSize, localSize);
        if (bounds is not { Width: > 0, Height: > 0 } renderedBounds)
            return (new Rect(localSize), userMatrix, pivot);

        Matrix adjusted = TransformHandleMath.AlignUserMatrixToRenderedBounds(
            userMatrix, localSize, renderedBounds, new Rect(availableSize));
        return (new Rect(localSize), adjusted, pivot);
    }

    // The box of a text that is wrapped goes to the ends that its lines can have, wherever the letters end.
    private static Rect WidenToLines(Drawable.Resource resource, Rect drawn)
        => resource is not TextBlock.Resource { LineLength: { } length } text ? drawn
            : text.WritingMode == WritingMode.VerticalRl ? new Rect(drawn.X, 0, drawn.Width, length)
            : new Rect(0, drawn.Y, length, drawn.Height);

    private static CompositionFrame EvaluatePreviewFrame(
        SceneRenderer renderer, MediaTime time, IReadOnlySet<EngineObject>? disabledEffects)
    {
        SceneCompositor compositor = renderer.Compositor;
        if (disabledEffects is null)
            return compositor.EvaluateGraphics(time);

        IReadOnlySet<EngineObject>? previous = compositor.DisabledObjects;
        try
        {
            compositor.DisabledObjects = disabledEffects;
            return compositor.EvaluateGraphics(time);
        }
        finally
        {
            compositor.DisabledObjects = previous;
        }
    }

    private bool IsCurrentComparisonRender(CancellationToken token, EffectComparisonTarget target)
    {
        lock (_renderRequestLock)
            return _cts?.Token == token && ReferenceEquals(target, ComparisonTarget);
    }

    // Drawn before the stage, so the renderer is left on the stage's geometry for the handles.
    private Ref<Bitmap>? RenderWholeChainCleanFrame(
        SceneRenderer renderer, FrameCacheManager cacheManager, MediaTime time, int frame, bool useCache)
    {
        if (!_cleanPreviewEnabled)
            return null;

        using Ref<Bitmap> wholeChain = GetPreviewFrame(renderer, cacheManager, time, frame, null, null, useCache: useCache,
            out _, out _);
        return CreatePlaybackCleanFrame(renderer, wholeChain);
    }

    private static Ref<Bitmap> GetPreviewFrame(
        SceneRenderer renderer, FrameCacheManager cacheManager, MediaTime time, int frame,
        IReadOnlySet<EngineObject>? disabledEffects, FilterEffect? stage, bool useCache,
        out GraphEditingFrame? graphEditingFrame, out PreviewRenderDiagnostics diagnostics)
    {
        graphEditingFrame = null;
        using var placement = stage is not null && FindEditingGraph(stage) is { } graph
            ? EffectEditingPlacement.Begin(stage, graph)
            : null;
        // What was only rendered to be played can be smaller than the frame, so it does not take its place in a paused preview.
        useCache &= placement is null && cacheManager.IsEnabled;
        int invalidations = cacheManager.Invalidations;
        CompositionFrame compositionFrame = EvaluatePreviewFrame(renderer, time, disabledEffects);
        if (useCache && cacheManager.TryGetWithDiagnostics(frame, out var cache, out diagnostics))
        {
            try
            {
                renderer.UpdateFrame(compositionFrame);
            }
            catch
            {
                cache.Dispose();
                throw;
            }

            return cache;
        }

        diagnostics = renderer.RenderWithDiagnostics(compositionFrame);
        if (placement is not null)
            graphEditingFrame = new GraphEditingFrame(stage!, time, placement.GetTransform());
        using var bitmap = Ref<Bitmap>.Create(renderer.Snapshot());
        // Onion skin, comparison and an editing stage bypass the normal frame cache.
        if (useCache)
        {
            // An edit during the render asks for another one, which must not find this frame.
            cacheManager.Add(frame, bitmap, diagnostics, invalidations);
            cacheManager.UpdateBlocks();
        }
        return bitmap.Clone();
    }

    private void DrawOnionSkin(
        SceneRenderer renderer,
        SKCanvas canvas,
        MediaTime time,
        int frame,
        IReadOnlyList<OnionSkinSample> onionSamples,
        IReadOnlySet<EngineObject>? disabledEffects,
        CancellationToken token)
    {
        Bitmap? onionScratch = null;

        try
        {
            foreach (var sample in onionSamples)
            {
                // Superseded by a newer render: stop sampling, but still restore the playhead.
                if (token.IsCancellationRequested)
                    break;

                var compFrame = EvaluatePreviewFrame(renderer, sample.Time, disabledEffects);
                renderer.Render(compFrame);

                // Reuse one scratch bitmap across all onion samples (up to 20).
                onionScratch ??= renderer.CreateSnapshotBitmap();
                renderer.SnapshotInto(onionScratch);

                using var paint = new SKPaint
                {
                    Color = new SKColor(255, 255, 255, (byte)Math.Round(sample.Alpha * 255)),
                    BlendMode = SKBlendMode.SrcOver,
                };

                // This CPU canvas blends synchronously, so the next sample can reuse the scratch.
                canvas.DrawBitmap(onionScratch.SKBitmap, 0, 0, SKSamplingOptions.Default, paint);
            }

            // Selection bounds and subsequent queries must use the current frame's geometry.
            renderer.UpdateFrame(EvaluatePreviewFrame(renderer, time, disabledEffects));
        }
        catch
        {
            // Best-effort: restore the playhead even on failure so later
            // HitTest / GetBoundary use the current frame, not a leftover onion
            // sample. Guard the restore so it can't mask the original exception.
            try
            {
                renderer.UpdateFrame(EvaluatePreviewFrame(renderer, time, disabledEffects));
            }
            catch (Exception restoreEx)
            {
                _logger.LogError(restoreEx,
                    "Failed to restore playhead after onion-skin render failure at frame {Frame}.",
                    frame);
            }

            throw;
        }
        finally
        {
            onionScratch?.Dispose();
        }
    }

    private void UpdateCurrentFrame(MediaTime timeSpan)
    {
        QueueRender();

        if (Scene == null) return;

        if (_editorClock.CurrentTime.Value != timeSpan)
        {
            _editorClock.Seek(timeSpan);
        }
    }
}
