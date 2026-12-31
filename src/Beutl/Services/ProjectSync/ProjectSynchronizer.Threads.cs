using System.Text.Json;
using Beutl.Agents;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.ProjectSync;

// The threads of a project go along with it, too. Each one counts its changes by itself, so nobody has to choose between two of them:
// where both computers have gone on with a conversation, there are two from then on (ThreadMerge).
internal sealed partial class ProjectSynchronizer
{
    // How a transcript names files that were sent with messages, when it is on its way: by their contents, by their place in the folder of the
    // project, or by where they are on a computer that does not give them away.
    private const string SentFile = $"{RemoteComputerProjectVersion.Scheme}:";
    private const string SentProjectFile = $"{SentFile}project/";
    private const string SentElsewhere = $"{SentFile}elsewhere/";

    private static bool IsThreadFailure(Exception exception) => exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidDataException;

    // ---- as they are here

    // Counts a change for each thread that is not as it was the last time. Under entry.Files.
    private async Task<IReadOnlyDictionary<Guid, SyncedThread>> LookAtThreadsAsync(SyncedProject info, CancellationToken cancellationToken)
    {
        if (_services.Threads is not { } store || info.File is not { } file) return info.Threads;

        try
        {
            var threads = new Dictionary<Guid, SyncedThread>();
            foreach ((AgentThreadMetadata thread, string written) in await store.ListStampsAsync(file, cancellationToken).ConfigureAwait(false))
            {
                SyncedThread? known = info.Threads.GetValueOrDefault(thread.Id);
                // Nothing has been said in it yet.
                if (known is null && written.Length == 0) continue;

                string stamp = $"{written}/{ThreadMerge.GetHash(AgentThreadStore.WithoutOwn(thread), "")}";
                if (known is { IsDeleted: false } && known.Stamp == stamp)
                {
                    threads[thread.Id] = known;
                    continue;
                }

                (SharedThread read, _, _, _) = await ReadThreadAsync(store, info, thread, cancellationToken).ConfigureAwait(false);
                string hash = read.State.Hash;
                threads[thread.Id] = known is { IsDeleted: false } && (known.Read == hash || known.Read.Length == 0)
                    ? known with { Read = hash, Stamp = stamp }
                    : new SyncedThread(known?.Origin ?? info.Copy, info.Copy, ProjectChanges.Add(known?.Changes ?? new Dictionary<string, long>(), info.Copy), hash, hash, stamp);
            }

            foreach ((Guid id, SyncedThread known) in info.Threads.Where(known => !threads.ContainsKey(known.Key)))
                threads[id] = known.IsDeleted ? known : new SyncedThread(known.Origin, info.Copy, ProjectChanges.Add(known.Changes, info.Copy), "");
            return threads;
        }
        catch (Exception ex) when (IsThreadFailure(ex))
        {
            _logger.LogWarning(ex, "Could not read the threads of a project. File: {File}", file);
            return info.Threads;
        }
    }

    private static bool AreSameThreads(IReadOnlyDictionary<Guid, SyncedThread> first, IReadOnlyDictionary<Guid, SyncedThread> second)
        => first.Count == second.Count && first.All(thread => second.GetValueOrDefault(thread.Key) == thread.Value);

