using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Editor;
using Beutl.Editor.VersionControl;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Serialization;

namespace Beutl.Services.ProjectSync;

// What is in a project. Contents is the hash by which versions are the same, Paths tells where the contents are on this computer, Used has
// the files that the documents name, by full path, and Sources those elsewhere, also the ones that the project has begun to name.
// Foreign are the names of files that only documents of another computer have, those that were known before among them.
internal sealed record ProjectReading(
    RemoteComputerProjectVersion Version, string Contents, IReadOnlyDictionary<string, string> Paths, IReadOnlySet<string> Used,
    IReadOnlyDictionary<string, SyncedSource> Sources, IReadOnlyCollection<string> Foreign)
{
    public IEnumerable<RemoteContentFile> Files => Version.Files.Concat(Version.Extras).Concat(Version.Shared)
        .Concat(Version.Sources.SelectMany(source => source.Files)).Select(file => file.Content)
        .Concat(Version.Fonts.Select(font => font.Content)).DistinctBy(content => content.Sha256)
        .Where(content => Paths.ContainsKey(content.Sha256)).Select(content => new RemoteContentFile(content, Paths[content.Sha256]));
}

// Reads a project from its files as they are on the drive, in a form that says the same on every computer. It works on the text of the
// documents, so that nothing gets lost that this version of Beutl, or one without an extension, does not know.
internal sealed class ProjectReader
{
    // One drive gives no more to more readers.
    private const int MaxReaders = 4;
    private const int MaxAttempts = 5;
    private const int MaxPathLength = 4096;
    private const int MaxTypeLength = 12;
    private static readonly TimeSpan s_settling = TimeSpan.FromMilliseconds(200);

    private readonly string _projectFile;
    private readonly string _folder;
    private readonly ProjectSyncServices _services;
    private readonly NamedFonts _fonts;
    private readonly Dictionary<string, SyncedSource> _sources;
    private readonly Dictionary<string, string> _sourceIds;
    private readonly Dictionary<string, RemoteContent> _awaited;
    private readonly HashSet<string> _foreign;
    // The sources by the names that they have in the version history. Git can have just written a document from there.
    private readonly Dictionary<string, string> _references = new(StringComparer.Ordinal);
    // The files elsewhere that nobody knew of yet, with the documents that name them.
    private readonly List<(string Document, OutsideFile File)> _adopted = [];
    private readonly HashSet<string> _remoteFolders = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _exists = new(SyncedFiles.PathComparer);
    // Guards what follows, as the documents are gone through on several threads.
    private readonly object _gate = new();
    // By their paths in the folder of the project, in shared media folders, and in the files of a source.
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
    // Those by the names that Windows and macOS know them by.
    private readonly Dictionary<string, string> _folded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _shared = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, string>> _usedSources = new(StringComparer.Ordinal);

    private sealed record Document(string Path, string File, byte[] Text, FileStamp Stamp);

    private ProjectReader(string projectFile, SyncedFiles known, ProjectSyncServices services)
    {
        _projectFile = Path.GetFullPath(projectFile);
        _folder = Path.GetDirectoryName(_projectFile)!;
        _services = services;
        _fonts = new NamedFonts(services.Fonts);
        _sources = new Dictionary<string, SyncedSource>(known.Sources, StringComparer.Ordinal);
        _sourceIds = new Dictionary<string, string>(SyncedFiles.PathComparer);
        foreach ((string id, SyncedSource source) in known.Sources)
        {
            _sourceIds.TryAdd(source.Path, id);
            if (source.Reference is { } reference) _references.TryAdd(reference, id);
        }

        _awaited = new Dictionary<string, RemoteContent>(known.Awaited, SyncedFiles.PathComparer);
        _foreign = new HashSet<string>(known.Foreign, SyncedFiles.PathComparer);
    }

