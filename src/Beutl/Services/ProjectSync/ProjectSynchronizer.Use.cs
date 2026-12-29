using System.Text;
using Beutl.Editor.VersionControl;
using Beutl.RemoteControl;
using Beutl.Services.ComputerExports;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.ProjectSync;

// How a project is, seen from this computer.
internal enum SyncedState
{
    // Both computers have the same.
    Same,
    // This computer has something that the other one lacks.
    Unsent,
    // The other computer has something that this one has not taken in yet.
    New,
    // Both have changed something, and a user has to choose.
    Both,
    // The other computer is getting files from this one.
    Sending,
    // This computer is getting files from the other one.
    Receiving,
}

// What there is to say about a project and one of the computers that share it. Done and Total are bytes, while files are on their way.
// Problem is why this computer does not get what the other one has, and ProblemThere why the other one does not get what is here.
// Version stands for what the other computer has in its copy, and is empty until something is there. HasArrived is set when what is new
// there is on this computer already. ListedId is what the other computer lists the project by. HasHistory is set when they share the
// version history, and NeedsLfs when that of the other one is of no use here without Git LFS.
internal sealed record SyncedStatus(
    string ListedId, RemotePublicKey Computer, SyncedState State, bool IsOnline, bool IsAutomatic, bool IsOpenThere,
    long Done = 0, long Total = 0, ProjectSyncProblem? Problem = null, ProjectSyncProblem? ProblemThere = null, string Version = "",
    bool HasArrived = false, bool HasHistory = false, bool NeedsLfs = false);

// What the user and the windows do with the projects.
internal sealed partial class ProjectSynchronizer
{
    // How long the opening of a project waits for another computer. It goes on with what is here then.
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan s_quiet = TimeSpan.FromSeconds(2);

    // What there is to say about the project of a file, for each computer that shares it.
    public IReadOnlyList<SyncedStatus> GetStatuses(string file)
    {
        if (FindEntry(file) is not { } entry) return [];

        string[] online = [.. _host.OnlinePeers.Select(peer => peer.Key)];
        lock (_gate) return Describe(entry, online);
    }

    // The same for every project that is here and shared, by its file.
    public IReadOnlyDictionary<string, IReadOnlyList<SyncedStatus>> GetStatuses()
    {
        string[] online = [.. _host.OnlinePeers.Select(peer => peer.Key)];
        var statuses = new Dictionary<string, IReadOnlyList<SyncedStatus>>(SyncedFiles.PathComparer);
        lock (_gate)
        {
            foreach (Entry entry in _projects.Values)
            {
                if (entry.Info is { File: { } file, Partners.Count: > 0 }) statuses[file] = Describe(entry, online);
            }
        }

        return statuses;
    }

    // How much there is of each file that a project here waits for, from 0 to 1, by the place that it goes to.
    public IReadOnlyDictionary<string, double> GetArrivals()
    {
        var arrivals = new Dictionary<string, double>(SyncedFiles.PathComparer);
        lock (_gate)
        {
            foreach (Entry entry in _projects.Values.Where(entry => entry.Info.Partners.Count > 0))
            {
                foreach ((string place, RemoteContent content) in entry.Info.Awaited)
                {
                    arrivals[place] = entry.Arriving is { Group: { } group, GroupTotal: > 0 } arriving && group.Contains(content.Sha256)
                        ? (double)arriving.GroupDone / arriving.GroupTotal : 0;
                }
            }
        }

        return arrivals;
    }

    // A project here waits for the file.
    public bool IsArriving(string file)
    {
        string path = Path.GetFullPath(file);
        lock (_gate) return _projects.Values.Any(entry => entry.Info.Partners.Count > 0 && entry.Info.Awaited.Keys.Contains(path, SyncedFiles.PathComparer));
    }

    // Files are on their way to this computer.
    public bool IsReceiving { get { lock (_gate) return _projects.Values.Any(entry => entry.Arriving is not null); } }

