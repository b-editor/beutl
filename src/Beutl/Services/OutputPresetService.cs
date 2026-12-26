using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Editor.Components.OutputTab;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

public sealed class OutputPresetService : IOutputPresetStore
{
    // The presets that earlier versions of Beutl made, beside those with a PresetKey. The purposes of the export panel and the
    // color among its details say the same, so they are kept in the file for those versions and not offered.
    private static readonly string[] s_formerDefaults = ["High Quality", "Medium Quality", "Low Quality", "HDR10 (PQ)", "HLG"];

    // The key that the export panel gives to every preset that it saves.
    internal const string FileExtensionKey = "FileExtension";

    internal const string FileName = "output-presets.json";

    public static readonly OutputPresetService Instance = new();
    private readonly CoreList<OutputPresetItem> _items = [];
    // The entries of the file that did not load, such as a preset of an extension that is not installed here, each with
    // its place among the file's entries. They are written back as they are: a save here must not delete what another
    // PC, or this one after the extension is installed, can load.
    private readonly List<(int Index, JsonNode Entry)> _unloaded = [];
    // What a save tells this instance's edit from another instance's by (#5235); MergeIntoFile says how.
    // The baseline is memory's entries when this instance last read or wrote the file, so where memory differs from
    // it now, this instance has made an edit.
    private JsonArray _baseline = [];
    // The file's entries as this instance last read or wrote them, while memory holds all of them. Null when there
    // was no file to read, and once a save has kept another instance's entries in the file, which memory lacks.
    private JsonArray? _knownFile;

    private readonly string _filePath;
    private readonly ILogger _logger = Log.CreateLogger<OutputPresetService>();
    private bool _isRestored;

