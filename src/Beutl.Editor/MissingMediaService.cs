using System.Collections.Concurrent;
using System.Security.Cryptography;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Graphics;
using Beutl.Graphics3D.Models;
using Beutl.IO;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using SkiaSharp;

namespace Beutl.Editor;

public enum MissingMediaKind
{
    Video,
    Sound,
    Image,
    Model,
    Cube,
    Font,
}

public sealed record MissingMediaReference(IFileSource? Source, Element? Element);

public sealed record MissingMedia(
    MissingMediaKind Kind,
    Uri? ExpectedUri,
    FontFamily? FontFamily,
    IReadOnlyList<MissingMediaReference> References,
    MediaFileFingerprint? Fingerprint
)
{
    public string Name => ExpectedUri is { } uri ? Path.GetFileName(uri.LocalPath) : FontFamily!.Name;
}

public sealed record MissingMediaFolder(
    string Name,
    string ExpectedLocation,
    IReadOnlyList<MissingMedia> Missing,
    string? Remote
);

/// <summary>Finds missing references without dropping their original URIs.</summary>
public sealed class MissingMediaService
{
    private readonly Func<FontFamily, bool> _fontExists;
    private readonly Func<string, IEnumerable<string>> _enumerateEntries;
    private readonly ConcurrentDictionary<
        (MissingMediaKind Kind, Uri Uri),
        (HashSet<IFileSource> Sources, MediaFileFingerprint? Fingerprint)
    > _validated = new();

    // Each file as it last decoded, so that a check of a file that has not changed since does not decode it again.
    private readonly ConcurrentDictionary<
        (MissingMediaKind Kind, string Path),
        (long Length, long LastWriteTicks)
    > _decoded = new();

    private readonly DecoderRegistry _decoders;

    public MissingMediaService(FontManager fonts, DecoderRegistry decoders)
        : this(fonts.IsRegistered, decoders) { }

