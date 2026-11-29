using System.Text.Json;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;

namespace Beutl.Editor.Components.AgentTab.GenerativeUi;

internal static class BuiltInToolSurfaceHelpers
{
    internal static bool IsBeutlServer(string? serverName)
        => string.IsNullOrEmpty(serverName) || string.Equals(serverName, "beutl", StringComparison.OrdinalIgnoreCase);

    internal static bool TryReadToolData(string? output, out JsonElement data)
    {
        data = default;
        if (string.IsNullOrWhiteSpace(output))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(output);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            if (root.TryGetProperty("isSuccess", out JsonElement isSuccess) && isSuccess.ValueKind == JsonValueKind.False)
                return false;
            if (root.TryGetProperty("ok", out JsonElement ok) && ok.ValueKind == JsonValueKind.False)
                return false;
            if (root.TryGetProperty("value", out JsonElement value) && value.ValueKind == JsonValueKind.Object)
                root = value;
            else if (root.TryGetProperty("data", out JsonElement wrapped) && wrapped.ValueKind == JsonValueKind.Object)
                root = wrapped;

            data = root.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static string FormatTimeRange(double startSeconds, double endSeconds)
        => $"{FormatTime(startSeconds)} – {FormatTime(endSeconds)}";

    internal static string FormatTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
            seconds = 0;

        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? ts.ToString(@"h\:mm\:ss\.ff", CultureInfo.InvariantCulture)
            : ts.ToString(@"m\:ss\.ff", CultureInfo.InvariantCulture);
    }

    internal static string FormatSecondsQuery(double seconds)
        => Math.Max(0, double.IsFinite(seconds) ? seconds : 0).ToString("0.###", CultureInfo.InvariantCulture);

    internal static string BuildTimeUri(double seconds)
        => $"beutl://time/{FormatSecondsQuery(seconds)}";

    internal static string BuildElementUri(string? elementId, double seconds)
        => Guid.TryParse(elementId, out Guid id)
            ? $"beutl://element/{id:D}?time={FormatSecondsQuery(seconds)}"
            : BuildTimeUri(seconds);

    internal static double ReadDouble(JsonElement obj, string propertyName)
        => obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetDouble(out double value) && double.IsFinite(value)
            ? value : 0;

    internal static int ReadInt(JsonElement obj, string propertyName)
        => obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt32(out int value)
            ? value : 0;

    internal static string? ReadString(JsonElement obj, string propertyName)
        => obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() : null;
}

internal sealed class PresentUiSurfaceAdapter : IAgentToolSurfaceAdapter
{
    internal const string UnavailableSurfaceId = "agent-ui-unavailable";

    public bool CanAdapt(string toolName, string? serverName)
        => BuiltInToolSurfaceHelpers.IsBeutlServer(serverName)
            && string.Equals(toolName, "present_ui", StringComparison.Ordinal);

    public AgentToolSurfaceMatch? TryAdapt(
        string toolName, string? serverName, string? input, string? output, IReadOnlyList<AgentImagePreview> images)
    {
        if (AgentUiSurfaceCodec.TryParseFromToolOutput(output, out AgentUiSurface? surface, out bool hasSurfacePayload)
            && surface is not null)
        {
            return new AgentToolSurfaceMatch(surface, PromoteToTimeline: true);
        }

        // A surface this build cannot read (a newer schema version, an unknown node kind, or invalid content) keeps its
        // place in the timeline as a placeholder instead of vanishing.
        return hasSurfacePayload ? new AgentToolSurfaceMatch(CreateUnavailableSurface(), PromoteToTimeline: true) : null;
    }

    internal static AgentUiSurface CreateUnavailableSurface() => new(
        SurfaceId: UnavailableSurfaceId,
        Title: AgentStrings.SurfaceUnavailableTitle,
        Body: new AgentUiCalloutNode(AgentStrings.SurfaceUnavailableMessage, AgentUiSeverity.Info));
}

internal sealed class ListSubtitlesSurfaceAdapter : IAgentToolSurfaceAdapter
{
    private const int PreviewLimit = 12;

    public bool CanAdapt(string toolName, string? serverName)
        => BuiltInToolSurfaceHelpers.IsBeutlServer(serverName)
            && string.Equals(toolName, "list_subtitles", StringComparison.Ordinal);

