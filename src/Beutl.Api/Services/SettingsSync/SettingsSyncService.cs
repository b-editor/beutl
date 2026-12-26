using System.Globalization;
using System.Reactive.Linq;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Api.Services.SettingsSync;

// Syncs settings.json, the keyboard shortcuts and the documents it is given (#5087) between the environments of the
// signed-in account (#5086).
//
// An edit made here goes into an outbox in the home. A cycle takes sync.lock, reads each document, writes the outbox over
// it, uploads it when that changed it and applies here what differs. Everything not in the outbox follows the cloud, so a
// process with stale values, such as a second Beutl on the same home, catches up on its next cycle instead of pushing
// them.
//
// A full cycle reads every document. It runs at startup, on SyncNowAsync, when sync is turned on and when the account
// signs in again. A light cycle (#5189) first asks the server for the documents' revisions, and leaves alone each
// document whose revision is the one this process last applied and that the outbox has nothing for. It runs about two
// seconds after an edit, when the main window becomes active and ten minutes after the last cycle ended.
internal sealed partial class SettingsSyncService : IDisposable
{
    internal static readonly TimeSpan DebounceDelay = TimeSpan.FromSeconds(2);

    // The main window becoming active starts a cycle only when the last one ended longer ago than this.
    internal static readonly TimeSpan ActivationFloor = TimeSpan.FromSeconds(30);

    // A cycle starts this long after the last one ended, for as long as Beutl runs.
    internal static readonly TimeSpan PeriodicInterval = TimeSpan.FromMinutes(10);

    // A write that conflicts with another environment's is retried from the read this many times.
    internal const int MaxConflictRetries = 3;

    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncService>();
    private readonly SettingsSyncLocalStore _store;
    private readonly GlobalConfiguration _configuration;
    private readonly SettingsSyncSettingsDocument _settings;

    // The documents a user turns on and off, in the order a cycle syncs them.
    private readonly SettingsSyncDocument[] _documents;
    private readonly Func<Action, Task> _runOnUiThread;
    private readonly TimeProvider _time;
    private readonly string _clientVersion;
    private readonly SettingsSyncEnvironmentFile _environment;
    private readonly ReactivePropertySlim<SettingsSyncStatus> _status = new(SettingsSyncStatus.Off);
    private readonly CancellationTokenSource _lifetime = new();

    // One cycle or operation at a time in this process; sync.lock does the same between processes.
    private readonly SemaphoreSlim _cycleGate = new(1, 1);
    private readonly object _gate = new();
    private readonly object _statusGate = new();
    private readonly IDisposable _accountSubscription;

    // The revision of each document this process last applied here, and of "environments" the one it last wrote to the
    // cache. Kept in memory and not taken from state.json, which every Beutl on the home shares: a second process must
    // still apply a revision the first one fetched. Guarded by _gate.
    private readonly Dictionary<string, long> _appliedRevisions = new(StringComparer.Ordinal);

    // Fires PeriodicInterval after a cycle ended. Every cycle's end arms it again, so cycles never pile up.
    private readonly ITimer _periodicTimer;
    private SettingsSyncAccount? _account;
    private TaskCompletionSource? _queuedCycle;

    // Whether the waiting cycle is a full one. A full request that joins a waiting light cycle makes it full.
    private bool _queuedCycleIsFull;

    // When the last cycle ended, as a timestamp of _time. Null until the first one has, which is the startup's.
    private long? _lastCycleEnded;
    private ITimer? _debounceTimer;
    private Task _triggeredSync = Task.CompletedTask;
    private bool _started;
    private bool _syncing;

    // Whether this process has written its environment's lastSyncAt, which it does once at startup and then hourly.
    private bool _environmentTouched;
    private bool _disposed;
    private volatile SettingsSyncEditScope _editScope;

