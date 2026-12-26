using System.ComponentModel;
using System.Text.RegularExpressions;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed partial class QueryTools
{
    [McpServerTool(Name = "search_elements", ReadOnly = true)]
    [Description(
        "Finds compact element or object handles in the current scene. Use this instead of reading the whole document when looking for specific clips. Element filters and object filters are combined with AND. In live MCP, pass sceneId."
    )]
    public ToolResult<SearchElementsResponse> SearchElements(
        [Description("Case-insensitive substring of the element name.")] string? name = null,
        [Description(
            "Case-insensitive substring of a TextBlock's stored text, or a safe regular expression when textIsRegex is true."
        )]
            string? text = null,
        [Description(
            "Treat text as a case-insensitive regular expression; backreferences and lookaround are not supported."
        )]
            bool textIsRegex = false,
        [Description("Exact object type name, full name, or Beutl type discriminator (case-insensitive).")]
            string? objectType = null,
        [Description("Exact layer index.")] int? zIndex = null,
        [Description("Inclusive start of the overlap window in timeline seconds.")] double? startSeconds = null,
        [Description("Exclusive end of the overlap window in timeline seconds.")] double? endSeconds = null,
        [Description(
            "Match the presence or absence of configured filter effects. Empty effect groups do not count; expressions are not evaluated."
        )]
            bool? hasEffect = null,
        [Description("Number of matching rows to skip. Defaults to 0.")] int offset = 0,
        [Description("Maximum returned rows, 1 through 100. Defaults to 50.")] int limit = 50,
        CancellationToken cancellationToken = default
    )
    {
        return Execute(() =>
        {
            if (offset < 0)
                throw ReconcileException.Rejected("offset must be non-negative.", nameof(offset));
            if (limit is < 1 or > 100)
                throw ReconcileException.Rejected("limit must be between 1 and 100.", nameof(limit));

            MediaTime? start = ParseSearchTime(startSeconds, nameof(startSeconds));
            MediaTime? end = ParseSearchTime(endSeconds, nameof(endSeconds));
            if (start is { } min && end is { } max && min >= max)
                throw ReconcileException.Rejected("endSeconds must be greater than startSeconds.", nameof(endSeconds));

            Regex? pattern = CreateTextPattern(text, textIsRegex);
            IEditingSession session = sessions.RequireSession();
            return session.ReadOnSession(() =>
            {
                Scene scene = RequireSceneRoot(session);
                // Read one extra result to determine whether another page exists without scanning
                // the rest of the scene or materializing every match.
                ElementSearchMatch[] page = EnumerateMatches(scene).Skip(offset).Take(limit + 1).ToArray();
                int? nextOffset = page.Length > limit && offset <= int.MaxValue - limit ? offset + limit : null;
                if (page.Length > limit)
                    Array.Resize(ref page, limit);
                return new SearchElementsResponse(scene.Id.Value.ToString(), page, nextOffset);
            });

            IEnumerable<ElementSearchMatch> EnumerateMatches(Scene scene)
            {
                bool filterObjects = text is not null || objectType is not null || hasEffect.HasValue;
                foreach (Element element in scene.Children)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (
                        name is not null
                            && !(element.Name.Value?.Contains(name, StringComparison.OrdinalIgnoreCase) ?? false)
                        || zIndex is { } layer && element.ZIndex.Value != layer
                        || start is { } from && element.Range.End <= from
                        || end is { } to && element.Range.Start >= to
                    )
                    {
                        continue;
                    }

                    var row = new ElementSearchMatch(
                        element.Id.Value.ToString(),
                        element.Name.Value,
                        element.Start.Value.ToSeconds(),
                        element.Length.Value.ToSeconds(),
                        element.ZIndex.Value
                    );
                    if (!filterObjects)
                    {
                        yield return row;
                        continue;
                    }

                    foreach (EngineObject obj in EnumerateSearchObjects(element, cancellationToken))
                    {
                        Type type = obj.GetType();
                        if (
                            objectType is not null
                            && !string.Equals(type.Name, objectType, StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(type.FullName, objectType, StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(
                                IdentityHelper.WriteDiscriminator(type),
                                objectType,
                                StringComparison.OrdinalIgnoreCase
                            )
                        )
                        {
                            continue;
                        }

                        if (
                            text is not null
                            && (
                                obj is not TextBlock block
                                || block.Text.Value is not { } value
                                || !(
                                    pattern?.IsMatch(value) ?? value.Contains(text, StringComparison.OrdinalIgnoreCase)
                                )
                            )
                        )
                        {
                            continue;
                        }

                        if (
                            hasEffect is { } expected
                            && obj.Properties.Any(property =>
                                IsEffectProperty(property) && HasConfiguredEffect(property.Value)
                            ) != expected
                        )
                            continue;

                        yield return row with
                        {
                            ObjectId = obj.Id.Value.ToString(),
                            ObjectName = obj.Name.Value,
                            ObjectType = type.FullName ?? type.Name,
                        };
                    }
                }
            }
        });
    }

    private static IEnumerable<EngineObject> EnumerateSearchObjects(
        Element element,
        CancellationToken cancellationToken
    )
    {
        var pending = new Stack<IHierarchical>();
        var visited = new HashSet<IHierarchical>(ReferenceEqualityComparer.Instance);
        for (int i = element.Objects.Count - 1; i >= 0; i--)
            pending.Push(element.Objects[i]);

        while (pending.TryPop(out IHierarchical? current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(current))
                continue;

            if (current is EngineObject obj)
                yield return obj;

            for (int i = current.HierarchicalChildren.Count - 1; i >= 0; i--)
                pending.Push(current.HierarchicalChildren[i]);
        }
    }

    private static bool HasConfiguredEffect(object? value) =>
        value switch
        {
            FilterEffectGroup group => group.Children.Any(HasConfiguredEffect),
            FilterEffect => true,
            _ => false,
        };

    private static MediaTime? ParseSearchTime(double? seconds, string name)
    {
        if (seconds is not { } value)
            return null;
        if (!double.IsFinite(value))
            throw ReconcileException.Rejected("Supply finite timeline seconds.", name);
        try
        {
            return MediaTime.FromSeconds(value);
        }
        catch (OverflowException)
        {
            throw ReconcileException.Rejected("The time in seconds is outside the supported timeline range.", name);
        }
    }

    private static Regex? CreateTextPattern(string? text, bool textIsRegex)
    {
        if (!textIsRegex)
            return null;
        if (string.IsNullOrEmpty(text) || text.Length > 256)
            throw ReconcileException.Rejected(
                "Supply a non-empty regular expression of at most 256 characters.",
                nameof(text)
            );
        try
        {
            return new Regex(
                text,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
                TimeSpan.FromMilliseconds(50)
            );
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw ReconcileException.Rejected("Invalid or unsupported regular expression.", nameof(text));
        }
    }
}

public sealed record SearchElementsResponse(string SceneId, IReadOnlyList<ElementSearchMatch> Matches, int? NextOffset);

public sealed record ElementSearchMatch(
    string ElementId,
    string? ElementName,
    double StartSeconds,
    double DurationSeconds,
    int ZIndex,
    string? ObjectId = null,
    string? ObjectName = null,
    string? ObjectType = null
);
