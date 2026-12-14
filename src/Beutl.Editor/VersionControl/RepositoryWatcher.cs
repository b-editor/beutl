namespace Beutl.Editor.VersionControl;

internal sealed class RepositoryChangedEventArgs(RepositoryChangeKind kind) : EventArgs
{
    public RepositoryChangeKind Kind { get; } = kind;
}

internal sealed class RepositoryWatcher : IDisposable
{
    private static readonly string[] AncestorRuleFileNames = [".gitignore", ".gitattributes"];

    // The metadata subdirectories that get their own watcher, in the order they are attached and refreshed.
    private static readonly (string Name, bool IncludeSubdirectories)[] s_metadataSubdirectories =
    [
        ("refs", true),
        ("info", false),
        ("reftable", true),
    ];

    internal static readonly TimeSpan DebounceInterval = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan MaximumDebounceDelay = TimeSpan.FromSeconds(2);

    private readonly object _sync = new();
    private readonly string _repoRoot;
    private readonly string _projectRoot;
    private readonly ITimer _debounceTimer;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string, FileSystemWatcher> _watcherFactory;
    private readonly Action<FileSystemWatcher> _watcherEnabler;
    private readonly Func<string, string[]> _listDirectory;
    private readonly Action<string>? _onProbe;
    private readonly Dictionary<string, string[]> _ancestorEntries = new(StringComparer.Ordinal);
    private readonly string? _canonicalProjectRoot;
    private readonly List<FileSystemWatcher> _watchers = [];
    private long? _debounceWindowStartedTimestamp;
    private RepositoryChangeKind _pendingKind;
    private bool _disposed;

    internal RepositoryWatcher(RepositoryInfo repository, TimeProvider? timeProvider = null)
        : this(repository, timeProvider ?? TimeProvider.System, startWatching: true)
    {
    }

    internal RepositoryWatcher(
        RepositoryInfo repository,
        TimeProvider timeProvider,
        bool startWatching,
        Func<string, FileSystemWatcher>? watcherFactory = null,
        Action<FileSystemWatcher>? watcherEnabler = null,
        Func<string, string[]>? listDirectory = null,
        Action<string>? onProbe = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _repoRoot = repository.RepoRoot;
        _projectRoot = repository.ProjectRoot;
        _timeProvider = timeProvider;
        _watcherFactory = watcherFactory ?? (static path => new FileSystemWatcher(path));
        _watcherEnabler = watcherEnabler ?? (static watcher => watcher.EnableRaisingEvents = true);
        _listDirectory = listDirectory ?? Directory.GetFileSystemEntries;
        _onProbe = onProbe;
        _canonicalProjectRoot = ResolveProjectRoot();
        _debounceTimer = timeProvider.CreateTimer(
            static state => ((RepositoryWatcher)state!).QueueChanged(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);

        if (startWatching)
        {
            try
            {
                Start();
            }
            catch
            {
                Dispose();
                throw;
            }
        }
    }

    public event EventHandler? Changed;

    internal static bool ShouldExcludePath(string projectRoot, string path)
    {
        FilePathComparison.ResolutionContext context = FilePathComparison.CreateResolutionContext();
        string? canonicalRoot = TryResolveCanonicalRoot(context, projectRoot);
        return canonicalRoot is null
            || ShouldExcludeFromCanonicalRoot(canonicalRoot, context, path, projectRoot);
    }

    private static bool ShouldExcludeFromCanonicalRoot(
        string canonicalRoot,
        FilePathComparison.ResolutionContext context,
        string path,
        string? suppliedRoot = null)
    {
        if (!TryGetCanonicalRelativePath(canonicalRoot, context, path, suppliedRoot, out string? relativePath))
        {
            return true;
        }

        return IsExcludedRelativePath(relativePath, canonicalRoot, context);
    }

    private static bool IsExcludedRelativePath(
        string relativePath,
        string canonicalRoot,
        FilePathComparison.ResolutionContext context)
    {
        if (ProjectPathRules.IsTemporaryFile(relativePath))
        {
            return true;
        }

        string parent = canonicalRoot;
        foreach (string segment in relativePath.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (AreSameChildPath(context, parent, segment, ".git")
                || AreSameChildPath(context, parent, segment, EditorConstants.BeutlFolder))
            {
                return true;
            }

            parent = Path.Combine(parent, segment);
        }

        return false;
    }

    internal static bool ShouldIncludeGitMetadataPath(string metadataRoot, string path)
    {
        if (!TryGetCanonicalRelativePath(metadataRoot, path, out string? relativePath))
        {
            return false;
        }

        relativePath = NormalizeDirectorySeparators(relativePath);

        string fileName = Path.GetFileName(relativePath);
        if (fileName.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return relativePath is "index"
                   or "HEAD"
                   or "packed-refs"
                   or "config"
                   or "config.worktree"
                   or "info/exclude"
                   // Repository-local attributes outrank every .gitattributes file, so a change to
                   // text, eol or filter here can make project paths modified on its own.
                   or "info/attributes"
                   or "reftable"
                   or "refs"
               || relativePath.StartsWith("reftable/", StringComparison.Ordinal)
               || relativePath.StartsWith("refs/", StringComparison.Ordinal);
    }

    private static string NormalizeDirectorySeparators(string path)
        => OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;

    private static bool AreSameChildPath(
        FilePathComparison.ResolutionContext context,
        string parent,
        string leftName,
        string rightName)
    {
        return FilePathComparison.TryAreSameChildPath(
                   context,
                   parent,
                   leftName,
                   rightName,
                   out bool areSame)
               && areSame;
    }

    private static bool IsPathResolutionFailure(Exception ex)
        => ex is IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or ArgumentException;

    private static string? TryResolveCanonicalRoot(
        FilePathComparison.ResolutionContext context,
        string root)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(context.ResolveCanonicalPath(root));
        }
        catch (Exception ex) when (IsPathResolutionFailure(ex))
        {
            return null;
        }
    }

