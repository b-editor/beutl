using System.Collections.Specialized;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Runtime.CompilerServices;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;

namespace Beutl.Editor.Services;

internal static class ElementEditability
{
    private static readonly ConditionalWeakTable<Scene, IObservable<Unit>> s_layerChanges = [];
    private static readonly ConditionalWeakTable<Element, ElementEntry> s_elementEntries = [];

    private sealed class ElementEntry
    {
        public readonly object Gate = new();
        public Scene? Scene;
        public IObservable<Unit>? Changes;
        public IObservable<bool>? IsEditable;
    }

    // False while the element or its layer is locked, or while recovery keeps the element's
    // original file (Element.IsRecoveryProtected), because saving would not write the edit.
    public static bool IsEditable(Element? element, Scene? scene = null)
    {
        if (element is null)
            return true;

        scene ??= element.FindHierarchicalParent<Scene>();
        return !(scene?.IsElementLocked(element) ?? (element.IsLocked.Value || element.IsRecoveryProtected));
    }

    // Whether an edit removing or replacing content of the element is allowed: besides an editable element, one that
    // only recovery protects when the content holds what could not be loaded, or when nothing unloadable is left.
    public static bool CanRepair(Element? element, object? content, Scene? scene = null)
    {
        if (IsEditable(element, scene))
            return true;

        scene ??= element!.FindHierarchicalParent<Scene>();
        return element!.IsRecoveryProtected
            && !(scene?.IsElementLockedByUser(element) ?? element.IsLocked.Value)
            && (SceneRecovery.HoldsRecoveryBlocker(content) || !SceneRecovery.HasUnresolvedRecoveryBlocker(element));
    }

    // Whether an edit of property repairs an element that only recovery protects, because loading dropped its value.
    public static bool CanRepairDroppedValue(Element? element, IProperty? property, Scene? scene = null)
    {
        if (element is not { IsRecoveryProtected: true } || !SceneRecovery.HeldDroppedValue(property))
            return false;

        scene ??= element.FindHierarchicalParent<Scene>();
        return !(scene?.IsElementLockedByUser(element) ?? element.IsLocked.Value);
    }

    // Whether an edit through adapter may replace content with replacement. A replacement that itself holds what could
    // not be loaded never completes a protected element's repair, so the edit would be lost on save.
    public static bool CanReplace(
        Element? element,
        object? content,
        object? replacement,
        IPropertyAdapter adapter,
        Scene? scene
    ) =>
        CanReplace(element, content, adapter, scene)
        && !(element is { IsRecoveryProtected: true } && SceneRecovery.HoldsRecoveryBlocker(replacement));

    public static bool CanReplace(Element? element, object? content, IPropertyAdapter adapter, Scene? scene) =>
        CanRepair(element, content, scene)
        || CanRepairDroppedValue(element, adapter.GetEngineProperty(), scene)
        // An easing is a value, not an object of its own: the keyframe holds an easing that could not be read.
        || (
            adapter is EnginePropertyAdapter<Easing> { Object: KeyFrame keyFrame }
            && CanRepair(element, keyFrame, scene)
        );

    public static IObservable<bool> Observe(Element? element, Scene? scene = null)
    {
        if (element is null)
            return Observable.Return(true);

        scene ??= element.FindHierarchicalParent<Scene>();
        return GetElementEntry(element, scene).IsEditable!;
    }

    // Like Observe, for edits that remove or replace content (see CanRepair). It is checked again when
    // a lock or the protection changes, not after edits inside the content; callers that act on it
    // still go through a service that checks CanRepair at that moment.
    public static IObservable<bool> ObserveRepair(Element? element, object? content, Scene? scene = null)
    {
        if (element is null)
            return Observable.Return(true);

        scene ??= element.FindHierarchicalParent<Scene>();
        Scene? owner = scene;
        return GetElementEntry(element, owner)
            .Changes!.Select(_ => CanRepair(element, content, owner))
            .DistinctUntilChanged();
    }

    private static ElementEntry GetElementEntry(Element element, Scene? scene)
    {
        ElementEntry entry = s_elementEntries.GetOrCreateValue(element);
        lock (entry.Gate)
        {
            if (entry.Changes is null || !ReferenceEquals(entry.Scene, scene))
            {
                Scene? owner = scene;
                IObservable<Unit> changes = ShareLatest(CreateElementChanges(element, owner));
                entry.Scene = owner;
                entry.Changes = changes;
                entry.IsEditable = ShareLatest(changes.Select(_ => IsEditable(element, owner)).DistinctUntilChanged());
            }

            return entry;
        }
    }

