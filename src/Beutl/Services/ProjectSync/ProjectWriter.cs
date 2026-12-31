using System.Text;
using System.Text.Json.Nodes;
using Beutl.Editor;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Serialization;

namespace Beutl.Services.ProjectSync;

// Puts a version of a project into its folder. The documents are written at once, so that the project can be opened, and the files
// that this computer lacks are awaited. Nothing is written elsewhere: a file that the project names somewhere else stays as it is
// there. No window may have the project meanwhile.
internal sealed class ProjectWriter
{
    private const string ResourcesFolder = "resources";

    private readonly string _projectFile;
    private readonly string _folder;
    private readonly RemoteComputerProjectVersion _version;
    private readonly ProjectSyncServices _services;
    private readonly Dictionary<string, SyncedSource> _sources;
    private readonly Dictionary<string, RemoteContent> _awaited = new(SyncedFiles.PathComparer);
    // Places that something has already, and the folders above them.
    private readonly HashSet<string> _taken = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _takenFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _foreign;
    private string[] _previous = [];
    private (string File, byte[] Text)[] _documents = [];

    private ProjectWriter(string projectFile, RemoteComputerProjectVersion version, SyncedFiles known, ProjectSyncServices services)
    {
        _projectFile = Path.GetFullPath(projectFile);
        _folder = Path.GetDirectoryName(_projectFile)!;
        _version = version;
        _services = services;
        _sources = new Dictionary<string, SyncedSource>(known.Sources, StringComparer.Ordinal);
        _foreign = new HashSet<string>(known.Foreign, SyncedFiles.PathComparer);
        foreach (RemoteComputerProjectFile file in version.Files.Concat(version.Extras)) Take(GetFullPath(file.Path));
    }

    private void Take(string place)
    {
        _taken.Add(place);
        for (string? folder = Path.GetDirectoryName(place); folder is not null && SharedMediaFolders.IsBelow(_folder, folder) && _takenFolders.Add(folder);)
            folder = Path.GetDirectoryName(folder);
    }

