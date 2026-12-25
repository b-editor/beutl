using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.RuntimeComponents;

// What is to be known of the components at the next start: which the user uninstalled, so that they do not come back by themselves.
// Another Beutl on the home has the same file, so every change is made to the file as it is by then.
internal sealed class RuntimeComponentRecords(string filePath)
{
    private static readonly ILogger s_logger = Log.CreateLogger<RuntimeComponentRecords>();

    private readonly Lock _lock = new();

    private sealed record Content(string[] Removed);

    public bool IsRemoved(string id)
    {
        lock (_lock)
            return Read().Removed.Contains(id);
    }

    public void SetRemoved(string id, bool isRemoved)
        => Change(content => content.Removed.Contains(id) == isRemoved
            ? content
            : content with { Removed = isRemoved ? [.. content.Removed, id] : [.. content.Removed.Where(other => other != id)] });

    private Content Read()
    {
        try
        {
            if (JsonHelper.JsonRestore(filePath) is JsonObject json)
                return new Content(json[nameof(Content.Removed)].Deserialize<string[]>() ?? []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            s_logger.LogWarning(ex, "Could not read {File}", filePath);
        }

        return new Content([]);
    }

    private void Change(Func<Content, Content> change)
    {
        lock (_lock)
        {
            Content before = Read();
            Content after = change(before);
            if (ReferenceEquals(before, after))
                return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
                JsonSerializer.SerializeToNode(after)!.JsonSave(filePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                s_logger.LogWarning(ex, "Could not write {File}", filePath);
            }
        }
    }
}
