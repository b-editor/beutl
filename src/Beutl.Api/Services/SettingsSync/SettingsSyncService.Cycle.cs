using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services.SettingsSync;

internal sealed partial class SettingsSyncService
{
    // A full cycle reads every enabled document. A light one asks for the list first and reads only the documents the
    // skip rule does not cover (IsAppliedRevision), so it costs one request when nothing changed.
    private async Task RunCycleAsync(bool full, CancellationToken cancellationToken)
    {
        // One account for the whole cycle: every request is bound to it, so a sign-in to another account midway fails the
        // cycle instead of pushing this account's outbox into the other one's documents.
        SettingsSyncAccount? account = Volatile.Read(ref _account);
        // Checked before sync.lock too, so that a home where sync is off never waits for another process.
        if (!CanSync(_store.Locked(_store.ReadState), account))
        {
            OnCannotSync();
            return;
        }

        using FileStream syncLock = await _store.AcquireSyncLockAsync(cancellationToken).ConfigureAwait(false);
        SettingsSyncStateFile state = _store.Locked(_store.ReadState);
        if (!CanSync(state, account))
        {
            OnCannotSync();
            return;
        }

        SettingsSyncException? failure = null;
        SettingsSyncStopReason? stop = null;
        SetSyncing(true);
        try
        {
            Dictionary<string, long>? listed = full
                ? null
                : await ListRevisionsAsync(account, cancellationToken).ConfigureAwait(false);
            if (listed is null || !CanSkipEnvironments(listed))
                await SyncEnvironmentsAsync(account, enabling: false, cancellationToken).ConfigureAwait(false);

            var context = new SettingsSyncMergeContext(_environment.Id) { Environments = ListedEnvironmentIds() };
            foreach (SettingsSyncDocument document in _documents)
            {
                if (!IsDocumentEnabled(state, document.Name))
                {
                    // Off, perhaps turned off by another process on the home: an edit of it is not recorded.
                    ForgetAppliedRevisions(document.Name);
                    continue;
                }

                if (
                    listed is not null
                    && IsAppliedRevision(document.Name, listed)
                    && ReadPending(document.Name, account.Id).Count == 0
                    && !HasUnrecordedChanges(document)
                )
                {
                    continue;
                }

                try
                {
                    await SyncDocumentAsync(account, document, context, cancellationToken).ConfigureAwait(false);
                }
                catch (SettingsSyncException ex)
                    when (ex.Kind is SettingsSyncErrorKind.TooLarge or SettingsSyncErrorKind.DocumentLimitReached)
                {
                    // That document stops with the reason; the others go on.
                    StopDocument(document.Name, ex.Kind);
                }
                catch (SettingsSyncException ex) when (ex.Kind == SettingsSyncErrorKind.UnsupportedSchema)
                {
                    failure ??= ex;
                }
            }
        }
        catch (SettingsSyncStoppedException ex)
        {
            stop = ex.Reason;
        }
        catch (SettingsSyncException ex)
        {
            failure = ex;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "A settings sync cycle failed.");
            failure = new SettingsSyncException(SettingsSyncErrorKind.Unknown, null, ex);
        }
        finally
        {
            SetSyncing(false);
        }

        if (failure is not null)
            _logger.LogWarning(failure, "A settings sync cycle did not finish.");
        if (stop is { } reason)
            _logger.LogWarning("Settings sync stopped ({Reason}); nothing here was deleted.", reason);

