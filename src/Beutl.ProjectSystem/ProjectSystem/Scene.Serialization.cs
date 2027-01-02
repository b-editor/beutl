using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Collections;
using Beutl.JsonConverters;
using Beutl.Media;
using Beutl.Serialization;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.FileSystemGlobbing.Abstractions;

namespace Beutl.ProjectSystem;

public partial class Scene
{
    // The file that stores the scene's media fingerprints, or null while the scene has none: its scene file then
    // references no file, and a save removes the one in its folder. A file that a later version of Beutl wrote
    // stays here without fingerprints, so a save keeps the reference to it and leaves the file alone.
    internal MediaFingerprintFile? MediaFingerprintFile { get; private set; }

    // Keyed by absolute URI.
    [NotAutoSerialized]
    public IReadOnlyDictionary<string, MediaFileFingerprint> MediaFingerprints
        => (IReadOnlyDictionary<string, MediaFileFingerprint>?)MediaFingerprintFile?.Fingerprints
           ?? ReadOnlyDictionary<string, MediaFileFingerprint>.Empty;

    // Replaces the fingerprints: the first one creates MediaFingerprintFile, and without any it is null again. One
    // read from a later version's file takes none.
    internal void SetMediaFingerprints(IEnumerable<KeyValuePair<string, MediaFileFingerprint>> fingerprints)
    {
        if (MediaFingerprintFile is { IsFromLaterVersion: true }) return;
        var file = new MediaFingerprintFile(fingerprints);
        MediaFingerprintFile = file.Fingerprints.Count == 0 ? null : file;
    }

    // Drops one fingerprint, and MediaFingerprintFile with the last.
    internal void RemoveMediaFingerprint(string uri)
    {
        if (MediaFingerprints.ContainsKey(uri))
            SetMediaFingerprints(MediaFingerprints.Where(pair => pair.Key != uri));
    }

    // Writes MediaFingerprintFile into the scene's folder, or removes the file there while the scene has no
    // fingerprints. A save of the scene with SaveReferencedObjects does this itself.
    internal void SaveMediaFingerprintFile()
    {
        if (GetMediaFingerprintFileUri() is { } fileUri)
            (MediaFingerprintFile ?? new MediaFingerprintFile()).Save(fileUri);
    }

    // Follows the scene's Uri, so a scene that moves, for example into the copy a package export saves, takes its
    // fingerprints along instead of writing them back to the folder it came from.
    private Uri? GetMediaFingerprintFileUri()
        => Uri is { IsFile: true } uri ? UriHelper.CreateFromPath(MediaFingerprintFile.GetPath(uri.LocalPath)) : null;

    // What an export of this copy draws where that is not all of it; null otherwise. Start and Duration stay as they are for a scene that shows itself,
    // and for expressions.
    internal TimeRange? ExportedPart { get; set; }

    // What the scene remembers of the source files whose parts are elements, so that a deleted part is not made again.
    internal SourcePartMemory SourceParts { get; } = new();

    // A file session can restrict a project save to changed sidecars. Other saves, including copies, write all.
    internal Func<Element, bool>? ShouldSaveElement { get; set; }

