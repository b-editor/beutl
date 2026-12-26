using System.Collections.Frozen;
using System.Collections.Specialized;
using Beutl.Collections;
using Beutl.Configuration;
using Beutl.Extensibility;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services.SettingsSync;

// The "extension-settings" document (#5194): the settings of the loaded extensions that declare a scope with
// [SyncScope], each with a default and the environments' own values, as "settings" keeps those of settings.json
// (SettingsSyncScopedDocument).
//
// A key is "<extension type's full name>.<setting>": the name extensionsSettings.json keeps the extension's settings
// under, then the setting's own. A setting without a [SyncScope] is not synced, so an extension that declares none keeps
// its settings to this home.
//
// The sections are the settings objects of the extensions that are loaded now, and they come and go with them. The keys
// of an extension that is not loaded here stay in the document as they are. One that loads later takes the values this
// home last synced: the service applies them when the document says that settings appeared (LocalSourceAdded).
internal sealed class SettingsSyncExtensionSettingsDocument : SettingsSyncScopedDocument
{
    public const string DocumentName = "extension-settings";

    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncExtensionSettingsDocument>();
    private readonly PackageManager _packages;
    private readonly ICoreReadOnlyList<Extension> _extensions;
    private readonly ExtensionRules _rules;
    private readonly object _gate = new();

    // What the loaded extensions sync. Replaced as a whole when an extension comes or goes, never changed, so a cycle
    // on another thread walks the one it took. Nothing of an extension is kept once it has gone, by type or otherwise:
    // its assembly must be free to unload.
    private volatile State _state = State.Empty;
    private bool _disposed;

    public SettingsSyncExtensionSettingsDocument(PackageManager packages)
    {
        _packages = packages;
        _extensions = packages.ExtensionRegistry.AllExtensions;
        _rules = new ExtensionRules(this);
        // Before the first look at the list, so that an extension loading meanwhile is not missed. One that is there
        // from the start is no news: every document is read by the first cycle.
        _extensions.CollectionChanged += OnExtensionsChanged;
        Reconcile();
    }

    public override string Name => DocumentName;

    protected override IReadOnlyList<Section> Sections => _state.Sections;

    protected override SettingsSyncKeyRules Rules => _rules;

    // The Settings dialog's selector does not reach an extension's settings page, and a Shared setting cannot be split
    // from the UI yet (#5194). So an edit of one is every environment's, whatever the selector says: it writes the
    // default and removes every environment's own value. An environment can have got one elsewhere, such as while the
    // setting was PerEnvironment in an earlier version of the extension, and it would hide the edit from that
    // environment, where nothing shows that it has a value of its own.
    public override IEnumerable<SettingsSyncWrite> ToWrites(
        SettingsSyncLocalChange change,
        SettingsSyncEditScope scope,
        IReadOnlySet<string> splitKeys
    )
    {
        if (
            !change.Removed
            && _rules.IsSynced(change.Key, out SettingSyncScope keyScope)
            && keyScope == SettingSyncScope.Shared
        )
        {
            return [new SettingsSyncWrite(change.Key, SettingsSyncSlot.Every, change.Value)];
        }

        return base.ToWrites(change, SettingsSyncEditScope.AllEnvironments, splitKeys);
    }

    public override void Dispose()
    {
        _extensions.CollectionChanged -= OnExtensionsChanged;
        State state;
        lock (_gate)
        {
            _disposed = true;
            state = _state;
            _state = State.Empty;
        }

        foreach (Entry entry in state.Entries)
            Leave(entry);
    }

    // An apply set the settings object without the extension's saying so for every setting: a settings class need not
    // raise its change for each of them, and that change is what saves the settings otherwise.
    protected override void OnApplied(Section section)
    {
        Entry? entry = Array.Find(_state.Entries, entry => entry.Section == section);
        if (entry is null)
            return;

        try
        {
            _packages.SaveExtensionSettings(entry.Extension);
        }
        catch (Exception ex)
        {
            // The values are set here, and the next startup's sync sets them again over what the file kept.
            _logger.LogError(ex, "Could not save the synced settings of {Extension}.", section.Name);
        }
    }