    // Under _gate.
    private static IReadOnlyList<SyncedStatus> Describe(Entry entry, string[] online) =>
    [
        .. entry.Info.Partners.Select(partner => RemotePublicKey.TryParse(partner.Key, out RemotePublicKey? computer)
            ? Describe(entry, computer, partner.Value, online.Contains(partner.Key)) : null).OfType<SyncedStatus>(),
    ];

    private static SyncedStatus Describe(Entry entry, RemotePublicKey computer, SyncedPartner partner, bool isOnline)
    {
        string listed = partner.ListedId ?? entry.Id.ToString();
        // It has just been asked to take the project.
        if (partner.State is not { } there) return new SyncedStatus(listed, computer, SyncedState.Unsent, isOnline, partner.IsAutomatic, IsOpenThere: false);

        var status = new SyncedStatus(listed, computer, SyncedState.Same, isOnline, partner.IsAutomatic, isOnline && there.IsOpen)
        {
            Version = there.Contents,
            HasArrived = partner.Arrived is not null,
            // A version that was just made here is not there yet.
            HasHistory = there.Commit is { } commit && entry.Info.Commit is not null && (commit == entry.Info.Commit || commit == partner.SeenCommit),
            NeedsLfs = partner.NeedsLfs,
            Problem = entry.Problem,
            ProblemThere = !isOnline ? null : there.Problem switch
            {
                RemoteComputerProjectProblem.NoDirectConnection => ProjectSyncProblem.NoDirectConnection,
                RemoteComputerProjectProblem.StorageFull => ProjectSyncProblem.StorageFull,
                RemoteComputerProjectProblem.Outdated => ProjectSyncProblem.Outdated,
                RemoteComputerProjectProblem.Failed => ProjectSyncProblem.Failed,
                _ => null,
            },
        };
        if (entry.Arriving is { } arriving && arriving.Computer.Equals(computer))
            return status with { State = SyncedState.Receiving, Done = arriving.Done, Total = arriving.Total };
        // Also before the other computer has asked for the files again, as after a start.
        if (isOnline && there.Missing is { } missing)
            return status with { State = SyncedState.Sending, Done = Math.Min(entry.Offers.GetValueOrDefault(computer)?.Done ?? 0, missing), Total = missing };

        return status with
        {
            State = ProjectChanges.Compare(entry.Info.Changes, there.Changes) switch
            {
                ProjectOrder.Newer => SyncedState.Unsent,
                ProjectOrder.Older => SyncedState.New,
                ProjectOrder.Both => SyncedState.Both,
                _ => SyncedState.Same,
            },
        };
    }

    // ---- what the user does

    // Begins to keep a project of this computer the same with another one, which makes a copy of it. Throws a RemoteComputerException
    // or a RemoteRpcException when that computer cannot be asked, and a ProjectNotSyncableException when the project cannot be there.
    // Returns how many files go along that are not in the folder of the project, and their size.
    public async Task<(int Count, long Size)> SendAsync(string file, RemotePublicKey computer, CancellationToken cancellationToken)
    {
        ThrowIfOffline(computer);
        (Entry entry, ProjectReading reading) = await ReadForOthersAsync(file, cancellationToken).ConfigureAwait(false);
        RemoteContent[] elsewhere = [.. reading.Version.Sources.SelectMany(source => source.Files).Select(part => part.Content)];
        Partner partner = GetPartner(computer);
        // Whoever told the other computer about the project before it has agreed would hear that it is not there.
        await partner.Talking.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool isNew = false;
        try
        {
            lock (_gate) entry.SendingTo.Add(computer);
            isNew = Share(entry, computer);
            using ComputerConnections.Lease lease = await _connections.OpenAsync(computer, cancellationToken).ConfigureAwait(false);
            await lease.Connection.RequestAsync(
                RemoteComputerProjectMethods.Capability, RemoteComputerProjectMethods.Send, Describe(entry, computer), cancellationToken).ConfigureAwait(false);
            return (elsewhere.Length, elsewhere.Sum(content => content.Size));
        }
        catch when (isNew)
        {
            await ForgetAsync(entry, computer, isCalledBack: false).ConfigureAwait(false);
            throw;
        }
        finally
        {
            lock (_gate) entry.SendingTo.Remove(computer);
            partner.Talking.Release();
            // The other computer may have asked meanwhile, and did not hear of the project.
            partner.News.Set();
        }
    }