    public override void Serialize(ICoreSerializationContext context)
    {
        base.Serialize(context);

        context.SetValue(nameof(Duration), MediaTimeJsonConverter.LengthToWrite(Start.Value, Duration.Value));
        context.SetValue("Width", FrameSize.Value.Width);
        context.SetValue("Height", FrameSize.Value.Height);
        context.SetValue("Groups", ElementGroups.Write(Groups));
        context.SetValue(nameof(Markers), Markers);
        if (Inputs.Count > 0)
        {
            context.SetValue(nameof(Inputs), Inputs);
        }

        Recovery.WriteMetadata(context);

        // A document that holds the elements too, such as the one an agent reads and edits, is not the scene's file.
        if (!context.Mode.HasFlag(CoreSerializationMode.EmbedReferencedObjects))
        {
            SourceParts.Write(context);
        }

        if (context.Mode.HasFlag(CoreSerializationMode.SaveReferencedObjects))
        {
            string sidecarRoot = Path.GetDirectoryName(Uri!.LocalPath)
                                 ?? throw new JsonException("Scene has no sidecar directory.");
            foreach (Element item in Children)
            {
                if (ShouldSaveElement?.Invoke(item) != false)
                    CoreSerializer.StoreToUri(item, item.Uri!, sidecarRoot);
            }
        }

        if (context.Mode.HasFlag(CoreSerializationMode.EmbedReferencedObjects))
        {
            context.SetValue("Elements", Children);
        }
        else
        {
            var elementsNode = new JsonObject();

            UpdateInclude((context as JsonSerializationContext)?.PendingFileChanges);

            WriteElementPatterns(elementsNode, "Include", _includeElements);
            WriteElementPatterns(elementsNode, "Exclude", _excludeElements);

            context.SetValue("Elements", elementsNode);
        }

        if (context.Mode.HasFlag(CoreSerializationMode.SaveReferencedObjects))
        {
            // Saved, or removed, here rather than by the serializer, which would rewrite the file on every save
            // and replace one a later version of Beutl wrote.
            SaveMediaFingerprintFile();
        }

        // Only a scene with fingerprints references the file.
        if (MediaFingerprintFile is { } fingerprints && GetMediaFingerprintFileUri() is { } fingerprintsUri)
        {
            if (context.Mode.HasFlag(CoreSerializationMode.SaveReferencedObjects))
            {
                Uri serializedUri = UriHelper.ToSerializedUri(fingerprintsUri, context.BaseUri);
                context.SetValue(MediaFingerprintFile.SceneProperty,
                    UriHelper.ToPersistedReference(serializedUri));
            }
            else
            {
                // The serializer writes the reference, or the fingerprints themselves when it embeds referenced
                // objects.
                fingerprints.Uri = fingerprintsUri;
                context.SetValue(MediaFingerprintFile.SceneProperty, fingerprints);
            }
        }
    }

    public override void Deserialize(ICoreSerializationContext context)
    {
        // Read the rates before times and elements so the scene's own frame grid applies to them,
        // falling back to legacy project-level rates when opening an older project file.
        LegacyProjectRates? legacyRates = Project.CurrentLegacyRates;
        bool hasFrameRate = context.Contains(nameof(FrameRate)) || legacyRates?.FrameRate is not null;
        bool inheritedLegacyRates = ReadOrInherit(context, nameof(FrameRate), FrameRate, legacyRates?.FrameRate);
        inheritedLegacyRates |= ReadOrInherit(context, nameof(SampleRate), SampleRate, legacyRates?.SampleRate);
        inheritedLegacyRates |= ReadOrInherit(context, nameof(ChannelLayout), ChannelLayout, legacyRates?.ChannelLayout);
        HasUnpersistedLegacyRates = inheritedLegacyRates;

        using (hasFrameRate ? MediaTimeJsonConverter.ReadOnFrameGrid(ReadFrameRate(this)) : null)
        {
            DeserializeBody(context);
        }
    }

    // Reads the scene's own member, or else takes the project's legacy value; returns whether it took the legacy one.
    private static bool ReadOrInherit<T>(ICoreSerializationContext context, string name, IProperty<T> property, T? legacy)
        where T : struct
    {
        if (context.Contains(name))
        {
            property.DeserializeValue(context);
            return false;
        }

        if (legacy is not { } value)
            return false;

        property.Value = value;
        return true;
    }

