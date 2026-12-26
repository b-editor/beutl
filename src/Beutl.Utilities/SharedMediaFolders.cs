using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;

namespace Beutl.Serialization;

/// <summary>
/// Maps the names a media reference uses to the folders that hold them on this computer, and converts
/// file URIs to and from the shared reference form.
/// </summary>
public sealed class SharedMediaFolders
{
    /// <summary>
    /// The scheme of a reference to a file in a shared media folder.
    /// </summary>
    public const string Scheme = "beutl-media";

    // Writes is false for a scope that only reads references, so the documents written inside it keep file paths.
    internal sealed record ScopeState(
        SharedMediaFolders Folders,
        string? ProjectFolder,
        bool Writes,
        SharedMediaFolderUsage? Usage
    );

    private static readonly AsyncLocal<ScopeState?> s_current = new();
    private static readonly IReadOnlyDictionary<string, string> s_emptyRemotes = new ReadOnlyDictionary<string, string>(
        new Dictionary<string, string>(StringComparer.Ordinal)
    );
    private static readonly IReadOnlySet<string> s_emptyUnpublishedHostedFolders = Array
        .Empty<string>()
        .ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Initializes shared media folders with the named locations of this computer and its default root.
    /// </summary>
    /// <param name="locations">A name and an absolute folder path for each shared media folder.</param>
    /// <param name="defaultRoot">The folder under which a name without a location of its own is kept.</param>
    /// <exception cref="ArgumentException">
    /// A name is not valid, a path is not fully qualified, or a name is repeated.
    /// </exception>
    public SharedMediaFolders(IEnumerable<KeyValuePair<string, string>> locations, string defaultRoot)
        : this(locations, defaultRoot, remotes: null, unpublishedHostedFolders: null) { }

