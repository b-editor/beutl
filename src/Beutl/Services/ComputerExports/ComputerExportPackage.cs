using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Editor;
using Beutl.Graphics;
using Beutl.Graphics3D.Models;
using Beutl.IO;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Serialization;

namespace Beutl.Services.ComputerExports;

// How the export panel has set up an export. Video and Audio are the settings of the encoder that Format names, as it writes them.
internal sealed record ComputerExportSettings(
    string FileName, RemoteComputerExportFormat Format, JsonObject? Video, JsonObject? Audio, FrameFitMode FrameFit, int Supersampling, long? SizeLimit);

// A file of this computer, and where it goes in the folder of the export. Streams is what the export reads from a media file.
internal sealed record PackedFile(string Path, string Source, MediaMode? Streams = null);

// A scene for another computer: the project file, and the files that the export reads. The project is a copy in which every
// reference names a file in the folder of the export. Made on a worker from what SceneSnapshot has captured.
internal sealed class ComputerExportPackage
{
    public const string ProjectPath = "project.bep";
    public const string JobPath = "job.json";
    // A page can only reach what is in its folder. One this large holds other things too, such as a whole project.
    private const long LargePageFolder = 500_000_000;
    private const int ManyPageFiles = 2000;
    private static readonly SearchValues<string> s_textCalls = SearchValues.Create(
        [nameof(CSharpScriptCanvas.FillText), nameof(CSharpScriptCanvas.StrokeText), nameof(CSharpScriptCanvas.MeasureText)], StringComparison.Ordinal);
    private const int MaxNameLength = 1000;
    // One drive gives no more to more readers.
    private const int MaxReaders = 4;
    private static readonly string[] s_pageTexts = [".html", ".htm", ".css", ".js", ".mjs", ".json", ".svg"];

    // Stands for the drives of this computer in the references of the project while they are looked for. No text has it.
    private readonly string _rootName = $"beutl-{Guid.NewGuid():N}-";
    private readonly List<PackedFile> _files = [];
    // Where the file that a source names is among them.
    private readonly Dictionary<string, int> _places = new(StringComparer.Ordinal);
    // Files that are named and not sent, with the place that they have in the project instead.
    private readonly Dictionary<string, string> _absent = new(StringComparer.Ordinal);
    // The files of scenes and elements.
    private readonly HashSet<string> _objectFiles = new(StringComparer.Ordinal);
    private readonly HashSet<string> _types = new(StringComparer.Ordinal);
    private readonly HashSet<string> _fontNames = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, IReadOnlyList<string>> _fontFiles = null!;
    private SearchValues<string> _fontFamilies = null!;
    private string _defaultFont = "";

    private ComputerExportPackage(Guid scene) => Scene = scene;

    public Guid Scene { get; }

    // The project file.
    public byte[] Project { get; private set; } = [];

    // The oldest version of Beutl that reads it.
    public string MinAppVersion { get; private set; } = "";

    public IReadOnlyList<PackedFile> Files => _files;

    // The types that the project names and this computer knows.
    public IReadOnlyList<string> Types { get; private set; } = [];

    // How this computer knows the fonts among the files.
    public RemoteComputerExportFonts Fonts { get; private set; } = null!;

    // The objects that this computer cannot read either.
    public IReadOnlyList<Guid> Unreadable { get; private init; } = [];

    // range is the part of the scene that is exported, or null for all of it, and minAppVersion what the project asks for.
    public static ComputerExportPackage Create(
        SceneSnapshot.SceneCapture capture, TimeRange? range, RemoteComputerExportFormat format, FontManager fonts, string minAppVersion)
    {
        using DeserializationIncidents.Capture reading = DeserializationIncidents.BeginCapture();
        Scene scene = SceneSnapshot.Materialize(capture);
        if (range is { } part)
        {
            scene.Start.Value = part.Start;
            scene.Duration.Value = part.Duration;
        }

        IReadOnlyDictionary<string, IReadOnlyList<string>> fontFiles = fonts.GetFontFiles();
        var package = new ComputerExportPackage(scene.Id.Value)
        {
            Unreadable = [.. reading.Incidents.Select(incident => incident.ObjectId).OfType<Guid>().Distinct()],
            _fontFiles = fontFiles,
            _defaultFont = fonts.DefaultTypeface.FontFamily.Name,
            _fontFamilies = SearchValues.Create([.. fontFiles.Keys.Where(name => name.Length > 0)], StringComparison.Ordinal),
        };
        package.AddSources(ExportSourceValidator.EnumerateFileSources(
            scene, ExportRange.From(scene), format.Video is not null, format.Audio is not null,
            Rational.TryParse(format.Video?.FrameRate, CultureInfo.InvariantCulture, out Rational rate) ? rate : null));
        package.WriteProject(capture.Project, minAppVersion, fonts);
        return package;
    }