    private void DeserializeBody(ICoreSerializationContext context)
    {
        base.Deserialize(context);
        // Every save writes the grid, also one that never left the defaults, such as an agent's file session that never
        // read an older view state's grid. Only a grid that differs from the defaults is the scene's own.
        HasSavedBeatGrid = context.Contains(nameof(Bpm))
                           && (Bpm.Value != DefaultBpm
                               || BeatSubdivisions.Value != DefaultBeatSubdivisions
                               || BeatOffset.Value != MediaTime.Zero);
        Duration.Value = MediaTimeJsonConverter.LengthRead(context, nameof(Start), nameof(Duration), Start.Value, Duration.Value);
        // Layers keeps its list, as its CoreProperty accessor did.
        KeptListReader.ReadInto<CoreList<TimelineLayer>, TimelineLayer>(context, nameof(Layers), Layers);

        if (context.Contains("Width") && context.Contains("Height"))
        {
            FrameSize.Value = new PixelSize(context.GetValue<int>("Width"), context.GetValue<int>("Height"));
        }

        Recovery.ReadMetadata(context);
        if (!context.Mode.HasFlag(CoreSerializationMode.EmbedReferencedObjects))
        {
            SourceParts.Read(context);
        }

        // Read here rather than by the serializer, which would fail the whole scene on a missing or unreadable file.
        MediaFingerprintFile = MediaFingerprintFile.Load(
            context.GetValue<JsonNode>(MediaFingerprintFile.SceneProperty), context.BaseUri);

        Markers.Clear();
        if (context.Contains(nameof(Markers))
            && context.GetValue<SceneMarker[]>(nameof(Markers)) is { } markers)
        {
            Markers.AddRange(markers);
        }

        Inputs.Clear();
        if (context.Contains(nameof(Inputs))
            && context.GetValue<SceneInput[]>(nameof(Inputs)) is { } inputs)
        {
            Inputs.AddRange(inputs);
        }

        if (context.GetValue<JsonNode>("Elements") is { } elementsJson)
        {
            if (elementsJson is JsonObject elementsObject)
            {
                var directoryName = Path.GetDirectoryName(Uri!.LocalPath)!;
                IEnumerable<string> includes = [];
                IEnumerable<string> excludes = [];

                if (elementsObject.TryGetPropertyValue("Include", out JsonNode? includeNode))
                {
                    _includeElements.Clear();
                    _includeElements.AddRange(ReadElementPatterns(includeNode!));
                    includes = _includeElements;
                }

                if (elementsObject.TryGetPropertyValue("Exclude", out JsonNode? excludeNode))
                {
                    _excludeElements.Clear();
                    foreach (string pattern in ReadElementPatterns(excludeNode!))
                    {
                        _excludeElements.Add(pattern);
                    }

                    excludes = _excludeElements;
                }

                SyncronizeFiles(MatchElementFiles(directoryName, includes, excludes));
            }
            else
            {
                ReadElements(() => Children.Replace(context.GetValue<Element[]>("Elements")!));
            }
        }
        else
        {
            Children.Clear();
        }

        if (context.Contains("Groups"))
        {
            string[]? groups = context.GetValue<string[]>("Groups");
            // Guid.Empty joins no group here, even when an element has it as its id.
            var elementIds = Children.Select(element => element.Id.Value).Where(id => id != Guid.Empty).ToHashSet();
            Groups.Clear();
            foreach (ImmutableHashSet<Guid> ids in ElementGroups.Read(groups, elementIds, Recovery.MapElementId))
            {
                Groups.Add(ids);
            }
        }

    }

    private static void WriteElementPatterns(JsonObject jobject, string jsonName, IReadOnlyCollection<string> list)
    {
        if (list.Count == 1)
        {
            jobject[jsonName] = JsonValue.Create(NormalizeElementPattern(list.First()));
        }
        else if (list.Count >= 2)
        {
            var jarray = new JsonArray();
            foreach (string item in list)
            {
                jarray.Add(JsonValue.Create(NormalizeElementPattern(item)));
            }

            jobject[jsonName] = jarray;
        }
        else
        {
            jobject.Remove(jsonName);
        }
    }

    private static IEnumerable<string> ReadElementPatterns(JsonNode node)
    {
        if (node is JsonValue jvalue &&
            jvalue.TryGetValue(out string? pattern))
        {
            yield return NormalizeElementPattern(pattern);
        }
        else if (node is JsonArray array)
        {
            foreach (JsonValue item in array.OfType<JsonValue>())
            {
                if (item.TryGetValue(out pattern))
                {
                    yield return NormalizeElementPattern(pattern);
                }
            }
        }
    }

    private void SyncronizeFiles(IEnumerable<string> pathToElement)
    {
        using Activity? activity = BeutlApplication.ActivitySource.StartActivity("Scene.SyncronizeFiles");

        string sceneDirectory = Path.GetDirectoryName(Uri!.LocalPath)!;
        FilePathComparison.ResolutionContext paths = FilePathComparison.CreateResolutionContext();
        string root = ResolveDirectory(paths, sceneDirectory);
        var uriToElement = pathToElement.Select(path =>
        {
            string fullPath = Path.GetFullPath(Path.Combine(sceneDirectory, path));
            if (!paths.IsSameOrDescendantOfCanonicalRoot(root, fullPath, out _))
                throw new JsonException($"Element path escapes the scene directory: {path}");
            return UriHelper.CreateFromPath(fullPath);
        }).ToArray();

        Element[] elementsRemove = Children.ExceptBy(uriToElement, x => x.Uri).ToArray();
        Uri[] urisAdd = uriToElement.Except(Children.Select(x => x.Uri).Where(u => u != null)).ToArray()!;

        foreach (Element item in elementsRemove)
        {
            Children.Remove(item);
        }

        ReadElements(() => Children.AddRange(urisAdd.AsParallel().Select(Recovery.RestoreElement)));
        Recovery.Reconcile();

        activity?.SetTag("addCount", urisAdd.Length);
        activity?.SetTag("removeCount", elementsRemove.Length);
        activity?.SetTag("childrenCount", Children.Count);
    }