    private OutputPresetService()
        : this(Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), FileName))
    {
        try
        {
            // From here on settings sync goes through the presets in memory rather than the file.
            OutputPresetSyncStore.App.Attach(this);
        }
        catch (Exception ex)
        {
            // The presets must load whatever becomes of their sync.
            _logger.LogError(ex, "Could not attach the output presets to settings sync.");
        }
    }

    // Tests restore presets of their own.
    internal OutputPresetService(string filePath)
    {
        _filePath = filePath;
        RestoreItems();
    }

    public ICoreList<OutputPresetItem> Items => _items;

    // Whether an earlier version of Beutl made the preset, and not the user, who may give the same names.
    internal static bool IsBuiltIn(OutputPresetItem item)
        => item.PresetKey is not null || (s_formerDefaults.Contains(item.Name.Value) && !item.Json.ContainsKey(FileExtensionKey));

    // The ending of the files that the preset is for. One of an earlier version has it in the file that it was saved from.
    internal static string GetFileExtension(OutputPresetItem item)
    {
        if (item.Json.TryGetPropertyValueAsJsonValue(FileExtensionKey, out string? extension)) return extension;

        return item.Json.TryGetPropertyValueAsJsonValue(OutputPresetSyncStore.DestinationFileProperty, out string? file)
               && Path.GetExtension(file) is { Length: > 1 } ending
            ? ending.ToLowerInvariant()
            : ".mp4";
    }

    // Raised after SaveItems wrote the presets, which every edit of the user's ends with: the view changes Items and
    // then saves. Settings sync (#5191) finds the edit from it; ReplaceEntries does not raise it.
    internal event Action? Saved;

    public void SaveItems()
    {
        if (WriteItems())
        {
            Saved?.Invoke();
        }
    }

    // False when the file was not read, and is therefore not written.
    private bool WriteItems()
    {
        if (!_isRestored) return false;

        JsonArray memory = ToEntries();

        // Another Beutl instance on this home saves the same file (#5235). Held from the read of the file to its
        // replacement, so that the other's save cannot fall between the two and be lost.
        using FileStream? fileLock = ConfigurationFileLock.TryAcquire(_filePath);

        JsonArray? merged = MergeIntoFile(memory);
        (merged ?? memory).JsonSave(_filePath);

        // Only a write that succeeded leaves the file holding this, for the next save to compare with.
        _baseline = memory;
        // After a merge the file has presets that memory does not, so no later save may take the file for memory's
        // own and write memory over it.
        _knownFile = merged is null ? memory : null;
        _logger.LogInformation("Saved {Count} OutputPresetItem to file: {FilePath}", _items.Count, _filePath);
        return true;
    }

    // What a save writes in place of the whole memory when another instance has written the file since this one last
    // read or wrote it: the file's entries with this instance's edit. An instance holds the presets it loaded and
    // never takes in the other's, so writing its memory would undo what the other added, changed or removed.
    //
    // Null to write the whole memory, as every save did before: when the file still is what this instance read or
    // wrote, so nobody else wrote it, and when there is no file to find another instance's presets in, or none that
    // can be read.
    private JsonArray? MergeIntoFile(JsonArray memory)
    {
        try
        {
            if (!File.Exists(_filePath)) return null;

            JsonArray? file;
            using (var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                file = JsonNode.Parse(stream) as JsonArray;
            }

            if (file is null || (_knownFile is { } known && SettingsSyncJson.DeepEquals(file, known)))
            {
                return null;
            }

            return OutputPresetFileMerge.Apply(file, _baseline, memory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // A JSON object reads its members on first use, which throws an ArgumentException for a repeated key.
            // What another writer left in the file must not fail a save.
            _logger.LogWarning(ex, "Could not read the output preset file to keep what another instance saved: {FilePath}", _filePath);
            return null;
        }
    }

    // The file's entries: the presets, and among them the entries that did not load, each where the file had it.
    private JsonArray ToEntries()
    {
        var entries = new List<JsonNode?>(_items.Count + _unloaded.Count);
        foreach (OutputPresetItem item in _items)
        {
            entries.Add(OutputPresetItem.ToJson(item));
        }

        foreach ((int index, JsonNode entry) in _unloaded)
        {
            entries.Insert(Math.Min(index, entries.Count), entry.DeepClone());
        }

        return new JsonArray([.. entries]);
    }

    // The file's entries as this process has them, or null when the file could not be read.
    internal JsonArray? ReadEntries()
    {
        return _isRestored ? ToEntries() : null;
    }

    // Replaces the file's entries with those settings sync made of them: saved and shown as an edit's are, but not
    // raised as one, which would send them back. A preset whose entry did not change stays the same object, so a list
    // showing it keeps its selection. False, and nothing changes, when the file could not be written.
    internal bool ReplaceEntries(JsonArray entries)
    {
        if (!_isRestored) return false;

        OutputPresetItem[] previousItems = [.. _items];
        (int Index, JsonNode Entry)[] previousUnloaded = [.. _unloaded];
        var reusable = previousItems.Select(item => (Item: item, Json: OutputPresetItem.ToJson(item))).ToList();
        var items = new List<OutputPresetItem>(entries.Count);
        var unloaded = new List<(int Index, JsonNode Entry)>();
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i] is not { } entry) continue;

            int index = reusable.FindIndex(pair => SettingsSyncJson.DeepEquals(pair.Json, entry));
            OutputPresetItem? item = null;
            // An entry that did not load when the file was read is not tried again, which would only log it again.
            if (index < 0 && !previousUnloaded.Any(pair => SettingsSyncJson.DeepEquals(pair.Entry, entry)))
            {
                item = OutputPresetItem.FromJson(entry.DeepClone(), _logger);
            }

            if (item != null)
            {
                // An entry may differ from a preset here only in how it is written, such as by a type's former name.
                JsonNode loaded = OutputPresetItem.ToJson(item);
                index = reusable.FindIndex(pair => SettingsSyncJson.DeepEquals(pair.Json, loaded));
            }

            if (index >= 0)
            {
                items.Add(reusable[index].Item);
                reusable.RemoveAt(index);
            }
            else if (item != null)
            {
                items.Add(item);
            }
            else
            {
                unloaded.Add((i, entry.DeepClone()));
            }
        }

        if (items.SequenceEqual(previousItems)
            && unloaded.Count == previousUnloaded.Length
            && unloaded.Zip(previousUnloaded).All(pair => pair.First.Index == pair.Second.Index
                                                          && SettingsSyncJson.DeepEquals(pair.First.Entry, pair.Second.Entry)))
        {
            return true;
        }

        SetEntries(items, unloaded);
        try
        {
            if (WriteItems()) return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An exception has occurred while saving the synced output presets.");
        }

        SetEntries(previousItems, previousUnloaded);
        return false;
    }

    private void SetEntries(IReadOnlyList<OutputPresetItem> items, IReadOnlyList<(int Index, JsonNode Entry)> unloaded)
    {
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (!items.Contains(_items[i]))
            {
                _items.RemoveAt(i);
            }
        }

        for (int i = 0; i < items.Count; i++)
        {
            if (i < _items.Count && ReferenceEquals(_items[i], items[i])) continue;

            int index = _items.IndexOf(items[i]);
            if (index >= 0)
            {
                _items.Move(index, i);
            }
            else
            {
                _items.Insert(i, items[i]);
            }
        }

        _unloaded.Clear();
        _unloaded.AddRange(unloaded);
    }

    public void RestoreItems()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                _logger.LogWarning("Output preset file not found: {FilePath}", _filePath);
                _isRestored = true;
                return;
            }

            // Share delete too: another instance's save replaces the file with File.Move(overwrite: true), which
            // Windows refuses while a read-only handle without delete sharing is open.
            using FileStream stream = new FileStream(
                _filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var jsonNode = JsonNode.Parse(stream);
            if (jsonNode is not JsonArray jsonArray)
            {
                _logger.LogWarning("Invalid JSON format in output preset file: {FilePath}", _filePath);
                return;
            }

            // A copy, since a preset that loads keeps the JSON it is read from, and may change it.
            var fileAsRead = (JsonArray)jsonArray.DeepClone();

            _items.Clear();
            _unloaded.Clear();

            _items.EnsureCapacity(jsonArray.Count);

            for (int i = 0; i < jsonArray.Count; i++)
            {
                JsonNode? jsonItem = jsonArray[i];
                if (jsonItem == null) continue;

                var item = OutputPresetItem.FromJson(jsonItem, _logger);
                if (item != null)
                {
                    _items.Add(item);
                }
                else
                {
                    _unloaded.Add((i, jsonItem.DeepClone()));
                }
            }

            // Only a file that was read may be written, or a file that is broken would be replaced by an empty one.
            _isRestored = true;
            _baseline = ToEntries();
            _knownFile = fileAsRead;
            _logger.LogInformation("Restored {Count} OutputPresetItem from file: {FilePath}", _items.Count, _filePath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An exception has occurred while restoring output preset file.");
        }
    }
}
