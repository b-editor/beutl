using System.Text.Json.Serialization;

namespace Beutl.AgentToolkit.Tools;

public sealed record ElementSummary(
    string Id,
    string Name,
    string Start,
    string Length,
    int ZIndex,
    IReadOnlyList<ObjectSummary> Objects,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    int MarkerCount = 0);
