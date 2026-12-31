using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beutl.RemoteControl;

// Projects that two linked computers keep the same. Each of them has a copy with files of its own, and works on it without the
// other one. Whoever has something new says so, and the other one gets it as contents (RemoteContentMethods) and takes it in
// when nobody works on its copy. Every copy counts its changes, so that both can tell which one has more, or that both have
// changed something.
public static class RemoteComputerProjectMethods
{
    public const string Capability = "computers.projects";

    // Request: RemoteComputerProjectNews; result: RemoteComputerProjectNews. Each computer tells how its copies are of the
    // projects that it keeps the same with the other one. The host then gets what it lacks in its own time.
    public const string Exchange = "computers/projects/exchange";
    // Request: RemoteComputerProjectState; no result. The host makes a copy of the client's project, which it gets from there,
    // or takes its own project with the same ID for the copy. The two keep it the same from then on.
    public const string Send = "computers/projects/send";
    // Request: RemoteComputerProjectJoinParams; result: RemoteComputerProjectState. The client is about to make a copy of the
    // host's project. The two keep it the same from then on.
    public const string Join = "computers/projects/join";
    // Request: RemoteComputerProjectGetParams; result: RemoteComputerProjectOffer. The host gives its copy as it is now, in place
    // of what it gave before. ProjectNotFound when it does not keep the project the same with the client.
    public const string Get = "computers/projects/get";
    // Request: RemoteComputerProjectParams; no result. The two computers no longer keep the project the same. Each one goes on
    // with what it has.
    public const string Leave = "computers/projects/leave";
}

[JsonConverter(typeof(JsonStringEnumConverter<RemoteComputerProjectProblem>))]
public enum RemoteComputerProjectProblem
{
    // The two computers do not reach each other directly.
    [JsonStringEnumMemberName("noDirectConnection")] NoDirectConnection,
    // The computer has no room for the files.
    [JsonStringEnumMemberName("storageFull")] StorageFull,
    // The project needs a newer version of Beutl.
    [JsonStringEnumMemberName("outdated")] Outdated,
    [JsonStringEnumMemberName("failed")] Failed,
}

[Description("How the copy of a project is on the computer that tells it.")]
public sealed record RemoteComputerProjectState(
    [property: Description("The ID in the project file, which all copies have.")] Guid Id,
    [property: Description("The name of the project.")] string Name,
    [property: Description("What the copy contains: the ID of each copy whose changes are in it, with a number that is higher after each change. A copy has something new for another one when one of its numbers is higher.")] IReadOnlyDictionary<string, long> Changes,
    [property: Description("When the project was last changed.")] DateTimeOffset ChangedAt,
    [property: Description("The SHA-256 of all that is in the project, in lowercase hex. Two copies with the same one have nothing to give each other, whatever their numbers are.")] string Contents,
    [property: Description("Whether a window shows the project.")] bool IsOpen = false,
    [property: Description("How many bytes of its files the copy still lacks; absent when it has them all.")] long? Missing = null,
    [property: Description("Why the copy does not get what the other computer has; absent while nothing is in the way. The computer tries again by itself.")] RemoteComputerProjectProblem? Problem = null,
    [property: Description("The Git commit that the version history of the copy ends with; absent when it has no history.")] string? Commit = null,
    [property: Description("Stands for all threads of the project and what is in them. Two copies with the same one have the same threads.")] string? Threads = null,
    [property: Description("A number that is higher each time the copy has got files that were sent with messages; absent before the first time. A computer that did not get such a file from here asks again once the number is another one.")] long? MessageFilesStamp = null);

[Description("The parameters and the result of computers/projects/exchange.")]
public sealed record RemoteComputerProjectNews(
    [property: Description("The copies of the computer that tells it. The client can leave out those that it told of before.")] IReadOnlyList<RemoteComputerProjectState> Projects,
    [property: Description("In the result, the IDs of the client's projects that the host does not keep the same with it any more.")] IReadOnlyList<Guid>? Left = null,
    [property: Description("In the parameters, whether the client's user has asked for it. The host then tries again at once to get what it could not get before.")] bool IsAsked = false);

[Description("The parameters of computers/projects/leave.")]
public sealed record RemoteComputerProjectParams(
    [property: Description("The project's ID.")] Guid Id);

[Description("The parameters of computers/projects/get.")]
public sealed record RemoteComputerProjectGetParams(
    [property: Description("The project's ID.")] Guid Id,
    [property: Description("The commits that the client has: those that its branches end with. The host gives those that came after them. Absent when the client cannot have a history, as without Git.")] IReadOnlyList<string>? Commits = null,
    [property: Description("What the client has of each thread, by the thread's ID: the Hash of a RemoteComputerProjectThread. The host gives the transcripts of the others.")] IReadOnlyDictionary<Guid, string>? Threads = null);

[Description("The parameters of computers/projects/join.")]
public sealed record RemoteComputerProjectJoinParams(
    [property: Description("The ID that the project has in projects/list.")] string Id);

[Description("The result of computers/projects/get.")]
public sealed record RemoteComputerProjectOffer(
    [property: Description("How the host's copy is.")] RemoteComputerProjectState State,
    [property: Description("The contents of a RemoteComputerProjectVersion, compressed with gzip. The client gets them on the direct connection, and those of the files with them.")] RemoteContent Version,
    [property: Description("The contents of a Git bundle with the commits that the client lacks; absent when it lacks none.")] RemoteContent? Commits = null,
    [property: Description("The contents of a RemoteComputerProjectThreads, compressed with gzip; absent when the project has never had a thread.")] RemoteContent? Threads = null);

