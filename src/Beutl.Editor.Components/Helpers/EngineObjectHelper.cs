using System.Reactive.Disposables;
using Beutl.Collections;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.Threading;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.Helpers;

// The render loop installs no unhandled-exception handler, so work run on the render dispatcher contains its
// own failures.
public static class EngineObjectHelper
{
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(EngineObjectHelper));

    public static IObservable<IExpression<T>?> SubscribeExpressionChange<T>(this IExpressionProperty<T> property)
    {
        return Observable.FromEvent<IExpression<T>?>(
                h => property.ExpressionChanged += h,
                h => property.ExpressionChanged -= h)
            .Publish(property.Expression).RefCount();
    }

    public static IObservable<T> SubscribeCurrentValueChange<T>(this IProperty<T> property)
    {
        return Observable.FromEventPattern<PropertyValueChangedEventArgs<T>>(
                h => property.ValueChanged += h,
                h => property.ValueChanged -= h)
            .Select(s => s.EventArgs.NewValue)
            .Publish(property.Value).RefCount();
    }

    public static IObservable<T> SubscribeEngineProperty<T>(
        this IProperty<T> property, EngineObject obj, IObservable<MediaTime> time)
    {
        return ObserveEdits(obj, time)
            .Select(t => new CompositionContext(t.Time).Get(property));
    }

    // Publishes on subscription and on every edit, each time with the number of edits so far and the latest time.
    private static IObservable<(int Edits, MediaTime Time)> ObserveEdits(EngineObject obj, IObservable<MediaTime> time)
    {
        return Observable.FromEventPattern(
                h => obj.Edited += h,
                h => obj.Edited -= h)
            .Scan(0, (edits, _) => edits + 1)
            .Publish(0).RefCount()
            .CombineLatest(time);
    }

    /// <summary>
    /// Publishes the resource as a handle that lends it out only while the render dispatcher is not rebuilding it.
    /// Disposing the subscription cancels work that has not started.
    /// </summary>
    public static IObservable<EngineResourceHandle<TResource>> SubscribeEngineVersionedResource<T, TResource>(
        this T obj, IObservable<MediaTime> time, Func<T, CompositionContext, TResource> createResource, Beutl.Media.FontManager? fonts = null, DecoderRegistry? decoders = null)
        where T : EngineObject
        where TResource : EngineObject.Resource
    {
        return obj.SubscribeEngineVersionedResource(time, createResource, RenderThread.Dispatcher, fonts, decoders);
    }

    /// <param name="renderDispatcher">
    /// The dispatcher that owns the resource. Only tests pass a dispatcher other than the render thread's.
    /// </param>
    /// <inheritdoc cref="SubscribeEngineVersionedResource{T, TResource}(T, IObservable{MediaTime}, Func{T, CompositionContext, TResource})"/>
    internal static IObservable<EngineResourceHandle<TResource>> SubscribeEngineVersionedResource<T, TResource>(
        this T obj,
        IObservable<MediaTime> time,
        Func<T, CompositionContext, TResource> createResource,
        Dispatcher renderDispatcher, Beutl.Media.FontManager? fonts = null, DecoderRegistry? decoders = null)
        where T : EngineObject
        where TResource : EngineObject.Resource
    {
        return Observable.Create<(EngineResourceHandle<TResource> Handle, int Edits, long Recovery)>(observer =>
            {
                var renderContext = new CompositionContext(MediaTime.Zero) { Fonts = fonts, Decoders = decoders };
                var cts = new CancellationTokenSource();
                CancellationToken token = cts.Token;
                TResource? resource = null;
                var resourceGate = new EngineResourceGate();
                resourceGate.SetRelease(DisposeResource);
                var gate = new object();
                // The newest request, and whether an update is already waiting to build it. Guarded by gate.
                (int Edits, MediaTime Time) newest = default;
                long newestRequest = 0;
                bool updateQueued = false;
                long recovery = 0;
                int runningUpdates = 0;
                bool workCancelled = false;
                bool releaseRequested = false;

                IDisposable trigger = ObserveEdits(obj, time)
                    .Subscribe(onNext: t =>
                    {
                        if (token.IsCancellationRequested)
                            return;

                        lock (gate)
                        {
                            newest = t;
                            newestRequest++;
                            // The waiting update takes the newest request when it starts, so one is enough. Queuing
                            // one per request and dropping the overtaken ones can starve a preview behind a slow one.
                            if (updateQueued)
                                return;

                            updateQueued = true;
                        }

                        renderDispatcher.Dispatch(() => UpdateAndPublish(), DispatchPriority.Low);
                    },
                    // Without an explicit handler Rx throws the trigger's failure on the source thread,
                    // leaving this subscription uninformed and still holding its resource.
                    onError: ex =>
                    {
                        RequestRelease();
                        observer.OnError(ex);
                    });

                return Disposable.Create(() =>
                {
                    CancelPendingWork();
                    trigger.Dispose();
                    RequestRelease();
                });

                // Runs on the render dispatcher, which owns the resource. A retry names the request it failed to build.
                void UpdateAndPublish(long failedRequest = 0, int failedAttempts = 0)
                {
                    long requestId;
                    int edits;
                    MediaTime currentTime;
                    lock (gate)
                    {
                        runningUpdates++;
                        updateQueued = false;
                        requestId = newestRequest;
                        (edits, currentTime) = newest;
                    }

                    // A request that arrived since the failure starts with its own retries.
                    int attempts = requestId == failedRequest ? failedAttempts : 0;
                    long? completedBeforeRead = null;
                    try
                    {
                        if (token.IsCancellationRequested)
                            return;

                        EngineResourceHandle<TResource> handle;
                        lock (resourceGate.SyncRoot)
                        {
                            if (resourceGate.IsReleased)
                                return;

                            renderContext.Time = currentTime;
                            completedBeforeRead = CoreListMutation.Completed;
                            if (resource is null)
                            {
                                resource = createResource(obj, renderContext);
                            }
                            else
                            {
                                bool versionBumped = false;
                                resource.Reconcile(obj, renderContext, ref versionBumped);
                            }

                            completedBeforeRead = null;
                            handle = new EngineResourceHandle<TResource>(
                                resourceGate, resource, resource.Version);
                        }

                        // The subscriber chain runs inline from here, and a reader reached through
                        // it takes the same gate; publishing while still holding it would turn one
                        // reader's read into a hold for the length of the whole chain.
                        // A finished build is published even when a newer request waits. Builds run one at a time,
                        // so it is never older than the last, and holding it back freezes the preview during playback.
                        if (!token.IsCancellationRequested)
                            observer.OnNext((handle, edits, recovery));
                    }
                    catch (Exception ex)
                    {
                        if (token.IsCancellationRequested)
                            return;

                        if (completedBeforeRead.HasValue)
                        {
                            // A partial reconciliation can write a value before bumping Version.
                            // A time-only retry may then see no difference. Publish its completion once.
                            recovery++;

                            // Edited follows the list write. Unrelated lists also advance this
                            // counter, so bound retries even when writes never stop.
                            const int maxRetries = 8;
                            bool retry;
                            lock (gate)
                            {
                                // A newer request already has its update waiting, which builds from here.
                                if (updateQueued)
                                    return;

                                retry = attempts < maxRetries
                                        && CoreListMutation.Overlapped(completedBeforeRead.Value);
                                // A request arriving before the retry runs is built by the retry.
                                updateQueued = retry;
                            }

                            if (retry)
                            {
                                renderDispatcher.Dispatch(
                                    () => UpdateAndPublish(requestId, attempts + 1), DispatchPriority.Low);
                                return;
                            }
                        }

                        ReportUpdateFailure(ex);
                    }
                    finally
                    {
                        lock (gate)
                        {
                            runningUpdates--;
                        }

                        ReleaseWhenSettled();
                    }
                }

                void ReportUpdateFailure(Exception ex)
                {
                    CancelPendingWork();
                    try
                    {
                        resourceGate.Release();
                    }
                    catch (Exception disposeFailure)
                    {
                        s_logger.LogWarning(
                            disposeFailure,
                            "Releasing the versioned resource for '{Object}' failed.",
                            obj);
                    }

                    try
                    {
                        observer.OnError(ex);
                    }
                    catch (Exception reportFailure)
                    {
                        // The report runs inline, and a subscriber that passes no onError
                        // gets Rx's default handler, which rethrows the failure straight
                        // back into this catch - the one place left that could contain it.
                        s_logger.LogError(
                            reportFailure,
                            "Nothing handled the versioned-resource failure for '{Object}'.",
                            obj);
                    }
                }

                // The release disposes the token source, and a Cancel reaching a disposed source throws.
                // Latching the cancellation under the same gate that admits the release orders the two: a
                // caller arriving after the release sees the latch and leaves the source alone.
                void CancelPendingWork()
                {
                    lock (gate)
                    {
                        if (workCancelled)
                            return;

                        workCancelled = true;
                        cts.Cancel();
                    }
                }

                void RequestRelease()
                {
                    CancelPendingWork();
                    lock (gate)
                    {
                        releaseRequested = true;
                    }

                    ReleaseWhenSettled();
                }

                void ReleaseWhenSettled()
                {
                    lock (gate)
                    {
                        // An update already recording from the resource has to settle first, even during a
                        // shutdown that releases inline; only work that never starts can be written off.
                        if (!releaseRequested || runningUpdates > 0)
                            return;
                    }

                    // A repeated release finds nothing left to dispose, so both callers may run it.
                    if (renderDispatcher.CheckAccess() || renderDispatcher.HasShutdownFinished)
                        ReleaseResource();
                    else
                        renderDispatcher.Dispatch(ReleaseResource, DispatchPriority.Low);
                }

                void ReleaseResource()
                {
                    try
                    {
                        resourceGate.Release();
                    }
                    catch (Exception disposeFailure)
                    {
                        s_logger.LogWarning(
                            disposeFailure,
                            "Releasing the versioned resource for '{Object}' failed.",
                            obj);
                    }

                    cts.Dispose();
                }

                // The gate runs this under its own lock, and holds it back while a reader is inside.
                void DisposeResource()
                {
                    try
                    {
                        resource?.Dispose();
                    }
                    finally
                    {
                        resource = null;
                    }
                }
            })
            // An edit that is taken back before the update leaves the version as it was, though a control that previews the edit
            // already shows it. So each edit is told, while a move of the playhead that changes nothing is not.
            .DistinctUntilChanged(t => (t.Handle.Version, t.Edits, t.Recovery))
            .Select(t => t.Handle);
    }

    internal static IObservable<EngineResourceHandle<TResource>?> SwitchToPathPreview<T, TResource>(
        this IObservable<T?> source,
        IObservable<MediaTime> time,
        Func<T, CompositionContext, TResource> createResource,
        Beutl.Media.FontManager? fonts = null, DecoderRegistry? decoders = null)
        where T : EngineObject
        where TResource : EngineObject.Resource
    {
        return source.SwitchToEngineVersionedResource(time, createResource, RenderThread.Dispatcher, fonts, decoders,
            onObjectError: static ex => s_logger.LogError(ex, "Updating the path preview failed."));
    }

    /// <summary>
    /// Follows a source of engine objects, observing whichever object it currently holds as a versioned
    /// resource and letting go of the previous object's as the source moves on.
    /// </summary>
    /// <remarks>Publishes null while the source holds no object.</remarks>
    public static IObservable<EngineResourceHandle<TResource>?> SwitchToEngineVersionedResource<T, TResource>(
        this IObservable<T?> source,
        IObservable<MediaTime> time,
        Func<T, CompositionContext, TResource> createResource, Beutl.Media.FontManager? fonts = null, DecoderRegistry? decoders = null)
        where T : EngineObject
        where TResource : EngineObject.Resource
    {
        return source.SwitchToEngineVersionedResource(time, createResource, RenderThread.Dispatcher, fonts, decoders);
    }

    /// <inheritdoc cref="SubscribeEngineVersionedResource{T, TResource}(T, IObservable{MediaTime}, Func{T, CompositionContext, TResource}, Dispatcher)" path="/param[@name='renderDispatcher']"/>
    /// <inheritdoc cref="SwitchToEngineVersionedResource{T, TResource}(IObservable{T}, IObservable{MediaTime}, Func{T, CompositionContext, TResource})"/>
    internal static IObservable<EngineResourceHandle<TResource>?> SwitchToEngineVersionedResource<T, TResource>(
        this IObservable<T?> source,
        IObservable<MediaTime> time,
        Func<T, CompositionContext, TResource> createResource,
        Dispatcher renderDispatcher, Beutl.Media.FontManager? fonts = null, DecoderRegistry? decoders = null,
        Action<Exception>? onObjectError = null)
        where T : EngineObject
        where TResource : EngineObject.Resource
    {
        return source.Select(ObserveResource).Switch();

        IObservable<EngineResourceHandle<TResource>?> ObserveResource(T? obj)
        {
            if (obj is null)
                return Observable.ReturnThenNever<EngineResourceHandle<TResource>?>(null);

            var resource = obj.SubscribeEngineVersionedResource(time, createResource, renderDispatcher, fonts, decoders)
                .Select(handle => (EngineResourceHandle<TResource>?)handle);

            // End only the failed object's preview. Switch must keep listening for the next selection.
            if (onObjectError is null)
                return resource;

            return resource.Catch((Exception ex) =>
            {
                onObjectError(ex);
                return Observable.Return<EngineResourceHandle<TResource>?>(null);
            });
        }
    }
}
