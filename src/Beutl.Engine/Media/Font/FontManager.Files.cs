using System.IO.Enumeration;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Media;

// The files behind the fonts: which there are, what is in them and, on Refresh, which have changed.
public sealed partial class FontManager
{
    // Held while files are scanned and read. _gate is not, so text goes on resolving fonts meanwhile.
    private readonly Lock _refreshGate = new();
    // The folders of the installed fonts and the files read from them, which belong to the root.
    private volatile string[] _fontDirs = [];
    private FontFile[] _files = [];
    // The folder of the project loaded into this manager and the files read from the one it has for fonts.
    private volatile string? _projectDirectory;
    private FontFile[] _projectFiles = [];

    private event EventHandler? OwnFontsChanged;

    // Raised on the thread that changed the fonts of this manager or of one it was forked from, once Revision has moved.
    // A manager does not know its forks, so a handler is added to each manager above this one as well.
    internal event EventHandler? Changed
    {
        add
        {
            OwnFontsChanged += value;
            if (_parent is not null) _parent.Changed += value;
        }
        remove
        {
            OwnFontsChanged -= value;
            if (_parent is not null) _parent.Changed -= value;
        }
    }

    // The folders of the installed fonts.
    internal IReadOnlyList<string> FontDirectories => _root._fontDirs;

    // The folder for the fonts of the project this manager resolves, which need not exist; null without one.
    internal string? ProjectFontsDirectory
        => _projectDirectory is { } directory ? GetProjectFontsDirectory(directory) : _parent?.ProjectFontsDirectory;

    // The folders RefreshOwn reads.
    internal IReadOnlyList<string> OwnDirectories
        => _projectDirectory is { } directory ? [.. _fontDirs, GetProjectFontsDirectory(directory)] : _fontDirs;

    // The font files by the families that are in them, those of the project ahead of the installed ones, as text resolves them. The
    // fonts that Beutl brings along are in no file.
    internal IReadOnlyDictionary<string, IReadOnlyList<string>> GetFontFiles()
    {
        var files = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        for (FontManager? manager = this; manager is not null; manager = manager._parent)
        {
            foreach (FontFile[] some in (ReadOnlySpan<FontFile[]>)[manager._projectFiles, manager._files])
            {
                foreach (IGrouping<string, string> family in some
                             .SelectMany(file => file.Families.Select(family => (family.Name, file.Stamp.Path))).Distinct()
                             .GroupBy(pair => pair.Name, pair => pair.Path, StringComparer.Ordinal))
                    files.TryAdd(family.Key, [.. family]);
            }
        }

        return files;
    }

    internal static string GetProjectFontsDirectory(string projectDirectory)
        => Path.Combine(projectDirectory, "resources", "fonts");

    // Takes effect with the next Refresh.
    internal void SetFontDirectories(IEnumerable<string> directories)
    {
        // A material package installs its fonts under the home directory, which is not one
        // of the OS font directories the user configures.
        _root._fontDirs = [.. directories, BeutlEnvironment.GetMaterialsDirectoryPath()];
    }

    // Reads the font files that were added or changed since they were last read, and drops the fonts of those that are
    // gone, for this manager and the ones it was forked from. Returns whether any font changed.
    internal bool Refresh() => (_parent?.Refresh() ?? false) | RefreshOwn();

    // The same for this manager alone, which for a fork leaves out the folders of the installed fonts. A folder that is
    // gone as a whole can be on a drive or a share that is away for a while, so its fonts stay.
    internal bool RefreshOwn()
    {
        bool changed;
        lock (_refreshGate)
            changed = RefreshInstalledFonts() | RefreshProjectFonts();

        if (changed) RaiseChanged();
        return changed;
    }

    private void RaiseChanged() => OwnFontsChanged?.Invoke(this, EventArgs.Empty);

    private bool RefreshInstalledFonts()
    {
        string[] folders = _fontDirs;
        FontFile[] files = ReadFontFiles(folders, _files);
        string[] away = [.. folders.Where(folder => !Directory.Exists(folder))];
        files = [.. files, .. _files.Except(files).Where(file => away.Any(folder => IsIn(folder, file)))];

        FontFamily[] families = [.. files.Except(_files).Concat(_files.Except(files)).SelectMany(file => file.Families)];
        lock (_gate)
        {
            _files = files;
            if (families.Length == 0) return false;

            ComposeFamilies(families);
            Interlocked.Increment(ref _revision);
            return true;
        }
    }

