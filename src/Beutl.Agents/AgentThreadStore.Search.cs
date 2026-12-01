using System.Text.Json;

namespace Beutl.Agents;

public sealed partial class AgentThreadStore
{
    public async Task<IReadOnlyList<AgentThreadSearchHit>> SearchThreadsAsync(
        string projectPath, string query, bool includeArchived, CancellationToken cancellationToken = default)
    {
        string term = OneLine(query);
        if (term.Length == 0)
            return [];
        var threads = await ListAsync(projectPath, cancellationToken).ConfigureAwait(false);
        string directory = await OpenProjectDirectoryAsync(projectPath).ConfigureAwait(false);
        var matches = new List<AgentThreadSearchHit>();
        foreach (var thread in threads)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (thread.IsArchived && !includeArchived)
                continue;

            // Release the project lock between transcripts so active threads can keep writing.
            await using var projectLock = await LockAsync(directory, cancellationToken).ConfigureAwait(false);
            if (await FindSnippetAsync(TimelinePath(directory, thread.Id), term, cancellationToken).ConfigureAwait(false) is { } snippet)
                matches.Add(new(thread, snippet));
        }
        return matches;
    }

    // A finished turn keeps its streamed text in joined lines (CompactTurnAsync), so each line is searched on its own.
    private static async Task<string?> FindSnippetAsync(string path, string term, CancellationToken cancellationToken)
    {
        await foreach (var line in ReadTimelineLinesAsync(path, cancellationToken).ConfigureAwait(false))
        {
            string? text;
            try
            {
                using var document = JsonDocument.Parse(line);
                var entry = document.RootElement;
                text = Property(entry, "type") is "userMessage" or "assistantMessageCompleted" or "assistantTextDelta"
                    ? Property(entry, "text")
                    : null;
            }
            catch (JsonException)
            {
                continue;
            }
            if (MakeSnippet(text, term) is { } snippet)
                return snippet;
        }
        return null;
    }

    private static string? Property(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static string OneLine(string text)
        => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    internal static string TruncateOneLine(string text, int maxLength)
    {
        string line = OneLine(text);
        if (line.Length <= maxLength)
            return line;
        int end = AdjustEndForSurrogate(line, maxLength - 1);
        return line[..end] + "…";
    }

    private static int AdjustEndForSurrogate(string text, int end)
        => end > 0 && char.IsHighSurrogate(text[end - 1]) ? end - 1 : end;

    private static string? MakeSnippet(string? text, string term)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        string line = OneLine(text);
        int match = line.IndexOf(term, StringComparison.OrdinalIgnoreCase);
        if (match < 0)
            return null;

        int start = Math.Max(0, match - 40);
        if (start > 0 && char.IsLowSurrogate(line[start]))
            start--;
        int end = AdjustEndForSurrogate(line, Math.Min(line.Length, start + 128));
        return (start > 0 ? "…" : "") + line[start..end].Trim() + (end < line.Length ? "…" : "");
    }
}
