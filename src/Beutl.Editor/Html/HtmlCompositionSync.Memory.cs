using System.Text.Json;
using System.Text.Json.Nodes;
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

    // What the scene remembers of the last reading is what the next one compares with. The file of a scene that an earlier version of
    // Beutl saved remembers nothing, and what was read first since it was opened is the closest to what its elements follow.
    private void TakeReading(Placement placement)
    {
        if ((_scene.SourceParts.ReadingOf(placement.Path) ?? placement.FirstReading) is not { } json)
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
        placement.PageLayer = reading.PageLayer;
        placement.Deferred = reading.Deferred ?? [];
    }

    private void RememberReading(Placement placement)
    {
        if (!IsFollowed(placement))
        {
            return;
        }

        var reading = new SceneReading(
            placement.Raw,
            placement.Defaults,
            placement.PageLength?.Flicks,
            placement.PageLayer,
            placement.Deferred.Count > 0 ? placement.Deferred : null);
        JsonNode json = JsonSerializer.SerializeToNode(reading, s_readingOptions)!;
        placement.FirstReading ??= json;
        _scene.SourceParts.Remember(placement.Path, json);
    }

    // Puts the layer that the lanes are counted from back or forward with undo and redo, leaving the rest of the reading as it is.
    private void SetPageLayer(Placement placement, int? pageLayer)
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            if (!_placements.TryGetValue(placement.Path, out Placement? current) || !ReferenceEquals(current, placement))
            {
                return;
            }

            placement.PageLayer = pageLayer;
            if (_scene.SourceParts.ReadingOf(placement.Path) is not JsonObject reading)
            {
                return;
            }

            if (pageLayer is { } layer)
            {
                reading["PageLayer"] = layer;
            }
            else
            {
                reading.Remove("PageLayer");
            }

            _scene.SourceParts.Remember(placement.Path, reading);
        }
    }

    // The length of the page is in flicks. Deferred holds, by the id of the element, what each element that a lock kept from taking the
    // file was last given, which it is compared with once it is unlocked, whether the project was closed since or not.
    private sealed record SceneReading(
        Dictionary<string, ClipRaw> Raw,
        Dictionary<string, JsonElement> Defaults,
        long? PageLength,
        int? PageLayer,
        Dictionary<Guid, DeferredEdit>? Deferred);
}
