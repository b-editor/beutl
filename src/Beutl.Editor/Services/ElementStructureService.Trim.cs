using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal sealed partial class ElementStructureService
{
    // Whether a trim at `at` changes the element: one that a split there would cut.
    internal static bool CanTrim(Scene scene, Element target, MediaTime at)
        => !scene.IsElementLocked(target) && LeavesAFrameOnEachSide(scene, target, at);

    // Takes away what lies before `at` (atStart) or after it, as splitting there and deleting that piece does. The element itself
    // stays, with its Id and its links. Returns the elements that changed.
    internal IReadOnlyList<Element> Trim(Scene scene, IReadOnlyList<Element> targets, MediaTime at, bool atStart, bool ripple)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(targets);
        Element[] trimmed = [.. targets.Distinct().Where(target => CanTrim(scene, target, at))];
        if (trimmed.Length == 0) return trimmed;

        _historyManager.ExecuteInTransaction(() =>
        {
            GroupElement[] fitting =
                [.. scene.GroupElements.Where(group => group.CanResize && group.Fits(group.GetMembers(scene)))];
            GroupBoxKeeper? boxes = GroupBoxKeeper.Capture(scene, trimmed);
            (int ZIndex, TimeRange Range, bool IsOwnLayer)[] gaps = ripple
                ? RippleHelper.FindGaps(scene, trimmed, target => atStart
                    ? TimeRange.FromRange(target.Start.Value, at)
                    : TimeRange.FromRange(at, target.Range.End))
                : [];

            SlippableMedia.PortalInputs? portals = trimmed.Any(static target => target.Objects.OfType<DrawableTimeController>().Any()
                && target.Objects.OfType<PortalObject>().Any()) ? new(scene, at) : null;
            Dictionary<Element, SplitMedia> media = trimmed.ToDictionary(static target => target,
                target => CaptureSplitMedia(target, at, null, _decoders, portals));
            foreach (Element target in trimmed)
            {
                if (target.UncutLength.Value <= MediaTime.Zero && SlippableMedia.IsPlayedByOther(scene, target))
                    target.UncutLength.Value = target.Length.Value;
            }

            foreach (Element target in trimmed)
            {
                if (atStart) TrimStart(scene, target, at, media[target], portals);
                else TrimEnd(scene, target, at, media[target]);
            }

            FitSplitGroups(scene, fitting, []);
            if (ripple) RippleHelper.CloseGaps(scene, gaps);
            boxes?.Apply();
        }, atStart ? CommandNames.TrimStartToPlayhead : CommandNames.TrimEndToPlayhead,
            atStart ? "CommandNames." + nameof(CommandNames.TrimStartToPlayhead) : "CommandNames." + nameof(CommandNames.TrimEndToPlayhead));
        return trimmed;
    }

    // The element becomes the back piece of a split.
    private void TrimStart(Scene scene, Element target, MediaTime at, SplitMedia media, SlippableMedia.PortalInputs? portals)
    {
        MediaTime cut = at - target.Start.Value;
        if (target.UncutLength.Value > MediaTime.Zero) target.UncutOffset.Value += cut;
        target.EnterTransition.Value = null;
        ShiftLocalKeyFrames(target, -cut);
        foreach (MediaTimeMapping.ControllerCut controllerCut in media.Controllers)
        {
            if (!controllerCut.IsFront) ApplyControllerCut(controllerCut.Controller, controllerCut);
        }

        for (int i = target.Markers.Count - 1; i >= 0; i--)
        {
            ElementMarker marker = target.Markers[i];
            if (marker.Time.Value < cut)
                target.Markers.RemoveAt(i);
            else
                marker.Time.Value -= cut;
        }

        scene.MoveChild(target.ZIndex.Value, at, target.Length.Value - cut, target, _configuration.AutoAdjustSceneDuration.Value);
        ApplySplitSourceDeltas(target, media, cut, null, _decoders, portals?.For(target, target));
    }

    // The element becomes the front piece of a split.
    private void TrimEnd(Scene scene, Element target, MediaTime at, SplitMedia media)
    {
        MediaTime cut = at - target.Start.Value;
        MediaTime rest = target.Length.Value - cut;
        foreach (MediaTimeMapping.ControllerCut controllerCut in media.Controllers)
        {
            if (controllerCut.IsFront) ApplyControllerCut(controllerCut.Controller, controllerCut);
        }

        for (int i = target.Markers.Count - 1; i >= 0; i--)
        {
            if (target.Markers[i].Time.Value >= cut)
                target.Markers.RemoveAt(i);
        }

        target.ExitTransition.Value = null;
        scene.MoveChild(target.ZIndex.Value, target.Start.Value, cut, target, _configuration.AutoAdjustSceneDuration.Value);
        foreach (SplitSource source in media.Sources)
        {
            source.Source.NotifySplitted(false, MediaTime.Zero, -rest);
            if (source.Source is IUncutEndInput front) front.KeepUncutEnd(cut + rest);
        }
    }
}