    // List each ancestor once while resolving the root, then answer later events from that snapshot.
    // Only ancestors are cached: a directory inside the project can be renamed, so its listing has
    // to stay fresh or a stale case/normalization variant would keep excluding the new spelling.
    private string? ResolveProjectRoot()
    {
        try
        {
            var startupContext = new FilePathComparison.ResolutionContext(path =>
            {
                string[] entries = _listDirectory(path);
                _ancestorEntries[Path.TrimEndingDirectorySeparator(path)] = entries;
                return entries;
            }, useNativeEntryNames: true);
            string canonicalRoot = Path.TrimEndingDirectorySeparator(
                startupContext.ResolveCanonicalPath(_projectRoot));
            _ancestorEntries.Remove(canonicalRoot);
            return canonicalRoot;
        }
        catch (Exception ex) when (IsPathResolutionFailure(ex))
        {
            return null;
        }
    }

    // macOS queries one entry at a time instead of listing the folder; the other platforms read
    // verified ancestors from the startup snapshot and list only directories inside the project.
    private FilePathComparison.ResolutionContext CreateEventContext()
        => new(path => _ancestorEntries.TryGetValue(
                Path.TrimEndingDirectorySeparator(path),
                out string[]? entries)
                ? entries
                : _listDirectory(path),
            useNativeEntryNames: true,
            onProbe: _onProbe);

    // Starts resolution at the already canonical root, so a file event pays neither ancestor
    // listings nor ancestor probes. Other spellings fall back to a full resolution.
    private static bool TryGetCanonicalRelativePath(
        string canonicalRoot,
        FilePathComparison.ResolutionContext context,
        string path,
        string? suppliedRoot,
        out string relativePath)
    {
        try
        {
            if (!context.TryResolveBelowCanonicalRoot(
                    canonicalRoot, RebaseBelowRoot(canonicalRoot, suppliedRoot, path), out string identity))
            {
                relativePath = string.Empty;
                return false;
            }

            if (string.Equals(canonicalRoot, identity, StringComparison.Ordinal))
            {
                relativePath = ".";
                return true;
            }

            string prefix = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
                || canonicalRoot.EndsWith(Path.AltDirectorySeparatorChar)
                    ? canonicalRoot
                    : canonicalRoot + Path.DirectorySeparatorChar;
            if (!identity.StartsWith(prefix, StringComparison.Ordinal))
            {
                relativePath = string.Empty;
                return false;
            }

            relativePath = identity[prefix.Length..];
            return true;
        }
        catch (Exception ex) when (IsPathResolutionFailure(ex))
        {
            relativePath = string.Empty;
            return false;
        }
    }

