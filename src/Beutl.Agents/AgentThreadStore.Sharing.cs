using System.Text;

namespace Beutl.Agents;

// What becomes of a thread once the threads of another computer are known. Without a Thread, it goes. Without a Transcript, only its
// metadata are others. SessionOf is the thread whose conversation it goes on with: it has had another ID here until now.
internal sealed record AgentSharedChange(Guid Id, AgentThreadMetadata? Thread, string? Transcript = null, Guid? SessionOf = null);

// The threads of a project that several computers keep the same (AgentSharedTranscript). Nobody has them open meanwhile.
public sealed partial class AgentThreadStore
{
    // The threads, each with a text that is another one after every write to its transcript.
    internal Task<IReadOnlyList<(AgentThreadMetadata Thread, string Stamp)>> ListStampsAsync(string projectPath, CancellationToken cancellationToken)
        => WithIndexLockAsync<IReadOnlyList<(AgentThreadMetadata, string)>>(projectPath, (directory, threads) =>
        {
            return Task.FromResult<IReadOnlyList<(AgentThreadMetadata, string)>>([.. threads.Select(thread =>
                (thread, new FileInfo(TimelinePath(directory, thread.Id)) is { Exists: true } file ? FormattableString.Invariant($"{file.Length}-{file.LastWriteTimeUtc.Ticks}") : ""))]);
        }, cancellationToken, changes: false);

    internal async Task<IReadOnlyList<string>> ReadLinesAsync(string projectPath, Guid id, CancellationToken cancellationToken)
    {
        string directory = await OpenProjectDirectoryAsync(projectPath).ConfigureAwait(false);
        await using var projectLock = await LockAsync(directory, cancellationToken).ConfigureAwait(false);
        var lines = new List<string>();
        await foreach (string line in ReadTimelineLinesAsync(TimelinePath(directory, id), cancellationToken).ConfigureAwait(false))
            lines.Add(line);
        return lines;
    }

    // Where the files of messages are that Beutl has saved.
    internal string SharedAttachments => Path.Combine(_root, "attachments");

    // What stays with this computer: the sessions are those of the agents here, and what they may do here is not up to another computer.
    internal static AgentThreadMetadata WithoutOwn(AgentThreadMetadata thread)
        => thread with { ExternalSessionId = null, ForkFrom = null, RestorePreviousMessages = false, ContinuesOn = null, PermissionMode = default };

    // computer is what this one is called, and permission is what agents may do in threads that are new here. When it does not get to its
    // end, no conversation is lost, and a thread whose transcript is still another one than its details say does not go on in its session.
    internal Task TakeSharedAsync(
        string projectPath, IReadOnlyList<AgentSharedChange> changes, string computer, AgentPermissionMode permission, CancellationToken cancellationToken)
        => WithIndexLockAsync(projectPath, async (directory, threads) =>
        {
            var last = new List<Func<Task>>();
            foreach (var change in changes)
            {
                int index = threads.FindIndex(thread => thread.Id == change.Id);
                var own = index >= 0 ? threads[index] : null;
                if (change.Thread is not { } thread)
                {
                    if (index >= 0)
                        threads.RemoveAt(index);
                    last.Add(() =>
                    {
                        File.Delete(TimelinePath(directory, change.Id));
                        return Task.CompletedTask;
                    });
                    continue;
                }

                var before = change.SessionOf is { } former ? threads.Find(known => known.Id == former) : change.Transcript is null ? own : null;
                thread = thread with
                {
                    Id = change.Id,
                    PermissionMode = (own ?? before)?.PermissionMode ?? permission,
                    ExternalSessionId = before?.ExternalSessionId,
                    ForkFrom = before?.ForkFrom,
                    RestorePreviousMessages = before?.RestorePreviousMessages ?? change.Transcript?.Contains(AgentSharedTranscript.UserMessage, StringComparison.Ordinal) == true,
                    ContinuesOn = before is null ? computer : before.ContinuesOn,
                    LastReadAt = thread.LastReadAt is { } read && own?.LastReadAt is { } ownRead ? LaterOf(read, ownRead) : thread.LastReadAt ?? own?.LastReadAt,
                };
                if (change.Transcript is { } transcript)
                {
                    string path = TimelinePath(directory, change.Id);
                    Task WriteAsync() => WriteStagedAsync(path, stream => stream.WriteAsync(Encoding.UTF8.GetBytes(transcript), cancellationToken).AsTask(), cancellationToken);
                    if (File.Exists(path))
                        last.Add(WriteAsync);
                    else
                        await WriteAsync().ConfigureAwait(false);
                }

                if (index >= 0)
                    threads[index] = thread;
                else
                    threads.Add(thread);
            }

            await WriteIndexAsync(directory, threads, cancellationToken).ConfigureAwait(false);
            foreach (var write in last)
                await write().ConfigureAwait(false);
        }, cancellationToken);

    internal Task<AgentThreadMetadata> ContinueHereAsync(string projectPath, AgentThreadMoved marker, CancellationToken cancellationToken)
        => WithIndexLockAsync(projectPath, async (directory, threads) =>
        {
            int index = FindThread(threads, marker.ThreadId);
            var thread = threads[index] with { ContinuesOn = null };
            await SaveWithMarkerAsync(directory, threads, index, thread, marker, cancellationToken).ConfigureAwait(false);
            return thread;
        }, cancellationToken);
}
