using System.Text.Json;
using Beutl.Agents;

namespace Beutl.Editor.Components.AgentTab.GenerativeUi;

internal static class BuiltInToolSurfaceHelpers
{
    internal const int PreviewLimit = 12;

    internal static bool IsBeutlServer(string? serverName) =>
        string.IsNullOrEmpty(serverName) || string.Equals(serverName, "beutl", StringComparison.OrdinalIgnoreCase);

    internal static string FormatTimeRange(double startSeconds, double endSeconds) =>
        $"{FormatTime(startSeconds)} – {FormatTime(endSeconds)}";

    internal static string FormatTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
            seconds = 0;

        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? ts.ToString(@"h\:mm\:ss\.ff", CultureInfo.InvariantCulture)
            : ts.ToString(@"m\:ss\.ff", CultureInfo.InvariantCulture);
    }

    internal static string FormatSecondsQuery(double seconds) =>
        Math.Max(0, double.IsFinite(seconds) ? seconds : 0).ToString("0.###", CultureInfo.InvariantCulture);

    internal static string BuildTimeUri(double seconds) => $"beutl://time/{FormatSecondsQuery(seconds)}";

    internal static string BuildElementUri(string? elementId, double seconds) =>
        Guid.TryParse(elementId, out Guid id)
            ? $"beutl://element/{id:D}?time={FormatSecondsQuery(seconds)}"
            : BuildTimeUri(seconds);

    internal static double ReadDouble(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetDouble(out double value)
        && double.IsFinite(value)
            ? value
            : 0;

    internal static int ReadInt(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetInt32(out int value)
            ? value
            : 0;

    internal static string? ReadString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    // A list card of at most PreviewLimit rows under its header, with a caption that counts the rows left out.
    internal static AgentToolSurfaceMatch BuildList(
        string surfaceId,
        string title,
        string badge,
        IReadOnlyList<AgentUiNode> header,
        List<AgentUiActionListItem> items,
        int total
    )
    {
        List<AgentUiNode> children = [.. header, new AgentUiActionListNode(items)];
        if (total > PreviewLimit)
        {
            children.Add(
                new AgentUiTextNode(
                    string.Format(CultureInfo.CurrentCulture, AgentStrings.SurfaceMoreItems, total - PreviewLimit),
                    AgentUiTextTone.Caption
                )
            );
        }

        return Card(surfaceId, title, badge, new AgentUiStackNode(children, AgentUiOrientation.Vertical, 6));
    }

    internal static AgentToolSurfaceMatch Card(string surfaceId, string title, string badge, AgentUiNode body) =>
        new(new AgentUiSurface(SurfaceId: surfaceId, Title: title, Badge: badge, Body: body), PromoteToTimeline: false);
}

internal sealed record AgentToolSurfaceMatch(AgentUiSurface Surface, bool PromoteToTimeline);

// Cards are not stored: every load renders them again from the tool output kept in the thread's JSONL, so outputs are read
// leniently, and a field an older tool version did not write (such as sceneStartSeconds) falls back to a default.
internal static class AgentToolSurfaces
{
    internal const string UnavailableSurfaceId = "agent-ui-unavailable";

    // The card a Beutl tool's output shows; present_ui cards come from the codec already validated.
    public static AgentToolSurfaceMatch? TryAdapt(string toolName, string? serverName, string? output)
    {
        if (!BuiltInToolSurfaceHelpers.IsBeutlServer(serverName))
            return null;

        return toolName switch
        {
            "present_ui" => PresentUi(output),
            "list_subtitles" => Validated(ListSubtitles(output)),
            "find_gaps" => Validated(FindGaps(output)),
            _ => null,
        };
    }

    private static AgentToolSurfaceMatch? Validated(AgentToolSurfaceMatch? match) =>
        match is not null && AgentUiSurfaceValidator.Validate(match.Surface).Count == 0 ? match : null;

    private static AgentToolSurfaceMatch? PresentUi(string? output)
    {
        if (
            AgentUiSurfaceCodec.TryParseFromToolOutput(output, out AgentUiSurface? surface, out bool hasSurfacePayload)
            && surface is not null
        )
        {
            return new AgentToolSurfaceMatch(surface, PromoteToTimeline: true);
        }

        // A surface this build cannot read (a newer schema version, an unknown node kind, or invalid content) keeps its
        // place in the timeline as a placeholder instead of vanishing.
        return hasSurfacePayload
            ? new AgentToolSurfaceMatch(CreateUnavailableSurface(), PromoteToTimeline: true)
            : null;
    }

    internal static AgentUiSurface CreateUnavailableSurface() =>
        new(
            SurfaceId: UnavailableSurfaceId,
            Title: AgentStrings.SurfaceUnavailableTitle,
            Body: new AgentUiCalloutNode(AgentStrings.SurfaceUnavailableMessage, AgentUiSeverity.Info)
        );

    private static AgentToolSurfaceMatch? ListSubtitles(string? output)
    {
        if (
            !AgentUiSurfaceCodec.TryReadToolValue(output, out JsonElement data)
            || !data.TryGetProperty("cues", out JsonElement cues)
            || cues.ValueKind != JsonValueKind.Array
        )
            return null;

        int total = cues.GetArrayLength();
        // Cue times are timeline seconds, but beutl:// links are relative to the scene start.
        double sceneStart = BuiltInToolSurfaceHelpers.ReadDouble(data, "sceneStartSeconds");
        string badge = string.Format(CultureInfo.CurrentCulture, AgentStrings.SurfaceSubtitlesCount, total);

        if (total == 0)
        {
            return BuiltInToolSurfaceHelpers.Card(
                "tool-list-subtitles",
                AgentStrings.SurfaceSubtitlesTitle,
                badge,
                new AgentUiCalloutNode(AgentStrings.SurfaceSubtitlesEmpty, AgentUiSeverity.Info)
            );
        }

        var items = new List<AgentUiActionListItem>(Math.Min(total, BuiltInToolSurfaceHelpers.PreviewLimit));
        int index = 0;
        foreach (JsonElement cue in cues.EnumerateArray())
        {
            if (index++ >= BuiltInToolSurfaceHelpers.PreviewLimit)
                break;
            if (cue.ValueKind != JsonValueKind.Object)
                continue;

            string text = (BuiltInToolSurfaceHelpers.ReadString(cue, "text") ?? string.Empty)
                .ReplaceLineEndings(" ")
                .Trim();
            if (text.Length == 0)
                continue;
            if (text.Length > 140)
                text = text[..139] + "…";

            double start = BuiltInToolSurfaceHelpers.ReadDouble(cue, "startSeconds");
            double end = BuiltInToolSurfaceHelpers.ReadDouble(cue, "endSeconds");
            int layer = BuiltInToolSurfaceHelpers.ReadInt(cue, "layer");
            string? elementId = BuiltInToolSurfaceHelpers.ReadString(cue, "elementId");

            string detail =
                $"{BuiltInToolSurfaceHelpers.FormatTimeRange(start, end)} · {string.Format(CultureInfo.CurrentCulture, AgentStrings.SurfaceLayer, layer)}";
            var action = new AgentUiNavigateAction(
                AgentStrings.SurfaceJump,
                BuiltInToolSurfaceHelpers.BuildElementUri(elementId, start - sceneStart)
            );
            items.Add(new AgentUiActionListItem(text, detail, Action: action));
        }

        return BuiltInToolSurfaceHelpers.BuildList(
            "tool-list-subtitles",
            AgentStrings.SurfaceSubtitlesTitle,
            badge,
            [],
            items,
            total
        );
    }

    private static AgentToolSurfaceMatch? FindGaps(string? output)
    {
        if (
            !AgentUiSurfaceCodec.TryReadToolValue(output, out JsonElement data)
            || !data.TryGetProperty("gaps", out JsonElement gaps)
            || gaps.ValueKind != JsonValueKind.Array
        )
            return null;

        int total = gaps.GetArrayLength();
        // Gap times are timeline seconds, but beutl:// links are relative to the scene start.
        double sceneStart = BuiltInToolSurfaceHelpers.ReadDouble(data, "sceneStartSeconds");
        if (total == 0)
        {
            return BuiltInToolSurfaceHelpers.Card(
                "tool-find-gaps",
                AgentStrings.SurfaceGapsTitle,
                "0",
                new AgentUiCalloutNode(AgentStrings.SurfaceGapsEmpty, AgentUiSeverity.Success)
            );
        }

        double totalSeconds = 0;
        var items = new List<AgentUiActionListItem>(Math.Min(total, BuiltInToolSurfaceHelpers.PreviewLimit));
        int index = 0;
        foreach (JsonElement gap in gaps.EnumerateArray())
        {
            if (gap.ValueKind != JsonValueKind.Object)
                continue;

            double start = BuiltInToolSurfaceHelpers.ReadDouble(gap, "startSeconds");
            double end = BuiltInToolSurfaceHelpers.ReadDouble(gap, "endSeconds");
            double duration = Math.Max(0, end - start);
            totalSeconds += duration;

            if (index++ >= BuiltInToolSurfaceHelpers.PreviewLimit)
                continue;

            int layer = BuiltInToolSurfaceHelpers.ReadInt(gap, "layer");
            string title = BuiltInToolSurfaceHelpers.FormatTimeRange(start, end);
            string detail =
                $"{string.Format(CultureInfo.CurrentCulture, AgentStrings.SurfaceLayer, layer)} · {duration:0.##}s";
            var action = new AgentUiNavigateAction(
                AgentStrings.SurfaceJump,
                BuiltInToolSurfaceHelpers.BuildTimeUri(start - sceneStart)
            );
            items.Add(new AgentUiActionListItem(title, detail, Action: action));
        }

        AgentUiNode[] header =
        [
            new AgentUiMetricListNode([
                new AgentUiMetricItem(AgentStrings.SurfaceGapsCountLabel, total.ToString(CultureInfo.CurrentCulture)),
                new AgentUiMetricItem(AgentStrings.SurfaceGapsTotalLabel, $"{totalSeconds:0.##}s"),
            ]),
        ];
        return BuiltInToolSurfaceHelpers.BuildList(
            "tool-find-gaps",
            AgentStrings.SurfaceGapsTitle,
            total.ToString(CultureInfo.CurrentCulture),
            header,
            items,
            total
        );
    }
}
