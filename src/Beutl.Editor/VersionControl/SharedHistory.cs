using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beutl.Editor.VersionControl;

// Linked computers keep the version history of a project the same: they have the same commits. Their files can differ from each other
// although nobody has changed anything. A document names a file outside the folder of the project by where one computer has it, and
// another computer keeps that file in the folder.

// Where the files of this computer differ from those in the history for such a reason. Paths are seen from the folder of the project, with
// "/" between their parts. References are those in the documents of the history, with those that the documents have here instead.
// Elsewhere are the files and folders that only this computer has in the folder. Awaited are the files that are still on their way.
// WithoutLfs is set when one of the computers has no Git LFS, so that no other one begins to use it.
internal sealed record SharedHistoryFiles(
    IReadOnlyDictionary<string, string> References, IReadOnlyCollection<string> Elsewhere, IReadOnlyCollection<string> Awaited, bool WithoutLfs = false)
{
    // In the Git folder, as it belongs to this copy of the repository.
    public const string Path = "beutl/shared-files.json";

    private readonly Lazy<Dictionary<string, string>> _toHistory = new(() => References.GroupBy(static reference => reference.Value)
        .ToDictionary(static references => references.Key, static references => references.First().Key, StringComparer.Ordinal));

    [JsonIgnore]
    public bool IsEmpty => References.Count == 0 && Elsewhere.Count == 0 && Awaited.Count == 0 && !WithoutLfs;

    // A document as this computer has it, from one of the history. path is that of the document.
    public byte[] ToThisComputer(string path, byte[] document) => Translate(path, document, References);

    // The other way round.
    public byte[] ToHistory(string path, byte[] document) => Translate(path, document, _toHistory.Value);

    private static byte[] Translate(string path, byte[] document, IReadOnlyDictionary<string, string> references)
    {
        // What somebody says names nothing.
        if (references.Count == 0 || ProjectTranscriptFiles.IsTranscript(path)) return document;

        string[] folders = path.Split('/')[..^1];
        try
        {
            return JsonStrings.Replace(document, text => ProjectReference.SeenFromProject(text, folders) is { } reference
                && references.TryGetValue(reference, out string? other) ? ProjectReference.SeenFromDocument(other, folders) : null);
        }
        catch (JsonException)
        {
            // It is not what Beutl writes, so it names nothing either.
            return document;
        }
    }

    // Whether the path is one of those, or in a folder of theirs.
    public static bool Contains(IReadOnlyCollection<string> paths, string path)
        => paths.Any(known => path.StartsWith(known, StringComparison.Ordinal) && (path.Length == known.Length || path[known.Length] == '/'));
}

// The references by which documents name files outside the folder of the project. Each document writes them as it sees them itself.
internal static class ProjectReference
{
    // folders are those that lead from the folder of the project to the document. Null for a text that names no file.
    public static string? SeenFromProject(string reference, IReadOnlyList<string> folders)
    {
        if (reference.Length == 0 || reference.AsSpan().ContainsAny('\r', '\n') || !reference.AsSpan().ContainsAny('/', '.')) return null;
        if (IsAbsolute(reference)) return reference;

        var parts = new List<string>(folders);
        foreach (string part in reference.Split('/'))
        {
            if (part == ".." && parts is [.., not ".."]) parts.RemoveAt(parts.Count - 1);
            else if (part != ".") parts.Add(part);
        }

        return string.Join('/', parts);
    }

    public static string SeenFromDocument(string reference, IReadOnlyList<string> folders)
    {
        if (IsAbsolute(reference)) return reference;

        string[] parts = reference.Split('/');
        int common = 0;
        while (common < folders.Count && common < parts.Length - 1 && parts[common] == folders[common]) common++;
        return string.Join('/', Enumerable.Repeat("..", folders.Count - common).Concat(parts[common..]));
    }

    // It begins at the root, or with a scheme or the letter of a drive.
    private static bool IsAbsolute(string reference) => reference.StartsWith('/') || reference.IndexOf(':') is > 0 and var end && !reference.AsSpan(0, end).ContainsAny('/', '.', '%');
}

// What the history of a copy ends with. Commit is null before its first version.
internal sealed record SharedHistoryTip(string Branch, string? Commit);

// The history of a copy for another computer. Branches are all of them, with their commits. HasBundle is false when the other computer has
// every commit already. Deleted are the files that the folder has no longer and the last version still has. Computers are the names of those
// that the versions were made on, for those of another computer than this one. Media are what the versions have in Git LFS, by path.
internal sealed record SharedHistory(
    string Commit, string Branch, IReadOnlyDictionary<string, string> Branches, bool HasBundle, bool UsesLfs, IReadOnlyList<string> Deleted,
    IReadOnlyDictionary<string, string> Computers)
{
    public IReadOnlyDictionary<string, SharedHistoryMedia> Media { get; init; } = new Dictionary<string, SharedHistoryMedia>();
}

// How the history of another computer becomes one with that of this one. Commit is what the other one ends with, and Branch and Branches
// are as in SharedHistory. Branches that both have gone on with become one, too. IsTaken is set when the project has what the other computer had, and IsChosen when a user has decided between two
// versions. Own are the files that the project has on this computer in any case, whatever the history says: Git does not touch them.
// Changed are the files that somebody has changed here since the last version, or null when nobody knows: no file is replaced then. Deleted
// are those that the other computer had no longer.
internal sealed record SharedHistoryJoin(
    string Commit, string Branch, IReadOnlyDictionary<string, string> Branches, bool? IsTaken, bool IsChosen, Func<string, bool> IsOwn,
    IReadOnlySet<string>? Changed, IReadOnlyCollection<string> Deleted);

// What has come of it. Missing are the files that belong into the folder and are to come from the other computer, by their paths there.
// ProjectFile is the name that the project file has in the last version, or null when it does not have exactly one.
internal sealed record SharedHistoryJoined(string Commit, IReadOnlyDictionary<string, SharedHistoryMedia> Missing, string? ProjectFile);

// The contents of a file in Git LFS.
internal sealed record SharedHistoryMedia(string Sha256, long Size);

// The computers that made the versions which this one got from others. It is kept beside the repository, as names of computers are nobody
// else's business: a commit can go to a server.
internal sealed class SharedHistoryComputers
{
    public const string Path = "beutl/shared-computers.json";

    public List<string> Names { get; init; } = [];

    // The commits, with the place that the name of their computer has in Names. It has none for one of this computer that has come back.
    public Dictionary<string, int> Commits { get; init; } = new(StringComparer.Ordinal);

    public string? Find(string commit) => Commits.TryGetValue(commit, out int index) && index >= 0 && index < Names.Count ? Names[index] : null;

    public void Add(string commit, string? name)
    {
        int index = name is null ? -1 : Names.IndexOf(name);
        if (name is not null && index < 0)
        {
            index = Names.Count;
            Names.Add(name);
        }

        Commits[commit] = index;
    }
}