        _store.Locked(() =>
        {
            SettingsSyncStateFile latest = _store.ReadState();
            // Turned off, or bound to another account, while the cycle ran.
            if (!latest.Enabled || latest.AccountId != account.Id)
                return;

            if (stop is not null)
            {
                latest.StopReason = stop;
            }
            else if (failure is null)
            {
                latest.LastSyncAt = _time.GetUtcNow();
                latest.LastError = null;
                latest.LastErrorDocument = null;
            }
            else
            {
                latest.LastError = failure.Kind;
                latest.LastErrorDocument = failure.Document;
            }

            _store.WriteState(latest);
        });
        PublishStatus();
    }

    // Sync cannot run: it is off or stopped, perhaps by another process on the home, or signed out. While it is off or
    // stopped an edit here is not recorded, so a revision applied before no longer tells what is here.
    private void OnCannotSync()
    {
        ForgetAppliedRevisions();
        PublishStatus();
    }

    private static async Task<Dictionary<string, long>> ListRevisionsAsync(
        SettingsSyncAccount account,
        CancellationToken cancellationToken
    )
    {
        var revisions = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (
            SettingsSyncDocumentInfo info in await account.Server.ListAsync(cancellationToken).ConfigureAwait(false)
        )
            revisions[info.Name] = info.Revision;

        return revisions;
    }

    // The skip rule of a light cycle: the document's listed revision is the one this process last applied. A document
    // the list does not have counts as changed, so that its read decides whether it is gone, as in a full cycle: the
    // list alone never stops sync.
    private bool IsAppliedRevision(string document, Dictionary<string, long> listed)
    {
        if (!listed.TryGetValue(document, out long revision))
            return false;

        lock (_gate)
            return _appliedRevisions.TryGetValue(document, out long applied) && applied == revision;
    }

    // Not for an account that signed out or was replaced while the cycle ran: its revisions have been forgotten. Nor
    // for a document that got values after the cycle captured it (localSources, #5194): they are not in what it wrote.
    private void MarkApplied(SettingsSyncAccount account, string document, long revision, int? localSources = null)
    {
        lock (_gate)
        {
            if (
                Volatile.Read(ref _account)?.Id == account.Id
                && (localSources is null || localSources == _localSources.GetValueOrDefault(document))
            )
            {
                _appliedRevisions[document] = revision;
            }
        }
    }

    // Whether a light cycle can leave "environments" alone: its listed revision is the one this process wrote to the
    // cache, so the cache holds the cloud's content, and SyncEnvironmentsAsync would write nothing over that content. It
    // would when this process still owes its lastSyncAt (once, then hourly), a rename has not reached the cloud, or the
    // packages installed here are not the ones the entry lists (#5195).
    // Another environment that removes this one changes the revision, so the document is then read and sync stops.
    private bool CanSkipEnvironments(Dictionary<string, long> listed)
    {
        const string Name = SettingsSyncEnvironmentsDocument.DocumentName;
        if (!IsAppliedRevision(Name, listed))
            return false;

        SettingsSyncCachedDocument? cached = _store.Locked(() => _store.ReadDocument(Name));
        if (cached is null || cached.Revision != listed[Name])
            return false;

        ReloadEnvironmentName();
        JsonObject content = SettingsSyncDocument.CopyOrCreate(cached.Content);
        SettingsSyncEnvironmentsDocument.Upsert(
            content,
            EnvironmentSnapshot(),
            _clientVersion,
            _time.GetUtcNow(),
            touch: !_environmentTouched,
            InstalledPackages()
        );
        return SettingsSyncJson.DeepEquals(content, cached.Content);
    }

    // Registers this environment or updates its entry. A regular cycle stops when the document is gone, or when it no
    // longer lists this environment although this home registered it: another environment deleted the synced data or
    // removed this one, and refilling the cloud from here would undo that.
    private async Task SyncEnvironmentsAsync(
        SettingsSyncAccount account,
        bool enabling,
        CancellationToken cancellationToken
    )
    {
        const string Name = SettingsSyncEnvironmentsDocument.DocumentName;
        ReloadEnvironmentName();
        // Every attempt sets it, so the id kept below is the last attempt's, as the content is.
        string environmentId = "";
        (JsonObject content, long revision) = (
            await ReadModifyWriteAsync(
                    account,
                    Name,
                    remote =>
                    {
                        if (remote is null && !enabling)
                            throw new SettingsSyncStoppedException(SettingsSyncStopReason.CloudDataDeleted);

                        SettingsSyncEnvironmentFile environment = EnvironmentSnapshot();
                        environmentId = environment.Id;
                        // A copied home has a new id, which this home has not registered: it registers instead of stopping.
                        bool registered = _store.Locked(_store.ReadState).EnvironmentId == environment.Id;
                        if (
                            !enabling
                            && registered
                            && !SettingsSyncEnvironmentsDocument.Contains(remote!.Content, environment.Id)
                        )
                            throw new SettingsSyncStoppedException(SettingsSyncStopReason.EnvironmentRemoved);

                        JsonObject updated = SettingsSyncDocument.CopyOrCreate(remote?.Content);
                        SettingsSyncEnvironmentsDocument.Upsert(
                            updated,
                            environment,
                            _clientVersion,
                            _time.GetUtcNow(),
                            touch: !_environmentTouched,
                            InstalledPackages()
                        );
                        return ValueTask.FromResult<JsonObject?>(updated);
                    },
                    cancellationToken
                )
                .ConfigureAwait(false)
        )!.Value;

        _environmentTouched = true;
        _store.Locked(() =>
        {
            _store.WriteDocument(Name, revision, content);
            SettingsSyncStateFile state = _store.ReadState();
            DocumentState(state, Name).Revision = revision;
            if (!enabling)
                state.EnvironmentId = environmentId;
            _store.WriteState(state);
        });
        MarkApplied(account, Name, revision);
        OnEnvironmentsRead();
    }

    // Another process on this home may have renamed the environment since this one read environment.json. The name is
    // taken from the file again, so that this process does not write the old one back to the cloud.
    private void ReloadEnvironmentName()
    {
        SettingsSyncEnvironmentFile? stored = _store.Locked(_store.ReadEnvironment);
        if (stored is null || stored.Id != _environment.Id || string.IsNullOrWhiteSpace(stored.Name))
            return;

        lock (_gate)
            _environment.Name = stored.Name;
    }

    // Reads the document, writes the outbox over it, uploads it when that changed it and applies it here. Turning a
    // document on (the context's choice) is the only way it is created.
    private async Task SyncDocumentAsync(
        SettingsSyncAccount account,
        SettingsSyncDocument document,
        SettingsSyncMergeContext context,
        CancellationToken cancellationToken
    )
    {
        // One that keeps parts beside its own document syncs itself (SettingsSyncService.Composite.cs).
        if (document is SettingsSyncCompositeDocument composite)
        {
            await SyncCompositeAsync(account, composite, context, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Every attempt sets them, so Commit and MarkApplied get the last attempt's, as the merged content is.
        int localSources = 0;
        IReadOnlyList<SettingsSyncOutboxEntry> pending = [];
        (JsonObject merged, long revision) = (
            await ReadModifyWriteAsync(
                    account,
                    document.Name,
                    async remote =>
                    {
                        // Gone in a regular cycle: deleted from another environment. Refilling it from here would bring back what
                        // was deleted, and an empty keymap would reset every shortcut here.
                        if (remote is null && !context.IsEnabling)
                            throw new SettingsSyncStoppedException(SettingsSyncStopReason.CloudDataDeleted);

                        localSources = LocalSourcesOf(document.Name);
                        JsonObject local = await OnUiThreadAsync(document.CaptureLocal).ConfigureAwait(false);
                        EnsureStillSignedIn(account, document.Name);
                        pending = context.IsEnabling ? [] : ReadPending(document.Name, account.Id);
                        return document.Merge(remote?.Content, local, pending, context);
                    },
                    cancellationToken
                )
                .ConfigureAwait(false)
        )!.Value;

        Commit(account, document, merged, revision, pending, context);
        await _runOnUiThread(() =>
            {
                EnsureStillSignedIn(account, document.Name);
                // Read here, on the thread edits are made on: an edit made since the commit is in the outbox by now.
                IReadOnlySet<string> keep = PendingKeys(document.Name, account.Id, context);
                SettingsSyncApplyResult result = document.Apply(merged, context, keep);
                if (
                    result.AppliedKeys.Contains(SettingsSyncSettingsDocument.UICultureKey)
                    && ReferenceEquals(document, _settings)
                )
                {
                    RaiseUICultureChanged();
                }

                // What the Settings dialog shows of another environment follows the document too.
                if (ReferenceEquals(document, _settings))
                    RefreshEditSessions();
            })
            .ConfigureAwait(false);
        // Only now: a cycle that failed before the apply must read the document again.
        MarkApplied(account, document.Name, revision, localSources);
    }

    // Reads a document, has build make the content to write from what was read, which is null when the cloud does not
    // have the document, and writes that content unless the cloud already holds it. A write that conflicts with another
    // environment's starts over from the read, so build runs once per attempt, and what is returned is the last
    // attempt's content with the revision the cloud has it at. Null when build returned null: nothing was written.
    private static async Task<(JsonObject Content, long Revision)?> ReadModifyWriteAsync(
        SettingsSyncAccount account,
        string name,
        Func<SettingsSyncRemoteDocument?, ValueTask<JsonObject?>> build,
        CancellationToken cancellationToken
    )
    {
        for (int attempt = 0; ; attempt++)
        {
            SettingsSyncRemoteDocument? remote = await account
                .Server.GetAsync(name, cancellationToken)
                .ConfigureAwait(false);
            if (remote is not null && !SettingsSyncDocument.IsSupported(remote.Content))
                throw new SettingsSyncException(SettingsSyncErrorKind.UnsupportedSchema, name);

            JsonObject? content = await build(remote).ConfigureAwait(false);
            if (content is null)
                return null;

            long revision = remote?.Revision ?? 0;
            if (remote is null || !SettingsSyncJson.DeepEquals(content, remote.Content))
            {
                try
                {
                    revision = await account
                        .Server.PutAsync(name, remote?.Revision, content, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (SettingsSyncException ex)
                    when (ex.Kind == SettingsSyncErrorKind.Conflict && attempt < MaxConflictRetries)
                {
                    continue;
                }
            }

            return (content, revision);
        }
    }

    // Every request is bound to the cycle's account, but a document that needs no write makes none after its read. A
    // read that returns after that account signed out, or another one signed in, must then not be captured against and
    // applied to what is here: a document such as the prompt library is the signed-in account's.
    private void EnsureStillSignedIn(SettingsSyncAccount account, string document)
    {
        if (Volatile.Read(ref _account)?.Id != account.Id)
            throw new SettingsSyncException(SettingsSyncErrorKind.SignedOut, document);
    }

    private static bool CanSync(SettingsSyncStateFile state, [NotNullWhen(true)] SettingsSyncAccount? account) =>
        state is { Enabled: true, StopReason: null } && account is not null && account.Id == state.AccountId;

    private IReadOnlyList<SettingsSyncOutboxEntry> ReadPending(string document, string accountId) =>
        _store.Locked(() => PendingOf(_store.ReadOutbox(), accountId, document).ToArray());

    // The outbox entries of a document, or none when the outbox is another account's.
    private static IEnumerable<SettingsSyncOutboxEntry> PendingOf(
        SettingsSyncOutboxFile outbox,
        string? accountId,
        string document
    ) => outbox.AccountId == accountId ? outbox.Entries.Where(entry => entry.Document == document) : [];

    // The keys the outbox has entries for, which an apply leaves as they are here until they go up. An entry for
    // another environment changes nothing here, so its key is not one of them. None while a document is turned on: it
    // settles by the choice, and EnableAsync drops what the outbox held for it.
    private IReadOnlySet<string> PendingKeys(string document, string accountId, SettingsSyncMergeContext context) =>
        context.IsEnabling
            ? new HashSet<string>(StringComparer.Ordinal)
            : ReadPending(document, accountId)
                .Where(entry => entry.EnvironmentId is null)
                .Select(entry => entry.Key)
                .ToHashSet(StringComparer.Ordinal);

    // The server has the merged content: drops the outbox entries it carries and keeps what this home now knows of it.
    private void Commit(
        SettingsSyncAccount account,
        SettingsSyncDocument document,
        JsonObject merged,
        long revision,
        IReadOnlyList<SettingsSyncOutboxEntry> sent,
        SettingsSyncMergeContext context
    ) =>
        _store.Locked(() =>
        {
            // Under the lock: another account signing in turns sync off under it too, after it became the one signed
            // in, so nothing of this account's document is written once that has begun.
            EnsureStillSignedIn(account, document.Name);
            SettingsSyncOutboxFile outbox = _store.ReadOutbox();
            HashSet<long> sequences = [.. sent.Select(entry => entry.Sequence)];
            // An entry replaced while the push was in flight has a new sequence, so it stays.
            if (
                outbox.Entries.RemoveAll(entry => entry.Document == document.Name && sequences.Contains(entry.Sequence))
                > 0
            )
                _store.WriteOutbox(outbox);

            // Turning a document on settles it by the choice, and EnableAsync drops what the outbox held for it: entries
            // left from before, such as from a sync that stopped, must not keep keys from taking the cloud's values.
            SettingsSyncOutboxEntry[] remaining = context.IsEnabling
                ? []
                : [.. outbox.Entries.Where(entry => entry.Document == document.Name)];
            _store.WriteDocument(document.Name, revision, merged);
            SettingsSyncStateFile state = _store.ReadState();
            DocumentState(state, document.Name).Revision = revision;
            if (ReferenceEquals(document, _settings))
            {
                List<string> splitKeys = [.. SettingsSyncSettingsDocument.SplitKeysOf(merged, context.EnvironmentId)];
                UpdateSplitKeys(
                    splitKeys,
                    remaining.Select(entry => new SettingsSyncWrite(
                        entry.Key,
                        entry.Slot,
                        entry.Value,
                        entry.Removed,
                        entry.EnvironmentId
                    ))
                );
                state.SplitKeys = splitKeys;
            }

            _store.WriteState(state);
        });

    private void StopDocument(string document, SettingsSyncErrorKind reason)
    {
        _logger.LogWarning("Settings sync turned {Document} off: {Reason}.", document, reason);
        ForgetAppliedRevisions(document);
        _store.Locked(() =>
        {
            SettingsSyncStateFile state = _store.ReadState();
            SettingsSyncDocumentState documentState = DocumentState(state, document);
            documentState.Enabled = false;
            documentState.StopReason = reason;
            _store.WriteState(state);

            // Turning it on again goes through the turn-on choice, which does not need them.
            SettingsSyncOutboxFile outbox = _store.ReadOutbox();
            if (outbox.Entries.RemoveAll(entry => entry.Document == document) > 0)
                _store.WriteOutbox(outbox);
        });
    }

    private sealed class SettingsSyncStoppedException(SettingsSyncStopReason reason)
        : Exception($"Settings sync stopped: {reason}.")
    {
        public SettingsSyncStopReason Reason { get; } = reason;
    }
}
