using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Logging;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.Configuration;

public sealed class GlobalConfiguration
{
    // Not a section: the version of the build that saved the file last.
    private const string VersionKey = "Version";

    // Sections this build no longer has. They are read and dropped instead of being kept for the next save.
    private static readonly string[] s_droppedSections = ["Backup", "backup"];

    private readonly (string Key, string? LegacyKey, ConfigurationBase Config)[] _sections;
    private string? _filePath;

    // The top-level entries of the file that this build does not know, as the last Restore or save found them and in
    // the order the file had them.
    private (string Key, JsonNode? Value)[] _unknownSections = [];

    // The file the last Restore could neither read nor copy aside, and why the copy failed.
    private (string File, Exception CopyFailure)? _uncopiedFile;

    // What a save tells this instance's changes from another instance's by (#5090). Null for a file this instance
    // has neither read nor written, which a save replaces whole.
    private SyncedFile? _synced;

    public static string DefaultFilePath
    {
        get { return Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "settings.json"); }
    }

    public GlobalConfiguration()
    {
        // In the order Save writes the sections and Restore reads them.
        _sections =
        [
            ("Font", "font", FontConfig),
            ("View", "view", ViewConfig),
            ("Extension", "extension", ExtensionConfig),
            ("Telemetry", "telemetry", TelemetryConfig),
            ("Editor", null, EditorConfig),
            ("Terminal", null, TerminalConfig),
            ("Graphics", null, GraphicsConfig),
            ("Tutorial", null, TutorialConfig),
            ("AiAgent", null, AiAgentConfig),
            ("ProxyStore", null, ProxyStoreConfig),
            ("VersionControl", null, VersionControlConfig),
            ("Update", null, UpdateConfig),
        ];
        AddHandlers();
    }

    public event EventHandler<ConfigurationBase>? ConfigurationChanged;

    // Each section with its settings.json key, in the order Save writes them.
    internal IEnumerable<(string Key, ConfigurationBase Config)> Sections => _sections.Select(s => (s.Key, s.Config));

    public GraphicsConfig GraphicsConfig { get; } = new();

    public FontConfig FontConfig { get; } = new();

    public ViewConfig ViewConfig { get; } = new();

    public ExtensionConfig ExtensionConfig { get; } = new();

    public TelemetryConfig TelemetryConfig { get; } = new();

    public EditorConfig EditorConfig { get; } = new();

    public TerminalConfig TerminalConfig { get; } = new();

    public TutorialConfig TutorialConfig { get; } = new();

    public AiAgentConfig AiAgentConfig { get; } = new();

    public ProxyStoreConfig ProxyStoreConfig { get; } = new();

    public VersionControlConfig VersionControlConfig { get; } = new();

    public UpdateConfig UpdateConfig { get; } = new();

    [AllowNull]
    public string LastStartedVersion { get; private set; } = BeutlApplication.Version;

    /// <summary>
    /// The settings the last <see cref="Restore"/> could not read, which kept their defaults. Restore runs
    /// before logging is set up, so each host reports them through <see cref="LogRestoreFailures"/>. A file
    /// that could not be read at all is reported through <see cref="RestoreFileFailure"/> instead.
    /// </summary>
    public IReadOnlyList<ConfigurationRestoreFailure> RestoreFailures { get; private set; } = [];

    /// <summary>
    /// Why the last <see cref="Restore"/> could not read the file at all: it is not valid JSON, repeats a
    /// top-level key, or is not a JSON object. Every setting then keeps its default. Null when the file was
    /// read or does not exist.
    /// </summary>
    public Exception? RestoreFileFailure { get; private set; }

    /// <summary>
    /// Where the last <see cref="Restore"/> copied the file before a save drops what it could not read:
    /// <c>settings.json.bak</c> for unreadable values, <c>settings.json.corrupt-…</c> for an unreadable file.
    /// Null when nothing failed or the copy failed.
    /// </summary>
    public string? RestoreBackupPath { get; private set; }

    public void Save(string file)
    {
        // Replacing a file the last Restore could neither read nor copy aside would lose it.
        if (_uncopiedFile is { } uncopied && FilePathComparison.AreSameCanonicalPath(file, uncopied.File))
            return;

        try
        {
            _filePath = file;
            RemoveHandlers();
            string dir = Path.GetDirectoryName(file)!;
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            JsonObject[] memory = SerializeSections();

            // Another Beutl instance on this home saves the same file (#5090). Held from the read of the file to its
            // replacement, so that the other's save cannot fall between the two and be lost.
            using FileStream? fileLock = ConfigurationFileLock.TryAcquire(file);

            // Version names the build that saved the file, which the next start reads as LastStartedVersion, so
            // it is this build's version even when a newer build wrote the file.
            var json = new JsonObject() { [VersionKey] = BeutlApplication.Version };

            (string Key, JsonNode? Value)[] unknown;
            if (SyncedFor(file) is { } synced && TryReadCurrent(file, out JsonObject? current))
            {
                for (int i = 0; i < _sections.Length; i++)
                {
                    (string key, string? legacyKey, _) = _sections[i];
                    json[key] = MergeSection(
                        memory[i],
                        synced.Memory[i],
                        synced.Restored?[i],
                        ReadSection(current, key, legacyKey)
                    );
                }

                // This instance never changes what it does not know, so the file as it is now has the say.
                unknown = UnknownSections(current);
            }
            else
            {
                // Nothing to tell another instance's changes by, or no file to find them in: the whole memory.
                for (int i = 0; i < _sections.Length; i++)
                {
                    json[_sections[i].Key] = memory[i];
                }

                unknown = _unknownSections;
            }

            // What a newer build, or an extension that is not loaded, wrote is kept, after this build's sections and
            // in the order the file had it. A node has one parent, so each save adds a copy.
            foreach ((string key, JsonNode? value) in unknown)
            {
                json[key] = value?.DeepClone();
            }

            // Pending migration can still include a legacy live MCP bearer token.
            json.JsonSave(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            // Only a write that succeeded leaves the file holding this, for the next save to compare with.
            _synced = new SyncedFile(file, memory, Restored: null);
            _unknownSections = unknown;
        }
        finally
        {
            AddHandlers();
        }
    }

    /// <summary>Logs what the last <see cref="Restore"/> could not read; call it once logging is set up.</summary>
    public void LogRestoreFailures()
    {
        if (RestoreFileFailure is null && RestoreFailures.Count == 0)
            return;

        ILogger logger = Log.CreateLogger<GlobalConfiguration>();
        if (RestoreFileFailure is { } unreadable)
            logger.LogError(unreadable, "Could not read settings.json, so every setting keeps its default.");

        foreach (ConfigurationRestoreFailure failure in RestoreFailures)
        {
            logger.LogWarning(
                failure.Exception,
                "Could not read {Setting} from settings.json, so it keeps its default.",
                failure.Setting
            );
        }

        if (RestoreBackupPath is { } backup)
            logger.LogWarning("settings.json as read is kept as {Backup}.", backup);
        else if (_uncopiedFile is { } uncopied)
            logger.LogWarning(
                uncopied.CopyFailure,
                "Could not copy settings.json aside, so settings are not saved over it this session."
            );
        else
            logger.LogWarning(
                "Could not keep a copy of settings.json as read; the values it could not read are dropped at the next save."
            );
    }

    public void Restore(string file)
    {
        var failures = new List<ConfigurationRestoreFailure>();
        RestoreFileFailure = null;
        RestoreBackupPath = null;
        _unknownSections = [];
        _uncopiedFile = null;
        _synced = null;
        try
        {
            _filePath = file;
            RemoveHandlers();
            if (!File.Exists(file))
            {
                // Read as a file without settings, so that the first save keeps what another instance has saved
                // by then.
                _synced = new SyncedFile(file, SerializeSections(), Array.ConvertAll(_sections, _ => new JsonObject()));
                return;
            }

            if (!TryParse(file, out JsonObject? json, out Exception? unreadable))
            {
                // Nothing can be read, and the next save replaces the whole file, so it is copied aside first.
                RestoreFileFailure = unreadable;
                RestoreBackupPath = KeepUnreadableCopy(file);
                return;
            }

            var restored = new JsonObject[_sections.Length];
            for (int i = 0; i < _sections.Length; i++)
            {
                (string key, string? legacyKey, ConfigurationBase config) = _sections[i];
                JsonNode? node = ReadSection(json, key, legacyKey);
                if (node is JsonObject section)
                {
                    // A copy, since reading may rewrite the JSON it is given, as it does for a legacy type name.
                    restored[i] = (JsonObject)section.DeepClone();
                    RestoreSection(key, config, section, failures);
                }
                else
                {
                    restored[i] = [];
                    if (node is not null)
                        failures.Add(
                            new ConfigurationRestoreFailure(key, new JsonException($"{key} is not a JSON object."))
                        );
                }
            }

            _synced = new SyncedFile(file, SerializeSections(), restored);
            _unknownSections = UnknownSections(json);

            if (json[VersionKey] is JsonValue version && version.TryGetValue(out string? versionString))
            {
                LastStartedVersion = versionString;
            }

            // The next save drops what could not be read, so the file is kept as it was.
            if (failures.Count > 0)
                RestoreBackupPath = KeepBackup(file);
        }
        finally
        {
            RestoreFailures = failures;
            AddHandlers();
        }
    }

    // Only parse failures are reported; a failure to open the file propagates.
    private static bool TryParse(
        string file,
        [NotNullWhen(true)] out JsonObject? json,
        [NotNullWhen(false)] out Exception? failure
    )
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (JsonNode.Parse(stream) is JsonObject root)
            {
                // A JsonObject reads its properties on first use, which throws for a repeated key.
                _ = root.Count;
                json = root;
                failure = null;
                return true;
            }

            failure = new JsonException($"{Path.GetFileName(file)} is not a JSON object.");
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            failure = ex;
        }

        json = null;
        return false;
    }

    private bool IsKnownKey(string key) =>
        key == VersionKey
        || s_droppedSections.Contains(key)
        || Array.Exists(_sections, s => s.Key == key || s.LegacyKey == key);

    // A section that has a lower-case legacy key is read from that key when it is present.
    private static JsonNode? ReadSection(JsonObject json, string key, string? legacyKey) =>
        legacyKey is null ? json[key] : json[legacyKey] ?? json[key];

    // The top-level entries a save keeps as they are. A legacy key is known and not kept: it is read in place of the
    // section's key when present, so writing it back would hide every later change to that section.
    private (string Key, JsonNode? Value)[] UnknownSections(JsonObject json) =>
        [.. json.Where(p => !IsKnownKey(p.Key)).Select(p => (p.Key, p.Value?.DeepClone()))];

    private JsonObject[] SerializeSections() =>
        Array.ConvertAll(_sections, s => CoreSerializer.SerializeToJsonObject(s.Config));

    private SyncedFile? SyncedFor(string file)
    {
        if (_synced is not { } synced)
            return null;

        // The same text names the same file, which spares every save the lookups a canonical path takes.
        if (string.Equals(file, synced.Path, StringComparison.Ordinal))
            return synced;

        try
        {
            return FilePathComparison.AreSameCanonicalPath(file, synced.Path) ? synced : null;
        }
        catch (IOException)
        {
            // A path that cannot be resolved is taken for another file, which is written whole.
            return null;
        }
    }

    // The file as it is now, for a save to find another instance's changes in. False when there is no file or it
    // cannot be read, and the save then writes the whole memory.
    private static bool TryReadCurrent(string file, [NotNullWhen(true)] out JsonObject? json)
    {
        json = null;
        try
        {
            return File.Exists(file) && TryParse(file, out json, out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // A section as a save writes it: memory's, except that a setting this instance did not change takes the file's
    // value, which another instance changed. A setting that is missing is a value too: one the other instance no
    // longer writes is left out, and one only the file has is kept, after memory's.
    private static JsonObject MergeSection(JsonObject memory, JsonObject synced, JsonObject? restored, JsonNode? inFile)
    {
        // A section the file lacks, or holds as something else, has no settings to take.
        if (inFile is not JsonObject file)
            return memory;

        try
        {
            HashSet<string>? taken = null;
            foreach ((string name, JsonNode? value) in memory)
            {
                if (TakesFileValue(name, new Setting(true, value), Setting.Of(file, name), synced, restored))
                    (taken ??= new HashSet<string>(StringComparer.Ordinal)).Add(name);
            }

            List<string>? added = null;
            foreach ((string name, JsonNode? value) in file)
            {
                if (
                    !memory.ContainsKey(name)
                    && TakesFileValue(name, default, new Setting(true, value), synced, restored)
                )
                {
                    (added ??= []).Add(name);
                }
            }

            if (taken is null && added is null)
                return memory;

            // Copies: a node has one parent, and memory's section is kept whole for the next save to compare with.
            var merged = new JsonObject();
            foreach ((string name, JsonNode? value) in memory)
            {
                if (taken?.Contains(name) != true)
                    merged[name] = value?.DeepClone();
                else if (file.TryGetPropertyValue(name, out JsonNode? fileValue))
                    merged[name] = fileValue?.DeepClone();
            }

            foreach (string name in added ?? [])
            {
                merged[name] = file[name]?.DeepClone();
            }

            return merged;
        }
        catch (ArgumentException)
        {
            // A JSON object reads its members on first use, which throws for a repeated key, here or inside a value.
            // What another writer left in the file must not fail a save, so such a section is written from memory.
            return memory;
        }
    }

    // Whether a save writes the file's value of a setting in place of memory's.
    private static bool TakesFileValue(
        string name,
        Setting memory,
        Setting file,
        JsonObject synced,
        JsonObject? restored
    )
    {
        // A setting changed here since the file was last read or written keeps memory's value, the newer one.
        if (file.SameAs(memory) || !memory.SameAs(Setting.Of(synced, name)))
            return false;

        // Restore drops a setting this build no longer has, resets a value it cannot read and holds the default of
        // a setting the file lacks, and the first save writes all of that. So until that save, the file differs from
        // memory through another instance only where it no longer holds what Restore read.
        return restored is null || !file.SameAs(Setting.Of(restored, name));
    }

    // A setting that cannot be read keeps its default, and the sections after it are still read.
    private static void RestoreSection(
        string key,
        ConfigurationBase config,
        JsonObject section,
        List<ConfigurationRestoreFailure> failures
    )
    {
        Exception? sectionFailure = null;
        try
        {
            CoreSerializer.PopulateFromJsonObject(config, section);
        }
        catch (Exception ex)
        {
            // Not expected: a section reads its own values tolerantly too. Its settings read so far stay.
            sectionFailure = ex;
        }

        foreach ((string property, Exception exception) in config.TakeDeserializeFailures())
            failures.Add(new ConfigurationRestoreFailure($"{key}.{property}", exception));

        if (sectionFailure is not null)
            failures.Add(new ConfigurationRestoreFailure(key, sectionFailure));
    }

    private static string? KeepBackup(string file)
    {
        string backup = file + ".bak";
        try
        {
            File.Copy(file, backup, overwrite: true);
            return backup;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The settings that could be read are restored either way; the caller reports the missing copy.
            return null;
        }
    }

    // The UTC time and a random suffix keep copies made in the same second apart.
    private string? KeepUnreadableCopy(string file)
    {
        string copy = string.Create(
            CultureInfo.InvariantCulture,
            $"{file}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..8]}"
        );
        try
        {
            File.Copy(file, copy, overwrite: false);
            return copy;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // The file is gone, so there is nothing left for a save to replace.
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The file stays where it is, and Save leaves it alone this session.
            _uncopiedFile = (file, ex);
            return null;
        }
    }

    private void AddHandlers()
    {
        foreach ((_, _, ConfigurationBase config) in _sections)
            config.ConfigurationChanged += OnConfigurationChanged;
    }

    private void RemoveHandlers()
    {
        foreach ((_, _, ConfigurationBase config) in _sections)
            config.ConfigurationChanged -= OnConfigurationChanged;
    }

    private void OnConfigurationChanged(object? sender, EventArgs e)
    {
        if (sender is ConfigurationBase config)
        {
            ConfigurationChanged?.Invoke(this, config);
        }

        // Only auto-save to a file this instance restored or saved. A process that never restored the
        // user's settings (tests, helper hosts) holds defaults and would otherwise overwrite settings.json.
        if (_filePath is { } file)
        {
            Save(file);
        }
    }

    // The file this instance restored or saved last.
    //   Memory: every section, in the order of _sections, as memory serialized it when the file was last read or
    //   written. A setting that still is as it is there has not been changed here since.
    //   Restored: every section as Restore read it from the file, empty where the file had none, and null once a
    //   save has replaced the file. TakesFileValue says what it is for.
    private sealed record SyncedFile(string Path, JsonObject[] Memory, JsonObject[]? Restored);

    // A setting in a section's JSON. One that is missing is a value like any other, and not the same as a null.
    private readonly struct Setting(bool present, JsonNode? value)
    {
        private readonly bool _present = present;
        private readonly JsonNode? _value = value;

        public static Setting Of(JsonObject section, string name) =>
            section.TryGetPropertyValue(name, out JsonNode? value) ? new Setting(true, value) : default;

        // As JSON values: 1.0 is 1, text is compared unescaped, and an object's members may come in any order.
        public bool SameAs(Setting other) =>
            _present == other._present && (!_present || JsonNode.DeepEquals(_value, other._value));
    }
}
