using System.Reflection;
using System.Text.Json.Nodes;
using Beutl.Editor;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;

namespace Beutl.AgentHost;

// Touched holds the Ids of all that the turn's edits went to, or is null when that is not known. The texts are those of the scene's HTML
// compositions, by their paths.
internal sealed record AgentTurnSceneCapture(
    HistoryManager History, SceneSnapshot.SceneCapture Before, SceneSnapshot.SceneCapture After, IReadOnlySet<Guid>? Touched,
    IReadOnlyDictionary<string, string>? HtmlBefore = null, IReadOnlyDictionary<string, string>? HtmlAfter = null);

// A scene as it was before a turn edited it and as the turn left it, and what differs. That is told as the version control
// feature tells the changes between two versions of a scene.
internal sealed class AgentTurnScene
{
    private readonly SceneSnapshot.PackedCapture _before;
    private readonly SceneSnapshot.PackedCapture _after;
    private readonly IReadOnlyDictionary<string, string> _htmlBefore;
    private readonly IReadOnlyDictionary<string, string> _htmlAfter;

    // Takes a while for a large scene, on any thread. It takes over the capture.
    public AgentTurnScene(AgentTurnSceneCapture capture)
    {
        _before = new SceneSnapshot.PackedCapture(capture.Before);
        _after = new SceneSnapshot.PackedCapture(capture.After);
        _htmlBefore = capture.HtmlBefore ?? new Dictionary<string, string>();
        _htmlAfter = capture.HtmlAfter ?? new Dictionary<string, string>();
        // Unpacked, the values compare as those that are read from a file.
        JsonObject after = _after.Unpack().Scene;
        FrameSize = PersistedJson.TryReadValue(after[nameof(Scene.FrameSize)], typeof(PixelSize), out object? size) && size is PixelSize frame
            ? frame : new PixelSize(16, 9);
        Changes = Compare(_before.Unpack().Scene, after, capture.Touched);
    }

    // A text that the turn has not changed is that of the file, which is there anyway.
    public long Size => _before.Size + (long)_after.Size
        + _htmlBefore.Where(HasOtherText).Sum(text => (text.Value.Length + (long)_htmlAfter[text.Key].Length) * sizeof(char));

    // As the turn left it.
    public PixelSize FrameSize { get; }

    // Its path is the Id of the scene.
    public SceneChanges Changes { get; }

    public Scene CopyBefore() => Copy(_before, _htmlBefore);

    public Scene CopyAfter() => Copy(_after, _htmlAfter);

    // The elements of the HTML compositions whose files the turn has changed.
    public IEnumerable<Element> FindWithOtherHtml(Scene copy)
        => copy.Children.Where(element => FindHtml(element).Any(source =>
            _htmlBefore.TryGetValue(source.Uri.LocalPath, out string? before) && HasOtherText(new(source.Uri.LocalPath, before))));

    private bool HasOtherText(KeyValuePair<string, string> before)
        => _htmlAfter.TryGetValue(before.Key, out string? after) && !string.Equals(before.Value, after, StringComparison.Ordinal);

    // The copy shows its HTML compositions as they were then. Their files can have been written since, also by the turn itself.
    private static Scene Copy(SceneSnapshot.PackedCapture capture, IReadOnlyDictionary<string, string> html)
    {
        Scene scene = SceneSnapshot.Materialize(capture.Unpack());
        foreach (IGrouping<string, HtmlSource> sources in FindHtml(scene).GroupBy(source => source.Uri.LocalPath))
        {
            if (!html.TryGetValue(sources.Key, out string? text) || IsInFile(sources.Key, text))
                continue;
            foreach (HtmlSource source in sources)
                source.Text = text;
        }
        return scene;
    }

    private static IEnumerable<HtmlSource> FindHtml(IHierarchical root)
        => root.EnumerateAllChildren<HtmlClip>().Select(clip => clip.Source.Value).OfType<HtmlSource>().Where(source => source is { HasUri: true, Uri.IsFile: true });

