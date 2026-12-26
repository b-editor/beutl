using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.SettingsSync;

// One attempt of a sync: what it decides for each template, and the requests and file writes that follow from it.
internal sealed partial class SettingsSyncTemplatesDocument
{
    private enum PartOutcome
    {
        Written,
        TooLarge,
        OverLimit,
        Unsupported,
    }

    // A file to send. Cloud is the entry the index has for it, if one.
    private sealed record Upload(string Key, LocalTemplate Local, string Name, TemplateEntry? Cloud);

    // A template to take out of the cloud, with the parts that hold it.
    private sealed record Removal(string Key, string[] Parts);

    // A template that becomes what the cloud has: written or renamed, or with no entry there, deleted.
    private sealed record Follow(string Key, TemplateEntry? Cloud, LocalTemplate? Local);

    private sealed class SyncPass
    {
        private readonly SettingsSyncCompositeSession _session;
        private readonly TemplateScan _scan;
        private readonly CancellationToken _cancellationToken;
        private readonly ILogger _logger;

        // The index: a copy of the cloud's, patched, so that what this build does not know stays as it is.
        private readonly JsonObject _content;
        private readonly JsonObject _entries;
        private readonly Dictionary<string, TemplateEntry> _cloud;
        private readonly HashSet<string> _unreadable;

        // The entries this home kept at its last sync, and what it keeps after this one.
        private readonly IReadOnlyDictionary<string, TemplateEntry> _base;
        private readonly Dictionary<string, TemplateEntry> _home;
        private readonly List<Upload> _uploads = [];
        private readonly List<Removal> _removals = [];
        private readonly List<Follow> _follows = [];
        private readonly List<(string Key, TemplateEntry Entry)> _uploaded = [];
        private long? _revision;
        private bool _indexChanged;
        private bool _limitReached;

        public SyncPass(
            SettingsSyncTemplatesDocument document,
            SettingsSyncCompositeSession session,
            TemplateScan scan,
            IReadOnlyDictionary<string, TemplateEntry> home,
            SettingsSyncRemoteDocument? remote,
            CancellationToken cancellationToken
        )
        {
            _session = session;
            _scan = scan;
            _cancellationToken = cancellationToken;
            _logger = document._logger;
            _revision = remote?.Revision;
            _content = CopyOrCreate(remote?.Content);
            _entries = GetOrAddObject(_content, EntriesProperty);
            _cloud = TemplateEntry.ReadAll(_content, out _unreadable);
            _base = home;
            _home = new Dictionary<string, TemplateEntry>(home, StringComparer.Ordinal);
            TooLarge = scan.Oversized;
        }

        // Templates that are only here because no part takes them, even without their preview.
        public int TooLarge { get; private set; }

        // Templates that are only here because the server keeps no more parts.
        public int OverLimit { get; private set; }

        // False when something could not be written here, so that the next cycle tries again though nothing changed.
        public bool Applied { get; private set; } = true;

        public void Decide()
        {
            var keys = new SortedSet<string>(_scan.Templates.Keys, StringComparer.Ordinal);
            keys.UnionWith(_base.Keys);
            keys.UnionWith(_cloud.Keys);
            foreach (string key in keys)
            {
                // An entry a newer build wrote in a way this one cannot read: its template stays as it is, here and
                // in the cloud.
                if (_unreadable.Contains(key) || !TryParseKey(key, out _, out string? rest))
                    continue;

                Decide(key, rest);
            }
        }