    // The thread as every computer has it, with the files of its messages by the hashes of their contents, and with the names that they have here.
    // Files are those that can be given from here. Expected are those that are not here: still on their way, or not to be had so far.
    private async Task<(SharedThread Thread, IReadOnlyDictionary<string, RemoteContentFile> Files, IReadOnlyCollection<RemoteContent> Expected,
        IReadOnlyCollection<string> Names)> ReadThreadAsync(AgentThreadStore store, SyncedProject info, AgentThreadMetadata thread, CancellationToken cancellationToken)
    {
        string file = info.File!;
        string transcript = AgentSharedTranscript.Create(await store.ReadLinesAsync(file, thread.Id, cancellationToken).ConfigureAwait(false));
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new Dictionary<string, RemoteContentFile>(StringComparer.Ordinal);
        var expected = new List<RemoteContent>();
        string folder = Path.GetDirectoryName(file)!;
        IReadOnlyCollection<string> paths = AgentSharedTranscript.FindFiles(transcript);
        foreach (string path in paths)
        {
            string place = ThreadFilePaths.Resolve(path);
            if (path.StartsWith(SentElsewhere, StringComparison.Ordinal)) names[path] = path[SentElsewhere.Length..];
            else if (!Path.IsPathFullyQualified(place)) continue;
            else if (Serialization.SharedMediaFolders.IsBelow(folder, place)) names[path] = SentProjectFile + Path.GetRelativePath(folder, place).Replace(Path.DirectorySeparatorChar, '/');
            else if (CanSend(store, place) && await ReadSentAsync(place).ConfigureAwait(false) is { } content)
            {
                names[path] = GetName(content, place);
                files[content.Sha256] = new RemoteContentFile(content, place);
            }
            else if (FindExpected(info, place) is { } awaited)
            {
                names[path] = GetName(awaited, place);
                expected.Add(awaited);
            }
        }

        string shared = AgentSharedTranscript.Rename(transcript, names.GetValueOrDefault);
        AgentThreadMetadata details = AgentThreadStore.WithoutOwn(thread);
        return (new SharedThread(new SyncedThread("", "", new Dictionary<string, long>(), ThreadMerge.GetHash(details, shared)), details, shared), files, expected, paths);

        static string GetName(RemoteContent content, string path) => $"{SentFile}{content.Sha256}{Path.GetExtension(path).ToLowerInvariant()}";

        async Task<RemoteContent?> ReadSentAsync(string path)
        {
            try
            {
                return File.Exists(path) ? await _services.Hashes.GetAsync(path, cancellationToken).ConfigureAwait(false) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    // The contents of a file of a message that is not at its place, when it is to come there from a computer or did not come from one.
    private static RemoteContent? FindExpected(SyncedProject info, string place)
        => info.Partners.Values.Select(partner => partner.Media.GetValueOrDefault(place) ?? partner.Missed.GetValueOrDefault(place)?.Content)
            .FirstOrDefault(content => content is not null);

    // The files that the conversations about a project name. Null when nobody can tell.
    private async Task<IReadOnlySet<string>?> FindNamedFilesAsync(SyncedProject info)
    {
        if (_services.Threads is not { } store || info.File is not { } file) return null;

        try
        {
            var named = new HashSet<string>(SyncedFiles.PathComparer);
            foreach (AgentThreadMetadata thread in await store.ListAsync(file, _closing.Token).ConfigureAwait(false))
            {
                IReadOnlyList<string> lines = await store.ReadLinesAsync(file, thread.Id, _closing.Token).ConfigureAwait(false);
                named.UnionWith(AgentSharedTranscript.FindFiles(string.Join('\n', lines)).Select(path => ThreadFilePaths.Resolve(path)));
            }

            return named;
        }
        catch (Exception ex) when (IsThreadFailure(ex))
        {
            _logger.LogWarning(ex, "Could not read the threads of a project. File: {File}", file);
            return null;
        }
    }

    // Pictures, and what was pasted. Whatever else the user has sent stays where it is.
    private static bool CanSend(AgentThreadStore store, string path)
        => Serialization.SharedMediaFolders.IsBelow(store.SharedAttachments, path)
            || Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp";

    // ---- as the one that gives them

    // The threads for a computer that has some of them, by their hashes. Null when there are none.
    private async Task<(RemoteComputerProjectThreads Threads, IReadOnlyList<RemoteContentFile> Files)?> ExportThreadsAsync(
        SyncedProject info, IReadOnlyDictionary<Guid, string>? known, CancellationToken cancellationToken)
    {
        if (known is null || info.Threads.Count == 0 || _services.Threads is not { } store || info.File is not { } file) return null;

        try
        {
            Dictionary<Guid, AgentThreadMetadata> all = (await store.ListAsync(file, cancellationToken).ConfigureAwait(false)).ToDictionary(thread => thread.Id);
            var threads = new List<RemoteComputerProjectThread>();
            var files = new Dictionary<string, RemoteContentFile>(StringComparer.Ordinal);
            foreach ((Guid id, SyncedThread state) in info.Threads)
            {
                var thread = new RemoteComputerProjectThread(id, state.Changes, state.Hash, state.Origin, state.Owner);
                if (!state.IsDeleted && known.GetValueOrDefault(id) != state.Hash && all.TryGetValue(id, out AgentThreadMetadata? details))
                {
                    (SharedThread read, IReadOnlyDictionary<string, RemoteContentFile> sent, IReadOnlyCollection<RemoteContent> expected, _) =
                        await ReadThreadAsync(store, info, details, cancellationToken).ConfigureAwait(false);
                    // The other computer asks for all of them, and gets those that are here.
                    RemoteContent[] named = [.. sent.Values.Select(file => file.Content).Concat(expected).DistinctBy(content => content.Sha256)];
                    thread = thread with
                    {
                        Details = JsonSerializer.SerializeToElement(read.Details, AgentTimelineJson.Options),
                        Transcript = read.Transcript,
                        Files = named.Length > 0 ? named : null,
                    };
                    foreach ((string hash, RemoteContentFile content) in sent) files[hash] = content;
                }

                threads.Add(thread);
            }

            var computers = new Dictionary<string, string>(info.Computers) { [info.Copy] = _services.ComputerName };
            return (new RemoteComputerProjectThreads(threads, computers), [.. files.Values]);
        }
        catch (Exception ex) when (IsThreadFailure(ex))
        {
            _logger.LogWarning(ex, "Could not give the threads of a project to another computer. File: {File}", file);
            return null;
        }
    }

    // ---- as the one that gets them

    // What is here of each thread, for the other computer to leave out. Null where there are no threads.
    private Dictionary<Guid, string>? FindKnownThreads(Entry entry)
        => _services.Threads is null ? null : entry.Info.Threads.Take(MaxKnownThreads).ToDictionary(thread => thread.Key, thread => thread.Value.Hash);

    // It belongs to a message, and not to an earlier version of the project.
    private bool IsSentFile(string path) => _services.Threads is { } store && Serialization.SharedMediaFolders.IsBelow(store.SharedAttachments, path);

    private bool LacksThreads(SyncedProject project, SyncedPartner partner)
        => _services.Threads is not null && partner.State?.Threads is { } threads && threads != ThreadMerge.GetHash(project.Threads) && threads != partner.SeenThreads
            && threads != partner.Parts?.Threads;

    // Makes the threads of the project the same as those of another computer. Nobody has them open meanwhile. Under entry.Files. True when
    // something was there to be taken in.
    private async Task<bool> TakeInThreadsAsync(Entry entry, RemotePublicKey computer)
    {
        if (entry.Info.Partners.GetValueOrDefault(computer.Value)?.Parts is not { Threads: { } told } parts || entry.Info.File is not { } file || _services.Threads is not { } store)
            return false;

        string path = _files.GetTranscriptsPath(entry.Id, computer);
        if (parts.Transcripts is not null && !File.Exists(path)) return false;

        bool isAgain = false;
        try
        {
            if (parts.Transcripts is not null)
            {
                RemoteComputerProjectThreads theirs = await ProjectVersionFile.ReadThreadsAsync(path, _closing.Token).ConfigureAwait(false);
                await MergeThreadsAsync(entry, computer, store, file, theirs).ConfigureAwait(false);
                lock (_gate) entry.Failures.Remove((computer, nameof(SyncedParts.Threads)));
            }
        }
        catch (Exception ex) when (IsThreadFailure(ex))
        {
            _logger.LogWarning(ex, "The threads of another computer could not be taken in. File: {File}", file);
            isAgain = ex is IOException or UnauthorizedAccessException && IsForAnotherTime(entry, computer, nameof(SyncedParts.Threads));
        }

        Change(entry, project => project.With(computer.Value, partner => partner with
        {
            SeenThreads = isAgain ? partner.SeenThreads : told,
            Parts = partner.Parts is { } left && left.Threads == told ? Without(left with { Threads = null, Transcripts = null }) : partner.Parts,
        }));
        Delete(path);
        return true;
    }

    private async Task MergeThreadsAsync(Entry entry, RemotePublicKey computer, AgentThreadStore store, string file, RemoteComputerProjectThreads theirs)
    {
        IReadOnlyDictionary<Guid, SyncedThread> here = await LookAtThreadsAsync(entry.Info, _closing.Token).ConfigureAwait(false);
        Dictionary<Guid, AgentThreadMetadata> all = (await store.ListAsync(file, _closing.Token).ConfigureAwait(false)).ToDictionary(thread => thread.Id);
        var sent = new Dictionary<string, RemoteContentFile>(StringComparer.Ordinal);
        var own = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, string> computers = new(theirs.Computers) { [entry.Info.Copy] = _services.ComputerName };
        foreach ((string copy, string name) in entry.Info.Computers) computers.TryAdd(copy, name);

        IReadOnlyList<ThreadChange> changes = await ThreadMerge.MergeAsync(
            here, theirs.Threads.ToDictionary(thread => thread.Id, Import),
            async id =>
            {
                if (!all.TryGetValue(id, out AgentThreadMetadata? thread)) return null;

                (SharedThread read, IReadOnlyDictionary<string, RemoteContentFile> files, _, IReadOnlyCollection<string> names) =
                    await ReadThreadAsync(store, entry.Info, thread, _closing.Token).ConfigureAwait(false);
                foreach ((string hash, RemoteContentFile content) in files) sent[hash] = content;
                own.UnionWith(names);
                return read;
            }, computers).ConfigureAwait(false);

        var coming = new Dictionary<string, RemoteContent>(SyncedFiles.PathComparer);
        ILookup<string, RemoteContent> contents = theirs.Threads.SelectMany(thread => thread.Files ?? []).ToLookup(content => content.Sha256);
        var applied = new List<AgentSharedChange>();
        foreach (ThreadChange change in changes)
        {
            if (change.Thread.State.IsDeleted) applied.Add(new AgentSharedChange(change.Id, null));
            else if (change.Thread.Details is { } details) applied.Add(new AgentSharedChange(change.Id, details, change.Thread.Transcript is { } transcript ? Localize(transcript) : null, change.Former));
        }

        if (applied.Count > 0) await store.TakeSharedAsync(file, applied, _services.ComputerName, _services.ThreadPermission, _closing.Token).ConfigureAwait(false);
        Change(entry, project =>
        {
            var threads = new Dictionary<Guid, SyncedThread>(here);
            foreach (ThreadChange change in changes) threads[change.Id] = change.Thread.State;
            return (project with { Threads = threads, Computers = computers }).With(computer.Value, partner => partner.WithMedia(coming));
        });
        // What they are read as from now on is what they are.
        IReadOnlyDictionary<Guid, SyncedThread> after = await LookAtThreadsAsync(entry.Info, _closing.Token).ConfigureAwait(false);
        Change(entry, project => project with { Threads = after });
        WakeForMissed(entry);

        string Localize(string transcript) => AgentSharedTranscript.Rename(transcript, name =>
        {
            if (!name.StartsWith(SentFile, StringComparison.Ordinal))
                // Nobody here has sent it, unless the conversation had it before. The file at this place can be something private.
                return own.Contains(name) ? null : SentElsewhere + name;

            if (name.StartsWith(SentProjectFile, StringComparison.Ordinal))
            {
                string place = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, name[SentProjectFile.Length..].Replace('/', Path.DirectorySeparatorChar)));
                return Serialization.SharedMediaFolders.IsBelow(Path.GetDirectoryName(file)!, place) ? place : SentElsewhere + name;
            }

            string rest = name[SentFile.Length..], hash = rest.Split('.')[0], type = rest[hash.Length..];
            if (contents[hash].FirstOrDefault() is not { } content || type.Length > 8 || !type.AsSpan().TrimStart('.').ToString().All(char.IsAsciiLetterOrDigit)) return SentElsewhere + name;
            if (sent.TryGetValue(hash, out RemoteContentFile? known)) return known.Path;

            string prefix = type switch { ".png" or ".jpg" => "frame-", ".txt" => "pasted-text-", _ => "sent-" };
            string arrived = Path.Combine(store.SharedAttachments, $"{prefix}{hash[..32]}{type}");
            if (!File.Exists(arrived)) coming[arrived] = content;
            return arrived;
        });
    }

    private static SharedThread Import(RemoteComputerProjectThread thread)
    {
        var state = new SyncedThread(thread.Origin, thread.Owner, thread.Changes, thread.Hash);
        return thread is { Transcript: { } transcript, Details: { } details } && details.Deserialize<AgentThreadMetadata>(AgentTimelineJson.Options) is { } known
            ? new SharedThread(state, AgentThreadStore.WithoutOwn(known) with { Id = thread.Id }, AgentSharedTranscript.Check(transcript)) : new SharedThread(state);
    }
}
