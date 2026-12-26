using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.RuntimeComponents;

/// <summary>Software that an extension installed, which stays when the extension is uninstalled.</summary>
/// <param name="Id">The <see cref="RuntimeComponent.Id"/>.</param>
/// <param name="Name">The name people know the software by.</param>
/// <param name="PackageId">The package of the extension.</param>
/// <param name="Directory">The folder it is in, below the Beutl home.</param>
internal sealed record RuntimeComponentRecord(string Id, string Name, string PackageId, string Directory);

// What is to be known of the components at the next start: which the user uninstalled, so that they do not come back by themselves, and
// what the extensions installed. Another Beutl on the home has the same file, so every change is made to the file as it is by then.
internal sealed class RuntimeComponentRecords(string filePath)
{
    private static readonly ILogger s_logger = Log.CreateLogger<RuntimeComponentRecords>();

    private readonly Lock _lock = new();

    private sealed record Content(string[] Removed, RuntimeComponentRecord[] Installed);

    public bool IsRemoved(string id)
    {
        lock (_lock)
            return Read().Removed.Contains(id);
    }

    public void SetRemoved(string id, bool isRemoved) =>
        Change(content =>
            content.Removed.Contains(id) == isRemoved
                ? content
                : content with
                {
                    Removed = isRemoved ? [.. content.Removed, id] : [.. content.Removed.Where(other => other != id)],
                }
        );

    // What the extensions have installed, those included that are not there any more.
    public IReadOnlyList<RuntimeComponentRecord> GetInstalled()
    {
        lock (_lock)
            return Read().Installed;
    }

    public void Remember(RuntimeComponentRecord record) =>
        Change(content =>
            content.Installed.Contains(record)
                ? content
                : content with
                {
                    Installed = [.. content.Installed.Where(other => other.Id != record.Id), record],
                }
        );

    public void Forget(string id) =>
        Change(content =>
            content.Installed.All(record => record.Id != id)
                ? content
                : content with
                {
                    Installed = [.. content.Installed.Where(record => record.Id != id)],
                }
        );

    private Content Read()
    {
        try
        {
            if (JsonHelper.JsonRestore(filePath) is JsonObject json)
            {
                return new Content(
                    json[nameof(Content.Removed)].Deserialize<string[]>() ?? [],
                    json[nameof(Content.Installed)].Deserialize<RuntimeComponentRecord[]>() ?? []
                );
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            s_logger.LogWarning(ex, "Could not read {File}", filePath);
        }

        return new Content([], []);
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