    // Reading the files of a project for the first time takes as long as copying them. Throws a ProjectNotSyncableException when the
    // project cannot be on another computer as it is. findDocumentsOfOthers gives the documents that Git has written and that another
    // computer has made, by their paths. It is only asked when there is something new in the project.
    public static Task<ProjectReading> ReadAsync(
        string projectFile, SyncedFiles known, ProjectSyncServices services, CancellationToken cancellationToken,
        Func<Task<IReadOnlySet<string>>>? findDocumentsOfOthers = null)
        => Task.Run(async () =>
        {
            try
            {
                var reader = new ProjectReader(projectFile, known, services);
                ProjectReading reading = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (reader._adopted.Count == 0 || findDocumentsOfOthers is null || await findDocumentsOfOthers().ConfigureAwait(false) is not { Count: > 0 } others) return reading;

                string[] foreign = [.. reader._adopted.Where(adopted => others.Contains(adopted.Document)).SelectMany(adopted => adopted.File.Names)];
                return foreign.Length == 0 ? reading
                    : await new ProjectReader(projectFile, known with { Foreign = [.. known.Foreign.Union(foreign)] }, services).ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            // Of those that are read at the same time.
            catch (AggregateException ex) when (ex.Flatten().InnerExceptions.OfType<ProjectNotSyncableException>().FirstOrDefault() is { } first)
            {
                throw first;
            }
        }, cancellationToken);

    // The ID in a project file, or null when it cannot be read.
    public static Guid? ReadId(string projectFile)
    {
        try
        {
            return JsonNode.Parse(ReadBytes(projectFile)) is JsonObject json && json[nameof(CoreObject.Id)]?.GetValue<string>() is { } id
                && Guid.TryParse(id, out Guid parsed) && parsed != Guid.Empty ? parsed : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    // The documents that a project has now, by full path.
    public static IReadOnlyList<string> FindDocuments(string projectFile, ProjectSyncServices services)
    {
        try
        {
            return [.. new ProjectReader(projectFile, SyncedFiles.None, services).ReadDocuments().Select(document => document.File)];
        }
        catch (AggregateException ex) when (ex.Flatten().InnerExceptions.OfType<ProjectNotSyncableException>().FirstOrDefault() is { } first)
        {
            throw first;
        }
    }

    private async Task<ProjectReading> ReadAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<Document> documents = ReadDocuments();
        // One change can be in several files. When they are being written right now, some of them are still from before it.
        for (int attempt = 1; attempt < MaxAttempts && documents.Any(document => FileStamp.Of(document.File) != document.Stamp); attempt++)
        {
            await Task.Delay(s_settling, cancellationToken).ConfigureAwait(false);
            documents = ReadDocuments();
        }

        var texts = new RemoteComputerProjectDocument[documents.Count];
        Parallel.For(0, documents.Count, new ParallelOptions { CancellationToken = cancellationToken }, i =>
        {
            Document document = documents[i];
            Uri uri = UriHelper.CreateFromPath(document.File);
            string[] folders = document.Path.Split('/')[..^1];
            try
            {
                texts[i] = new RemoteComputerProjectDocument(
                    document.Path, Encoding.UTF8.GetString(
                        // What somebody says can be the name of a file or a font.
                        ProjectTranscriptFiles.IsTranscript(document.Path) ? document.Text
                            : JsonStrings.Replace(document.Text, text => Translate(text, uri, document.Path, folders))));
            }
            catch (JsonException ex)
            {
                throw new ProjectNotSyncableException(document.File, ProjectNotSyncableReason.Unreadable, ex);
            }
        });

        Dictionary<string, string> extras = FindExtras();
        string[] fonts = [.. _fonts.Files.Where(file => !SharedMediaFolders.IsBelow(_folder, file))];
        var contents = new ConcurrentDictionary<string, RemoteContent>(SyncedFiles.PathComparer);
        var used = _files.Values.Concat(_shared.Values).Concat(_usedSources.Values.SelectMany(files => files.Values)).ToHashSet(SyncedFiles.PathComparer);
        string[] paths = [.. used.Concat(extras.Values).Concat(fonts).Distinct(SyncedFiles.PathComparer)];
        await Parallel.ForEachAsync(paths, new ParallelOptions { MaxDegreeOfParallelism = MaxReaders, CancellationToken = cancellationToken },
            async (path, token) =>
            {
                if (_awaited.TryGetValue(path, out RemoteContent? awaited)) contents[path] = awaited;
                else if (await ReadContentAsync(path, token).ConfigureAwait(false) is { } content) contents[path] = content;
            }).ConfigureAwait(false);
        _services.Hashes.Save();

        JsonObject project = Parse(documents[0]);
        var version = new RemoteComputerProjectVersion(
            Path.GetFileNameWithoutExtension(_projectFile),
            FileFormat.Max(project[FileFormat.MinAppVersionKey]?.GetValue<string>(), FileFormat.Floor),
            texts,
            GetFiles(_files),
            [
                .. _usedSources.Keys.Order(StringComparer.Ordinal).Select(id => new RemoteComputerProjectSource(
                    id, [.. GetFiles(_usedSources[id]).OrderBy(file => file.Path != _sources[id].Name)], _sources[id].Reference))
                    // Without the one that the documents name, the others are of no use.
                    .Where(source => source.Files.Count > 0 && source.Files[0].Path == _sources[source.Id].Name),
            ],
            GetFiles(extras), GetFiles(_shared),
            [
                .. fonts.Where(contents.ContainsKey).Order(StringComparer.Ordinal).Select(file => new RemoteComputerProjectFont(
                    Path.GetFileName(file), _fonts.GetFamilies(file), contents[file])),
            ]);
        var places = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string path, RemoteContent content) in contents)
        {
            if (!_awaited.ContainsKey(path)) places.TryAdd(content.Sha256, path);
        }

        return new ProjectReading(version, ProjectVersionFile.GetHash(version), places, used, _sources, _foreign);

        RemoteComputerProjectFile[] GetFiles(Dictionary<string, string> files) =>
        [
            .. files.Where(file => contents.ContainsKey(file.Value)).OrderBy(file => file.Key, StringComparer.Ordinal)
                .Select(file => new RemoteComputerProjectFile(file.Key, contents[file.Value])),
        ];
    }