    internal MissingMediaService(
        Func<FontFamily, bool> fontExists,
        DecoderRegistry decoders,
        Func<string, IEnumerable<string>>? enumerateEntries = null
    )
    {
        _fontExists = fontExists;
        _decoders = decoders;
        _enumerateEntries = enumerateEntries
            ?? (
                directory =>
                    Directory.EnumerateFileSystemEntries(
                        directory,
                        "*",
                        new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 }
                    )
            );
    }

    public IReadOnlyList<MissingMedia> FindMissing(Scene scene) => FindMissingAsync(scene).GetAwaiter().GetResult();

    public IReadOnlyList<MissingMediaFolder> FindMissingFolders(Scene scene) =>
        FindMissingFolders(scene, FindMissing(scene));

    // Groups the missing media that belong to a shared media folder whose location does not exist as a directory on
    // this computer. Media inside the project folder travel with the project and never count.
    public IReadOnlyList<MissingMediaFolder> FindMissingFolders(Scene scene, IReadOnlyList<MissingMedia> missing)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(missing);
        Project? project = scene.FindHierarchicalParent<Project>();
        SharedMediaFolders folders = project?.SharedMediaFolders ?? SharedMediaFolders.Default;
        string? projectFolder = project?.Uri is { IsFile: true } uri ? Path.GetDirectoryName(uri.LocalPath) : null;
        var groups = new Dictionary<(string Name, string Location), List<MissingMedia>>();
        foreach (MissingMedia media in missing)
        {
            if (media.ExpectedUri is not { IsFile: true } expectedUri)
                continue;
            string path = expectedUri.LocalPath;
            if (projectFolder is not null && SharedMediaFolders.IsBelow(projectFolder, path))
                continue;
            if (!folders.TryGetFolder(path, out string? name, out string? location))
                continue;
            if (Directory.Exists(location))
                continue;
            if (!groups.TryGetValue((name, location), out List<MissingMedia>? items))
                groups[(name, location)] = items = [];
            items.Add(media);
        }

        return
        [
            .. groups
                .OrderBy(pair => pair.Key.Name, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.Location, StringComparer.Ordinal)
                .Select(pair => new MissingMediaFolder(
                    pair.Key.Name,
                    pair.Key.Location,
                    pair.Value.ToArray(),
                    ResolveFolderRemote(project, folders, pair.Key.Name)
                )),
        ];
    }

    private static string? ResolveFolderRemote(Project? project, SharedMediaFolders folders, string name)
    {
        string? listed = null;
        if (project is not null && project.ListedSharedMediaFolders.TryGetValue(name, out string? value))
        {
            listed = value;
        }

        string? remote = !string.IsNullOrWhiteSpace(listed) ? listed : folders.GetRemote(name);
        // The remote is shown before the folder is downloaded and recorded in projects, so credentials stay out of it.
        return string.IsNullOrWhiteSpace(remote) ? null : SharedMediaRepository.WithoutCredentials(remote.Trim());
    }

    public Task<IReadOnlyList<MissingMedia>> FindMissingAsync(
        Scene scene,
        CancellationToken token = default,
        bool revalidateExisting = true
    ) => FindMissingAsync(scene, EnumerateReferences(scene), token, revalidateExisting);

    // Takes the references from an editor's index, which walks only the elements edited since its last query.
    internal Task<IReadOnlyList<MissingMedia>> FindMissingAsync(
        Scene scene,
        MediaReferenceIndex index,
        CancellationToken token = default,
        bool revalidateExisting = true
    ) => FindMissingAsync(scene, index.GetReferences(), token, revalidateExisting);

    internal Task<IReadOnlyList<MissingMedia>> FindMissingAsync(
        Scene scene,
        IReadOnlyList<MediaReference> found,
        CancellationToken token,
        bool revalidateExisting
    )
    {
        // Capture the editable graph before moving filesystem probes and decoders
        // off the UI thread. Worker tasks never traverse mutable engine objects.
        var references = CaptureReferences(scene, found);
        var current = references
            .Where(item => item.ExpectedUri != null)
            .Select(item => (item.Kind, item.ExpectedUri!))
            .ToHashSet();
        foreach (var key in _validated.Keys.Where(key => !current.Contains(key)))
            _validated.TryRemove(key, out _);
        return Task.Run<IReadOnlyList<MissingMedia>>(
            async () =>
            {
                var missing = new List<MissingMedia>();
                foreach (var item in references)
                {
                    token.ThrowIfCancellationRequested();
                    if (item.FontFamily is { } font)
                    {
                        if (!_fontExists(font))
                            missing.Add(item);
                        continue;
                    }
                    var key = (item.Kind, item.ExpectedUri!);
                    var sources = item
                        .References.Select(reference => reference.Source!)
                        .ToHashSet<IFileSource>(ReferenceEqualityComparer.Instance);
                    if (
                        !revalidateExisting
                        && _validated.TryGetValue(key, out var cached)
                        && cached.Fingerprint == item.Fingerprint
                        && cached.Sources.SetEquals(sources)
                    )
                        continue;
                    try
                    {
                        await ValidateAsync(item, item.ExpectedUri!.LocalPath, token);
                        token.ThrowIfCancellationRequested();
                        _validated[key] = (sources, item.Fingerprint);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        _validated.TryRemove(key, out _);
                        missing.Add(item);
                    }
                }
                token.ThrowIfCancellationRequested();
                return missing;
            },
            token
        );
    }

    private static IReadOnlyList<MissingMedia> CaptureReferences(Scene scene, IReadOnlyList<MediaReference> found)
    {
        var groups = new Dictionary<(MissingMediaKind Kind, string Key), List<MissingMediaReference>>();
        var values = new Dictionary<(MissingMediaKind Kind, string Key), (Uri? Uri, FontFamily? Font)>();
        foreach (MediaReference reference in found)
        {
            object value = reference.Value;
            Uri? uri = GetUri(value);
            FontFamily? font = value as FontFamily;
            MissingMediaKind? kind = GetKind(value);
            if (kind == null)
                continue;
            string key;
            if (uri is { IsAbsoluteUri: true, IsFile: true })
            {
                key = uri.AbsoluteUri;
            }
            else if (font != null)
            {
                key = font.Name;
            }
            else
                continue;

            var groupKey = (kind.Value, key);
            if (!groups.TryGetValue(groupKey, out var references))
            {
                groups[groupKey] = references = [];
                values[groupKey] = (uri, font);
            }
            references.Add(new MissingMediaReference(value as IFileSource, reference.Element));
        }
        return groups
            .Select(pair =>
            {
                var value = values[pair.Key];
                scene.MediaFingerprints.TryGetValue(pair.Key.Key, out var fingerprint);
                return new MissingMedia(pair.Key.Kind, value.Uri, value.Font, pair.Value, fingerprint);
            })
            .OrderBy(item => item.Kind)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal static Uri[] GetFileUris(IEnumerable<MediaReference> references) =>
        references
            .Select(reference => GetUri(reference.Value))
            .OfType<Uri>()
            .Where(uri => uri.IsFile)
            .Distinct()
            .ToArray();

    internal static HashSet<(object Source, Uri? Uri)> GetReferenceKeys(IEnumerable<MediaReference> references) =>
        references.Select(reference => (reference.Value, GetUri(reference.Value))).ToHashSet();

    // Walks every element of the scene; an editor keeps an index instead, which walks only the edited ones.
    private static IReadOnlyList<MediaReference> EnumerateReferences(Scene scene) =>
        new MediaReferenceIndex(scene).GetReferences();

    internal static Uri? GetUri(object value) =>
        value switch
        {
            MediaSource { HasUri: true } source => source.Uri,
            ModelSource { HasUri: true } source => source.Uri,
            _ => null,
        };

    public static MissingMediaKind? GetKind(object value) =>
        value switch
        {
            VideoSource => MissingMediaKind.Video,
            SoundSource => MissingMediaKind.Sound,
            ImageSource => MissingMediaKind.Image,
            ModelSource => MissingMediaKind.Model,
            CubeSource => MissingMediaKind.Cube,
            FontFamily => MissingMediaKind.Font,
            _ => null,
        };

    public async Task<IReadOnlyDictionary<MissingMedia, IReadOnlyList<string>>> FindMatchesAsync(
        IEnumerable<MissingMedia> missing,
        string directory,
        CancellationToken token = default
    )
    {
        MissingMedia[] items = missing.ToArray();
        return await Task.Run(
            async () =>
            {
                if (!Directory.Exists(directory))
                    throw new DirectoryNotFoundException(directory);
                var byName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                var bySize = new Dictionary<long, List<string>>();
                var fonts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                bool findFonts = items.Any(item => item.Kind == MissingMediaKind.Font);
                foreach (string path in EnumerateMediaFiles(directory, token))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        long length = ResolveLinkedFile(path).Length;
                        Add(byName, Path.GetFileName(path), path);
                        Add(bySize, length, path);
                        if (findFonts && IsFontFile(path))
                        {
                            foreach (var face in FontManager.OpenFontFaces(path))
                                using (face)
                                    if (!fonts.TryGetValue(face.FamilyName, out var paths) || !paths.Contains(path))
                                        Add(fonts, face.FamilyName, path);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }

                var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
                var matches = new Dictionary<MissingMedia, IReadOnlyList<string>>();
                foreach (MissingMedia item in items)
                {
                    token.ThrowIfCancellationRequested();
                    if (item.FontFamily is { } font)
                    {
                        if (fonts.TryGetValue(font.Name, out var fontPaths) && fontPaths.Count > 0)
                            matches[item] = fontPaths.Order(StringComparer.Ordinal).ToArray();
                        continue;
                    }

                    byName.TryGetValue(item.Name, out var named);
                    if (item.Fingerprint is not { } fingerprint)
                    {
                        if (named is { Count: 1 })
                            matches[item] = [named[0]];
                        continue;
                    }

                    // With a saved fingerprint, even a unique name must have the right content.
                    // Size-indexed fallback also finds files that have been renamed.
                    if (!bySize.TryGetValue(fingerprint.Length, out var sameSize))
                        continue;
                    var candidates = sameSize;
                    var matchingHashes = new List<string>();
                    foreach (string path in candidates)
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            if (await MatchesFingerprintAsync(item, path, token: token, hashes: hashes))
                                matchingHashes.Add(path);
                        }
                        catch (Exception ex)
                            when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
                    }
                    // Identical copies are interchangeable; prefer the original name.
                    string? match = matchingHashes.FirstOrDefault(path => named?.Contains(path) == true)
                        ?? matchingHashes.FirstOrDefault();
                    if (match != null)
                        matches[item] = [match];
                }
                return (IReadOnlyDictionary<MissingMedia, IReadOnlyList<string>>)matches;
            },
            token
        );
    }

    public Task<IReadOnlyList<string>> FindFontFamilyFilesAsync(
        FontFamily family,
        string directory,
        CancellationToken token = default,
        string? selectedPath = null
    ) =>
        Task.Run<IReadOnlyList<string>>(
            () =>
                SelectFontFamilyFiles(
                    family,
                    EnumerateMediaFiles(directory, token).Where(IsFontFile),
                    selectedPath,
                    token
                ),
            token
        );

    public Task<IReadOnlyList<string>> SelectFontFamilyFilesAsync(
        FontFamily family,
        string selectedPath,
        IEnumerable<string> candidates,
        CancellationToken token = default
    ) => Task.Run<IReadOnlyList<string>>(() => SelectFontFamilyFiles(family, candidates, selectedPath, token), token);

    private static IReadOnlyList<string> SelectFontFamilyFiles(
        FontFamily family,
        IEnumerable<string> candidates,
        string? selectedPath,
        CancellationToken token
    )
    {
        var result = new List<string>();
        var accepted = new HashSet<(int Style, int Weight)>();
        var paths = candidates.Order(StringComparer.Ordinal);
        foreach (
            string path in (selectedPath == null ? paths : new[] { selectedPath }.Concat(paths)).Distinct(
                StringComparer.Ordinal
            )
        )
        {
            token.ThrowIfCancellationRequested();
            var faces = new HashSet<(int Style, int Weight)>();
            try
            {
                foreach (var face in FontManager.OpenFontFaces(path))
                    using (face)
                        if (string.Equals(face.FamilyName, family.Name, StringComparison.Ordinal))
                            faces.Add(((int)face.FontSlant, face.FontWeight));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            // Collections cannot be copied one face at a time. Do not bundle a
            // conflicting file that could override the user's selected face.
            if (faces.Count == 0 || faces.Overlaps(accepted))
                continue;
            accepted.UnionWith(faces);
            result.Add(path);
        }
        return result;
    }

    internal static async Task<bool> MatchesFingerprintAsync(
        MissingMedia item,
        string path,
        ModelSource? model = null,
        CancellationToken token = default,
        Dictionary<string, string>? hashes = null
    )
    {
        if (item.Fingerprint is not { } expected)
            return false;
        async Task<bool> MatchesFileAsync(string file, MediaFileFingerprint fingerprint)
        {
            if (ResolveLinkedFile(file).Length != fingerprint.Length)
                return false;
            string hash;
            if (hashes is null || !hashes.TryGetValue(file, out hash!))
            {
                hash = await HashFileAsync(file, token);
                if (hashes is not null)
                    hashes[file] = hash;
            }
            return string.Equals(hash, fingerprint.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        if (!await MatchesFileAsync(path, expected))
            return false;
        if (item.Kind != MissingMediaKind.Model)
            return true;
        if (model is null)
        {
            model = new ModelSource();
            model.ReadFrom(UriHelper.CreateFromPath(Path.GetFullPath(path)));
        }
        string[] dependencies = model
            .Dependencies.Where(file => !FilePathComparison.AreSameCanonicalPath(file, path))
            .ToArray();
        // Old metadata cannot prove the identity of an external dependency bundle.
        if (expected.Dependencies is null)
            return dependencies.Length == 0;
        if (dependencies.Length != expected.Dependencies.Count)
            return false;
        foreach (string dependency in dependencies)
        {
            string relative = Path.GetRelativePath(Path.GetDirectoryName(path)!, dependency).Replace('\\', '/');
            if (
                !expected.Dependencies.TryGetValue(relative, out var fingerprint)
                || !await MatchesFileAsync(dependency, fingerprint)
            )
                return false;
        }
        return true;
    }

    private IEnumerable<string> EnumerateMediaFiles(string root, CancellationToken token)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out string? directory))
        {
            foreach (string entry in EnumerateReadableEntries(directory, token))
            {
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(entry);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                if ((attributes & FileAttributes.Directory) == 0)
                    yield return entry;
                // A linked folder could lead back up the tree. A linked file is only a file.
                else if ((attributes & FileAttributes.ReparsePoint) == 0)
                    pending.Push(entry);
            }
        }
    }

    // The file a link leads to, which has the length and the time. Those of the link itself say nothing about it.
    private static FileInfo ResolveLinkedFile(string path)
    {
        var file = new FileInfo(path);
        return file.ResolveLinkTarget(returnFinalTarget: true) as FileInfo ?? file;
    }

    private IEnumerable<string> EnumerateReadableEntries(string directory, CancellationToken token)
    {
        IEnumerator<string> entries;
        try
        {
            entries = _enumerateEntries(directory).GetEnumerator();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        using (entries)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                bool hasNext;
                try
                {
                    hasNext = entries.MoveNext();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    yield break;
                }
                if (!hasNext)
                    yield break;
                yield return entries.Current;
            }
        }
    }

    private static void Add<TKey>(Dictionary<TKey, List<string>> index, TKey key, string path)
        where TKey : notnull
    {
        if (!index.TryGetValue(key, out var paths))
            index[key] = paths = [];
        paths.Add(path);
    }

    private static bool IsFontFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".ttf" or ".ttc" or ".otf";

    /// <summary>
    /// Decodes a candidate before any live source is changed, unless it decoded as this kind and has not changed since.
    /// </summary>
    public Task<IFileSource?> ValidateAsync(MissingMedia item, string path, CancellationToken token = default) =>
        Task.Run<IFileSource?>(
            () =>
            {
                token.ThrowIfCancellationRequested();
                if (!File.Exists(path))
                    throw new FileNotFoundException("Media file not found.", path);
                // A model also depends on the files beside it, and a font on the family the row names, so those are always read.
                var stamp = item.Kind is MissingMediaKind.Model or MissingMediaKind.Font ? null : ReadFileStamp(path);
                if (
                    stamp is { } unchanged
                    && _decoded.TryGetValue((item.Kind, path), out var decoded)
                    && decoded == unchanged
                )
                    return null;
                switch (item.Kind)
                {
                    case MissingMediaKind.Image:
                        using (var bitmap = Bitmap.FromFile(path))
                            if (bitmap.Width <= 0 || bitmap.Height <= 0)
                                throw new InvalidDataException("Invalid image.");
                        break;
                    case MissingMediaKind.Video:
                    case MissingMediaKind.Sound:
                        using (
                            var reader = MediaReader.Open(
                                path,
                                new MediaOptions(
                                    item.Kind == MissingMediaKind.Video ? MediaMode.Video : MediaMode.Audio
                                ),
                                _decoders
                            )
                        )
                            if (item.Kind == MissingMediaKind.Video ? !reader.HasVideo : !reader.HasAudio)
                                throw new InvalidDataException("The file does not contain the required media stream.");
                        break;
                    case MissingMediaKind.Model:
                        var model = new ModelSource();
                        model.ReadFrom(UriHelper.CreateFromPath(Path.GetFullPath(path)));
                        if (model.MeshCount == 0)
                            throw new InvalidDataException("The file does not contain model geometry.");
                        var dependencies = model.Dependencies.AsEnumerable();
                        // Assimp can omit optional material libraries. A saved bundle
                        // still requires them when validating its original location.
                        if (
                            item.Fingerprint?.Dependencies is { } saved
                            && item.ExpectedUri is { IsFile: true } expected
                            && FilePathComparison.AreSameCanonicalPath(path, expected.LocalPath)
                        )
                            dependencies = dependencies.Concat(
                                saved.Keys.Select(relative => Path.GetFullPath(relative, Path.GetDirectoryName(path)!))
                            );
                        foreach (string dependency in dependencies.Distinct(StringComparer.Ordinal))
                        {
                            token.ThrowIfCancellationRequested();
                            using var stream = File.OpenRead(dependency);
                        }
                        return model;
                    case MissingMediaKind.Cube:
                        using (var stream = File.OpenRead(path))
                            CubeFile.FromStream(stream);
                        break;
                    case MissingMediaKind.Font:
                        bool found = false;
                        foreach (var face in FontManager.OpenFontFaces(path))
                            using (face)
                                if (string.Equals(face.FamilyName, item.FontFamily!.Name, StringComparison.Ordinal))
                                    found = true;
                        if (!found)
                            throw new InvalidDataException("Choose a font file belonging to the missing font family.");
                        break;
                }
                if (stamp is { } read)
                    _decoded[(item.Kind, path)] = read;
                return null;
            },
            token
        );

    // Null for a file that cannot be opened, so that a decoder reports why. Opening it still notices a file that became
    // unreadable, which its size and time do not show.
    private static (long Length, long LastWriteTicks)? ReadFileStamp(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, share: FileShare.ReadWrite | FileShare.Delete);
            return (RandomAccess.GetLength(handle), File.GetLastWriteTimeUtc(handle).Ticks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Caches hashes in the scene folder's .beutl/ only when asked, so a staged package copy gets none.
    public Task UpdateFingerprintsAsync(
        Scene scene,
        CancellationToken token = default,
        bool force = true,
        bool cacheHashes = false
    ) => UpdateFingerprintsAsync(scene, null, token, force, cacheHashes);

    // Takes the references from an editor's index, if it has one, instead of walking the whole scene twice.
    internal async Task UpdateFingerprintsAsync(
        Scene scene,
        MediaReferenceIndex? index,
        CancellationToken token = default,
        bool force = true,
        bool cacheHashes = false
    )
    {
        IReadOnlyList<MediaReference> references = index?.GetReferences() ?? EnumerateReferences(scene);
        Uri[] uris = GetFileUris(references);
        Uri? cacheScene = cacheHashes && scene.Uri is { IsFile: true } sceneUri ? sceneUri : null;
        var previous = new Dictionary<string, MediaFileFingerprint>(scene.MediaFingerprints);
        var modelDependencies = references
            .Select(reference => reference.Value)
            .OfType<ModelSource>()
            .Where(model => model is { HasUri: true, MeshCount: > 0 })
            .GroupBy(model => model.Uri.AbsoluteUri)
            .ToDictionary(
                group => group.Key,
                group =>
                    group
                        .First()
                        .Dependencies.Where(path =>
                            !FilePathComparison.AreSameCanonicalPath(path, group.First().Uri.LocalPath)
                        )
                        .ToArray()
            );
        var updated = await Task.Run(
            async () =>
            {
                MediaHashCache? cache = cacheScene is null ? null : MediaHashCache.Load(cacheScene);
                var result = new Dictionary<string, MediaFileFingerprint>(StringComparer.Ordinal);
                foreach (Uri uri in uris)
                {
                    token.ThrowIfCancellationRequested();
                    previous.TryGetValue(uri.AbsoluteUri, out var fingerprint);
                    try
                    {
                        // Ordinary reference scans reuse completed hashes. Explicit saves and audits check every file.
                        if ((force || fingerprint == null) && File.Exists(uri.LocalPath))
                        {
                            MediaFileFingerprint next = await CaptureFileFingerprintAsync(
                                uri.LocalPath,
                                fingerprint,
                                cache,
                                token
                            );
                            if (modelDependencies.TryGetValue(uri.AbsoluteUri, out var paths))
                            {
                                // The same manifest may load with optional sidecars
                                // absent. Do not erase those saved bundle members.
                                if (next.Sha256 == fingerprint?.Sha256 && fingerprint.Dependencies is { } saved)
                                    paths = paths
                                        .Concat(
                                            saved.Keys.Select(relative =>
                                                Path.GetFullPath(relative, Path.GetDirectoryName(uri.LocalPath)!)
                                            )
                                        )
                                        .Distinct(StringComparer.Ordinal)
                                        .ToArray();
                                var dependencies = new Dictionary<string, MediaFileFingerprint>(StringComparer.Ordinal);
                                foreach (string path in paths)
                                {
                                    string relative = Path.GetRelativePath(Path.GetDirectoryName(uri.LocalPath)!, path)
                                        .Replace('\\', '/');
                                    MediaFileFingerprint? old = null;
                                    fingerprint?.Dependencies?.TryGetValue(relative, out old);
                                    dependencies[relative] = await CaptureFileFingerprintAsync(path, old, cache, token);
                                }
                                var retained = fingerprint?.Dependencies;
                                if (
                                    retained is null
                                    || retained.Count != dependencies.Count
                                    || dependencies.Any(pair =>
                                        !retained.TryGetValue(pair.Key, out var old) || old != pair.Value
                                    )
                                )
                                    retained = dependencies;
                                next = next with { Dependencies = retained };
                            }
                            fingerprint = next;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    if (fingerprint != null)
                        result[uri.AbsoluteUri] = fingerprint;
                }
                // A cache that cannot be written only costs another read.
                try
                {
                    cache?.Save(readEveryFile: force);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                return result;
            },
            token
        );
        token.ThrowIfCancellationRequested();
        // Edits can occur while hashing. Merge only references still in the live graph
        // and preserve newer entries, including fingerprints for offline sources.
        var current = GetFileUris(index?.GetReferences() ?? EnumerateReferences(scene))
            .Select(uri => uri.AbsoluteUri)
            .ToHashSet(StringComparer.Ordinal);
        var fingerprints = scene
            .MediaFingerprints.Where(pair => current.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        foreach (var pair in updated)
        {
            if (
                current.Contains(pair.Key)
                && (
                    !fingerprints.TryGetValue(pair.Key, out var existing)
                    || previous.TryGetValue(pair.Key, out var old) && existing == old
                )
            )
                fingerprints[pair.Key] = pair.Value;
        }
        scene.SetMediaFingerprints(fingerprints);
    }

    private static async Task<MediaFileFingerprint> CaptureFileFingerprintAsync(
        string path,
        MediaFileFingerprint? previous,
        MediaHashCache? cache,
        CancellationToken token
    )
    {
        FileInfo file = ResolveLinkedFile(path);
        // A file without a fingerprint, for example one the repair tool relinked, is always read.
        string hash = (previous is null ? null : cache?.Find(file)) ?? await HashFileAsync(file.FullName, token);
        cache?.Add(file, hash);
        return new(file.Length, hash)
        {
            // Retain the bundle manifest while its source is offline and cannot
            // repopulate dependencies, provided the main file still matches.
            Dependencies = previous?.Sha256 == hash ? previous.Dependencies : null,
        };
    }

    internal static async Task<string> HashFileAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan
        );
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
    }
}
