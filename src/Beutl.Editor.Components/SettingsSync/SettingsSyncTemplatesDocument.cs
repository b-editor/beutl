using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.SettingsSync;

// The "templates" document (#5193): the object templates at the top level of <home>/templates and the node templates of
// <home>/nodeTemplates. It is an index, and each template's file is a part of its own, which holds the file's text as
// one string, so that the text comes back byte for byte:
//
//   templates   { "schema": 1, "entries": {
//                   "object/<id>": { "name": "Title", "hash": "<SHA-256 of the part's text>", "document": "tpl-…" },
//                   "node/<name>": { "name": "Glow", "hash": "…", "document": "tpl-…" } } }
//   tpl-…       { "schema": 1, "text": "{ \"Id\": \"…\", … }" }
//
// A part's name follows from the template's key. A template too large for a part goes up without its preview image,
// and its entry then also has "sourceHash", the hash of the file as it is here, so that this file counts as unchanged.
//
// A template is a file that every Beutl on the home shares, so an edit is told from the disk and not from an outbox:
// each file is compared with the entry this home kept at its last sync (the copy of the index in the home, which also
// keeps a file's name here when that is another than the cloud's).
//   - A file new or changed since then goes up, and one removed since then is removed from the cloud.
//   - Everything else follows the cloud: a file is written, renamed or deleted here.
//   - Of an edit and a removal of one template, the edit stays.
// The copy belongs to the home, so a second Beutl on it that has not synced for a while compares with what the first
// one synced, and takes a template removed elsewhere for removed, not for new.
//
// The requests keep the index from ever naming a part that is not there: a part goes up before the index names it, and
// is deleted after the index dropped it. They are made one at a time.
//
// A package's templates are in folders of their own under <home>/templates. Only the top level is read and written, so
// they are never uploaded, replaced or removed.
internal sealed partial class SettingsSyncTemplatesDocument : SettingsSyncCompositeDocument
{
    public const string DocumentName = "templates";

    internal const string PartNamePrefix = "tpl-";
    internal const string EntriesProperty = "entries";
    internal const string ObjectKeyPrefix = "object/";
    internal const string NodeKeyPrefix = "node/";
    internal const string NameProperty = "name";
    internal const string HashProperty = "hash";
    internal const string DocumentProperty = "document";

    // The hash of the file a part was made from, when the part is that file without its preview.
    internal const string SourceHashProperty = "sourceHash";

    // Only in the home's copy: the name the template's file has here, when it is another than the entry's.
    internal const string FileProperty = "file";
    internal const string TextProperty = "text";

    // Events of one save come in a burst, and a file is often written in several steps.
    private static readonly TimeSpan s_watchDelay = TimeSpan.FromMilliseconds(500);

    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncTemplatesDocument>();
    private readonly TemplateFolder _objects;
    private readonly TemplateFolder _nodes;
    private readonly bool _watch;
    private readonly object _gate = new();
    private readonly List<FileSystemWatcher> _watchers = [];

    // The template files as this process saw them when it last synced, with what it wrote since. Null when it has not
    // synced, or when its last sync failed. Guarded by _gate, as the fields below.
    private Dictionary<string, FileStamp>? _seen;
    private bool _syncing;
    private bool _checkQueued;
    private bool _changedWhileSyncing;
    private bool _disposed;

    // watch is off in tests, which tell the document of a change themselves: a watcher would start cycles of its own.
    public SettingsSyncTemplatesDocument(
        string objectTemplatesDirectory,
        string nodeTemplatesDirectory,
        bool watch = true
    )
    {
        _objects = new TemplateFolder(Path.GetFullPath(objectTemplatesDirectory), IsObject: true);
        _nodes = new TemplateFolder(Path.GetFullPath(nodeTemplatesDirectory), IsObject: false);
        _watch = watch;
    }

    public override string Name => DocumentName;

    public override string PartPrefix => PartNamePrefix;

    public override void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (FileSystemWatcher watcher in _watchers)
                watcher.Dispose();

