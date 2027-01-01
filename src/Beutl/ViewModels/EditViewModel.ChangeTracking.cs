using System.ComponentModel;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Infrastructure;
using Beutl.Editor.Operations;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Media;
using Beutl.Media.Proxy;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Dispatcher = Avalonia.Threading.Dispatcher;

namespace Beutl.ViewModels;

public partial class EditViewModel
{
    private bool _autoSaveFailed;
    private long _sceneChangeRevision;
    private long _savedSceneChangeRevision;
    private readonly PropertyReferenceIndex _propertyReferences;
    // Each operation as it happens, the ones that are no step of history too.
    private readonly IObservable<ChangeOperation> _operations;

    internal bool HasUnsavedSceneChanges
        => _sceneChangeRevision != _savedSceneChangeRevision || HistoryManager.HasPendingOperations || HasMediaRepairs.Value;

    internal IDisposable AcquireMobileHdrPreview()
    {
        var config = this.GetRequiredService<GlobalConfiguration>().EditorConfig;
        _mobileHdrConsumers++;
        UpdateLinearLight(config);
        return Disposable.Create(() =>
        {
            _mobileHdrConsumers--;
            if (!_disposed)
                UpdateLinearLight(config);
        });
    }

    private void UpdateLinearLight(EditorConfig config)
    {
        var cache = FrameCacheManager.Value;
        bool preserveLinearLight = NeedsLinearLight(config);
        if (cache.Options.PreserveLinearLight != preserveLinearLight)
        {
            cache.Options = cache.Options with { PreserveLinearLight = preserveLinearLight };
            // Playback may have read 8-bit frames ahead, which cannot be tone mapped. After the options,
            // so it cannot read an old entry again.
            if (preserveLinearLight)
                Player.NotifyLinearLightRequired();
            // Disabling the cache can leave its last 8-bit frame on screen.
            // A playhead redraw can finish behind newer buffered frames. Shuttling uses
            // the preview redraw itself and has no queued frames to cover the switch.
            if (!Player.IsBufferedPlayback)
                Player.QueuePreviewRender();
        }
    }

