using System.Collections.Immutable;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>
/// Selection-based and Alt+drag duplicate. File staging and group remap are in
/// <see cref="DuplicateHelper"/>; each call commits one history entry.
/// Inside <see cref="HistoryManager.ExecuteInTransaction"/> a call joins that transaction instead.
/// </summary>
public interface IElementDuplicateService
{
    /// <param name="sourceGroups">The clipboard's groups in place of the scene's, or <see langword="null"/>.</param>
    DuplicateOutcome DuplicateAtClickedPosition(
        Scene scene,
        IReadOnlyList<Element> sources,
        MediaTime clickedFrame,
        int clickedLayer,
        IReadOnlyCollection<ImmutableHashSet<Guid>>? sourceGroups);

    bool DuplicateAtPosition(
        Scene scene,
        IReadOnlyList<Element> sources,
        MediaTime anchorStart,
        int anchorZIndex);

    bool WouldOverlap(IReadOnlyList<Element> sources, MediaTime anchorStart, int anchorZIndex);
}

public sealed record DuplicateOutcome(bool Success, TimeRange ScrollToRange, int ScrollToZIndex)
{
    public static readonly DuplicateOutcome Failed = new(false, default, 0);

    /// <summary>What was duplicated, with its duplicate.</summary>
    internal IReadOnlyList<(Element Source, Element Copy)> Copies { get; init; } = [];
}