    // The folder of a scene, to tell what is inside it. Below a folder that cannot be listed nothing tells how it is really spelled,
    // and the path as it is given is the best there is.
    private static string ResolveDirectory(FilePathComparison.ResolutionContext paths, string directory)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(paths.ResolveCanonicalPath(directory));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        }
    }

    private void UpdateInclude(IReadOnlySet<string>? pendingFiles = null)
    {
        string dirPath = Path.GetDirectoryName(Uri!.LocalPath)!;
        var elementPaths = Children.Select(item => NormalizeElementPattern(
            Path.GetRelativePath(dirPath, item.Uri!.LocalPath))).ToHashSet(StringComparer.Ordinal);

        if (_excludeElements.Count > 0)
        {
            // Attached children must not retain exclusions left by an earlier removal.
            foreach (string rel in elementPaths)
            {
                RemoveExclusions(dirPath, rel);
            }

            // A pending deletion can fail. Keep its exclusion in the live model and snapshot until
            // the writer confirms success; a later save prunes the live entry once the file is gone.
            _excludeElements.RemoveAll(pattern => GetLiteralElementPath(dirPath, pattern) is { } path
                && pendingFiles?.Contains(path) != true && !File.Exists(path));
        }

        // The children's element files are what the next load must find, so they are matched in memory instead of
        // listing the disk. A child needs an include of its own only where no include matches it; one would not
        // override an exclusion.
        var includes = _includeElements.ToHashSet(StringComparer.Ordinal);
        string[] unmatched = [.. elementPaths.Where(rel => !includes.Contains(rel))];
        if (unmatched.Length == 0) return;

        var matcher = new Matcher();
        matcher.AddIncludePatterns(_includeElements);
        var matched = matcher.Match(dirPath, unmatched).Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        _includeElements.AddRange(unmatched.Where(rel => !matched.Contains(rel)));
    }

    // The element files a load of the scene would read now, by full path: its patterns matched in its folder, without
    // entering the folders it excludes.
    internal string[] FindElementFiles()
    {
        string directoryName = Path.GetDirectoryName(Uri!.LocalPath)!;
        return [.. MatchElementFiles(directoryName, [.. _includeElements], [.. _excludeElements])
            .Select(path => Path.GetFullPath(path, directoryName))];
    }

    // The same for a scene that is not loaded. scene is what its file says. A load refuses a file outside the folder of the scene,
    // and here it is none of them.
    internal static string[] FindElementFiles(string sceneFile, JsonObject scene)
    {
        if (scene["Elements"] is not JsonObject elements) return [];

        string directoryName = Path.GetDirectoryName(sceneFile)!;
        IEnumerable<string> includes = elements["Include"] is { } include ? ReadElementPatterns(include) : [];
        IEnumerable<string> excludes = elements["Exclude"] is { } exclude ? ReadElementPatterns(exclude) : [];
        FilePathComparison.ResolutionContext paths = FilePathComparison.CreateResolutionContext();
        string root = ResolveDirectory(paths, directoryName);
        return
        [
            .. MatchElementFiles(directoryName, includes, excludes).Select(path => Path.GetFullPath(path, directoryName))
                .Where(path => paths.IsSameOrDescendantOfCanonicalRoot(root, path, out _)),
        ];
    }

    private static string[] MatchElementFiles(
        string directoryName, IEnumerable<string> includes, IEnumerable<string> excludes)
    {
        var matcher = new Matcher();
        matcher.AddIncludePatterns(includes);
        var literalExclusions = new List<string>();
        var excludedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string pattern in excludes)
        {
            if (!IsLiteralPattern(pattern))
            {
                matcher.AddExclude(pattern);
            }
            else
            {
                // A literal can also name a directory, using the matcher's case and path rules.
                if (GetLiteralDirectoryPath(pattern) is { } directoryPath)
                {
                    excludedDirectories.Add(directoryPath);
                }
                else
                {
                    matcher.AddExclude(pattern + "/");
                }

                literalExclusions.Add(pattern);
            }
        }

        // The glob matcher ignores case. Literal files instead follow their actual storage identity.
        var directory = new FilteredDirectoryInfo(
            new DirectoryInfoWrapper(new DirectoryInfo(directoryName)), excludedDirectories);
        var exclusionsByName = literalExclusions.ToLookup(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
        var holdsScene = new Dictionary<string, bool>(StringComparer.Ordinal);
        return matcher.Execute(directory).Files.Select(file => file.Path)
            .Where(path => !exclusionsByName[Path.GetFileName(path)]
                .Any(pattern => AreSameElementPaths(directoryName, pattern, path)))
            .Where(path => !IsBelowAnotherScene(directoryName, path, holdsScene))
            .ToArray();
    }

    // The editor opens a scene whatever the case of its extension, on any file system.
    private static readonly EnumerationOptions s_sceneFileSearch = new() { MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = 0 };

    // The elements in and below a folder with a scene file of its own are that scene's.
    private static bool IsBelowAnotherScene(string directoryName, string path, Dictionary<string, bool> holdsScene)
    {
        for (string? folder = Path.GetDirectoryName(path); !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
        {
            if (!holdsScene.TryGetValue(folder, out bool holds))
            {
                try
                {
                    holds = Directory.EnumerateFiles(Path.Combine(directoryName, folder), "*.scene", s_sceneFileSearch).Any();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    holds = false;
                }

                holdsScene[folder] = holds;
            }

            if (holds) return true;
        }

        return false;
    }

    // Runs on the writer's captured JSON, after element deletions. Never mutate the live exclusions:
    // an edit or Undo may have changed them while this batch was being written.
    internal static void RemoveDeletedElementExclusions(JsonObject snapshot, Uri sceneUri, IReadOnlySet<string> deletedFiles)
    {
        if (deletedFiles.Count == 0 || snapshot["Elements"] is not JsonObject elements
            || elements["Exclude"] is not { } excluded) return;

        List<string> patterns = [.. ReadElementPatterns(excluded)];
        string directory = Path.GetDirectoryName(sceneUri.LocalPath)!;
        patterns.RemoveAll(pattern => GetLiteralElementPath(directory, pattern) is { } path && deletedFiles.Contains(path));
        WriteElementPatterns(elements, "Exclude", patterns);
    }

    private static string? GetLiteralElementPath(string directory, string pattern)
        => IsLiteralPattern(pattern) && pattern.EndsWith(".belm", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFullPath(pattern.TrimStart('/'), directory) : null;

    // The directory a literal names as the matcher reads it: from the scene folder, without a leading slash or dot
    // segments. Null where only the matcher can read it: an empty segment matches any name and ".." has its own rules.
    private static string? GetLiteralDirectoryPath(string pattern)
    {
        string[] segments = pattern.TrimStart('/').Split('/');
        return segments.Any(segment => segment is "" or "..")
            ? null
            : string.Join('/', segments.Where(segment => segment != "."));
    }

    private static bool IsLiteralPattern(string pattern)
        => !pattern.Contains('*') && !pattern.EndsWith('/') && Path.GetFileName(pattern) is not ("" or "." or "..");

    private static bool AreSameElementPaths(string directoryName, string left, string right)
    {
        if (string.Equals(left, right, StringComparison.Ordinal)) return true;
        if (!Path.GetFileName(left.AsSpan()).Equals(Path.GetFileName(right.AsSpan()), StringComparison.OrdinalIgnoreCase))
            return false;

        // Matcher's leading slash is relative to the scene, and dot segments do not change a literal path.
        string leftPath = Path.GetFullPath(left.TrimStart('/'), directoryName);
        string rightPath = Path.GetFullPath(right.TrimStart('/'), directoryName);
        return string.Equals(leftPath, rightPath, StringComparison.Ordinal)
            || string.Equals(leftPath, rightPath, StringComparison.OrdinalIgnoreCase)
            && FilePathComparison.AreSameCanonicalPath(
                leftPath, rightPath);
    }

    private static string NormalizeElementPattern(string pattern)
    {
        return pattern.Replace('\\', '/');
    }
}
