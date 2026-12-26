using System.Globalization;
using System.Text.Json.Nodes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Editor.VersionControl.Changes;

// What scene items need to know about the element files of a comparison.
internal sealed class ElementFileLookup(
    ProjectFileSnapshot oldSide,
    ProjectFileSnapshot newSide,
    IReadOnlyDictionary<string, ElementFile> oldFiles,
    IReadOnlyDictionary<string, ElementFile> newFiles
)
{
    private readonly Dictionary<string, ElementFile?> _unchanged = new(StringComparer.Ordinal);

    // The file is on the old side and not on the new.
    public bool IsDeleted(string path) => Holds(oldSide, path) && !Holds(newSide, path);

    // The file is on the new side, or in neither snapshot, which means it did not change.
    public bool Exists(string path) => Holds(newSide, path) || !Holds(oldSide, path);

    // The element at path, as the new side has it when it does; null when the path is in neither snapshot.
    public ElementFile? Find(string path)
    {
        if (newFiles.TryGetValue(path, out ElementFile? file) || oldFiles.TryGetValue(path, out file))
        {
            return file;
        }

        // A file the same on both sides was not read for the comparison.
        if (!_unchanged.TryGetValue(path, out file))
        {
            byte[]? bytes = newSide.Files.GetValueOrDefault(path) ?? oldSide.Files.GetValueOrDefault(path);
            _unchanged[path] = file = bytes is null ? null : ElementFile.TryRead(path, bytes);
        }

        return file;
    }

    private static bool Holds(ProjectFileSnapshot side, string path) => side.Files.GetValueOrDefault(path) is not null;
}

// Classifies the difference between two versions of a scene file into scene items: settings, markers, layers,
// groups, and elements that left the scene or came back while their files stayed.
internal sealed class SceneChangeClassifier
{
    private const string StartKey = nameof(Scene.Start);
    private const string DurationKey = nameof(Scene.Duration);
    private const string FrameSizeKey = nameof(Scene.FrameSize);
    private const string WidthKey = "Width";
    private const string HeightKey = "Height";
    private const string NameKey = nameof(Scene.Name);
    private const string LayersKey = nameof(Scene.Layers);
    private const string MarkersKey = nameof(Scene.Markers);
    private const string GroupsKey = nameof(Scene.Groups);
    private const string ElementsKey = "Elements";
    private const string ExcludeKey = "Exclude";
    private const string ZIndexKey = nameof(TimelineLayer.ZIndex);
    private const string ColorKey = nameof(TimelineLayer.Color);
    private const string TimeKey = nameof(SceneMarker.Time);
    private const string NoteKey = nameof(SceneMarker.Note);

    private readonly List<ProjectChange> _items = [];
    private readonly string _folder;
    private readonly ElementFileLookup _files;

    private SceneChangeClassifier(string scenePath, ElementFileLookup files)
    {
        int separator = scenePath.LastIndexOf('/');
        _folder = separator < 0 ? string.Empty : scenePath[..separator];
        _files = files;
    }

    // The items in the order of their times, those without a time after them, and by kind within each time.
    public static IReadOnlyList<ProjectChange> Classify(
        JsonObject oldScene,
        JsonObject newScene,
        string scenePath,
        ElementFileLookup files
    )
    {
        var classifier = new SceneChangeClassifier(scenePath, files);
        classifier.CompareSettings(oldScene, newScene);
        classifier.CompareMarkers(oldScene[MarkersKey] as JsonArray, newScene[MarkersKey] as JsonArray);
        classifier.CompareLayers(oldScene[LayersKey] as JsonArray, newScene[LayersKey] as JsonArray);
        classifier.CompareGroups(oldScene[GroupsKey] as JsonArray, newScene[GroupsKey] as JsonArray);
        classifier.CompareInclusion(oldScene[ElementsKey] as JsonObject, newScene[ElementsKey] as JsonObject);
        return
        [
            .. ProjectChangeFolding
                .Fold(classifier._items)
                .OrderBy(item => item.Time is null)
                .ThenBy(item => item.Time)
                .ThenBy(item => item.Kind),
        ];
    }