    internal SettingsSyncService(
        SettingsSyncLocalStore store,
        GlobalConfiguration configuration,
        ContextCommandManager? commands,
        IObservable<SettingsSyncAccount?> accounts,
        Func<Action, Task> runOnUiThread,
        TimeProvider timeProvider,
        SettingsSyncEnvironmentIdentity identity,
        string clientVersion,
        IReadOnlyList<SettingsSyncDocument>? additionalDocuments = null,
        ISettingsSyncPackageSource? packages = null
    )
    {
        _store = store;
        _configuration = configuration;
        _runOnUiThread = runOnUiThread;
        _time = timeProvider;
        _clientVersion = clientVersion;
        _packages = packages;
        // Before anything is recorded: a new environment drops the outbox it inherits.
        _environment = SettingsSyncEnvironmentIdentity.LoadOrCreate(store, identity);
        _settings = new SettingsSyncSettingsDocument(configuration);
        List<SettingsSyncDocument> documents = [_settings];
        if (commands is not null)
            documents.Add(new SettingsSyncKeymapDocument(commands, _environment.Os));

        // Those of other assemblies, such as the prompt library's (#5087), sync after this assembly's.
        documents.AddRange(additionalDocuments ?? []);
        CheckPartPrefixes(documents);
        _documents = [.. documents];
        foreach (SettingsSyncDocument document in _documents)
        {
            document.LocalChanged += OnLocalChanged;
            if (document is SettingsSyncCompositeDocument composite)
                composite.LocalChangeSuspected += OnLocalChangeSuspected;

            document.LocalSourceAdded += OnLocalSourceAdded;
        }

        // Not armed until a cycle has ended.
        _periodicTimer = _time.CreateTimer(
            _ => Trigger(full: false),
            null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan
        );
        PublishStatus();
        _accountSubscription = accounts.Subscribe(OnAccountChanged);
    }

    // Raised on the UI thread when a sync changed the UI language, which applies after a restart.
    public event EventHandler<CultureInfo>? UICultureChangedBySync;

    public IReadOnlyReactiveProperty<SettingsSyncStatus> Status => _status;

    public string EnvironmentId => _environment.Id;

    public string EnvironmentName
    {
        get
        {
            lock (_gate)
                return _environment.Name;
        }
    }

    // The documents a user can turn on and off.
    public IReadOnlyList<string> Documents => [.. _documents.Select(document => document.Name)];

    // How an edit of a Shared key is recorded; the Settings dialog sets it from its scope selector (#5089).
    public SettingsSyncEditScope EditScope
    {
        get => _editScope;
        set => _editScope = value;
    }

    // The cycle the last trigger started (an edit's window closing, a sign-in, the main window becoming active, or the
    // timer), for tests that advance a fake clock, sign in or activate.
    internal Task LastTriggeredSync
    {
        get
        {
            lock (_gate)
                return _triggeredSync;
        }
    }

    // The app's service: the signed-in account's documents on the server, this machine's home and the UI thread. Null when
    // the home's sync files cannot be used, which leaves sync unavailable for the session. The additional documents are
    // the service's from here on: it disposes them, also when it could not be created.
    internal static SettingsSyncService? Create(
        BeutlApiApplication app,
        GlobalConfiguration configuration,
        ContextCommandManager commands,
        string homeDirectory,
        IReadOnlyList<SettingsSyncDocument>? additionalDocuments = null
    )
    {
        try
        {
            string version = BeutlApplication.Version;
            string deviceName = NativeOAuthClient.DeviceName(Environment.MachineName);
            IObservable<SettingsSyncAccount?> accounts = app.AuthenticatedUser.Select(user =>
                user is null
                    ? null
                    : new SettingsSyncAccount(
                        user.Profile.Id,
                        new ApiSettingsSyncServer(app, user, deviceName, version)
                    )
            );
            return new SettingsSyncService(
                new SettingsSyncLocalStore(homeDirectory, BeutlApiApplication.SettingsSyncServerKey),
                configuration,
                commands,
                accounts,
                RunOnUiThread,
                TimeProvider.System,
                SettingsSyncEnvironmentIdentity.ForThisMachine(homeDirectory),
                version,
                additionalDocuments,
                new ApiSettingsSyncPackageSource(app)
            );
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.CreateLogger<SettingsSyncService>()
                .LogError(ex, "Settings sync is unavailable, because its files in the home could not be used.");
            foreach (SettingsSyncDocument document in additionalDocuments ?? [])
                document.Dispose();

            return null;
        }
    }

