using System.Text.Json.Nodes;

namespace Beutl.Api.Services.SettingsSync;

// What the Account settings page (#5088) and the Settings dialog (#5089) use.
internal sealed partial class SettingsSyncService
{
    // The account's documents in the cloud. Turning sync on asks for a choice only when the cloud has data.
    public async Task<SettingsSyncCloudSummary> GetCloudSummaryAsync(CancellationToken cancellationToken = default)
    {
        SettingsSyncAccount account = RequireAccount();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        return new SettingsSyncCloudSummary(await account.Server.ListAsync(linked.Token).ConfigureAwait(false));
    }

    // Turns sync on for the documents, every one when null, and registers this environment. A document the cloud does
    // not have yet is uploaded from here; one it has follows the choice. Either way this environment's PerEnvironment
    // values go up as its own and no other environment's own values change. Throws a SettingsSyncException when the
    // server cannot be reached or refuses, and leaves sync as it was.
    public async Task EnableAsync(
        SettingsSyncEnableChoice choice,
        IReadOnlyCollection<string>? documents = null,
        CancellationToken cancellationToken = default
    )
    {
        SettingsSyncAccount account = RequireAccount();
        SettingsSyncDocument[] selected = SelectDocuments(documents);
        await RunExclusiveAsync(
                async token =>
                {
                    SettingsSyncStateFile before = _store.Locked(_store.ReadState);
                    bool fresh = !before.Enabled || before.StopReason is not null || before.AccountId != account.Id;
                    SetSyncing(true);
                    try
                    {
                        await SyncEnvironmentsAsync(account, enabling: true, token).ConfigureAwait(false);
                        var context = new SettingsSyncMergeContext(_environment.Id, choice);
                        foreach (SettingsSyncDocument document in selected)
                            await SyncDocumentAsync(account, document, context, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        SetSyncing(false);
                    }

                    _store.Locked(() =>
                    {
                        SettingsSyncStateFile state = _store.ReadState();
                        SettingsSyncOutboxFile outbox = _store.ReadOutbox();
                        if (fresh)
                        {
                            // Turning sync on from off starts over: nothing recorded before belongs to this account's sync.
                            foreach (string name in state.Documents.Keys.ToArray())
                            {
                                if (
                                    name != SettingsSyncEnvironmentsDocument.DocumentName
                                    && Array.TrueForAll(selected, d => d.Name != name)
                                )
                                    state.Documents.Remove(name);
                            }

                            outbox.AccountId = account.Id;
                            outbox.Entries.Clear();
                        }
                        else
                        {
                            outbox.Entries.RemoveAll(entry => Array.Exists(selected, d => d.Name == entry.Document));
                        }

                        state.Enabled = true;
                        state.AccountId = account.Id;
                        state.EnvironmentId = _environment.Id;
                        state.StopReason = null;
                        state.LastError = null;
                        state.LastErrorDocument = null;
                        state.LastSyncAt = _time.GetUtcNow();
                        foreach (SettingsSyncDocument document in selected)
                        {
                            SettingsSyncDocumentState documentState = DocumentState(state, document.Name);
                            documentState.Enabled = true;
                            documentState.StopReason = null;
                        }

                        _store.WriteState(state);
                        _store.WriteOutbox(outbox);
                    });
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        PublishStatus();
        // Turning sync on is when a new environment first sees what the others have installed.
        await SuggestPackagesAsync(account, _lifetime.Token).ConfigureAwait(false);
    }

    // Turns sync off, or off for the documents. Nothing in the cloud or here is deleted; a document turned on again goes
    // through the turn-on choice.
    public async Task DisableAsync(
        IReadOnlyCollection<string>? documents = null,
        CancellationToken cancellationToken = default
    )
    {
        SettingsSyncDocument[]? selected = documents is null ? null : SelectDocuments(documents);
        await RunExclusiveAsync(
                _ =>
                {
                    _store.Locked(() =>
                    {
                        SettingsSyncOutboxFile outbox = _store.ReadOutbox();
                        if (selected is null)
                        {
                            TurnOff(outbox);
                            return;
                        }

                        SettingsSyncStateFile state = _store.ReadState();
                        foreach (SettingsSyncDocument document in selected)
                        {
                            SettingsSyncDocumentState documentState = DocumentState(state, document.Name);
                            documentState.Enabled = false;
                            documentState.StopReason = null;
                            outbox.Entries.RemoveAll(entry => entry.Document == document.Name);
                            ForgetAppliedRevisions(document.Name);
                        }

                        _store.WriteState(state);
                        _store.WriteOutbox(outbox);
                    });
                    return Task.CompletedTask;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        PublishStatus();
    }

    // Deletes every synced document of the account and turns sync off here. The other environments stop at their next
    // sync and keep their settings.
    public async Task DeleteCloudDataAsync(CancellationToken cancellationToken = default)
    {
        SettingsSyncAccount account = RequireAccount();
        await RunExclusiveAsync(
                async token =>
                {
                    await account.Server.DeleteAllAsync(token).ConfigureAwait(false);
                    _store.Locked(() => TurnOff(_store.ReadOutbox()));
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        PublishStatus();
    }

    // The environments as this home last synced them.
    public IReadOnlyList<SettingsSyncEnvironmentInfo> GetEnvironments() =>
        SettingsSyncEnvironmentsDocument.Read(
            _store.Locked(() => _store.ReadDocument(SettingsSyncEnvironmentsDocument.DocumentName))?.Content,
            _environment.Id
        );

    // The rename box of the Account settings page stops at the same length (SettingsSyncSection.axaml).
    public const int MaxEnvironmentNameLength = 80;

    // Whether RenameEnvironmentAsync takes the name: trimmed, it has 1 to MaxEnvironmentNameLength characters and no
    // control character. A caller that has to answer a bad name itself, as the rename box does, asks here first.
    public static bool IsValidEnvironmentName(string name)
    {
        string trimmed = name.Trim();
        return trimmed.Length is > 0 and <= MaxEnvironmentNameLength && !trimmed.Any(char.IsControl);
    }

    // Renames this environment here, and in the cloud with the cycle it starts.
    public async Task RenameEnvironmentAsync(string name, CancellationToken cancellationToken = default)
    {
        string trimmed = name.Trim();
        if (!IsValidEnvironmentName(trimmed))
        {
            throw new ArgumentException(
                $"An environment name has 1 to {MaxEnvironmentNameLength} characters and no control characters.",
                nameof(name)
            );
        }

        SettingsSyncEnvironmentFile renamed = EnvironmentSnapshot();
        renamed.Name = trimmed;
        _store.Locked(() => _store.WriteEnvironment(renamed));
        lock (_gate)
            _environment.Name = trimmed;

        await SyncNowAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    // Removes another environment and its own values from the cloud. That environment stops at its next sync and asks to
    // be turned on again.
    public async Task RemoveEnvironmentAsync(string environmentId, CancellationToken cancellationToken = default)
    {
        if (environmentId == _environment.Id)
            throw new ArgumentException(
                "An environment cannot remove itself; turn sync off instead.",
                nameof(environmentId)
            );

        SettingsSyncAccount account = RequireAccount();
        await RunExclusiveAsync(
                async token =>
                {
                    await UpdateRemoteAsync(
                            account,
                            SettingsSyncEnvironmentsDocument.DocumentName,
                            content => SettingsSyncEnvironmentsDocument.Remove(content, environmentId),
                            token
                        )
                        .ConfigureAwait(false);
                    // Every document that keeps the environments' own values: the settings, and those of the extensions (#5194).
                    foreach (SettingsSyncScopedDocument document in _documents.OfType<SettingsSyncScopedDocument>())
                    {
                        await UpdateRemoteAsync(
                                account,
                                document.Name,
                                content => SettingsSyncScopedDocument.RemoveEnvironment(content, environmentId),
                                token
                            )
                            .ConfigureAwait(false);
                    }
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        PublishStatus();
    }

    // A synced key's default and each environment's own value, as this home last synced them with the edits not pushed
    // yet over them. Null for a key that is not synced.
    public SettingsSyncKeyValues? GetKeyValues(string key) => GetKeyValues([key]).GetValueOrDefault(key);

    // The same for several keys, from one read of the home's files under one state lock: the Settings dialog refreshes
    // the rows of a page together, on the UI thread (#5166). A key that is not synced is left out.
    public IReadOnlyDictionary<string, SettingsSyncKeyValues> GetKeyValues(IReadOnlyCollection<string> keys)
    {
        (SettingsSyncCachedDocument? cached, SettingsSyncOutboxEntry[] pending) = _store.Locked(() =>
        {
            SettingsSyncStateFile state = _store.ReadState();
            SettingsSyncOutboxFile outbox = _store.ReadOutbox();
            return (
                _store.ReadDocument(SettingsSyncSettingsDocument.DocumentName),
                PendingOf(outbox, state.AccountId, SettingsSyncSettingsDocument.DocumentName).ToArray()
            );
        });

        return SettingsSyncSettingsDocument.ReadKeys(cached?.Content, pending, keys, _environment.Id);
    }

    // Gives this environment its own value of a Shared key: the value it uses now.
    public async Task SplitForThisEnvironmentAsync(string key, CancellationToken cancellationToken = default)
    {
        RequireSharedKey(key);
        JsonNode? value = await OnUiThreadAsync(() =>
                _settings.TryGetLocalValue(key, out JsonNode? current)
                    ? current
                    : throw new ArgumentException($"{key} is not a synced setting.", nameof(key))
            )
            .ConfigureAwait(false);
        RecordSettingsWrite(new SettingsSyncWrite(key, SettingsSyncSlot.Environment, value));
        await SyncNowAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    // Removes this environment's own value of a Shared key, so that it uses the default again. The default as this home
    // knows it applies at once; the cycle confirms it.
    public async Task UseDefaultAsync(string key, CancellationToken cancellationToken = default)
    {
        RequireSharedKey(key);
        RecordSettingsWrite(new SettingsSyncWrite(key, SettingsSyncSlot.Environment, null, Removed: true));
        if (GetKeyValues(key) is { HasDefault: true } values)
            await ApplyLocallyAsync(key, values.Default).ConfigureAwait(false);

        await SyncNowAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    // Sets a Shared key's default and removes every environment's own value, so that every environment uses the value.
    public async Task SetEveryEnvironmentAsync(
        string key,
        JsonNode? value,
        CancellationToken cancellationToken = default
    )
    {
        RequireSharedKey(key);
        RecordSettingsWrite(new SettingsSyncWrite(key, SettingsSyncSlot.Every, value));
        await ApplyLocallyAsync(key, value).ConfigureAwait(false);
        await SyncNowAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task ApplyLocallyAsync(string key, JsonNode? value) =>
        _runOnUiThread(() =>
        {
            SettingsSyncApplyResult result = _settings.ApplyValues(new Dictionary<string, JsonNode?> { [key] = value });
            if (result.AppliedKeys.Contains(SettingsSyncSettingsDocument.UICultureKey))
                RaiseUICultureChanged();
        });

    private void RecordSettingsWrite(SettingsSyncWrite write)
    {
        if (!Record(_settings, _ => [write]))
            throw new InvalidOperationException("Settings sync is off for settings.");

        ScheduleDebouncedSync();
    }

    private static void RequireSharedKey(string key)
    {
        if (!SettingsSyncScopes.IsShared(key))
            throw new ArgumentException($"{key} is not a Shared setting.", nameof(key));
    }

    private SettingsSyncAccount RequireAccount() =>
        Volatile.Read(ref _account) ?? throw new SettingsSyncException(SettingsSyncErrorKind.SignedOut);

    // The documents by name, in the order a cycle syncs them.
    private SettingsSyncDocument[] SelectDocuments(IReadOnlyCollection<string>? names)
    {
        if (names is null)
            return _documents;

        foreach (string name in names)
        {
            if (Array.TrueForAll(_documents, document => document.Name != name))
                throw new ArgumentException($"Settings sync has no document named {name}.", nameof(names));
        }

        return [.. _documents.Where(document => names.Contains(document.Name))];
    }

    // Runs an operation between this process's cycles and under sync.lock.
    private async Task RunExclusiveAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _cycleGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            using FileStream syncLock = await _store.AcquireSyncLockAsync(linked.Token).ConfigureAwait(false);
            await operation(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            _cycleGate.Release();
        }
    }

    // Changes a document in the cloud, retrying on a conflict, when it exists and the change changes it.
    private async Task UpdateRemoteAsync(
        SettingsSyncAccount account,
        string name,
        Func<JsonObject, bool> change,
        CancellationToken cancellationToken
    )
    {
        if (
            await ReadModifyWriteAsync(
                    account,
                    name,
                    remote =>
                    {
                        var copy = (JsonObject?)remote?.Content.DeepClone();
                        return ValueTask.FromResult(copy is not null && change(copy) ? copy : null);
                    },
                    cancellationToken
                )
                .ConfigureAwait(false)
            is not var (content, revision)
        )
        {
            return;
        }

        _store.Locked(() =>
        {
            SettingsSyncStateFile state = _store.ReadState();
            if (!state.Enabled || state.AccountId != account.Id)
                return;

            _store.WriteDocument(name, revision, content);
            DocumentState(state, name).Revision = revision;
            _store.WriteState(state);
        });
    }
}

internal sealed record SettingsSyncCloudSummary(IReadOnlyList<SettingsSyncDocumentInfo> Documents)
{
    public bool HasData => Documents.Count > 0;

    public bool Contains(string document) => Documents.Any(info => info.Name == document);
}
