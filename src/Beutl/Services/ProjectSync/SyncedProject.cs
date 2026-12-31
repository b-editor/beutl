using System.Text.Json;
using System.Text.Json.Serialization;
using Beutl.RemoteControl;

namespace Beutl.Services.ProjectSync;

// Which of two copies of a project has what the other one lacks.
internal enum ProjectOrder
{
    // Neither.
    Same,
    // The first one.
    Newer,
    // The second one.
    Older,
    Both,
}

// The numbers by which copies of a project are compared: for each copy that has changed it, a number that is higher after each change.
internal static class ProjectChanges
{
    public static ProjectOrder Compare(IReadOnlyDictionary<string, long> first, IReadOnlyDictionary<string, long> second)
    {
        bool isNewer = first.Any(change => change.Value > second.GetValueOrDefault(change.Key));
        bool isOlder = second.Any(change => change.Value > first.GetValueOrDefault(change.Key));
        return (isNewer, isOlder) switch
        {
            (true, true) => ProjectOrder.Both,
            (true, false) => ProjectOrder.Newer,
            (false, true) => ProjectOrder.Older,
            _ => ProjectOrder.Same,
        };
    }

    public static Dictionary<string, long> Merge(IReadOnlyDictionary<string, long> first, IReadOnlyDictionary<string, long> second)
        => first.Concat(second).GroupBy(change => change.Key).ToDictionary(changes => changes.Key, changes => changes.Max(change => change.Value), StringComparer.Ordinal);

    // The number is a time, so that a copy that was put back to an earlier state, as from a backup, does not count again what others
    // have seen of it already.
    public static Dictionary<string, long> Add(IReadOnlyDictionary<string, long> changes, string copy)
        => new(changes, StringComparer.Ordinal)
        {
            [copy] = Math.Max(changes.GetValueOrDefault(copy) + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
        };
}

// Another computer that keeps a project the same with this one. State is what it told last, and Arrived is how the version is that has
// come from there and that this computer has not taken in yet.
internal sealed record SyncedPartner(bool IsAutomatic = true, RemoteComputerProjectState? State = null, RemoteComputerProjectState? Arrived = null)
{
    // What the computer lists the project by when that is not its ID. Another project there can have the same one, as after its folder was
    // copied.
    public string? ListedId { get; init; }

    // What has come from there besides the documents.
    public SyncedParts? Parts { get; init; }

    // The end of the version history there and the threads there that this computer has looked at last. They do not come again.
    public string? SeenCommit { get; init; }

    public string? SeenThreads { get; init; }

    // Media in Git LFS are of no use there.
    public bool HasNoLfs { get; init; }

    // Its history has some, and is of no use here for the same reason.
    public bool NeedsLfs { get; init; }

    // Media of earlier versions, and pictures and texts of messages, that are still to come from there, by the places that they go to.
    public IReadOnlyDictionary<string, RemoteContent> Media { get; init; } = new Dictionary<string, RemoteContent>();

    // Pictures and texts of messages that did not come from there, by the places that they go to. Nothing waits for them until that
    // computer says that it has got files since it was asked for them.
    public IReadOnlyDictionary<string, MissedFile> Missed { get; init; } = new Dictionary<string, MissedFile>();

    public SyncedPartner WithMedia(IReadOnlyDictionary<string, RemoteContent> media)
        => media.Count == 0 ? this : this with
        {
            Media = media.Concat(Media).DistinctBy(place => place.Key, SyncedFiles.PathComparer).ToDictionary(SyncedFiles.PathComparer),
            Missed = Missed.Where(file => !media.ContainsKey(file.Key)).ToDictionary(SyncedFiles.PathComparer),
        };

    // What did not come is to come again once the computer has said that it has got files since.
    public SyncedPartner AskingAgain()
        => State is not { } state ? this : WithMedia(Missed.Where(file => file.Value.Asked != state.MessageFilesStamp)
            .ToDictionary(file => file.Key, file => file.Value.Content, SyncedFiles.PathComparer));
}

// A file of a message that a computer did not give. Asked is its MessageFilesStamp in the offer that was asked for.
internal sealed record MissedFile(RemoteContent Content, long? Asked = null);

// What has come from another computer and is not taken in yet: the commit that its version history ends with, with the contents of the
// commits that are not here, and the threads, with their contents. Large ones can still be on their way.
internal sealed record SyncedParts(string? Commit = null, RemoteContent? Commits = null, string? Threads = null, RemoteContent? Transcripts = null)
{
    [JsonIgnore]
    public bool IsEmpty => Commit is null && Threads is null;
}

// What was in a project before a version of another computer took its place.
internal sealed record PreviousVersion(
    IReadOnlyDictionary<string, SyncedSource> Sources, IReadOnlyDictionary<string, RemoteContent> Awaited, string Computer, DateTimeOffset At,
    string? Commit = null);

// A project that this computer keeps the same with others. A new object takes its place with each change. Copy is the ID of this copy.
internal sealed record SyncedProject(Guid Id, string Copy, string Name, string? File = null)
{
    // What the copy contains, as of the last time that it was read.
    public IReadOnlyDictionary<string, long> Changes { get; init; } = new Dictionary<string, long>();

