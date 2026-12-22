using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia.Threading;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Logging;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Services;

// A scene editor and the output profiles it owns, in the order the queue runs them.
internal sealed record OutputQueueSceneEntry(EditViewModel Editor, OutputService Service);

// The application-wide run of the checked output profiles of every open scene. It reuses OutputBatchRun, flattening
// the scenes in tab order and each scene's checked profiles in the picker's order, and holds the output lease of every
// workspace involved from the start of the run to its end. Used on the UI thread.
internal sealed class OutputQueueCoordinator : IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<OutputQueueCoordinator>();
    private readonly List<EditorService> _services = [];
    private readonly Dictionary<EditorService, IDisposable> _serviceSubscriptions = [];
    private readonly List<SceneWatch> _sceneWatches = [];
    private readonly ConcurrentDictionary<IEditorContext, byte> _openEditors = new();
    private readonly ReactivePropertySlim<OutputBatchRun?> _run = new();
    private readonly Subject<Unit> _changed = new();
    private OutputQueueSceneEntry[] _scenes = [];
    private readonly EventHandler _pinnedProfilesChangedHandler;
    private bool _disposed;

    internal OutputQueueCoordinator()
    {
        WeakReference<OutputQueueCoordinator> weak = new(this);
        _pinnedProfilesChangedHandler = (_, _) =>
        {
            if (weak.TryGetTarget(out OutputQueueCoordinator? owner))
                owner.NotifyChanged();
        };
        OutputPickerOrder.PinnedProfilesChanged += _pinnedProfilesChangedHandler;
    }

    // Raised on the UI thread when an open scene, a profile or a check of one changes.
    internal IObservable<Unit> Changed => _changed;

    // The app-level run going on now, or null.
    internal IReadOnlyReactiveProperty<OutputBatchRun?> Run => _run;

    internal OutputQueueSceneEntry[] Scenes => Volatile.Read(ref _scenes);

    internal void Attach(EditorService service)
    {
        if (_disposed || _services.Contains(service))
            return;

        _services.Add(service);
        _serviceSubscriptions.Add(service, service.OpenEditorsChanged.Subscribe(_ => RefreshScenes()));
        RefreshScenes();
    }

    internal void Detach(EditorService service)
    {
        if (!_services.Remove(service))
            return;

        if (_serviceSubscriptions.Remove(service, out IDisposable? subscription))
            subscription.Dispose();

        RefreshScenes();
    }

    // Exports the checked profiles of every open scene, one scene after another, in tab order. While a run is going,
    // that run is returned instead. Returns null when no profile is checked, or when a workspace is busy, which the
    // run has warned of.
    internal OutputBatchRun? Start(INotificationService? notifications = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_run.Value is { } active)
            return active;

        RefreshScenes();
        OutputQueueSceneEntry[] scenes = Volatile.Read(ref _scenes);
        foreach (OutputQueueSceneEntry entry in scenes)
        {
            if (entry.Service.CheckedRun.Value is not null)
            {
                INotificationService warning = notifications ?? FindNotifications(scenes) ?? new NotificationService();
                warning.ShowWarning(Strings.Output, Strings.Output_WorkspaceBusy);
                return null;
            }
        }

        var profiles = new List<OutputProfileItem>();
        var hosts = new List<IOutputRunHost>();
        foreach (OutputQueueSceneEntry entry in scenes)
        {
            OutputProfileItem[] checkedProfiles =
                OutputPickerOrder.SortProfiles(entry.Service.Items.Where(static item => item.IsChecked.Value));
            if (checkedProfiles.Length == 0)
                continue;

            profiles.AddRange(checkedProfiles);
            if (!hosts.Contains(entry.Service.RunHost))
                hosts.Add(entry.Service.RunHost);
        }

        if (profiles.Count == 0)
            return null;

        notifications ??= FindNotifications(scenes) ?? new NotificationService();
        IOutputOperationLeaseProvider leases = hosts.Count == 1
            ? hosts[0]
            : new CombinedLeaseProvider(hosts);
        var run = new OutputBatchRun(profiles, leases, notifications, IsProfileStillInAnOpenScene);
        if (!run.TryBegin())
            return null;

        // Published before the run starts, as it can end before RunAsync returns.
        _run.Value = run;
        _ = RunAsync(run);
        return run;
    }

    internal void StopNow() => _run.Value?.StopNow();

    internal void StopAfterCurrent() => _run.Value?.StopAfterCurrent();

    private bool IsProfileStillInAnOpenScene(OutputProfileItem profile)
    {
        if (profile.EditorContext is EditViewModel editor && editor.IsDisposingOrDisposed)
            return false;

        return _openEditors.ContainsKey(profile.EditorContext);
    }

    private async Task RunAsync(OutputBatchRun run)
    {
        try
        {
            await run.RunAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The app-level run of the checked output profiles stopped unexpectedly.");
        }
        finally
        {
            try
            {
                if (!_disposed && ReferenceEquals(_run.Value, run))
                    _run.Value = null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Clearing the ended app-level run of the checked output profiles failed.");
            }
        }
    }

    private void RefreshScenes()
    {
        if (_disposed)
            return;

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RefreshScenes);
            return;
        }

        var entries = new List<OutputQueueSceneEntry>();
        var seen = new HashSet<EditViewModel>();
        foreach (EditorService service in _services)
        {
            foreach (EditorTabItem tab in service.AllTabItems)
            {
                if (tab.Context.Value is not EditViewModel editor
                    || editor.IsDisposingOrDisposed
                    || editor.GetService(typeof(OutputService)) is not OutputService output
                    || !seen.Add(editor))
                {
                    continue;
                }

                entries.Add(new OutputQueueSceneEntry(editor, output));
            }
        }

        OutputQueueSceneEntry[] current = Volatile.Read(ref _scenes);
        bool unchanged = current.Length == entries.Count;
        for (int i = 0; unchanged && i < current.Length; i++)
        {
            unchanged = ReferenceEquals(current[i].Editor, entries[i].Editor)
                        && ReferenceEquals(current[i].Service, entries[i].Service);
        }

        if (unchanged)
            return;

        OutputQueueSceneEntry[] previous = Volatile.Read(ref _scenes);
        foreach (OutputQueueSceneEntry entry in previous)
            entry.Service.ActiveQueueRunProvider = null;

        foreach (SceneWatch watch in _sceneWatches)
            watch.Dispose();

        _sceneWatches.Clear();
        _openEditors.Clear();
        foreach (OutputQueueSceneEntry entry in entries)
        {
            _openEditors.TryAdd(entry.Editor, 0);
            _sceneWatches.Add(new SceneWatch(this, entry));
            entry.Service.ActiveQueueRunProvider = () => _run.Value;
        }

        Volatile.Write(ref _scenes, [.. entries]);
        NotifyChanged();
    }

    private void NotifyChanged()
    {
        if (_disposed)
            return;

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed)
                    NotifyChanged();
            });
            return;
        }

        try
        {
            _changed.OnNext(Unit.Default);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Notifying a change of the open scene output profiles failed.");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        OutputPickerOrder.PinnedProfilesChanged -= _pinnedProfilesChangedHandler;
        foreach (IDisposable subscription in _serviceSubscriptions.Values)
            subscription.Dispose();

        _serviceSubscriptions.Clear();
        _services.Clear();
        foreach (SceneWatch watch in _sceneWatches)
            watch.Dispose();

        _sceneWatches.Clear();
        foreach (OutputQueueSceneEntry entry in Volatile.Read(ref _scenes))
            entry.Service.ActiveQueueRunProvider = null;

        Volatile.Write(ref _scenes, []);
        _openEditors.Clear();
        _changed.Dispose();
        _run.Dispose();
    }

    private static INotificationService? FindNotifications(OutputQueueSceneEntry[] scenes)
        => scenes
            .Select(static entry => entry.Editor.GetService<INotificationService>())
            .FirstOrDefault(static service => service is not null);

    private sealed class SceneWatch : IDisposable
    {
        private readonly OutputQueueCoordinator _owner;
        private readonly OutputQueueSceneEntry _entry;
        private readonly List<IDisposable> _itemSubscriptions = [];

        public SceneWatch(OutputQueueCoordinator owner, OutputQueueSceneEntry entry)
        {
            _owner = owner;
            _entry = entry;
            entry.Service.Items.CollectionChanged += OnItemsChanged;
            SubscribeItems();
        }

        private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (_owner._disposed)
                return;

            SubscribeItems();
            _owner.NotifyChanged();
        }

        private void SubscribeItems()
        {
            foreach (IDisposable subscription in _itemSubscriptions)
                subscription.Dispose();

            _itemSubscriptions.Clear();
            foreach (OutputProfileItem item in _entry.Service.Items)
            {
                _itemSubscriptions.Add(item.IsChecked.Skip(1).Subscribe(_ => _owner.NotifyChanged()));
                _itemSubscriptions.Add(item.Context.Name.Skip(1).Subscribe(_ => _owner.NotifyChanged()));
            }
        }

        public void Dispose()
        {
            _entry.Service.Items.CollectionChanged -= OnItemsChanged;
            foreach (IDisposable subscription in _itemSubscriptions)
                subscription.Dispose();

            _itemSubscriptions.Clear();
        }
    }

    // Reserves every workspace whose scenes have checked profiles for the whole run, or none of them.
    private sealed class CombinedLeaseProvider(IReadOnlyList<IOutputOperationLeaseProvider> providers)
        : IOutputOperationLeaseProvider
    {
        public IDisposable? TryBeginOutputOperation()
        {
            var leases = new List<IDisposable>(providers.Count);
            foreach (IOutputOperationLeaseProvider provider in providers)
            {
                IDisposable? lease;
                try
                {
                    lease = provider.TryBeginOutputOperation();
                }
                catch
                {
                    DisposeLeases(leases);
                    throw;
                }

                if (lease is null)
                {
                    DisposeLeases(leases);
                    return null;
                }

                leases.Add(lease);
            }

            return new CombinedLease(leases);
        }

        private static void DisposeLeases(List<IDisposable> leases)
        {
            Exception? failure = null;
            for (int i = leases.Count - 1; i >= 0; i--)
            {
                try
                {
                    leases[i].Dispose();
                }
                catch (Exception ex)
                {
                    failure = failure is null ? ex : new AggregateException(failure, ex);
                }
            }

            if (failure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private sealed class CombinedLease(List<IDisposable> leases) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            Exception? failure = null;
            for (int i = leases.Count - 1; i >= 0; i--)
            {
                try
                {
                    leases[i].Dispose();
                }
                catch (Exception ex)
                {
                    failure = failure is null ? ex : new AggregateException(failure, ex);
                }
            }

            if (failure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
