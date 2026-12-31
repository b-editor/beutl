using Beutl.RemoteControl;
using Beutl.Services.ComputerExports;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.ProjectSync;

// What the computers say to each other. Each one asks the other for what it lacks, so that it goes on by itself when one of them
// was away, and nothing is written on a computer by another one.
internal sealed partial class ProjectSynchronizer
{
    // A message has room for these.
    private const int MaxStates = 100;
    private const int MaxKnownThreads = 3000;
    // Contents that are asked for together: files that come after each other, so that small ones do not take a round trip each.
    private const int MaxTogether = 200;
    private const long MaxBytesTogether = 32_000_000;
    // Stays free on the drive, so that the rest of the computer goes on working.
    internal const long ReservedSpace = 1024L * 1024 * 1024;
    // What a connection needs that this shares with others.
    public static readonly IReadOnlyList<string> ConnectionCapabilities = [RemoteContentMethods.Capability, RemoteComputerProjectMethods.Capability];
    private static readonly TimeSpan s_longestPause = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan s_showInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan s_placeInterval = TimeSpan.FromSeconds(2);

    // What a linked computer may get of a project. first are the documents, and what comes with them: the other computer needs those before
    // it can go on. sent are the files of messages. Done is how much of the files it has got since then.
    private sealed class Offer(
        IDisposable contents, IReadOnlyList<RemoteContentFile> first, IReadOnlyList<RemoteContentFile> sent, IReadOnlyDictionary<string, long> changes) : IDisposable
    {
        private readonly HashSet<string> _left = [.. first.Where(file => file.Content.Size <= MaxBytesAtOnce).Select(file => file.Content.Sha256)];

        public IReadOnlyList<RemoteContentFile> Sent => sent;

        // Of the version.
        public IReadOnlyDictionary<string, long> Changes => changes;

        // The other computer has the documents. Files can go on the next time.
        public bool IsVersionThere => _left.Count == 0;

        // False for contents that are a file of the project.
        public bool TryServeFirst(string sha256, long there)
        {
            if (first.FirstOrDefault(file => file.Content.Sha256 == sha256) is not { } served) return false;

            if (there == served.Content.Size) _left.Remove(sha256);
            return true;
        }

        public long Done { get; set; }

        public Dictionary<string, long> Served { get; } = new(StringComparer.Ordinal);

        public long ShownAt { get; set; }

        public void Dispose()
        {
            contents.Dispose();
            foreach (RemoteContentFile file in first) Delete(file.Path);
        }
    }

    // The contents that this computer gets for a project, and those of them that are on their way right now.
    private sealed record Arriving(RemotePublicKey Computer, long Done, long Total, IReadOnlySet<string>? Group = null, long GroupDone = 0, long GroupTotal = 0);

    // ---- as the one that is asked

    // findFile gives the project file of an entry of projects/list.
    public void Register(RemoteMethods methods, Func<string, CancellationToken, Task<string>> findFile)
    {
        const string capability = RemoteComputerProjectMethods.Capability;
        methods.AddForComputers<RemoteComputerProjectNews, RemoteComputerProjectNews>(capability, RemoteComputerProjectMethods.Exchange,
            (session, news, cancellationToken) => AnswerAsync(session.Peer, news, cancellationToken));
        methods.AddForComputers<RemoteComputerProjectState, object?>(capability, RemoteComputerProjectMethods.Send,
            async (session, state, cancellationToken) =>
            {
                await AcceptAsync(session.Peer, state).WaitAsync(cancellationToken).ConfigureAwait(false);
                return null;
            });
        methods.AddForComputers<RemoteComputerProjectJoinParams, RemoteComputerProjectState>(capability, RemoteComputerProjectMethods.Join,
            async (session, parameters, cancellationToken) =>
            {
                string file = await findFile(parameters.Id, cancellationToken).ConfigureAwait(false);
                try
                {
                    (Entry entry, _) = await ReadForOthersAsync(file, cancellationToken).ConfigureAwait(false);
                    Share(entry, session.Peer);
                    return Describe(entry, session.Peer);
                }
                catch (ProjectNotSyncableException ex)
                {
                    _logger.LogWarning(ex, "A project cannot be given to another computer. File: {File}", ex.File);
                    throw new RemoteRpcException(RemoteErrorCodes.ProjectUnreadable, "The project cannot be read.");
                }
            });
        methods.AddForComputers<RemoteComputerProjectGetParams, RemoteComputerProjectOffer>(capability, RemoteComputerProjectMethods.Get,
            (session, parameters, cancellationToken) => OfferAsync(session.Peer, parameters).WaitAsync(cancellationToken));
        methods.AddForComputers<RemoteComputerProjectParams, object?>(capability, RemoteComputerProjectMethods.Leave,
            (session, parameters, _) =>
            {
                if (FindEntry(parameters.Id) is { } entry) Track(ForgetAsync(entry, session.Peer, isCalledBack: true));
                return Task.FromResult<object?>(null);
            });
    }

    private async Task<RemoteComputerProjectNews> AnswerAsync(RemotePublicKey computer, RemoteComputerProjectNews news, CancellationToken cancellationToken)
    {
        bool isJoining;
        lock (_gate) isJoining = _partners.TryGetValue(computer, out Partner? partner) && partner.Joining > 0;
        var left = new List<Guid>();
        foreach (RemoteComputerProjectState state in news.Projects)
        {
            // While the user copies one from there, this computer is only about to know it.
            if (!Hear(computer, state) && !isJoining) left.Add(state.Id);
        }

        Entry[] shared, shown;
        lock (_gate)
        {
            shared = [.. GetEntries(computer).Where(entry => !entry.SendingTo.Contains(computer))];
            shown = [.. shared.Where(entry => entry.IsShown)];
        }

        // What the user does in an open project is in its files soon, and nobody has looked at them yet.
        await Task.WhenAll(shown.Select(entry => RefreshAsync(entry, cancellationToken))).ConfigureAwait(false);
        if (news.IsAsked) GetPartner(computer).TryAgain();
        else if (shared.Any(entry => IsBehind(entry, computer))) GetPartner(computer).News.Set();
        HashSet<Guid> asked = [.. news.Projects.Select(state => state.Id)];
        return new RemoteComputerProjectNews(
            [.. shared.OrderByDescending(entry => asked.Contains(entry.Id)).Take(MaxStates).Select(entry => Describe(entry, computer))],
            left.Count > 0 ? left : null);
    }

