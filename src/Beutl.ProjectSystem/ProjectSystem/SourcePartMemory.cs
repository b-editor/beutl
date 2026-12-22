using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Serialization;

namespace Beutl.ProjectSystem;

// What a scene remembers of the source files whose parts are elements of their own: for each file, the parts that the scene has had
// an element for, or has read from the file. Whoever makes the elements of such a file does not make one for a part that is remembered
// and that no element holds, which was deleted. The scene file holds it under "SourceParts", with each path written as the scene writes
// its other file references, and holds nothing while there is nothing to remember. A change of it is not a step of history: what undo
// brings back is the element.
internal sealed class SourcePartMemory
{
    internal const string SceneProperty = "SourceParts";

    // By the full path of the source file, which is compared as the file system compares names.
    private readonly Dictionary<string, HashSet<string>> _parts = new(
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public IReadOnlyCollection<string> Paths => _parts.Keys;

    public bool Contains(string path, string part)
        => _parts.TryGetValue(Path.GetFullPath(path), out HashSet<string>? parts) && parts.Contains(part);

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

    // Forgets a file, and returns what was remembered of it; null when nothing was.
    public IReadOnlyCollection<string>? Remove(string path)
        => _parts.Remove(Path.GetFullPath(path), out HashSet<string>? parts) ? parts : null;

    // A file that has moved takes what is remembered of it along.
    public void Move(Uri from, Uri to)
    {
        if (from.IsFile && to.IsFile && Remove(from.LocalPath) is { } parts)
        {
            foreach (string part in parts)
            {
                Add(to.LocalPath, part);
            }
        }
    }

    // Keeps only what is remembered of the files below a folder, for a copy of a project that must not name the files of this machine.
    public void KeepOnlyBelow(string folder)
    {
        foreach (string path in _parts.Keys.Where(path => !FilePathComparison.IsSameOrDescendant(folder, path)).ToArray())
        {
            _parts.Remove(path);
        }
    }

    // Takes what another copy of the scene remembers of each file that it knows, as when the scene is read again from its files.
    public void CopyFrom(SourcePartMemory other)
    {
        foreach ((string path, HashSet<string> parts) in other._parts)
        {
            _parts[path] = new HashSet<string>(parts, StringComparer.Ordinal);
        }
    }

    public void Write(ICoreSerializationContext context)
    {
        if (_parts.Count == 0)
        {
            return;
        }

        var json = new JsonObject();
        foreach ((string reference, HashSet<string> parts) in _parts
                     .Select(pair => (Reference: ToReference(pair.Key, context.BaseUri), pair.Value))
                     .OrderBy(pair => pair.Reference, StringComparer.Ordinal))
        {
            json[reference] = new JsonArray([.. parts.Order(StringComparer.Ordinal).Select(part => (JsonNode?)JsonValue.Create(part))]);
        }

        context.SetValue(SceneProperty, json);
    }

    // An entry that does not say what is expected of it is left out: the memory only keeps deleted elements from coming back, and the
    // scene opens without it.
    public void Read(ICoreSerializationContext context)
    {
        _parts.Clear();
        if (context.GetValue<JsonNode>(SceneProperty) is not JsonObject json)
        {
            return;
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

            if (!uri.IsFile || value is not JsonArray array)
            {
                continue;
            }

            foreach (JsonValue item in array.OfType<JsonValue>())
            {
                if (item.TryGetValue(out string? part))
                {
                    Add(uri.LocalPath, part);
                }
            }
        }
    }

    private static string ToReference(string path, Uri? baseUri)
        => UriHelper.ToPersistedReference(UriHelper.ToSerializedUri(UriHelper.CreateFromPath(path), baseUri));
}