            _watchers.Clear();
        }
    }

    // The names, sizes and times of the template files against those of the last sync: nothing is read or hashed.
    public override bool HasLocalChanges()
    {
        Dictionary<string, FileStamp> now = [];
        foreach (TemplateFolder folder in (TemplateFolder[])[_objects, _nodes])
        {
            foreach (FileInfo file in folder.EnumerateFiles())
                now[file.FullName] = FileStamp.Of(file);
        }

        lock (_gate)
        {
            return _seen is null
                || _seen.Count != now.Count
                || now.Any(pair => !_seen.TryGetValue(pair.Key, out FileStamp seen) || seen != pair.Value);
        }
    }

    // Asks whether the files changed, and if so asks for a cycle. A watcher calls it some time after an event; a change
    // it misses is found by the next cycle's own question.
    internal void CheckForLocalChanges()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            // The sync that runs may be the one writing the files. It asks again when it has ended.
            if (_syncing)
            {
                _changedWhileSyncing = true;
                return;
            }
        }

        try
        {
            if (HasLocalChanges())
                OnLocalChangeSuspected();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not check the template folders for changes.");
        }
    }

    public override async Task<SettingsSyncCompositeResult> SyncAsync(
        SettingsSyncCompositeSession session,
        CancellationToken cancellationToken
    )
    {
        lock (_gate)
            _syncing = true;

        try
        {
            StartWatching();
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    return await SyncOnceAsync(session, cancellationToken).ConfigureAwait(false);
                }
                // Another environment wrote the index since it was read here. The parts that went up stay, and the next
                // attempt finds them there.
                catch (SettingsSyncException ex)
                    when (ex.Kind == SettingsSyncErrorKind.Conflict
                        && ex.Document == DocumentName
                        && attempt < SettingsSyncService.MaxConflictRetries
                    ) { }
            }
        }
        catch
        {
            // What this process last saw no longer tells what it synced.
            lock (_gate)
                _seen = null;

            throw;
        }
        finally
        {
            bool changed;
            lock (_gate)
            {
                _syncing = false;
                changed = _changedWhileSyncing;
                _changedWhileSyncing = false;
            }

            if (changed)
                QueueCheck();
        }
    }

    private async Task<SettingsSyncCompositeResult> SyncOnceAsync(
        SettingsSyncCompositeSession session,
        CancellationToken cancellationToken
    )
    {
        SettingsSyncRemoteDocument? remote = await session.ReadAsync(cancellationToken).ConfigureAwait(false);
        // Turning sync on starts from nothing: what this home synced before it was turned off tells no edit from then.
        Dictionary<string, TemplateEntry> home = session.IsEnabling
            ? new Dictionary<string, TemplateEntry>(StringComparer.Ordinal)
            : TemplateEntry.ReadAll(session.ReadSynced(), out _);
        TemplateScan scan = ScanFiles(home);
        var pass = new SyncPass(this, session, scan, home, remote, cancellationToken);
        pass.Decide();

        // Upload: the parts first, then the index that names them.
        await pass.UploadPartsAsync().ConfigureAwait(false);
        long revision = await pass.WriteIndexAsync().ConfigureAwait(false);

        try
        {
            // Removal: the index dropped them above, so their parts can go now.
            await pass.DeletePartsAsync().ConfigureAwait(false);
            // Download: a part first, then its file.
            session.EnsureCurrent();
            await pass.FollowCloudAsync().ConfigureAwait(false);
        }
        catch
        {
            // What was done stays done, also when the app is closing. Without it in the home's copy, a file written
            // above would count as changed here at the next sync, and go up over a newer one from another environment.
            pass.TryKeep(revision);
            throw;
        }

        session.WriteSynced(revision, pass.BuildHomeCopy(), pass.TooLarge, pass.OverLimit);
        lock (_gate)
            _seen = scan.Stamps;

        return new SettingsSyncCompositeResult(revision, pass.Applied);
    }

    // Watches the template folders that exist and are not watched yet. Each sync calls it, so a folder made later is
    // watched from the sync after that.
    internal void StartWatching()
    {
        if (!_watch)
            return;

        lock (_gate)
        {
            if (_disposed)
                return;

            foreach (TemplateFolder folder in (TemplateFolder[])[_objects, _nodes])
            {
                // A missing folder is never made here. To the scan a folder that is gone tells nothing of its templates,
                // while an empty one tells that all of them were removed, which a sync would then do in the cloud.
                if (
                    !Directory.Exists(folder.Root)
                    || _watchers.Exists(watcher =>
                        string.Equals(watcher.Path, folder.Root, StringComparison.OrdinalIgnoreCase)
                    )
                )
                {
                    continue;
                }

                try
                {
                    // The top level only: a package's folder is not synced.
                    var watcher = new FileSystemWatcher(folder.Root, "*.json")
                    {
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                        IncludeSubdirectories = false,
                    };
                    watcher.Created += OnFileEvent;
                    watcher.Changed += OnFileEvent;
                    watcher.Deleted += OnFileEvent;
                    watcher.Renamed += OnFileEvent;
                    // Events were lost, so anything may have changed.
                    watcher.Error += OnWatcherError;
                    watcher.EnableRaisingEvents = true;
                    _watchers.Add(watcher);
                }
                catch (Exception ex)
                {
                    // The cycles still ask by themselves, when the main window becomes active and every ten minutes.
                    _logger.LogWarning(ex, "Could not watch the template folder {Path}.", folder.Root);
                }
            }
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e) => QueueCheck();

    private void OnWatcherError(object sender, ErrorEventArgs e) => QueueCheck();

    private void QueueCheck()
    {
        lock (_gate)
        {
            if (_disposed || _checkQueued)
                return;

            _checkQueued = true;
        }

        _ = Task.Delay(s_watchDelay)
            .ContinueWith(
                _ =>
                {
                    lock (_gate)
                        _checkQueued = false;

                    CheckForLocalChanges();
                },
                TaskScheduler.Default
            );
    }

    // A part's content: the file's text and nothing else.
    internal static JsonObject PartContent(string text) => new() { ["schema"] = Schema, [TextProperty] = text };

    internal static bool TryReadPartText(JsonObject content, [NotNullWhen(true)] out string? text)
    {
        text = null;
        return IsSupported(content) && content[TextProperty] is JsonValue value && value.TryGetValue(out text);
    }
}