    private void OnEditorConfigPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is EditorConfig config)
        {
            if (e.PropertyName is nameof(EditorConfig.FrameCacheColorType) or nameof(EditorConfig.FrameCacheScale))
            {
                _logger.LogInformation("Updating FrameCacheManager options due to EditorConfig change.");
                FrameCacheManager.Value.Options = FrameCacheManager.Value.Options with
                {
                    ColorType = (FrameCacheColorType)config.FrameCacheColorType.Value,
                    Scale = (FrameCacheScale)config.FrameCacheScale.Value
                };
            }
            else if (e.PropertyName is nameof(EditorConfig.ToneMappingMode) or nameof(EditorConfig.UseHdrPreview))
            {
                UpdateLinearLight(config);
            }
            else if (e.PropertyName is nameof(EditorConfig.IsFrameCacheEnabled))
            {
                _logger.LogInformation("Updating FrameCacheManager IsEnabled due to EditorConfig change.");
                FrameCacheManager.Value.IsEnabled = config.IsFrameCacheEnabled.Value;
                if (!config.IsFrameCacheEnabled.Value)
                {
                    FrameCacheManager.Value.Clear();
                }
            }
            else if (e.PropertyName is nameof(EditorConfig.IsNodeCacheEnabled)
                     or nameof(EditorConfig.NodeCacheMaxPixels)
                     or nameof(EditorConfig.NodeCacheMinPixels))
            {
                _logger.LogInformation("Updating RenderNodeCacheHelper options due to EditorConfig change.");
                ApplyNodeCacheOptions(Renderer.Value, RenderCacheOptions.CreateFromConfiguration(this.GetRequiredService<GlobalConfiguration>().EditorConfig));
            }
        }
    }

    // Applied on the render thread, which playback holds, so the CacheOptions setter does not wait for it.
    // A renderer replaced in the meantime has been disposed and is skipped.
    private void ApplyNodeCacheOptions(SceneRenderer renderer, RenderCacheOptions options)
    {
        RenderThread.Dispatcher.Dispatch(() =>
        {
            if (renderer.IsDisposed)
                return;

            try
            {
                renderer.CacheOptions = options;
            }
            catch (ObjectDisposedException) when (renderer.IsDisposed)
            {
                // Disposed on the UI thread after the check above.
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // An exception that escapes a render-thread job ends the process.
                _logger.LogError(ex, "Failed to apply the node cache options. ({SceneId})", SceneId);
            }
        });
    }

    // Text takes up the new fonts by their revision the next time it is drawn. A font may also have been the one a
    // scene was missing, or have gone missing.
    private void OnFontsChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || FrameCacheManager.Value.IsDisposed)
                return;

            FrameCacheManager.Value.Invalidate();
            Player.QueuePreviewRender();
            NotifyMissingMedia();
        });
    }

    private void OnProxyStoreChanged(object? sender, ProxyStoreChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        // A store swap replaces every entry, and e.Source is not meaningful — clear the whole frame
        // cache and re-render rather than invalidating a single source's ranges.
        if (e.Kind == ProxyStoreChangeKind.Reset)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || FrameCacheManager.Value.IsDisposed)
                    return;

                FrameCacheManager.Value.Invalidate();
                Player.QueuePreviewRender();
            });
            return;
        }

        if (e.Kind is not (ProxyStoreChangeKind.Registered
            or ProxyStoreChangeKind.StateChanged
            or ProxyStoreChangeKind.Deleted))
        {
            return;
        }

        // e.Source.AbsolutePath is already the fingerprint's normalized path.
        bool schedule;
        lock (_pendingProxyInvalidations)
        {
            _pendingProxyInvalidations.Add(e.Source.AbsolutePath);
            schedule = !_proxyInvalidationScheduled;
            _proxyInvalidationScheduled = true;
        }

        // A bulk generate raises one event per proxy state change, so the burst is coalesced into one UI post.
        if (schedule)
        {
            Dispatcher.UIThread.Post(FlushPendingProxyInvalidations);
        }
    }

    private void FlushPendingProxyInvalidations()
    {
        HashSet<string> changedSources;
        lock (_pendingProxyInvalidations)
        {
            _proxyInvalidationScheduled = false;
            // Disposal may have run between the Post and this callback; Scene is nulled and the frame
            // cache disposed by then, so drop the pending work and bail rather than touch them.
            if (_disposed || _pendingProxyInvalidations.Count == 0)
            {
                _pendingProxyInvalidations.Clear();
                return;
            }

            changedSources = new HashSet<string>(_pendingProxyInvalidations, StringComparer.Ordinal);
            _pendingProxyInvalidations.Clear();
        }

        // Invalidate only the ranges of the clips that use a changed source.
        FrameCacheManager cache = FrameCacheManager.Value;
        if (cache.IsDisposed)
        {
            return;
        }

        List<TimeRange> affectedRanges = [];
        foreach (Element element in Scene.Children)
        {
            if (ElementUsesAnySource(element, changedSources))
            {
                affectedRanges.Add(element.Range);
                // A transition draws the clip past its own range, holding its edge frame there.
                affectedRanges.AddRange(ElementTransitions.GetRegionsNear(Scene, element.Range));
            }
        }

        if (affectedRanges.Count == 0)
        {
            return;
        }

        // Going back in the history does not bring the former frames back.
        _frames?.ForgetStates();
        DeleteCachedFrames(cache, affectedRanges);

        // While paused, the shown bitmap is cloned into PlayerViewModel and does not observe the
        // deletion above, so re-render when the playhead sits in a changed range.
        MediaTime playhead = Player.DisplayedTime;
        foreach (TimeRange range in affectedRanges)
        {
            if (range.Start <= playhead && playhead < range.End)
            {
                Player.QueuePreviewRender();
                break;
            }
        }
    }

    private static bool ElementUsesAnySource(Element element, IReadOnlySet<string> changedSources)
    {
        // Cover every proxy-aware holder (SourceVideo, VideoSourceNode graph inputs, referenced
        // scenes, and their animated values) so cached frames of a graph/referenced-scene clip are
        // invalidated too, not just those of a top-level SourceVideo's current value.
        foreach (VideoSource source in ProxySourceEnumerator.EnumerateVideoSources(element))
        {
            if (source is not { HasUri: true } || source.Uri is not { IsFile: true } uri)
            {
                continue;
            }

            // Resolve the element's path the same way store change events are keyed (symlink target
            // resolved before folding), so a source referenced via a symlink still matches.
            string elementPath = ProxyFingerprint.ResolveComparableKey(uri.LocalPath);
            if (changedSources.Contains(elementPath))
            {
                return true;
            }
        }

        return false;
    }

    // SceneCompositor.NestedSceneEdited of the current renderer, raised when the frames the edit changed have left the
    // cache.
    internal event EventHandler? NestedSceneEdited;

    private Beutl.Editor.Components.Clipping.ClippingMonitor CreateClippingMonitor()
    {
        SceneRenderServices services = this.GetRequiredService<SceneRenderServices>();
        var monitor = new Beutl.Editor.Components.Clipping.ClippingMonitor(
            Scene, services.Fonts!, services.Decoders!,
            this.GetRequiredService<GlobalConfiguration>().EditorConfig.ClippingMarkThreshold, () => Player?.IsPlaying.Value == true);
        // Disposed with this editor, whose event it is.
        NestedSceneEdited += (_, e) => Dispatcher.UIThread.Post(
            () => monitor.Invalidate(((ElementEditedEventArgs)e).AffectedRange));
        return monitor;
    }

    private void OnNestedSceneEdited(object? sender, ElementEditedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        // OnChangeOperations does not see the edit, which the other scene's history records. The frames go before the
        // subscribers ask for a render, which would find them.
        OnNestedFrameCacheInvalidated(sender, e);
        NestedSceneEdited?.Invoke(this, e);
    }

    private void OnNestedFrameCacheInvalidated(object? sender, ElementEditedEventArgs e)
    {
        if (_disposed || FrameCacheManager.Value is not { IsDisposed: false } cache)
            return;

        Rational rate = Scene.GetFrameRate();
        cache.InvalidateAndUpdateBlocks(e.AffectedRange.Select(range => FrameCacheRanges.ToFrameRange(range, rate)));
    }

    void IFrameCacheInvalidator.Invalidate(TimeRange range)
    {
        if (Player is not null && FrameCacheManager.Value is { } cache)
        {
            DeleteCachedFrames(cache, WithTransitions([range]));
        }
    }

    private void DeleteCachedFrames(FrameCacheManager cache, IEnumerable<TimeRange> ranges)
    {
        Rational rate = Player.GetFrameRate();
        cache.DeleteAndUpdateBlocks(ranges.Select(range => FrameCacheRanges.ToFrameRange(range, rate)));
    }

    private void OnChangeOperations(IList<ChangeOperation> list)
    {
        if (list.Count == 0)
        {
            return;
        }

        if (MediaReferencesChanged())
        {
            ScheduleMediaFingerprints();
            NotifyMissingMedia();
        }

        // Several elements can use the same media, and each of them can go or come.
        this.GetRequiredService<MediaArrivals>().Refresh();
        // 影響を受けるタイムレンジを取得
        List<TimeRange> affectedRanges = GetAffectedTimeRanges(list, out List<TimeRange> followerRanges);

        if (affectedRanges.Count > 0)
        {
            // The queued preview must neither read the old frame nor lose its new one to a late invalidation.
            DeleteCachedFrames(FrameCacheManager.Value, affectedRanges);

            // The edit asks for a render only where the edited element itself shows.
            if (Player.IsEditAffectingPreview(followerRanges))
                Player.QueuePreviewRender();
        }

        long changeRevision = ++_sceneChangeRevision;
        if (!IsAutoSaveSuppressedForTesting)
        {
            AutoSave(list, changeRevision);
        }
    }

    private void AutoSave(IList<ChangeOperation> list, long changeRevision)
    {
        // The session is busy from the moment the edit queues the save, through the wait for the project's files,
        // until the save has finished or failed.
        IDisposable activity = Workspace.Activity.Begin(SessionActivityKind.AutoSave);
        try
        {
            Dispatcher.UIThread.InvokeAsync(() => AutoSaveAsync(list, changeRevision, activity));
        }
        catch
        {
            activity.Dispose();
            throw;
        }
    }

    private async Task AutoSaveAsync(IList<ChangeOperation> list, long changeRevision, IDisposable activity)
    {
        using (activity)
        {
            try
            {
                using IDisposable fileWrite =
                    await Workspace.BeginProjectFileWriteAsync(
                        _autoSaveCancellation.Token);
                if (_disposed)
                {
                    return;
                }

                list = [.. list, .. ReadAddedHtmlCompositions()];
                // Another writer's change to these files waits for the user; the edits stay unsaved meanwhile.
                IReadOnlyList<string> files = AutoSaveService.FilesToWrite(list);
                if (!MaySaveOver(files))
                    return;

                _autoSaveFailed = false;
                var savedMediaUris = CollectMediaUris();
                var savedFingerprints = new Dictionary<string, MediaFileFingerprint>(Scene.MediaFingerprints);
                await _autoSaveService.AutoSaveAsync(list, _autoSaveCancellation.Token);
                if (_disposed) return;
                if (!_autoSaveFailed)
                {
                    // A failed batch can leave older changes on disk until the next full save.
                    if (_savedSceneChangeRevision == changeRevision - 1)
                        _savedSceneChangeRevision = changeRevision;
                    CaptureSavedMediaUris(savedMediaUris, savedFingerprints);
                    ScheduleMediaFingerprints();
                    SaveState();
                }
            }
            catch (OperationCanceledException)
                when (_autoSaveCancellation.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An exception occurred while auto-saving the editor state.");
            }
        }
    }

    private List<TimeRange> GetAffectedTimeRanges(IList<ChangeOperation> list, out List<TimeRange> followerRanges)
    {
        followerRanges = WithTransitions(
            _propertyReferences.GetAffectedElements(list).Select(element => element.Range));
        return [.. WithTransitions(GetEditedRanges(list)).Union(followerRanges)];
    }

    private IEnumerable<TimeRange> GetEditedRanges(IList<ChangeOperation> operations)
    {
        // A single edit can change both edges, more than once. Reconstruct the original range
        // from the last state backwards, keeping the final range for the new picture.
        var original = new Dictionary<Element, TimeRange>();
        for (int i = operations.Count - 1; i >= 0; i--)
        {
            ChangeOperation operation = operations[i];
            if (operation is IUpdatePropertyValueOperation { Object: Element element, OldValue: MediaTime time } update)
            {
                TimeRange range = original.GetValueOrDefault(element, element.Range);
                switch (PropertyPathHelper.GetPropertyNameFromPath(update.PropertyPath))
                {
                    case nameof(Element.Start):
                        original[element] = range.WithStart(time);
                        break;
                    case nameof(Element.Length):
                        original[element] = range.WithDuration(time);
                        break;
                }
            }

            foreach (TimeRange affected in GetAffectedTimeRangesFromOperation(operation))
                yield return affected;
        }

        foreach (TimeRange range in original.Values) yield return range;
    }

    private List<TimeRange> WithTransitions(IEnumerable<TimeRange> source)
    {
        List<TimeRange> ranges = [.. source.Where(range => !range.IsEmpty).Distinct()];
        // A clip boundary transition draws its elements past their own ranges, so the frames it plays over
        // change along with either element.
        ranges.AddRange(ElementTransitions.GetRegionsNear(Scene, ranges));

        return ranges;
    }

    private IEnumerable<TimeRange> GetAffectedTimeRangesFromOperation(ChangeOperation operation)
    {
        if (operation is IUpdatePropertyValueOperation updateOp)
        {
            TimeRange? range = GetAffectedTimeRangeFromUpdateOperation(updateOp);
            if (range.HasValue)
            {
                yield return range.Value;
            }

            yield break;
        }

        if (operation is ICollectionChangeOperation collectionOp)
        {
            if (IsSceneListChange(collectionOp, nameof(Scene.Markers)))
            {
                if (((Scene)collectionOp.Object).TimingAffectsRender)
                {
                    yield return InputRange();
                }

                yield break;
            }

            if (IsSceneListChange(collectionOp, nameof(Scene.Inputs))
                || FindSceneInputFromObject(collectionOp.Object) is not null
                || collectionOp.Items.Any(item => item is CoreObject coreObj && FindSceneInputFromObject(coreObj) is not null))
            {
                yield return InputRange();
                yield break;
            }

            Element? element = FindElementFromObject(collectionOp.Object);
            if (element != null)
            {
                yield return element.Range;
            }

            foreach (Element? item in collectionOp.Items
                         .Select(i => i is CoreObject coreObj ? FindElementFromObject(coreObj) : null)
                         .Where(i => i != null))
            {
                yield return item!.Range;
            }

            yield break;
        }

        // Editing a control point, a spring parameter or a node member leaves its property in place.
        if (ChangeOperationTargets.Find(operation).Target is CoreObject target)
        {
            if (FindElementFromObject(target) is { } owner) yield return owner.Range;
            else if (FindSceneInputFromObject(target) is not null) yield return InputRange();
        }
    }

    // An input, or a marker that an expression reads, can change every element, also one past the end of the scene.
    private TimeRange InputRange()
        => Scene.Children.Aggregate(
            new TimeRange(Scene.Start.Value, Scene.Duration.Value), (range, element) => range.Union(element.Range));

    private static bool IsSceneListChange(ICollectionChangeOperation operation, string listName)
        => operation.Object is Scene
           && PropertyPathHelper.GetPropertyNameFromPath(operation.PropertyPath) == listName;

    private static SceneInput? FindSceneInputFromObject(object obj)
        => (obj as IHierarchical)?.FindHierarchicalParent<SceneInput>(includeSelf: true);

    private TimeRange? GetAffectedTimeRangeFromUpdateOperation(IUpdatePropertyValueOperation updateOp)
    {
        CoreObject obj = updateOp.Object;
        string propertyPath = updateOp.PropertyPath;

        // The beat grid draws nothing either, unless an expression reads it with Beat(n).
        if (obj is Scene scene)
        {
            string sceneProperty = PropertyPathHelper.GetPropertyNameFromPath(propertyPath);
            return sceneProperty is nameof(Scene.Bpm) or nameof(Scene.BeatOffset) && scene.TimingAffectsRender
                ? InputRange()
                : null;
        }

        // Markers draw nothing, unless an expression reads them: then a marker's time or name can move any frame.
        if (obj is SceneMarker marker)
        {
            string markerProperty = PropertyPathHelper.GetPropertyNameFromPath(propertyPath);
            return markerProperty is nameof(Marker.Time) or nameof(CoreObject.Name)
                   && marker.FindHierarchicalParent<Scene>()?.TimingAffectsRender == true
                ? InputRange()
                : null;
        }

        if (obj is SceneInput input)
        {
            return PropertyPathHelper.GetPropertyNameFromPath(propertyPath) == nameof(CoreObject.Name)
                ? null
                : InputRange();
        }

        if (obj is Element element)
        {
            return element.Range;
        }

        // Video-mute, solo, and audio-mute can all change graphics output (audio-mute
        // via audio-driven visualizers); only lock is editor-only and cache-neutral.
        if (obj is TimelineLayer layer)
        {
            string propertyName = PropertyPathHelper.GetPropertyNameFromPath(propertyPath);
            // ZIndex is absent because a layer's ZIndex only changes in
            // LayerMoveService.ApplyMove, whose Element.ZIndex writes already
            // invalidate the same frame ranges via the Element branch above.
            bool affectsGraphics = propertyName is nameof(TimelineLayer.IsVideoMuted)
                or nameof(TimelineLayer.IsSolo)
                or nameof(TimelineLayer.IsAudioMuted);
            if (!affectsGraphics) return null;

            // Solo re-filters every layer; video/audio-mute only affect their own zIndex.
            bool soloChanged = propertyName == nameof(TimelineLayer.IsSolo);
            TimeRange? union = null;
            foreach (Element el in Scene.Children)
            {
                if (!soloChanged && el.ZIndex.Value != layer.ZIndex.Value) continue;
                union = union is { } u ? u.Union(el.Range) : el.Range;
            }

            return union;
        }

        Element? parentElement = FindElementFromObject(obj);
        if (parentElement != null)
        {
            return parentElement.Range;
        }

        if (FindSceneInputFromObject(obj) is not null)
        {
            return InputRange();
        }

        return null;
    }

    private static Element? FindElementFromObject(CoreObject obj)
    {
        if (obj is Element element)
        {
            return element;
        }

        if (obj is IHierarchical hierarchical)
        {
            return hierarchical.EnumerateAncestors<Element>().FirstOrDefault();
        }

        return null;
    }
}
