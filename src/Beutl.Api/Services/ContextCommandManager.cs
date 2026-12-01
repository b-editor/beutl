using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia.Input;
using Beutl.Collections;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services;

public record ContextCommandEntry(
    Type ExtensionType,
    ContextCommandDefinition Definition,
    CoreList<ContextCommandParsedKeyGesture> KeyGestures);

public record ContextCommandParsedKeyGesture(KeyGesture? KeyGesture, OSPlatform Platform);

public class ContextCommandManager(ContextCommandSettingsStore settingsStore, INotificationService notifications)
    : IBeutlApiResource
{
    private readonly ILogger _logger = Log.CreateLogger<ContextCommandManager>();
    private readonly Dictionary<Type, ContextCommandEntry[]> _entries = new();

    public ContextCommandManager(ContextCommandSettingsStore settingsStore) : this(settingsStore, new NotificationService())
    {
    }

    /// <summary>
    /// Raised on the thread that made the change, after commands are registered or unregistered or a gesture is assigned,
    /// so that what shows the gestures, such as a menu built before the commands were known, can show them again.
    /// </summary>
    internal event EventHandler? GesturesChanged;

    public void Register(ViewExtension extension)
        => Register(extension.GetType(), extension.ContextCommands);

    public void Register(ToolWindowExtension extension)
        => Register(extension.GetType(), extension.ContextCommands);

    internal void RegisterExtension(Extension extension)
    {
        switch (extension)
        {
            case ViewExtension view:
                Register(view);
                break;
            case ToolWindowExtension toolWindow:
                Register(toolWindow);
                break;
        }
    }

    private void Register(Type extensionType, IEnumerable<ContextCommandDefinition> commands)
    {
        var definitions = commands.Select(def
                => new ContextCommandEntry(
                    extensionType,
                    def,
                    new(def.KeyGestures?.Select(ParseKeyGesture).Where(i => i != null!) ?? [])))
            .ToArray();

        Restore(definitions);

        _entries[extensionType] = definitions;
        GesturesChanged?.Invoke(this, EventArgs.Empty);
    }

    // A gesture without a platform yields null, which Register filters out.
    private ContextCommandParsedKeyGesture ParseKeyGesture(ContextCommandKeyGesture g)
    {
        if (!g.Platform.HasValue)
        {
            _logger.LogWarning("Key gesture platform is not specified: {KeyGesture}", g.KeyGesture);
            return null!;
        }

        try
        {
            return new ContextCommandParsedKeyGesture(
                g.KeyGesture == null ? null : KeyGesture.Parse(g.KeyGesture), g.Platform.Value);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse key gesture: {KeyGesture}", g.KeyGesture);
            return new ContextCommandParsedKeyGesture(null, g.Platform.Value);
        }
    }

    public void Unregister(ViewExtension extension)
        => UnregisterExtension(extension);

    public void Unregister(ToolWindowExtension extension)
        => UnregisterExtension(extension);

    internal void UnregisterExtension(Extension extension)
    {
        if (_entries.Remove(extension.GetType()))
            GesturesChanged?.Invoke(this, EventArgs.Empty);
    }

    public IEnumerable<ContextCommandEntry> GetDefinitions(Type type)
    {
        return _entries.GetValueOrDefault(type) ?? [];
    }

    public IEnumerable<ContextCommandEntry> GetDefinitions<T>()
    {
        return GetDefinitions(typeof(T));
    }

    public IEnumerable<ContextCommandEntry> GetDefinitions()
    {
        return _entries.Values.SelectMany(i => i);
    }

    /// <summary>
    /// Rebind one gesture slot of a command. <paramref name="gestureIndex"/> addresses the
    /// N-th gesture of <paramref name="platform"/> (a command may bind several, e.g. V and
    /// Escape); only that slot changes, so remapping one binding cannot destroy the others.
    /// </summary>
    public void ChangeKeyGesture(ContextCommandEntry entry, KeyGesture? keyGesture, OSPlatform platform, int gestureIndex = 0)
    {
        int seen = 0;
        bool changed = false;
        for (int i = 0; i < entry.KeyGestures.Count; i++)
        {
            var gesture = entry.KeyGestures[i];
            if (gesture.Platform != platform) continue;

            if (seen == gestureIndex)
            {
                entry.KeyGestures[i] = gesture with { KeyGesture = keyGesture };
                changed = true;
                break;
            }

            seen++;
        }

        // When no slot matched, appending is only valid at the next free slot
        // (gestureIndex == existing count). A larger index would silently create a slot the
        // UI never presented — and persist it through Save — so treat it as a caller bug.
        if (!changed)
        {
            if (gestureIndex != seen)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(gestureIndex), gestureIndex,
                    $"The platform '{platform}' has {seen} gesture slot(s); only an existing slot or the next free slot can be assigned.");
            }

            entry.KeyGestures.Add(new ContextCommandParsedKeyGesture(keyGesture, platform));
        }

        // Persist the whole per-platform list: with multiple gestures per platform a single
        // (name, platform) → gesture record cannot round-trip the untouched slots.
        settingsStore.Save(
            entry.Definition.Id,
            entry.KeyGestures.Where(g => g.Platform == platform).Select(g => g.KeyGesture).ToArray(),
            platform);
        GesturesChanged?.Invoke(this, EventArgs.Empty);
    }

    internal bool HasCustomKeyGestures(ContextCommandEntry entry, OSPlatform platform)
        => settingsStore.Contains(entry.Definition.Id, platform);

    internal void ResetKeyGestures(ContextCommandEntry entry, OSPlatform platform)
    {
        if (!settingsStore.Clear(entry.Definition.Id, platform)) return;

        entry.KeyGestures.RemoveAll(entry.KeyGestures.Where(gesture => gesture.Platform == platform).ToArray());
        if (entry.Definition.KeyGestures is { } defaults)
        {
            entry.KeyGestures.AddRange(defaults.Where(gesture => gesture.Platform == platform).Select(ParseKeyGesture));
        }
        GesturesChanged?.Invoke(this, EventArgs.Empty);
    }

    internal ContextCommandSettingsStore SettingsStore => settingsStore;

    /// <summary>
    /// Applies the saved gestures again to every registered command, after settings sync replaced the saved gestures
    /// with another environment's. They are otherwise read only when a command registers.
    /// </summary>
    internal void ReapplySavedGestures()
    {
        bool changed = false;
        foreach (ContextCommandEntry[] entries in _entries.Values)
        {
            foreach (ContextCommandEntry entry in entries)
            {
                var gestures = new List<ContextCommandParsedKeyGesture>(
                    entry.Definition.KeyGestures?.Select(ParseKeyGesture).Where(i => i != null!) ?? []);
                ApplySaved(gestures, entry.Definition.Id);
                if (entry.KeyGestures.SequenceEqual(gestures))
                    continue;

                entry.KeyGestures.Replace(gestures);
                changed = true;
            }
        }

        if (changed)
            GesturesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Restore(ContextCommandEntry[] entries)
    {
        foreach (ContextCommandEntry entry in entries)
            ApplySaved(entry.KeyGestures, entry.Definition.Id);
    }

    private void ApplySaved(IList<ContextCommandParsedKeyGesture> slots, string id)
    {
        foreach ((OSPlatform platform, IReadOnlyList<KeyGesture?> gestures) in settingsStore.Restore(id))
        {
            // Overwrite the default gestures slot-by-slot with the persisted list; slots
            // beyond a shorter persisted list keep their defaults.
            int seen = 0;
            for (int index = 0; index < slots.Count && seen < gestures.Count; index++)
            {
                if (slots[index].Platform != platform) continue;

                slots[index] = new ContextCommandParsedKeyGesture(gestures[seen], platform);
                seen++;
            }

            // Slots the defaults do not have are appended
            for (; seen < gestures.Count; seen++)
            {
                slots.Add(new ContextCommandParsedKeyGesture(gestures[seen], platform));
            }
        }
    }

    public void Attach(InputElement element, ViewExtension extension)
    {
        if (_entries.ContainsKey(extension.GetType()))
            AttachRegistered(element, extension);
    }

    public void Attach(InputElement element, ToolWindowExtension extension)
    {
        if (_entries.TryGetValue(extension.GetType(), out var entries) && entries.Length > 0)
            AttachRegistered(element, extension);
    }

    private void AttachRegistered(InputElement element, Extension extension)
    {
        element.Focusable = true;
        element.KeyDown += (sender, args) =>
        {
            if (sender is InputElement { DataContext: { } context })
                HandleKeyDown(extension, context, args);
        };
    }

    /// <summary>
    /// Runs the first of <paramref name="extension"/>'s commands that the key matches on <paramref name="context"/>,
    /// as for a key that reaches an attached element.
    /// </summary>
    /// <remarks>A command that runs marks the key handled before it awaits anything, so a key that none took can be
    /// passed on right after this returns.</remarks>
    internal void HandleKeyDown(Extension extension, object context, KeyEventArgs args)
    {
        if (_entries.TryGetValue(extension.GetType(), out var entries))
            _ = HandleKeyDownAsync(extension, context, args, entries, _logger, notifications);
    }

    private static Task HandleKeyDownAsync(
        Extension extension, object context, KeyEventArgs args, ContextCommandEntry[] entries, ILogger logger,
        INotificationService hostNotifications)
    {
        var notifications = ExtensionGuard.FindNotifications(context) ?? hostNotifications;
        return ExecuteSafelyAsync(
            () => ExtensionGuard.CallAsync(extension, notifications, () => DispatchAsync(context, args, entries)),
            logger, notifications);
    }

    internal static async Task ExecuteSafelyAsync(Func<Task> execute, ILogger logger, INotificationService notifications)
    {
        try
        {
            await execute();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "A context command failed at the input event boundary.");
            notifications.ShowError(
                MessageStrings.UnexpectedError,
                MessageStrings.OperationFailed);
        }
    }

    private static async Task DispatchAsync(
        object context,
        KeyEventArgs args,
        ContextCommandEntry[] entries)
    {
        foreach (ContextCommandEntry entry in entries)
        {
            if (!Matches(entry, args))
                continue;

            var execution = new ContextCommandExecution(entry.Definition.Id) { KeyEventArgs = args };
            if (!entry.Definition.CanRun(context, execution))
                continue;

            // A command that runs uses the key; its handler can give it back.
            args.Handled = true;
            await entry.Definition.RunAsync(context, execution);
            return;
        }
    }

    // The platform whose key gestures apply here, and whose file manager opens files. Any OS other than Windows and
    // macOS takes Linux's, as a desktop whose shortcuts use Ctrl.
    internal static OSPlatform CurrentPlatform { get; } =
        OperatingSystem.IsWindows() ? OSPlatform.Windows
        : OperatingSystem.IsMacOS() ? OSPlatform.OSX
        : OSPlatform.Linux;

    // The entry's gestures on this platform, in their order.
    internal static IEnumerable<KeyGesture?> CurrentGestures(ContextCommandEntry entry)
        => entry.KeyGestures.Where(gesture => gesture.Platform == CurrentPlatform).Select(gesture => gesture.KeyGesture);

    // Whether the key is one of the entry's gestures on this platform, as dispatch decides it.
    internal static bool Matches(ContextCommandEntry entry, KeyEventArgs args)
        => CurrentGestures(entry).Any(gesture => gesture?.Matches(args) == true);
}