    private static bool IsIn(string folder, FontFile file) => file.Stamp.Path.StartsWith(
        Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private bool RefreshProjectFonts()
    {
        if (!Directory.Exists(_projectDirectory)) return false;

        FontFile[] files = ReadProjectFonts();
        if (files.Select(file => file.Hash).SequenceEqual(_projectFiles.Select(file => file.Hash)))
        {
            _projectFiles = files;
            return false;
        }

        SetProjectFonts(files);
        return true;
    }

    private FontFile[] ReadProjectFonts()
        => _projectDirectory is { } directory ? ReadFontFiles([GetProjectFontsDirectory(directory)], _projectFiles) : [];

    // The font files under the folders, read again only where they differ from the known ones.
    private FontFile[] ReadFontFiles(IEnumerable<string> folders, FontFile[] known)
    {
        Dictionary<FontFileStamp, FontFile> unchanged = known.ToDictionary(file => file.Stamp);
        return [.. ScanFontFiles(folders).Select(stamp => unchanged.GetValueOrDefault(stamp) ?? ReadFontFile(stamp)).OfType<FontFile>()];
    }

    // Callers hold _refreshGate.
    private void SetProjectFonts(FontFile[] files)
    {
        var lazyFaces = new Dictionary<FontFamily, List<(FontCollection Collection, int Index)>>();
        foreach (LaterFace later in files.SelectMany(file => file.LaterFaces))
            AddLazyFace(lazyFaces, NameFamily(later), later.Collection, later.Index);

        _projectFiles = files;
        lock (_gate)
        {
            // A bundle's family takes precedence as a unit, including nearest-weight
            // matching. Keep system fonts separate so the next project can restore them.
            _projectFonts = files.SelectMany(file => file.Faces).Select(item => item.Face).GroupBy(face => NameFace(face).FontFamily)
                .ToDictionary(group => group.Key, group => TypefaceCollection.Create([.. group], NameFace));
            _lazyProjectFaces = lazyFaces;
            Interlocked.Increment(ref _revision);
        }
    }

    // A font file the process starts with, whose faces map it.
    private FontFile MapFontFile(FontFileStamp stamp)
    {
        var file = new FontFile(stamp, null);
        if (MapFace(stamp.Path, 0) is { } first) file.Add(first);

        int count = GetFontFaceCount(stamp.Path);
        if (count > 1 && OperatingSystem.IsMacOS())
        {
            // Copying every later face of the system collections would take hundreds of megabytes.
            try
            {
                using FileStream stream = File.OpenRead(stamp.Path);
                file.AddLater(new FontCollection(stamp.Path), stream, count);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "Failed to load font from {File}", stamp.Path);
            }
        }
        else
        {
            for (int index = 1; index < count; index++)
                if (MapFace(stamp.Path, index) is { } later) file.Add(later);
        }

        return file;
    }

    private SKTypeface? MapFace(string file, int index)
    {
        try
        {
            return SKTypeface.FromFile(file, index);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load font from {File}", file);
            return null;
        }
    }

    // A font file of a project, or one that appeared while the process runs. It is copied into memory: mapped, it could
    // not be replaced or deleted on Windows, and elsewhere drawing with one that is being overwritten would end the
    // process. Null for one that cannot be read, such as one still being written, which the next refresh tries again.
    private FontFile? ReadFontFile(FontFileStamp stamp)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(stamp.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to read font from {File}", stamp.Path);
            return null;
        }

        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        var file = new FontFile(stamp, hash);
        SKData? data = null;
        try
        {
            int count = GetFontFaceCount(bytes, bytes.LongLength);
            int eager = OperatingSystem.IsMacOS() ? Math.Min(count, 1) : count;
            for (int index = 0; index < eager; index++)
            {
                // The faces of one file share a single copy of it.
                if (LoadSharedFace(hash, index, () => SKTypeface.FromData(data ??= SKData.CreateCopy(bytes), index)) is { } typeface)
                    file.Add(typeface);
            }

            if (eager < count)
                file.AddLater(new FontCollection(stamp.Path, bytes) { Hash = hash }, new MemoryStream(bytes, writable: false), count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load font from {File}", stamp.Path);
        }
        finally
        {
            data?.Dispose();
        }

        return file;
    }

