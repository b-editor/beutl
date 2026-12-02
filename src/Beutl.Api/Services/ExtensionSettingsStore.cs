using System.Text.Json.Nodes;
using Beutl.Extensibility;
using Beutl.JsonDiscriminator;
using Beutl.Serialization;

namespace Beutl.Api.Services;

public sealed class ExtensionSettingsStore
{
    private const string FileName = "extensionsSettings.json";
    private readonly string? _fileName;
    // The file is read once and written whole from here. Extensions load on one thread while settings sync sets the
    // settings of those already loaded on another (#5194), so every use of it takes this.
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
        RestoreAll();
    }

    // Test seam: start from the given JSON and optionally skip writing extensionsSettings.json.
    internal ExtensionSettingsStore(JsonObject json, bool persist)
    {
        _json = json;
        _fileName = persist ? Path.Combine(Helper.AppRoot, FileName) : null;
    }

    private void SaveAll()
    {
        if (_fileName is null) return;

        _json.JsonSave(_fileName);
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
        Type extensionType = extension.GetType();
        JsonObject json = CoreSerializer.SerializeToJsonObject(settings);
        lock (_gate)
        {
            _json[extensionType.FullName!] = json;

            SaveAll();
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
