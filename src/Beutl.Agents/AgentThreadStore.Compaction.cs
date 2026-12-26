using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Beutl.Agents;

// Once a turn ends, each run of its adjacent deltas of one scope joins into one line, and the completed message ending a
// run takes the run's place and time, so a replay builds the same items from fewer lines. Other lines stay as written.
public sealed partial class AgentThreadStore
{
    internal async Task CompactTurnAsync(
        string projectPath,
        Guid threadId,
        Guid turnId,
        CancellationToken cancellationToken = default
    )
    {
        string directory = ProjectDirectory(projectPath);
        await using var projectLock = await LockAsync(directory, cancellationToken).ConfigureAwait(false);
        string path = TimelinePath(directory, threadId);
        var lines = new List<string>();
        await foreach (string line in ReadTimelineLinesAsync(path, cancellationToken).ConfigureAwait(false))
            lines.Add(line);
        if (CompactTurn(lines, turnId) is not { } compacted)
            return;

        await WriteStagedAsync(
                path,
                async stream =>
                {
                    foreach (string line in compacted)
                    {
                        await stream.WriteAsync(Encoding.UTF8.GetBytes(line), cancellationToken).ConfigureAwait(false);
                        stream.WriteByte((byte)'\n');
                    }
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // Null when nothing joins.
    internal static List<string>? CompactTurn(IReadOnlyList<string> lines, Guid turnId)
    {
        string turn = turnId.ToString("D");
        var output = new List<string>(lines.Count);
        JsonObject? run = null;
        StringBuilder? text = null;
        bool changed = false;
        foreach (string line in lines)
        {
            var entry = line.Contains(turn, StringComparison.OrdinalIgnoreCase) ? ParseTurnLine(line, turnId) : null;
            if (run is not null && entry is not null && Joins(run, entry))
            {
                changed = true;
                if (Text(entry, "type") == "assistantMessageCompleted")
                {
                    entry["timestamp"] = run["timestamp"]?.DeepClone();
                    output[^1] = entry.ToJsonString();
                    run = null;
                    text = null;
                }
                else
                {
                    (text ??= new StringBuilder(Text(run, "text"))).Append(Text(entry, "text"));
                }
                continue;
            }
            EndRun();
            output.Add(line);
            if (entry is not null && Text(entry, "type") is "assistantTextDelta" or "reasoningDelta")
                run = entry;
        }
        EndRun();
        return changed ? output : null;

        void EndRun()
        {
            if (run is not null && text is not null)
            {
                run["text"] = text.ToString();
                output[^1] = run.ToJsonString();
            }
            run = null;
            text = null;
        }
    }

    private static bool Joins(JsonObject run, JsonObject entry) =>
        (Text(run, "type"), Text(entry, "type")) switch
        {
            ("reasoningDelta", "reasoningDelta") => Text(run, "parentToolCallId") == Text(entry, "parentToolCallId"),
            ("assistantTextDelta", "assistantTextDelta" or "assistantMessageCompleted") => Text(run, "parentToolCallId")
                == Text(entry, "parentToolCallId")
                && Text(run, "messageId") == Text(entry, "messageId"),
            _ => false,
        };

    private static JsonObject? ParseTurnLine(string line, Guid turnId)
    {
        try
        {
            return
                JsonNode.Parse(line) is JsonObject entry
                && Guid.TryParse(Text(entry, "turnId"), out Guid id)
                && id == turnId
                ? entry
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonObject entry, string name) =>
        entry[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
}
