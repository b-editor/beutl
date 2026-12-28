namespace Beutl.Agents;

// Finds the files sent with a message. Pictures and texts that Beutl saved for that are in the folder of the threads, which
// moved within the Beutl home after transcripts and drafts had named them by their paths.
internal static class ThreadFilePaths
{
    public static AgentTimelineEvent Resolve(AgentTimelineEvent entry)
        => entry is AgentUserMessage message
            ? message with
            {
                Attachments = message.Attachments?.Select(file => file with { Path = Resolve(file.Path) }).ToArray(),
                Notes = Resolve(message.Notes),
            }
            : entry;

    public static AgentDraftEntry Resolve(AgentDraftEntry entry)
        => entry.Draft is { } draft
            ? entry with
            {
                Draft = draft with
                {
                    Attachments = [.. draft.Attachments.Select(file => file with { Path = Resolve(file.Path) })],
                    Notes = Resolve(draft.Notes),
                },
            }
            : entry;

    private static AgentReviewNote[]? Resolve(IReadOnlyList<AgentReviewNote>? notes)
        => notes?.Select(note => note.ImagePath is { } path ? note with { ImagePath = Resolve(path) } : note).ToArray();

    private static string Resolve(string path) => HomeLayout.ResolveFormerPath(path, HomeLayout.AgentThreads);
}
