using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.DockLayoutTab;

/// <summary>
/// A named dock layout that the user saved from an editor and can re-apply later.
/// </summary>
public sealed class DockLayoutPresetItem(string name, JsonObject layout)
{
    /// <summary>Gets the display name, unique within <see cref="DockLayoutPresetService"/>.</summary>
    public ReactiveProperty<string> Name { get; } = new(name);

    /// <summary>Gets the serialized layout, in <c>DockHostViewModel</c>'s view-state shape.</summary>
    public JsonObject Layout { get; } = layout;

    public static JsonNode ToJson(DockLayoutPresetItem item)
    {
        return new JsonObject { [nameof(Name)] = item.Name.Value, [nameof(Layout)] = item.Layout.DeepClone() };
    }

    public static DockLayoutPresetItem? FromJson(JsonNode json, ILogger logger)
    {
        try
        {
            if (
                json[nameof(Name)] is not JsonValue nameValue
                || !nameValue.TryGetValue(out string? name)
                || string.IsNullOrWhiteSpace(name)
            )
            {
                logger.LogWarning("Dock layout preset has no name.");
                return null;
            }

            if (json[nameof(Layout)] is not JsonObject layout)
            {
                logger.LogWarning("Dock layout preset '{Name}' has no layout.", name);
                return null;
            }

            return new DockLayoutPresetItem(name, (JsonObject)layout.DeepClone());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An exception has occurred while creating DockLayoutPresetItem from JSON.");
            return null;
        }
    }
}

// What an edit of the presets changed: the name a preset no longer has, the preset as it is now, or both for a rename.
internal readonly record struct DockLayoutPresetEdit(string? RemovedName, DockLayoutPresetItem? Saved);

/// <summary>
/// Stores named dock layouts in <c>$BEUTL_HOME/dock-layout-presets.json</c> so they can be
/// applied to any scene, in any project.
/// </summary>
/// <remarks>
/// Another Beutl instance on the home has a store on the same file. So <see cref="Save"/>, <see cref="Remove"/> and
/// <see cref="Rename"/> change their one preset in the file as it is by then (#5235), and none takes the other
/// instance's presets into <see cref="Items"/>.
/// </remarks>
public sealed class DockLayoutPresetService
{
    public static readonly DockLayoutPresetService Instance = new();

    private readonly CoreList<DockLayoutPresetItem> _items = [];
    private readonly ILogger _logger = Log.CreateLogger<DockLayoutPresetService>();
    private readonly string? _filePathOverride;
    private bool _isRestored;

    private DockLayoutPresetService()
    {
        RestoreItems();
    }

    // Test seam: points the store at a scratch file instead of the ambient BEUTL_HOME.
    internal DockLayoutPresetService(string filePath)
    {
        _filePathOverride = filePath;
        RestoreItems();
    }

    public ICoreList<DockLayoutPresetItem> Items => _items;

    // Raised after Save, Remove or Rename wrote the store, which every edit of the presets goes through. Settings sync
    // (#5191) records these as this environment's edits; ReplaceItems does not raise it.
    internal event Action<DockLayoutPresetEdit>? Edited;

    // False when the store's file could not be read: the presets here are then not all there are, and nothing is saved.
    internal bool IsRestored => _isRestored;

