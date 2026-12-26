using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Logging;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services.SettingsSync;

// Editing another environment's settings from here (#5192), which the Settings dialog does while that environment is
// chosen in its scope selector. SettingsSyncService.EditEnvironment hands one out.
//
// The session owns a configuration that no file and no part of the app follows: a copy of this PC's sections with the
// environment's values over the synced settings. Settings pages built over it show and change that environment's
// settings, and nothing here changes. A change of it is recorded as a write to the environment's own value, which that
// environment takes at its next sync; for a Shared setting that splits the setting there. What a sync brings for the
// environment goes into the configuration without being recorded.
//
// Used on the UI thread only.
internal sealed class SettingsSyncEnvironmentEditSession : IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncEnvironmentEditSession>();
    private readonly SettingsSyncService _service;

    // Tells an edit of the configuration from what a sync, or a page that is being created, sets in it.
    private readonly SettingsSyncSettingsDocument _recorder;

    // The value the environment uses of each synced setting it has one for, with the edits not pushed yet.
    private Dictionary<string, JsonNode?> _values;
    private bool _ended;

    internal SettingsSyncEnvironmentEditSession(
        SettingsSyncService service,
        GlobalConfiguration source,
        string environmentId,
        Dictionary<string, JsonNode?> values
    )
    {
        _service = service;
        _values = values;
        EnvironmentId = environmentId;
        Configuration = Copy(source);
        _recorder = new SettingsSyncSettingsDocument(Configuration);
        _recorder.ApplyValues(values);
        _recorder.LocalChanged += OnLocalChanged;
    }

    // Raised once when the session can no longer write: the environment was removed, or sync was turned off for
    // settings. Not raised by Dispose.
    public event EventHandler? Ended;

    // Raised after a sync, or a write made through the session, changed what the environment's values are.
    public event EventHandler? Changed;

    public string EnvironmentId { get; }

    // What the settings pages are built over while the environment is chosen. It was never restored or saved, so it has
    // no file, and nothing of the app listens to it.
    public GlobalConfiguration Configuration { get; }

    public bool IsEnded => _ended;

    // Whether the environment has a value of the setting: its own, or else the default. It has none of a
    // per-environment setting it has not uploaded, such as one its build does not know.
    public bool HasValue(string key) => _values.ContainsKey(key);

    // The value the environment uses, which is what a setting that can only be set on its own PC shows.
    public bool TryGetValue(string key, out JsonNode? value) => _values.TryGetValue(key, out value);

    // Until the result is disposed, nothing that changes the configuration is recorded. A settings page writes while it
    // is created, loaded and closed: the first GPU of this PC's list for a name the list does not have, a number put
    // back into its range. None of that is the user's edit of the other environment.
    public IDisposable SuspendRecording() => _recorder.SuspendRecording();

    // Removes the environment's own value of a Shared setting, so that it uses the default again. The default as this
    // home knows it shows at once; the cycle pushes the change.
    public async Task UseDefaultAsync(string key, CancellationToken cancellationToken = default)
    {
        if (!SettingsSyncScopes.IsShared(key))
            throw new ArgumentException($"{key} is not a Shared setting.", nameof(key));

        if (
            _ended
            || !_service.TryRecordForEnvironment(
                EnvironmentId,
                [new SettingsSyncWrite(key, SettingsSyncSlot.Environment, null, Removed: true)]
            )
        )
        {
            End();
            throw new InvalidOperationException("Settings sync is off for settings, or the environment was removed.");
        }

        Refresh();
        await _service.SyncNowAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    // Reads the environment's values again and sets what differs in the configuration, without recording it. A setting
    // with an edit not pushed yet keeps the edit, which is read over the document.
    public void Refresh()
    {
        if (_ended)
            return;

        Dictionary<string, JsonNode?>? values;
        try
        {
            values = _service.ReadEnvironmentValues(EnvironmentId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not read another environment's settings again.");
            return;
        }

        if (values is null)
        {
            End();
            return;
        }

        _values = values;
        _recorder.ApplyValues(values);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => Stop();

    private void End()
    {
        if (Stop())
            Ended?.Invoke(this, EventArgs.Empty);
    }

    private bool Stop()
    {
        if (_ended)
            return false;

        _ended = true;
        _recorder.LocalChanged -= OnLocalChanged;
        _recorder.Dispose();
        _service.RemoveEditSession(this);
        return true;
    }

    // Raised inside a setter of the configuration, on the thread that set it.
    private void OnLocalChanged(SettingsSyncDocument document, IReadOnlyList<SettingsSyncLocalChange> changes)
    {
        if (_ended)
            return;

        var writes = new List<SettingsSyncWrite>();
        foreach (SettingsSyncLocalChange change in changes)
        {
            // The dialog shows such a setting as text, or not at all, so this is no edit of the user's.
            if (SettingsSyncScopes.IsOwnEnvironmentOnly(change.Key) || !_values.ContainsKey(change.Key))
            {
                _logger.LogDebug("A change of {Key} is not written for another environment.", change.Key);
                continue;
            }

            writes.Add(new SettingsSyncWrite(change.Key, SettingsSyncSlot.Environment, change.Value, change.Removed));
            _values[change.Key] = change.Value?.DeepClone();
        }

        if (writes.Count > 0 && !_service.TryRecordForEnvironment(EnvironmentId, writes))
            End();
    }

    // This PC's sections as they are now, in a configuration of their own. A section is read whole, such as ViewConfig,
    // which resets the theme and the window bounds when their keys are missing.
    private static GlobalConfiguration Copy(GlobalConfiguration source)
    {
        var copy = new GlobalConfiguration();
        foreach (
            ((string _, ConfigurationBase from), (string _, ConfigurationBase to)) in source.Sections.Zip(copy.Sections)
        )
        {
            CoreSerializer.PopulateFromJsonObject(to, to.GetType(), CoreSerializer.SerializeToJsonObject(from));
            to.TakeDeserializeFailures();
        }

        return copy;
    }
}
