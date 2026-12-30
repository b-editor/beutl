using System.Collections.Immutable;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Reactive.Bindings;

namespace Beutl.Editor.Components.AgentTab;

// An element that a turn changed. Text says what became of it, for a tag on the picture.
internal sealed record AgentTurnChangePart(
    Guid ElementId, string Name, ElementChangeStatus Status, string Text, TimeRange Before, TimeRange After, int Layer)
{
    public bool IsMoved => Status == ElementChangeStatus.Modified && Before.Start != After.Start;

    // Where it is, or where it was once it is gone.
    public TimeRange GetRange(bool before) => before && Status != ElementChangeStatus.Added ? Before : After;
}

// A stretch of the timeline that a turn changed, long enough to see what became of it. Before and After differ for an element
// that was moved. Without parts, it is a change of the scene itself.
internal sealed record AgentTurnChange(string Name, string? Detail, ImmutableArray<AgentTurnChangePart> Parts, TimeRange Before, TimeRange After)
{
    // What an element comes in from, and how much of a long one says enough.
    private static readonly MediaTime s_lead = MediaTime.FromSeconds(0.5);
    private static readonly MediaTime s_most = MediaTime.FromSeconds(4);
    private static readonly MediaTime s_beforeEnd = MediaTime.FromSeconds(1);

    public TimeRange GetRange(bool before) => before ? Before : After;

    // In the order of the timeline. Elements that are there at the same time are one, as nobody wants to see the same stretch
    // for each of them. What leaves the picture and the sound as they were has none.
    public static ImmutableArray<AgentTurnChange> Create(SceneChanges changes, Scene scene)
    {
        var whole = new TimeRange(scene.Start.Value, scene.Duration.Value);
        var found = new List<AgentTurnChange>();
        foreach (ElementChanges element in changes.Elements)
        {
            if (Describe(element, whole) is { } change) found.Add(change);
        }

        var result = new List<AgentTurnChange>();
        foreach (AgentTurnChange change in found.OrderBy(change => change.After.Start).ThenBy(change => change.Parts[0].Layer))
        {
            if (result is not [.., var last] || last.After.End <= change.After.Start
                || last.Parts.Concat(change.Parts).Any(part => part.IsMoved))
            {
                result.Add(change);
                continue;
            }

            // The first ends where the element of the second begins, when only what is around them overlaps.
            MediaTime start = change.Parts[0].After.Start;
            if (last.Parts.All(part => part.After.End <= start))
            {
                MediaTime cut = Clamp(start, last.After.Start, last.After.End);
                TimeRange first = TimeRange.FromRange(last.After.Start, cut), second = TimeRange.FromRange(cut, change.After.End);
                result[^1] = last with { Before = first, After = first };
                result.Add(change with { Before = second, After = second });
                continue;
            }

            TimeRange both = TimeRange.FromRange(last.After.Start, last.After.End > change.After.End ? last.After.End : change.After.End);
            ImmutableArray<AgentTurnChangePart> parts = [.. last.Parts, .. change.Parts];
            result[^1] = new AgentTurnChange(AgentElementEdit.Format(AgentStrings.EditMark_ElementsChanged, parts.Length), null, parts, both, both);
        }

        foreach (ProjectChange item in changes.SceneItems)
        {
            if (Describe(item, scene, whole) is { } change && result.All(other => other.Parts.Length > 0 || other.After != change.After))
                result.Add(change);
        }

        return [.. result.OrderBy(change => change.After.Start)];
    }

    private static AgentTurnChange? Describe(ElementChanges element, TimeRange whole)
    {
        ProjectChange[] items = [.. element.Items.Where(ShowsOrSounds)];
        if (items.Length == 0) return null;

        var after = new TimeRange(element.Start, element.Length);
        MediaTime oldStart = items.FirstOrDefault(item => item.PropertyName == nameof(Element.Start))?.OldValue?.Time ?? after.Start;
        MediaTime oldEnd = items.FirstOrDefault(item => item.PropertyName == nameof(Element.Length))?.OldValue?.Time is { } length
            ? oldStart + length
            // A trim of the start leaves the end where it was, and a move takes it along.
            : items.Any(item => item.Kind == ProjectChangeKind.Trimmed) ? after.End : oldStart + after.Duration;
        var before = TimeRange.FromRange(oldStart, oldEnd);

        string detail = element.Status switch
        {
            ElementChangeStatus.Added => Strings.VersionChange_Added,
            ElementChangeStatus.Removed => Strings.VersionChange_Removed,
            _ => AgentElementEdit.JoinNames([.. items.Select(NameOf).Distinct()]),
        };
        string text = element.Status switch
        {
            ElementChangeStatus.Added => AgentStrings.EditMark_Added,
            ElementChangeStatus.Removed => AgentElementEdit.Format(AgentStrings.EditMark_ElementRemoved, element.Name),
            _ => AgentElementEdit.Format(AgentStrings.EditMark_Changed, detail),
        };
        var part = new AgentTurnChangePart(element.ElementId, element.Name, element.Status, text, before, after, element.Layer);
        (TimeRange Before, TimeRange After) shown = FindStretches(part, items);
        return Fit(shown.Before, whole) is { } first && Fit(shown.After, whole) is { } second
            ? new AgentTurnChange(element.Name, detail, [part], first, second) : null;
    }

