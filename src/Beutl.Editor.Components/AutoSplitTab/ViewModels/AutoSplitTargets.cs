using System.Collections.Immutable;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.AutoSplitTab.ViewModels;

public enum AutoSplitKind
{
    Silence,
    Cuts,
}

// Which elements are analyzed for those that were chosen.
internal static class AutoSplitTargets
{
    public static bool CanAnalyze(Scene scene, Element element, AutoSplitKind kind)
        => kind == AutoSplitKind.Silence ? SilenceSplitViewModel.CanAnalyze(scene, element) : CutDetectionViewModel.CanAnalyze(scene, element);

    // Each chosen element, or what is linked with it where it has no such media itself, as the sound of a video. With
    // includeLinked what is linked is cut together, so of linked elements that lie over each other only the first counts.
    public static Element[] Find(Scene scene, IReadOnlyList<Element> chosen, AutoSplitKind kind, bool includeLinked = true)
    {
        var found = new List<Element>();
        foreach (Element element in chosen)
        {
            if (scene.IsElementLocked(element)) continue;

            ImmutableHashSet<Guid>? linked = scene.FindGroup(element.Id.Value);
            bool hasMedia = CanAnalyze(scene, element, kind);
            bool isCutAlone = hasMedia && !includeLinked;
            IEnumerable<Element> candidates = hasMedia ? [element]
                : linked is null ? []
                : scene.Children.Where(other => linked.Contains(other.Id.Value) && CanAnalyze(scene, other, kind));
            foreach (Element candidate in candidates)
            {
                if (!found.Exists(other => other == candidate
                    || (!isCutAlone && linked?.Contains(other.Id.Value) == true && other.Range.Intersect(candidate.Range).Duration > MediaTime.Zero)))
                {
                    found.Add(candidate);
                }
            }
        }

        return [.. found.OrderBy(static element => element.Start.Value).ThenBy(static element => element.ZIndex.Value)];
    }
}