    private static Task RunOnUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    // Called once the startup's sign-in has finished. Until then a sign-in is the startup's own, which this cycle covers.
    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed)
                return;

            _started = true;
        }

        _ = SyncNowAsync();
    }

    // Runs a full cycle after the one running, if any; requests made while one waits share it. It completes when the
    // cycle has, and never throws: errors go to Status.
    public Task SyncNowAsync() => QueueCycle(full: true);

    // The main window became active (#5189): a light cycle fetches what other environments changed, unless a cycle is
    // waiting or running or the last one ended within ActivationFloor. Called on the UI thread, so this touches neither
    // the home's files nor the network: the cycle starts on the thread pool.
    public void OnMainWindowActivated()
    {
        lock (_gate)
        {
            if (
                _disposed
                || _queuedCycle is not null
                || _cycleGate.CurrentCount == 0
                || _lastCycleEnded is not { } ended
                || _time.GetElapsedTime(ended) <= ActivationFloor
            )
            {
                return;
            }
        }

        Trigger(full: false, onThreadPool: true);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            _periodicTimer.Dispose();
        }

        // A running cycle is canceled rather than waited for: it may be waiting for the UI thread that disposes this.
        _lifetime.Cancel();
        _accountSubscription.Dispose();
        foreach (SettingsSyncDocument document in _documents)
        {
            document.LocalChanged -= OnLocalChanged;
            if (document is SettingsSyncCompositeDocument composite)
                composite.LocalChangeSuspected -= OnLocalChangeSuspected;

            document.LocalSourceAdded -= OnLocalSourceAdded;
            document.Dispose();
        }
    }

    // Queues a cycle after the one running, if any. Requests made while one waits share it, and it is a full one when
    // any of them asked for one. onThreadPool starts it there, for a caller that must not wait for the home's files.
    private Task QueueCycle(bool full, bool onThreadPool = false)
    {
        TaskCompletionSource queued;
        lock (_gate)
        {
            if (_disposed)
                return Task.CompletedTask;

            if (_queuedCycle is { } waiting)
            {
                _queuedCycleIsFull |= full;
                return waiting.Task;
            }

            queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _queuedCycle = queued;
            _queuedCycleIsFull = full;
        }

        _ = onThreadPool ? Task.Run(() => RunQueuedCycleAsync(queued)) : RunQueuedCycleAsync(queued);
        return queued.Task;
    }

    private async Task RunQueuedCycleAsync(TaskCompletionSource queued)
    {
        try
        {
            await _cycleGate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ClearQueued(queued);
            queued.TrySetResult();
            return;
        }

        // From here, a new request queues the next cycle.
        bool full = ClearQueued(queued);
        try
        {
            await RunCycleAsync(full, _lifetime.Token).ConfigureAwait(false);
            // After the cycle released sync.lock, so that another process on the home is not kept waiting.
            await SuggestPackagesAsync(Volatile.Read(ref _account), _lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A settings sync cycle failed.");
        }
        finally
        {
            // Before the gate opens, so that an activation never finds neither a running cycle nor one that just ended.
            OnCycleEnded();
            _cycleGate.Release();
            queued.TrySetResult();
        }
    }

    // Takes the cycle off the queue, and tells whether it is a full one.
    private bool ClearQueued(TaskCompletionSource queued)
    {
        lock (_gate)
        {
            if (_queuedCycle == queued)
                _queuedCycle = null;

            return _queuedCycleIsFull;
        }
    }

    // The end of every cycle, also of one that found sync off or failed: the activation floor counts from here, and the
    // timer is armed again.
    private void OnCycleEnded()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _lastCycleEnded = _time.GetTimestamp();
            _periodicTimer.Change(PeriodicInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnAccountChanged(SettingsSyncAccount? account)
    {
        SettingsSyncAccount? previous = Interlocked.Exchange(ref _account, account);
        // What this process applied belongs to the account that was signed in.
        if (previous?.Id != account?.Id)
            ForgetAppliedRevisions();

        bool signedInAgain = false;
        try
        {
            if (account is not null)
            {
                bool switched = _store.Locked(() =>
                {
                    SettingsSyncStateFile state = _store.ReadState();
                    if (!state.Enabled || state.AccountId is null || state.AccountId == account.Id)
                        return false;

                    // Another account: its edits are not this one's to push, and sync asks to be turned on again.
                    TurnOff(_store.ReadOutbox());
                    return true;
                });

                if (switched)
                    _logger.LogInformation(
                        "Another account signed in, so settings sync was turned off and its pending changes dropped."
                    );
                else
                    signedInAgain = previous?.Id != account.Id;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not check settings sync against the signed-in account.");
        }

        PublishStatus();

        bool started;
        lock (_gate)
            started = _started;

        // Signed out with sync on, the outbox kept recording; signing in to the same account pushes it.
        if (signedInAgain && started)
            Trigger(full: true);
    }

    private void OnLocalChanged(SettingsSyncDocument document, IReadOnlyList<SettingsSyncLocalChange> changes)
    {
        try
        {
            SettingsSyncEditScope scope = _editScope;
            bool recorded = Record(document, state =>
            {
                HashSet<string> splitKeys = [.. state.SplitKeys];
                return [.. changes.SelectMany(change => document.ToWrites(change, scope, splitKeys))];
            });

            if (recorded)
                ScheduleDebouncedSync();
        }
        catch (Exception ex)
        {
            // Raised inside a setter or before settings.json is saved, so nothing may escape.
            _logger.LogError(ex, "Could not record a change for settings sync.");
        }
    }

    // Writes to the outbox while sync is on for the document, also while signed out. False when it is off.
    private bool Record(
        SettingsSyncDocument document,
        Func<SettingsSyncStateFile, IReadOnlyList<SettingsSyncWrite>> writes
    ) =>
        _store.Locked(() =>
        {
            SettingsSyncStateFile state = _store.ReadState();
            if (!IsRecording(state, document.Name))
                return false;

            IReadOnlyList<SettingsSyncWrite> list = writes(state);
            if (list.Count == 0)
                return false;

            SettingsSyncOutboxFile outbox = _store.ReadOutbox();
            if (outbox.AccountId != state.AccountId)
            {
                outbox.AccountId = state.AccountId;
                outbox.Entries.Clear();
            }

            foreach (SettingsSyncWrite write in list)
            {
                // The last entry per document, key, slot and environment is kept; one for every environment replaces
                // them all.
                outbox.Entries.RemoveAll(entry =>
                    entry.Document == document.Name
                    && entry.Key == write.Key
                    && (
                        write.Slot == SettingsSyncSlot.Every
                        || (entry.Slot == write.Slot && entry.EnvironmentId == write.EnvironmentId)
                    )
                );
                outbox.Entries.Add(
                    new SettingsSyncOutboxEntry(
                        document.Name,
                        write.Key,
                        write.Slot,
                        write.Value?.DeepClone(),
                        write.Removed,
                        outbox.NextSequence++,
                        write.EnvironmentId
                    )
                );
            }

            _store.WriteOutbox(outbox);
            if (ReferenceEquals(document, _settings) && UpdateSplitKeys(state.SplitKeys, list))
                _store.WriteState(state);

            // What is here no longer is the revision this process applied, whatever becomes of the entries: another
            // process on the home can replace them and push a value the cloud already has, which changes no revision.
            ForgetAppliedRevisions(document.Name);
            return true;
        });

    // Keeps the split keys in step with the writes, so that the next edit of a key just split goes to the same slot.
    private static bool UpdateSplitKeys(List<string> splitKeys, IEnumerable<SettingsSyncWrite> writes)
    {
        bool changed = false;
        foreach (SettingsSyncWrite write in writes)
        {
            // A write for another environment splits the key there, not here.
            if (write.EnvironmentId is not null || !SettingsSyncScopes.IsShared(write.Key))
                continue;

            if (write is { Slot: SettingsSyncSlot.Environment, Removed: false })
            {
                if (!splitKeys.Contains(write.Key))
                {
                    splitKeys.Add(write.Key);
                    changed = true;
                }
            }
            else if (write.Slot is SettingsSyncSlot.Environment or SettingsSyncSlot.Every)
            {
                changed |= splitKeys.Remove(write.Key);
            }
        }

        return changed;
    }

    private void ScheduleDebouncedSync()
    {
        lock (_gate)
        {
            // The first edit opens the window and later ones join it, so a stream of edits cannot hold the push back.
            if (_disposed || _debounceTimer is not null)
                return;

            _debounceTimer = _time.CreateTimer(_ => OnDebounceElapsed(), null, DebounceDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnDebounceElapsed()
    {
        lock (_gate)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            if (_disposed)
                return;
        }

        Trigger(full: false);
    }

    private void Trigger(bool full, bool onThreadPool = false)
    {
        Task sync = QueueCycle(full, onThreadPool);
        lock (_gate)
            _triggeredSync = sync;
    }

    // Sync on, not stopped, and on for the document. The account need not be signed in.
    private static bool IsRecording(SettingsSyncStateFile state, string document) =>
        state is { Enabled: true, StopReason: null, AccountId: not null } && IsDocumentEnabled(state, document);

    private static bool IsDocumentEnabled(SettingsSyncStateFile state, string document) =>
        state.Documents.TryGetValue(document, out SettingsSyncDocumentState? documentState)
        && documentState is { Enabled: true, StopReason: null };

    private static SettingsSyncDocumentState DocumentState(SettingsSyncStateFile state, string document)
    {
        if (!state.Documents.TryGetValue(document, out SettingsSyncDocumentState? documentState))
            state.Documents[document] = documentState = new SettingsSyncDocumentState();

        return documentState;
    }

    // Sync off: nothing is recorded or pushed, and what this home knew of the cloud is forgotten. Nothing else here or in
    // the cloud is deleted. Callers hold the state lock.
    private void TurnOff(SettingsSyncOutboxFile outbox)
    {
        _store.WriteState(new SettingsSyncStateFile());
        // The sequence keeps counting, so a cycle still running elsewhere cannot take a new entry for one it sent.
        outbox.AccountId = null;
        outbox.Entries.Clear();
        _store.WriteOutbox(outbox);
        _store.DeleteDocuments();
        ForgetAppliedRevisions();
    }

    // Since the revision, what is here may have changed without the outbox knowing: sync was off, or off for the
    // document, or the account changed. A light cycle then syncs the document again. Every one when null.
    private void ForgetAppliedRevisions(string? document = null)
    {
        lock (_gate)
        {
            if (document is null)
                _appliedRevisions.Clear();
            else
                _appliedRevisions.Remove(document);
        }
    }

    private void SetSyncing(bool syncing)
    {
        lock (_gate)
            _syncing = syncing;

        PublishStatus();
    }

    private void PublishStatus()
    {
        SettingsSyncStateFile state;
        try
        {
            state = _store.Locked(_store.ReadState);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the settings sync state.");
            return;
        }

        SettingsSyncAccount? account = Volatile.Read(ref _account);
        bool syncing;
        lock (_gate)
        {
            if (_disposed)
                return;

            syncing = _syncing;
        }

        SettingsSyncStatus status = ComputeStatus(state, account, syncing);
        lock (_statusGate)
            _status.Value = status;
    }

    private SettingsSyncStatus ComputeStatus(SettingsSyncStateFile state, SettingsSyncAccount? account, bool syncing)
    {
        if (!state.Enabled)
            return SettingsSyncStatus.Off;

        string[] enabled =
        [
            .. _documents.Select(document => document.Name).Where(name => IsDocumentEnabled(state, name)),
        ];
        if (state.StopReason is { } reason)
            return new SettingsSyncStatus(
                SettingsSyncStatusKind.Stopped,
                state.LastSyncAt,
                StopReason: reason,
                EnabledDocuments: enabled
            );

        if (account is null || account.Id != state.AccountId)
            return new SettingsSyncStatus(
                SettingsSyncStatusKind.SignedOut,
                state.LastSyncAt,
                EnabledDocuments: enabled
            );

        if (syncing)
            return new SettingsSyncStatus(SettingsSyncStatusKind.Syncing, state.LastSyncAt, EnabledDocuments: enabled);

        if (state.LastError is { } error)
        {
            return new SettingsSyncStatus(
                SettingsSyncStatusKind.Error,
                state.LastSyncAt,
                error,
                state.LastErrorDocument,
                EnabledDocuments: enabled
            );
        }

        // A document sync turned off by itself, such as one that grew too large, until the user turns it on again.
        foreach (SettingsSyncDocument document in _documents)
        {
            if (
                state.Documents.TryGetValue(document.Name, out SettingsSyncDocumentState? documentState)
                && documentState.StopReason is { } stopped
            )
            {
                return new SettingsSyncStatus(
                    SettingsSyncStatusKind.Error,
                    state.LastSyncAt,
                    stopped,
                    document.Name,
                    EnabledDocuments: enabled
                );
            }
        }

        return new SettingsSyncStatus(SettingsSyncStatusKind.Idle, state.LastSyncAt, EnabledDocuments: enabled)
        {
            PartsLeftLocal = PartsLeftLocal(state),
        };
    }

    private async Task<T> OnUiThreadAsync<T>(Func<T> function)
    {
        T result = default!;
        await _runOnUiThread(() => result = function()).ConfigureAwait(false);
        return result;
    }

    private void RaiseUICultureChanged() =>
        UICultureChangedBySync?.Invoke(this, _configuration.ViewConfig.UICulture.Value);

    private SettingsSyncEnvironmentFile EnvironmentSnapshot()
    {
        lock (_gate)
        {
            return new SettingsSyncEnvironmentFile
            {
                Id = _environment.Id,
                MachineName = _environment.MachineName,
                MachineIdHash = _environment.MachineIdHash,
                Os = _environment.Os,
                HomePath = _environment.HomePath,
                Name = _environment.Name,
            };
        }
    }
}