    private static bool IsInFile(string path, string text)
    {
        try
        {
            return string.Equals(File.ReadAllText(path), text, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static SceneChanges Compare(JsonObject before, JsonObject after, IReadOnlySet<Guid>? touched)
    {
        var oldElements = ReadElements(before);
        var newElements = ReadElements(after);
        var elements = new List<ElementChanges>();
        foreach (Guid id in newElements.Keys.Union(oldElements.Keys))
        {
            ElementFile? oldElement = oldElements.GetValueOrDefault(id);
            ElementFile? newElement = newElements.GetValueOrDefault(id);
            if (oldElement is not null && newElement is not null && PersistedJson.Equal(oldElement.Root, newElement.Root))
                continue;
            // The user, or another agent, can have edited the scene meanwhile.
            if (touched is not null && !new[] { oldElement, newElement }.OfType<ElementFile>().SelectMany(file => ObjectsOf(file.Root))
                    .Any(obj => touched.Contains(obj.Id)))
                continue;
            if (ElementChangeClassifier.Classify(oldElement, newElement) is { } changes)
                elements.Add(changes with { Items = Shorten(changes.Items, oldElement?.Root, newElement?.Root) });
        }

        PersistedJson.TryGetId(after, out Guid sceneId);
        var none = new ProjectFileSnapshot(new Dictionary<string, byte[]?>());
        var noFiles = new Dictionary<string, ElementFile>();
        var items = SceneChangeClassifier.Classify(before, after, "", new ElementFileLookup(none, none, noFiles, noFiles))
            .Where(item => touched?.Contains(sceneId) != false || (item.MarkerId is { } marker && touched.Contains(marker))
                || item.ObjectPath.Any(touched.Contains));
        return new SceneChanges(sceneId.ToString("D"), PersistedJson.GetString(after, nameof(Scene.Name)) ?? "", [.. items],
            [.. elements.OrderBy(element => element.Start).ThenBy(element => element.Layer)]);
    }

    private static Dictionary<Guid, ElementFile> ReadElements(JsonObject scene)
    {
        var elements = new Dictionary<Guid, ElementFile>();
        foreach (JsonObject element in (scene["Elements"] as JsonArray ?? []).OfType<JsonObject>())
        {
            // Where its file is says nothing about the element.
            element.Remove("Uri");
            if (PersistedJson.TryGetId(element, out Guid id))
                elements.TryAdd(id, new ElementFile("", id, element));
        }
        return elements;
    }

    private static IEnumerable<(Guid Id, JsonObject Json)> ObjectsOf(JsonNode? node)
    {
        IEnumerable<JsonNode?> children = node switch
        {
            JsonObject obj => obj.Select(member => member.Value),
            JsonArray array => array,
            _ => []
        };
        var below = children.SelectMany(ObjectsOf);
        return node is JsonObject json && PersistedJson.TryGetId(json, out Guid id) ? below.Prepend((id, json)) : below;
    }

    // Leaves out the name of the only object of the element, and joins what the property panel shows in one row, such as X and Y.
    private static IReadOnlyList<ProjectChange> Shorten(IReadOnlyList<ProjectChange> items, JsonObject? oldRoot, JsonObject? newRoot)
    {
        if (oldRoot is null || newRoot is null)
            return items;
        Guid? only = newRoot[nameof(Element.Objects)] is JsonArray { Count: 1 } objects && objects[0] is JsonObject obj
            && PersistedJson.TryGetId(obj, out Guid id) ? id : null;
        var oldObjects = ObjectsOf(oldRoot).DistinctBy(entry => entry.Id).ToDictionary(entry => entry.Id, entry => entry.Json);
        var newObjects = ObjectsOf(newRoot).DistinctBy(entry => entry.Id).ToDictionary(entry => entry.Id, entry => entry.Json);
        var joined = new HashSet<(Guid, string?)>();
        var result = new List<ProjectChange>();
        foreach (ProjectChange item in items)
        {
            ProjectChange change = item;
            if (Join(item, oldObjects, newObjects) is { } both)
            {
                if (!joined.Add((both.ObjectPath[^1], both.PropertyName)))
                    continue;
                change = both;
            }
            if (only is not null && change is { ObjectPath: [var first, ..], Path: { } path } && first == only)
            {
                int end = path.IndexOf(ElementChangeClassifier.PathSeparator, StringComparison.Ordinal);
                change = change with { Path = end < 0 ? null : path[(end + ElementChangeClassifier.PathSeparator.Length)..] };
            }
            result.Add(change);
        }
        return result;
    }

    private static ProjectChange? Join(ProjectChange item, Dictionary<Guid, JsonObject> oldObjects, Dictionary<Guid, JsonObject> newObjects)
    {
        if (item is not { Kind: ProjectChangeKind.PropertyChanged, ObjectPath: [.., var owner], PropertyName: { } name, Path: { } path }
            || !oldObjects.TryGetValue(owner, out var oldObject) || !newObjects.TryGetValue(owner, out var newObject)
            || PersistedType.Of(newObject, null).Type is not { } type)
            return null;
        foreach (PropertyInfo property in type.GetProperties())
        {
            if (property.GetCustomAttribute<CombinedEditorAttribute>() is not { } combined)
                continue;
            string[] members = combined.Third is { } third ? [property.Name, combined.Second, third] : [property.Name, combined.Second];
            if (!members.Contains(name) || ReadTogether(oldObject, members) is not { } oldValue
                || ReadTogether(newObject, members) is not { } newValue)
                continue;
            string title = combined.GetName() ?? PersistedMembers.DisplayName(type, property.Name);
            int parent = path.LastIndexOf(ElementChangeClassifier.PathSeparator, StringComparison.Ordinal);
            return item with
            {
                Title = ElementChangeClassifier.Format(Strings.VersionChange_ChangedFormat, title),
                Path = parent < 0 ? title : path[..(parent + ElementChangeClassifier.PathSeparator.Length)] + title,
                PropertyName = property.Name,
                OldValue = ChangeValueFormatter.Text(oldValue),
                NewValue = ChangeValueFormatter.Text(newValue)
            };
        }
        return null;
    }

    // The values as one text, or null when keyframes or an expression set one of them.
    private static string? ReadTogether(JsonObject obj, string[] members)
        => members.Any(member => (obj["Animations"] as JsonObject)?.ContainsKey(member) == true
                || (obj["Expressions"] as JsonObject)?.ContainsKey(member) == true || obj[member] is not JsonValue)
            ? null : $"({string.Join(", ", members.Select(member => ChangeValueFormatter.Format(obj[member], typeof(float)).Text))})";
}