        private void Decide(string key, string rest)
        {
            TemplateFolder folder = _scan.FolderOf(key);
            FolderScan files = _scan.Of(folder);
            LocalTemplate? local = _scan.Templates.GetValueOrDefault(key);
            TemplateEntry? cloud = _cloud.GetValueOrDefault(key);
            TemplateEntry? home = _base.GetValueOrDefault(key);
            // Without the folder nothing tells that a template was removed here: what the cloud has comes back.
            if (!files.Exists)
            {
                home = null;
                _home.Remove(key);
            }

            if (local is null)
            {
                DecideWithoutFile(key, rest, folder, files, home, cloud);
                return;
            }

            // The name the template has: a file still named as this home named it keeps the name the cloud knows.
            string name = home is not null && local.Name == home.LocalName ? home.Name : local.Name;
            if (cloud is not null && cloud.HasTextOf(local) && cloud.Name == name)
            {
                _home[key] = cloud.WithFile(local.Name);
                return;
            }

            bool changed = home is null || !home.HasTextOf(local) || home.Name != name;
            // Turning sync on with "use the cloud's": the cloud's text replaces another one here.
            bool cloudDecides = cloud is not null && _session.EnableChoice == SettingsSyncEnableChoice.UseCloud;
            if (changed && !cloudDecides)
            {
                _uploads.Add(new Upload(key, local, name, cloud));
                return;
            }

            // The choice outlasts a download that does not come about, such as of a part that is being replaced, or
            // over a file another program holds open. The file as it is now is what this home keeps: to the next sync
            // it is then not changed, and still follows the cloud.
            if (changed)
                _home[key] = TemplateEntry.Create(cloud!.Name, local.Hash, cloud.Document, null).WithFile(local.Name);

            _follows.Add(new Follow(key, cloud, local));
        }

        private void DecideWithoutFile(
            string key,
            string rest,
            TemplateFolder folder,
            FolderScan files,
            TemplateEntry? home,
            TemplateEntry? cloud
        )
        {
            // A file that could not be read may be this template: an object template's file tells its id only when it
            // is read. The template is decided when the file can be read again.
            bool unsure = folder.IsObject
                ? files.Busy.Count > 0 || (home is not null && files.Unknown.Contains(home.LocalName))
                : files.Busy.Contains(rest) || files.Unknown.Contains(rest);
            if (unsure)
                return;

            if (home is not null && (cloud is null || (cloud.Hash == home.Hash && cloud.Name == home.Name)))
            {
                // Removed here since the last sync. The index is written even when it no longer has the entry, as after
                // a removal that was interrupted: the write fails when another environment added the template again in
                // the meantime, and its part is then not deleted.
                _entries.Remove(key);
                _indexChanged = true;
                string[] parts =
                    cloud is null || cloud.Document == home.Document
                        ? [home.Document]
                        : [home.Document, cloud.Document];
                _removals.Add(new Removal(key, parts));
                return;
            }

            if (cloud is not null)
            {
                // New in the cloud. Or removed here but changed elsewhere since: the change is kept.
                _home.Remove(key);
                _follows.Add(new Follow(key, cloud, null));
            }
        }