public sealed class ContextCommandSettingsStore : IBeutlApiResource
{
    private const string KeymapFileName = "keymap.json";

    // The platforms whose gestures settings sync carries: the ones Restore reads.
    internal static readonly OSPlatform[] SyncedPlatforms = [OSPlatform.Windows, OSPlatform.Linux, OSPlatform.OSX];

    private readonly ILogger _logger = Log.CreateLogger<ContextCommandSettingsStore>();
    // Null when nothing is written to disk.
    private readonly string? _filePath;
    private JsonObject _json = [];

    public ContextCommandSettingsStore()
        : this(Path.Combine(Helper.AppRoot, KeymapFileName))
    {
    }

    // Reads and writes the keymap.json at filePath, such as one in a test's home.
    internal ContextCommandSettingsStore(string filePath)
    {
        _filePath = filePath;
        RestoreAll();
        if (MigrateLegacyKeys())
            SaveAll();
    }

    // Test seam: start from the given JSON and optionally skip writing keymap.json to disk.
    internal ContextCommandSettingsStore(JsonObject json, bool persist)
    {
        _json = json;
        _filePath = persist ? Path.Combine(Helper.AppRoot, KeymapFileName) : null;
        if (MigrateLegacyKeys())
            SaveAll();
    }

    /// <summary>
    /// Raised after <see cref="Save"/> or <see cref="Clear"/> changed the saved gestures, on the thread that called it,
    /// so that settings sync can record the edit.
    /// </summary>
    internal event EventHandler? OverridesChanged;