    // Null for a file that is not there, or that nobody can read right now.
    private async Task<RemoteContent?> ReadContentAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return await _services.Hashes.GetAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ---- the documents

    // The project file is the first one.
    private List<Document> ReadDocuments()
    {
        Document project = Read(_projectFile, RemoteComputerProjectVersion.ProjectPath);
        var documents = new List<Document> { project };
        string palettes = ProjectColorPaletteFile.GetPath(_projectFile);
        if (File.Exists(palettes)) documents.Add(Read(palettes, RemoteComputerProjectVersion.PalettesPath));

        JsonObject json = Parse(project);
        if (json["sharedMediaFolders"] is JsonObject folders)
        {
            // Whoever has the project can get these from where they are.
            foreach ((string name, JsonNode? remote) in folders)
            {
                if (remote is not null) _remoteFolders.Add(name);
            }
        }

        var found = new HashSet<string>(SyncedFiles.PathComparer);
        var scenes = new List<string>();
        foreach (JsonNode? item in json["items"] as JsonArray ?? [])
        {
            if ((item is JsonObject embedded ? embedded[nameof(CoreObject.Uri)] : item) is not JsonValue value || !value.TryGetValue(out string? reference)
                || Resolve(reference, UriHelper.CreateFromPath(_projectFile)) is not { } file || !File.Exists(file) || !found.Add(file)) continue;

            // A file that has come as something else does not become a document that nobody has looked through.
            if (!HasType(file, EditorConstants.SceneFileExtension)) throw new ProjectNotSyncableException(file, ProjectNotSyncableReason.Name);
            scenes.Add(file);
        }

        foreach (string file in scenes)
        {
            Document scene = Read(file, GetPath(file));
            documents.Add(scene);
            JsonObject content = Parse(scene);
            // A project outside its folder would lose them.
            string[] parts =
            [
                .. Scene.FindElementFiles(file, content).Where(element => HasType(element, EditorConstants.ElementFileExtension) && found.Add(element))
                    .Order(StringComparer.Ordinal),
            ];
            documents.AddRange(parts.AsParallel().AsOrdered().Select(part => Read(part, GetPath(part))));
            if (content[MediaFingerprintFile.SceneProperty] is JsonValue fingerprints && fingerprints.TryGetValue(out string? fingerprintsFile)
                && Resolve(fingerprintsFile, UriHelper.CreateFromPath(file)) is { } path && Path.GetFileName(path) == MediaFingerprintFile.FileName
                && File.Exists(path) && SharedMediaFolders.IsBelow(_folder, path) && found.Add(path))
                documents.Add(Read(path, GetPath(path)));
        }

        documents.AddRange(ProjectTranscriptFiles.Find(_folder).Select(transcript => ReadTranscript(transcript.File)).OfType<Document>());
        _folded.Clear();
        return documents.Find(document => !IsDistinct(document.Path)) is { } other ? throw new ProjectNotSyncableException(other.File, ProjectNotSyncableReason.Name) : documents;
    }

    private static bool HasType(string file, string extension) => Path.GetExtension(file).TrimStart('.').Equals(extension, StringComparison.OrdinalIgnoreCase);