    public AgentToolSurfaceMatch? TryAdapt(
        string toolName, string? serverName, string? input, string? output, IReadOnlyList<AgentImagePreview> images)
    {
        if (!BuiltInToolSurfaceHelpers.TryReadToolData(output, out JsonElement data)
            || !data.TryGetProperty("cues", out JsonElement cues)
            || cues.ValueKind != JsonValueKind.Array)
            return null;

        int total = cues.GetArrayLength();
        // Cue times are timeline seconds, but beutl:// links are relative to the scene start.
        double sceneStart = BuiltInToolSurfaceHelpers.ReadDouble(data, "sceneStartSeconds");
        string badge = string.Format(CultureInfo.CurrentCulture, AgentStrings.SurfaceSubtitlesCount, total);

        if (total == 0)
        {
            var empty = new AgentUiSurface(
                SurfaceId: "tool-list-subtitles",
                Title: AgentStrings.SurfaceSubtitlesTitle,
                Badge: badge,
                Body: new AgentUiCalloutNode(AgentStrings.SurfaceSubtitlesEmpty, AgentUiSeverity.Info));
            return new AgentToolSurfaceMatch(empty, PromoteToTimeline: false);
        }

        var items = new List<AgentUiActionListItem>(Math.Min(total, PreviewLimit));
        int index = 0;
        foreach (JsonElement cue in cues.EnumerateArray())
        {
            if (index++ >= PreviewLimit)
                break;
            if (cue.ValueKind != JsonValueKind.Object)
                continue;

            string text = (BuiltInToolSurfaceHelpers.ReadString(cue, "text") ?? string.Empty).ReplaceLineEndings(" ").Trim();
            if (text.Length == 0)
                continue;
            if (text.Length > 140)
                text = text[..139] + "…";

            double start = BuiltInToolSurfaceHelpers.ReadDouble(cue, "startSeconds");
            double end = BuiltInToolSurfaceHelpers.ReadDouble(cue, "endSeconds");
            int layer = BuiltInToolSurfaceHelpers.ReadInt(cue, "layer");
            string? elementId = BuiltInToolSurfaceHelpers.ReadString(cue, "elementId");

            string detail = $"{BuiltInToolSurfaceHelpers.FormatTimeRange(start, end)} · {string.Format(CultureInfo.CurrentCulture, AgentStrings.SurfaceLayer, layer)}";
            var action = new AgentUiNavigateAction(AgentStrings.SurfaceJump, BuiltInToolSurfaceHelpers.BuildElementUri(elementId, start - sceneStart));
            items.Add(new AgentUiActionListItem(text, detail, Action: action));
        }

        var children = new List<AgentUiNode> { new AgentUiActionListNode(items) };
        if (total > PreviewLimit)
        {
            children.Add(new AgentUiTextNode(
                string.Format(CultureInfo.CurrentCulture, AgentStrings.SurfaceMoreItems, total - PreviewLimit),
                AgentUiTextTone.Caption));
        }

        var surface = new AgentUiSurface(
            SurfaceId: "tool-list-subtitles",
            Title: AgentStrings.SurfaceSubtitlesTitle,
            Badge: badge,
            Body: new AgentUiStackNode(children, AgentUiOrientation.Vertical, 6));
        return new AgentToolSurfaceMatch(surface, PromoteToTimeline: false);
    }
}

internal sealed class FindGapsSurfaceAdapter : IAgentToolSurfaceAdapter
{
    private const int PreviewLimit = 12;

    public bool CanAdapt(string toolName, string? serverName)
        => BuiltInToolSurfaceHelpers.IsBeutlServer(serverName)
            && string.Equals(toolName, "find_gaps", StringComparison.Ordinal);

    public AgentToolSurfaceMatch? TryAdapt(
        string toolName, string? serverName, string? input, string? output, IReadOnlyList<AgentImagePreview> images)
    {
        if (!BuiltInToolSurfaceHelpers.TryReadToolData(output, out JsonElement data)
            || !data.TryGetProperty("gaps", out JsonElement gaps)
            || gaps.ValueKind != JsonValueKind.Array)
            return null;

        int total = gaps.GetArrayLength();
        // Gap times are timeline seconds, but beutl:// links are relative to the scene start.
        double sceneStart = BuiltInToolSurfaceHelpers.ReadDouble(data, "sceneStartSeconds");
        if (total == 0)
        {
            var empty = new AgentUiSurface(
                SurfaceId: "tool-find-gaps",
                Title: AgentStrings.SurfaceGapsTitle,
                Badge: "0",
                Body: new AgentUiCalloutNode(AgentStrings.SurfaceGapsEmpty, AgentUiSeverity.Success));
            return new AgentToolSurfaceMatch(empty, PromoteToTimeline: false);
        }

        double totalSeconds = 0;
        var items = new List<AgentUiActionListItem>(Math.Min(total, PreviewLimit));
        int index = 0;
        foreach (JsonElement gap in gaps.EnumerateArray())
        {
            if (gap.ValueKind != JsonValueKind.Object)
                continue;

            double start = BuiltInToolSurfaceHelpers.ReadDouble(gap, "startSeconds");
            double end = BuiltInToolSurfaceHelpers.ReadDouble(gap, "endSeconds");
            double duration = Math.Max(0, end - start);
            totalSeconds += duration;

            if (index++ >= PreviewLimit)
                continue;

            int layer = BuiltInToolSurfaceHelpers.ReadInt(gap, "layer");
            string title = BuiltInToolSurfaceHelpers.FormatTimeRange(start, end);
            string detail = $"{string.Format(CultureInfo.CurrentCulture, AgentStrings.SurfaceLayer, layer)} · {duration:0.##}s";
            var action = new AgentUiNavigateAction(AgentStrings.SurfaceJump, BuiltInToolSurfaceHelpers.BuildTimeUri(start - sceneStart));
            items.Add(new AgentUiActionListItem(title, detail, Action: action));
        }

        var children = new List<AgentUiNode>
        {
            new AgentUiMetricListNode(
            [
                new AgentUiMetricItem(AgentStrings.SurfaceGapsCountLabel, total.ToString(CultureInfo.CurrentCulture)),
                new AgentUiMetricItem(AgentStrings.SurfaceGapsTotalLabel, $"{totalSeconds:0.##}s")
            ]),
            new AgentUiActionListNode(items)
        };
        if (total > PreviewLimit)
        {
            children.Add(new AgentUiTextNode(
                string.Format(CultureInfo.CurrentCulture, AgentStrings.SurfaceMoreItems, total - PreviewLimit),
                AgentUiTextTone.Caption));
        }

        var surface = new AgentUiSurface(
            SurfaceId: "tool-find-gaps",
            Title: AgentStrings.SurfaceGapsTitle,
            Badge: total.ToString(CultureInfo.CurrentCulture),
            Body: new AgentUiStackNode(children, AgentUiOrientation.Vertical, 6));
        return new AgentToolSurfaceMatch(surface, PromoteToTimeline: false);
    }
}