    // Raised by the registry while it adds or removes a package's extensions, on the thread that loads them and under
    // its lock. A failure here would fail that package's load, so nothing escapes, and nothing waits: the document only
    // takes note, and the service does the rest elsewhere.
    private void OnExtensionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        try
        {
            if (Reconcile())
                OnLocalSourceAdded();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not follow the loaded extensions for settings sync.");
        }
    }

    // Brings the sections in line with the extensions that are loaded now. True when one with synced settings came.
    private bool Reconcile()
    {
        List<Entry> left = [];
        bool added = false;
        lock (_gate)
        {
            if (_disposed)
                return false;

            HashSet<Extension> loaded = new(_extensions, ReferenceEqualityComparer.Instance);
            List<Entry> entries = [];
            foreach (Entry entry in _state.Entries)
            {
                if (loaded.Remove(entry.Extension))
                    entries.Add(entry);
                else
                    left.Add(entry);
            }

            foreach (Extension extension in loaded)
            {
                if (TryJoin(extension, entries) is { } entry)
                {
                    entries.Add(entry);
                    added = true;
                }
            }

            if (added || left.Count > 0)
                _state = new State([.. entries]);
        }

        foreach (Entry entry in left)
            Leave(entry);

        return added;
    }

    // The extension's section, when it has settings of which at least one is synced. None for a type that is loaded
    // already: extensionsSettings.json keeps one set of settings per type.
    private Entry? TryJoin(Extension extension, List<Entry> entries)
    {
        if (
            extension.Settings is not { } settings
            || extension.GetType().FullName is not { } name
            || entries.Exists(entry => entry.Section.Name == name)
        )
        {
            return null;
        }

        var scopes = new Dictionary<string, SettingSyncScope>(StringComparer.Ordinal);
        foreach ((string setting, SettingSyncScope scope, _) in SettingsSyncScopes.Read(settings.GetType()))
        {
            if (scope != SettingSyncScope.NotSynced)
                scopes[$"{name}.{setting}"] = scope;
        }

        if (scopes.Count == 0)
            return null;

        var section = new Section(name, settings);
        // How the settings are now is how this process first saw them, before it hears of their changes.
        Track(section);
        EventHandler handler = (_, _) => OnSectionChanged(section);
        settings.ConfigurationChanged += handler;
        return new Entry(extension, section, handler, scopes);
    }

    private void Leave(Entry entry)
    {
        entry.Section.Config.ConfigurationChanged -= entry.Handler;
        Forget(entry.Section);
    }

    private sealed record Entry(
        Extension Extension,
        Section Section,
        EventHandler Handler,
        Dictionary<string, SettingSyncScope> Scopes
    );

    private sealed class State(Entry[] entries)
    {
        public static State Empty { get; } = new([]);

        public Entry[] Entries { get; } = entries;

        public Section[] Sections { get; } = [.. entries.Select(entry => entry.Section)];

        // The scope of every synced key, and the names the keys of the loaded extensions start with.
        public FrozenDictionary<string, SettingSyncScope> Scopes { get; } =
            entries.SelectMany(entry => entry.Scopes).ToFrozenDictionary(StringComparer.Ordinal);

        public FrozenSet<string> Names { get; } =
            entries.Select(entry => entry.Section.Name).ToFrozenSet(StringComparer.Ordinal);
    }

    private sealed class ExtensionRules(SettingsSyncExtensionSettingsDocument document) : SettingsSyncKeyRules
    {
        public override bool IsSynced(string key, out SettingSyncScope scope) =>
            document._state.Scopes.TryGetValue(key, out scope);

        // An edit of an extension that is not loaded now was recorded while it was, and is written as it was recorded:
        // its scope cannot be asked for, and dropping the edit would lose it. That happens at startup, when a cycle
        // pushes what the last run left in the outbox before the extensions have loaded. An extension that is loaded
        // and does not sync the key (any more) drops it.
        public override bool IsSynced(SettingsSyncOutboxEntry entry, out SettingSyncScope scope)
        {
            State state = document._state;
            if (state.Scopes.TryGetValue(entry.Key, out scope))
                return true;

            int dot = entry.Key.LastIndexOf('.');
            if (dot <= 0 || state.Names.Contains(entry.Key[..dot]))
                return false;

            scope =
                entry.Slot == SettingsSyncSlot.Environment ? SettingSyncScope.PerEnvironment : SettingSyncScope.Shared;
            return true;
        }
    }
}
