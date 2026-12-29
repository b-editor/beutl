using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Beutl.Agents;

// The transcript of a thread as it goes from one computer to another: a line for each event. It leaves out the sessions of the agents, as
// no other computer has them, and a turn that has not ended, which comes once it is over.
internal static class AgentSharedTranscript
{
    // An event begins with its type.
    internal const string UserMessage = "{\"type\":\"userMessage\"";
    private const string SessionState = "{\"type\":\"sessionStateChanged\"";
    private const string Turn = "{\"type\":\"turn";
    private static readonly JsonDocumentOptions s_strict = new() { AllowDuplicateProperties = false };

    public static string Create(IReadOnlyList<string> lines)
    {
        var text = new StringBuilder();
        foreach (string line in lines.Take(FindEnd(lines)))
        {
            if (!line.StartsWith(SessionState, StringComparison.Ordinal))
                text.Append(line).Append('\n');
        }
        return text.ToString();
    }

    private static int FindEnd(IReadOnlyList<string> lines)
    {
        string? open = null;
        foreach (string line in lines)
        {
            if (!line.StartsWith(Turn, StringComparison.Ordinal) || Parse(line) is not { } entry || entry["turnId"]?.GetValue<string>() is not { } turn)
                continue;
            switch (entry["type"]!.GetValue<string>())
            {
                case "turnStarted":
                    open = turn;
                    break;
                case "turnCompleted" or "turnFailed" or "turnCancelled" when turn == open:
                    open = null;
                    break;
            }
        }

        return open is null ? lines.Count : lines.TakeWhile(line => !line.Contains(open, StringComparison.Ordinal)).Count();
    }

    // A transcript of another computer, without the lines that are not as Beutl writes them. What is looked for in the others is there then.
    public static string Check(string transcript)
    {
        var text = new StringBuilder(transcript.Length);
        // Ends lines where the thread store does.
        using var reader = new StringReader(transcript);
        while (reader.ReadLine() is { } line)
        {
            if (IsEvent(line))
                text.Append(line).Append('\n');
        }
        return text.ToString();
    }

    private static bool IsEvent(string line)
    {
        try
        {
            using var entry = JsonDocument.Parse(line, s_strict);
            return entry.RootElement.ValueKind == JsonValueKind.Object && entry.RootElement.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String && line.StartsWith($"{{\"type\":\"{type.GetString()}\"", StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // The files that were sent with messages.
    public static IReadOnlyCollection<string> FindFiles(string transcript)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        Rename(transcript, path =>
        {
            files.Add(path);
            return null;
        });
        return files;
    }

    // Gives the files that were sent with messages other names. One without another name keeps its own. A message in which Beutl would read
    // still other files is left out.
    public static string Rename(string transcript, Func<string, string?> rename)
    {
        if (!transcript.Contains(UserMessage, StringComparison.Ordinal))
            return transcript;

        var text = new StringBuilder(transcript.Length);
        foreach (string line in transcript.Split('\n'))
        {
            if (line.Length == 0)
                continue;

            string renamed = line;
            if (line.StartsWith(UserMessage, StringComparison.Ordinal))
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                renamed = RenameFiles(line, rename, names);
                if (!ReadFiles(renamed).All(names.Contains))
                    continue;
            }
            text.Append(renamed).Append('\n');
        }
        return text.ToString();
    }

    private static IEnumerable<string> ReadFiles(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<AgentTimelineEvent>(line, AgentJson.StoredOptions) is AgentUserMessage message
                ? (message.Attachments ?? []).Select(file => file.Path).Concat((message.Notes ?? []).Select(note => note.ImagePath)).OfType<string>()
                : [];
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // Nobody reads it.
            return [];
        }
    }

    // Every other character of the line stays, as the computers compare what they have. names gets those that the files have afterwards.
    private static string RenameFiles(string line, Func<string, string?> rename, HashSet<string> names)
    {
        byte[] json = Encoding.UTF8.GetBytes(line);
        var renamed = new MemoryStream(json.Length);
        int copied = 0;
        string? list = null;
        try
        {
            var reader = new Utf8JsonReader(json);
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                    continue;
                if (reader.CurrentDepth == 1)
                {
                    list = reader.GetString();
                    continue;
                }
                if (reader.CurrentDepth != 3 || (list, reader.GetString()) is not (("attachments", "path") or ("notes", "imagePath"))
                    || !reader.Read() || reader.TokenType != JsonTokenType.String)
                    continue;

                string path = reader.GetString()!, name = rename(path) ?? path;
                names.Add(name);
                if (name == path)
                    continue;
                renamed.Write(json, copied, (int)reader.TokenStartIndex - copied);
                renamed.Write(JsonSerializer.SerializeToUtf8Bytes(name, AgentJson.StoredOptions));
                copied = (int)reader.BytesConsumed;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return line;
        }

        if (copied == 0)
            return line;
        renamed.Write(json, copied, json.Length - copied);
        return Encoding.UTF8.GetString(renamed.GetBuffer(), 0, (int)renamed.Length);
    }

    // The same conversation as another thread.
    public static string Reassign(string transcript, Guid from, Guid to)
        => transcript.Replace(from.ToString("D"), to.ToString("D"), StringComparison.OrdinalIgnoreCase);

    private static JsonObject? Parse(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