    // Width and Height repeat FrameSize, so they count only while FrameSize did not change, as in a file that has no
    // FrameSize on one side. A setting that holds an object or a list, such as the recovery records, is not shown.
    private void CompareSettings(JsonObject oldScene, JsonObject newScene)
    {
        Type sceneType = PersistedType.Of(newScene, typeof(Scene)).Type ?? typeof(Scene);
        PersistedRange oldRange = PersistedValues.ReadRange(oldScene, StartKey, DurationKey);
        PersistedRange newRange = PersistedValues.ReadRange(newScene, StartKey, DurationKey);
        RangeChange range = PersistedValues.Compare(oldRange, newRange);
        if (range.Start)
        {
            AddSetting(
                sceneType,
                StartKey,
                ChangeValueFormatter.Time(oldRange.Start),
                ChangeValueFormatter.Time(newRange.Start)
            );
        }

        if (range.Length)
        {
            AddSetting(
                sceneType,
                DurationKey,
                ChangeValueFormatter.Time(oldRange.Length),
                ChangeValueFormatter.Time(newRange.Length)
            );
        }

        bool frameSizeChanged =
            oldScene.ContainsKey(FrameSizeKey)
            && newScene.ContainsKey(FrameSizeKey)
            && !PersistedValues.Match(
                oldScene[FrameSizeKey],
                newScene[FrameSizeKey],
                PersistedMembers.ValueType(sceneType, FrameSizeKey)
            );
        JsonObject? defaults = null;
        foreach (
            (string name, string? oldKey, string? newKey) in PersistedMembers.PairMembers(oldScene, newScene, sceneType)
        )
        {
            switch (name)
            {
                case PersistedJson.IdKey
                or PersistedJson.TypeKey
                or FileFormat.MinAppVersionKey
                or FileFormat.AppVersionKey
                or MediaFingerprintFile.SceneProperty
                or StartKey
                or DurationKey
                or LayersKey
                or MarkersKey
                or GroupsKey
                or ElementsKey:
                case FrameSizeKey when !frameSizeChanged:
                case WidthKey or HeightKey when frameSizeChanged:
                    continue;
            }

            JsonNode? oldNode = PersistedJson.Get(oldScene, oldKey);
            JsonNode? newNode = PersistedJson.Get(newScene, newKey);
            if (newKey is null || oldNode is not (null or JsonValue) || newNode is not (null or JsonValue))
            {
                continue;
            }

            if (oldKey is null)
            {
                // A setting only the new side has counts when it differs from a fresh scene's.
                defaults ??= PersistedMembers.GetDefaults(sceneType);
                if (defaults is null || !defaults.TryGetPropertyValue(name, out oldNode))
                {
                    continue;
                }
            }

            Type? valueType = PersistedMembers.ValueType(sceneType, name);
            if (name == FrameSizeKey || !PersistedValues.Match(oldNode, newNode, valueType))
            {
                (ProjectChangeValue oldValue, ProjectChangeValue newValue) = ChangeValueFormatter.FormatChange(
                    oldNode,
                    newNode,
                    valueType
                );
                AddSetting(sceneType, name, oldValue, newValue);
            }
        }
    }

    private void CompareMarkers(JsonArray? oldArray, JsonArray? newArray)
    {
        var (oldMarkers, oldPositions) = IdentityItems.Of(oldArray);
        var (newMarkers, newPositions) = IdentityItems.Of(newArray);

        foreach ((Guid id, JsonObject marker) in oldMarkers)
        {
            if (!newPositions.ContainsKey(id))
            {
                AddMarker(ProjectChangeKind.MarkerRemoved, Strings.VersionChange_MarkerRemoved, id, marker, MarkersKey);
            }
        }

        foreach ((Guid id, JsonObject marker) in newMarkers)
        {
            if (!oldPositions.TryGetValue(id, out int oldPosition))
            {
                AddMarker(ProjectChangeKind.MarkerAdded, Strings.VersionChange_MarkerAdded, id, marker, MarkersKey);
                continue;
            }

            JsonObject oldMarker = oldMarkers[oldPosition].Item;
            Type markerType = PersistedType.Of(marker, typeof(SceneMarker)).Type ?? typeof(SceneMarker);
            if (!PersistedValues.TimesMatch(oldMarker[TimeKey], marker[TimeKey]))
            {
                AddMarker(
                    ProjectChangeKind.MarkerChanged,
                    Strings.VersionChange_MarkerMoved,
                    id,
                    marker,
                    TimeKey,
                    ChangeValueFormatter.Time(PersistedJson.ReadTime(oldMarker[TimeKey]) ?? MediaTime.Zero),
                    ChangeValueFormatter.Time(PersistedJson.ReadTime(marker[TimeKey]) ?? MediaTime.Zero)
                );
            }

            CompareEntry(oldMarker, marker, markerType, [TimeKey], (name, oldValue, newValue) =>
                AddMarker(
                    ProjectChangeKind.MarkerChanged,
                    ElementChangeClassifier.Format(
                        Strings.VersionChange_MarkerChangedFormat,
                        GetMemberName(markerType, name)
                    ),
                    id,
                    marker,
                    name,
                    oldValue,
                    newValue
                )
            );
        }
    }

