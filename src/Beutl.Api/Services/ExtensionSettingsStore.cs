using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Extensibility;
using Beutl.JsonDiscriminator;
using Beutl.Serialization;

namespace Beutl.Api.Services;

public sealed class ExtensionSettingsStore
{
    private const string FileName = "extensionsSettings.json";
    private readonly string? _fileName;
    // Whether _json was read from the file. A save then changes the file as it is by then (#5235), and otherwise
    // replaces it with _json.
    private readonly bool _readFromFile;
    // The file is read once into _json, which every save changes. Extensions load on one thread while settings sync
    // sets the settings of those already loaded on another (#5194), so every use of it takes this.
    private readonly object _gate = new();
    private JsonObject _json = [];

    public ExtensionSettingsStore()
        : this(Path.Combine(Helper.AppRoot, FileName))
    {
    }

    // The settings of another home than this process's: a test's.
    internal ExtensionSettingsStore(string fileName)
    {
        _fileName = fileName;
        _readFromFile = true;
        RestoreAll();
    }

    // Test seam: start from the given JSON and optionally skip writing extensionsSettings.json.
    internal ExtensionSettingsStore(JsonObject json, bool persist)
    {
        _json = json;
        _fileName = persist ? Path.Combine(Helper.AppRoot, FileName) : null;
    }

    // Writes the settings after those under key were set in _json.
    private void SaveAll(string key, JsonObject settings)
    {
        if (_fileName is null) return;

        if (!_readFromFile)
        {
            _json.JsonSave(_fileName);
            return;
        }

        // Another Beutl instance on this home has a store on the same file (#5235). Held from the read of the file
        // to its replacement, so that the other's save cannot fall between the two and be lost.
        using FileStream? fileLock = ConfigurationFileLock.TryAcquire(_fileName);

        // The other instance may have saved other extensions' settings since this one read the file, so only this
        // extension's settings change in the file as it is now. The others' are not taken into _json: what this
        // instance's extensions read stays as it is.
        if (JsonObjectFile.TryRead(_fileName) is { } current)
        {
            // A copy: a node has one parent, and _json keeps settings.
            current[key] = settings.DeepClone();
            current.JsonSave(_fileName);
        }
        else
        {
            _json.JsonSave(_fileName);
        }
    }

    private void RestoreAll()
    {
        if (JsonHelper.JsonRestore(_fileName!) is JsonObject obj)
        {
            _json = obj;
        }
    }

    public void Restore(Extension extension, ExtensionSettings settings)
    {
        JsonObject? saved;
        lock (_gate)
        {
            // A copy, so that the settings are read outside the lock: reading them raises the settings' own events.
            saved = FindSaved(extension.GetType())?.DeepClone() as JsonObject;
        }

        if (saved is not null)
        {
            CoreSerializer.PopulateFromJsonObject(settings, saved);
        }
    }

    public void Save(Extension extension, ExtensionSettings settings)
    {
        string key = extension.GetType().FullName!;
        JsonObject json = CoreSerializer.SerializeToJsonObject(settings);
        lock (_gate)
        {
            _json[key] = json;

            SaveAll(key, json);
        }
    }

    // Restores the extension's settings and saves them from then on when they change. False when it has none.
    internal bool Attach(Extension extension)
    {
        if (extension.Settings is not { } settings)
            return false;

        Restore(extension, settings);
        EventHandler handler = (_, _) => Save(extension, settings);
        extension.SettingsChangedHandler = handler;
        settings.ConfigurationChanged += handler;
        return true;
    }

    internal static void Detach(Extension extension)
    {
        if (extension.Settings is { } settings && extension.SettingsChangedHandler is { } handler)
        {
            settings.ConfigurationChanged -= handler;
            extension.SettingsChangedHandler = null;
        }
    }

    // The settings saved under the extension type's full name or, when there are none, under one of its former
    // names (FormerPersistedNameAttribute), so a renamed or moved extension keeps its settings. Saving writes the
    // current name.
    private JsonObject? FindSaved(Type extensionType)
    {
        if (_json.TryGetPropertyValue(extensionType.FullName!, out JsonNode? current))
        {
            return current as JsonObject;
        }

        foreach (FormerTypeName former in TypeFormat.GetFormerNames(extensionType))
        {
            if (_json[former.FullName] is JsonObject saved)
            {
                return saved;
            }
        }

        return null;
    }
}