    public DateTimeOffset ChangedAt { get; init; }

    // The hash that all computers know this version by.
    public string Contents { get; init; } = "";

    // The hash that reading it here gave. It can be another one, as when a file is missing here, and differs as soon as the project
    // has been changed.
    public string Read { get; init; } = "";

    // Those of other copies that a user has decided against. A computer that has one keeps it as another project.
    public IReadOnlyList<string> Replaced { get; init; } = [];

    public IReadOnlyDictionary<string, SyncedSource> Sources { get; init; } = new Dictionary<string, SyncedSource>();

    public IReadOnlyDictionary<string, RemoteContent> Awaited { get; init; } = new Dictionary<string, RemoteContent>();

    public IReadOnlyCollection<string> Foreign { get; init; } = [];

    // The commit that the version history ends with. Null without one.
    public string? Commit { get; init; }

    // The threads of the project, those that have been deleted among them.
    public IReadOnlyDictionary<Guid, SyncedThread> Threads { get; init; } = new Dictionary<Guid, SyncedThread>();

    // Another and higher number each time that files of messages have come here, for the computers that did not get one from here. Null
    // before the first time.
    public long? MessageFilesStamp { get; init; }

    // A time, as a change of the project counts (ProjectChanges).
    public SyncedProject WithMessageFiles() => this with { MessageFilesStamp = Math.Max((MessageFilesStamp ?? 0) + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) };

    // What was in the files of messages when they were last at their places, which are not in the folder of the project.
    public IReadOnlyDictionary<string, RemoteContent> Sent { get; init; } = new Dictionary<string, RemoteContent>();

    public SyncedProject WithSent(IReadOnlyDictionary<string, RemoteContent> files)
        => files.All(file => Sent.GetValueOrDefault(file.Key) == file.Value) ? this
            : this with { Sent = files.Concat(Sent).DistinctBy(file => file.Key, SyncedFiles.PathComparer).ToDictionary(SyncedFiles.PathComparer) };

    // What the computers with the copies are called, as far as anybody has said so.
    public IReadOnlyDictionary<string, string> Computers { get; init; } = new Dictionary<string, string>();

    // By their public keys.
    public IReadOnlyDictionary<string, SyncedPartner> Partners { get; init; } = new Dictionary<string, SyncedPartner>();

    public PreviousVersion? Previous { get; init; }

    // The partner whose version is being written into the folder. When Beutl ends meanwhile, it is written again.
    public string? Writing { get; init; }

    // It was made for the project of another computer, and nobody has opened it yet.
    public bool IsUntouched { get; init; }

    // The partner whose version has taken the place of the one that the user saw last.
    public string? Unseen { get; init; }

    [JsonIgnore]
    public SyncedFiles Files => new(Sources, Awaited, Foreign);

    public SyncedProject With(string partner, Func<SyncedPartner, SyncedPartner> change)
        => Partners.TryGetValue(partner, out SyncedPartner? known)
            ? this with { Partners = new Dictionary<string, SyncedPartner>(Partners) { [partner] = change(known) } }
            : this;
}

// Keeps the projects in files, one for each.
internal sealed class SyncedProjectStore(string directory)
{
    private const string FileName = "project.json";
    private const string InFolder = "./";
    private const string OfferSuffix = ".offer";
    private static readonly JsonSerializerOptions s_options = new(RemoteJson.Options) { WriteIndented = true };

    public string GetFolder(Guid project) => Path.Combine(directory, project.ToString("N"));

    // Where a version is that has come from a computer, that a computer gets, and that was there before the last one.
    public string GetArrivedPath(Guid project, RemotePublicKey computer) => Path.Combine(GetFolder(project), $"{computer.Fingerprint[..16]}.arrived.gz");