    private static IObservable<Unit> ObserveLayerChanges(Scene scene)
    {
        return s_layerChanges.GetValue(scene, static owner =>
            ShareLatest(
                // Rebind after layer membership changes, including undo/redo. A layer can move
                // onto the clip's row without either lock flag changing.
                Observable
                    .FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                        handler => owner.Layers.CollectionChanged += handler,
                        handler => owner.Layers.CollectionChanged -= handler
                    )
                    .Select(_ => Unit.Default)
                    .StartWith(Unit.Default)
                    // Combine the initial layer values before checking the lock, instead of
                    // scanning every layer for each of the initial property notifications.
                    .Select(_ =>
                        owner.Layers.Count == 0
                            ? Observable.Return(Unit.Default)
                            : owner
                                .Layers.Select(layer =>
                                    layer
                                        .IsLocked.GetObservable()
                                        .CombineLatest(layer.ZIndex.GetObservable(), (_, _) => Unit.Default)
                                )
                                .CombineLatest()
                                .Select(_ => Unit.Default)
                    )
                    .Switch()
            )
        );
    }

    // Shares the latest emission among concurrent subscribers while active, and creates a fresh
    // ReplaySubject on each new connection so reconnecting subscribers never see a stale buffered value.
    private static IObservable<T> ShareLatest<T>(IObservable<T> source)
    {
        var gate = new object();
        ReplaySubject<T>? subject = null;
        IDisposable? connection = null;
        int refCount = 0;

        return Observable.Create<T>(observer =>
        {
            ReplaySubject<T> active;
            bool connect = false;
            lock (gate)
            {
                if (refCount++ == 0)
                {
                    subject = new ReplaySubject<T>(1);
                    connect = true;
                }
                active = subject!;
            }

            IDisposable subscription = active.Subscribe(observer);
            if (connect)
            {
                IDisposable upstream = source.Subscribe(active);
                bool disposeNow = false;
                lock (gate)
                {
                    if (ReferenceEquals(subject, active))
                    {
                        connection = upstream;
                    }
                    else
                    {
                        disposeNow = true;
                    }
                }

                if (disposeNow)
                    upstream.Dispose();
            }

            return Disposable.Create(() =>
            {
                subscription.Dispose();
                IDisposable? toDispose = null;
                ReplaySubject<T>? completedSubject = null;
                lock (gate)
                {
                    if (--refCount == 0 && ReferenceEquals(subject, active))
                    {
                        toDispose = connection;
                        connection = null;
                        completedSubject = subject;
                        subject = null;
                    }
                }

                toDispose?.Dispose();
                completedSubject?.Dispose();
            });
        });
    }

    // Whether a locked group holds the element. Groups and the element can both move, groups can grow over it, and what it
    // shows can be something that a group takes in or not.
    public static IObservable<bool> ObserveLockedGroups(Element element, Scene scene) =>
        Observable
            .FromEventPattern(
                handler => scene.GroupElementsChanged += handler,
                handler => scene.GroupElementsChanged -= handler
            )
            .Select(_ => Unit.Default)
            .Merge(element.ZIndex.GetObservable().Select(_ => Unit.Default))
            .Merge(element.Start.GetObservable().Select(_ => Unit.Default))
            .Merge(element.Length.GetObservable().Select(_ => Unit.Default))
            .Merge(
                Observable
                    .FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
                        handler => element.Objects.CollectionChanged += handler,
                        handler => element.Objects.CollectionChanged -= handler
                    )
                    .Select(_ => Unit.Default)
            )
            .Select(_ => scene.IsInLockedGroup(element))
            .DistinctUntilChanged();

    // Fires on subscription and whenever the element's lock, its recovery protection, or the lock
    // of the layer it is on or a group that holds it may have changed.
    private static IObservable<Unit> CreateElementChanges(Element element, Scene? scene)
    {
        IObservable<Unit> elementChanges = element
            .IsLocked.GetObservable()
            .Select(_ => Unit.Default)
            .Merge(
                Observable
                    .FromEventPattern(
                        handler => element.RecoveryProtectionChanged += handler,
                        handler => element.RecoveryProtectionChanged -= handler
                    )
                    .Select(_ => Unit.Default)
            );
        if (scene is null)
            return elementChanges;

        return elementChanges
            .Merge(element.ZIndex.GetObservable().Select(_ => Unit.Default))
            .CombineLatest(ObserveLayerChanges(scene), ObserveLockedGroups(element, scene), (_, _, _) => Unit.Default);
    }
}
