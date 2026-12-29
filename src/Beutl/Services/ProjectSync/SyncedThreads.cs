using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Beutl.Agents;

namespace Beutl.Services.ProjectSync;

// What is known of a thread of a project. Origin is the copy that it was begun in, and Changes is what it contains, as for the project itself.
// Hash is what every computer knows this state by; it is empty when the thread has been deleted. Read is the hash that reading it here gave,
// and empty until somebody has read it. As long as Stamp stays, so does that.
internal sealed record SyncedThread(string Origin, IReadOnlyDictionary<string, long> Changes, string Hash, string Read = "", string Stamp = "")
{
    [JsonIgnore]
    public bool IsDeleted => Hash.Length == 0;
}

// A thread in the form that all computers have it in. It is without Details and Transcript when nobody has asked for them.
internal sealed record SharedThread(SyncedThread State, AgentThreadMetadata? Details = null, string? Transcript = null);

// What becomes of a thread here. Thread is what it is from now on, and IsOwn says that this computer has its conversation already, under the
// ID Former. Otherwise it comes from the other computer.
internal sealed record ThreadChange(Guid Id, SharedThread Thread, bool IsOwn = false, Guid? Former = null);

// Makes the threads of two copies of a project the same. Both computers do that at the same time, and have to come to the same threads.
internal static class ThreadMerge
{
    public static string GetHash(AgentThreadMetadata details, string transcript)
        => Hash(JsonSerializer.Serialize(details with { LastReadAt = null }, AgentTimelineJson.Options) + "\n" + transcript);

    // Stands for all of them. Null when there has never been one.
    public static string? GetHash(IReadOnlyDictionary<Guid, SyncedThread> threads)
        => threads.Count == 0 ? null : Hash(string.Concat(threads.OrderBy(thread => thread.Key).Select(thread => $"{thread.Key}:{thread.Value.Hash}\n")));

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // own reads a thread of this computer. computers are the names of the computers by their copies.
    public static async Task<IReadOnlyList<ThreadChange>> MergeAsync(
        IReadOnlyDictionary<Guid, SyncedThread> here, IReadOnlyDictionary<Guid, SharedThread> there, Func<Guid, Task<SharedThread?>> own,
        IReadOnlyDictionary<string, string> computers)
    {
        var changes = new List<ThreadChange>();
        foreach ((Guid id, SharedThread theirs) in there)
        {
            if (!here.TryGetValue(id, out SyncedThread? known))
            {
                if (theirs.State.IsDeleted || theirs.Transcript is not null) changes.Add(new ThreadChange(id, theirs));
                continue;
            }

            Dictionary<string, long> merged = ProjectChanges.Merge(known.Changes, theirs.State.Changes);
            ProjectOrder order = ProjectChanges.Compare(known.Changes, theirs.State.Changes);
            if (order is ProjectOrder.Same or ProjectOrder.Newer) continue;

            // A conversation that somebody goes on with is not deleted.
            bool isKept = known.Hash == theirs.State.Hash || (order == ProjectOrder.Both && theirs.State.IsDeleted);
            if (isKept) changes.Add(new ThreadChange(id, new SharedThread(known with { Changes = merged }), IsOwn: true));
            else if (theirs.State.IsDeleted || (order == ProjectOrder.Both && known.IsDeleted && theirs.Transcript is not null)) changes.Add(new ThreadChange(id, With(theirs, merged)));
            // Without the conversation, it comes the next time.
            else if (theirs is { Transcript: { } transcript, Details: { } details } && await own(id).ConfigureAwait(false) is { Transcript: { } ownTranscript, Details: { } ownDetails } mine)
            {
                if (transcript == ownTranscript)
                {
                    // Only its name or something like that is another one.
                    bool isTheirs = order == ProjectOrder.Older || details.UpdatedAt > ownDetails.UpdatedAt
                        || (details.UpdatedAt == ownDetails.UpdatedAt && string.CompareOrdinal(theirs.State.Hash, known.Hash) > 0);
                    changes.Add(isTheirs ? new ThreadChange(id, With(theirs, merged) with { Transcript = null }, IsOwn: true) : new ThreadChange(id, new SharedThread(known with { Changes = merged }), IsOwn: true));
                }
                else if (order == ProjectOrder.Older || transcript.StartsWith(ownTranscript, StringComparison.Ordinal))
                {
                    changes.Add(new ThreadChange(id, With(theirs, merged)));
                }
                else if (ownTranscript.StartsWith(transcript, StringComparison.Ordinal))
                {
                    changes.Add(new ThreadChange(id, new SharedThread(known with { Changes = merged }), IsOwn: true));
                }
                else
                {
                    Split(id, mine with { State = known }, theirs, merged);
                }
            }
        }

        return changes;

        // Both computers have gone on with the conversation. The one that began it goes on with the thread, and the other one gets a new thread.
        void Split(Guid id, SharedThread mine, SharedThread theirs, Dictionary<string, long> merged)
        {
            string myCopy = FindOwner(mine.State.Changes, theirs.State.Changes), theirCopy = FindOwner(theirs.State.Changes, mine.State.Changes);
            bool isMine = myCopy == mine.State.Origin || (theirCopy != mine.State.Origin && string.CompareOrdinal(myCopy, theirCopy) < 0);
            (SharedThread stays, SharedThread goes, string copy) = isMine ? (mine, theirs, theirCopy) : (theirs, mine, myCopy);
            Guid other = CreateId(id, copy, goes.State.Changes[copy]);
            string title = goes.Details!.Title, computer = computers.GetValueOrDefault(copy, copy);
            var moved = new SharedThread(
                new SyncedThread(copy, merged, Hash($"{goes.State.Hash}:{other}")),
                goes.Details with { Id = other, Title = title.Any(IsWide) ? $"{title}（{computer}）" : $"{title} ({computer})", HasAutomaticTitle = false, HasPlaceholderTitle = false },
                AgentSharedTranscript.Reassign(goes.Transcript!, id, other));
            // What is still under the ID is read before it changes.
            if (!here.ContainsKey(other) && !there.ContainsKey(other)) changes.Add(new ThreadChange(other, moved, IsOwn: !isMine, Former: isMine ? null : id));
            changes.Add(isMine ? new ThreadChange(id, new SharedThread(mine.State with { Changes = merged }), IsOwn: true) : new ThreadChange(id, With(theirs, merged)));
        }
    }

    private static SharedThread With(SharedThread thread, Dictionary<string, long> changes) => thread with { State = thread.State with { Changes = changes, Read = "", Stamp = "" } };

    // The copy that was changed last of those that the other computer does not know the changes of.
    private static string FindOwner(IReadOnlyDictionary<string, long> changes, IReadOnlyDictionary<string, long> known)
        => changes.Where(change => change.Value > known.GetValueOrDefault(change.Key)).OrderByDescending(change => change.Value).ThenBy(change => change.Key, StringComparer.Ordinal).First().Key;

    // The same on every computer.
    private static Guid CreateId(Guid id, string copy, long change) => new(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{id}:{copy}:{change}"))).AsSpan(0, 16));

    // Texts in these scripts have parentheses of their own.
    private static bool IsWide(char character) => character is >= '\u3000' and <= '\u9fff' or >= '\uff00' and <= '\uffef';
}