    // project is how it was at a moment, instead of how it is now.
    private RemoteComputerProjectState Describe(Entry entry, RemotePublicKey computer, SyncedProject? project = null)
    {
        lock (_gate)
        {
            SyncedProject info = project ?? entry.Info;
            long missing = GetWanted(entry, computer).Sum(content => content.Size) + GetLaterParts(entry, computer).Sum(content => content.Size)
                + (info.Partners.GetValueOrDefault(computer.Value)?.Media.Values.Sum(content => content.Size) ?? 0);
            return new RemoteComputerProjectState(info.Id, info.Name, info.Changes, info.ChangedAt, info.Contents, entry.IsShown, missing > 0 ? missing : null, entry.Problem switch
            {
                ProjectSyncProblem.NoDirectConnection => RemoteComputerProjectProblem.NoDirectConnection,
                ProjectSyncProblem.StorageFull => RemoteComputerProjectProblem.StorageFull,
                ProjectSyncProblem.Outdated => RemoteComputerProjectProblem.Outdated,
                ProjectSyncProblem.Unreadable or ProjectSyncProblem.Failed => RemoteComputerProjectProblem.Failed,
                _ => null,
            }, info.Commit, _services.Threads is null ? null : ThreadMerge.GetHash(info.Threads), info.MessageFilesStamp);
        }
    }

    // Keeps what a computer has told of its copy. False when the project is not kept the same with it.
    private bool Hear(RemotePublicKey computer, RemoteComputerProjectState state)
    {
        if (FindEntry(state.Id) is not { } entry) return false;

        bool isKnown = false, isMerged = false, isAskingAgain = false;
        Change(entry, project =>
        {
            if (!project.Partners.TryGetValue(computer.Value, out SyncedPartner? partner)) return project;

            isKnown = true;
            // The copies are the same, however they have become that.
            Dictionary<string, long>? merged = state.Contents == project.Contents && project.Contents.Length > 0
                && ProjectChanges.Compare(project.Changes, state.Changes) != ProjectOrder.Same ? ProjectChanges.Merge(project.Changes, state.Changes) : null;
            isMerged = merged is not null;
            if (merged is null && partner.State is { } last && IsSame(last, state)) return project;

            return (merged is null ? project : project with { Changes = merged }).With(computer.Value, known =>
            {
                SyncedPartner heard = known with
                {
                    State = state,
                    Arrived = known.Arrived is { } arrived && (merged is not null || ProjectChanges.Compare(project.Changes, arrived.Changes) is ProjectOrder.Same or ProjectOrder.Newer)
                        ? null : known.Arrived,
                };
                SyncedPartner asking = heard.AskingAgain();
                isAskingAgain = asking != heard;
                return asking;
            });
        });
        if (isAskingAgain) GetPartner(computer).Files.Set();
        // The other one takes this copy for one that lacks something until it hears of that, and has nothing to ask for.
        if (isMerged) Tell(entry);
        return isKnown;
    }

    private static bool IsSame(RemoteComputerProjectState first, RemoteComputerProjectState second)
        => first with { Changes = second.Changes } == second && ProjectChanges.Compare(first.Changes, second.Changes) == ProjectOrder.Same;

    // The computer has something that this one lacks and does not have here yet either.
    private bool IsBehind(Entry entry, RemotePublicKey computer, bool isAsked = false)
    {
        lock (_gate)
        {
            return entry.Info.Partners.GetValueOrDefault(computer.Value) is { State: not null } partner && (partner.IsAutomatic || isAsked)
                && (LacksContents(entry.Info, partner) || LacksCommit(entry.Info, partner) || LacksThreads(entry.Info, partner));
        }
    }

    private static bool LacksContents(SyncedProject project, SyncedPartner partner)
        => partner.State is { } state && ProjectChanges.Compare(project.Changes, state.Changes) is ProjectOrder.Older or ProjectOrder.Both
            && (partner.Arrived is not { } arrived || ProjectChanges.Compare(arrived.Changes, state.Changes) != ProjectOrder.Same);

    // Another computer sends a project. One that is here already is taken for its copy.
    private async Task AcceptAsync(RemotePublicKey computer, RemoteComputerProjectState state)
    {
        Entry? entry = FindEntry(state.Id);
        if (entry is null || !await TryShareAsync(entry, computer).ConfigureAwait(false))
        {
            string? file = await FindOwnAsync(state.Id).ConfigureAwait(false);
            if (entry is not null && file is not null)
            {
                // The user has moved it.
                Change(entry, project => SyncedProjectStore.Move(project, Path.GetFullPath(file)));
            }
            else
            {
                // The user has deleted it here, and wants it again. What only another computer has named stays known.
                entry = Add(AddPartner(new SyncedProject(state.Id, CreateCopyId(), state.Name, file) { Foreign = entry?.Info.Foreign ?? [] }, computer), entry);
            }

            Share(entry, computer);
            if (file is not null) await LookAtWindowsAsync(entry, file).ConfigureAwait(false);
        }

        if (entry.Info.File is not null) await RefreshAsync(entry, _closing.Token).ConfigureAwait(false);
        Hear(computer, state);
        GetPartner(computer).Wake();
    }

    private static string CreateCopyId() => Guid.NewGuid().ToString("N")[..12];

    private static SyncedProject AddPartner(SyncedProject project, RemotePublicKey computer)
        => project with { Partners = new Dictionary<string, SyncedPartner>(project.Partners) { [computer.Value] = new SyncedPartner() } };

    // From now on the computer is one of those that share the project. False when it was already.
    private bool Share(Entry entry, RemotePublicKey computer)
    {
        bool isNew = false;
        Change(entry, project =>
        {
            entry.Shares++;
            isNew = !project.Partners.ContainsKey(computer.Value);
            return isNew ? AddPartner(project, computer) : project;
        });
        // Its loops are there from now on.
        GetPartner(computer);
        return isNew;
    }

    // The same, once whoever writes or deletes the project right now has come to an end. False when it is not here any more.
    private async Task<bool> TryShareAsync(Entry entry, RemotePublicKey computer)
    {
        await entry.Files.WaitAsync(_closing.Token).ConfigureAwait(false);
        bool isHere = IsKept(entry) && (entry.Info.File is not { } file || File.Exists(file));
        if (isHere) Share(entry, computer);
        entry.Files.Release();
        return isHere;
    }

    // Takes the place of before. Nobody can find neither of the two: another computer would hear that the project is not here.
    private Entry Add(SyncedProject project, Entry? before = null)
    {
        lock (_gate)
        {
            if (before is not null) TryRemove(before);
            if (_projects.TryGetValue(project.Id, out Entry? known)) return known;

            var entry = new Entry(project);
            _projects[project.Id] = entry;
            return entry;
        }
    }

    // The window that shows the project opened it before anybody knew of the project here.
    private Task LookAtWindowsAsync(Entry entry, string file) => _services.LookAtWindowsAsync(file, isShown =>
    {
        lock (_gate) entry.IsShown = isShown;
    });

