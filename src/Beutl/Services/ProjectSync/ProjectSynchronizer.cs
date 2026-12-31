using System.Text;
using System.Text.Json;
using Beutl.Editor;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.RemoteControl;
using Beutl.Serialization;
using Beutl.Services.ComputerExports;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.ProjectSync;

// Why a project is not the same on two computers, although it should be.
internal enum ProjectSyncProblem
{
    // The two computers do not reach each other directly.
    NoDirectConnection,
    // This computer has no room for the files.
    StorageFull,
    // The project needs a newer Beutl than that of this computer.
    Outdated,
    // The other computer runs a Beutl that cannot do this.
    Unsupported,
    // A document cannot be read, or is not in the folder of the project.
    Unreadable,
    // The version of the other computer could not be written into the folder.
    Failed,
}

// Keeps projects the same with linked computers. Each one has a copy, and the copies count their changes (ProjectChanges). When a project
// is closed, the computers that share it are told, and each gets the new version by itself. It takes the version in when no window has the
// project: in the background, or before a window opens it. When both have changed something, the user chooses one, and nothing
// happens until then.
//
// The files of a project are read and written under Entry.Files. Whoever needs the windows to let go of the project does that first.
internal sealed partial class ProjectSynchronizer : IAsyncDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<ProjectSynchronizer>();
    private readonly RemoteDesktopHost _host;
    private readonly RemoteDeviceStore _store;
    private readonly ProjectSyncServices _services;
    private readonly SyncedProjectStore _files;
    private readonly ComputerConnections _connections;
    private readonly object _gate = new();
    // Both are guarded by _gate.
    private readonly Dictionary<Guid, Entry> _projects = [];
    private readonly Dictionary<RemotePublicKey, Partner> _partners = [];
    private readonly HashSet<Task> _running = [];
    // Folders that are about to be made for projects. Guarded by itself.
    private readonly HashSet<string> _reserved = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _closing = new();
    // Nothing is kept from now on. Guarded by _gate.
    private bool _isClosed;

    // connections has the capabilities of ConnectionCapabilities, and stays when this goes.
    public ProjectSynchronizer(
        RemoteDesktopHost host, RemoteDeviceStore store, ComputerConnections connections, string directory, ProjectSyncServices services)
    {
        _host = host;
        _store = store;
        _services = services;
        _files = new SyncedProjectStore(directory);
        _connections = connections;
        foreach (SyncedProject project in _files.Read(ex => _logger.LogWarning(ex, "Could not read what is known of a project that is kept the same with another computer.")))
            _projects[project.Id] = new Entry(project);

        _store.Changed += OnLinksChanged;
        foreach (Entry entry in _projects.Values.ToArray())
        {
            foreach (string partner in entry.Info.Partners.Keys)
            {
                if (RemotePublicKey.TryParse(partner, out RemotePublicKey? key)) GetPartner(key).Wake();
            }

            // Beutl ended in the middle of it.
            if (entry.Info.Writing is not null) Track(TakeInAsync(entry));
        }
    }

    // Something about a project has changed. Raised on any thread.
    public event Action<Guid>? Changed;

    // A project, with what is going on with it now. The windows and the computers take part in what happens to it.
    private sealed class Entry(SyncedProject info)
    {
        // Guarded by _gate.
        public SyncedProject Info { get; set; } = info;

        public Guid Id { get; } = info.Id;

        // Held by whoever reads or writes the files of the project.
        public SemaphoreSlim Files { get; } = new(1);

        // The rest is guarded by _gate, too.
        public bool IsShown { get; set; }

        // A window is about to read the project that this has just written.
        public bool IsBeingReplaced { get; set; }

        // Looks at what a window has just let go of.
        public Task Leaving { get; set; } = Task.CompletedTask;

        // Something is being taken in, and there can be more of it.
        public bool IsTakingIn { get; set; }

        public bool HasTakeIn { get; set; }

        // Somebody is about to look at what a window has saved.
        public bool IsLooking { get; set; }

        // The computers that the project is just being sent to. They do not know of it before they have agreed.
        public HashSet<RemotePublicKey> SendingTo { get; } = [];

        // How often one of the two has sent the project to the other one, or copied it.
        public int Shares { get; set; }

        public ProjectSyncProblem? Problem { get; set; }

        // How often what a computer has could not be taken in since Beutl was started, by what it was.
        public Dictionary<(RemotePublicKey Computer, string What), int> Failures { get; } = [];

        public Dictionary<RemotePublicKey, Offer> Offers { get; } = [];

        // The contents that the copy had when it was last read; null before that.
        public IReadOnlySet<string>? Here { get; set; }

        // What a version still lacks that has come from a computer and waits for the windows to let go of the project.
        public Dictionary<RemotePublicKey, IReadOnlyList<RemoteContent>> Ahead { get; } = [];

        public Arriving? Arriving { get; set; }

        public long ShownAt { get; set; }
    }

    // Another computer, with the two loops that talk to it and that get files from it.
    private sealed class Partner(RemotePublicKey key)
    {
        public RemotePublicKey Key => key;

        // One conversation about the projects at a time.
        public SemaphoreSlim Talking { get; } = new(1);

        public AsyncSignal News { get; } = new();

        public AsyncSignal Files { get; } = new();

        // End the pause that each loop makes after a failure.
        public AsyncSignal NewsAgain { get; } = new();

        public AsyncSignal FilesAgain { get; } = new();

        // Looks at what nobody has read since the start.
        public Task Looking { get; set; } = Task.CompletedTask;

        // Guarded by _gate. The computer may know of projects already that this one is only about to know.
        public int Joining { get; set; }

        public void Wake()
        {
            News.Set();
            Files.Set();
        }

        public void TryAgain()
        {
            Wake();
            NewsAgain.Set();
            FilesAgain.Set();
        }
    }

    // ---- the projects

    public IReadOnlyList<SyncedProject> Projects { get { lock (_gate) return [.. _projects.Values.Select(entry => entry.Info)]; } }

    // The project of a file, or null when it is not kept the same with another computer.
    public SyncedProject? Find(string file)
    {
        Entry? entry = FindEntry(file);
        lock (_gate) return entry?.Info;
    }

    // Windows ask for this on the UI thread. Looking at the drive takes a while, and very long for a folder in a network that does not
    // answer, so it is only done for a file of the same name in another place, which can be the same one by a link.
    private Entry? FindEntry(string file)
    {
        string path = Path.GetFullPath(file);
        (Entry Entry, string File)[] alike;
        lock (_gate)
        {
            alike =
            [
                .. _projects.Values.Where(entry => entry.Info.File is { } own && IsSameName(Path.GetFileName(own), Path.GetFileName(path)))
                    .Select(entry => (entry, entry.Info.File!)),
            ];
        }

        return Array.Find(alike, other => SyncedFiles.PathComparer.Equals(other.File, path)) is { Entry: { } entry }
            ? entry : Array.Find(alike, other => IsSameFile(other.File, path)).Entry;
    }

    private static bool IsSameName(string first, string second)
        => string.Equals(first.Normalize(), second.Normalize(), StringComparison.OrdinalIgnoreCase);

    private static bool IsSameFile(string first, string second)
        => SyncedFiles.PathComparer.Equals(Path.GetFullPath(first), Path.GetFullPath(second))
           || string.Equals(ProjectSession.Canonicalize(first), ProjectSession.Canonicalize(second), StringComparison.Ordinal);

    private Entry? FindEntry(Guid id)
    {
        lock (_gate) return _projects.GetValueOrDefault(id);
    }

    private Entry[] GetEntries(RemotePublicKey computer)
    {
        lock (_gate) return [.. _projects.Values.Where(entry => entry.Info.Partners.ContainsKey(computer.Value))];
    }

    private Partner GetPartner(RemotePublicKey computer)
    {
        lock (_gate)
        {
            if (_partners.TryGetValue(computer, out Partner? known)) return known;

            var partner = new Partner(computer);
            _partners[computer] = partner;
            Track(Task.Run(() => TalkAsync(partner)));
            Track(Task.Run(() => FetchAsync(partner)));
            return partner;
        }
    }

    // It has not been given up meanwhile.
    private bool IsKept(Entry entry)
    {
        lock (_gate) return _projects.GetValueOrDefault(entry.Id) == entry;
    }

    // Keeps the change for the next start.
    private SyncedProject Change(Entry entry, Func<SyncedProject, SyncedProject> change)
    {
        SyncedProject info;
        lock (_gate)
        {
            info = change(entry.Info);
            if (info == entry.Info) return info;

            entry.Info = info;
            if (!IsKept(entry) || _isClosed) return info;

            try
            {
                _files.Save(info);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not keep what is known of a project for the next start.");
            }
        }

        Changed?.Invoke(entry.Id);
        return info;
    }

    // isDue is asked at the moment when the problem is set.
    private void SetProblem(Entry entry, ProjectSyncProblem? problem, Func<bool>? isDue = null)
    {
        lock (_gate)
        {
            if (entry.Problem == problem || isDue?.Invoke() == false) return;

            entry.Problem = problem;
        }

        Changed?.Invoke(entry.Id);
        // Whoever has sent the project does not see what is wrong otherwise.
        Tell(entry);
    }

    private void Track(Task task)
    {
        lock (_running) _running.Add(task);
        _ = task.ContinueWith(ended =>
        {
            lock (_running) _running.Remove(ended);
            if (ended.Exception is { } exception) _logger.LogError(exception, "Keeping a project the same with another computer has failed.");
        }, TaskScheduler.Default);
    }

    // ---- reading and writing the files

    // What is in the project now. A document that Git has written can be new to it, and one of another computer.
    private Task<ProjectReading> ReadProjectAsync(string file, SyncedFiles files, CancellationToken cancellationToken)
        => ProjectReader.ReadAsync(file, files, _services, cancellationToken, () => FindDocumentsOfOthersAsync(file, cancellationToken));

    // Reads the copy, and counts a change when it is not as it was the last time. Under entry.Files.
    private async Task<ProjectReading> ReadCopyAsync(Entry entry, CancellationToken cancellationToken)
    {
        SyncedProject info = entry.Info;
        ProjectReading reading = await ReadProjectAsync(info.File!, info.Files, cancellationToken).ConfigureAwait(false);
        string? commit = await ReadCommitAsync(info.File!, cancellationToken).ConfigureAwait(false);
        lock (_gate) entry.Here = reading.Paths.Keys.ToHashSet(StringComparer.Ordinal);
        Change(entry, project => project.Commit == commit ? project : project with { Commit = commit });
        Change(entry, project => project.Foreign.Count == reading.Foreign.Count ? project : project with { Foreign = reading.Foreign });
        IReadOnlyDictionary<Guid, SyncedThread> threads = await LookAtThreadsAsync(entry.Info, cancellationToken).ConfigureAwait(false);
        bool isAnyThreadOther = !AreSameThreads(entry.Info.Threads, threads);
        Change(entry, project => AreSameThreads(project.Threads, threads) ? project : project with { Threads = threads });
        if (isAnyThreadOther) WakeForMissed(entry);
        Change(entry, project => reading.Contents == project.Read
            ? HaveSameSources(project.Sources, reading.Sources) ? project : project with { Sources = reading.Sources }
            : project with
            {
                Name = reading.Version.Name,
                Changes = ProjectChanges.Add(project.Changes, project.Copy),
                ChangedAt = DateTimeOffset.UtcNow,
                Contents = reading.Contents,
                Read = reading.Contents,
                Sources = reading.Sources,
            });
        return reading;
    }

    private static bool HaveSameSources(IReadOnlyDictionary<string, SyncedSource> first, IReadOnlyDictionary<string, SyncedSource> second)
        => first.Count == second.Count && first.All(source => second.GetValueOrDefault(source.Key) == source.Value);

    // Finds out whether the project has been changed. False when it cannot be read.
    private async Task<bool> RefreshAsync(Entry entry, CancellationToken cancellationToken)
    {
        await entry.Files.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // One that Beutl was writing when it ended says nothing about what the user did.
            if (entry.Info is not { File: { } file, Writing: null } || !File.Exists(file)) return false;

            await ReadCopyAsync(entry, cancellationToken).ConfigureAwait(false);
            if (entry.Problem == ProjectSyncProblem.Unreadable) SetProblem(entry, null);
            return true;
        }
        catch (ProjectNotSyncableException ex)
        {
            _logger.LogWarning(ex, "A project cannot be kept the same with another computer. File: {File}", ex.File);
            SetProblem(entry, ProjectSyncProblem.Unreadable);
            return false;
        }
        finally
        {
            entry.Files.Release();
        }
    }

    // The partner whose version can take the place of what is here, without anything getting lost. Null when there is none.
    private string? FindNew(Entry entry, bool isAsked = false)
    {
        lock (_gate)
        {
            SyncedProject info = entry.Info;
            if (info.Writing is { } begun) return begun;

            return info.Partners.Where(partner => partner.Value.Arrived is { } arrived && (partner.Value.IsAutomatic || isAsked)
                    && ProjectChanges.Compare(info.Changes, arrived.Changes) == ProjectOrder.Older)
                .OrderByDescending(partner => partner.Value.Arrived!.ChangedAt).Select(partner => partner.Key).FirstOrDefault();
        }
    }

    // The same for what came besides the documents. The history waits for the choice when both computers have changed something.
    private string? FindParts(Entry entry)
    {
        lock (_gate)
        {
            SyncedProject info = entry.Info;
            if (info.File is null || info.Writing is not null) return null;

            return info.Partners.Where(partner => partner.Value.Parts is { } parts && RemotePublicKey.TryParse(partner.Key, out RemotePublicKey? computer)
                    && ((parts.Threads is not null && IsPartHere(parts.Transcripts, _files.GetTranscriptsPath(entry.Id, computer)))
                        || (parts.Commit is not null && IsPartHere(parts.Commits, _files.GetCommitsPath(entry.Id, computer))
                            && (partner.Value.Arrived is not { } arrived || ProjectChanges.Compare(info.Changes, arrived.Changes) != ProjectOrder.Both))))
                .Select(partner => partner.Key).FirstOrDefault();
        }
    }

    private static bool IsPartHere(RemoteContent? content, string path) => content is null || File.Exists(path);

    // Takes in what has come from another computer once no window has the project. While one shows it, that waits until the window
    // lets go of it.
    private async Task TakeInAsync(Entry entry)
    {
        lock (_gate)
        {
            entry.HasTakeIn = true;
            if (entry.IsTakingIn) return;

            entry.IsTakingIn = true;
        }

        try
        {
            int failures = 0;
            while (TryBeginTakeIn(entry, out string? from))
            {
                if (from is null) continue;
                if (await TryTakeInAsync(entry, from).ConfigureAwait(false)) failures = 0;
                // An export or an agent still works on it, or Beutl has no window yet.
                else await PauseAsync(++failures).ConfigureAwait(false);
            }
        }
        catch
        {
            lock (_gate) entry.IsTakingIn = false;
            throw;
        }
    }

    // False when there is nothing more for now, and whoever has something from here on begins anew.
    private bool TryBeginTakeIn(Entry entry, out string? from)
    {
        lock (_gate)
        {
            from = entry.IsShown || _closing.IsCancellationRequested || !IsKept(entry) ? null : FindNew(entry) ?? FindParts(entry);
            bool goesOn = from is not null || entry.HasTakeIn;
            entry.HasTakeIn = false;
            if (!goesOn) entry.IsTakingIn = false;
            return goesOn;
        }
    }

    // False when it has to wait.
    private async Task<bool> TryTakeInAsync(Entry entry, string from)
    {
        if (entry.Info.File is not { } file) return await WriteAsync(entry, from, isChosen: false).ConfigureAwait(false);

        // Whoever deletes a project does not want it back, but one that Beutl was writing when it ended may not be there yet. The files are
        // looked at first, as that takes a while when nobody has read them yet, and the windows would have to wait for it.
        if (entry.Info.Writing is null && (!File.Exists(file) || !await RefreshAsync(entry, _closing.Token).ConfigureAwait(false))) return false;

        bool isWritten = false;
        await _services.TryChangeAsync(file, async () => isWritten = await WriteAsync(entry, from, isChosen: false).ConfigureAwait(false)).ConfigureAwait(false);
        return isWritten;
    }

    // Puts the version that has come from a computer into the folder of the project, with its history. isChosen is set when the user prefers
    // it to what is here. No window has the project meanwhile. False when nothing was taken in.
    private async Task<bool> WriteAsync(Entry entry, string from, bool isChosen)
    {
        await entry.Files.WaitAsync().ConfigureAwait(false);
        string? made = null, begun = null;
        try
        {
            SyncedProject info = entry.Info;
            begun = info.Writing;
            if (!IsKept(entry) || _closing.IsCancellationRequested || info.Partners.GetValueOrDefault(from) is not { } sender || sender is { Arrived: null, Parts: null }
                || !RemotePublicKey.TryParse(from, out RemotePublicKey? computer))
                return false;

            RemoteComputerProjectVersion version = await ProjectVersionFile.ReadAsync(_files.GetArrivedPath(entry.Id, computer), _closing.Token).ConfigureAwait(false);
            if (sender.Arrived is not { } arrived) return await TakeInPartsAsync(entry, computer, version).ConfigureAwait(false);

            if (FileFormat.Compare(version.MinAppVersion, BeutlApplication.Version) is null or > 0)
            {
                SetProblem(entry, ProjectSyncProblem.Outdated);
                return false;
            }

            ProjectReading? before = null;
            ProjectOrder order = ProjectOrder.Older;
            if (info is { File: not null, Writing: null })
            {
                before = await ReadCopyAsync(entry, _closing.Token).ConfigureAwait(false);
                info = entry.Info;
                order = ProjectChanges.Compare(info.Changes, arrived.Changes);
                if (order is ProjectOrder.Same or ProjectOrder.Newer)
                {
                    Change(entry, project => project.With(from, partner => partner with { Arrived = null }));
                    return await TakeInPartsAsync(entry, computer, version).ConfigureAwait(false);
                }

                // It has been changed since somebody looked last. The conversations of both are there before the user chooses.
                if (order == ProjectOrder.Both && !isChosen) return await TakeInThreadsAsync(entry, computer).ConfigureAwait(false) && TellOf(entry);
            }

            string file = info.File ?? (made = await ChooseFileAsync(version.Name).ConfigureAwait(false));
            ProjectWriter writer = await ProjectWriter.PrepareAsync(file, version, info.Files, _services, _closing.Token).ConfigureAwait(false);
            if (before is not null)
            {
                await ProjectVersionFile.WriteAsync(_files.GetPreviousPath(entry.Id), before.Version, _closing.Token).ConfigureAwait(false);
                if (order == ProjectOrder.Both || version.Replaced?.Contains(info.Contents) == true)
                {
                    await RecordAsync(info.File!, SafetyMessage, SnapshotKind.Safety).ConfigureAwait(false);
                    await KeepAsync(info.File!, before, info.Foreign).ConfigureAwait(false);
                }
            }

            IReadOnlySet<string>? changed = await FindChangedAsync(file).ConfigureAwait(false);

            // From here on it goes on, even when Beutl ends. Until it is over, what was foreign and what is going to be counts.
            Change(entry, project => project with
            {
                File = file,
                Writing = from,
                Foreign = [.. project.Foreign.Union(writer.Files.Foreign)],
                IsUntouched = project.IsUntouched || project.File is null,
                Previous = before is null ? project.Previous : new PreviousVersion(info.Sources, info.Awaited, from, info.ChangedAt, info.Commit),
            });
            writer.Write();
            MoveAside(writer.Files, before);
            SyncedFiles files = PlaceStored(file, writer.Files);
            Joined? joined = await JoinHistoryAsync(entry, file, computer, version, isTaken: true, isChosen: order == ProjectOrder.Both, FindOwnFiles(version), changed).ConfigureAwait(false);
            if (joined is not null)
            {
                file = await FollowAsync(entry, file, joined.File, isListed: info.File is not null).ConfigureAwait(false);
                files = files with { Awaited = files.Awaited.Concat(joined.Awaited).DistinctBy(place => place.Key, SyncedFiles.PathComparer).ToDictionary(SyncedFiles.PathComparer) };
            }

            (string read, files) = await ReadWrittenAsync(entry, file, files, arrived.Contents).ConfigureAwait(false);
            // Whoever hears that it is here finds it, and Beutl does it again when it ends before that.
            if (info.File is null || info.Writing is not null) await _services.AddProjectAsync(file).ConfigureAwait(false);
            Change(entry, project =>
            {
                // Whoever gets the files has one of its own as soon as it knows of them.
                entry.Problem = null;
                Dictionary<string, long> changes = ProjectChanges.Merge(project.Changes, arrived.Changes);
                return (project with
                {
                    Name = Path.GetFileNameWithoutExtension(file),
                    // The choice is news for everyone.
                    Changes = order == ProjectOrder.Both ? ProjectChanges.Add(changes, project.Copy) : changes,
                    ChangedAt = arrived.ChangedAt,
                    Contents = arrived.Contents,
                    Read = read,
                    Replaced = version.Replaced ?? [],
                    Sources = files.Sources,
                    Awaited = files.Awaited,
                    Foreign = files.Foreign,
                    Commit = joined?.Commit ?? project.Commit,
                    Writing = null,
                    Unseen = before is null ? project.Unseen : from,
                }).With(from, partner => (joined is null ? partner : partner.WithMedia(joined.Media)) with { Arrived = null });
            });
            CleanStore(file, before?.Version, files);
            await TakeInThreadsAsync(entry, computer).ConfigureAwait(false);
            await UpdateSharedFilesAsync(entry).ConfigureAwait(false);
            await PutOwnNamesAsync(entry, _closing.Token).ConfigureAwait(false);
            Tell(entry);
            foreach (string partner in entry.Info.Partners.Keys)
            {
                if (RemotePublicKey.TryParse(partner, out RemotePublicKey? key)) GetPartner(key).Files.Set();
            }

            return true;
        }
        catch (Exception ex) when (IsNotWritable(ex))
        {
            // Everything is as it was before.
            _logger.LogError(ex, "Could not take in what another computer has changed in a project.");
            Change(entry, project => project with { Writing = begun, File = made is null ? project.File : null });
            SetProblem(entry, ProjectSyncProblem.Failed);
            return false;
        }
        finally
        {
            if (made is not null) Release(made, isMade: entry.Info.File is not null);
            entry.Files.Release();
        }
    }

    // Takes in what came besides the documents, which are the same on both computers or have been changed only here.
    private async Task<bool> TakeInPartsAsync(Entry entry, RemotePublicKey computer, RemoteComputerProjectVersion version)
    {
        if (entry.Info is not { File: { } file, Writing: null } || !File.Exists(file)) return false;

        ProjectReading own = await ReadCopyAsync(entry, _closing.Token).ConfigureAwait(false);
        bool isAny = await TakeInThreadsAsync(entry, computer).ConfigureAwait(false);
        if (isAny)
        {
            Tell(entry);
            GetPartner(computer).Files.Set();
        }

        bool isSame = entry.Info.Partners.GetValueOrDefault(computer.Value)?.State is { } there
            && (there.Contents == entry.Info.Contents || ProjectChanges.Compare(entry.Info.Changes, there.Changes) == ProjectOrder.Same);
        // What the two do not tell apart, such as what helps to find moved files, comes from the history.
        Joined? joined = await JoinHistoryAsync(
            entry, file, computer, version, isTaken: isSame ? null : false, isChosen: false,
            isSame ? IsOwnDocument : FindOwnFiles(own.Version), await FindChangedAsync(file).ConfigureAwait(false)).ConfigureAwait(false);
        if (joined is null) return isAny || entry.Info.Partners.GetValueOrDefault(computer.Value)?.Parts is null;

        await FollowAsync(entry, file, joined.File, isListed: true).ConfigureAwait(false);
        Change(entry, project => (project with
        {
            Commit = joined.Commit,
            Awaited = project.Awaited.Concat(joined.Awaited).DistinctBy(place => place.Key, SyncedFiles.PathComparer).ToDictionary(SyncedFiles.PathComparer),
        }).With(computer.Value, partner => partner.WithMedia(joined.Media)));
        await UpdateSharedFilesAsync(entry).ConfigureAwait(false);
        await PutOwnNamesAsync(entry, _closing.Token).ConfigureAwait(false);
        Tell(entry);
        GetPartner(computer).Files.Set();
        return true;
    }

    // Something else can have been in the way, such as another program that uses the repository. After a few times, it waits for the next
    // version of the other computer.
    private bool IsForAnotherTime(Entry entry, RemotePublicKey computer, string what)
    {
        lock (_gate) return (entry.Failures[(computer, what)] = entry.Failures.GetValueOrDefault((computer, what)) + 1) < MaxAttempts;
    }

    private bool TellOf(Entry entry)
    {
        Tell(entry);
        return true;
    }

    // The project file can have got another name.
    private async Task<string> FollowAsync(Entry entry, string before, string file, bool isListed)
    {
        if (before == file) return file;

        Change(entry, project => project with { File = file, Name = Path.GetFileNameWithoutExtension(file) });
        if (isListed) await _services.RenameProjectAsync(before, file).ConfigureAwait(false);
        return file;
    }

    private static bool IsNotWritable(Exception exception)
        => exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ProjectNotSyncableException or ArgumentException;

    // Reads what has just been written, to tell from it later what the user does. The documents are there now, so this must not fail:
    // contents is what other computers know the version by, and what it is taken for when it cannot be read.
    private async Task<(string Contents, SyncedFiles Files)> ReadWrittenAsync(Entry entry, string file, SyncedFiles files, string contents)
    {
        try
        {
            ProjectReading reading = await ReadProjectAsync(file, files, CancellationToken.None).ConfigureAwait(false);
            lock (_gate) entry.Here = reading.Paths.Keys.ToHashSet(StringComparer.Ordinal);
            return (reading.Contents, files with { Sources = reading.Sources, Foreign = reading.Foreign });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ProjectNotSyncableException)
        {
            _logger.LogWarning(ex, "Could not read the version of a project that has just been written.");
            return (contents, files);
        }
    }

    // For the project of another computer. See Reserve.
    private async Task<string> ChooseFileAsync(string name)
    {
        string portable = PortableFileName.RemoveInvalidCharacters(name).TrimEnd(' ', '.');
        if (portable.Length == 0 || PortableFileName.IsWindowsReservedName(portable)) portable = $"_{portable}";
        // The version history has only one name for the project file.
        string file = Reserve(await _services.GetProjectsFolderAsync().ConfigureAwait(false), portable);
        return Path.Combine(Path.GetDirectoryName(file)!, $"{portable}.{EditorConstants.ProjectFileExtension}");
    }

    // The file of a project in a folder that is still to be made. Until Release, no other project with the name gets the same one.
    private string Reserve(string parent, string name)
    {
        string own = name;
        lock (_reserved)
        {
            for (int number = 2; Path.Exists(Path.Combine(parent, own)) || !_reserved.Add(Path.Combine(parent, own)); number++)
                own = $"{name} {number.ToString(CultureInfo.InvariantCulture)}";
        }

        return Path.Combine(parent, own, $"{own}.{EditorConstants.ProjectFileExtension}");
    }

    // When nothing came of the project, what there is of its folder goes as well. The next attempt would take another name.
    private void Release(string file, bool isMade)
    {
        string folder = Path.GetDirectoryName(file)!;
        try
        {
            if (!isMade && Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete the folder of a project that could not be written.");
        }

        lock (_reserved) _reserved.Remove(folder);
    }

    // What is in the project now becomes another project, as the user has decided against it. Its history has it otherwise.
    private async Task KeepAsync(string file, ProjectReading before, IReadOnlyCollection<string> foreign)
    {
        if (await _services.IsInHistoryAsync(file, _closing.Token).ConfigureAwait(false)) return;

        string parent = Path.GetDirectoryName(Path.GetDirectoryName(file)) ?? await _services.GetProjectsFolderAsync().ConfigureAwait(false);
        string copy = Reserve(parent, $"{Path.GetFileNameWithoutExtension(file)} ({PortableFileName.RemoveInvalidCharacters(_services.ComputerName)})");
        bool isMade = false;
        try
        {
            await KeepAsync(file, before, foreign, copy).ConfigureAwait(false);
            isMade = true;
        }
        finally
        {
            Release(copy, isMade);
        }

        await _services.AddProjectAsync(copy).ConfigureAwait(false);
    }

    private async Task KeepAsync(string file, ProjectReading before, IReadOnlyCollection<string> foreign, string copy)
    {
        string folder = Path.GetDirectoryName(file)!;
        RemoteComputerProjectDocument project = before.Version.Documents[0];
        var id = Guid.NewGuid();
        RemoteComputerProjectVersion version = before.Version with
        {
            Documents =
            [
                project with { Text = Encoding.UTF8.GetString(JsonStrings.ReplaceMember(Encoding.UTF8.GetBytes(project.Text), nameof(CoreObject.Id), id.ToString())) },
                .. before.Version.Documents.Skip(1),
            ],
        };
        // The files elsewhere stay where they are for both.
        var known = new SyncedFiles(
            before.Sources.Where(source => !SharedMediaFolders.IsBelow(folder, source.Value.Path)).ToDictionary(), new Dictionary<string, RemoteContent>(), []);
        ProjectWriter writer = await ProjectWriter.PrepareAsync(copy, version, known, _services, CancellationToken.None).ConfigureAwait(false);
        // Nobody shares it yet. When somebody does, it is still known what only another computer has named in it.
        Entry? kept = foreign.Count > 0 ? Add(new SyncedProject(id, CreateCopyId(), Path.GetFileNameWithoutExtension(copy), copy)) : null;
        if (kept is not null) Change(kept, info => info with { Foreign = foreign, Sources = writer.Files.Sources });
        try
        {
            writer.Write();
            foreach ((string place, RemoteContent content) in writer.Files.Awaited)
            {
                if (!before.Paths.TryGetValue(content.Sha256, out string? source)) continue;

                Directory.CreateDirectory(Path.GetDirectoryName(place)!);
                FileCopies.Copy(source, place);
                _services.Hashes.Remember(place, content);
            }
        }
        catch when (kept is not null)
        {
            Remove(kept);
            throw;
        }
    }

    // ---- contents that are here and have no place yet

    // What the user has put into the folder without using it in the project is no part of the version before, and nobody could get it
    // back. It makes room under another name.
    private void MoveAside(SyncedFiles files, ProjectReading? before)
    {
        if (before is null) return;

        foreach (string place in files.Awaited.Keys.Where(place => !before.Used.Contains(place) && File.Exists(place)))
        {
            string start = Path.Combine(Path.GetDirectoryName(place)!, Path.GetFileNameWithoutExtension(place)), type = Path.GetExtension(place);
            try
            {
                string free = $"{start}_1{type}";
                for (int number = 2; Path.Exists(free) || IsAwaited(free); number++) free = $"{start}_{number.ToString(CultureInfo.InvariantCulture)}{type}";
                File.Move(place, free);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "A file that is in the place of one of a project could not be moved.");
            }
        }

        bool IsAwaited(string path) => files.Awaited.Keys.Any(place => SyncedFiles.PathComparer.Equals(place, path) || SharedMediaFolders.IsBelow(path, place));
    }

    // Puts those that a version needs into their places, and returns what is still to come.
    private SyncedFiles PlaceStored(string file, SyncedFiles files)
    {
        var awaited = new Dictionary<string, RemoteContent>(files.Awaited, SyncedFiles.PathComparer);
        foreach (IGrouping<RemoteContent, string> places in files.Awaited.GroupBy(place => place.Value, place => place.Key).ToArray())
        {
            if (new FileInfo(ProjectWriter.GetStorePath(file, places.Key.Sha256)) is not { Exists: true } stored || stored.Length != places.Key.Size) continue;

            try
            {
                ProjectWriter.Place(file, places.Key, [.. places], _services);
                foreach (string place in places) awaited.Remove(place);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A window still reads the file that is there. It is tried again.
                _logger.LogInformation(ex, "A file of a project could not be put into its place yet.");
            }
        }

        return files with { Awaited = awaited };
    }

    // Keeps what the user needs to go back to the version before.
    private void CleanStore(string file, RemoteComputerProjectVersion? before, SyncedFiles files)
    {
        string store = Path.GetDirectoryName(ProjectWriter.GetStorePath(file, "_"))!;
        HashSet<string> kept = [.. files.Awaited.Values.Select(content => content.Sha256)];
        if (before is not null) kept.UnionWith(before.Files.Concat(before.Sources.SelectMany(source => source.Files)).Select(part => part.Content.Sha256));
        try
        {
            if (!Directory.Exists(store)) return;

            foreach (string stored in Directory.GetFiles(store).Where(stored => !kept.Contains(Path.GetFileName(stored).Split('.')[0]))) File.Delete(stored);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next time.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_closing.IsCancellationRequested) return;

        _store.Changed -= OnLinksChanged;
        await _closing.CancelAsync().ConfigureAwait(false);
        while (true)
        {
            Task[] running;
            lock (_running) running = [.. _running];
            if (running.Length == 0) break;
            await Task.WhenAll(running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            // They are taken off the list right after they have ended.
            await Task.Yield();
        }

        // Whoever else reads or writes the files of a project right now, for another computer or a window, comes to an end.
        Entry[] entries;
        lock (_gate) entries = [.. _projects.Values];
        foreach (Entry entry in entries)
        {
            await entry.Files.WaitAsync().ConfigureAwait(false);
            entry.Files.Release();
        }

        lock (_gate)
        {
            _isClosed = true;
            foreach (Offer offer in _projects.Values.SelectMany(entry => entry.Offers.Values)) offer.Dispose();
        }
    }
}