    // Reads the files for their contents, and writes the project and the description of the export into folder. The result has
    // everything that the other computer needs. Files that this computer cannot read either are of no use there and no obstacle.
    public async Task<(RemoteContent Job, IReadOnlyList<RemoteContentFile> Files)> PackAsync(
        string folder, ComputerExportSettings settings, DecoderRegistry decoders, ContentHashes hashes, CancellationToken cancellationToken)
    {
        string projectFile = Path.Combine(folder, ProjectPath), jobFile = Path.Combine(folder, JobPath);
        await File.WriteAllBytesAsync(projectFile, Project, cancellationToken).ConfigureAwait(false);
        var packed = new RemoteComputerExportFile[_files.Count + 1];
        packed[^1] = new RemoteComputerExportFile(ProjectPath, await ContentHashes.ComputeAsync(projectFile, cancellationToken).ConfigureAwait(false));
        await Parallel.ForAsync(0, _files.Count, new ParallelOptions { MaxDegreeOfParallelism = MaxReaders, CancellationToken = cancellationToken },
            async (i, token) =>
            {
                PackedFile file = _files[i];
                RemoteContent content = await hashes.GetAsync(file.Source, token).ConfigureAwait(false);
                MediaMode readable = 0;
                foreach (MediaMode stream in (ReadOnlySpan<MediaMode>)[MediaMode.Video, MediaMode.Audio])
                {
                    if (file.Streams?.HasFlag(stream) == true && MediaCheck.CanOpen(decoders, file.Source, stream)) readable |= stream;
                }

                packed[i] = new RemoteComputerExportFile(file.Path, content, readable == 0 ? null : readable.ToString());
            }).ConfigureAwait(false);
        hashes.Save();
        var job = new RemoteComputerExportJob(
            settings.FileName, ProjectPath, Scene, packed, settings.Format,
            settings.Video is null ? null : JsonSerializer.SerializeToElement(settings.Video, JsonHelper.SerializerOptions),
            settings.Audio is null ? null : JsonSerializer.SerializeToElement(settings.Audio, JsonHelper.SerializerOptions),
            settings.FrameFit.ToString(), settings.Supersampling, settings.SizeLimit, Unreadable.Count > 0 ? Unreadable : null, Fonts);
        await File.WriteAllBytesAsync(jobFile, JsonSerializer.SerializeToUtf8Bytes(job, RemoteJson.Options), cancellationToken).ConfigureAwait(false);
        RemoteContent description = await ContentHashes.ComputeAsync(jobFile, cancellationToken).ConfigureAwait(false);
        return (description,
        [
            .. _files.Zip(packed, (file, entry) => new RemoteContentFile(entry.Content, file.Source)),
            new RemoteContentFile(packed[^1].Content, projectFile),
            new RemoteContentFile(description, jobFile),
        ]);
    }

    private void AddSources(IEnumerable<IFileSource> sources)
    {
        foreach (IFileSource source in sources)
        {
            string file = source.Uri.LocalPath;
            MediaMode? streams = source switch
            {
                VideoSource => MediaMode.Video,
                SoundSource => MediaMode.Audio,
                _ => null,
            };
            if (_places.TryGetValue(file, out int place))
            {
                if (streams is not null) _files[place] = _files[place] with { Streams = (_files[place].Streams ?? 0) | streams };
                continue;
            }

            switch (source)
            {
                case HtmlSource:
                    AddFolder("pages", file, Path.GetDirectoryName(file)!, FindPageFiles(file));
                    break;
                case ModelSource model:
                    (string folder, string[] parts) = ResourceRelocationService.GetModelFileLayout(file, [.. model.Dependencies]);
                    AddFolder("models", file, folder, parts);
                    break;
                default:
                    Add("media", file, streams);
                    break;
            }
        }
    }

