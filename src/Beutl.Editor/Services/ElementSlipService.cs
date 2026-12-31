using Beutl.Engine;
using Beutl.Language;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal sealed class ElementSlipService : IElementSlipService
{
    private readonly HistoryManager _historyManager;
    private readonly DecoderRegistry _decoders;

    public ElementSlipService(HistoryManager historyManager, DecoderRegistry decoders)
    {
        _decoders = decoders;
        _historyManager = historyManager ?? throw new ArgumentNullException(nameof(historyManager));
    }

    public bool Slip(Scene scene, IReadOnlyList<Element> elements, MediaTime delta)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(elements);
        foreach (Element element in elements)
        {
            if (element is null)
                throw new ArgumentNullException(nameof(elements), "elements must not contain null.");
        }

        if (delta == MediaTime.Zero) return false;

        if (PlanSlip(CollectMedia(scene, elements, _decoders), delta) is not { } plan) return false;
        SlippableMedia.ApplyOffsetChanges(plan.Changes);

        _historyManager.CommitUnlessJoined(CommandNames.SlipElement);
        return true;
    }

    // The media of each element that has some, and what goes along without a limit on the slip.
    internal sealed record SlipMedia(
        IReadOnlyList<(Element Element, List<SlippableMedia.Target> Targets)> Elements, List<SlippableMedia.Target> Followers)
    {
        public static readonly SlipMedia Empty = new([], []);

        public IReadOnlyList<SlippableMedia.Target> Targets { get; } = [.. Elements.SelectMany(static entry => entry.Targets)];
    }

    internal static SlipMedia CollectMedia(Scene scene, IEnumerable<Element> elements, DecoderRegistry decoders)
    {
        // Re-check membership and lock at the mutation boundary (matching Resize): a direct
        // caller may pass an off-scene element, and a clip or its layer may have been locked
        // after the drag began, so the press-time IsEditable gate is not enough. Disqualified
        // members are dropped rather than blocking the rest of the group.
        Element[] applicable = [.. elements.Distinct().Where(element => scene.Children.Contains(element) && !scene.IsElementLocked(element))];
        var followers = new List<SlippableMedia.Target>();
        var media = new SlipMedia(Collect(element => SlippableMedia.Collect(element, decoders, followers: followers)), followers);
        // With nothing to follow, such as a visualizer alone, that is the media to slip.
        return media.Targets.Count > 0 || followers.Count == 0
            ? media
            : new SlipMedia(Collect(element => SlippableMedia.Collect(element, decoders, forSplit: true)), []);

        (Element, List<SlippableMedia.Target>)[] Collect(Func<Element, List<SlippableMedia.Target>> collect)
            => [.. applicable.Select(element => (element, collect(element))).Where(static entry => entry.Item2.Count > 0)];
    }

    internal static (MediaTime Delta, Dictionary<IProperty<MediaTime>, MediaTime> Changes)? PlanSlip(SlipMedia media, MediaTime delta)
    {
        IReadOnlyList<SlippableMedia.Target> targets = media.Targets;
        if (delta == MediaTime.Zero || targets.Count == 0) return null;
        MediaTime effective = SlippableMedia.ClampSharedDelta(targets, delta);
        if (effective == MediaTime.Zero
            || !SlippableMedia.TryGetOffsetChanges(targets, effective, trim: false, out var changes)
            || changes.Values.All(change => change == MediaTime.Zero)) return null;

        SlippableMedia.AddFollowerChanges(media.Followers, effective, trim: false, changes);
        return (effective, changes);
    }
}
