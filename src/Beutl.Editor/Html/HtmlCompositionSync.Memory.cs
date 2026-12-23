using System.Text.Json;
using System.Text.Json.Serialization;
using Beutl.Media;

namespace Beutl.Editor.Html;

// What the scene remembers of the last reading of each composition, which it writes into its file, so that the first reading after a
// project is opened compares like any other.
internal sealed partial class HtmlCompositionSync
{
    private static readonly JsonSerializerOptions s_readingOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>
    /// For elements that have been put back to what the files of the scene hold, with what those files remember of the compositions:
    /// takes that as what was last read of each composition, and reads each file again whatever its text is. Run it where the scene may
    /// be changed.
    /// </summary>
    public void ReadAgainFromScene()
    {
        ThrowIfDisposed();
        lock (_gate)
        {
            foreach (Placement placement in _placements.Values)
            {
                TakeReading(placement);
                placement.ReadAnyway = true;
                // A file session has no timer and reads when it is asked to; the editor reads after a moment.
                ScheduleReload(placement.Path);
            }
        }
    }

    // What the scene remembers of the last reading is what the next one compares with. Where it remembers nothing, the placement keeps
    // what it has, which is nothing for one that has not read its file.
    private void TakeReading(Placement placement)
    {
        if (_scene.SourceParts.ReadingOf(placement.Path) is not { } json)
        {
            return;
        }

        SceneReading? reading;
        try
        {
            reading = json.Deserialize<SceneReading>(s_readingOptions);
        }
        catch (JsonException)
        {
            return;
        }

        if (reading is not { Raw: { } raw, Defaults: { } defaults })
        {
            return;
        }

        placement.Raw.Clear();
        foreach ((string id, ClipRaw clip) in raw)
        {
            placement.Raw[id] = clip;
        }

        placement.Defaults = new Dictionary<string, JsonElement>(defaults, StringComparer.Ordinal);
        placement.PageLength = reading.PageLength is { } flicks ? new MediaTime(flicks) : null;
    }

    // While an edit of the file is skipped, the scene goes on remembering the older reading, so that what was skipped is not taken to
    // be up to date when the project is opened again.
    private void RememberReading(Placement placement)
    {
        if (placement.HasSkippedEdits || !IsFollowed(placement))
        {
            return;
        }

        var reading = new SceneReading(placement.Raw, placement.Defaults, placement.PageLength?.Flicks);
        _scene.SourceParts.Remember(placement.Path, JsonSerializer.SerializeToNode(reading, s_readingOptions));
    }

    // The length of the page is in flicks.
    private sealed record SceneReading(Dictionary<string, ClipRaw> Raw, Dictionary<string, JsonElement> Defaults, long? PageLength);
}
