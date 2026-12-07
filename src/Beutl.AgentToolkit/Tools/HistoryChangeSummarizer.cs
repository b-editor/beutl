using System.Globalization;
using System.Text.Json.Nodes;
using Beutl.Editor;
using Beutl.Editor.Infrastructure;
using Beutl.Editor.Operations;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tools;

// Turns the operations of a committed transaction into what a reader needs to recognize the edit:
// which element or object changed, its property, and the old and new values. Used by read_history and
// by the Agent tab's context, so both describe the same transaction the same way.
internal static class HistoryChangeSummarizer
{
    private const int MaxChangesPerTransaction = 20;
    private const int MaxStringsPerTransaction = 8;
    private const int MaxItemsPerOperation = 8;
    private const int MaxTextLength = 60;

    internal static IReadOnlyList<HistoryChangeSummary> Summarize(HistoryTransaction transaction, Scene? scene = null)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        List<HistoryChangeSummary> changes = [];
        // apply_edit deserializes nested objects (brushes, transforms, effects) of every element it
        // writes, so its transaction also swaps untouched values for equal copies. Skip writes inside
        // those copies to keep the summary on the edit that actually changed something. A genuinely
        // replaced object is not skipped: writes inside it are part of the same edit.
        var equalSwappedCopies = new HashSet<CoreObject>(ReferenceEqualityComparer.Instance);
        foreach (ChangeOperation operation in transaction.Operations)
        {
            if (changes.Count >= MaxChangesPerTransaction)
                break;

            switch (operation)
            {
                case IUpdatePropertyValueOperation update:
                    if (IsWithin(update.Object, equalSwappedCopies))
                        break;
                    if (update.NewValue is CoreObject replacement && IsEqualCopy(update.OldValue, replacement))
                    {
                        equalSwappedCopies.Add(replacement);
                        break;
                    }

                    changes.Add(SummarizeProperty(update, scene));
                    break;

                case ICollectionChangeOperation collection:
                    changes.Add(SummarizeCollection(collection, scene));
                    break;

                case UpdateNodeMemberOperation member:
                    changes.Add(SummarizeNodeMember(member, scene));
                    break;

                case UpdateSplineEasingOperation easing:
                    changes.Add(SummarizeEasing(easing, scene));
                    break;

                default:
                    changes.Add(new HistoryChangeSummary("custom", TypeNameOf(operation)));
                    break;
            }
        }

