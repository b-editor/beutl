using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services.SettingsSync;

// Values that come to be here while Beutl runs (#5194): a document says so with LocalSourceAdded, as the extension
// settings document does when an extension with synced settings loads.
internal sealed partial class SettingsSyncService
{
    // How many times each document said so. A cycle marks a document's revision applied only when the count is the one
    // from before it captured the document: values that came later are not in what it wrote. Guarded by _gate.
    private readonly Dictionary<string, int> _localSources = new(StringComparer.Ordinal);

    // The work the documents' news started, one after the other. Guarded by _gate.
    private Task _localSourceApply = Task.CompletedTask;

    // What the last LocalSourceAdded started, for tests that load an extension and look at what it got.
    internal Task LastLocalSourceApply
    {
        get
        {
            lock (_gate)
                return _localSourceApply;
        }
    }

    private int LocalSourcesOf(string document)
    {
        lock (_gate)
            return _localSources.GetValueOrDefault(document);
    }

    // Raised while an extension loads, perhaps on the UI thread and under the registry's lock, so the home's files and
    // the UI thread are left to the thread pool.
    private void OnLocalSourceAdded(SettingsSyncDocument document)
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            // Here and not in the work below, which may run after a cycle that captured the document without the new
            // values has marked its revision applied. A light cycle then left the document alone, and the cloud
            // without them.
            _localSources[document.Name] = _localSources.GetValueOrDefault(document.Name) + 1;
            _appliedRevisions.Remove(document.Name);
            _localSourceApply = _localSourceApply
                .ContinueWith(
                    _ => ApplyLastSyncedAsync(document),
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default
                )
                .Unwrap();
        }
    }

    // The new values take what this home last synced, as an apply gives it, without a request. The cycle this schedules
    // reads the document whatever its revision (OnLocalSourceAdded), which also completes the cloud from the new
    // values: what the cloud lacks of them goes up from the merge, not from the outbox. That cycle also puts right what
    // a cycle running right now writes to the home after this read.
    private async Task ApplyLastSyncedAsync(SettingsSyncDocument document)
    {
        try
        {
            // Off for the document: nothing here follows the cloud, and turning it on settles every value by the choice.
            if (
                _lifetime.IsCancellationRequested
                || !_store.Locked(() => IsRecording(_store.ReadState(), document.Name))
            )
                return;

            await _runOnUiThread(() =>
                {
                    // Read here, on the thread edits are made on: an edit made so far is in the outbox by now, and is kept.
                    if (ReadLastSynced(document.Name) is { } last)
                        document.Apply(last.Content, new SettingsSyncMergeContext(_environment.Id), last.Keep);
                })
                .ConfigureAwait(false);
            ScheduleDebouncedSync();
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Could not bring {Document} up to date with what this home last synced.",
                document.Name
            );
        }
    }

    // The document as this home last read or wrote it, and the keys the outbox has edits of this environment for. Null
    // when a cycle could not sync it now either: sync is off for it or stopped, its account is not the one signed in, or
    // this build cannot read what the home keeps.
    private (JsonObject Content, IReadOnlySet<string> Keep)? ReadLastSynced(string document)
    {
        SettingsSyncAccount? account = Volatile.Read(ref _account);
        return _store.Locked<(JsonObject, IReadOnlySet<string>)?>(() =>
        {
            SettingsSyncStateFile state = _store.ReadState();
            if (
                !CanSync(state, account)
                || !IsDocumentEnabled(state, document)
                || _store.ReadDocument(document) is not { } cached
                || !SettingsSyncDocument.IsSupported(cached.Content)
            )
            {
                return null;
            }

            SettingsSyncOutboxFile outbox = _store.ReadOutbox();
            HashSet<string> keep =
            [
                .. PendingOf(outbox, state.AccountId, document)
                    .Where(entry => entry.EnvironmentId is null)
                    .Select(entry => entry.Key),
            ];
            return (cached.Content, keep);
        });
    }
}
