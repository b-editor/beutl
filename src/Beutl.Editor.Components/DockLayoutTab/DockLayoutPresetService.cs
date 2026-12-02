using System.Text.Json;
using System.Text.Json.Nodes;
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
        return new JsonObject
        {
            [nameof(Name)] = item.Name.Value,
            [nameof(Layout)] = item.Layout.DeepClone(),
        };
    }

    public static DockLayoutPresetItem? FromJson(JsonNode json, ILogger logger)
    {
        try
        {
            if (json[nameof(Name)] is not JsonValue nameValue
                || !nameValue.TryGetValue(out string? name)
                || string.IsNullOrWhiteSpace(name))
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

    private string FilePath => _filePathOverride
                               ?? Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "dock-layout-presets.json");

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
            if (!SaveItems())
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
        if (!SaveItems())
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
        if (index < 0) return false;

        _items.RemoveAt(index);
        if (!SaveItems())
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
        if (newName.Length == 0) return false;
        if (!_items.Contains(item)) return false;
        if (Find(newName) is { } other && !ReferenceEquals(other, item)) return false;

        // The name is put back when the store cannot be written.
        string previousName = item.Name.Value;
        item.Name.Value = newName;
        if (SaveItems())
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
    // a list showing it keeps it. False, and nothing changes, when the store could not be written.
    internal bool ReplaceItems(IReadOnlyList<DockLayoutPresetItem> items)
    {
        DockLayoutPresetItem[] previous = [.. _items];
        Reconcile(items);
        if (SaveItems()) return true;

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
            if (i < _items.Count && ReferenceEquals(_items[i], target[i])) continue;

            int index = _items.IndexOf(target[i]);
            if (index >= 0)
                _items.Move(index, i);
            else
                _items.Insert(i, target[i]);
        }
    }

    public DockLayoutPresetItem? Find(string name)
    {
        return _items.FirstOrDefault(
            i => string.Equals(i.Name.Value, name.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public bool Exists(string name) => Find(name) is not null;

    /// <summary>Writes the presets to disk.</summary>
    /// <returns><c>true</c> when the store was written.</returns>
    public bool SaveItems()
    {
        // Never overwrite a file we failed to read; a transient IO error would wipe every preset.
        if (!_isRestored) return false;

        try
        {
            var array = new JsonArray();
            foreach (DockLayoutPresetItem item in _items)
            {
                array.Add(DockLayoutPresetItem.ToJson(item));
            }

            array.JsonSave(FilePath);
            _logger.LogInformation(
                "Saved {Count} dock layout presets to file: {FilePath}", _items.Count, FilePath);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An exception has occurred while saving dock layout presets.");
            return false;
        }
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
            foreach (JsonNode? jsonItem in jsonArray)
            {
                if (jsonItem is null) continue;
                DockLayoutPresetItem? item = DockLayoutPresetItem.FromJson(jsonItem, _logger);
                if (item is not null && !Exists(item.Name.Value))
                {
                    _items.Add(item);
                }
            }

            _isRestored = true;
            _logger.LogInformation(
                "Restored {Count} dock layout presets from file: {FilePath}", _items.Count, filePath);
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