    // Layer entries are matched by Id, else by ZIndex: every Id first, so that an entry's layer number does not take
    // the entry that another matches by Id. An entry on one side only is a layer whose settings were all at their
    // defaults on the other.
    private void CompareLayers(JsonArray? oldArray, JsonArray? newArray)
    {
        List<(Guid Id, JsonObject Item)> oldLayers = IdentityItems.Of(oldArray).Items;
        List<(Guid Id, JsonObject Item)> newLayers = IdentityItems.Of(newArray).Items;
        var matches = new JsonObject?[newLayers.Count];
        var unmatched = oldLayers.ToList();
        for (int i = 0; i < newLayers.Count; i++)
        {
            Guid id = newLayers[i].Id;
            int index = unmatched.FindIndex(old => old.Id == id);
            if (index >= 0)
            {
                matches[i] = unmatched[index].Item;
                unmatched.RemoveAt(index);
            }
        }

        for (int i = 0; i < newLayers.Count; i++)
        {
            JsonNode? zIndex = newLayers[i].Item[ZIndexKey];
            int index = matches[i] is null
                ? unmatched.FindIndex(old => PersistedJson.Equal(old.Item[ZIndexKey], zIndex))
                : -1;
            if (index >= 0)
            {
                matches[i] = unmatched[index].Item;
                unmatched.RemoveAt(index);
            }
        }

        var pairs = new List<(JsonObject? Old, JsonObject? New)>();
        pairs.AddRange(newLayers.Select((layer, i) => (matches[i], (JsonObject?)layer.Item)));
        pairs.AddRange(unmatched.Select(layer => ((JsonObject?)layer.Item, (JsonObject?)null)));

        foreach ((JsonObject? oldLayer, JsonObject? newLayer) in pairs)
        {
            JsonObject layer = newLayer ?? oldLayer!;
            Type layerType = PersistedType.Of(layer, typeof(TimelineLayer)).Type ?? typeof(TimelineLayer);
            JsonObject? defaults = PersistedMembers.GetDefaults(layerType);
            if ((oldLayer ?? defaults) is not { } oldEntry || (newLayer ?? defaults) is not { } newEntry)
            {
                continue;
            }

            Guid? id = PersistedJson.TryGetId(layer, out Guid layerId) ? layerId : null;
            string number = ChangeValueFormatter.Format(layer[ZIndexKey], typeof(int)).Text;
            CompareEntry(
                NormalizeLayerName(oldEntry),
                NormalizeLayerName(newEntry),
                layerType,
                [ZIndexKey],
                (name, oldValue, newValue) =>
                    _items.Add(
                        new ProjectChange(
                            ProjectChangeKind.LayerSettingChanged,
                            ElementChangeClassifier.Format(
                                Strings.VersionChange_LayerSettingChangedFormat,
                                number,
                                GetMemberName(layerType, name)
                            ),
                            null,
                            oldValue,
                            newValue,
                            null,
                            id is { } value ? [value] : [],
                            name
                        )
                    )
            );
        }
    }

    // A group is its members' Ids. A group that kept some of its members changed; values show the member counts.
    private void CompareGroups(JsonArray? oldArray, JsonArray? newArray)
    {
        List<HashSet<Guid>> newGroups = ReadGroups(newArray);
        var removed = new List<HashSet<Guid>>();
        foreach (HashSet<Guid> group in ReadGroups(oldArray))
        {
            int same = newGroups.FindIndex(other => other.SetEquals(group));
            if (same >= 0)
            {
                newGroups.RemoveAt(same);
            }
            else
            {
                removed.Add(group);
            }
        }

        foreach (HashSet<Guid> group in removed)
        {
            int match = -1;
            int shared = 0;
            for (int i = 0; i < newGroups.Count; i++)
            {
                int count = newGroups[i].Count(group.Contains);
                if (count > shared)
                {
                    match = i;
                    shared = count;
                }
            }

            if (match < 0)
            {
                AddGroup(Strings.VersionChange_GroupRemoved, group, null);
            }
            else
            {
                AddGroup(Strings.VersionChange_GroupChanged, group, newGroups[match]);
                newGroups.RemoveAt(match);
            }
        }

        foreach (HashSet<Guid> group in newGroups)
        {
            AddGroup(Strings.VersionChange_GroupAdded, null, group);
        }
    }