// Not a message: a project can have thousands of documents, so it is sent as contents of its own.
[Description("A project as one copy has it. A document names a file that is not in the folder of the project by \"beutl-sync:\", the ID of a source and the path of the file in it, and each computer keeps that file where it likes.")]
public sealed record RemoteComputerProjectVersion(
    [property: Description("The name of the project.")] string Name,
    [property: Description("The oldest version of Beutl that can read the project.")] string MinAppVersion,
    [property: Description("The project file, the files of its scenes and elements, and what belongs to them.")] IReadOnlyList<RemoteComputerProjectDocument> Documents,
    [property: Description("The files in the folder of the project that the documents name.")] IReadOnlyList<RemoteComputerProjectFile> Files,
    [property: Description("The files elsewhere that the documents name.")] IReadOnlyList<RemoteComputerProjectSource> Sources,
    [property: Description("Files in the folder of the project that no document names. A copy without them is as good.")] IReadOnlyList<RemoteComputerProjectFile> Extras,
    [property: Description("The files in shared media folders that the documents name. The paths begin with the name of the folder. A computer that has a file there already keeps its own.")] IReadOnlyList<RemoteComputerProjectFile> Shared,
    [property: Description("The fonts of the texts that are installed on the computer. Another one needs those that it does not have.")] IReadOnlyList<RemoteComputerProjectFont> Fonts,
    [property: Description("The Contents of the copies that this one took the place of when both had changed something and a user chose this one. A computer that has one of them keeps it, in the version history or as another project, before it takes this one in.")] IReadOnlyList<string>? Replaced = null,
    [property: Description("The version history of the project; absent when it has none.")] RemoteComputerProjectHistory? History = null)
{
    // How a document names a file of a source.
    public const string Scheme = "beutl-sync";
    // The project file and its palettes, whatever the project is called on a computer.
    public const string ProjectPath = "project.bep";
    public const string PalettesPath = "project.palettes.json";
}

[Description("A document of a project.")]
public sealed record RemoteComputerProjectDocument(
    [property: Description("Its path in the folder of the project, with \"/\" between the parts. The project file is \"project.bep\" and its palettes are \"project.palettes.json\".")] string Path,
    [property: Description("Its text.")] string Text);

[Description("A file of a project.")]
public sealed record RemoteComputerProjectFile(
    [property: Description("Its path, with \"/\" between the parts.")] string Path,
    [property: Description("Its contents.")] RemoteContent Content);

[Description("A file that is not in the folder of the project, and the files next to it that it needs, as a web page or a 3D model does.")]
public sealed record RemoteComputerProjectSource(
    [property: Description("Its ID, which it keeps for as long as the project names it.")] string Id,
    [property: Description("The files. The first one is the one that the documents name.")] IReadOnlyList<RemoteComputerProjectFile> Files,
    [property: Description("How the documents in the version history name the file, seen from the folder of the project. It is the name that the first computer had for it.")] string? Reference = null);

[Description("The version history of a project. It is the same Git history on every computer, and the commits come as a bundle.")]
public sealed record RemoteComputerProjectHistory(
    [property: Description("The commit that the project is based on.")] string Commit,
    [property: Description("The branch that ends with it.")] string Branch,
    [property: Description("All branches, with the commits that they end with.")] IReadOnlyDictionary<string, string> Branches,
    [property: Description("Whether the media are in Git LFS. Their contents have their SHA-256 for a name there, and the client gets them like any others.")] bool UsesLfs,
    [property: Description("Whether the computer has Git LFS. No other one begins to use it for the project when one of them does not.")] bool HasLfs,
    [property: Description("The files of the commit that are not in the folder of the project any more.")] IReadOnlyList<string> Deleted,
    [property: Description("The name of the computer that gives the history.")] string Computer,
    [property: Description("The names of the computers that made the commits, for those in the bundle that another one made.")] IReadOnlyDictionary<string, string> Computers);

// Not a message either, as a conversation can have many pictures in it.
[Description("The threads that a project has on a computer: the conversations of its user with agents.")]
public sealed record RemoteComputerProjectThreads(
    [property: Description("The threads, and those that have been deleted.")] IReadOnlyList<RemoteComputerProjectThread> Threads,
    [property: Description("The names of the computers that the copies of the project are on, by the IDs of the copies, as far as they are known.")] IReadOnlyDictionary<string, string> Computers);

[Description("A thread of a project.")]
public sealed record RemoteComputerProjectThread(
    [property: Description("Its ID.")] Guid Id,
    [property: Description("What the thread contains, as in RemoteComputerProjectState: the ID of each copy of the project whose changes are in it, with a number that is higher after each change.")] IReadOnlyDictionary<string, long> Changes,
    [property: Description("Stands for what is in the thread; empty for one that has been deleted.")] string Hash,
    [property: Description("The copy of the project that the thread was begun in.")] string Origin,
    [property: Description("The copy that has changed the thread last. Changes has what other copies know besides, so it does not tell.")] string Owner,
    [property: Description("What the list of threads shows and how the agent is set, as Beutl keeps it. Absent when the client has the same.")] JsonElement? Details = null,
    [property: Description("The transcript: a line of JSON for each event. A file that was sent with a message is named by \"beutl-sync:\", the SHA-256 of its contents and its extension, and one in the folder of the project by \"beutl-sync:project/\" and its path. Absent when the client has the same.")] string? Transcript = null,
    [property: Description("The contents of the files that were sent with messages, also of those that the host does not have yet and therefore does not offer.")] IReadOnlyList<RemoteContent>? Files = null);

[Description("A font that is installed on a computer.")]
public sealed record RemoteComputerProjectFont(
    [property: Description("The name of its file.")] string Name,
    [property: Description("The families in it.")] IReadOnlyList<string> Families,
    [property: Description("Its contents.")] RemoteContent Content);