    private string FilePath =>
        _filePathOverride ?? Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "dock-layout-presets.json");

    /// <summary>Adds a preset, or overwrites the one already using <paramref name="name"/>.</summary>
    /// <returns>
    /// The added or updated item, or null when <paramref name="name"/> is blank or the write failed.
    /// </returns>
    public DockLayoutPresetItem? Save(string name, JsonObject layout)
    {
        name = name.Trim();
        if (name.Length == 0)
        {
            _logger.LogWarning("Refused to save a dock layout preset with a blank name.");
            return null;
        }

        var clone = (JsonObject)layout.DeepClone();
        DockLayoutPresetItem? existing = Find(name);
        if (existing is not null)
        {
            int index = _items.IndexOf(existing);
            var replacement = new DockLayoutPresetItem(existing.Name.Value, clone);
            _items[index] = replacement;
            if (!Write(items => Put(items, replacement)))
            {
                _items[index] = existing;
                return null;
            }

            _logger.LogInformation("Overwrote dock layout preset '{Name}'.", name);
            Edited?.Invoke(new DockLayoutPresetEdit(null, replacement));
            return replacement;
        }

        var item = new DockLayoutPresetItem(name, clone);
        _items.Add(item);
        if (!Write(items => Put(items, item)))
        {
            _items.Remove(item);
            return null;
        }

        _logger.LogInformation("Added dock layout preset '{Name}'.", name);
        Edited?.Invoke(new DockLayoutPresetEdit(null, item));
        return item;
    }

    public bool Remove(DockLayoutPresetItem item)
    {
        int index = _items.IndexOf(item);
        if (index < 0)
            return false;

        _items.RemoveAt(index);
        if (!Write(items => items.RemoveAll(other => HasName(other, item.Name.Value))))
        {
            _items.Insert(index, item);
            return false;
        }

        _logger.LogInformation("Removed dock layout preset '{Name}'.", item.Name.Value);
        Edited?.Invoke(new DockLayoutPresetEdit(item.Name.Value, null));
        return true;
    }

    public bool Rename(DockLayoutPresetItem item, string newName)
    {
        newName = newName.Trim();
        if (newName.Length == 0)
            return false;
        if (!_items.Contains(item))
            return false;
        if (Find(newName) is { } other && !ReferenceEquals(other, item))
            return false;

        // The name is put back when the store cannot be written.
        string previousName = item.Name.Value;
        item.Name.Value = newName;
        if (Write(items => RenameIn(items, previousName, item)))
        {
            if (!string.Equals(previousName, newName, StringComparison.Ordinal))
                Edited?.Invoke(new DockLayoutPresetEdit(previousName, item));

            return true;
        }

        item.Name.Value = previousName;
        return false;
    }

    // Replaces the presets with those settings sync brought from another environment: saved and shown as an edit's are,
    // but not raised as an edit, which would send them back. A preset that is in both lists stays the same object, so
    // a list showing it keeps it. It replaces every preset, so the file's are replaced too. False, and nothing changes,
    // when the store could not be written.
    internal bool ReplaceItems(IReadOnlyList<DockLayoutPresetItem> items)
    {
        DockLayoutPresetItem[] previous = [.. _items];
        Reconcile(items);
        if (Write(null))
            return true;

        Reconcile(previous);
        return false;
    }

    private void Reconcile(IReadOnlyList<DockLayoutPresetItem> target)
    {
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (!target.Contains(_items[i]))
                _items.RemoveAt(i);
        }

        for (int i = 0; i < target.Count; i++)
        {
            if (i < _items.Count && ReferenceEquals(_items[i], target[i]))
                continue;

            int index = _items.IndexOf(target[i]);
            if (index >= 0)
                _items.Move(index, i);
            else
                _items.Insert(i, target[i]);
        }
    }

    public DockLayoutPresetItem? Find(string name)
    {
        return _items.FirstOrDefault(i => HasName(i, name));
    }

    public bool Exists(string name) => Find(name) is not null;

    private static bool HasName(DockLayoutPresetItem item, string name) =>
        string.Equals(item.Name.Value, name.Trim(), StringComparison.OrdinalIgnoreCase);

    // Puts the preset in the place of the one that has its name, or at the end.
    private static void Put(List<DockLayoutPresetItem> items, DockLayoutPresetItem item)
    {
        int index = items.FindIndex(other => HasName(other, item.Name.Value));
        if (index >= 0)
            items[index] = item;
        else
            items.Add(item);
    }

    // Gives the preset of the previous name the name item has now. It keeps the layout the list has for it: another
    // instance may have saved that since. A list that no longer has the preset gets item. Another preset that has
    // the new name by now is removed, so that a name stays one preset's.
    private static void RenameIn(List<DockLayoutPresetItem> items, string previousName, DockLayoutPresetItem item)
    {
        string newName = item.Name.Value;
        int index = items.FindIndex(other => HasName(other, previousName));
        DockLayoutPresetItem renamed = index >= 0 ? new DockLayoutPresetItem(newName, items[index].Layout) : item;
        if (index >= 0)
            items[index] = renamed;
        else
            items.Add(renamed);

        items.RemoveAll(other => !ReferenceEquals(other, renamed) && HasName(other, newName));
    }

    /// <summary>Writes the presets to disk.</summary>
    /// <returns><c>true</c> when the store was written.</returns>
    public bool SaveItems() => Write(null);

    // Writes the store after an edit of Items. The edit is made again here, to the presets the file holds by then,
    // and those are written. Without an edit Items are written as they are.
    private bool Write(Action<List<DockLayoutPresetItem>>? edit)
    {
        // Never overwrite a file we failed to read; a transient IO error would wipe every preset.
        if (!_isRestored)
            return false;

        try
        {
            string filePath = FilePath;

            // Held from the read of the file to its replacement, so that the other instance's save cannot fall
            // between the two and be lost.
            using FileStream? fileLock = ConfigurationFileLock.TryAcquire(filePath);

            IReadOnlyList<DockLayoutPresetItem> items = _items;
            if (edit is not null && ReadCurrent(filePath) is { } current)
            {
                edit(current);
                items = current;
            }

            var array = new JsonArray();
            foreach (DockLayoutPresetItem item in items)
            {
                array.Add(DockLayoutPresetItem.ToJson(item));
            }

            array.JsonSave(filePath);
            _logger.LogInformation("Saved {Count} dock layout presets to file: {FilePath}", items.Count, filePath);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An exception has occurred while saving dock layout presets.");
            return false;
        }
    }

    // The presets the file holds now, for a save to change. Null when there is no file or it cannot be read as a
    // list of presets, and the save then writes Items.
    private List<DockLayoutPresetItem>? ReadCurrent(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
                return null;

            using FileStream stream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return JsonNode.Parse(stream) is JsonArray jsonArray ? ReadItems(jsonArray) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The presets of a store file. An entry that is no preset is dropped, and so is a second one of a name.
    private List<DockLayoutPresetItem> ReadItems(JsonArray jsonArray)
    {
        var items = new List<DockLayoutPresetItem>(jsonArray.Count);
        foreach (JsonNode? jsonItem in jsonArray)
        {
            if (jsonItem is null)
                continue;
            DockLayoutPresetItem? item = DockLayoutPresetItem.FromJson(jsonItem, _logger);
            if (item is not null && !items.Exists(other => HasName(other, item.Name.Value)))
            {
                items.Add(item);
            }
        }

        return items;
    }

    private void RestoreItems()
    {
        string filePath = FilePath;
        try
        {
            if (!File.Exists(filePath))
            {
                _isRestored = true;
                return;
            }

            // Read-only: applying a layout needs no write access, so a read-only preset file must
            // still load rather than throwing before it is parsed.
            using FileStream stream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            JsonNode? jsonNode = JsonNode.Parse(stream);
            if (jsonNode is not JsonArray jsonArray)
            {
                _logger.LogWarning("Invalid JSON format in dock layout preset file: {FilePath}", filePath);
                MarkUnusableFileRestored();
                return;
            }

            _items.Clear();
            _items.EnsureCapacity(jsonArray.Count);
            foreach (DockLayoutPresetItem item in ReadItems(jsonArray))
            {
                _items.Add(item);
            }

            _isRestored = true;
            _logger.LogInformation(
                "Restored {Count} dock layout presets from file: {FilePath}",
                _items.Count,
                filePath
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An exception has occurred while restoring dock layout presets.");
            if (ex is JsonException)
            {
                // Unparsable content, not a transient IO fault — the same dead end as a non-array
                // root, so recover the same way instead of wedging every later save.
                MarkUnusableFileRestored();
            }
        }
    }

    // A file we can read but never use is not worth protecting: leaving _isRestored false would
    // make every later save a silent no-op.
    private void MarkUnusableFileRestored()
    {
        _items.Clear();
        _isRestored = true;
    }
}
