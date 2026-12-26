using System.Collections.Specialized;
using Beutl.Configuration;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Media;

// Refreshes a FontManager a moment after something changes in its own folders, until disposed.
internal sealed class FontWatcher : IDisposable
{
    // Long enough for a file being written to be read once, when it is complete.
    private static readonly TimeSpan s_debounceInterval = TimeSpan.FromMilliseconds(300);

    // A watcher that fails as soon as it starts is not started forever.
    private const int MaxFailures = 3;

    private readonly ILogger _logger = Log.CreateLogger<FontWatcher>();
    private readonly FontManager _fonts;
    private readonly FontConfig? _configuration;
    private readonly TimeSpan _debounceInterval;
    private readonly Timer _timer;

    // Held by the update that is running. Starting watchers and reading fonts takes a while, so _gate is not.
    private readonly Lock _updateGate = new();
    private readonly Lock _gate = new();

    // By font folder.
    private readonly Dictionary<string, FolderWatch> _watches = new(StringComparer.Ordinal);
    private volatile bool _disposed;

    // With a configuration, fonts follows its folders, which change on the UI thread.
    public FontWatcher(FontManager fonts, FontConfig? configuration = null)
        : this(fonts, configuration, s_debounceInterval) { }

    internal FontWatcher(FontManager fonts, FontConfig? configuration, TimeSpan debounceInterval)
    {
        ArgumentNullException.ThrowIfNull(fonts);
        _fonts = fonts;
        _configuration = configuration;
        _debounceInterval = debounceInterval;
        _timer = new Timer(static state => ((FontWatcher)state!).Update(), this, Timeout.Infinite, Timeout.Infinite);
        if (_configuration is not null)
            _configuration.FontDirectories.CollectionChanged += OnFontDirectoriesChanged;
        ScheduleUpdate(TimeSpan.Zero);
    }

    public void Dispose()
    {
        FolderWatch[] watches;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            watches = [.. _watches.Values];
            _watches.Clear();
        }

        _timer.Dispose();
        if (_configuration is not null)
            _configuration.FontDirectories.CollectionChanged -= OnFontDirectoriesChanged;
        foreach (FolderWatch watch in watches)
            watch.Watcher.Dispose();
    }

    private void OnFontDirectoriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _fonts.SetFontDirectories(_configuration!.FontDirectories);
        ScheduleUpdate(TimeSpan.Zero);
    }

    private void ScheduleUpdate(TimeSpan delay)
    {
        lock (_gate)
        {
            if (!_disposed)
                _timer.Change(delay, Timeout.InfiniteTimeSpan);
        }
    }

    private void Update()
    {
        lock (_updateGate)
        {
            try
            {
                // Watching comes first, so a change made during the update is either read by it or starts another.
                WatchFolders(_fonts.OwnDirectories);
                if (!_disposed)
                    _fonts.RefreshOwn();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to refresh the fonts.");
            }
        }
    }

    private void WatchFolders(IReadOnlyCollection<string> folders)
    {
        foreach (string folder in folders)
            WatchFolder(folder);

        FolderWatch[] dropped;
        lock (_gate)
        {
            dropped = [.. _watches.Where(item => !folders.Contains(item.Key)).Select(item => item.Value)];
            foreach (FolderWatch watch in dropped)
                _watches.Remove(watch.Folder);
        }

        foreach (FolderWatch watch in dropped)
            watch.Watcher.Dispose();
    }

    // Watches the folder with all in it or, while it does not exist, the nearest one above it that does, for the next one
    // on the way down. That one can be made before its watcher has started, so this looks again until nothing is nearer.
    private void WatchFolder(string folder)
    {
        while (FindNearest(folder) is var (path, missing))
        {
            FolderWatch? current;
            lock (_gate)
                current = _watches.GetValueOrDefault(folder);
            if (current is { Failed: false } && current.Watcher.Path == path || current?.Failures > MaxFailures)
                return;

            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(path)
                {
                    IncludeSubdirectories = missing is null,
                    NotifyFilter =
                        NotifyFilters.FileName
                        | NotifyFilters.DirectoryName
                        | NotifyFilters.LastWrite
                        | NotifyFilters.Size,
                };
                var watch = new FolderWatch(folder, watcher) { Failures = current?.Failures ?? 0 };
                watcher.Created += OnChanged;
                watcher.Changed += OnChanged;
                watcher.Deleted += OnChanged;
                watcher.Renamed += OnChanged;
                watcher.Error += (_, e) => OnError(watch, e.GetException());
                watcher.EnableRaisingEvents = true;

                lock (_gate)
                {
                    if (_disposed)
                        return;
                    _watches[folder] = watch;
                }

                // Disposed below.
                watcher = current?.Watcher;

                void OnChanged(object sender, FileSystemEventArgs e)
                {
                    if (missing is not null && !Directory.Exists(missing))
                        return;
                    watch.Failures = 0;
                    ScheduleUpdate(_debounceInterval);
                }
            }
            catch (Exception ex)
                when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                _logger.LogWarning(ex, "Changes in the font folder {Folder} will not be noticed.", folder);
                return;
            }
            finally
            {
                watcher?.Dispose();
            }
        }
    }

    // Mostly says that the watched folder was deleted or, except on Windows, moved. The update then watches what is there
    // instead.
    private void OnError(FolderWatch watch, Exception exception)
    {
        _logger.LogInformation(exception, "The watcher of the font folder {Folder} stopped.", watch.Folder);
        watch.Failed = true;
        watch.Failures++;
        ScheduleUpdate(_debounceInterval);
    }

    // The folder, or the nearest one above it that exists and the one missing below that. Null when none does.
    private static (string Path, string? Missing)? FindNearest(string folder)
    {
        string? missing = null;
        for (string? path = Path.GetFullPath(folder); path is not null; path = Path.GetDirectoryName(path))
        {
            if (Directory.Exists(path))
                return (path, missing);
            missing = path;
        }

        return null;
    }

    private sealed class FolderWatch(string folder, FileSystemWatcher watcher)
    {
        public string Folder { get; } = folder;

        public FileSystemWatcher Watcher { get; } = watcher;

        public volatile bool Failed;

        // In a row, without a change reported in between.
        public volatile int Failures;
    }
}
