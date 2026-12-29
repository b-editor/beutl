using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;

namespace Beutl.Editor.Components.AgentTab;

// Puts messages that were never sent back into a draft.
internal static class AgentDraftRecovery
{
    // A message that only has notes carries a text of its own, which is not the user's.
    public static AgentDraft ToDraft(AgentQueuedMessage message)
        => new(AgentReviewNoteItem.PromptOf(message.Text, message.Notes), message.Attachments, message.IncludeSceneContext,
            message.Mentions, message.Notes);

    // messages, in the order in which they waited, ahead of what draft holds.
    public static AgentDraft Join(IReadOnlyList<AgentDraft> messages, AgentDraft? draft, AgentDraft? predecessors = null)
    {
        // A steer can finish after its neighbours have already gone back. Split off only the prefix that is
        // still there. A user may have cleared the draft or written something else while the turn stopped.
        if (predecessors != null && draft != null && StartsWith(draft, predecessors))
        {
            int length = predecessors.Prompt?.Length ?? 0;
            if (length > 0 && length < draft.Prompt?.Length)
                length += 2;
            int noteCount = predecessors.Notes?.Count ?? 0;
            predecessors = predecessors with
            {
                Notes = draft.Notes?.Take(noteCount).ToArray(),
                IncludeSceneContext = draft.IncludeSceneContext
            };
            messages = [.. messages.SkipLast(1), predecessors, messages[^1]];
            draft = draft with
            {
                Prompt = draft.Prompt?[length..],
                Notes = draft.Notes?.Skip(noteCount).ToArray()
            };
        }

        var taken = new Dictionary<string, AgentContextMention>(StringComparer.OrdinalIgnoreCase);
        AgentDraft[] parts = [.. (draft is null ? messages : [.. messages, draft]).Select(part => NameApart(part, taken))];
        string prompt = string.Join("\n\n", parts.Select(part => part.Prompt).Where(text => !string.IsNullOrEmpty(text)));
        AgentContextMention[] mentions = [.. parts.SelectMany(part => part.Mentions ?? []).Distinct()];
        AgentReviewNote[] notes = [.. parts.SelectMany(part => part.Notes ?? [])];
        return new(prompt.Length > 0 ? prompt : null,
            [.. parts.SelectMany(part => part.Attachments).DistinctBy(file => file.Path, AgentThreadSessionHub.PathComparer)],
            parts.Any(part => part.IncludeSceneContext), mentions.Length > 0 ? mentions : null, notes.Length > 0 ? notes : null);
    }

    private static bool StartsWith(AgentDraft draft, AgentDraft prefix)
        => (prefix.Prompt == null || draft.Prompt == prefix.Prompt
                || draft.Prompt?.StartsWith(prefix.Prompt + "\n\n", StringComparison.Ordinal) == true)
            && (draft.Notes ?? []).Take(prefix.Notes?.Count ?? 0).Select(note => note.Id)
                .SequenceEqual((prefix.Notes ?? []).Select(note => note.Id))
            && draft.Attachments.Take(prefix.Attachments.Count).SequenceEqual(prefix.Attachments)
            && (draft.Mentions ?? []).Take(prefix.Mentions?.Count ?? 0).SequenceEqual(prefix.Mentions ?? []);

    // Each part named its mentions on its own. A token that an earlier part has for another target gets another name, in the
    // text as well as in the mention, as the composer does within one message.
    private static AgentDraft NameApart(AgentDraft part, Dictionary<string, AgentContextMention> taken)
    {
        if (part.Mentions is not { Count: > 0 } mentions)
            return part;

        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var renamed = new List<AgentContextMention>(mentions.Count);
        foreach (var mention in mentions)
        {
            if (mention.Token is not { Length: > 0 } token)
            {
                renamed.Add(mention);
                continue;
            }

            string name = names[token] = AgentMentionTokens.Unused(taken, mention, token);
            renamed.Add(taken[name] = mention with { Token = name });
        }

        return part with
        {
            Prompt = part.Prompt is { } prompt ? AgentMentionTokens.Rename(prompt, names) : null,
            Mentions = renamed
        };
    }
}