        // The parts first, then the index that names them (WriteIndexAsync).
        public async Task UploadPartsAsync()
        {
            if (_revision is null)
            {
                // The index before the first part, still empty: a server that counts the parts with every other
                // document could otherwise take the parts and have no place left for the index that names them.
                _revision = await _session
                    .WriteAsync(
                        null,
                        new JsonObject { ["schema"] = Schema, [EntriesProperty] = new JsonObject() },
                        _cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            foreach (Upload upload in _uploads)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (await UploadAsync(upload).ConfigureAwait(false) is not { } entry)
                    continue;

                _entries[upload.Key] = entry.ToIndexJson();
                _indexChanged = true;
                _uploaded.Add((upload.Key, entry.WithFile(upload.Local.Name)));
            }
        }

        // The entry the index gets for the file, or null when the file stays here only.
        private async Task<TemplateEntry?> UploadAsync(Upload upload)
        {
            LocalTemplate local = upload.Local;
            // Only the name changed: the part stays as it is.
            if (upload.Cloud is { } cloud && cloud.HasTextOf(local))
                return cloud.WithName(upload.Name);

            string text = local.Text;
            string? sourceHash = null;
            if (!Fits(text))
            {
                // Without its preview image, which a template works without.
                if (!local.Folder.IsObject || !TryRemovePreview(text, out string? smaller) || !Fits(smaller))
                {
                    TooLarge++;
                    return null;
                }

                text = smaller;
                sourceHash = local.Hash;
            }

            bool exists = upload.Cloud is not null;
            // The server answered that it keeps no more: the rest is not sent only to be refused.
            if (!exists && _limitReached)
            {
                OverLimit++;
                return null;
            }

            string part = upload.Cloud?.Document ?? PartName(upload.Key);
            switch (await PutPartAsync(part, text, exists).ConfigureAwait(false))
            {
                case PartOutcome.TooLarge:
                    TooLarge++;
                    return null;
                case PartOutcome.OverLimit:
                    _limitReached = true;
                    OverLimit++;
                    return null;
                case PartOutcome.Unsupported:
                    return null;
                default:
                    return TemplateEntry.Create(upload.Name, HashOf(text), part, sourceHash);
            }
        }

        private async Task<PartOutcome> PutPartAsync(string name, string text, bool exists)
        {
            JsonObject content = PartContent(text);
            for (int attempt = 0; ; attempt++)
            {
                long? revision = null;
                if (exists)
                {
                    SettingsSyncRemoteDocument? remote = await _session
                        .ReadPartAsync(name, _cancellationToken)
                        .ConfigureAwait(false);
                    if (remote is not null)
                    {
                        // A newer build's part is left alone, as a document of a newer format is.
                        if (!IsSupported(remote.Content))
                        {
                            _logger.LogWarning("The part {Part} is in a newer format and is not replaced.", name);
                            return PartOutcome.Unsupported;
                        }

                        if (TryReadPartText(remote.Content, out string? current) && current == text)
                            return PartOutcome.Written;

                        revision = remote.Revision;
                    }
                }

                try
                {
                    await _session.WritePartAsync(name, revision, content, _cancellationToken).ConfigureAwait(false);
                    return PartOutcome.Written;
                }
                catch (SettingsSyncException ex) when (ex.Kind == SettingsSyncErrorKind.Conflict)
                {
                    // The part is there after all, such as one that a server which cannot delete a document kept, or it
                    // changed since it was read. Read it and write over it.
                    if (attempt >= SettingsSyncService.MaxConflictRetries)
                        throw new SettingsSyncException(SettingsSyncErrorKind.Conflict, DocumentName, ex);

                    exists = true;
                }
                // Neither stops the document: this one template stays here, and the others still sync.
                catch (SettingsSyncException ex) when (ex.Kind == SettingsSyncErrorKind.TooLarge)
                {
                    return PartOutcome.TooLarge;
                }
                catch (SettingsSyncException ex) when (ex.Kind == SettingsSyncErrorKind.DocumentLimitReached)
                {
                    return PartOutcome.OverLimit;
                }
            }
        }

        // Returns the index's revision. From here on this home keeps what went up.
        public async Task<long> WriteIndexAsync()
        {
            long revision = _revision!.Value;
            if (_indexChanged)
            {
                revision = await _session
                    .WriteAsync(revision, (JsonObject)_content.DeepClone(), _cancellationToken)
                    .ConfigureAwait(false);
                _revision = revision;
            }

            foreach ((string key, TemplateEntry entry) in _uploaded)
                _home[key] = entry;

            return revision;
        }

        // After the index dropped them. A removal stays in the home's copy until its part is gone, so that one that was
        // interrupted is finished by the next sync.
        public async Task DeletePartsAsync()
        {
            foreach (Removal removal in _removals)
            {
                foreach (string part in removal.Parts)
                    await _session.DeletePartAsync(part, _cancellationToken).ConfigureAwait(false);

                _home.Remove(removal.Key);
            }
        }

        public async Task FollowCloudAsync()
        {
            foreach (Follow follow in _follows)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                // Nothing is written here for an account that has signed out since.
                _session.EnsureCurrent();
                try
                {
                    if (follow.Cloud is null)
                        DeleteFile(follow.Key, follow.Local!);
                    else
                        await DownloadAsync(follow.Key, follow.Cloud, follow.Local).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Such as a file that another program holds open. The next cycle tries again.
                    _logger.LogWarning(ex, "Could not write a synced template here; the next cycle tries again.");
                    Applied = false;
                }
            }
        }

        // The cloud no longer has the template.
        private void DeleteFile(string key, LocalTemplate local)
        {
            // Edited since it was read: the next sync sees that edit, and sends the template again.
            if (!IsAsRead(local))
                return;

            File.Delete(local.Path);
            _scan.Stamps.Remove(local.Path);
            _scan.Of(local.Folder).Names.Remove(local.Name);
            _home.Remove(key);
        }

