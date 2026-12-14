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
    int MarkerCount = 0,
    // Search-only annotations (search_elements): the TextBlock texts / effect type names that matched.
    // Null outside search results, so read_document_summary payloads are unchanged.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? MatchedTexts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? MatchedEffectTypes = null);