        return changes;
    }

    internal static IReadOnlyList<string> SummarizeStrings(HistoryTransaction transaction, Scene? scene = null)
        => [.. Summarize(transaction, scene).Take(MaxStringsPerTransaction).Select(change => change.Description)];

    // A pending transaction has no commit name yet but still needs a label when a reader lists it.
    internal static string? TransactionDisplayName(HistoryTransaction transaction, bool isPending = false)
        => transaction.DisplayName ?? transaction.Name ?? (isPending ? "Pending edit" : null);

    internal static HistoryOriginSummary ToOriginSummary(HistoryOrigin origin)
    {
        ArgumentNullException.ThrowIfNull(origin);

        string kind = origin.Kind switch
        {
            HistoryOriginKind.User => "user",
            HistoryOriginKind.AgentTurn => "agent_turn",
            HistoryOriginKind.ExternalMcp => "external_mcp",
            HistoryOriginKind.FileSession => "file_session",
            _ => "user"
        };
        return new HistoryOriginSummary(
            kind,
            origin.ThreadId?.ToString("D"),
            origin.TurnId?.ToString("D"),
            string.IsNullOrEmpty(origin.ClientId) ? null : origin.ClientId,
            string.IsNullOrEmpty(origin.ClientName) ? null : origin.ClientName,
            string.IsNullOrEmpty(origin.SessionId) ? null : origin.SessionId);
    }

    private static HistoryChangeSummary SummarizeProperty(IUpdatePropertyValueOperation update, Scene? scene)
    {
        string property = PropertyLabel(update.PropertyPath);
        string oldValue = FormatValue(update.OldValue);
        string newValue = FormatValue(update.NewValue);
        string target = TargetLabel(update.Object, scene);
        Element? element = FindElement(update.Object, scene);
        return new HistoryChangeSummary(
            "property",
            $"{target}: {property} {oldValue} -> {newValue}",
            update.Object.Id.Value.ToString("D"),
            update.Object.GetType().Name,
            ObjectName(update.Object),
            property,
            oldValue,
            newValue,
            ElementId: ElementId(element),
            ElementName: ElementName(element));
    }

    private static HistoryChangeSummary SummarizeCollection(ICollectionChangeOperation collection, Scene? scene)
    {
        var source = collection as ICollectionChangeKindSource;
        CollectionChangeKind changeKind = source?.Kind ?? CollectionChangeKind.Added;
        string kind = changeKind switch
        {
            CollectionChangeKind.Removed => "removed",
            CollectionChangeKind.Moved => "moved",
            _ => "added"
        };
        string property = PropertyLabel(collection.PropertyPath);
        string target = TargetLabel(collection.Object, scene);
        string[] items = [.. collection.Items.OfType<object>().Take(MaxItemsPerOperation).Select(DescribeItem)];

        string description = changeKind switch
        {
            CollectionChangeKind.Moved => $"{target}: {property} moved {source?.OldIndex} -> {source?.NewIndex}"
                                         + (source?.Count > 0 ? $" ({source.Count} item(s))" : ""),
            _ => $"{target}: {property} {kind}" + (items.Length > 0 ? " " + string.Join(", ", items) : "")
        };

        Element? element = FindElement(collection.Object, scene);
        return new HistoryChangeSummary(
            kind,
            description,
            collection.Object.Id.Value.ToString("D"),
            collection.Object.GetType().Name,
            ObjectName(collection.Object),
            property,
            OldValue: null,
            NewValue: null,
            Items: items.Length == 0 ? null : items,
            ElementId: ElementId(element),
            ElementName: ElementName(element));
    }

    private static HistoryChangeSummary SummarizeNodeMember(UpdateNodeMemberOperation member, Scene? scene)
    {
        string property = PropertyLabel(member.PropertyPath);
        string oldValue = FormatValue(member.OldValue);
        string newValue = FormatValue(member.NewValue);
        var owner = member.NodeMember as CoreObject;
        string target = owner is not null ? TargetLabel(owner, scene) : member.NodeMember.GetType().Name;
        Element? element = owner is not null ? FindElement(owner, scene) : null;
        return new HistoryChangeSummary(
            "node_member",
            $"{target}: {property} {oldValue} -> {newValue}",
            owner?.Id.Value.ToString("D"),
            owner?.GetType().Name,
            owner is not null ? ObjectName(owner) : null,
            property,
            oldValue,
            newValue,
            ElementId: ElementId(element),
            ElementName: ElementName(element));
    }

    private static HistoryChangeSummary SummarizeEasing(UpdateSplineEasingOperation easing, Scene? scene)
    {
        string property = PropertyLabel(easing.PropertyPath);
        string oldValue = FormatFloat(easing.OldValue);
        string newValue = FormatFloat(easing.NewValue);
        string target = easing.Parent is { } parent ? TargetLabel(parent, scene) : nameof(UpdateSplineEasingOperation);
        Element? element = easing.Parent is { } owner ? FindElement(owner, scene) : null;
        return new HistoryChangeSummary(
            "easing",
            $"{target}: {property} {oldValue} -> {newValue}",
            easing.Parent?.Id.Value.ToString("D"),
            easing.Parent?.GetType().Name,
            easing.Parent is not null ? ObjectName(easing.Parent) : null,
            property,
            oldValue,
            newValue,
            ElementId: ElementId(element),
            ElementName: ElementName(element));
    }

    private static string PropertyLabel(string propertyPath)
    {
        (string name, PropertyPathSlot slot) = PropertyPathHelper.Parse(propertyPath);
        if (slot == PropertyPathSlot.Animation)
            return $"{name}.{nameof(PropertyPathSlot.Animation)}";
        if (slot == PropertyPathSlot.Expression)
            return $"{name}.{nameof(PropertyPathSlot.Expression)}";

        // An element property arrives prefixed with the scene's collection; the element is named separately.
        const string childrenPrefix = "Children.";
        return propertyPath.StartsWith(childrenPrefix, StringComparison.Ordinal)
            ? propertyPath[childrenPrefix.Length..]
            : propertyPath;
    }

    private static string DescribeItem(object item)
    {
        switch (item)
        {
            case Element element:
                return $"{ElementLabel(element)} ({element.Id.Value})";
            case CoreObject core:
                return $"{ObjectLabel(core)} ({core.Id.Value})";
            default:
                return FormatValue(item);
        }
    }

    private static string TargetLabel(CoreObject obj, Scene? scene)
    {
        if (obj is Scene target)
        {
            return string.IsNullOrWhiteSpace(target.Name.Value) ? "Scene" : $"Scene '{target.Name.Value}'";
        }

        Element? element = FindElement(obj, scene);
        if (element is null)
            return ObjectLabel(obj);

        return ReferenceEquals(element, obj)
            ? ElementLabel(element)
            : $"{ElementLabel(element)} ({TypeNameOf(obj)})";
    }

    private static string ElementLabel(Element element)
        => ElementName(element) is { } name ? $"Element '{name}'" : $"Element ({element.Id.Value})";

    private static string ObjectLabel(CoreObject obj)
        => ObjectName(obj) is { } name ? $"{TypeNameOf(obj)} '{name}'" : TypeNameOf(obj);

    private static string? ElementId(Element? element)
        => element?.Id.Value.ToString("D");

    private static string? ElementName(Element? element)
    {
        string? name = element?.Name.Value;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static string? ObjectName(CoreObject obj)
    {
        string? name = obj.Name.Value;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static string TypeNameOf(object obj) => obj.GetType().Name.Split('`')[0];

    private static Element? FindElement(CoreObject obj, Scene? scene)
    {
        if (obj is Element element)
            return element;

        if (obj is not IHierarchical hierarchical)
            return null;

        return scene is null
            ? hierarchical.EnumerateAncestors<Element>().FirstOrDefault()
            : hierarchical.EnumerateAncestors<Element>()
                  .FirstOrDefault(candidate => ReferenceEquals(candidate.HierarchicalParent, scene))
              ?? hierarchical.EnumerateAncestors<Element>().FirstOrDefault();
    }

    private static string FormatValue(object? value)
    {
        string text = value switch
        {
            null => "null",
            string stringValue => $"\"{stringValue}\"",
            bool boolean => boolean ? "true" : "false",
            MediaTime time => $"{FormatDouble(time.ToSeconds())}s",
            Color color => color.ToString(),
            PixelSize size => $"{size.Width}x{size.Height}",
            Element element => $"{ElementLabel(element)} ({element.Id.Value})",
            CoreObject core => $"{ObjectLabel(core)} ({core.Id.Value})",
            Enum enumValue => enumValue.ToString(),
            float single => FormatFloat(single),
            double number => FormatDouble(number),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty,
            _ => TypeNameOf(value)
        };
        return Truncate(text);
    }

    private static string FormatFloat(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static string FormatDouble(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static string Truncate(string text)
        => text.Length <= MaxTextLength ? text : text[..(MaxTextLength - 3)] + "...";

    // The same copy detection AgentEditFollower uses: an apply_edit may swap untouched nested objects.
    internal static bool IsWithin(CoreObject obj, HashSet<CoreObject> roots)
    {
        if (roots.Contains(obj))
            return true;

        for (IHierarchical? current = (obj as IHierarchical)?.HierarchicalParent; current is not null; current = current.HierarchicalParent)
        {
            if (current is CoreObject core && roots.Contains(core))
                return true;
        }

        return false;
    }

    internal static bool IsEqualCopy(object? original, CoreObject copy)
        => original is CoreObject source
           && source.GetType() == copy.GetType()
           && JsonNode.DeepEquals(CoreSerializer.SerializeToJsonObject(source), CoreSerializer.SerializeToJsonObject(copy));
}