    private string GetPath(string file)
    {
        if (!SharedMediaFolders.IsBelow(_folder, file)) throw new ProjectNotSyncableException(file, ProjectNotSyncableReason.Outside);

        string path = GetRelativePath(_folder, file);
        return IsPortable(path) && !IsReserved(path) ? path : throw new ProjectNotSyncableException(file, ProjectNotSyncableReason.Name);
    }

    private static string GetRelativePath(string folder, string file) => Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/');

    private static Document Read(string file, string path)
    {
        FileStamp stamp = FileStamp.Of(file);
        try
        {
            byte[] text = ReadBytes(file);
            return new Document(path, file, text.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? text[Encoding.UTF8.Preamble.Length..] : text, stamp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ProjectNotSyncableException(file, ProjectNotSyncableReason.Unreadable, ex);
        }
    }

    // The project can do without one that is damaged.
    private Document? ReadTranscript(string file)
        => Read(file, GetPath(file)) is var transcript && ProjectVersionFile.IsObject(Encoding.UTF8.GetString(transcript.Text)) ? transcript : null;

    // A window can save the document meanwhile.
    private static byte[] ReadBytes(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static JsonObject Parse(Document document)
    {
        try
        {
            return JsonNode.Parse(document.Text) as JsonObject ?? throw new JsonException("The document is no object.");
        }
        catch (JsonException ex)
        {
            throw new ProjectNotSyncableException(document.File, ProjectNotSyncableReason.Unreadable, ex);
        }
    }

    // ---- the files that they name

    // The form that a text has on every computer when it names a file, or null when it stays as it is. folders lead to the document.
    private string? Translate(string text, Uri document, string path, string[] folders)
    {
        if (SharedMediaFolders.IsReference(text))
        {
            AddShared(text, document, path);
            return null;
        }

        bool isAbsolute = IsAbsolute(text);
        string? file = isAbsolute || CanNameFile(text) ? Resolve(text, document) : null;
        // An element that is excluded from its scene still has its file, which is no part of the project any more.
        if (file is null || IsDocument(file))
        {
            if (file is null) _fonts.Look(text);
            return isAbsolute && file is not null && SharedMediaFolders.IsBelow(_folder, file) ? GetReference(file, document) : null;
        }

        lock (_gate)
        {
            string? reference = ProjectReference.SeenFromProject(text, folders);
            if (!_sourceIds.TryGetValue(file, out string? id) && reference is not null && _references.TryGetValue(reference, out string? named) && !Exists(file))
                id = named;
            if (id is null)
            {
                // Nobody even looks whether it is there: it can be on another computer of the network.
                bool isInFolder = SharedMediaFolders.IsBelow(_folder, file);
                if (_foreign.Contains(file) || (!isInFolder && IsForeign(file, document))) return null;

                bool isHere = _awaited.ContainsKey(file) || Exists(file);
                if (isInFolder && IsPortable(GetRelativePath(_folder, file)) && (!isHere || IsReserved(GetRelativePath(_folder, file)) || TryAddOwn(file)))
                    return isAbsolute ? GetReference(file, document) : null;

                // Nobody has it, and it can as well be a text that looks like the name of a file.
                if (!isHere) return null;

                id = Guid.NewGuid().ToString("N")[..16];
                _sources[id] = new SyncedSource(file, GetName(file));
                _sourceIds[file] = id;
                if (!isInFolder) _adopted.Add((path, OutsideFile.Of(file, document.LocalPath, _services.SharedMediaFolders, folder: null)));
            }

            // Another file can have the name in the history already, seen from another computer.
            if (_sources[id].Reference is null && reference is not null
                && (_references.TryAdd(reference, id) || _references.TryAdd(reference = UriHelper.CreateFromPath(file).AbsoluteUri, id)))
                _sources[id] = _sources[id] with { Reference = reference };

            if (!_usedSources.ContainsKey(id)) _usedSources[id] = FindParts(_sources[id]);
            return $"{RemoteComputerProjectVersion.Scheme}:{id}/{string.Join('/', _sources[id].Name.Split('/').Select(UriHelper.EscapePathComponent))}";
        }
    }

    private static string GetReference(string file, Uri document)
        => UriHelper.ToPersistedReference(UriHelper.ToSerializedUri(UriHelper.CreateFromPath(file), document));

    private static bool IsAbsolute(string text)
        => text.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            || (text.Length > 2 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] is '/' or '\\');

    // The files outside the folder that a document names, whether or not they are there.
    public static IReadOnlyCollection<OutsideFile> FindOutside(string folder, string document, byte[] text, SharedMediaFolders sharedMediaFolders)
    {
        var found = new HashSet<(string File, string? Folder)>();
        Uri uri = UriHelper.CreateFromPath(document);
        JsonStrings.Replace(text, name =>
        {
            if (SharedMediaFolders.IsReference(name))
            {
                if (sharedMediaFolders.TryResolve(name, out Uri? shared, out string? sharedFolder)) found.Add((Path.GetFullPath(shared.LocalPath), sharedFolder));
            }
            else if ((IsAbsolute(name) || CanNameFile(name)) && Resolve(name, uri) is { } file && !SharedMediaFolders.IsBelow(folder, file))
            {
                found.Add((file, null));
            }

            return null;
        });
        return [.. found.Select(file => OutsideFile.Of(file.File, document, sharedMediaFolders, file.Folder))];
    }

    private bool IsForeign(string file, Uri document, string? folder = null)
        => _foreign.Count > 0 && OutsideFile.Of(file, document.LocalPath, _services.SharedMediaFolders, folder).Names.Any(_foreign.Contains);

    // Most texts are types and values.
    private static bool CanNameFile(string text)
    {
        if (text.Length is 0 or > MaxPathLength || text[0] is '[' or '#' or '{' or '<') return false;

        string type = text[(text.LastIndexOf('.') + 1)..];
        return type.Length is > 0 and <= MaxTypeLength && type.Length < text.Length && type.All(char.IsAsciiLetterOrDigit) && type.Any(char.IsAsciiLetter)
            && !text.AsSpan().ContainsAny('\r', '\n', '"');
    }

    private static string? Resolve(string? text, Uri document)
    {
        try
        {
            Uri uri = UriHelper.ResolvePersistedReference(text, document);
            return uri.IsFile ? Path.GetFullPath(uri.LocalPath) : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException or PathTooLongException or InvalidOperationException)
        {
            return null;
        }
    }

    private bool Exists(string file) => _exists.GetOrAdd(file, File.Exists);

    // What Beutl and Git keep in the folder of a project belongs to one computer. Windows takes several names for one.
    public static bool IsReserved(string path) => path.Split('/').Select(part => part.TrimEnd(' ', '.')).Any(part
        => part.Equals(EditorConstants.BeutlFolder, StringComparison.OrdinalIgnoreCase) || part.Equals(".git", StringComparison.OrdinalIgnoreCase)
            || part.StartsWith("git~", StringComparison.OrdinalIgnoreCase));

    // Every system can have a file with the name. Windows leaves out what a name ends with, and "a:b" is a part of the file "a" there.
    public static bool IsPortable(string path)
        => path.Split('/').All(part => part.Length > 0 && !part.Any(PortableFileName.IsInvalidCharacter) && part[^1] is not (' ' or '.')
            && !PortableFileName.IsWindowsReservedName(part));

    // False when it needs a file that not every system can have in the same place.
    private bool TryAddOwn(string file)
    {
        if (_files.ContainsKey(GetRelativePath(_folder, file))) return true;

        // A page in the folder of the project itself is not all that is in it.
        (string Path, string File)[] parts =
        [
            .. FindNeighbours(file).Where(part => SharedMediaFolders.IsBelow(_folder, part) && !IsDocument(part))
                .Select(part => (GetRelativePath(_folder, part), part)).Where(part => !IsReserved(part.Item1)),
        ];
        if (!IsDistinct(GetRelativePath(_folder, file)) || !parts.All(part => IsPortable(part.Path) && IsDistinct(part.Path))) return false;

        _files[GetRelativePath(_folder, file)] = file;
        foreach ((string path, string part) in parts) _files.TryAdd(path, part);
        return true;
    }

    // False for a file next to "a.png" that is called "A.png". Windows and macOS have no place for both.
    private bool IsDistinct(string path)
    {
        if (!OperatingSystem.IsLinux()) return true;

        string folded = path.Normalize(NormalizationForm.FormC).ToUpperInvariant();
        return _folded.TryAdd(folded, path) || _folded[folded] == path;
    }

    public static bool IsDocument(string file)
        => Path.GetExtension(file).TrimStart('.').ToLowerInvariant()
                is EditorConstants.ProjectFileExtension or EditorConstants.SceneFileExtension or EditorConstants.ElementFileExtension
            || Path.GetFileName(file) == MediaFingerprintFile.FileName
            || file.EndsWith(ProjectColorPaletteFile.Suffix, StringComparison.OrdinalIgnoreCase)
            || ProjectTranscriptFiles.IsTranscript(file);

    private void AddShared(string reference, Uri document, string path)
    {
        if (!_services.SharedMediaFolders.TryResolve(reference, out Uri? uri, out string? name) || _remoteFolders.Contains(name)) return;

        string file = Path.GetFullPath(uri.LocalPath), folder = _services.SharedMediaFolders.GetLocation(name);
        if (IsForeign(file, document, name)) return;

        lock (_gate)
        {
            if (!Exists(file) || !_shared.TryAdd($"{name}/{GetRelativePath(folder, file)}", file)) return;

            // Nobody keeps what was known of these, so they are new each time.
            _adopted.Add((path, OutsideFile.Of(file, document.LocalPath, _services.SharedMediaFolders, name)));

            foreach (string part in FindNeighbours(file).Where(part => SharedMediaFolders.IsBelow(folder, part)))
                _shared.TryAdd($"{name}/{GetRelativePath(folder, part)}", part);
        }
    }

    // The files that a page or a 3D model needs around it.
    internal static IEnumerable<string> FindNeighbours(string file)
    {
        try
        {
            if (WebPageFiles.IsPage(file)) return [.. WebPageFiles.Find(file)];
            if (ProjectAssetService.IsModel(file)) return FindModelFiles(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It is no use on this computer either.
        }

        return [];
    }

    // Reading a model can take a while. Its materials name files as well.
    private static readonly ConcurrentDictionary<string, (string File, FileStamp Stamp)[]> s_models = [];

    private static IEnumerable<string> FindModelFiles(string model)
    {
        if (!s_models.TryGetValue(model, out (string File, FileStamp Stamp)[]? files) || files.Any(file => FileStamp.Of(file.File) != file.Stamp))
        {
            files = [.. ProjectAssetService.ReadModelFiles(UriHelper.CreateFromPath(model)).Append(model).Distinct().Select(file => (file, FileStamp.Of(file)))];
            s_models[model] = files;
        }

        return files.Select(file => file.File);
    }

    private static string GetName(string file)
    {
        try
        {
            return ProjectAssetService.IsModel(file)
                ? GetRelativePath(ResourceRelocationService.GetModelFileLayout(file, [.. FindNeighbours(file)]).Directory, file)
                : Path.GetFileName(file);
        }
        catch (IOException)
        {
            // The files are on several drives.
            return Path.GetFileName(file);
        }
    }

    // The files of a source by their paths in it.
    private Dictionary<string, string> FindParts(SyncedSource source)
    {
        string root = source.Root;
        var parts = new Dictionary<string, string>(StringComparer.Ordinal) { [source.Name] = source.Path };
        if (!WebPageFiles.IsPage(source.Path) && !ProjectAssetService.IsModel(source.Path)) return parts;

        foreach (string part in FindNeighbours(source.Path).Concat(_awaited.Keys).Where(part => SharedMediaFolders.IsBelow(root, part) && !IsDocument(part)))
            parts.TryAdd(GetRelativePath(root, part), part);
        return parts;
    }

    // What the user has collected for the project without using it yet. In a folder with other things, only the fonts belong to it.
    private Dictionary<string, string> FindExtras()
    {
        string resources = Path.Combine(_folder, "resources");
        bool isOwnFolder = ProjectDiskDeletion.Resolve(_projectFile, _services.ProtectedFolders) is { IsFolder: true };
        var known = _files.Values.Concat(_usedSources.Values.SelectMany(files => files.Values)).ToHashSet(SyncedFiles.PathComparer);
        return ProjectAssetPaths.EnumerateFiles(isOwnFolder ? resources : Media.FontManager.GetProjectFontsDirectory(_folder), CancellationToken.None)
            .Where(file => !known.Contains(file) && !IsDocument(file) && !_awaited.ContainsKey(file) && !Path.GetFileName(file).StartsWith('.'))
            .Select(file => (Path: GetRelativePath(_folder, file), File: file)).Where(file => IsPortable(file.Path) && !IsReserved(file.Path))
            .ToDictionary(file => file.Path, file => file.File, StringComparer.Ordinal);
    }
}