    private SharedMediaFolders(
        IEnumerable<KeyValuePair<string, string>> locations,
        string defaultRoot,
        IReadOnlyDictionary<string, string>? remotes,
        IReadOnlySet<string>? unpublishedHostedFolders
    )
    {
        ArgumentNullException.ThrowIfNull(locations);
        if (!IsFullyQualified(defaultRoot))
        {
            throw new ArgumentException("The default folder path must be fully qualified.", nameof(defaultRoot));
        }

        DefaultRoot = Normalize(defaultRoot);
        var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string name, string location) in locations)
        {
            if (!IsValidName(name))
            {
                throw new ArgumentException($"Invalid shared media folder name: '{name}'.", nameof(locations));
            }

            if (!IsFullyQualified(location))
            {
                throw new ArgumentException(
                    $"The folder path must be fully qualified: '{location}'.",
                    nameof(locations)
                );
            }

            if (!normalized.TryAdd(name, Normalize(location)))
            {
                throw new ArgumentException($"Duplicate shared media folder name: '{name}'.", nameof(locations));
            }
        }

        Locations = new ReadOnlyDictionary<string, string>(normalized);
        Remotes = remotes is null
            ? s_emptyRemotes
            : new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(remotes, StringComparer.Ordinal));
        UnpublishedHostedFolders = unpublishedHostedFolders is null
            ? s_emptyUnpublishedHostedFolders
            : unpublishedHostedFolders.ToFrozenSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Gets the shared media folders a process uses when it has not opened a scope of its own: no named
    /// locations, and the default root under the user's documents folder, profile or temp folder.
    /// </summary>
    public static SharedMediaFolders Default { get; } = CreateDefault();

    /// <summary>
    /// Gets the named locations, keyed by name in ordinal order.
    /// </summary>
    public IReadOnlyDictionary<string, string> Locations { get; }

    /// <summary>
    /// Gets the remote URL, without credentials, of the folder this computer keeps under each name that is a Git
    /// repository with an origin.
    /// </summary>
    public IReadOnlyDictionary<string, string> Remotes { get; }

    /// <summary>
    /// Gets the names of the folders whose origin is a Beutl Hosted Git repository whose current branch has never
    /// been pushed, so their first upload has not finished.
    /// </summary>
    public IReadOnlySet<string> UnpublishedHostedFolders { get; }

    /// <summary>
    /// Gets the normalized folder under which a name without a location of its own is kept.
    /// </summary>
    public string DefaultRoot { get; }

    /// <summary>
    /// Gets the shared media folders of the scope open on this flow, or <see langword="null"/> when none is open.
    /// </summary>
    public static SharedMediaFolders? Current => s_current.Value?.Folders;

    /// <summary>
    /// Gets the folders that shared media references are read with: <see cref="Current"/> or <see cref="Default"/>.
    /// Only an open scope writes them, so outside one a file reference keeps the file's path.
    /// </summary>
    public static SharedMediaFolders Effective => Current ?? Default;

    internal static string? CurrentProjectFolder => s_current.Value?.ProjectFolder;

    internal static SharedMediaFolderUsage? CurrentUsage => s_current.Value?.Usage;

    // The folders that write the shared form: those of an open scope that writes.
    internal static SharedMediaFolders? CurrentForWriting =>
        s_current.Value is { Writes: true } state ? state.Folders : null;

    /// <summary>
    /// Makes <paramref name="folders"/> the folders references use on this flow until the returned scope is disposed.
    /// </summary>
    public static Scope Use(SharedMediaFolders folders) => Use(folders, projectFolder: null);

    internal static Scope Use(SharedMediaFolders folders, string? projectFolder) =>
        Push(folders, projectFolder, writes: true, usage: null);

    internal static Scope Use(SharedMediaFolders folders, string? projectFolder, SharedMediaFolderUsage usage) =>
        Push(folders, projectFolder, writes: true, usage);

    // Resolves references with folders on this flow, while what is written inside keeps file paths: an agent reads
    // documents with paths and may send back a reference it copied from a saved file.
    internal static Scope UseForReading(SharedMediaFolders folders) =>
        Push(folders, projectFolder: null, writes: false, usage: null);

    internal static Scope UseForReading(SharedMediaFolders folders, SharedMediaFolderUsage usage) =>
        Push(folders, projectFolder: null, writes: false, usage);

    private static Scope Push(
        SharedMediaFolders folders,
        string? projectFolder,
        bool writes,
        SharedMediaFolderUsage? usage
    )
    {
        ArgumentNullException.ThrowIfNull(folders);
        ScopeState? previous = s_current.Value;
        s_current.Value = new ScopeState(folders, projectFolder, writes, usage);
        return new Scope(previous, restore: true);
    }

    /// <summary>
    /// Returns whether <paramref name="name"/> can name a shared media folder, and thus also a folder under
    /// <see cref="DefaultRoot"/> on every OS.
    /// </summary>
    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 255 || name is "." or "..")
        {
            return false;
        }

        if (name[^1] is '.' or ' ')
        {
            return false;
        }

        foreach (char c in name)
        {
            if (c < '\u0020' || c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Returns whether <paramref name="value"/> is written as a shared media reference, ignoring the case
    /// of the scheme.
    /// </summary>
    public static bool IsReference(string? value) =>
        value is not null && value.StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the folder this computer keeps <paramref name="name"/> in: its named location, or a folder of that
    /// name under <see cref="DefaultRoot"/>.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a valid name.</exception>
    public string GetLocation(string name)
    {
        if (!IsValidName(name))
        {
            throw new ArgumentException($"Invalid shared media folder name: '{name}'.", nameof(name));
        }

        return Locations.TryGetValue(name, out string? location) ? location : Path.Combine(DefaultRoot, name);
    }

    /// <summary>
    /// Gets the remote URL, without credentials, of the folder this computer keeps under <paramref name="name"/> when
    /// that folder is a Git repository with an origin.
    /// </summary>
    public string? GetRemote(string name) =>
        IsValidName(name) && Remotes.TryGetValue(name, out string? remote) ? remote : null;

    /// <summary>
    /// Returns a copy of these folders with the same locations and default root and with
    /// <paramref name="remotes"/> as the remotes of the folders this computer keeps.
    /// </summary>
    public SharedMediaFolders WithRemotes(IEnumerable<KeyValuePair<string, string>> remotes) =>
        WithRemotes(remotes, []);

    internal SharedMediaFolders WithRemotes(
        IEnumerable<KeyValuePair<string, string>> remotes,
        IEnumerable<string> unpublishedHostedFolders
    )
    {
        ArgumentNullException.ThrowIfNull(remotes);
        ArgumentNullException.ThrowIfNull(unpublishedHostedFolders);
        var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string name, string remote) in remotes)
        {
            if (IsValidName(name) && !string.IsNullOrWhiteSpace(remote))
            {
                normalized[name] = remote;
            }
        }

        var unpublished = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in unpublishedHostedFolders)
        {
            if (normalized.ContainsKey(name))
            {
                unpublished.Add(name);
            }
        }

        return new SharedMediaFolders(Locations, DefaultRoot, normalized, unpublished);
    }

    /// <summary>
    /// Gets the innermost shared media folder that holds <paramref name="filePath"/>, and its name and location.
    /// </summary>
    public bool TryGetFolder(
        string filePath,
        [NotNullWhen(true)] out string? name,
        [NotNullWhen(true)] out string? location
    )
    {
        name = null;
        location = null;
        if (!IsFullyQualified(filePath))
        {
            return false;
        }

        string? bestName = null;
        string? bestLocation = null;
        foreach ((string candidateName, string candidateLocation) in Locations)
        {
            if (!IsBelow(candidateLocation, filePath))
            {
                continue;
            }

            if (bestLocation is null || candidateLocation.Length > bestLocation.Length)
            {
                bestName = candidateName;
                bestLocation = candidateLocation;
            }
        }

        if (IsBelow(DefaultRoot, filePath))
        {
            string relative = Path.GetRelativePath(DefaultRoot, filePath);
            int separator = relative.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
            if (separator >= 0)
            {
                string folderName = relative[..separator];
                string folderLocation = Path.Combine(DefaultRoot, folderName);
                // A name this computer keeps somewhere else is that folder's: a reference by the name would open
                // the file of the same path there.
                if (
                    IsValidName(folderName)
                    && (
                        !Locations.TryGetValue(folderName, out string? mapped)
                        || Path.GetRelativePath(mapped, folderLocation) == "."
                    )
                    && (bestLocation is null || folderLocation.Length > bestLocation.Length)
                )
                {
                    // On a tie a named location holds the file under its own name.
                    bestName = folderName;
                    bestLocation = folderLocation;
                }
            }
        }

        if (bestLocation is null)
        {
            return false;
        }

        name = bestName!;
        location = bestLocation;
        return true;
    }

    /// <summary>
    /// Converts an absolute <see langword="file"/> URI inside a shared media folder into a shared media
    /// reference.
    /// </summary>
    public bool TryCreateReference(Uri fileUri, [NotNullWhen(true)] out Uri? reference) =>
        TryCreateReference(fileUri, out reference, out _);

    internal bool TryCreateReference(
        Uri fileUri,
        [NotNullWhen(true)] out Uri? reference,
        [NotNullWhen(true)] out string? name
    )
    {
        reference = null;
        name = null;
        if (
            fileUri is not { IsAbsoluteUri: true, IsFile: true }
            || !TryGetFolder(fileUri.LocalPath, out string? folderName, out string? location)
        )
        {
            return false;
        }

        string relative = Path.GetRelativePath(location, fileUri.LocalPath);
        string[] segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries
        );
        if (segments.Length == 0)
        {
            return false;
        }

        var builder = new System.Text.StringBuilder(Scheme + ":" + UriHelper.EscapePathComponent(folderName));
        foreach (string segment in segments)
        {
            builder.Append('/').Append(UriHelper.EscapePathComponent(segment));
        }

        reference = new Uri(builder.ToString(), UriKind.Absolute);
        name = folderName;
        return true;
    }

    /// <summary>
    /// Resolves a shared media reference to the <see langword="file"/> URI on this computer.
    /// </summary>
    public bool TryResolve(string reference, [NotNullWhen(true)] out Uri? fileUri) =>
        TryResolve(reference, out fileUri, out _);

    internal bool TryResolve(
        string reference,
        [NotNullWhen(true)] out Uri? fileUri,
        [NotNullWhen(true)] out string? name
    )
    {
        fileUri = null;
        name = null;
        if (!IsReference(reference))
        {
            return false;
        }

        string remainder = reference[(Scheme.Length + 1)..];
        if (remainder.StartsWith('/'))
        {
            return false;
        }

        string[] parts = remainder.Split('/');
        if (parts.Length < 2)
        {
            return false;
        }

        string folderName = Uri.UnescapeDataString(parts[0]);
        if (!IsValidName(folderName))
        {
            return false;
        }

        var segments = new string[parts.Length - 1];
        for (int i = 1; i < parts.Length; i++)
        {
            string segment = Uri.UnescapeDataString(parts[i]);
            // A rooted segment, such as a drive on Windows, would make Path.Combine leave the folder.
            if (
                segment is "" or "." or ".."
                || segment.Contains('/')
                || segment.Contains('\\')
                || Path.IsPathRooted(segment)
            )
            {
                return false;
            }

            segments[i - 1] = segment;
        }

        string path = Path.Combine(segments.Prepend(GetLocation(folderName)).ToArray());
        fileUri = UriHelper.CreateFromPath(path);
        name = folderName;
        return true;
    }

    /// <summary>
    /// Keeps <paramref name="folders"/> current on this flow until it is disposed, and restores the folders
    /// and project folder that were current before.
    /// </summary>
    public readonly struct Scope : IDisposable
    {
        private readonly ScopeState? _previous;
        private readonly bool _restore;

        internal Scope(ScopeState? previous, bool restore)
        {
            _previous = previous;
            _restore = restore;
        }

        /// <summary>
        /// Restores the folders that were current before the scope was opened. A default scope does nothing.
        /// </summary>
        public void Dispose()
        {
            if (_restore)
            {
                s_current.Value = _previous;
            }
        }
    }

    internal static bool IsBelow(string directory, string path)
    {
        string relative = Path.GetRelativePath(directory, path);
        return relative != "."
            && relative != ".."
            && !Path.IsPathRooted(relative)
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static SharedMediaFolders CreateDefault()
    {
        string basePath = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Path.GetTempPath(),
        }.First(path => !string.IsNullOrEmpty(path));
        return new SharedMediaFolders([], Path.Combine(basePath, "Beutl Media"));
    }

    private static bool IsFullyQualified(string? path) =>
        !string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path);

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
