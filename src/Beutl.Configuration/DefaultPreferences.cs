// https://github.com/AvaloniaUI/Avalonia.Essentials/blob/main/src/Preferences/Preferences.uwp.cs

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Configuration;

public sealed class DefaultPreferences : IPreferences
{
    private static readonly Type[] s_supportedTypes =
    [
        typeof(bool),
        typeof(char),
        typeof(sbyte),
        typeof(byte),
        typeof(short),
        typeof(ushort),
        typeof(int),
        typeof(uint),
        typeof(long),
        typeof(ulong),
        typeof(float),
        typeof(double),
        typeof(decimal),
        typeof(DateTime),
        typeof(string),
    ];

    private readonly ConcurrentDictionary<string, string> _preferences = new();
    private readonly string _filePath;
    // Keeps the threads of this process out of each other's read and write of the file. The lock file alone does not:
    // a Store goes on without it when it cannot be taken.
    private readonly object _storeGate = new();

    public DefaultPreferences(string filePath)
    {
        _filePath = filePath;
        Load();
    }

    // False when the file is there but could not be read: this instance started empty and never writes over it.
    internal bool CanSave { get; private set; } = true;

    // Raised with the key after Set saved it, on the thread that called Set. Settings sync (#5190) records the pinned
    // items from it; SetWithoutNotifying does not raise it.
    internal event Action<string>? Edited;

    public void Set<T>(string key, T value)
    {
        CheckIsSupportedType<T>();

        Store(key, value is null ? null : string.Format(CultureInfo.InvariantCulture, "{0}", value));
        Edited?.Invoke(key);
    }

    // Writes a value settings sync brought from another environment: saved as Set saves it, but not raised as an edit,
    // which would send it back. Null removes the key.
    internal void SetWithoutNotifying(string key, string? value)
    {
        Store(key, value);
    }

    private void Store(string key, string? value)
    {
        lock (_storeGate)
        {
            if (value is null)
                _preferences.TryRemove(key, out _);
            else
                _preferences[key] = value;

            if (!CanSave)
                return;

            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);

            // Another Beutl instance on this home has a store on the same file (#5090). Held from the read of the
            // file to its replacement, so that the other's Store cannot fall between the two and be lost.
            using FileStream? fileLock = ConfigurationFileLock.TryAcquire(_filePath);

            // The other instance may have stored other keys since this one read the file, so only this key changes
            // in the file as it is now. Its keys are not taken into memory: what this instance shows stays as it is.
            if (ReadFile() is { } saved)
            {
                if (value is null)
                    saved.Remove(key);
                else
                    saved[key] = value;

                Write(saved);
            }
            else
            {
                Write(_preferences);
            }
        }
    }

    public T Get<T>(string key, T defaultValue)
    {
        CheckIsSupportedType<T>();

        if (_preferences.TryGetValue(key, out string? value) && value is not null)
        {
            try
            {
                return (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
            }
            catch (FormatException)
            {
            }
        }

        return defaultValue;
    }

    private void Load()
    {
        if (!File.Exists(_filePath))
            return;

        try
        {
            using FileStream stream = File.OpenRead(_filePath);

            Dictionary<string, string>? readPreferences = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);

            if (readPreferences != null)
            {
                _preferences.Clear();
                foreach (KeyValuePair<string, string> pair in readPreferences)
                    _preferences.TryAdd(pair.Key, pair.Value);
            }
        }
        catch (JsonException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CanSave = false;
            Log.CreateLogger<DefaultPreferences>()
                .LogWarning(ex, "Could not read the preferences, so they are not saved this session.");
        }
    }

    // The preferences as the file has them now. Null when there is no file or it cannot be read, and a Store then
    // writes the ones this instance holds.
    private Dictionary<string, string>? ReadFile()
    {
        try
        {
            if (!File.Exists(_filePath))
                return null;

            using FileStream stream = File.OpenRead(_filePath);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Write(IDictionary<string, string> preferences)
    {
        JsonSerializer.SerializeToNode(preferences)!.JsonSave(_filePath);
    }

    internal static void CheckIsSupportedType<T>()
    {
        Type type = typeof(T);
        if (!s_supportedTypes.Contains(type))
        {
            throw new NotSupportedException($"Preferences using '{type}' type is not supported");
        }
    }
}