        // The part first, then the file.
        private async Task DownloadAsync(string key, TemplateEntry cloud, LocalTemplate? local)
        {
            TemplateFolder folder = _scan.FolderOf(key);
            FolderScan files = _scan.Of(folder);
            // The index is another environment's word: a name from it only ever becomes a bare file name here.
            string desired = ToFileName(cloud.Name);
            if (!folder.IsObject && !string.Equals(desired, cloud.Name, StringComparison.Ordinal))
            {
                // A node template's name is its file's name, so one that is no file name here cannot be kept here.
                _logger.LogWarning(
                    "The node template of the part {Part} has a name that is no file name here.",
                    cloud.Document
                );
                return;
            }

            string? text = null;
            if (local is null || !cloud.HasTextOf(local))
            {
                SettingsSyncRemoteDocument? part = await _session
                    .ReadPartAsync(cloud.Document, _cancellationToken)
                    .ConfigureAwait(false);
                // The answer may come after another account signed in, and the folders are the home's.
                _session.EnsureCurrent();
                if (
                    part is null
                    || !TryReadPartText(part.Content, out text)
                    || !string.Equals(HashOf(text), cloud.Hash, StringComparison.Ordinal)
                )
                {
                    // Not the text the index names: the part is missing, from a newer build, or being replaced right
                    // now. The index changes when that is done, and the cycle after that reads the part again. Until
                    // then another try would read the same, so the pass still counts as applied.
                    _logger.LogWarning(
                        "The part {Part} does not hold the text the index names; it is not written here.",
                        cloud.Document
                    );
                    return;
                }
            }

            if (local is null)
            {
                if (WriteNew(folder, files, desired, text!) is { } written)
                    _home[key] = cloud.WithFile(written);

                return;
            }

            // Edited since it was read: the next sync sees that edit.
            if (!IsAsRead(local))
                return;

            if (text is not null)
            {
                WriteFile(local.Path, text, overwrite: true);
                _scan.Stamps[local.Path] = FileStamp.Of(local.Path);
            }

            // Kept before the rename, which may fail: the file holds the cloud's text either way.
            _home[key] = cloud.WithFile(local.Name);
            if (
                string.Equals(local.Name, desired, StringComparison.Ordinal)
                || (
                    files.Names.Contains(desired)
                    && !string.Equals(local.Name, desired, StringComparison.OrdinalIgnoreCase)
                )
            )
            {
                // Named as the cloud names it, or that name belongs to another file: this one keeps its own.
                return;
            }

            string target = folder.FilePath(desired);
            try
            {
                File.Move(local.Path, target);
            }
            catch (IOException)
            {
                // The name was taken after all.
                return;
            }

            _scan.Stamps.Remove(local.Path);
            _scan.Stamps[target] = FileStamp.Of(target);
            files.Names.Remove(local.Name);
            files.Names.Add(desired);
            _home[key] = cloud.WithFile(desired);
        }

        // Returns the name the file got, or null when it was not written.
        private string? WriteNew(TemplateFolder folder, FolderScan files, string desired, string text)
        {
            for (int number = 1; ; number++)
            {
                // As the template service names a template whose name is taken.
                string name = number == 1 ? desired : $"{desired} ({number})";
                string path = folder.FilePath(name);
                bool taken = files.Names.Contains(name);
                if (!taken)
                {
                    try
                    {
                        WriteFile(path, text, overwrite: false);
                    }
                    catch (IOException) when (File.Exists(path))
                    {
                        // Taken since the folder was read.
                        files.Names.Add(name);
                        taken = true;
                    }
                }

                if (!taken)
                {
                    files.Names.Add(name);
                    _scan.Stamps[path] = FileStamp.Of(path);
                    return name;
                }

                // A node template's name is its key: under another name it would be another template.
                if (!folder.IsObject)
                {
                    _logger.LogWarning(
                        "A file already has the name of the node template of the part {Part}.",
                        PartName(folder.KeyPrefix + desired)
                    );
                    return null;
                }
            }
        }

        private static bool IsAsRead(LocalTemplate local)
        {
            var file = new FileInfo(local.Path);
            return file.Exists && FileStamp.Of(file) == local.Stamp;
        }

        // What was done stays done, though the pass failed after it.
        public void TryKeep(long revision)
        {
            try
            {
                _session.WriteSynced(revision, BuildHomeCopy(), TooLarge, OverLimit);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not keep what the interrupted sync of the templates had done.");
            }
        }

        public JsonObject BuildHomeCopy()
        {
            var entries = new JsonObject();
            foreach ((string key, TemplateEntry entry) in _home.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                entries[key] = entry.ToHomeJson();

            return new JsonObject { ["schema"] = Schema, [EntriesProperty] = entries };
        }
    }
}