    // Decoders go by the ending of the name. The rest can have characters that the other system does not allow.
    private void Add(string kind, string file, MediaMode? streams = null)
    {
        _places[file] = _files.Count;
        _files.Add(new PackedFile($"{kind}/{_files.Count}{GetFileType(file)}", file, streams));
    }

    // The files find each other by their names. main is the one that the source names.
    private void AddFolder(string kind, string main, string folder, IEnumerable<string> files)
    {
        string root = $"{kind}/{_files.Count}/";
        foreach (string file in files.Append(main).Distinct(StringComparer.Ordinal).Where(File.Exists))
        {
            if (file == main) _places[main] = _files.Count;
            _files.Add(new PackedFile(root + Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/'), file));
        }
    }

    private static string GetFileType(string file)
        => Path.GetExtension(file) is { Length: > 1 } type && type.Skip(1).All(char.IsAsciiLetterOrDigit) ? type.ToLowerInvariant() : "";

    private static IEnumerable<string> FindPageFiles(string page)
    {
        var folder = new DirectoryInfo(Path.GetDirectoryName(page)!);
        // Without what is hidden, such as the history of a repository.
        FileInfo[] files = !folder.Exists ? [] :
        [
            .. folder.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Where(file => !Path.GetRelativePath(folder.FullName, file.FullName).Split(Path.DirectorySeparatorChar)
                    .Any(part => part.StartsWith('.') || part == "node_modules"))
                .Take(ManyPageFiles + 1),
        ];
        // A link to somewhere else leads the page nowhere.
        return files.Length <= ManyPageFiles && files.Sum(file => file.Length) <= LargePageFolder
            ? files.Select(file => file.FullName).Where(file => FilePathComparison.IsSameOrDescendant(folder.FullName, file))
            : FindNamedFiles(page, folder.FullName);
    }

    // The files of the folder that the page names, or a text that it names does.
    private static HashSet<string> FindNamedFiles(string page, string folder)
    {
        var found = new HashSet<string>(StringComparer.Ordinal) { page };
        var texts = new Queue<string>([page]);
        while (texts.TryDequeue(out string? text))
        {
            foreach (string name in FindNames(Uri.UnescapeDataString(File.ReadAllText(text))))
            {
                foreach (string start in (ReadOnlySpan<string>)[folder, Path.GetDirectoryName(text)!])
                {
                    string file = Path.GetFullPath(Path.Combine(start, name.TrimStart('/', '\\')));
                    if (!File.Exists(file) || !FilePathComparison.IsSameOrDescendant(folder, file) || !found.Add(file)) continue;
                    if (s_pageTexts.Contains(Path.GetExtension(file).ToLowerInvariant())) texts.Enqueue(file);
                }
            }
        }

        return found;
    }

    // Whatever can name a file: what is between quotes or brackets, and the parts of it, as in "small.png 1x, large.png 2x".
    private static IEnumerable<string> FindNames(string text)
        => text.Split(['"', '\'', '`', '(', ')', '<', '>', '\r', '\n', '\0'], StringSplitOptions.TrimEntries)
            .SelectMany(part => part.Split([' ', '\t', ',', ';', '=', '?', '#']).Prepend(part))
            .Where(name => name.Length <= MaxNameLength && name.Contains('.'))
            .Distinct(StringComparer.Ordinal);

    private void WriteProject(Project project, string minAppVersion, FontManager fonts)
    {
        // Also of files that the export does not read, as the project names them.
        var roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        CoreSerializer.Visit(project, visit =>
        {
            if (visit.Value is ProjectSystem.Scene scene) scene.SetMediaFingerprints([]);
            Uri? uri = visit.Value switch
            {
                IFileSource source => source.Uri,
                CoreObject obj => obj.Uri,
                _ => null,
            };
            if (uri is not { IsAbsoluteUri: true, IsFile: true }) return false;

            if (visit.Value is not IFileSource) _objectFiles.Add(uri.LocalPath);
            if (Path.GetPathRoot(uri.LocalPath) is { Length: > 0 } root) roots.TryAdd(root, _rootName + roots.Count);
            return false;
        });

        // With these, every reference comes out as a name of the above and the path of the file, wherever in the project it is.
        var folders = new SharedMediaFolders(
            roots.Select(root => KeyValuePair.Create(root.Value, root.Key)), Path.Combine(Path.GetTempPath(), _rootName));
        JsonObject json;
        using (SharedMediaFolders.Use(folders))
        {
            json = CoreSerializer.SerializeToJsonObject(project, new CoreSerializerOptions
            {
                Mode = CoreSerializationMode.EmbedReferencedObjects,
                KeepUnknownMembers = false,
            });
        }

        json.Remove("sharedMediaFolders");
        Rewrite(json, folders);
        foreach (string file in _fontNames.SelectMany(name => _fontFiles[name]).Distinct(StringComparer.Ordinal))
            Add(fonts.ProjectFontsDirectory is { } own && FilePathComparison.IsSameOrDescendant(own, file) ? "resources/fonts" : "resources/fonts/installed", file);

        ExportFonts known = fonts.DescribeFonts(_fontNames);
        Fonts = new RemoteComputerExportFonts(
            [
                .. known.Faces.OrderBy(face => face.Key, StringComparer.Ordinal).Select(face => new RemoteComputerExportFontFace(
                    face.Key, face.Value.FontFamily.Name, (int)face.Value.Weight, face.Value.Style.ToString())),
            ],
            known.Default.Name, [.. known.Fallback.Select(family => family.Name)], known.Emoji?.Name);

        MinAppVersion = FileFormat.Max(minAppVersion, FileFormat.Floor);
        json[FileFormat.AppVersionKey] = BeutlApplication.Version;
        json[FileFormat.MinAppVersionKey] = MinAppVersion;
        Types = [.. _types.Where(type => TypeFormat.ToType(type) is not null).Order(StringComparer.Ordinal)];
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, JsonHelper.WriterOptions with { Indented = false }))
            json.WriteTo(writer, JsonHelper.SerializerOptions);
        Project = stream.ToArray();
    }