    // A connection would wait for it to come.
    private void ThrowIfOffline(RemotePublicKey computer)
    {
        if (!IsOnline(computer)) throw new RemoteComputerException(RemoteComputerError.Offline);
    }

    // Makes a copy of a project of another computer here. id is the one that it has in projects/list. Returns the project file once the
    // project can be opened; its files can still be on their way.
    public async Task<string> CopyHereAsync(RemotePublicKey computer, string id, CancellationToken cancellationToken)
    {
        ThrowIfOffline(computer);
        Partner partner = GetPartner(computer);
        lock (_gate) partner.Joining++;
        Entry entry;
        try
        {
            using ComputerConnections.Lease lease = await _connections.OpenAsync(computer, cancellationToken).ConfigureAwait(false);
            RemoteComputerProjectState state = await lease.Connection.RequestAsync<RemoteComputerProjectJoinParams, RemoteComputerProjectState>(
                RemoteComputerProjectMethods.Capability, RemoteComputerProjectMethods.Join, new RemoteComputerProjectJoinParams(id), cancellationToken).ConfigureAwait(false);
            await AcceptAsync(computer, state).ConfigureAwait(false);
            entry = FindEntry(state.Id)!;
            string? listed = id == state.Id.ToString() ? null : id;
            if (entry.Info.Partners.GetValueOrDefault(computer.Value)?.ListedId != listed)
                Change(entry, project => project.With(computer.Value, partner => partner with { ListedId = listed }));
        }
        finally
        {
            lock (_gate) partner.Joining--;
        }

        var written = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<Guid> check = _ =>
        {
            lock (_gate)
            {
                if (entry.Info is { File: { } file, Writing: null }) written.TrySetResult(file);
                else if (entry.Problem is { } problem) written.TrySetException(new ProjectSyncException(problem));
                else if (!entry.Info.Partners.ContainsKey(computer.Value)) written.TrySetException(new RemoteComputerException(RemoteComputerError.NotLinked));
            }
        };
        Changed += check;
        try
        {
            check(entry.Id);
            return await written.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Track(LeaveAsync(entry, computer, isCalledBack: true));
            throw;
        }
        finally
        {
            Changed -= check;
        }
    }

    // The two computers go on with what they have.
    public Task LeaveAsync(Guid id, RemotePublicKey computer)
        => FindEntry(id) is { } entry ? LeaveAsync(entry, computer, isCalledBack: false) : Task.CompletedTask;

    private Task LeaveAsync(Entry entry, RemotePublicKey computer, bool isCalledBack)
        => Task.WhenAll(ForgetAsync(entry, computer, isCalledBack), TellOfEndAsync(entry.Id, computer));

