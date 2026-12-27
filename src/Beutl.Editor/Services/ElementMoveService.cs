using Beutl.Configuration;
using Beutl.Language;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal sealed class ElementMoveService : IElementMoveService
{
    private readonly HistoryManager _historyManager;
    private readonly EditorConfig _configuration;
    private readonly IElementDuplicateService _duplicateService;

    public ElementMoveService(HistoryManager historyManager, EditorConfig configuration, IElementDuplicateService duplicateService)
    {
        _configuration = configuration;
        _historyManager = historyManager ?? throw new ArgumentNullException(nameof(historyManager));
        _duplicateService = duplicateService ?? throw new ArgumentNullException(nameof(duplicateService));
    }

    public ElementMoveOutcome Move(
        Scene scene,
        IReadOnlyList<Element> elements,
        MediaTime deltaStart,
        int deltaZIndex)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(elements);

        if (deltaStart == MediaTime.Zero && deltaZIndex == 0) return ElementMoveOutcome.None;

        Element[] editable = GetMovableElements(scene, elements, deltaStart, deltaZIndex, out _);
        if (editable.Length == 0) return ElementMoveOutcome.None;

        MoveAndCommit(scene, editable, deltaStart, deltaZIndex);
        return ElementMoveOutcome.Moved;
    }

    internal static (MediaTime Start, int Layer) PreviewMove(Scene scene, IReadOnlyList<Element> elements,
        Element element, MediaTime deltaStart, int deltaZIndex)
    {
        if (deltaStart == MediaTime.Zero && deltaZIndex == 0) return (element.Start.Value, element.ZIndex.Value);

        Element[] editable = GetMovableElements(scene, elements, deltaStart, deltaZIndex, out MediaTime? fitted);
        if (editable.Contains(element) && fitted is { } delta)
            return (element.Start.Value + delta, element.ZIndex.Value + deltaZIndex);

        return (element.Start.Value, element.ZIndex.Value);
    }

    public ElementMoveOutcome DuplicateOrMove(
        Scene scene,
        IReadOnlyList<Element> elements,
        MediaTime deltaStart,
        int deltaZIndex)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(elements);

        // Locked sources must not move via the FellBackToMove path, and duplicating
        // them would bypass the lock's editing freeze, so drop them up front.
        Element[] source = FilterUnlocked(scene, elements);
        if (source.Length == 0) return ElementMoveOutcome.None;
        MediaTime minSourceStart = MediaTime.MaxValue;
        int minSourceZIndex = int.MaxValue;
        foreach (Element e in source)
        {
            if (e.Start.Value < minSourceStart) minSourceStart = e.Start.Value;
            if (e.ZIndex.Value < minSourceZIndex) minSourceZIndex = e.ZIndex.Value;
        }

        MediaTime anchorStart = minSourceStart + deltaStart;
        if (anchorStart < MediaTime.Zero) anchorStart = MediaTime.Zero;
        int anchorZIndex = Math.Max(minSourceZIndex + deltaZIndex, 0);

        // Refuse landing the duplicate (or its move fallback) on a locked layer or in a locked group.
        if (AnyDestinationLocked(scene, source, anchorStart - minSourceStart, anchorZIndex - minSourceZIndex))
        {
            return ElementMoveOutcome.None;
        }

        if (_duplicateService.WouldOverlap(source, anchorStart, anchorZIndex))
        {
            return ElementMoveOutcome.DuplicateOverlapsSource;
        }

        if (_duplicateService.DuplicateAtPosition(scene, source, anchorStart, anchorZIndex))
        {
            return ElementMoveOutcome.Duplicated;
        }

        if ((deltaStart == MediaTime.Zero && deltaZIndex == 0) || LandsInLock(scene, source, deltaStart, deltaZIndex))
        {
            return ElementMoveOutcome.None;
        }

        MoveAndCommit(scene, source, deltaStart, deltaZIndex);
        return ElementMoveOutcome.FellBackToMove;
    }

    private void MoveAndCommit(Scene scene, Element[] elements, MediaTime deltaStart, int deltaZIndex)
    {
        GroupBoxKeeper? boxes = GroupBoxKeeper.Capture(scene, elements);
        scene.MoveChildren(deltaZIndex, deltaStart, elements, _configuration.AutoAdjustSceneDuration.Value);
        boxes?.Apply();
        _historyManager.Commit(CommandNames.MoveElement);
    }

    private static Element[] FilterUnlocked(Scene scene, IReadOnlyList<Element> elements)
        => elements.Where(e => !scene.IsElementLocked(e)).ToArray();

    // fitted is how far the elements go once they are fitted in beside what is in the way, or null when they find no place.
    private static Element[] GetMovableElements(
        Scene scene, IReadOnlyList<Element> elements, MediaTime deltaStart, int deltaZIndex, out MediaTime? fitted)
    {
        fitted = null;
        Element[] editable = FilterUnlocked(scene, elements);
        // A locked destination cancels the whole move.
        if (AnyDestinationLocked(scene, editable, deltaStart, deltaZIndex)) return [];

        fitted = scene.ResolveGroupMove(editable, deltaZIndex, deltaStart);
        return fitted is { } delta && AnyDestinationLocked(scene, editable, delta, deltaZIndex) ? [] : editable;
    }

    // Whether the elements, once they are fitted in beside what is in the way, would be in a locked group.
    internal static bool LandsInLock(Scene scene, Element[] elements, MediaTime deltaStart, int deltaZIndex)
        => scene.ResolveGroupMove(elements, deltaZIndex, deltaStart) is { } fitted
           && AnyDestinationLocked(scene, elements, fitted, deltaZIndex);

    private static bool AnyDestinationLocked(Scene scene, IReadOnlyList<Element> elements, MediaTime deltaStart, int deltaZIndex)
    {
        foreach (Element e in elements)
        {
            if (scene.IsPlaceLocked(e, Math.Max(e.ZIndex.Value + deltaZIndex, 0), e.Range.AddStart(deltaStart))) return true;
        }

        return false;
    }
}