    /// <summary>
    /// Enumerates the font files under <paramref name="root"/>, skipping entries the
    /// process cannot read.
    /// </summary>
    /// <remarks>
    /// A material package can leave an unreadable subdirectory or a disconnected mount
    /// under the scanned root. <see cref="FontManager"/> builds its map during
    /// construction, so letting that surface would keep the process from starting.
    /// </remarks>
    public static IEnumerable<string> EnumerateFontCandidates(string root) => ScanFontFiles([root]).Select(file => file.Path);

    // The font files under the folders, in the order that decides between two with the same face. A folder is read once,
    // however many links or other folders lead to it.
    private static IEnumerable<FontFileStamp> ScanFontFiles(IEnumerable<string> roots)
    {
        FilePathComparison.ResolutionContext paths = FilePathComparison.CreateResolutionContext();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        foreach (string root in roots)
        {
            pending.Push(root);
            while (pending.TryPop(out string? directory))
            {
                string identity;
                try { identity = paths.ResolveCanonicalPath(directory); }
                catch (Exception ex) when (IsUnreadable(ex)) { continue; }
                if (!visited.Add(identity)) continue;

                foreach ((FontFileStamp entry, bool isDirectory) in ReadDirectory(directory))
                {
                    if (isDirectory)
                        pending.Push(entry.Path);
                    else
                        yield return entry;
                }
            }
        }
    }

    // The font files and the folders in a folder, as far as it can be read.
    private static List<(FontFileStamp Entry, bool IsDirectory)> ReadDirectory(string directory)
    {
        var found = new List<(FontFileStamp Entry, bool IsDirectory)>();
        try
        {
            // The listing carries the sizes and times, which asking for file by file takes ten times as long.
            var entries = new FileSystemEnumerable<(FontFileStamp Entry, bool IsDirectory)>(
                directory,
                static (ref FileSystemEntry entry) => entry.IsDirectory
                    ? (new FontFileStamp(entry.ToSpecifiedFullPath(), 0, 0), true)
                    : (new FontFileStamp(entry.ToSpecifiedFullPath(), entry.Length, entry.LastWriteTimeUtc.UtcTicks), false),
                new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System })
            {
                ShouldIncludePredicate = static (ref FileSystemEntry entry) => entry.IsDirectory || IsFontFile(entry.FileName),
            };
            foreach ((FontFileStamp Entry, bool IsDirectory) entry in entries)
                found.Add(entry);
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
        }

        return found;
    }

    private static bool IsFontFile(ReadOnlySpan<char> name)
    {
        ReadOnlySpan<char> extension = Path.GetExtension(name);
        return extension.Equals(".ttf", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".ttc", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".otf", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUnreadable(Exception exception)
        => exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    // What a listing tells of a font file. While it stays the same, the file is not read again.
    private readonly record struct FontFileStamp(string Path, long Length, long LastWriteTicks);

    private sealed record LaterFace(FontFamily Family, FontCollection Collection, int Index, FontName? Name, string? PostScriptName);

    // The faces of a font file. Hash is that of a file read into memory, and null for a mapped one.
    private sealed class FontFile(FontFileStamp stamp, string? hash)
    {
        public FontFileStamp Stamp { get; } = stamp;

        public string? Hash { get; } = hash;

        public List<(FontFamily Family, SKTypeface Face)> Faces { get; } = [];

        // The macOS faces after the first of a collection, loaded with their family on its first lookup.
        public List<LaterFace> LaterFaces { get; } = [];

        public IEnumerable<FontFamily> Families
            => Faces.Select(item => item.Family).Concat(LaterFaces.Select(face => face.Family));

        public void Add(SKTypeface face) => Faces.Add((new FontFamily(face.FamilyName), face));

        public void AddLater(FontCollection collection, Stream stream, int count)
        {
            foreach ((int index, string family, FontName? name, string? postScriptName) in FontCollection.ReadLaterFamilies(stream, count))
                LaterFaces.Add(new LaterFace(new FontFamily(family), collection, index, name, postScriptName));
        }
    }
}