    // Removing an element adds a literal Exclude entry for its file, which a save drops once the file is deleted
    // (Scene.Children_CollectionChanged), and a new element file can add an Include entry: entries that only follow
    // added or deleted files are not shown. An entry for a file that stays means the element left the scene.
    private void CompareInclusion(JsonObject? oldElements, JsonObject? newElements)
    {
        List<string> oldExcluded = ReadExcludedFiles(oldElements?[ExcludeKey]);
        List<string> newExcluded = ReadExcludedFiles(newElements?[ExcludeKey]);
        foreach (string path in newExcluded.Except(oldExcluded, StringComparer.Ordinal))
        {
            if (!_files.IsDeleted(path))
            {
                AddInclusion(Strings.VersionChange_ElementExcludedFormat, path);
            }
        }

        foreach (string path in oldExcluded.Except(newExcluded, StringComparer.Ordinal))
        {
            if (_files.Exists(path))
            {
                AddInclusion(Strings.VersionChange_ElementIncludedFormat, path);
            }
        }
    }

    // Compares the values of two entries member by member, apart from skipped ones. A member only the new side has
    // counts against a fresh entry's value; one only the old side has is a member the new side's build does not save.
    internal static void CompareEntry(
        JsonObject oldEntry,
        JsonObject newEntry,
        Type type,
        string[] skipped,
        Action<string, ProjectChangeValue, ProjectChangeValue> add
    )
    {
        JsonObject? defaults = null;
        foreach (
            (string name, string? oldKey, string? newKey) in PersistedMembers.PairMembers(oldEntry, newEntry, type)
        )
        {
            if (name is PersistedJson.IdKey or PersistedJson.TypeKey || skipped.Contains(name) || newKey is null)
            {
                continue;
            }

            JsonNode? oldNode = PersistedJson.Get(oldEntry, oldKey);
            JsonNode? newNode = PersistedJson.Get(newEntry, newKey);
            if (oldKey is null)
            {
                defaults ??= PersistedMembers.GetDefaults(type);
                if (defaults is null || !defaults.TryGetPropertyValue(name, out oldNode))
                {
                    continue;
                }
            }

            Type? valueType = PersistedMembers.ValueType(type, name);
            if (
                oldNode is (null or JsonValue)
                && newNode is (null or JsonValue)
                && !PersistedValues.Match(oldNode, newNode, valueType)
            )
            {
                (ProjectChangeValue oldValue, ProjectChangeValue newValue) = ChangeValueFormatter.FormatChange(
                    oldNode,
                    newNode,
                    valueType
                );
                add(name, oldValue, newValue);
            }
        }
    }

    private void AddSetting(Type sceneType, string name, ProjectChangeValue oldValue, ProjectChangeValue newValue)
    {
        string display = GetMemberName(sceneType, name);
        _items.Add(
            new ProjectChange(
                ProjectChangeKind.SceneSettingChanged,
                ElementChangeClassifier.Format(Strings.VersionChange_ChangedFormat, display),
                display,
                oldValue,
                newValue,
                null,
                [],
                name
            )
        );
    }

    // A marker is named in the path when it has a name, and its items are at its time.
    private void AddMarker(
        ProjectChangeKind kind,
        string title,
        Guid id,
        JsonObject marker,
        string propertyName,
        ProjectChangeValue? oldValue = null,
        ProjectChangeValue? newValue = null
    )
    {
        _items.Add(
            new ProjectChange(
                kind,
                title,
                PersistedJson.GetString(marker, NameKey) is { Length: > 0 } name ? name : null,
                oldValue,
                newValue,
                PersistedJson.ReadTime(marker[TimeKey]),
                [],
                propertyName,
                MarkerId: id
            )
        );
    }

    private void AddGroup(string title, HashSet<Guid>? oldGroup, HashSet<Guid>? newGroup)
    {
        _items.Add(
            new ProjectChange(
                ProjectChangeKind.GroupChanged,
                title,
                null,
                oldGroup is null ? null : CountOf(oldGroup),
                newGroup is null ? null : CountOf(newGroup),
                null,
                [],
                GroupsKey
            )
        );
    }