    // Contents of a project that are on their way, or that something else has taken the place of, by hash. Git leaves the folder out.
    public static string GetStorePath(string projectFile, string sha256)
        => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(projectFile))!, EditorConstants.BeutlFolder, "sync", sha256);

    // Finds out where everything goes and what is still to come, and writes nothing yet. Whoever keeps what is known of the project keeps
    // Files before anything is written, so that a document from another computer never passes for one of this one.
    public static async Task<ProjectWriter> PrepareAsync(
        string projectFile, RemoteComputerProjectVersion version, SyncedFiles known, ProjectSyncServices services, CancellationToken cancellationToken)
    {
        var writer = new ProjectWriter(projectFile, version, known, services);
        await writer.PlaceSourcesAsync(cancellationToken).ConfigureAwait(false);
        writer._previous = [.. writer.FindPreviousDocuments()];
        writer._documents = [.. version.Documents.Select(document => (writer.GetDocumentPath(document.Path), writer.Localize(document)))];
        writer.FindForeign();
        await writer.FindMissingAsync(cancellationToken).ConfigureAwait(false);
        writer.Files = new SyncedFiles(writer._sources, writer._awaited, [.. writer._foreign]);
        return writer;
    }

    // What there is to know of the files of the project once the documents are written.
    public SyncedFiles Files { get; private set; } = SyncedFiles.None;

    // Puts contents that have arrived in the store of the project into their places. What was there before goes into the store.
    public static void Place(string projectFile, RemoteContent content, IReadOnlyList<string> files, ProjectSyncServices services)
    {
        string stored = GetStorePath(projectFile, content.Sha256);
        for (int i = 0; i < files.Count; i++)
        {
            string file = files[i];
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (File.Exists(file) && services.Hashes.Find(file) is { } before && before.Sha256 != content.Sha256)
                File.Move(file, GetStorePath(projectFile, before.Sha256), overwrite: true);

            if (i < files.Count - 1) File.Copy(stored, file, overwrite: true);
            else File.Move(stored, file, overwrite: true);
            services.Hashes.Remember(file, content);
        }
    }

    private string GetFullPath(string path) => Path.GetFullPath(Path.Combine(_folder, path.Replace('/', Path.DirectorySeparatorChar)));

    private string GetDocumentPath(string path) => path switch
    {
        RemoteComputerProjectVersion.ProjectPath => _projectFile,
        RemoteComputerProjectVersion.PalettesPath => ProjectColorPaletteFile.GetPath(_projectFile),
        _ => GetFullPath(path),
    };

    // ---- the files elsewhere

    private async Task PlaceSourcesAsync(CancellationToken cancellationToken)
    {
        // Those that the documents name, whether or not the other computer still has the file.
        var used = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (RemoteComputerProjectDocument document in _version.Documents)
        {
            if (!CanNameSources(document)) continue;

            JsonStrings.Replace(Encoding.UTF8.GetBytes(document.Text), text =>
            {
                if (Parse(text) is var (id, name)) used.TryAdd(id, name);
                return null;
            });
        }

        // Something else can have the place of one that the project does not name any more. Until then, an earlier version finds it there.
        foreach ((string id, SyncedSource source) in _sources.ToArray())
        {
            if (!used.ContainsKey(id) && SharedMediaFolders.IsBelow(_folder, source.Path) && (_taken.Contains(source.Path) || !File.Exists(source.Path)))
                _sources.Remove(id);
        }

        ILookup<string, RemoteComputerProjectSource> sources = _version.Sources.ToLookup(source => source.Id);
        var added = new List<(string Id, string Name, RemoteComputerProjectSource? Source)>();
        foreach ((string id, string name) in used)
        {
            RemoteComputerProjectSource? source = sources[id].FirstOrDefault();
            // What comes is what the version says that it is.
            if (source is not null && source.Files[0].Path != name) throw new InvalidDataException("A document names a file that the version does not have.");
            if (_sources.TryGetValue(id, out SyncedSource? known) && known.Name == name
                && (SharedMediaFolders.IsBelow(_folder, known.Path) || source is null || await IsSameAsync(known, source, cancellationToken).ConfigureAwait(false)))
            {
                // It stays there, also when the file is still to come.
                Take(IsGroup(name, source) ? known.Root : known.Path);
                if (known.Reference is null) _sources[id] = known with { Reference = source?.Reference };
            }
            else
                added.Add((id, name, source));
        }

        foreach ((string id, string name, RemoteComputerProjectSource? source) in added)
            _sources[id] = await FindPlaceAsync(name, source, cancellationToken).ConfigureAwait(false) with { Reference = source?.Reference };
    }

    // Also for one that is away with its drive.
    private async Task<bool> IsSameAsync(SyncedSource known, RemoteComputerProjectSource source, CancellationToken cancellationToken)
    {
        if (!File.Exists(known.Path)) return true;
        if (!await HasAsync(known.Path, source.Files[0].Content, cancellationToken).ConfigureAwait(false)) return false;

        foreach (RemoteComputerProjectFile part in source.Files.Skip(1))
        {
            if (!await HasAsync(GetPartPath(known.Root, part.Path), part.Content, cancellationToken).ConfigureAwait(false)) return false;
        }

        return true;
    }

    private async Task<bool> HasAsync(string file, RemoteContent content, CancellationToken cancellationToken)
    {
        try
        {
            return new FileInfo(file) is { Exists: true } info && info.Length == content.Size
                && await _services.Hashes.GetAsync(file, cancellationToken).ConfigureAwait(false) == content;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // It needs other files, or can come to need them.
    private static bool IsGroup(string name, RemoteComputerProjectSource? source)
        => name.Contains('/') || source?.Files.Count > 1 || WebPageFiles.IsPage(name) || ProjectAssetService.IsModel(name);

    // A file goes next to those that the user has collected for the project, and a group into a folder of its own.
    private async Task<SyncedSource> FindPlaceAsync(string name, RemoteComputerProjectSource? source, CancellationToken cancellationToken)
    {
        string resources = Path.Combine(_folder, ResourcesFolder), fileName = MakePortable(name[(name.LastIndexOf('/') + 1)..]);
        string stem = Path.GetFileNameWithoutExtension(fileName), type = Path.GetExtension(fileName);
        bool isGroup = IsGroup(name, source);
        for (int number = 0; ; number++)
        {
            string suffix = number == 0 ? "" : $"_{number.ToString(CultureInfo.InvariantCulture)}";
            string place = isGroup ? Path.Combine(resources, stem + suffix) : Path.Combine(resources, stem + suffix + type);
            if (_taken.Contains(place) || _takenFolders.Contains(place)) continue;
            // The same file can be there from before, as when the project was brought along.
            if (Path.Exists(place) && (isGroup || source is null || !await HasAsync(place, source.Files[0].Content, cancellationToken).ConfigureAwait(false))) continue;

            Take(place);
            return new SyncedSource(isGroup ? GetPartPath(place, name) : place, name);
        }
    }

    // Other files find this one by its name, so it keeps the name wherever the system allows it.
    private static string GetPartPath(string root, string name)
        => Path.GetFullPath(Path.Combine([root, .. name.Split('/').Select(part => OperatingSystem.IsWindows() ? MakePortable(part) : part)]));

    public static string MakePortable(string name)
    {
        string portable = PortableFileName.RemoveInvalidCharacters(name).TrimEnd(' ', '.');
        return portable.Length == 0 ? "file" : PortableFileName.IsWindowsReservedName(portable) ? $"_{portable}" : portable;
    }

    // A transcript has what somebody says, which names nothing.
    private static bool CanNameSources(RemoteComputerProjectDocument document)
        => document.Text.Contains(RemoteComputerProjectVersion.Scheme, StringComparison.Ordinal) && !ProjectTranscriptFiles.IsTranscript(document.Path);

    // The source that a text of a document names.
    private static (string Id, string Name)? Parse(string text)
    {
        const string start = RemoteComputerProjectVersion.Scheme + ":";
        if (!text.StartsWith(start, StringComparison.Ordinal) || text.IndexOf('/') is not (> 0 and var end)) return null;

        string name = string.Join('/', text[(end + 1)..].Split('/').Select(Uri.UnescapeDataString));
        // Nothing that comes later becomes a document that nobody has looked through.
        return name.Split('/').Any(part => part is "" or "." or "..") || ProjectReader.IsDocument(MakePortable(name[(name.LastIndexOf('/') + 1)..]))
            ? null : (text[start.Length..end], name);
    }

    // ---- the documents

    // All of the documents, or none.
    public void Write()
    {
        Directory.CreateDirectory(_folder);
        HashSet<string> kept = [.. _documents.Select(document => Fold(document.File))];
        using StorageWriteTransaction transaction = StorageWriteTransaction.Begin();
        foreach (string file in _previous.Where(file => !kept.Contains(Fold(file)) && IsPart(file))) StorageWriteTransaction.Delete(file);

        // Earlier versions of Beutl look at the project file first, whether they can read the others.
        Write(_documents[0], isGate: true);
        try
        {
            transaction.WriteInBatch(() => Parallel.ForEach(_documents.Skip(1), document => Write(document, isGate: false)));
        }
        // Of those that are written at the same time.
        catch (AggregateException ex) when (ex.Flatten().InnerExceptions is [var first, ..])
        {
            throw first;
        }

        // A scene takes in every file of an element in its folder, such as one that was removed here some time ago.
        foreach ((string file, byte[] text) in _documents.Where(document => Path.GetExtension(document.File).Equals(".scene", StringComparison.OrdinalIgnoreCase)))
        {
            if (JsonNode.Parse(text) is not JsonObject scene) continue;
            foreach (string left in Scene.FindElementFiles(file, scene).Where(element => !kept.Contains(Fold(element)) && IsPart(element)))
                StorageWriteTransaction.Delete(left);
        }

        transaction.Commit();
    }

    // Whatever a document says, only what Beutl itself writes into the folder of the project is ever deleted. Transcripts stay, as an earlier
    // version of Beutl does not send them, and they take long to make.
    private bool IsPart(string file)
        => SharedMediaFolders.IsBelow(_folder, file) && (Path.GetExtension(file).ToLowerInvariant() is ".scene" or ".belm"
            || Path.GetFileName(file) == MediaFingerprintFile.FileName || file == ProjectColorPaletteFile.GetPath(_projectFile));

    // What the documents of the version name and those that were here did not name.
    private void FindForeign()
    {
        var own = _previous.SelectMany(file => ProjectReader.FindOutside(_folder, file, File.ReadAllBytes(file), _services.SharedMediaFolders))
            .Where(file => !file.Names.Any(_foreign.Contains)).Select(file => file.Path)
            .Concat(_sources.Values.Select(source => source.Path)).ToHashSet(SyncedFiles.PathComparer);
        OutsideFile[] named =
        [
            .. _documents.SelectMany(document => ProjectReader.FindOutside(_folder, document.File, document.Text, _services.SharedMediaFolders))
                .Where(file => !own.Contains(file.Path)),
        ];
        _foreign.Clear();
        _foreign.UnionWith(named.SelectMany(file => file.Names));
    }

    private static void Write((string File, byte[] Text) document, bool isGate)
    {
        if (File.Exists(document.File) && File.ReadAllBytes(document.File).AsSpan().SequenceEqual(document.Text)) return;

        Directory.CreateDirectory(Path.GetDirectoryName(document.File)!);
        JsonHelper.WriteAtomically(
            document.File, writer => writer.WriteRawValue(document.Text, skipInputValidation: true), journal: true, isCompatibilityGate: isGate);
    }

    // A project that cannot be read has nothing that could be taken for a part of the version.
    private IReadOnlyList<string> FindPreviousDocuments()
    {
        try
        {
            return File.Exists(_projectFile) ? ProjectReader.FindDocuments(_projectFile, _services) : [];
        }
        catch (ProjectNotSyncableException)
        {
            return [];
        }
    }

    // The same for names that some systems take for one.
    private static string Fold(string path) => path.Normalize(NormalizationForm.FormC).ToUpperInvariant();

    private byte[] Localize(RemoteComputerProjectDocument document)
    {
        byte[] text = Encoding.UTF8.GetBytes(document.Text);
        if (!CanNameSources(document)) return text;

        Uri uri = UriHelper.CreateFromPath(GetDocumentPath(document.Path));
        return JsonStrings.Replace(text, reference => Parse(reference) is var (id, _)
            ? UriHelper.ToPersistedReference(UriHelper.ToSerializedUri(UriHelper.CreateFromPath(_sources[id].Path), uri))
            : null);
    }

    // ---- the files

    private async Task FindMissingAsync(CancellationToken cancellationToken)
    {
        foreach (RemoteComputerProjectFile file in _version.Files) await LookForAsync(GetFullPath(file.Path), file.Content, cancellationToken).ConfigureAwait(false);
        foreach (RemoteComputerProjectSource source in _version.Sources)
        {
            // One elsewhere is the same, or it is away and comes back by itself.
            if (!_sources.TryGetValue(source.Id, out SyncedSource? place) || !SharedMediaFolders.IsBelow(_folder, place.Path)) continue;

            await LookForAsync(place.Path, source.Files[0].Content, cancellationToken).ConfigureAwait(false);
            foreach (RemoteComputerProjectFile part in source.Files.Skip(1))
                await LookForAsync(GetPartPath(place.Root, part.Path), part.Content, cancellationToken).ConfigureAwait(false);
        }

        foreach (RemoteComputerProjectFile file in _version.Extras) AddUnlessThere(GetFullPath(file.Path), file.Content);
        foreach (RemoteComputerProjectFile file in _version.Shared)
        {
            int end = file.Path.IndexOf('/');
            if (end > 0 && SharedMediaFolders.IsValidName(file.Path[..end]))
                AddUnlessThere(GetPartPath(_services.SharedMediaFolders.GetLocation(file.Path[..end]), file.Path[(end + 1)..]), file.Content);
        }

        IReadOnlyDictionary<string, IReadOnlyList<string>> families = _services.Fonts.GetFontFiles();
        foreach (RemoteComputerProjectFont font in _version.Fonts.Where(font => font.Families.Any(family => !families.ContainsKey(family))))
            AddUnlessThere(Path.Combine(Media.FontManager.GetProjectFontsDirectory(_folder), MakePortable(font.Name)), font.Content);
    }

    private async Task LookForAsync(string file, RemoteContent content, CancellationToken cancellationToken)
    {
        if (!await HasAsync(file, content, cancellationToken).ConfigureAwait(false)) _awaited[file] = content;
    }

    private void AddUnlessThere(string file, RemoteContent content)
    {
        if (!File.Exists(file)) _awaited.TryAdd(file, content);
    }
}
