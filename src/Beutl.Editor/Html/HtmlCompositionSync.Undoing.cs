using Beutl.Engine;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Html;

// What undo and redo cannot bring back by themselves. Reading an edit back moves other elements to make room, which is no step of the history, and the scene
// does not hold which clip another one follows, which a change of the file can take away. Both are kept here with the times that changed, and come back
// when undo changes the same times back.
internal sealed partial class HtmlCompositionSync
{
    /// <summary>What a write or a reading of the file has changed.</summary>
    /// <param name="Times">The clips that got another time, with the one before and after.</param>
    /// <param name="Layers">The layers that changed without a step of the history.</param>
    /// <param name="Links">The clips that follow another clip than before, or none, by id.</param>
    private sealed record FollowUp(
        Dictionary<string, (TimeRange Before, TimeRange After)> Times,
        LayerChange[] Layers,
        Dictionary<string, (string? Before, string? After)> Links);

    private readonly record struct LayerChange(IProperty Property, int? Before, int? After);

    private static bool SameRange(TimeRange a, TimeRange b) => SameTime(a.Start, b.Start) && SameTime(a.Duration, b.Duration);

    private static Dictionary<string, (TimeRange Before, TimeRange After)> FindChangedTimes(HtmlCompositionPlan before, HtmlCompositionPlan after)
    {
        var times = new Dictionary<string, (TimeRange Before, TimeRange After)>(StringComparer.Ordinal);
        Dictionary<string, HtmlPlannedElement> earlier = before.Elements.Where(item => item.Role == HtmlElementRole.Clip)
            .ToDictionary(item => item.ClipId, StringComparer.Ordinal);
        foreach (HtmlPlannedElement item in after.Elements.Where(item => item.Role == HtmlElementRole.Clip))
        {
            if (earlier.TryGetValue(item.ClipId, out HtmlPlannedElement? known))
            {
                var (from, to) = (new TimeRange(known.Start, known.Length), new TimeRange(item.Start, item.Length));
                if (!SameRange(from, to)) times[item.ClipId] = (from, to);
            }
        }

        return times;
    }

    // For a change of the file that is a step of the history of its own, which has the layers.
    private void RememberFileChange(Placement placement, string textBefore, HtmlCompositionPlan plan)
    {
        HtmlCompositionPlan before = HtmlCompositionPlanner.Plan(placement.Path, textBefore, GetMediaLength);
        Dictionary<string, HtmlClipInfo> earlier = before.Composition.Clips.ToDictionary(clip => clip.Id, StringComparer.Ordinal);
        var links = plan.Composition.Clips
            .Where(clip => earlier.TryGetValue(clip.Id, out HtmlClipInfo? known) && known.ReferenceId != clip.ReferenceId)
            .ToDictionary(clip => clip.Id, clip => (earlier[clip.Id].ReferenceId, clip.ReferenceId), StringComparer.Ordinal);
        placement.UndoneFollowUps.Clear();
        Remember(placement, new FollowUp(FindChangedTimes(before, plan), [], links));
    }

    private static void Remember(Placement placement, FollowUp followUp)
    {
        // A step that changes no time says nothing to know its undo by.
        if (followUp.Times.Count > 0) placement.FollowUps.Add(followUp);
    }

    // What undo or redo is taking back or making again with a write that changes the times so, from the one to do first. A step can have been written
    // in parts, and a part is undone only with all that came after it.
    private static FollowUp[] TakeReplayed(Placement placement, Dictionary<string, (TimeRange Before, TimeRange After)> times)
    {
        if (placement.IsUndo is not { } isUndo || times.Count == 0) return [];

        List<FollowUp> known = isUndo ? placement.FollowUps : placement.UndoneFollowUps;
        var total = new Dictionary<string, (TimeRange Before, TimeRange After)>(StringComparer.Ordinal);
        for (int i = known.Count - 1; i >= 0; i--)
        {
            foreach ((string id, (TimeRange before, TimeRange after)) in known[i].Times)
            {
                TimeRange from = total.TryGetValue(id, out (TimeRange Before, TimeRange After) later) ? later.Before : isUndo ? after : before;
                TimeRange to = isUndo ? before : after;
                if (SameRange(from, to)) total.Remove(id);
                else total[id] = (from, to);
            }

            if (total.Count == times.Count
                && total.All(entry => times.TryGetValue(entry.Key, out (TimeRange Before, TimeRange After) now)
                    && SameRange(now.Before, entry.Value.Before) && SameRange(now.After, entry.Value.After)))
            {
                FollowUp[] taken = [.. known[i..].AsEnumerable().Reverse()];
                known.RemoveRange(i, taken.Length);
                return taken;
            }
        }

        return [];
    }

    // The layers of the scene and the ones that track mattes name, which making room moves together.
    private Dictionary<IProperty, int?> ReadLayers()
    {
        var layers = new Dictionary<IProperty, int?>(ReferenceEqualityComparer.Instance);
        foreach (Element element in _scene.Children)
        {
            layers[element.ZIndex] = element.ZIndex.Value;
            layers[element.MatteSourceZIndex] = element.MatteSourceZIndex.Value;
        }

        foreach (TimelineLayer header in _scene.Layers)
        {
            layers[header.ZIndex] = header.ZIndex.Value;
        }

        return layers;
    }

    private LayerChange[] FindChangedLayers(Dictionary<IProperty, int?> before)
        =>
        [
            .. ReadLayers()
                .Where(layer => before.TryGetValue(layer.Key, out int? known) && known != layer.Value)
                .Select(layer => new LayerChange(layer.Key, before[layer.Key], layer.Value)),
        ];

    // A layer that something else has changed since is left as it is.
    private void PutLayersBack(FollowUp[] undone)
    {
        Dictionary<IProperty, int?> now = ReadLayers();
        using (Suppress())
        using (HistoryReplay.Enter())
        {
            foreach (LayerChange change in undone.SelectMany(followUp => followUp.Layers))
            {
                if (!now.TryGetValue(change.Property, out int? layer) || layer != change.After) continue;

                now[change.Property] = change.Before;
                if (change.Property is IProperty<int> own) own.Value = change.Before!.Value;
                else ((IProperty<int?>)change.Property).Value = change.Before;
            }
        }
    }
}