    // FileSystemWatcher reports paths with the supplied root's spelling, which can differ from the
    // canonical one (for example /var -> /private/var). Rebase that known prefix so resolution can
    // start at the canonical root. Aliases and other spellings keep the original path and take the
    // full resolution instead.
    private static string RebaseBelowRoot(string canonicalRoot, string? suppliedRoot, string path)
    {
        if (suppliedRoot is null) return path;
        string prefix = Path.TrimEndingDirectorySeparator(suppliedRoot)
                        + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.Ordinal)
            ? canonicalRoot + Path.DirectorySeparatorChar + path[prefix.Length..]
            : path;
    }

    private static bool TryGetCanonicalRelativePath(
        string root,
        string path,
        out string relativePath)
    {
        try
        {
            string canonicalRoot = Path.TrimEndingDirectorySeparator(
                FilePathComparison.ResolveCanonicalPath(root));
            string canonicalPath = Path.TrimEndingDirectorySeparator(
                FilePathComparison.ResolveCanonicalPath(path));
            if (!FilePathComparison.IsSameOrDescendant(canonicalRoot, canonicalPath))
            {
                relativePath = string.Empty;
                return false;
            }

            if (string.Equals(canonicalRoot, canonicalPath, StringComparison.Ordinal))
            {
                relativePath = ".";
                return true;
            }

            string prefix = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
                || canonicalRoot.EndsWith(Path.AltDirectorySeparatorChar)
                    ? canonicalRoot
                    : canonicalRoot + Path.DirectorySeparatorChar;
            if (!canonicalPath.StartsWith(prefix, StringComparison.Ordinal))
            {
                relativePath = string.Empty;
                return false;
            }

            relativePath = canonicalPath[prefix.Length..];
            return true;
        }
        catch (Exception ex) when (IsPathResolutionFailure(ex))
        {
            relativePath = string.Empty;
            return false;
        }
    }

    internal static (string GitDirectory, string CommonDirectory)? ResolveGitMetadataDirectories(
        string repoRoot)
    {
        string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoRoot));
        string? gitDirectory = TryReadGitDirectory(normalizedRoot);
        if (gitDirectory is null)
        {
            return null;
        }

        gitDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gitDirectory));
        if (!Directory.Exists(gitDirectory))
        {
            return null;
        }

        string? commonDirectory = TryReadCommonDirectory(gitDirectory);
        if (commonDirectory is null)
        {
            return null;
        }

        commonDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(commonDirectory));
        return Directory.Exists(commonDirectory)
            ? (gitDirectory, commonDirectory)
            : null;
    }

    // The .git directory, or the directory a .git file points at; null when there is neither or the file is unusable.
    private static string? TryReadGitDirectory(string normalizedRoot)
    {
        string dotGitPath = Path.Combine(normalizedRoot, ".git");
        if (Directory.Exists(dotGitPath))
        {
            return dotGitPath;
        }

        if (!File.Exists(dotGitPath))
        {
            return null;
        }

        string pointer;
        try
        {
            pointer = File.ReadLines(dotGitPath).FirstOrDefault()?.Trim() ?? string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        const string Prefix = "gitdir:";
        if (!pointer.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string gitDirectoryValue = pointer[Prefix.Length..].Trim();
        if (string.IsNullOrEmpty(gitDirectoryValue))
        {
            return null;
        }

        return Path.IsPathFullyQualified(gitDirectoryValue)
            ? gitDirectoryValue
            : Path.Combine(normalizedRoot, gitDirectoryValue);
    }

    // The directory a commondir file names, or the git directory itself; null when commondir cannot be read.
    private static string? TryReadCommonDirectory(string gitDirectory)
    {
        string commonDirectory = gitDirectory;
        string commonDirectoryFile = Path.Combine(gitDirectory, "commondir");
        if (File.Exists(commonDirectoryFile))
        {
            try
            {
                string commonDirectoryValue = File.ReadLines(commonDirectoryFile)
                    .FirstOrDefault()?.Trim() ?? string.Empty;
                if (!string.IsNullOrEmpty(commonDirectoryValue))
                {
                    commonDirectory = Path.IsPathFullyQualified(commonDirectoryValue)
                        ? commonDirectoryValue
                        : Path.Combine(gitDirectory, commonDirectoryValue);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        return commonDirectory;
    }

    internal void NotifyPathChanged(string path, RepositoryChangeKind kind = RepositoryChangeKind.Worktree)
    {
        if (ShouldExcludeWatchedPath(path))
        {
            return;
        }

        string name = Path.GetFileName(path);
        ScheduleChanged(name.Equals(".gitattributes", StringComparison.OrdinalIgnoreCase)
                        || name.Equals(".gitignore", StringComparison.OrdinalIgnoreCase)
                        || Directory.Exists(path)
            ? RepositoryChangeKind.All : kind);
    }

    internal void NotifyPathRenamed(string oldPath, string newPath)
    {
        if (ShouldExcludeWatchedPath(oldPath)
            && ShouldExcludeWatchedPath(newPath))
        {
            return;
        }

        ScheduleChanged();
    }

    internal bool ShouldExcludeWatchedPath(string path)
    {
        return _canonicalProjectRoot is { } canonicalRoot
            ? ShouldExcludeFromCanonicalRoot(canonicalRoot, CreateEventContext(), path, _projectRoot)
            : ShouldExcludePath(_projectRoot, path);
    }

    public void Dispose()
    {
        FileSystemWatcher[] watchers;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            watchers = [.. _watchers];
            _watchers.Clear();
            _debounceTimer.Dispose();
        }

        foreach (FileSystemWatcher watcher in watchers)
        {
            watcher.Dispose();
        }
    }

    private void Start()
    {
        if (!Directory.Exists(_repoRoot))
        {
            throw new DirectoryNotFoundException($"Repository directory not found: {_repoRoot}");
        }

        if (!Directory.Exists(_projectRoot))
        {
            throw new DirectoryNotFoundException($"Project directory not found: {_projectRoot}");
        }

        AddWatcher(
            _projectRoot,
            watcher =>
            {
                watcher.IncludeSubdirectories = true;
                watcher.NotifyFilter = NotifyFilters.FileName
                                       | NotifyFilters.DirectoryName
                                       | NotifyFilters.LastWrite
                                       | NotifyFilters.Size;
                watcher.Changed += OnFileSystemChanged;
                watcher.Created += OnFileSystemChanged;
                watcher.Deleted += OnFileSystemChanged;
                watcher.Renamed += OnFileSystemChanged;
                watcher.Error += OnWatcherError;
            });

        AddAncestorRuleWatchers();

        (string GitDirectory, string CommonDirectory)? metadataDirectories
            = ResolveGitMetadataDirectories(_repoRoot);
        if (metadataDirectories is { } directories)
        {
            AddGitMetadataWatchers(directories.GitDirectory);
            if (!FilePathComparison.AreSameCanonicalPath(
                    directories.GitDirectory,
                    directories.CommonDirectory))
            {
                AddGitMetadataWatchers(directories.CommonDirectory);
            }
        }
    }

    private void AddAncestorRuleWatchers()
    {
        string relativeProject = Path.GetRelativePath(_repoRoot, _projectRoot);
        if (relativeProject == ".")
        {
            return;
        }

        string directory = _repoRoot;
        foreach (string segment in relativeProject.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            AddAncestorRuleWatcher(directory);
            directory = Path.Combine(directory, segment);
        }
    }

    private void AddAncestorRuleWatcher(string directory)
    {
        AddWatcher(
            directory,
            watcher =>
            {
                watcher.IncludeSubdirectories = false;
                watcher.NotifyFilter = NotifyFilters.FileName
                                       | NotifyFilters.LastWrite
                                       | NotifyFilters.Size;
                foreach (string fileName in AncestorRuleFileNames)
                {
                    watcher.Filters.Add(fileName);
                }

                watcher.Changed += OnAncestorRuleChanged;
                watcher.Created += OnAncestorRuleChanged;
                watcher.Deleted += OnAncestorRuleChanged;
                watcher.Renamed += OnAncestorRuleChanged;
                watcher.Error += OnWatcherError;
            });
    }

    private void AddGitMetadataWatchers(string metadataRoot)
    {
        AddGitMetadataWatcher(metadataRoot, metadataRoot, includeSubdirectories: false);
        foreach ((string name, bool includeSubdirectories) in s_metadataSubdirectories)
        {
            RefreshGitMetadataSubdirectoryWatcher(
                metadataRoot,
                name,
                includeSubdirectories,
                replaceExisting: false);
        }
    }

    private void AddGitMetadataWatcher(
        string watchedDirectory,
        string metadataRoot,
        bool includeSubdirectories,
        bool rejectDuplicate = false)
    {
        AddWatcher(
            watchedDirectory,
            watcher =>
            {
                watcher.IncludeSubdirectories = includeSubdirectories;
                watcher.NotifyFilter = NotifyFilters.FileName
                                       | NotifyFilters.DirectoryName
                                       | NotifyFilters.LastWrite
                                       | NotifyFilters.Size;
                FileSystemEventHandler changed = (_, e) => OnGitMetadataChanged(metadataRoot, e);
                RenamedEventHandler renamed = (_, e) => OnGitMetadataChanged(metadataRoot, e);
                watcher.Changed += changed;
                watcher.Created += changed;
                watcher.Deleted += changed;
                watcher.Renamed += renamed;
                watcher.Error += OnWatcherError;
            },
            rejectDuplicate
                ? watchers => watchers.Any(watcher =>
                    watcher.IncludeSubdirectories == includeSubdirectories
                    && PathsEqual(watcher.Path, watchedDirectory))
                : null);
    }

    private void AddWatcher(
        string directory,
        Action<FileSystemWatcher> configure,
        Func<IReadOnlyList<FileSystemWatcher>, bool>? conflicts = null)
    {
        FileSystemWatcher watcher = _watcherFactory(directory)
                                    ?? throw new InvalidOperationException(
                                        "The watcher factory returned null.");
        try
        {
            configure(watcher);
            _watcherEnabler(watcher);
            bool accepted;
            lock (_sync)
            {
                accepted = !_disposed && conflicts?.Invoke(_watchers) != true;
                if (accepted)
                {
                    _watchers.Add(watcher);
                }
            }

            if (!accepted)
            {
                watcher.Dispose();
            }
        }
        catch
        {
            watcher.Dispose();
            throw;
        }
    }

    private void RefreshGitMetadataSubdirectoryWatcher(
        string metadataRoot,
        string directoryName,
        bool includeSubdirectories,
        bool replaceExisting)
    {
        string directory = Path.Combine(metadataRoot, directoryName);
        List<FileSystemWatcher> replacedWatchers = [];
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            for (int i = _watchers.Count - 1; i >= 0; i--)
            {
                FileSystemWatcher watcher = _watchers[i];
                if (watcher.IncludeSubdirectories == includeSubdirectories
                    && PathsEqual(watcher.Path, directory))
                {
                    if (!replaceExisting)
                    {
                        return;
                    }

                    _watchers.RemoveAt(i);
                    replacedWatchers.Add(watcher);
                }
            }
        }

        foreach (FileSystemWatcher watcher in replacedWatchers)
        {
            watcher.Dispose();
        }

        if (!Directory.Exists(directory))
        {
            return;
        }

        try
        {
            bool shouldAttach;
            lock (_sync)
            {
                shouldAttach = !_disposed
                    && !_watchers.Any(watcher =>
                        watcher.IncludeSubdirectories == includeSubdirectories
                        && PathsEqual(watcher.Path, directory))
                    && Directory.Exists(directory);
            }

            if (shouldAttach)
            {
                AddGitMetadataWatcher(
                    directory,
                    metadataRoot,
                    includeSubdirectories,
                    rejectDuplicate: true);
            }
        }
        catch (Exception ex)
            when (ex is IOException
                  or UnauthorizedAccessException
                  or ArgumentException)
        {
            // The metadata directory can disappear again between the root event and watcher setup.
        }
    }

    private void OnFileSystemChanged(object sender, FileSystemEventArgs e)
    {
        if (e is RenamedEventArgs renamed)
        {
            NotifyPathRenamed(renamed.OldFullPath, renamed.FullPath);
        }
        else
        {
            NotifyPathChanged(e.FullPath, e.ChangeType == WatcherChangeTypes.Changed
                ? RepositoryChangeKind.Worktree : RepositoryChangeKind.All);
        }
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        ScheduleChanged();
    }

    private void OnAncestorRuleChanged(object sender, FileSystemEventArgs e)
    {
        ScheduleChanged();
    }

    private void OnGitMetadataChanged(string metadataRoot, FileSystemEventArgs e)
    {
        try
        {
            OnGitMetadataChangedCore(metadataRoot, e);
        }
        catch (Exception ex)
            when (ex is IOException
                  or UnauthorizedAccessException
                  or NotSupportedException
                  or ArgumentException)
        {
            // Metadata paths can be replaced between event delivery and canonical comparison.
            // Uncertainty still means Git state may have changed, so refresh conservatively.
            ScheduleChanged();
        }
    }

    private void OnGitMetadataChangedCore(string metadataRoot, FileSystemEventArgs e)
    {
        bool metadataSubdirectoryChanged = false;
        foreach ((string name, bool includeSubdirectories) in s_metadataSubdirectories)
        {
            string directory = Path.Combine(metadataRoot, name);
            if (PathsEqual(e.FullPath, directory)
                || e is RenamedEventArgs rename
                && PathsEqual(rename.OldFullPath, directory))
            {
                RefreshGitMetadataSubdirectoryWatcher(
                    metadataRoot,
                    name,
                    includeSubdirectories,
                    replaceExisting: true);
                metadataSubdirectoryChanged = true;
            }
        }

        bool include = metadataSubdirectoryChanged
                       || ShouldIncludeGitMetadataPath(metadataRoot, e.FullPath);
        if (e is RenamedEventArgs renamed)
        {
            include |= ShouldIncludeGitMetadataPath(metadataRoot, renamed.OldFullPath);
        }

        if (include)
        {
            ScheduleChanged();
        }
    }

    private static bool PathsEqual(string left, string right)
    {
        return FilePathComparison.AreSameCanonicalPath(left, right);
    }

    private void ScheduleChanged(RepositoryChangeKind kind = RepositoryChangeKind.All)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            long now = _timeProvider.GetTimestamp();
            _pendingKind |= kind;
            _debounceWindowStartedTimestamp ??= now;
            TimeSpan elapsed = _timeProvider.GetElapsedTime(
                _debounceWindowStartedTimestamp.Value,
                now);
            TimeSpan maximumRemaining = MaximumDebounceDelay - elapsed;
            TimeSpan dueTime = maximumRemaining <= TimeSpan.Zero
                ? TimeSpan.Zero
                : TimeSpan.FromTicks(Math.Min(
                    DebounceInterval.Ticks,
                    maximumRemaining.Ticks));
            _debounceTimer.Change(dueTime, Timeout.InfiniteTimeSpan);
        }
    }

    private void QueueChanged()
    {
        RepositoryChangeKind kind;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _debounceWindowStartedTimestamp = null;
            kind = _pendingKind;
            _pendingKind = 0;
        }

        ThreadPool.UnsafeQueueUserWorkItem(
            static state => state.Watcher.RaiseChanged(state.Kind),
            (Watcher: this, Kind: kind),
            preferLocal: false);
    }

    private void RaiseChanged(RepositoryChangeKind kind)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
        }

        Changed?.Invoke(this, new RepositoryChangedEventArgs(kind));
    }
}