    // A project with the ID that the user has here.
    private async Task<string?> FindOwnAsync(Guid id)
    {
        IReadOnlyList<string> files = await _services.GetProjectsAsync().ConfigureAwait(false);
        return await Task.Run(() => files.FirstOrDefault(file => ProjectReader.ReadId(file) == id)).ConfigureAwait(false);
    }

    // Reads a project of this computer that is to be on another one, too, which takes a while the first time. Throws a
    // ProjectNotSyncableException when it cannot be there.
    private async Task<(Entry Entry, ProjectReading Reading)> ReadForOthersAsync(string file, CancellationToken cancellationToken)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token, cancellationToken);
        Entry? entry = FindEntry(file);
        if (entry is null)
        {
            if (ProjectReader.ReadId(file) is not { } id) throw new ProjectNotSyncableException(file, ProjectNotSyncableReason.Unreadable);
            // Another copy of it on this computer has the ID.
            if (FindEntry(id) is { Info: { File: { } other, Partners.Count: > 0 } } && File.Exists(other))
                throw new ProjectNotSyncableException(file, ProjectNotSyncableReason.Copy);

            entry = Add(new SyncedProject(id, CreateCopyId(), Path.GetFileNameWithoutExtension(file), Path.GetFullPath(file)));
            if (entry.Info.File is not { } own || !IsSameFile(own, file)) Change(entry, project => SyncedProjectStore.Move(project, Path.GetFullPath(file)));
            await LookAtWindowsAsync(entry, file).ConfigureAwait(false);
        }

        if (entry.Info.Writing is not null) throw new ProjectNotSyncableException(file, ProjectNotSyncableReason.Unreadable);

        await entry.Files.WaitAsync(ending.Token).ConfigureAwait(false);
        try
        {
            return (entry, await ReadCopyAsync(entry, ending.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is ProjectNotSyncableException or OperationCanceledException && entry.Info is { Partners.Count: 0, Foreign.Count: 0, Changes.Count: 0 })
        {
            // Nothing is known of it that would have to stay.
            Remove(entry);
            throw;
        }
        finally
        {
            entry.Files.Release();
        }
    }

    private async Task<RemoteComputerProjectOffer> OfferAsync(RemotePublicKey computer, RemoteComputerProjectGetParams parameters)
    {
        Guid id = parameters.Id;
        if (FindEntry(id) is not { } entry || !entry.Info.Partners.ContainsKey(computer.Value) || entry.Info.File is not { } file || !File.Exists(file))
            throw new RemoteRpcException(RemoteErrorCodes.ProjectNotFound, "The project is not kept the same with this computer.");

        await entry.Files.WaitAsync(_closing.Token).ConfigureAwait(false);
        try
        {
            // Half of what is there is still from before.
            if (entry.Info.Writing is not null) throw new RemoteRpcException(RemoteErrorCodes.ProjectUnreadable, "A version of another computer is being taken in.");

            ProjectReading reading = await ReadCopyAsync(entry, _closing.Token).ConfigureAwait(false);
            SyncedProject info = entry.Info;
            (RemoteComputerProjectHistory? history, RemoteContentFile? commits, IReadOnlyList<RemoteContentFile> media, bool hasFailed) =
                await ExportHistoryAsync(id, file, parameters.Commits, _closing.Token).ConfigureAwait(false);
            string path = _files.GetOfferPath(id);
            RemoteContent version = await ProjectVersionFile.WriteAsync(
                path, reading.Version with { Replaced = info.Replaced.Count > 0 ? info.Replaced : null, History = history }, _closing.Token).ConfigureAwait(false);
            RemoteContentFile? transcripts = null;
            IReadOnlyList<RemoteContentFile> sent = [];
            if (await ExportThreadsAsync(info, parameters.Threads, _closing.Token).ConfigureAwait(false) is { } threads)
            {
                string threadsPath = _files.GetOfferPath(id);
                transcripts = new RemoteContentFile(await ProjectVersionFile.WriteAsync(threadsPath, threads.Threads, _closing.Token).ConfigureAwait(false), threadsPath);
                sent = threads.Files;
            }

            // The other computer can still be about to ask for the files of messages that it was told of before. It has the threads by now, which
            // come with their files only once.
            lock (_gate)
            {
                if (entry.Offers.TryGetValue(computer, out Offer? told)) sent = [.. sent.Concat(told.Sent).DistinctBy(content => content.Content.Sha256)];
            }

            RemoteContentFile[] first = [new(version, path), .. new[] { commits, transcripts }.OfType<RemoteContentFile>()];
            Offer? offer = null;
            offer = new Offer(
                _host.OfferContents(computer, [.. first, .. reading.Files, .. media, .. sent], (sha256, there) => Serve(entry, offer, sha256, there)), first, sent, info.Changes);
            Offer? before;
            lock (_gate)
            {
                entry.Offers.Remove(computer, out before);
                entry.Offers[computer] = offer;
            }

            before?.Dispose();
            // The user can have chosen a version meanwhile, and what is replaced by that is not in the offered one. With a commit and without
            // a history, it would say that there will never be one.
            return new RemoteComputerProjectOffer(Describe(entry, computer, hasFailed ? info with { Commit = null } : info), version, commits?.Content, transcripts?.Content);
        }
        catch (ProjectNotSyncableException ex)
        {
            _logger.LogWarning(ex, "A project cannot be given to another computer. File: {File}", ex.File);
            SetProblem(entry, ProjectSyncProblem.Unreadable);
            throw new RemoteRpcException(RemoteErrorCodes.ProjectUnreadable, "The project cannot be read.");
        }
        finally
        {
            entry.Files.Release();
        }
    }

    // On the thread that sends.
    private void Serve(Entry entry, Offer? offer, string sha256, long there)
    {
        // It is asked for only after the answer has the version.
        if (offer is null) return;

        lock (_gate)
        {
            if (!offer.TryServeFirst(sha256, there))
            {
                long before = offer.Served.GetValueOrDefault(sha256);
                if (there <= before) return;

                offer.Served[sha256] = there;
                offer.Done += there - before;
            }

            if (offer.ShownAt != 0 && Stopwatch.GetElapsedTime(offer.ShownAt) < s_showInterval && !offer.IsVersionThere) return;

            offer.ShownAt = Stopwatch.GetTimestamp();
        }

        Changed?.Invoke(entry.Id);
    }

    // ---- as the one that asks

    private async Task TalkAsync(Partner partner)
    {
        CancellationToken closing = _closing.Token;
        for (int failures = 0; ;)
        {
            await partner.News.WaitAsync(closing).ConfigureAwait(false);
            if (GetEntries(partner.Key).Length == 0) continue;

            await WaitUntilOnlineAsync(partner.Key, closing).ConfigureAwait(false);
            EventHandler wake = (_, _) => partner.News.Set();
            try
            {
                // Stays for as long as both are there, so that the opening of a project does not have to wait for it.
                using ComputerConnections.Lease lease = await _connections.OpenAsync(partner.Key, closing).ConfigureAwait(false);
                lease.Connection.Lost += wake;
                lease.Connection.Renewed += wake;
                // It can have files by now that it did not have before.
                partner.Files.Set();
                try
                {
                    while (lease.Connection.LostReason is null && GetEntries(partner.Key) is { Length: > 0 } shared)
                    {
                        await ExchangeAsync(partner, shared, isAsked: false, closing).ConfigureAwait(false);
                        failures = 0;
                        // Reading and writing one of them does not hold up what there is to say about the others.
                        foreach (Entry entry in shared) Track(Task.Run(() => TakeInAsync(entry)));
                        if (partner.Looking.IsCompleted) Track(partner.Looking = Task.Run(() => LookForChangesAsync(shared)));
                        await partner.News.WaitAsync(closing).ConfigureAwait(false);
                    }
                }
                finally
                {
                    lease.Connection.Lost -= wake;
                    lease.Connection.Renewed -= wake;
                }
            }
            catch (Exception ex) when (IsForLater(ex))
            {
                Explain(partner, ex);
                await PauseAsync(++failures, partner.NewsAgain).ConfigureAwait(false);
            }

            partner.News.Set();
        }
    }

    // What was changed while Beutl did not run, or in the last moments before it ended, is news as well. One after the other, as reading a
    // project for the first time takes long.
    private async Task LookForChangesAsync(IReadOnlyList<Entry> projects)
    {
        foreach (Entry entry in projects.Where(entry => entry.Here is null))
        {
            SyncedProject before = entry.Info;
            if (await RefreshAsync(entry, _closing.Token).ConfigureAwait(false)
                && (entry.Info.Changes != before.Changes || entry.Info.Commit != before.Commit || entry.Info.Threads != before.Threads)) Tell(entry);
        }
    }

    private static bool IsForLater(Exception exception)
        => exception is RemoteComputerException or RemoteRpcException or IOException or UnauthorizedAccessException or InvalidDataException;

    // How long to wait after so many failures. A test sets another one.
    internal Func<int, TimeSpan> GetPause { get; set; } = static failures =>
    {
        TimeSpan pause = TimeSpan.FromSeconds(Math.Pow(2, Math.Min(failures, 10)) / 2);
        return pause < s_longestPause ? pause : s_longestPause;
    };

    private Task PauseAsync(int failures) => Task.Delay(GetPause(failures), _closing.Token);

    // Shorter when somebody asks for it meanwhile.
    private async Task PauseAsync(int failures, AsyncSignal again)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        await Task.WhenAny(PauseAsync(failures), again.WaitAsync(ending.Token)).ConfigureAwait(false);
        await ending.CancelAsync().ConfigureAwait(false);
        _closing.Token.ThrowIfCancellationRequested();
    }

    private void Explain(Partner partner, Exception exception) => Explain(partner, GetEntries(partner.Key), exception);

    private void Explain(Partner partner, IEnumerable<Entry> projects, Exception exception)
    {
        _logger.LogInformation(exception, "Another computer cannot be asked about the projects that it shares, or does not give what they need.");
        ProjectSyncProblem? problem = exception switch
        {
            RemoteComputerException { Error: RemoteComputerError.NoDirectConnection } => ProjectSyncProblem.NoDirectConnection,
            RemoteComputerException { Error: RemoteComputerError.Unsupported } => ProjectSyncProblem.Unsupported,
            RemoteComputerException { Error: RemoteComputerError.StorageFull } => ProjectSyncProblem.StorageFull,
            _ => null,
        };
        if (problem is null) return;

        foreach (Entry entry in projects)
            SetProblem(entry, problem, () => IsLacking(entry, partner.Key) || IsBehind(entry, partner.Key));
    }

    // Tells how the projects are here, hears how they are there, and gets the documents of those that have something new. isAsked is set
    // when the user wants that, whatever is set for the project.
    private async Task ExchangeAsync(Partner partner, IReadOnlyList<Entry> projects, bool isAsked, CancellationToken cancellationToken)
    {
        await partner.Talking.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using ComputerConnections.Lease lease = await _connections.OpenAsync(partner.Key, cancellationToken).ConfigureAwait(false);
            foreach (Entry[] some in projects.Chunk(MaxStates))
            {
                int[] shares;
                lock (_gate) shares = [.. some.Select(entry => entry.Shares)];
                (_hasGit, _hasLfs) = await _services.FindGitAsync(cancellationToken).ConfigureAwait(false);
                RemoteComputerProjectNews news = await lease.Connection.RequestAsync<RemoteComputerProjectNews, RemoteComputerProjectNews>(
                    RemoteComputerProjectMethods.Capability, RemoteComputerProjectMethods.Exchange,
                    new RemoteComputerProjectNews([.. some.Select(entry => Describe(entry, partner.Key))], IsAsked: isAsked), cancellationToken).ConfigureAwait(false);
                bool isJoining;
                lock (_gate) isJoining = partner.Joining > 0;
                foreach (RemoteComputerProjectState state in news.Projects)
                {
                    // The other computer took this one for a partner, and nobody here knows of it any more.
                    if (!Hear(partner.Key, state) && !isJoining)
                        await lease.Connection.RequestAsync(RemoteComputerProjectMethods.Capability, RemoteComputerProjectMethods.Leave,
                            new RemoteComputerProjectParams(state.Id), cancellationToken).ConfigureAwait(false);
                }

                // Nobody waits for that: a window that is about to open the project does not let go of it before this is over.
                foreach ((Entry entry, int before) in some.Zip(shares).Where(asked => news.Left?.Contains(asked.First.Id) == true))
                    Track(ForgetAsync(entry, partner.Key, isCalledBack: true, before));
            }

            foreach (Entry entry in projects.Where(entry => IsBehind(entry, partner.Key, isAsked)))
            {
                try
                {
                    await GetVersionAsync(lease.Connection, entry, partner.Key, cancellationToken).ConfigureAwait(false);
                }
                // The others can go on. The user hears of the one that they have asked for, unless something newer has taken its place there.
                catch (Exception ex) when (ex is RemoteComputerException { Error: RemoteComputerError.ContentsChanged } || (!isAsked && ex is RemoteRpcException or InvalidDataException))
                {
                    _logger.LogWarning(ex, "Could not get the version of a project that another computer has.");
                }
            }
        }
        finally
        {
            partner.Talking.Release();
        }
    }

    private async Task GetVersionAsync(RemoteComputerConnection connection, Entry entry, RemotePublicKey computer, CancellationToken cancellationToken)
    {
        IReadOnlyList<string>? commits = await FindKnownCommitsAsync(entry, cancellationToken).ConfigureAwait(false);
        RemoteComputerProjectOffer offer = await AskForOfferAsync(connection, entry, commits, FindKnownThreads(entry), cancellationToken).ConfigureAwait(false);
        Hear(computer, offer.State);
        if (entry.Info.Partners.GetValueOrDefault(computer.Value) is not { } asked) return;

        bool hasContents = LacksContents(entry.Info, asked), hasCommit = commits is not null && LacksCommit(entry.Info, asked), hasThreads = LacksThreads(entry.Info, asked);
        if (!hasContents && !hasCommit && !hasThreads) return;

        RemoteComputerProjectVersion version = await ReceiveVersionAsync(
            connection, entry, computer, offer, hasCommit && offer.Commits is { Size: <= MaxBytesAtOnce }, hasThreads && offer.Threads is { Size: <= MaxBytesAtOnce },
            hasGit: commits is not null, isLater: false, cancellationToken).ConfigureAwait(false);
        if (hasContents) LookAhead(entry, computer, version);
        if (entry.Problem is ProjectSyncProblem.NoDirectConnection or ProjectSyncProblem.Unsupported or ProjectSyncProblem.Outdated) SetProblem(entry, null);
        GetPartner(computer).Files.Set();
    }

    // Gets the documents of a version, and what comes with them. It takes the place of the one that has come before. isLater is set for the
    // one of two that gets what is too large for an exchange, as both can be on their way at the same time.
    private async Task<RemoteComputerProjectVersion> ReceiveVersionAsync(
        RemoteComputerConnection connection, Entry entry, RemotePublicKey computer, RemoteComputerProjectOffer offer, bool withCommits, bool withThreads,
        bool hasGit, bool isLater, CancellationToken cancellationToken)
    {
        string type = isLater ? ".later.tmp" : ".tmp";
        string path = _files.GetArrivedPath(entry.Id, computer), coming = path + type;
        string commits = _files.GetCommitsPath(entry.Id, computer), comingCommits = commits + type;
        string threads = _files.GetTranscriptsPath(entry.Id, computer), comingThreads = threads + type;
        var files = new List<RemoteContentFile> { new(offer.Version, coming) };
        if (withCommits) files.Add(new RemoteContentFile(offer.Commits!, comingCommits));
        if (withThreads) files.Add(new RemoteContentFile(offer.Threads!, comingThreads));
        if (isLater)
        {
            // What an earlier attempt has left can be something else, and comes again anyway. A part of these contents goes on.
            foreach (RemoteContentFile file in files) Delete(file.Path);
            foreach (string left in new[] { coming, comingCommits, comingThreads }
                         .SelectMany(other => Directory.GetFiles(Path.GetDirectoryName(other)!, $"{Path.GetFileName(other)}.*.part"))
                         .Except(files.Select(file => file.PartPath), SyncedFiles.PathComparer))
                Delete(left);
            EnsureRoom(path, files.Sum(GetMissing));
        }

        await connection.ReceiveAsync(files, null, cancellationToken).ConfigureAwait(false);
        // One that cannot be read is no version.
        RemoteComputerProjectVersion version = await ProjectVersionFile.ReadAsync(coming, cancellationToken).ConfigureAwait(false);
        // Whoever takes in the one before must not get what is known of that one, and the documents of this one.
        await entry.Files.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A newer one has come meanwhile, and what belongs to it comes the next time.
            if (isLater && entry.Info.Partners.GetValueOrDefault(computer.Value)?.Arrived is { } arrived
                && ProjectChanges.Compare(arrived.Changes, offer.State.Changes) == ProjectOrder.Newer)
            {
                foreach (RemoteContentFile file in files) Delete(file.Path);
                return version;
            }

            File.Move(coming, path, overwrite: true);
            if (withCommits) File.Move(comingCommits, commits, overwrite: true);
            else Delete(commits);
            if (withThreads) File.Move(comingThreads, threads, overwrite: true);
            else Delete(threads);
            // By now the one before can have been taken in, and have had all of it.
            Change(entry, project => project.With(computer.Value, partner =>
            {
                bool hasCommit = version.History is not null && offer.State.Commit is { } commit && commit != project.Commit && commit != partner.SeenCommit;
                bool hasThreads = offer.State.Threads is { } told && told != ThreadMerge.GetHash(project.Threads) && told != partner.SeenThreads;
                return partner with
                {
                    // A history that the other computer does not give is not asked for again.
                    SeenCommit = hasGit && version.History is null && offer.State.Commit is { } own ? own : partner.SeenCommit,
                    Arrived = ProjectChanges.Compare(project.Changes, offer.State.Changes) is ProjectOrder.Same or ProjectOrder.Newer ? null : offer.State,
                    Parts = Without(new SyncedParts(
                        hasCommit ? offer.State.Commit : null, hasCommit ? offer.Commits : null, hasThreads ? offer.State.Threads : null, hasThreads ? offer.Threads : null)),
                };
            }));
        }
        finally
        {
            entry.Files.Release();
        }

        return version;
    }

    private static Task<RemoteComputerProjectOffer> AskForOfferAsync(
        RemoteComputerConnection connection, Entry entry, IReadOnlyList<string>? commits, IReadOnlyDictionary<Guid, string>? threads, CancellationToken cancellationToken)
        => connection.RequestAsync<RemoteComputerProjectGetParams, RemoteComputerProjectOffer>(
            RemoteComputerProjectMethods.Capability, RemoteComputerProjectMethods.Get, new RemoteComputerProjectGetParams(entry.Id, commits, threads), cancellationToken);

    // Lets the computers know that share a project of this one, unless the user does that by hand.
    private void Tell(Entry entry)
    {
        foreach ((string key, SyncedPartner partner) in entry.Info.Partners)
        {
            if (partner.IsAutomatic && RemotePublicKey.TryParse(key, out RemotePublicKey? computer)) GetPartner(computer).News.Set();
        }
    }

    // Completes when the computer is there, or when there is no link with it any more.
    private async Task WaitUntilOnlineAsync(RemotePublicKey computer, CancellationToken cancellationToken)
    {
        var known = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler check = (_, _) =>
        {
            if (!_store.IsLinked(computer) || IsOnline(computer)) known.TrySetResult();
        };
        _host.PeersChanged += check;
        _store.Changed += check;
        try
        {
            check(this, EventArgs.Empty);
            await known.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _host.PeersChanged -= check;
            _store.Changed -= check;
        }
    }

    private bool IsOnline(RemotePublicKey computer) => _host.OnlinePeers.Any(peer => peer.Key == computer.Value);

    // ---- the files

    // The contents that a project lacks, those of a version that has come from the computer and is not taken in yet among them.
    private IReadOnlyList<RemoteContent> GetWanted(Entry entry, RemotePublicKey computer)
    {
        lock (_gate)
        {
            IReadOnlyList<RemoteContent> ahead = entry.Info.Partners.GetValueOrDefault(computer.Value) is { IsAutomatic: true, Arrived: not null }
                ? entry.Ahead.GetValueOrDefault(computer, []) : [];
            return [.. entry.Info.Awaited.Values.Concat(ahead).DistinctBy(content => content.Sha256)];
        }
    }

    // What came with a version and is too large to be got together with it.
    private IReadOnlyList<RemoteContent> GetLaterParts(Entry entry, RemotePublicKey computer)
    {
        lock (_gate)
        {
            if (entry.Info.Partners.GetValueOrDefault(computer.Value)?.Parts is not { } parts) return [];

            return
            [
                .. new[]
                {
                    IsPartHere(parts.Commits, _files.GetCommitsPath(entry.Id, computer)) ? null : parts.Commits,
                    IsPartHere(parts.Transcripts, _files.GetTranscriptsPath(entry.Id, computer)) ? null : parts.Transcripts,
                }.OfType<RemoteContent>(),
            ];
        }
    }

    // While a window has the project, its files can come already: the other computer may be gone when the version is taken in.
    private void LookAhead(Entry entry, RemotePublicKey computer, RemoteComputerProjectVersion version)
    {
        // Once it is written, it is known what it waits for.
        if (entry.Info is not { File: { } file, Writing: null }) return;

        RemoteContent[] needed = [.. version.Files.Concat(version.Sources.SelectMany(source => source.Files)).Select(part => part.Content).DistinctBy(content => content.Sha256)];
        lock (_gate) entry.Ahead[computer] = [.. needed.Where(content => entry.Here?.Contains(content.Sha256) != true && !File.Exists(ProjectWriter.GetStorePath(file, content.Sha256)))];
    }

    // The same for versions that had come before Beutl was started.
    private async Task LookAheadAsync(RemotePublicKey computer)
    {
        foreach (Entry entry in GetEntries(computer))
        {
            lock (_gate)
            {
                if (entry.Ahead.ContainsKey(computer) || entry.Info.Partners.GetValueOrDefault(computer.Value)?.Arrived is null) continue;
            }

            try
            {
                if (entry.Here is null) await RefreshAsync(entry, _closing.Token).ConfigureAwait(false);
                LookAhead(entry, computer, await ProjectVersionFile.ReadAsync(_files.GetArrivedPath(entry.Id, computer), _closing.Token).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // It comes again.
                _logger.LogWarning(ex, "Could not read the version of a project that has come from another computer.");
                Change(entry, project => project.With(computer.Value, partner => partner with { Arrived = null }));
            }
        }
    }

    private async Task FetchAsync(Partner partner)
    {
        CancellationToken closing = _closing.Token;
        for (int failures = 0; ;)
        {
            await partner.Files.WaitAsync(closing).ConfigureAwait(false);
            await LookAheadAsync(partner.Key).ConfigureAwait(false);
            await TidyAsync(partner.Key).ConfigureAwait(false);
            if (FindLacking(partner.Key) is null) continue;

            await WaitUntilOnlineAsync(partner.Key, closing).ConfigureAwait(false);
            try
            {
                // One of its own: what a user waits for goes over the other one meanwhile.
                await using RemoteComputerConnection connection = await _host.ConnectAsync(partner.Key, ConnectionCapabilities, cancellationToken: closing).ConfigureAwait(false);
                // What keeps one project from getting its files is no matter of the others.
                var waiting = new HashSet<Guid>();
                bool hasFailed = false;
                while (FindLacking(partner.Key, waiting) is { } entry)
                {
                    try
                    {
                        if (await FetchAsync(connection, entry, partner).ConfigureAwait(false))
                        {
                            failures = 0;
                            continue;
                        }
                    }
                    catch (Exception ex) when (IsForLater(ex) && ex is not RemoteComputerException { Error: not RemoteComputerError.StorageFull })
                    {
                        Explain(partner, [entry], ex);
                        hasFailed = true;
                    }

                    waiting.Add(entry.Id);
                }

                // What the other computer does not have comes with another version, if at all.
                if (!hasFailed && !GetEntries(partner.Key).Any(HasUnplaced)) continue;
            }
            catch (Exception ex) when (IsForLater(ex))
            {
                Explain(partner, ex);
            }

            await PauseAsync(++failures, partner.FilesAgain).ConfigureAwait(false);
            partner.Files.Set();
        }
    }

    private Entry? FindLacking(RemotePublicKey computer, IReadOnlySet<Guid>? waiting = null)
        => GetEntries(computer).FirstOrDefault(entry => waiting?.Contains(entry.Id) != true && entry.Info.File is not null && IsLacking(entry, computer));

    // Something of the version that has come, or of its history and its threads, is not here yet.
    private bool IsLacking(Entry entry, RemotePublicKey computer)
        => GetWanted(entry, computer).Count > 0 || GetLaterParts(entry, computer).Count > 0 || GetMedia(entry, computer).Count > 0;

    private static IReadOnlyDictionary<string, RemoteContent> GetMedia(Entry entry, RemotePublicKey computer)
        => entry.Info.Partners.GetValueOrDefault(computer.Value)?.Media ?? new Dictionary<string, RemoteContent>();

    // Something is here that could not be put into its place. On Windows nobody can take the place of a file that is open.
    private static bool HasUnplaced(Entry entry)
        => entry.Info is { File: { } file } info && info.Awaited.Values.Any(content => File.Exists(ProjectWriter.GetStorePath(file, content.Sha256)));

    // Gets what a project lacks. False when it still lacks all of it.
    private async Task<bool> FetchAsync(RemoteComputerConnection connection, Entry entry, Partner partner)
    {
        CancellationToken closing = _closing.Token;
        string file = entry.Info.File!;
        // What is on this computer already does not have to come over the network.
        RemoteContent[] wanted = [.. GetWanted(entry, partner.Key).OrderBy(content => content.Size)];
        // The media of earlier versions come last: nobody waits for them.
        KeyValuePair<string, RemoteContent>[] media = [.. GetMedia(entry, partner.Key).OrderBy(place => place.Value.Size)];
        bool hasLaterParts = GetLaterParts(entry, partner.Key).Count > 0;
        ILookup<string, string> known = _services.Hashes.FindFiles(wanted.Concat(media.Select(place => place.Value)).Select(content => content.Sha256).ToHashSet());
        long total = wanted.Sum(content => content.Size) + media.Sum(place => place.Value.Size), done = 0, placedAt = Stopwatch.GetTimestamp();
        EnsureRoom(file, wanted.Sum(content => GetMissing(file, content)));

        bool isAny = false;
        try
        {
            Show(0, []);
            // It gives only what it has said to have, and that ends with it.
            IReadOnlyList<string>? commits = hasLaterParts ? await FindKnownCommitsAsync(entry, closing).ConfigureAwait(false) : null;
            // Only a thread that is not here comes with the files of its messages.
            IReadOnlyDictionary<Guid, string>? threads = media.Any(place => IsSentFile(place.Key)) ? new Dictionary<Guid, string>() : hasLaterParts ? FindKnownThreads(entry) : null;
            RemoteComputerProjectOffer offer = await AskForOfferAsync(connection, entry, commits, threads, closing).ConfigureAwait(false);
            Hear(partner.Key, offer.State);
            foreach (RemoteContent[] some in Group(wanted))
            {
                var coming = new List<RemoteContentFile>();
                foreach (RemoteContent content in some)
                {
                    var place = new RemoteContentFile(content, ProjectWriter.GetStorePath(file, content.Sha256)) { ExistingFolder = Path.GetDirectoryName(file) };
                    // What has come in part goes on, and needs no room for another copy.
                    if (File.Exists(place.PartPath) || !Directory.Exists(place.ExistingFolder) || !await TryCopyAsync(known[content.Sha256], place, closing).ConfigureAwait(false))
                        coming.Add(place);
                }

                Show(0, coming);
                try
                {
                    if (coming.Count > 0)
                        await connection.ReceiveAsync(coming, new Progress(received => Show(received.Done, coming)), closing).ConfigureAwait(false);
                }
                catch (RemoteComputerException ex) when (ex.Error == RemoteComputerError.ContentsChanged)
                {
                    // It has been deleted or changed there meanwhile, and the next version says so.
                    _logger.LogInformation(ex, "Another computer does not have all the files of a project any more.");
                }

                done += some.Sum(content => content.Size);
                lock (_gate)
                {
                    if (entry.Ahead.TryGetValue(partner.Key, out IReadOnlyList<RemoteContent>? ahead))
                        entry.Ahead[partner.Key] = [.. ahead.Where(content => !File.Exists(ProjectWriter.GetStorePath(file, content.Sha256)))];
                }

                // Every time the documents are read again.
                if (done < total && Stopwatch.GetElapsedTime(placedAt) < s_placeInterval) continue;

                await PlaceArrivedAsync(entry).ConfigureAwait(false);
                placedAt = Stopwatch.GetTimestamp();
            }

            if (hasLaterParts)
            {
                // By now it can be a later version. Its documents are what the commits belong to.
                await ReceiveVersionAsync(connection, entry, partner.Key, offer, offer.Commits is not null, offer.Threads is not null, hasGit: commits is not null, isLater: true, closing).ConfigureAwait(false);
                Track(TakeInAsync(entry));
                isAny = true;
            }

            if (media.Length > 0)
            {
                // The project is complete without them.
                foreach (IGrouping<bool, KeyValuePair<string, RemoteContent>> places in media.ToLookup(place => IsSentFile(place.Key)))
                {
                    // Those of messages can be on another drive.
                    EnsureRoom(places.Key ? places.First().Key : file, places.Sum(place => GetMissing(new RemoteContentFile(place.Value, place.Key))));
                }

                await FetchMediaAsync(connection, entry, partner.Key, media, known, offer.State.MessageFilesStamp, Show, size => done += size).ConfigureAwait(false);
                isAny = true;
            }

            if (entry.Problem is ProjectSyncProblem.NoDirectConnection or ProjectSyncProblem.StorageFull) SetProblem(entry, null);
        }
        finally
        {
            lock (_gate) entry.Arriving = null;
            Changed?.Invoke(entry.Id);
            partner.News.Set();
        }

        return isAny || wanted.Except(GetWanted(entry, partner.Key)).Any();

        void Show(long bytes, IReadOnlyList<RemoteContentFile> group)
        {
            lock (_gate)
            {
                bool isFirst = entry.Arriving?.Group is null;
                entry.Arriving = new Arriving(
                    partner.Key, done + bytes, total, group.Select(part => part.Content.Sha256).ToHashSet(StringComparer.Ordinal), bytes, group.Sum(part => part.Content.Size));
                if (!isFirst && Stopwatch.GetElapsedTime(entry.ShownAt) < s_showInterval) return;
                entry.ShownAt = Stopwatch.GetTimestamp();
            }

            Changed?.Invoke(entry.Id);
        }
    }


    private void EnsureRoom(string file, long missing)
    {
        if (_services.GetFreeSpace(Path.GetDirectoryName(file)!) is { } space && Math.Max(0, space - ReservedSpace) is var room && missing > room)
            throw new RemoteComputerException(RemoteComputerError.StorageFull) { Shortage = new RemoteStorageShortage(missing, room) };
    }

    // Puts the media of earlier versions where Git LFS looks for them, and the files of messages where their messages name them. asked is
    // what the computer told in its offer of the files that it has got.
    private async Task FetchMediaAsync(
        RemoteComputerConnection connection, Entry entry, RemotePublicKey computer, KeyValuePair<string, RemoteContent>[] media, ILookup<string, string> known,
        long? asked, Action<long, IReadOnlyList<RemoteContentFile>> show, Action<long> finish)
    {
        bool isDone = false;
        try
        {
            foreach (RemoteContent[] some in Group(media.Select(place => place.Value)))
            {
                HashSet<string> hashes = [.. some.Select(content => content.Sha256)];
                var coming = new List<RemoteContentFile>();
                foreach ((string path, RemoteContent content) in media.Where(place => hashes.Contains(place.Value.Sha256)))
                {
                    var place = new RemoteContentFile(content, path) { ExistingFolder = Path.GetDirectoryName(entry.Info.File) };
                    if (File.Exists(place.PartPath) || !await TryCopyAsync(known[content.Sha256], place, _closing.Token).ConfigureAwait(false)) coming.Add(place);
                }

                show(0, coming);
                try
                {
                    if (coming.Count > 0) await connection.ReceiveAsync(coming, new Progress(received => show(received.Done, coming)), _closing.Token).ConfigureAwait(false);
                }
                catch (RemoteComputerException ex) when (ex.Error == RemoteComputerError.ContentsChanged)
                {
                    // It has them no longer either, as after its older versions were combined, or does not have a file of a message yet.
                    _logger.LogInformation(ex, "Another computer does not have all the media of the earlier versions of a project, or all the files of its messages.");
                }

                finish(some.Sum(content => content.Size));
            }

            isDone = true;
        }
        finally
        {
            Settle(entry, computer, media, isDone, asked);
        }
    }

    // Takes off what there is nothing more to wait for, after it has been asked for. Others can have been added meanwhile.
    private void Settle(Entry entry, RemotePublicKey computer, KeyValuePair<string, RemoteContent>[] media, bool isDone, long? asked)
    {
        // The files of messages that are here. The computers that did not get one from here can ask again.
        KeyValuePair<string, RemoteContent>[] here = [.. media.Where(place => IsSentFile(place.Key) && File.Exists(place.Key))];
        // Those that did not come now do not come later either: every version tells anew what is missing of the media of earlier versions. The
        // files of messages are told of only when their threads change, so they are kept until the computer has got files.
        KeyValuePair<string, RemoteContent>[] over = isDone ? media : here;
        Dictionary<string, MissedFile> missed = over.Where(place => IsSentFile(place.Key) && !File.Exists(place.Key))
            .ToDictionary(place => place.Key, place => new MissedFile(place.Value, asked), SyncedFiles.PathComparer);
        bool isAskingAgain = false;
        Change(entry, project => (here.Length > 0 ? project.WithMessageFiles() : project).With(computer.Value, partner =>
        {
            SyncedPartner settled = partner with
            {
                Media = partner.Media.Except(over).ToDictionary(SyncedFiles.PathComparer),
                Missed = missed.Concat(partner.Missed).DistinctBy(file => file.Key, SyncedFiles.PathComparer).ToDictionary(SyncedFiles.PathComparer),
            };
            // The computer can have told of new files while this asked.
            SyncedPartner asking = settled.AskingAgain();
            isAskingAgain = asking != settled;
            return asking;
        }));
        if (here.Length > 0) Tell(entry);
        // They are asked for again, or forgotten when nothing names them (TidyAsync).
        if (isAskingAgain || missed.Count > 0) GetPartner(computer).Files.Set();
    }

    // A file of a message that did not come is forgotten once it is here after all, as from another computer, and once no conversation
    // names it any more.
    private async Task TidyAsync(RemotePublicKey computer)
    {
        foreach (Entry entry in GetEntries(computer))
        {
            if (entry.Info.Partners.GetValueOrDefault(computer.Value) is not { Missed.Count: > 0 } partner) continue;

            IReadOnlySet<string>? named;
            // Nothing is taken in meanwhile, which can move messages from one conversation to another.
            await entry.Files.WaitAsync(_closing.Token).ConfigureAwait(false);
            try
            {
                named = await FindNamedFilesAsync(entry.Info).ConfigureAwait(false);
            }
            finally
            {
                entry.Files.Release();
            }

            HashSet<string> here = [.. partner.Missed.Keys.Where(File.Exists)];
            HashSet<string> over = [.. here, .. partner.Missed.Keys.Where(place => named?.Contains(place) == false)];
            if (over.Count == 0) continue;

            Change(entry, project => (here.Count > 0 ? project.WithMessageFiles() : project).With(computer.Value,
                known => known with { Missed = known.Missed.Where(file => !over.Contains(file.Key)).ToDictionary(SyncedFiles.PathComparer) }));
            if (here.Count > 0) Tell(entry);
        }
    }

    // The conversations are others now, and a file that did not come may not be named any more.
    private void WakeForMissed(Entry entry)
    {
        foreach ((string key, SyncedPartner partner) in entry.Info.Partners)
        {
            if (partner.Missed.Count > 0 && RemotePublicKey.TryParse(key, out RemotePublicKey? computer)) GetPartner(computer).Files.Set();
        }
    }

    // How many bytes of the contents are not on the drive yet. What has come in part goes on where it has ended.
    private static long GetMissing(string file, RemoteContent content) => GetMissing(new RemoteContentFile(content, ProjectWriter.GetStorePath(file, content.Sha256)));

    private static long GetMissing(RemoteContentFile place)
        => File.Exists(place.Path) ? 0 : new FileInfo(place.PartPath) is { Exists: true } part ? Math.Max(0, place.Content.Size - part.Length) : place.Content.Size;

    private sealed class Progress(Action<RemoteContentProgress> report) : IProgress<RemoteContentProgress>
    {
        public void Report(RemoteContentProgress value) => report(value);
    }

    private static IEnumerable<RemoteContent[]> Group(IEnumerable<RemoteContent> contents)
    {
        var some = new List<RemoteContent>();
        long size = 0;
        foreach (RemoteContent content in contents)
        {
            if (some.Count > 0 && (some.Count == MaxTogether || size + content.Size > MaxBytesTogether))
            {
                yield return [.. some];
                some.Clear();
                size = 0;
            }

            some.Add(content);
            size += content.Size;
        }

        if (some.Count > 0) yield return [.. some];
    }

    // A file that has these contents can have been changed without a trace, so the copy is read.
    private async Task<bool> TryCopyAsync(IEnumerable<string> sources, RemoteContentFile place, CancellationToken cancellationToken)
    {
        if (File.Exists(place.Path)) return true;

        foreach (string source in sources)
        {
            string temporary = $"{place.Path}.{Guid.NewGuid():N}.tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(place.Path)!);
                await Task.Run(() => File.Copy(source, temporary), cancellationToken).ConfigureAwait(false);
                if (await ContentHashes.ComputeAsync(temporary, cancellationToken).ConfigureAwait(false) == place.Content)
                {
                    File.Move(temporary, place.Path, overwrite: true);
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The other computer has it as well.
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        return false;
    }

    // Puts what has arrived where the project looks for it. A window can have the project meanwhile.
    private async Task PlaceArrivedAsync(Entry entry)
    {
        string? project = null;
        string[] placed = [];
        await entry.Files.WaitAsync(_closing.Token).ConfigureAwait(false);
        try
        {
            // The files are part of what the version contains. What the user has done meanwhile has to be told from it first.
            if (entry.Info is not { File: { } file, Writing: null } || !File.Exists(file)) return;

            ProjectReading before = await ReadCopyAsync(entry, _closing.Token).ConfigureAwait(false);
            SyncedProject info = entry.Info;
            SyncedFiles files = PlaceStored(file, info.Files);
            placed = [.. info.Awaited.Keys.Where(place => !files.Awaited.ContainsKey(place))];
            if (placed.Length == 0) return;

            // They are there now, also when the project cannot be read this time.
            project = file;
            Change(entry, info => info with { Awaited = files.Awaited });
            await UpdateSharedFilesAsync(entry).ConfigureAwait(false);
            ProjectReading after = await ReadProjectAsync(file, files, CancellationToken.None).ConfigureAwait(false);
            lock (_gate) entry.Here = after.Paths.Keys.ToHashSet(StringComparer.Ordinal);
            // The user can also have saved something in the meantime. That is still to be counted by the next one who reads the project.
            if (ProjectVersionFile.GetDocumentsHash(after.Version) == ProjectVersionFile.GetDocumentsHash(before.Version))
                Change(entry, info => info with { Read = after.Contents });
        }
        catch (ProjectNotSyncableException ex)
        {
            _logger.LogWarning(ex, "A project cannot be read. Its files stay where they are. File: {File}", ex.File);
        }
        finally
        {
            entry.Files.Release();
        }

        if (project is not null) _services.OnFilesArrived(project, placed);
    }
}
