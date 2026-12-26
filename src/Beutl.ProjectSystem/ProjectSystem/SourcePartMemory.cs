using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Serialization;

namespace Beutl.ProjectSystem;

// What a scene remembers of the source files whose parts are elements of their own: for each file, the parts that the scene has had
// an element for, or has read from the file, and what was last read of it. Whoever makes the elements of such a file does not make one
// for a part that is remembered and that no element holds, which was deleted. What was last read is theirs to say, and is kept without
// being looked into. The scene file holds them under "SourceParts" and "SourceReadings", with each path written as the scene writes its
// other file references, and holds nothing while there is nothing to remember. A change of it is not a step of history: what undo
// brings back is the element.
internal sealed class SourcePartMemory
{
    internal const string SceneProperty = "SourceParts";

    internal const string ReadingsProperty = "SourceReadings";

    // By the full path of the source file, which is compared as the file system compares names.
    private static readonly StringComparer s_paths =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private readonly Dictionary<string, HashSet<string>> _parts = new(s_paths);
    private readonly Dictionary<string, JsonNode> _readings = new(s_paths);

    public IReadOnlyCollection<string> Paths => _parts.Keys;

    public bool Contains(string path, string part) =>
        _parts.TryGetValue(Path.GetFullPath(path), out HashSet<string>? parts) && parts.Contains(part);

    public void Add(string path, string part)
    {
        string full = Path.GetFullPath(path);
        if (!_parts.TryGetValue(full, out HashSet<string>? parts))
        {
            _parts[full] = parts = new HashSet<string>(StringComparer.Ordinal);
        }

        parts.Add(part);
    }

    // Replaces what is remembered of a file with what it holds now, which forgets the parts that have left it.
    public void Set(string path, IEnumerable<string> parts)
    {
        string full = Path.GetFullPath(path);
        var set = new HashSet<string>(parts, StringComparer.Ordinal);
        if (set.Count == 0)
        {
            _parts.Remove(full);
        }
        else
        {
            _parts[full] = set;
        }
    }

    // What was last read of a file, as a copy of its own; null when nothing is remembered.
    public JsonNode? ReadingOf(string path) => _readings.GetValueOrDefault(Path.GetFullPath(path))?.DeepClone();

    // Keeps what was last read of a file, in place of what was kept of it before.
    public void Remember(string path, JsonNode? reading)
    {
        string full = Path.GetFullPath(path);
        if (reading is null)
        {
            _readings.Remove(full);
        }
        else
        {
            _readings[full] = reading.DeepClone();
        }
    }

    // Forgets a file, and returns the parts that were remembered of it; null when none were.
    public IReadOnlyCollection<string>? Remove(string path)
    {
        string full = Path.GetFullPath(path);
        _readings.Remove(full);
        return _parts.Remove(full, out HashSet<string>? parts) ? parts : null;
    }

    // A file that has moved takes what is remembered of it along.
    public void Move(Uri from, Uri to)
    {
        if (!from.IsFile || !to.IsFile)
        {
            return;
        }

        JsonNode? reading = ReadingOf(from.LocalPath);
        if (Remove(from.LocalPath) is { } parts)
        {
            foreach (string part in parts)
            {
                Add(to.LocalPath, part);
            }
        }

        if (reading is not null)
        {
            Remember(to.LocalPath, reading);
        }
    }

    // Keeps only what is remembered of the files below a folder, for a copy of a project that must not name the files of this machine.
    public void KeepOnlyBelow(string folder)
    {
        foreach (
            string path in _parts
                .Keys.Union(_readings.Keys, s_paths)
                .Where(path => !FilePathComparison.IsSameOrDescendant(folder, path))
                .ToArray()
        )
        {
            _parts.Remove(path);
            _readings.Remove(path);
        }
    }

    // Takes the parts that another copy of the scene remembers of each file that it knows, as when the scene is read again from its files.
    public void CopyPartsFrom(SourcePartMemory other)
    {
        foreach ((string path, HashSet<string> parts) in other._parts)
        {
            _parts[path] = new HashSet<string>(parts, StringComparer.Ordinal);
        }
    }

    // Takes what that copy last read of each file along with its elements, which follow it: where it knows a file and has not remembered
    // a reading of it, none holds here either.
    public void CopyReadingsFrom(SourcePartMemory other)
    {
        foreach (string path in other._parts.Keys)
        {
            _readings.Remove(path);
        }

        foreach ((string path, JsonNode reading) in other._readings)
        {
            _readings[path] = reading.DeepClone();
        }
    }

    public void Write(ICoreSerializationContext context)
    {
        if (_parts.Count > 0)
        {
            context.SetValue(
                SceneProperty,
                ByReference(_parts, context.BaseUri, parts => new JsonArray([
                    .. parts.Order(StringComparer.Ordinal).Select(part => (JsonNode?)JsonValue.Create(part)),
                ]))
            );
        }

        if (_readings.Count > 0)
        {
            context.SetValue(ReadingsProperty, ByReference(_readings, context.BaseUri, reading => reading.DeepClone()));
        }
    }

    private static JsonObject ByReference<T>(Dictionary<string, T> byPath, Uri? baseUri, Func<T, JsonNode> write)
    {
        var json = new JsonObject();
        foreach (
            (string reference, T value) in byPath
                .Select(pair => (Reference: ToReference(pair.Key, baseUri), pair.Value))
                .OrderBy(pair => pair.Reference, StringComparer.Ordinal)
        )
        {
            json[reference] = write(value);
        }

        return json;
    }

    // An entry that does not say what is expected of it is left out: the memory only keeps deleted elements from coming back and gives
    // a later reading what to compare with, and the scene opens without it.
    public void Read(ICoreSerializationContext context)
    {
        _parts.Clear();
        _readings.Clear();
        foreach ((string path, JsonNode? value) in Entries(context, SceneProperty))
        {
            if (value is not JsonArray array)
            {
                continue;
            }

            foreach (JsonValue item in array.OfType<JsonValue>())
            {
                if (item.TryGetValue(out string? part))
                {
                    Add(path, part);
                }
            }
        }

        foreach ((string path, JsonNode? value) in Entries(context, ReadingsProperty))
        {
            if (value is JsonObject)
            {
                Remember(path, value);
            }
        }
    }

    // The entries of a property whose keys are references of files, with the path that each names.
    private static IEnumerable<(string Path, JsonNode? Value)> Entries(
        ICoreSerializationContext context,
        string property
    )
    {
        if (context.GetValue<JsonNode>(property) is not JsonObject json)
        {
            yield break;
        }

        foreach ((string reference, JsonNode? value) in json)
        {
            Uri uri;
            try
            {
                uri = UriHelper.ResolvePersistedReference(reference, context.BaseUri);
            }
            catch (JsonException)
            {
                continue;
            }

            if (uri.IsFile)
            {
                yield return (uri.LocalPath, value);
            }
        }
    }

    private static string ToReference(string path, Uri? baseUri) =>
        UriHelper.ToPersistedReference(UriHelper.ToSerializedUri(UriHelper.CreateFromPath(path), baseUri));
}