    // Moves gestures saved before command ids to the ids, where saved ones win, and drops removed commands' gestures.
    private bool MigrateLegacyKeys()
    {
        bool migrated = false;
        foreach ((string platform, JsonNode? node) in _json)
        {
            if (!ValidateKey(platform) || node is not JsonObject commands)
                continue;

            foreach ((string legacyKey, string id) in ContextCommandLegacyKeys.Ids)
            {
                if (!commands.TryGetPropertyValue(legacyKey, out JsonNode? gestures))
                    continue;

                commands.Remove(legacyKey);
                commands.TryAdd(id, gestures);
                migrated = true;
            }

            foreach (string removed in ContextCommandLegacyKeys.Removed)
                migrated |= commands.Remove(removed);
        }

        return migrated;
    }

    public void Save(string name, IReadOnlyList<KeyGesture?> gestures, OSPlatform os)
    {
        string platform = os.ToString();
        if (!_json.TryGetPropertyValue(platform, out var node)
            || node is not JsonObject obj)
        {
            obj = new JsonObject();
            _json[platform] = obj;
        }

        var array = new JsonArray();
        foreach (KeyGesture? gesture in gestures)
        {
            array.Add((JsonNode?)gesture?.ToString());
        }

        obj[name] = array;

        SaveAll();
        OverridesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Removes the saved gestures for a command on one platform so its defaults apply again.</summary>
    public bool Clear(string name, OSPlatform os)
    {
        // Older files may spell a platform differently from OSPlatform.ToString().
        var saved = PlatformSections(os).Where(section => section.ContainsKey(name))
            .Select(section => (Section: section, Gestures: section[name])).ToArray();
        if (saved.Length == 0) return false;

        foreach (var (section, _) in saved)
            section.Remove(name);

        try
        {
            SaveAll();
        }
        catch
        {
            foreach (var (section, gestures) in saved)
                section[name] = gestures;
            throw;
        }

        OverridesChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>
    /// The saved gestures of the synced platforms, keyed by <c>"&lt;Platform&gt;/&lt;commandId&gt;"</c> with the platform
    /// spelled as <see cref="OSPlatform.ToString"/>. Each value is the gesture array keymap.json stores, a cleared slot
    /// being null; an entry older files wrote as one gesture becomes an array of it. Where an older file spells one
    /// platform twice, the later section wins, as in <see cref="Restore"/>.
    /// </summary>
    internal Dictionary<string, JsonArray> GetSyncedOverrides()
    {
        var overrides = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
        foreach ((string key, JsonNode? node) in _json)
        {
            if (node is not JsonObject commands || ToSyncedPlatform(key) is not { } platform)
                continue;

            foreach ((string command, JsonNode? gestures) in commands)
            {
                JsonArray array;
                if (gestures is JsonArray saved)
                {
                    array = (JsonArray)saved.DeepClone();
                }
                else
                {
                    array = [];
                    array.Add(gestures?.DeepClone());
                }

                overrides[SyncKey(platform, command)] = array;
            }
        }

        return overrides;
    }

    /// <summary>
    /// Replaces the saved gestures of the synced platforms with <paramref name="overrides"/>, keyed as
    /// <see cref="GetSyncedOverrides"/> returns them, and saves keymap.json. Other platforms' gestures stay. It raises no
    /// <see cref="OverridesChanged"/>: settings sync calls it to apply another environment's gestures, which is no edit
    /// made here.
    /// </summary>
    internal void ReplaceSyncedOverrides(IReadOnlyDictionary<string, JsonArray> overrides)
    {
        var json = new JsonObject();
        foreach ((string key, JsonNode? node) in _json)
        {
            if (ToSyncedPlatform(key) is null)
                json[key] = node?.DeepClone();
        }

        foreach ((string key, JsonArray gestures) in overrides.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!TryParseSyncKey(key, out OSPlatform platform, out string? command))
                continue;

            string section = platform.ToString();
            if (json[section] is not JsonObject commands)
                json[section] = commands = [];

            commands[command] = gestures.DeepClone();
        }

        JsonObject previous = _json;
        _json = json;
        try
        {
            SaveAll();
        }
        catch
        {
            _json = previous;
            throw;
        }
    }

    internal static string SyncKey(OSPlatform platform, string command) => $"{platform}/{command}";

    // The platform part is read in any case, like the sections of older files; a command id may itself hold a slash.
    internal static bool TryParseSyncKey(
        string key, out OSPlatform platform, [NotNullWhen(true)] out string? command)
    {
        int slash = key.IndexOf('/');
        if (slash > 0 && slash < key.Length - 1 && ToSyncedPlatform(key[..slash]) is { } parsed)
        {
            platform = parsed;
            command = key[(slash + 1)..];
            return true;
        }

        platform = default;
        command = null;
        return false;
    }

    private static OSPlatform? ToSyncedPlatform(string key)
    {
        foreach (OSPlatform platform in SyncedPlatforms)
        {
            if (string.Equals(platform.ToString(), key, StringComparison.OrdinalIgnoreCase))
                return platform;
        }

        return null;
    }

    internal bool Contains(string name, OSPlatform os)
        => PlatformSections(os).Any(section => section.ContainsKey(name));

    private IEnumerable<JsonObject> PlatformSections(OSPlatform os)
        => _json.Where(pair => string.Equals(pair.Key, os.ToString(), StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Value).OfType<JsonObject>();

    private static bool ValidateKey(string key)
    {
        return key.Equals("Windows", StringComparison.OrdinalIgnoreCase)
               || key.Equals("Linux", StringComparison.OrdinalIgnoreCase)
               || key.Equals("OSX", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The persisted per-platform gesture lists for a command, slot order preserved. A null
    /// element is an explicitly cleared binding (distinct from an absent command, which keeps
    /// its defaults). Entries written before multi-gesture support — a plain string or null
    /// instead of an array — are read as a single-element list.
    /// </summary>
    public IEnumerable<(OSPlatform Platform, IReadOnlyList<KeyGesture?> Gestures)> Restore(string name)
    {
        foreach (var (key, node) in _json)
        {
            if (!ValidateKey(key)) continue;
            if (node is not JsonObject obj || !obj.TryGetPropertyValue(name, out JsonNode? value)) continue;

            List<KeyGesture?> gestures = value is JsonArray array
                ? array.Select(ParseGesture).ToList()
                : [ParseGesture(value)];

            yield return (OSPlatform.Create(key), gestures);
        }
    }

    // A gesture that no longer parses is treated as cleared rather than skipped, so the
    // slots after it keep their positions.
    private KeyGesture? ParseGesture(JsonNode? node)
    {
        if (node is not JsonValue value
            || !value.TryGetValue(out string? text)
            || string.IsNullOrEmpty(text))
        {
            return null;
        }

        try
        {
            return KeyGesture.Parse(text);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse key gesture: {KeyGesture}", text);
            return null;
        }
    }

    private void SaveAll()
    {
        if (_filePath is not { } fileName) return;

        _json.JsonSave(fileName);
        _logger.LogInformation("Saved keymap to {FileName}", fileName);
    }

    private void RestoreAll()
    {
        if (_filePath is { } fileName && JsonHelper.JsonRestore(fileName) is JsonObject obj)
        {
            _json = obj;
        }
    }
}