    // The element is named and placed from its file when the comparison has it, else by its file name.
    private void AddInclusion(string format, string path)
    {
        ElementFile? file = _files.Find(path);
        ElementSummary? summary = file is null ? null : ElementSummary.Read(file.Root);
        _items.Add(
            new ProjectChange(
                ProjectChangeKind.ElementInclusionChanged,
                ElementChangeClassifier.Format(format, summary?.Name ?? path[(path.LastIndexOf('/') + 1)..]),
                summary is null
                    ? null
                    : ElementChangeClassifier.Format(
                        Strings.VersionChange_LayerFormat,
                        summary.Layer.ToString(CultureInfo.CurrentCulture)
                    ),
                null,
                null,
                summary?.Start,
                file is null ? [] : [file.Id],
                ElementsKey
            )
        );
    }

    // The literal Exclude entries that name element files, as repository paths: a pattern is relative to the scene's
    // folder, and one with a wildcard or naming a folder is not an element's.
    private List<string> ReadExcludedFiles(JsonNode? patterns)
    {
        var paths = new List<string>();
        IEnumerable<JsonNode?> entries = patterns as JsonArray ?? (IEnumerable<JsonNode?>)[patterns];
        foreach (JsonNode? entry in entries)
        {
            if (
                entry is JsonValue value
                && value.TryGetValue(out string? pattern)
                && ResolveLiteral(pattern.Replace('\\', '/')) is { } path
                && !paths.Contains(path)
            )
            {
                paths.Add(path);
            }
        }

        return paths;
    }

    private string? ResolveLiteral(string pattern)
    {
        string fileName = pattern[(pattern.LastIndexOf('/') + 1)..];
        if (
            pattern.Contains('*')
            || fileName is "" or "." or ".."
            || !fileName.EndsWith("." + EditorConstants.ElementFileExtension, StringComparison.OrdinalIgnoreCase)
        )
        {
            return null;
        }

        var segments = new List<string>(_folder.Length == 0 ? [] : _folder.Split('/'));
        foreach (string segment in pattern.TrimStart('/').Split('/'))
        {
            if (segment is "" or ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count == 0)
                {
                    return null;
                }

                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        return string.Join('/', segments);
    }

    // Older versions saved a layer's row number as its name when they colored an unnamed layer, which reads as no name
    // (TimelineLayer.Deserialize).
    private static JsonObject NormalizeLayerName(JsonObject layer)
    {
        if (
            PersistedJson.GetString(layer, NameKey) is { Length: > 0 } name
            && PersistedJson.TryReadValue(layer[ZIndexKey], typeof(int), out object? zIndex)
            && zIndex is int number
            && name == number.ToString(CultureInfo.InvariantCulture)
        )
        {
            var normalized = (JsonObject)layer.DeepClone();
            normalized[NameKey] = string.Empty;
            return normalized;
        }

        return layer;
    }

    // Groups of fewer than two elements are dropped when a scene is read (ElementGroups.Read).
    private static List<HashSet<Guid>> ReadGroups(JsonArray? groups)
    {
        var sets = new List<HashSet<Guid>>();
        foreach (JsonNode? group in groups ?? [])
        {
            if (group is not JsonValue value || !value.TryGetValue(out string? text))
            {
                continue;
            }

            var ids = text.Split(':')
                .Select(part => Guid.TryParse(part, out Guid id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty)
                .ToHashSet();
            if (ids.Count >= 2)
            {
                sets.Add(ids);
            }
        }

        return sets;
    }

    // Members the scene, its layers and markers show under the editor's own names.
    internal static string GetMemberName(Type type, string name) =>
        name switch
        {
            NameKey => Strings.Name,
            ColorKey => Strings.Color,
            NoteKey => Strings.Note,
            FrameSizeKey => Strings.FrameSize,
            WidthKey => Strings.Width,
            HeightKey => Strings.Height,
            nameof(TimelineLayer.IsLocked) => Strings.Lock,
            nameof(TimelineLayer.IsSolo) => Strings.Solo,
            nameof(TimelineLayer.IsVideoMuted) => Strings.VersionChange_VideoMute,
            nameof(TimelineLayer.IsAudioMuted) => Strings.VersionChange_AudioMute,
            _ => PersistedMembers.DisplayName(type, name),
        };

    private static ProjectChangeValue CountOf(HashSet<Guid> group) =>
        ChangeValueFormatter.Text(group.Count.ToString(CultureInfo.CurrentCulture));
}
