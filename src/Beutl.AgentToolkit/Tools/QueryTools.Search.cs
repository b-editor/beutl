using System.ComponentModel;
using System.Runtime.CompilerServices;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record SearchElementsResponse(
    string SchemaVersion,
    int TotalMatches,
    int Limit,
    int Offset,
    bool Truncated,
    IReadOnlyList<ElementSummary> Elements);

public sealed partial class QueryTools
{
    private const int DefaultSearchLimit = 50;
    private const int MaxSearchLimit = 200;
    private const int MaxMatchedTextSnippetLength = 160;

    private static readonly ConditionalWeakTable<Type, string> s_discriminators = new();
    private static readonly Type[] s_objectTypeCategories = [typeof(Drawable), typeof(Sound), typeof(EngineObject)];
    private static readonly Type[] s_effectTypeCategories = [typeof(FilterEffect), typeof(AudioEffect)];

    [McpServerTool(Name = "search_elements", ReadOnly = true)]
    [Description("Searches the current scene's timeline Elements with optional combinable filters and returns only the matching page as compact ElementSummary entries (the read_document_summary shape; matchedTexts is added when textContains matched and matchedEffectTypes when effectType matched). Use this on large scenes instead of reading the whole document summary. nameContains is a case-insensitive substring of the Element name. textContains is a case-insensitive substring of any TextBlock.Text inside the Element, including text nested in groups. objectType matches a direct object or a nested Drawable/Sound by exact type name, full type name, or $type discriminator (all case-insensitive), or by the categories 'Drawable', 'Sound', and 'EngineObject'. effectType matches any FilterEffect or AudioEffect on the Element's objects (including effects nested in effect groups) the same way, or by the categories 'FilterEffect' and 'AudioEffect'. zIndex is the exact layer; minZIndex/maxZIndex bound the layer inclusively. atTimeSeconds keeps Elements active at that scene-relative time (start inclusive, end exclusive); fromSeconds/toSeconds keep Elements overlapping that scene-relative window. totalMatches counts every match before paging; limit defaults to 50 and is capped at 200; pass offset to read the next page. Results keep scene order.")]
    public ToolResult<SearchElementsResponse> SearchElements(
        [Description("Optional case-insensitive substring filter on the Element name.")]
        string? nameContains = null,
        [Description("Optional case-insensitive substring filter on the Text of any TextBlock inside the Element, including text nested in groups.")]
        string? textContains = null,
        [Description("Optional object type filter: an exact type name (e.g. 'TextBlock'), a full type name, a $type discriminator (e.g. '[Beutl.Engine]Beutl.Graphics.Shapes:TextBlock'), or a category ('Drawable', 'Sound', 'EngineObject'). Case-insensitive. Matches direct Element objects and nested Drawables/Sounds.")]
        string? objectType = null,
        [Description("Optional effect type filter with the same matching as objectType, applied to any FilterEffect or AudioEffect on the Element's objects, including effects nested in effect groups. Categories: 'FilterEffect', 'AudioEffect'. Case-insensitive.")]
        string? effectType = null,
        [Description("Optional exact Element layer (ZIndex) filter.")]
        int? zIndex = null,
        [Description("Optional inclusive minimum Element layer (ZIndex).")]
        int? minZIndex = null,
        [Description("Optional inclusive maximum Element layer (ZIndex).")]
        int? maxZIndex = null,
        [Description("Optional scene-relative time in seconds; keeps only Elements active at that time (start inclusive, end exclusive).")]
        double? atTimeSeconds = null,
        [Description("Optional scene-relative window start in seconds; keeps only Elements overlapping [fromSeconds, toSeconds).")]
        double? fromSeconds = null,
        [Description("Optional scene-relative window end (exclusive) in seconds; keeps only Elements overlapping [fromSeconds, toSeconds).")]
        double? toSeconds = null,
        [Description("Optional maximum number of Elements to return. Defaults to 50; values above 200 are capped at 200. totalMatches still reports every match.")]
        int? limit = null,
        [Description("Optional number of matching Elements to skip before returning the page. Defaults to 0.")]
        int? offset = null)
    {
        return Execute(() =>
        {
            string? nameFilter = NormalizeSearchFilter(nameContains);
            string? textFilter = NormalizeSearchFilter(textContains);
            string? objectTypeFilter = NormalizeSearchFilter(objectType);
            string? effectTypeFilter = NormalizeSearchFilter(effectType);
            ValidateSearchLayerRange(minZIndex, maxZIndex);
            ValidateSearchTime(atTimeSeconds, nameof(atTimeSeconds));
            ValidateSearchTime(fromSeconds, nameof(fromSeconds));
            ValidateSearchTime(toSeconds, nameof(toSeconds));
            if (fromSeconds.HasValue && toSeconds.HasValue && fromSeconds.Value > toSeconds.Value)
            {
                throw ReconcileException.Rejected("fromSeconds cannot be greater than toSeconds.", nameof(fromSeconds));
            }

            if (limit is < 0)
            {
                throw ReconcileException.Rejected("limit must be non-negative.", nameof(limit));
            }

            if (offset is < 0)
            {
                throw ReconcileException.Rejected("offset must be non-negative.", nameof(offset));
            }

            int effectiveLimit = limit is null ? DefaultSearchLimit : Math.Min(limit.Value, MaxSearchLimit);
            int effectiveOffset = offset ?? 0;

            IEditingSession session = sessions.RequireSession();
            // Traverse the live scene on the session dispatcher, like read_document_summary.
            return session.ReadOnSession(() => SearchElementsCore(
                session,
                nameFilter,
                textFilter,
                objectTypeFilter,
                effectTypeFilter,
                zIndex,
                minZIndex,
                maxZIndex,
                atTimeSeconds,
                fromSeconds,
                toSeconds,
                effectiveLimit,
                effectiveOffset));
        });
    }

