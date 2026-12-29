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
    public static AgentDraft Join(IReadOnlyList<AgentDraft> messages, AgentDraft? draft)
    {
        var taken = new Dictionary<string, AgentContextMention>(StringComparer.OrdinalIgnoreCase);
        AgentDraft[] parts = [.. (draft is null ? messages : [.. messages, draft]).Select(part => NameApart(part, taken))];
        string prompt = string.Join("\n\n", parts.Select(part => part.Prompt).Where(text => !string.IsNullOrEmpty(text)));
        AgentContextMention[] mentions = [.. parts.SelectMany(part => part.Mentions ?? []).Distinct()];
        AgentReviewNote[] notes = [.. parts.SelectMany(part => part.Notes ?? [])];
        return new(prompt.Length > 0 ? prompt : null,
            [.. parts.SelectMany(part => part.Attachments).DistinctBy(file => file.Path, AgentThreadSessionHub.PathComparer)],
            parts.Any(part => part.IncludeSceneContext), mentions.Length > 0 ? mentions : null, notes.Length > 0 ? notes : null);
    }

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
