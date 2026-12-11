using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beutl.Editor.VersionControl;

/// <summary>
/// Records a combine between rewriting the local refs and sending the result to origin, so a rerun
/// after a failure finishes the pushes instead of rewriting the history again.
/// </summary>
internal sealed class CombineHistoryJournal
{
    private static readonly JsonSerializerOptions s_options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public int Version { get; set; } = 1;

    public string BaseCommit { get; set; } = string.Empty;

    // Set once the local refs have moved. Until then the journal only announces the rewrite.
    public bool LocalRefsUpdated { get; set; }

    // The local ref the rewrite moved first, and its value before and after, to tell whether it did.
    public string CheckedOutRef { get; set; } = string.Empty;

    public string CheckedOutOld { get; set; } = string.Empty;

    public string CheckedOutNew { get; set; } = string.Empty;

    public List<string> BackupRefs { get; set; } = [];

    // Every old commit or tag object mapped to the one that replaces it, so a branch someone pushed
    // to in the meantime can be rewritten the same way.
    public Dictionary<string, string> Rewrites { get; set; } = new(StringComparer.Ordinal);

    public List<CombineHistoryPush> Pushes { get; set; } = [];

    public static async Task<CombineHistoryJournal?> LoadAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        await using FileStream stream = File.OpenRead(path);
        CombineHistoryJournal? journal = await JsonSerializer
            .DeserializeAsync<CombineHistoryJournal>(stream, s_options, cancellationToken)
            .ConfigureAwait(false);
        if (journal is null || journal.Version != 1)
        {
            throw new InvalidOperationException(
                $"The combine journal '{path}' cannot be read by this version of Beutl.");
        }

        journal.Rewrites = new Dictionary<string, string>(journal.Rewrites, StringComparer.Ordinal);
        return journal;
    }

    public async Task SaveAsync(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        await using (FileStream stream = File.Create(temporary))
        {
            await JsonSerializer.SerializeAsync(stream, this, s_options, CancellationToken.None)
                .ConfigureAwait(false);
        }

        File.Move(temporary, path, overwrite: true);
    }
}

/// <param name="RemoteRef">The ref on origin, such as refs/heads/main.</param>
/// <param name="TrackingRef">The local ref that mirrors it, which moves once the push succeeded.</param>
/// <param name="Old">The value origin had when the history was combined: the push's lease.</param>
/// <param name="New">The rewritten value, or null when the ref is removed.</param>
internal sealed class CombineHistoryPush
{
    public string RemoteRef { get; set; } = string.Empty;

    public string TrackingRef { get; set; } = string.Empty;

    public string Old { get; set; } = string.Empty;

    public string? New { get; set; }

    public bool IsBranch { get; set; }

    public bool Done { get; set; }
}
