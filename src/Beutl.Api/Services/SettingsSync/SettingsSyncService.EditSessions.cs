using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services.SettingsSync;

// Editing another environment's settings from here (#5192): the sessions the Settings dialog holds while another
// environment is chosen in its scope selector, and what they read and record.
internal sealed partial class SettingsSyncService
{
    private readonly List<SettingsSyncEnvironmentEditSession> _editSessions = [];

    // Starts editing another environment's settings. Null when sync is off for settings or this home does not list the
    // environment. Called on the UI thread, where the session then lives; its owner disposes it.
    public SettingsSyncEnvironmentEditSession? EditEnvironment(string environmentId)
    {
        if (environmentId == _environment.Id)
            throw new ArgumentException("This environment's settings are edited as they are.", nameof(environmentId));

        if (ReadEnvironmentValues(environmentId) is not { } values)
            return null;

        var session = new SettingsSyncEnvironmentEditSession(this, _configuration, environmentId, values);
        lock (_editSessions)
            _editSessions.Add(session);

        return session;
    }

    // The value another environment uses of each synced setting it has one for, as this home last synced them with the
    // edits not pushed yet over them. Null when sync is off for settings or this home does not list the environment.
    internal Dictionary<string, JsonNode?>? ReadEnvironmentValues(string environmentId) =>
        _store.Locked(() =>
        {
            SettingsSyncStateFile state = _store.ReadState();
            if (!IsRecording(state, SettingsSyncSettingsDocument.DocumentName) || !IsListed(environmentId))
                return null;

            SettingsSyncOutboxFile outbox = _store.ReadOutbox();
            IEnumerable<SettingsSyncOutboxEntry> pending = PendingOf(
                outbox,
                state.AccountId,
                SettingsSyncSettingsDocument.DocumentName
            );
            return SettingsSyncSettingsDocument.ReadEnvironment(
                _store.ReadDocument(SettingsSyncSettingsDocument.DocumentName)?.Content,
                pending,
                _environment.Id,
                environmentId
            );
        });

    // Records writes to another environment's own values. A setting that can only be set on its own PC is never
    // written. False when nothing can be written for the environment any more: sync is off for settings, or this home
    // no longer lists it.
    internal bool TryRecordForEnvironment(string environmentId, IReadOnlyList<SettingsSyncWrite> writes)
    {
        bool listed = false;
        bool recorded = Record(_settings, _ =>
        {
            // Under the state lock, with sync on for settings.
            listed = IsListed(environmentId);
            return listed
                ?
                [
                    .. writes
                        .Where(write =>
                            write.Slot == SettingsSyncSlot.Environment
                            && !SettingsSyncScopes.IsOwnEnvironmentOnly(write.Key)
                        )
                        .Select(write => write with { EnvironmentId = environmentId }),
                ]
                : [];
        });

        if (recorded)
            ScheduleDebouncedSync();

        return listed;
    }

    internal void RemoveEditSession(SettingsSyncEnvironmentEditSession session)
    {
        lock (_editSessions)
            _editSessions.Remove(session);
    }

    // Called on the UI thread once a cycle has applied the settings document here. What a session's listeners do with
    // the news must not fail the cycle.
    private void RefreshEditSessions()
    {
        SettingsSyncEnvironmentEditSession[] sessions;
        lock (_editSessions)
            sessions = [.. _editSessions];

        foreach (SettingsSyncEnvironmentEditSession session in sessions)
        {
            try
            {
                session.Refresh();
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Could not bring another environment's settings up to date in the Settings dialog."
                );
            }
        }
    }

    // The environments as this home last synced them, which a cycle has just done when it asks.
    private IReadOnlySet<string> ListedEnvironmentIds() =>
        GetEnvironments().Select(environment => environment.Id).ToHashSet(StringComparer.Ordinal);

    // The caller holds the state lock.
    private bool IsListed(string environmentId) =>
        _store.ReadDocument(SettingsSyncEnvironmentsDocument.DocumentName)?.Content is { } content
        && SettingsSyncEnvironmentsDocument.Contains(content, environmentId);
}