    private async Task TellOfEndAsync(Guid id, RemotePublicKey computer)
    {
        try
        {
            if (!IsOnline(computer)) return;

            using ComputerConnections.Lease lease = await _connections.OpenAsync(computer, _closing.Token).ConfigureAwait(false);
            // By now the two can share it again, and the other computer would take this for the end of that.
            if (FindEntry(id)?.Info.Partners.ContainsKey(computer.Value) == true) return;

            await lease.Connection.RequestAsync(
                RemoteComputerProjectMethods.Capability, RemoteComputerProjectMethods.Leave, new RemoteComputerProjectParams(id), _closing.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsForLater(ex) || (ex is OperationCanceledException && _closing.IsCancellationRequested))
        {
            // It hears of it when it next asks about the project.
            _logger.LogInformation(ex, "Another computer could not be told that a project is not kept the same any more.");
        }
    }

    public void SetAutomatic(Guid id, RemotePublicKey computer, bool isAutomatic)
    {
        if (FindEntry(id) is not { } entry) return;

        Change(entry, project => project.With(computer.Value, partner => partner with { IsAutomatic = isAutomatic }));
        if (isAutomatic) GetPartner(computer).Wake();
    }

    // Makes the project the same on both computers now, also while a window shows it. Throws what the opening of a connection does. False
    // when something new cannot be taken in, as while an export uses the project.
    public async Task<bool> SynchronizeAsync(Guid id, RemotePublicKey computer, CancellationToken cancellationToken)
    {
        if (FindEntry(id) is not { } entry) return true;

        ThrowIfOffline(computer);
        SetProblem(entry, null);
        await RefreshAsync(entry, cancellationToken).ConfigureAwait(false);
        await ExchangeAsync(GetPartner(computer), [entry], isAsked: true, cancellationToken).ConfigureAwait(false);
        bool isDone = await TakeInNowAsync(entry).ConfigureAwait(false);
        GetPartner(computer).TryAgain();
        return isDone;
    }

    // Takes in what is here already, also while a window shows the project.
    public async Task<bool> TakeInNowAsync(Guid id) => FindEntry(id) is { } entry && await TakeInNowAsync(entry).ConfigureAwait(false);

    private async Task<bool> TakeInNowAsync(Entry entry)
        => (FindNew(entry, isAsked: true) ?? FindParts(entry)) is not { } from || await ReplaceAsync(entry, () => WriteAsync(entry, from, isChosen: false)).ConfigureAwait(false);

    // For a project that both computers have changed. Either one takes the version of the other one, or stays with its own, which the
    // other one takes. The version that nobody uses stays in the history of its project, or as a project of its own. False when it cannot
    // be done now.
    public async Task<bool> ChooseAsync(Guid id, RemotePublicKey computer, bool isOther)
    {
        if (FindEntry(id) is not { } entry) return true;

        if (isOther)
        {
            // It is news when it was told and could not come.
            if (IsBehind(entry, computer, isAsked: true)) await ExchangeAsync(GetPartner(computer), [entry], isAsked: true, _closing.Token).ConfigureAwait(false);
            return await ReplaceAsync(entry, () => WriteAsync(entry, computer.Value, isChosen: true)).ConfigureAwait(false);
        }

        if (!await RefreshAsync(entry, _closing.Token).ConfigureAwait(false)) return false;

        await StayAsync(entry, computer).ConfigureAwait(false);
        GetPartner(computer).News.Set();
        return true;
    }

    // The version of the other computer stays in the history when it is here. Otherwise the other one sees to it when it hears of the choice.
    private async Task StayAsync(Entry entry, RemotePublicKey computer)
    {
        await entry.Files.WaitAsync(_closing.Token).ConfigureAwait(false);
        try
        {
            Change(entry, project => project.Partners.GetValueOrDefault(computer.Value)?.State is { } state
                ? (project with
                {
                    Changes = ProjectChanges.Add(ProjectChanges.Merge(project.Changes, state.Changes), project.Copy),
                    Replaced = [.. project.Replaced.Append(state.Contents).Distinct()],
                }).With(computer.Value, partner => partner with { Arrived = null })
                : project);
            if (entry.Info is not { File: { } file } || entry.Info.Partners.GetValueOrDefault(computer.Value)?.Parts?.Commit is null) return;

            RemoteComputerProjectVersion version = await ProjectVersionFile.ReadAsync(_files.GetArrivedPath(entry.Id, computer), _closing.Token).ConfigureAwait(false);
            await RecordAsync(file, SafetyMessage, SnapshotKind.Safety).ConfigureAwait(false);
            ProjectReading own = await ReadCopyAsync(entry, _closing.Token).ConfigureAwait(false);
            if (await JoinHistoryAsync(entry, file, computer, version, isTaken: false, isChosen: true, FindOwnFiles(own.Version), await FindChangedAsync(file).ConfigureAwait(false))
                    .ConfigureAwait(false) is { } joined)
                Change(entry, project => project with { Commit = joined.Commit, Media = joined.Media });
        }
        catch (Exception ex) when (IsNotWritable(ex))
        {
            _logger.LogWarning(ex, "The version of another computer is not in the history of a project yet. It comes from there.");
        }
        finally
        {
            entry.Files.Release();
        }
    }

    // Puts back what was in the project before a version of another computer took its place. The other computers get that, too. False
    // when it cannot be done now.
    public async Task<bool> UndoAsync(Guid id)
        => FindEntry(id) is not { Info.Previous: not null } entry || await ReplaceAsync(entry, () => WriteBackAsync(entry)).ConfigureAwait(false);

    // The window that has the project opens it again, and must not wait for the computers then.
    private async Task<bool> ReplaceAsync(Entry entry, Func<Task<bool>> write)
    {
        if (entry.Info.File is not { } file) return await write().ConfigureAwait(false);

        lock (_gate) entry.IsBeingReplaced = true;
        try
        {
            bool isWritten = false;
            await _services.ReplaceAsync(file, async () =>
            {
                isWritten = await write().ConfigureAwait(false);
                return entry.Info.File ?? file;
            }).ConfigureAwait(false);
            return isWritten;
        }
        finally
        {
            lock (_gate) entry.IsBeingReplaced = false;
        }
    }

    private async Task<bool> WriteBackAsync(Entry entry)
    {
        await entry.Files.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_closing.IsCancellationRequested || entry.Info is not { File: { } file, Previous: { } previous }) return false;

            RemoteComputerProjectVersion version = await ProjectVersionFile.ReadAsync(_files.GetPreviousPath(entry.Id), CancellationToken.None).ConfigureAwait(false);
            string taken = entry.Info.Contents;
            ProjectReading before = await ReadCopyAsync(entry, CancellationToken.None).ConfigureAwait(false);
            // The user has gone on with the version that is to go.
            if (entry.Info.Contents != taken) await KeepAsync(file, before, entry.Info.Foreign).ConfigureAwait(false);

            var known = new Dictionary<string, SyncedSource>(entry.Info.Sources, StringComparer.Ordinal);
            foreach ((string id, SyncedSource source) in previous.Sources) known[id] = source;
            ProjectWriter writer = await ProjectWriter.PrepareAsync(
                file, version, new SyncedFiles(known, previous.Awaited, entry.Info.Foreign), _services, CancellationToken.None).ConfigureAwait(false);
            Change(entry, project => project with { Foreign = [.. project.Foreign.Union(writer.Files.Foreign)] });
            writer.Write();
            MoveAside(writer.Files, before);
            SyncedFiles files = PlaceStored(file, writer.Files);
            (string read, IReadOnlyDictionary<string, SyncedSource> sources) = await ReadWrittenAsync(
                entry, file, files, ProjectVersionFile.GetHash(version)).ConfigureAwait(false);
            Change(entry, project =>
            {
                entry.Problem = null;
                return project with
                {
                    Changes = ProjectChanges.Add(project.Changes, project.Copy),
                    ChangedAt = DateTimeOffset.UtcNow,
                    Contents = read,
                    Read = read,
                    Sources = sources,
                    Awaited = files.Awaited,
                    Foreign = files.Foreign,
                    Previous = null,
                    Unseen = null,
                };
            });
            await UpdateSharedFilesAsync(entry).ConfigureAwait(false);
            // It is a version like any other that was brought back.
            if (previous.Commit is { } commit) await RecordAsync(file, $"beutl: restore project state from {commit[..Math.Min(7, commit.Length)]}", SnapshotKind.Restore).ConfigureAwait(false);
            string? tip = await ReadCommitAsync(file, CancellationToken.None).ConfigureAwait(false);
            Change(entry, project => project with { Commit = tip });
            Tell(entry);
            return true;
        }
        catch (Exception ex) when (IsNotWritable(ex))
        {
            _logger.LogError(ex, "Could not put back the version of a project that was here before.");
            SetProblem(entry, ProjectSyncProblem.Failed);
            return false;
        }
        finally
        {
            entry.Files.Release();
        }
    }

    // ---- what the windows do

    // A window is about to show the project of a file, and reads it afterwards. Asks the computers that share it, for a short while, and
    // takes in what they have. close has the window let go of the project when it is loaded without being shown, and tells whether it did.
    // Returns the project file, which can have another name then.
    public async Task<string> BringUpToDateAsync(string file, Func<Task<bool>> close)
    {
        if (FindEntry(file) is not { } entry) return file;

        lock (_gate)
        {
            if (entry.IsBeingReplaced || entry.IsShown) return file;
        }

        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token))
        {
            limit.CancelAfter(s_patience);
            // Without a direct connection nothing can come from there.
            await Task.WhenAll(entry.Info.Partners.Where(partner => partner.Value.IsAutomatic && entry.Problem is not ProjectSyncProblem.NoDirectConnection)
                .Select(partner => RemotePublicKey.TryParse(partner.Key, out RemotePublicKey? computer) && IsOnline(computer)
                    ? ExchangeAsync(GetPartner(computer), [entry], isAsked: false, limit.Token) : Task.CompletedTask)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }

        if ((FindNew(entry) ?? FindParts(entry)) is { } from && File.Exists(entry.Info.File) && await close())
        {
            await WriteAsync(entry, from, isChosen: false);
            return entry.Info.File;
        }

        // Git can have written documents of the project while no window had it. Once the user has changed them, nobody can tell any more
        // whose names are in them.
        await entry.Files.WaitAsync();
        try
        {
            await PutOwnNamesAsync(entry, CancellationToken.None);
            if (entry.Info is { File: { } own, Partners.Count: > 0, Writing: null } && File.Exists(own) && await ReadCommitAsync(own, CancellationToken.None) != entry.Info.Commit)
                await ReadCopyAsync(entry, CancellationToken.None);
        }
        catch (ProjectNotSyncableException ex)
        {
            _logger.LogWarning(ex, "A project cannot be kept the same with another computer. File: {File}", ex.File);
        }
        finally
        {
            entry.Files.Release();
        }

        return file;
    }

    // A window shows the project now. Returns the computer whose version the user sees for the first time, or null.
    public RemotePublicKey? OnShown(string file)
    {
        if (FindEntry(file) is not { } entry) return null;

        string? from;
        lock (_gate)
        {
            entry.IsShown = true;
            from = entry.Info.Unseen;
        }

        Change(entry, project => project.Unseen is null && !project.IsUntouched ? project : project with { Unseen = null, IsUntouched = false });
        Tell(entry);
        return RemotePublicKey.TryParse(from, out RemotePublicKey? computer) ? computer : null;
    }

    // No window shows the project any more. The other computers get what has been changed.
    public void OnLeft(string file)
    {
        if (FindEntry(file) is not { } entry) return;

        lock (_gate)
        {
            entry.IsShown = false;
            if (_closing.IsCancellationRequested) return;

            entry.Leaving = LeaveFilesAsync(entry);
        }

        Track(entry.Leaving);
    }

    private async Task LeaveFilesAsync(Entry entry)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        if (!await RefreshAsync(entry, _closing.Token).ConfigureAwait(false)) return;

        // The window does not read what was in the places of these any more.
        if (entry.Info.Awaited.Count > 0) await PlaceArrivedAsync(entry).ConfigureAwait(false);
        Tell(entry);
        await TakeInAsync(entry).ConfigureAwait(false);
    }

    // A window has written files of the project, on any thread. The user is not done with it, so nobody is told, but the user can see
    // that something is to be sent.
    public void OnSaved(string file)
    {
        if (FindEntry(file) is not { } entry) return;

        lock (_gate)
        {
            if (entry.IsLooking || _closing.IsCancellationRequested) return;

            entry.IsLooking = true;
        }

        Track(LookLaterAsync(entry));
    }

    // Most saves do not come alone.
    private async Task LookLaterAsync(Entry entry)
    {
        await Task.Delay(s_quiet, _closing.Token).ConfigureAwait(false);
        lock (_gate) entry.IsLooking = false;
        await RefreshAsync(entry, _closing.Token).ConfigureAwait(false);
    }

    // Reads what is in the project now.
    internal Task LookAsync(string file) => FindEntry(file) is { } entry ? RefreshAsync(entry, _closing.Token) : Task.CompletedTask;

    // Nobody here reads or writes the documents and the media of the project until the result is disposed. For whoever moves them: on
    // Windows, a folder stays where it is while somebody has one of its files open, and a project is read right after its window has left it.
    public async Task<IDisposable?> HoldFilesAsync(string file)
    {
        if (FindEntry(file) is not { } entry) return null;

        await entry.Files.WaitAsync().ConfigureAwait(false);
        return Disposable.Create(() => entry.Files.Release());
    }

    // The project is another file now.
    public void OnMoved(string before, string file)
    {
        if (FindGone(before) is { } entry) Change(entry, project => SyncedProjectStore.Move(project, Path.GetFullPath(file)));
    }

    // The user has deleted the project here. The other computers keep it.
    public void OnDeleted(string file)
    {
        if (FindGone(file) is not { } entry) return;

        Remove(entry);
        foreach (string partner in entry.Info.Partners.Keys)
        {
            if (RemotePublicKey.TryParse(partner, out RemotePublicKey? computer)) Track(TellOfEndAsync(entry.Id, computer));
        }
    }

    // For a file that is not there any more, so that only its name can be compared.
    private Entry? FindGone(string file)
    {
        lock (_gate) return _projects.Values.FirstOrDefault(entry => entry.Info.File is { } own && SyncedFiles.PathComparer.Equals(own, Path.GetFullPath(file)));
    }

    // Before Beutl closes: lets the other computers get the documents of what has been changed, for as long as limit. The files go on
    // when both are there again.
    public async Task FinishAsync(TimeSpan limit)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        ending.CancelAfter(limit);
        var changed = new AsyncSignal();
        Action<Guid> wake = _ => changed.Set();
        EventHandler wakeToo = (_, _) => changed.Set();
        Changed += wake;
        _host.PeersChanged += wakeToo;
        try
        {
            // What the windows have just let go of is looked at first.
            Entry[] entries;
            Task leaving;
            lock (_gate)
            {
                entries = [.. _projects.Values.Where(entry => entry.Info.File is not null && entry.Info.Partners.Count > 0)];
                leaving = Task.WhenAll(entries.Select(entry => entry.Leaving));
            }

            await leaving.WaitAsync(ending.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            ending.Token.ThrowIfCancellationRequested();

            while (entries.Any(IsAwaitedElsewhere)) await changed.WaitAsync(ending.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The next time.
        }
        finally
        {
            Changed -= wake;
            _host.PeersChanged -= wakeToo;
        }
    }

    // A computer that is there lacks the documents.
    private bool IsAwaitedElsewhere(Entry entry)
    {
        string[] online = [.. _host.OnlinePeers.Select(peer => peer.Key)];
        lock (_gate)
        {
            return entry.Problem is null && entry.Info.Partners.Any(partner => partner.Value is { IsAutomatic: true, State: { } state } && online.Contains(partner.Key)
                && ProjectChanges.Compare(entry.Info.Changes, state.Changes) == ProjectOrder.Newer
                && !(RemotePublicKey.TryParse(partner.Key, out RemotePublicKey? computer) && entry.Offers.TryGetValue(computer, out Offer? offer) && offer.IsVersionThere
                    && ProjectChanges.Compare(offer.Changes, entry.Info.Changes) == ProjectOrder.Same));
        }
    }

    // ---- the end of it

    // isCalledBack is set when the one who sent the project does not want that any more, or the one who was getting it. shares is what
    // entry.Shares was when the computer was asked.
    private async Task ForgetAsync(Entry entry, RemotePublicKey computer, bool isCalledBack, int? shares = null)
    {
        bool wasPartner = false;
        Change(entry, project =>
        {
            // The two can share the project again by now, or this computer is just sending it there: that is not what the end is about.
            bool isAboutBefore = isCalledBack && (entry.SendingTo.Contains(computer) || (shares is { } then && then != entry.Shares));
            wasPartner = project.Partners.ContainsKey(computer.Value) && !isAboutBefore;
            return wasPartner ? project with { Partners = project.Partners.Where(partner => partner.Key != computer.Value).ToDictionary() } : project;
        });
        // A computer that does not share the project has no say in it.
        if (!wasPartner) return;

        Offer? offer;
        lock (_gate) entry.Offers.Remove(computer, out offer);
        offer?.Dispose();
        // Its documents can be on their way into the folder right now, and by the time that they are there, the computer can share the
        // project again. What has come from there since then stays.
        await entry.Files.WaitAsync().ConfigureAwait(false);
        SyncedProject info = entry.Info;
        if (IsKept(entry) && !info.Partners.ContainsKey(computer.Value))
        {
            Delete(_files.GetArrivedPath(entry.Id, computer));
            Delete(_files.GetCommitsPath(entry.Id, computer));
            Delete(_files.GetTranscriptsPath(entry.Id, computer));
        }

        await UpdateSharedFilesAsync(entry).ConfigureAwait(false);
        if (info is { File: null, Partners.Count: 0 }) Remove(entry);
        entry.Files.Release();
        if (info.Partners.Count > 0) return;

        // The rest stays, so that the two copies can be told apart when somebody begins anew. But when it was called back, what is here is
        // no use without the files that are still to come.
        if (info is not { Awaited.Count: > 0, File: { } file } || !IsKept(entry)) return;
        if (isCalledBack && info.IsUntouched) await DeleteAsync(entry, file).ConfigureAwait(false);
        else _services.OnFilesArrived(file, [.. info.Awaited.Keys]);
    }

    // Not when the user has opened it meanwhile, or when it is being sent again.
    private async Task DeleteAsync(Entry entry, string file)
    {
        bool isDone = false;
        await _services.TryChangeAsync(file, async () =>
        {
            await entry.Files.WaitAsync().ConfigureAwait(false);
            isDone = entry.Info.Partners.Count == 0;
            try
            {
                if (isDone && ProjectDiskDeletion.Resolve(file, _services.ProtectedFolders) is { IsFolder: true } own) ProjectDiskDeletion.Delete(own);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not delete the part of a project that has arrived.");
            }
            finally
            {
                if (isDone) Remove(entry);
                entry.Files.Release();
            }
        }).ConfigureAwait(false);
        if (isDone) await _services.RemoveProjectAsync(file).ConfigureAwait(false);
    }

    private void Remove(Entry entry)
    {
        bool isRemoved;
        lock (_gate) isRemoved = TryRemove(entry);
        if (isRemoved) Changed?.Invoke(entry.Id);
    }

    // Under _gate.
    private bool TryRemove(Entry entry)
    {
        if (_isClosed || !IsKept(entry)) return false;

        _projects.Remove(entry.Id);
        foreach (Offer offer in entry.Offers.Values) offer.Dispose();
        entry.Offers.Clear();
        try
        {
            _files.Delete(entry.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete what is known of a project.");
        }

        return true;
    }

    private static void Delete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nobody reads it any more.
        }
    }

    // A computer that is not linked any more gets nothing either.
    private void OnLinksChanged(object? sender, EventArgs e)
    {
        Entry[] entries;
        lock (_gate) entries = [.. _projects.Values];
        foreach (Entry entry in entries)
        {
            foreach (string partner in entry.Info.Partners.Keys.ToArray())
            {
                if (RemotePublicKey.TryParse(partner, out RemotePublicKey? computer) && !_store.IsLinked(computer)) Track(ForgetAsync(entry, computer, isCalledBack: false));
            }
        }
    }
}