    // The commits and the threads that have come with it.
    public string GetCommitsPath(Guid project, RemotePublicKey computer) => Path.Combine(GetFolder(project), $"{computer.Fingerprint[..16]}.bundle");

    public string GetTranscriptsPath(Guid project, RemotePublicKey computer) => Path.Combine(GetFolder(project), $"{computer.Fingerprint[..16]}.threads.gz");

    // Another one each time, as the one before can still be on its way.
    public string GetOfferPath(Guid project) => Path.Combine(GetFolder(project), $"{Guid.NewGuid():N}{OfferSuffix}");

    public string GetPreviousPath(Guid project) => Path.Combine(GetFolder(project), "previous.gz");

    // failed is told of those that cannot be read.
    public IReadOnlyList<SyncedProject> Read(Action<Exception> failed)
    {
        var projects = new List<SyncedProject>();
        if (!Directory.Exists(directory)) return projects;

        foreach (string folder in Directory.GetDirectories(directory))
        {
            try
            {
                // Nobody gets what an earlier run of Beutl has offered, or was writing when it ended.
                foreach (string left in new[] { "*" + OfferSuffix, "*.tmp", "*.part" }.SelectMany(pattern => Directory.GetFiles(folder, pattern))) File.Delete(left);
                string file = Path.Combine(folder, FileName);
                if (File.Exists(file) && JsonSerializer.Deserialize<SyncedProject>(File.ReadAllBytes(file), s_options) is { } project)
                    projects.Add(Translate(project, static (path, root) => path.StartsWith(InFolder, StringComparison.Ordinal) ? Path.GetFullPath(path[InFolder.Length..], root) : path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                failed(ex);
            }
        }

        return projects;
    }

    public void Save(SyncedProject project)
    {
        Directory.CreateDirectory(GetFolder(project.Id));
        SyncedProject stored = Translate(project, static (path, root) => Serialization.SharedMediaFolders.IsBelow(root, path)
            ? InFolder + Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/') : path);
        JsonHelper.WriteAtomically(
            Path.Combine(GetFolder(project.Id), FileName), writer => JsonSerializer.Serialize(writer, stored, s_options), journal: false);
    }

    public void Delete(Guid project)
    {
        if (Directory.Exists(GetFolder(project))) Directory.Delete(GetFolder(project), recursive: true);
    }

    // The paths in the folder of the project go with it when it is moved.
    private static SyncedProject Translate(SyncedProject project, Func<string, string, string> translate)
    {
        if (project.File is null) return project;

        string root = Path.GetDirectoryName(project.File)!;
        return project with
        {
            Sources = TranslateSources(project.Sources),
            Awaited = TranslatePlaces(project.Awaited),
            Partners = project.Partners.ToDictionary(
                partner => partner.Key, partner => partner.Value with { Media = TranslatePlaces(partner.Value.Media), Missed = TranslatePlaces(partner.Value.Missed) }),
            Previous = project.Previous is { } previous
                ? previous with { Sources = TranslateSources(previous.Sources), Awaited = TranslatePlaces(previous.Awaited) }
                : null,
        };

        Dictionary<string, SyncedSource> TranslateSources(IReadOnlyDictionary<string, SyncedSource> sources)
            => sources.ToDictionary(source => source.Key, source => source.Value with { Path = translate(source.Value.Path, root) });

        Dictionary<string, T> TranslatePlaces<T>(IReadOnlyDictionary<string, T> places)
            => places.ToDictionary(file => translate(file.Key, root), file => file.Value);
    }

    // For a project that is somewhere else now.
    public static SyncedProject Move(SyncedProject project, string file)
    {
        string? before = Path.GetDirectoryName(project.File);
        return project with
        {
            File = file,
            Name = Path.GetFileNameWithoutExtension(file),
            Sources = project.Sources.ToDictionary(source => source.Key, source => source.Value with { Path = Rebase(source.Value.Path) }),
            Awaited = project.Awaited.ToDictionary(awaited => Rebase(awaited.Key), awaited => awaited.Value),
            Partners = project.Partners.ToDictionary(partner => partner.Key, partner => partner.Value with
            {
                Media = partner.Value.Media.ToDictionary(media => Rebase(media.Key), media => media.Value),
                Missed = partner.Value.Missed.ToDictionary(missed => Rebase(missed.Key), missed => missed.Value),
            }),
            Previous = null,
        };

        string Rebase(string path) => before is not null && Serialization.SharedMediaFolders.IsBelow(before, path)
            ? Path.GetFullPath(Path.GetRelativePath(before, path), Path.GetDirectoryName(file)!) : path;
    }
}