    private static (TimeRange Before, TimeRange After) FindStretches(AgentTurnChangePart part, ProjectChange[] items)
    {
        if (part.IsMoved) return (Around(part.Before.Start, part.Before.End), Around(part.After.Start, part.After.End));

        TimeRange stretch = Around(part.After.Start, part.After.End);
        // An effect can have a length as well.
        if (items.All(item => item is { Kind: ProjectChangeKind.Trimmed, PropertyName: nameof(Element.Length) }))
        {
            // Where one of them ends and the other goes on.
            MediaTime end = part.Before.End < part.After.End ? part.Before.End : part.After.End;
            stretch = new TimeRange(end - s_beforeEnd, s_most);
        }
        else if (items.All(item => IsKeyFrame(item) && item.Time is not null))
        {
            // The keyframes, unless the start of the element has them already. Many of them are told as one item, with the time of
            // the first.
            MediaTime first = items.Min(item => item.Time!.Value);
            MediaTime last = items.Any(item => item.Count > 1) ? part.After.End : items.Max(item => item.Time!.Value);
            // Of those behind the end of the element, the way there is in the picture.
            if (first >= part.After.End) first = part.After.End - s_most + s_lead;
            first = Clamp(first, part.After.Start, part.After.End);
            last = Clamp(last, first, part.After.End);
            if (!stretch.Contains(first)) stretch = Around(first, last);
        }

        return (stretch, stretch);
    }

    private static AgentTurnChange? Describe(ProjectChange item, Scene scene, TimeRange whole)
    {
        TimeRange stretch;
        switch (item.Kind)
        {
            case ProjectChangeKind.LayerSettingChanged:
                // Its elements, from the first one on.
                TimelineLayer? layer = scene.Layers.FirstOrDefault(layer => item.ObjectPath.Contains(layer.Id.Value));
                Element? first = layer is null ? null
                    : scene.Children.Where(element => element.ZIndex.Value == layer.ZIndex.Value).MinBy(element => element.Start.Value);
                if (first is null || item.PropertyName is not (nameof(TimelineLayer.IsVideoMuted) or nameof(TimelineLayer.IsAudioMuted) or nameof(TimelineLayer.IsSolo)))
                    return null;
                stretch = Around(first.Range.Start, first.Range.End);
                break;
            case ProjectChangeKind.SceneSettingChanged when item.PropertyName is nameof(Scene.FrameSize):
                stretch = new TimeRange(whole.Start, s_most);
                break;
            default:
                return null;
        }

        return Fit(stretch, whole) is { } shown ? new AgentTurnChange(Strings.VersionChange_SceneSection, NameOf(item), [], shown, shown) : null;
    }

    // What an element is called or looks like on the timeline is no change of the picture.
    private static bool ShowsOrSounds(ProjectChange item)
        => item.Kind is not (ProjectChangeKind.MarkerAdded or ProjectChangeKind.MarkerRemoved or ProjectChangeKind.MarkerChanged or ProjectChangeKind.GroupChanged)
           && !(item.Kind == ProjectChangeKind.ElementSettingChanged && item.PropertyName is nameof(Element.Name) or nameof(Element.AccentColor));

    private static bool IsKeyFrame(ProjectChange item)
        => item.Kind is ProjectChangeKind.KeyFrameAdded or ProjectChangeKind.KeyFrameRemoved or ProjectChangeKind.KeyFrameMoved
            or ProjectChangeKind.KeyFrameValueChanged or ProjectChangeKind.KeyFrameEasingChanged;

    // The last name of the path, which the property panel shows as well.
    private static string NameOf(ProjectChange item)
        => item.Path is { Length: > 0 } path ? path[(path.LastIndexOf(ElementChangeClassifier.PathSeparator, StringComparison.Ordinal) is >= 0 and var at
            ? at + ElementChangeClassifier.PathSeparator.Length : 0)..] : item.Title;

    private static TimeRange Around(MediaTime start, MediaTime end)
        => TimeRange.FromRange(start - s_lead, end + s_lead < start + s_most ? end + s_lead : start + s_most);

    // Null for what lies outside of the scene.
    private static TimeRange? Fit(TimeRange range, TimeRange whole)
    {
        MediaTime start = Clamp(range.Start, whole.Start, whole.End), end = Clamp(range.End, whole.Start, whole.End);
        return end > start ? TimeRange.FromRange(start, end) : null;
    }

    private static MediaTime Clamp(MediaTime time, MediaTime first, MediaTime last) => time < first ? first : time > last ? last : time;
}

internal enum AgentTurnPlaybackStatus
{
    Playing,
    Paused,
    // At the end of the last change.
    Ended,
}

// ShowsBefore is the scene as it was before the turn, which is only kept until Beutl is closed.
internal sealed record AgentTurnPlaybackState(
    Guid TurnId, ImmutableArray<AgentTurnChange> Changes, int Index, bool ShowsBefore, bool HasBefore, AgentTurnPlaybackStatus Status)
{
    public AgentTurnChange Current => Changes[Index];
}

// Plays only what a turn of an agent changed, as it is now and as it was. The preview has its controls meanwhile.
internal interface IAgentTurnPlayback
{
    IReadOnlyReactiveProperty<AgentTurnPlaybackState?> State { get; }

    // recorded is what the thread knows of the changes, for a turn whose scenes are no longer kept.
    void Start(Guid turnId, SceneChanges recorded);

    // The playhead goes back to where it was, or stays where it is.
    void Stop(bool goBack);
}
