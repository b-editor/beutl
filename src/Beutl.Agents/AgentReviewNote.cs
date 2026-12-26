using System.Text.Json.Serialization;

namespace Beutl.Agents;

// What the user has to say about a spot of a frame, or about a stretch of the timeline, marked while watching. Times are in
// seconds from the start of the scene, as in the MCP tools. ImagePath is a picture of the frame with the mark drawn on it.
public sealed record AgentReviewNote(
    Guid Id,
    double StartSeconds,
    string? Text = null,
    double? EndSeconds = null,
    string? SceneId = null,
    string? SceneName = null,
    AgentNoteRegion? Region = null,
    IReadOnlyList<AgentNoteElement>? Elements = null,
    string? ImagePath = null
)
{
    // As an excerpt of the conversation tells it to an agent that has not seen the message.
    internal string Describe() =>
        FormattableString.Invariant($"{StartSeconds:0.###}")
        + (EndSeconds is { } end ? FormattableString.Invariant($"-{end:0.###}") : "")
        + " s"
        + (
            Region is { } region
                ? FormattableString.Invariant($" at {region.X}, {region.Y}, {region.Width} x {region.Height}")
                : ""
        )
        + (
            Elements is { Count: > 0 } elements
                ? $" ({string.Join(", ", elements.Select(element => $"{element.Name} {element.Id}"))})"
                : ""
        )
        + (string.IsNullOrWhiteSpace(Text) ? "" : $": {Text}");
}

// What is marked, in the scene's pixels: a box, a point when it has no size, or a line drawn by hand, whose points are in Path
// as x and y in turn.
public sealed record AgentNoteRegion(
    double X,
    double Y,
    double Width,
    double Height,
    IReadOnlyList<double>? Path = null
);

// An element under the mark. One that IsBehind reaches beyond it, such as a backdrop, while the mark goes around the others.
public sealed record AgentNoteElement(
    string Id,
    string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsBehind = false
);