    private static SearchElementsResponse SearchElementsCore(
        IEditingSession session,
        string? nameFilter,
        string? textFilter,
        string? objectTypeFilter,
        string? effectTypeFilter,
        int? zIndex,
        int? minZIndex,
        int? maxZIndex,
        double? atTimeSeconds,
        double? fromSeconds,
        double? toSeconds,
        int limit,
        int offset)
    {
        Scene scene = RequireSceneRoot(session);
        MediaTime sceneStart = scene.Start.Value;
        MediaTime? at = ToAbsoluteSearchTime(atTimeSeconds, sceneStart, nameof(atTimeSeconds));
        MediaTime? from = ToAbsoluteSearchTime(fromSeconds, sceneStart, nameof(fromSeconds));
        MediaTime? to = ToAbsoluteSearchTime(toSeconds, sceneStart, nameof(toSeconds));
        bool needsDescendants = textFilter is not null || objectTypeFilter is not null || effectTypeFilter is not null;

        var matches = new List<(Element Element, IReadOnlyList<string>? MatchedTexts, IReadOnlyList<string>? MatchedEffectTypes)>();
        foreach (Element element in scene.Children)
        {
            if (nameFilter is not null && !element.Name.Value.Contains(nameFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int layer = element.ZIndex.Value;
            if (zIndex.HasValue && layer != zIndex.Value)
            {
                continue;
            }

            if (minZIndex.HasValue && layer < minZIndex.Value)
            {
                continue;
            }

            if (maxZIndex.HasValue && layer > maxZIndex.Value)
            {
                continue;
            }

            if (at.HasValue && !element.Range.Contains(at.Value))
            {
                continue;
            }

            if ((from.HasValue || to.HasValue) && !OverlapsSearchWindow(element.Range, from, to))
            {
                continue;
            }

            IReadOnlyList<string>? matchedTexts = null;
            IReadOnlyList<string>? matchedEffectTypes = null;
            if (needsDescendants)
            {
                List<EngineObject> descendants = CollectDescendantEngineObjects(element);
                if (textFilter is not null)
                {
                    matchedTexts = CollectMatchedTexts(descendants, textFilter);
                    if (matchedTexts.Count == 0)
                    {
                        continue;
                    }
                }

                if (objectTypeFilter is not null && !HasMatchingObjectType(element, descendants, objectTypeFilter))
                {
                    continue;
                }

                if (effectTypeFilter is not null)
                {
                    matchedEffectTypes = CollectMatchedEffectTypes(descendants, effectTypeFilter);
                    if (matchedEffectTypes.Count == 0)
                    {
                        continue;
                    }
                }
            }

            matches.Add((element, matchedTexts, matchedEffectTypes));
        }

        ElementSummary[] page = matches
            .Skip(offset)
            .Take(limit)
            .Select(match => CreateElementSummary(match.Element) with
            {
                MatchedTexts = match.MatchedTexts,
                MatchedEffectTypes = match.MatchedEffectTypes,
            })
            .ToArray();

        return new SearchElementsResponse(
            SchemaVersion.Current,
            matches.Count,
            limit,
            offset,
            matches.Count > offset + page.Length,
            page);
    }

    private static string? NormalizeSearchFilter(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // zIndex combined with a range is an intersection, not an error (see SearchElementsCore):
    // a layer outside the range simply matches nothing.
    private static void ValidateSearchLayerRange(int? minZIndex, int? maxZIndex)
    {
        if (minZIndex.HasValue && maxZIndex.HasValue && minZIndex.Value > maxZIndex.Value)
        {
            throw ReconcileException.Rejected("minZIndex cannot be greater than maxZIndex.", nameof(minZIndex));
        }
    }

    private static void ValidateSearchTime(double? seconds, string parameterName)
    {
        if (seconds.HasValue && (!double.IsFinite(seconds.Value) || seconds.Value < 0))
        {
            throw ReconcileException.Rejected(
                $"{parameterName} must be a finite, non-negative number of seconds.",
                parameterName);
        }
    }

    private static MediaTime? ToAbsoluteSearchTime(double? seconds, MediaTime sceneStart, string parameterName)
    {
        if (seconds is not { } value)
        {
            return null;
        }

        try
        {
            return MediaTime.FromSeconds(value) + sceneStart;
        }
        catch (OverflowException)
        {
            throw ReconcileException.Rejected(
                "The time in seconds is outside the supported timeline range.",
                parameterName);
        }
    }

    // Half-open overlap of the element's [Start, End) with the window; an empty element or an
    // empty (zero-width) window overlaps nothing.
    private static bool OverlapsSearchWindow(TimeRange range, MediaTime? from, MediaTime? to)
    {
        if (range.IsEmpty)
        {
            return false;
        }

        if (from.HasValue && to.HasValue && from.Value >= to.Value)
        {
            return false;
        }

        if (from.HasValue && range.End <= from.Value)
        {
            return false;
        }

        if (to.HasValue && range.Start >= to.Value)
        {
            return false;
        }

        return true;
    }

    private static List<EngineObject> CollectDescendantEngineObjects(Element element)
    {
        var objects = new List<EngineObject>();
        // The one walk searches and Id lookups share. ProjectItems are not descended into, so a
        // referenced scene's contents never match this element's search.
        foreach (object item in ChildObjects.Walk(element, static child => child is ProjectItem))
        {
            if (item is EngineObject engineObject)
            {
                objects.Add(engineObject);
            }
        }

        return objects;
    }

    private static IReadOnlyList<string> CollectMatchedTexts(List<EngineObject> descendants, string textFilter)
    {
        var texts = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (EngineObject candidate in descendants)
        {
            string? text = (candidate as TextBlock)?.Text.Value;
            if (text is null || !text.Contains(textFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string snippet = text.Length <= MaxMatchedTextSnippetLength
                ? text
                : text[..MaxMatchedTextSnippetLength] + "…";
            if (seen.Add(snippet))
            {
                texts.Add(snippet);
            }
        }

        return texts;
    }

    private static bool HasMatchingObjectType(Element element, List<EngineObject> descendants, string objectTypeFilter)
    {
        var directObjects = new HashSet<EngineObject>(element.Objects, ReferenceEqualityComparer.Instance);
        foreach (EngineObject candidate in descendants)
        {
            // Direct objects always count; below them only content objects (drawables and sounds),
            // so infrastructure such as transforms, brushes, and effects is searched with
            // effectType instead of matching as an "object".
            if (!directObjects.Contains(candidate) && candidate is not Drawable && candidate is not Sound)
            {
                continue;
            }

            if (MatchesSearchType(candidate, objectTypeFilter, s_objectTypeCategories))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<string> CollectMatchedEffectTypes(List<EngineObject> descendants, string effectTypeFilter)
    {
        var effectTypes = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (EngineObject candidate in descendants)
        {
            if (candidate is not FilterEffect && candidate is not AudioEffect)
            {
                continue;
            }

            if (MatchesSearchType(candidate, effectTypeFilter, s_effectTypeCategories))
            {
                string typeName = candidate is IFallback fallback && fallback.TryGetTypeName(out string? fallbackName) && !string.IsNullOrEmpty(fallbackName)
                    ? fallbackName
                    : candidate.GetType().Name;
                if (seen.Add(typeName))
                {
                    effectTypes.Add(typeName);
                }
            }
        }

        return effectTypes;
    }

    // Exact, case-insensitive match against the type name, its full name, or its $type
    // discriminator. A query naming one of the abstract categories matches any object of that
    // category. A fallback object's original (unloaded) type name also matches.
    private static bool MatchesSearchType(EngineObject obj, string query, Type[] categories)
    {
        Type type = obj.GetType();
        foreach (Type category in categories)
        {
            if (SearchTypeEquals(query, category.Name)
                || SearchTypeEquals(query, category.FullName)
                || SearchTypeEquals(query, GetDiscriminator(category))
                || SearchTypeEquals(query, WithoutAssemblyBracket(GetDiscriminator(category))))
            {
                return category.IsAssignableFrom(type);
            }
        }

        if (SearchTypeEquals(query, type.Name)
            || SearchTypeEquals(query, type.FullName)
            || SearchTypeEquals(query, GetDiscriminator(type))
            || SearchTypeEquals(query, WithoutAssemblyBracket(GetDiscriminator(type))))
        {
            return true;
        }

        if (obj is IFallback fallback
            && fallback.TryGetTypeName(out string? fallbackTypeName)
            && fallbackTypeName is not null
            && (SearchTypeEquals(query, fallbackTypeName)
                || SearchTypeEquals(query, WithoutAssemblyBracket(fallbackTypeName))))
        {
            return true;
        }

        return false;
    }

    private static string WithoutAssemblyBracket(string discriminator)
    {
        int close = discriminator.IndexOf(']');
        return close >= 0 ? discriminator[(close + 1)..] : discriminator;
    }

    private static string GetDiscriminator(Type type)
        => s_discriminators.GetValue(type, static t => IdentityHelper.WriteDiscriminator(t));

    private static bool SearchTypeEquals(string query, string? candidate)
        => candidate is not null && string.Equals(query, candidate, StringComparison.OrdinalIgnoreCase);
}