    // Goes through the texts of the project. A reference to a file gets the place that the file has in the folder of the export, and
    // the types and fonts that are named anywhere are kept.
    private void Rewrite(JsonNode? node, SharedMediaFolders folders)
    {
        switch (node)
        {
            case JsonObject members:
                foreach (string name in members.Select(member => member.Key).ToArray())
                {
                    if (members[name] is not JsonValue value) Rewrite(members[name], folders);
                    else if (TryTranslate(value, name, folders, out string? place)) members[name] = place;
                }

                break;
            case JsonArray items:
                for (int i = 0; i < items.Count; i++)
                {
                    if (items[i] is not JsonValue value) Rewrite(items[i], folders);
                    else if (TryTranslate(value, null, folders, out string? place)) items[i] = place;
                }

                break;
        }
    }

    // False when the value is no reference and stays as it is.
    private bool TryTranslate(JsonValue value, string? name, SharedMediaFolders folders, out string? place)
    {
        place = null;
        if (!value.TryGetValue(out string? text)) return false;

        if (text.StartsWith($"{SharedMediaFolders.Scheme}:{_rootName}", StringComparison.Ordinal) && folders.TryResolve(text, out Uri? uri))
        {
            place = Translate(uri.LocalPath, isOwnFile: name == nameof(CoreObject.Uri));
            return true;
        }

        // A keyframe names the type of its easing under the name of the property.
        if (name is "$type" or nameof(KeyFrame.Easing)) _types.Add(text);
        else if (_fontFiles.ContainsKey(text)) _fontNames.Add(text);
        // As in the tags of a text, or in a script.
        else if (text.AsSpan().ContainsAny(_fontFamilies))
            _fontNames.UnionWith(_fontFiles.Keys.Where(family => family.Length > 0 && text.Contains(family, StringComparison.Ordinal)));
        // A script need not name a font for its text.
        if (text.AsSpan().ContainsAny(s_textCalls) && _fontFiles.ContainsKey(_defaultFont)) _fontNames.Add(_defaultFont);
        return false;
    }

    private string? Translate(string file, bool isOwnFile)
    {
        // The objects themselves are in the project file. Only a scene that is inside itself is still named by its file, and shows
        // nothing there.
        if (!isOwnFile && _objectFiles.Contains(file)) return null;

        // Where a file that is not sent is on this computer stays here.
        string path = _places.TryGetValue(file, out int place) ? _files[place].Path
            : _absent.TryGetValue(file, out string? known) ? known
            : _absent[file] = $"absent/{_absent.Count}{GetFileType(file)}";
        return $"{SharedMediaFolders.Scheme}:{RemoteComputerExportJob.FolderName}/{string.Join('/', path.Split('/').Select(UriHelper.EscapePathComponent))}";
    }
}
