using Beutl.Graphics;
using Beutl.Graphics.Transitions;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;

namespace Beutl.Editor.Services;

internal sealed class ElementAttributeService : IElementAttributeService
{
    private readonly HistoryManager _historyManager;
    private readonly LibraryService? _libraryService;

    public ElementAttributeService(HistoryManager historyManager)
        : this(historyManager, null) { }

    public ElementAttributeService(HistoryManager historyManager, LibraryService? libraryService)
    {
        _historyManager = historyManager ?? throw new ArgumentNullException(nameof(historyManager));
        _libraryService = libraryService;
    }

    public void SetTrackMatte(Element element, MatteSourceKind sourceKind, int? sourceZIndex, MatteMode mode)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (!ElementEditability.IsEditable(element))
            return;
        if (
            element.MatteSourceKind.Value == sourceKind
            && element.MatteSourceZIndex.Value == sourceZIndex
            && element.MatteMode.Value == mode
        )
            return;

        element.MatteSourceKind.Value = sourceKind;
        element.MatteSourceZIndex.Value = sourceZIndex;
        element.MatteMode.Value = mode;
        _historyManager.Commit(CommandNames.ChangeTrackMatte);
    }

    public void SetVisibleInOutput(Element element, bool isVisible)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (!ElementEditability.IsEditable(element))
            return;
        if (element.IsVisibleInOutput.Value == isVisible)
            return;

        element.IsVisibleInOutput.Value = isVisible;
        _historyManager.Commit(CommandNames.ChangeOutputVisibility);
    }

    public void SetEnabled(Element element, bool isEnabled)
    {
        ArgumentNullException.ThrowIfNull(element);
        // Same backstop as SetAccentColor: the timeline menu already refuses this on a read-only clip.
        if (IsReadOnly(element))
            return;
        if (element.IsEnabled.Value == isEnabled)
            return;

        element.IsEnabled.Value = isEnabled;
        _historyManager.Commit(CommandNames.ChangeElementEnabled);
    }

    public void SetAccentColor(Element element, Color color)
    {
        ArgumentNullException.ThrowIfNull(element);
        // Backstop for a locked clip whose color edit slips past a UI guard (e.g. a color picker
        // confirmed after the clip was locked). Layer-lock is enforced by the caller's IsEditable,
        // which has the scene the element alone lacks.
        if (IsReadOnly(element))
            return;
        if (element.AccentColor.Value == color)
            return;

        element.AccentColor.Value = color;
        _historyManager.Commit(CommandNames.ChangeElementColor);
    }

    public void SetLocked(Element element, bool isLocked)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (element.IsLocked.Value == isLocked)
            return;
        // Locking a clip whose file recovery keeps would not be saved, and it would block repairing or
        // deleting the clip until it is unlocked again. Unlocking one stays allowed.
        if (isLocked && element.IsRecoveryProtected)
            return;

        element.IsLocked.Value = isLocked;
        _historyManager.Commit(CommandNames.ChangeElementLocked);
    }

    public void SetName(Element element, string name)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(name);
        // Same backstop as SetAccentColor; the caller enforces the layer lock.
        if (IsReadOnly(element))
            return;
        if (element.Name.Value == name)
            return;

        element.Name.Value = name;
        _historyManager.Commit(CommandNames.RenameElement);
    }

    public void ApplyTransition(Element element, ElementEdge edge, Type transitionType) =>
        ApplyTransition(element, edge, transitionType, null);

    public void ApplyTransition(Element element, ElementEdge edge, Type transitionType, string? libraryItemId)
    {
        ArgumentNullException.ThrowIfNull(element);
        SingleTypeLibraryItem? configuredItem = ElementTransitionEdits.ResolveConfiguredItem(
            _libraryService,
            libraryItemId
        );
        if (!ElementTransitionEdits.IsTransitionType(transitionType, configuredItem))
        {
            throw new ArgumentException(
                $"'{transitionType}' is not a transition type that can be created.",
                nameof(transitionType)
            );
        }

        // Same backstop as SetAccentColor; the caller enforces the layer lock.
        if (IsReadOnly(element))
            return;

        // A locked element across this edge that decides how the boundary blends keeps doing so, so
        // changing this side alone would show no difference.
        if (ElementTransitionEdits.IsDecidedAcrossLock(element, edge))
            return;

        Element? partner = ElementTransitionEdits.FindEditablePartner(element, edge);
        ClipTransition? own = ElementTransitionEdits.GetTransition(element, edge);
        ClipTransition? across = partner == null ? null : ElementTransitionEdits.GetTransition(partner, Opposite(edge));
        bool isConfigured = ElementTransitionEdits.IsConfiguredTransitionType(transitionType, configuredItem);
        if (own != null || across != null)
        {
            // An existing boundary keeps its timing and changes how it blends on both sides at once, so
            // the side that decides never disagrees with the other.
            ClipTransition? replacementOwn =
                own != null && (isConfigured || own.GetType() != transitionType)
                    ? ElementTransitionEdits.ChangeType(own, transitionType, configuredItem)
                    : null;
            ClipTransition? replacementAcross =
                across != null && (isConfigured || across.GetType() != transitionType)
                    ? ElementTransitionEdits.ChangeType(across, transitionType, configuredItem)
                    : null;
            bool changed = false;
            if (replacementOwn != null)
                changed |= ElementTransitionEdits.SetTransition(element, edge, replacementOwn);
            if (replacementAcross != null)
                changed |= ElementTransitionEdits.SetTransition(partner!, Opposite(edge), replacementAcross);

            if (changed)
            {
                _historyManager.Commit(CommandNames.ChangeTransition);
            }

            return;
        }

        // A new boundary is centred on the cut, half on each element; a lone edge takes it all.
        if (partner != null)
        {
            MediaTime half = new MediaTime(ClipTransition.DefaultDuration.Flicks / 2);
            ClipTransition first = ElementTransitionEdits.CreateTransition(transitionType, half, configuredItem);
            ClipTransition second = ElementTransitionEdits.CreateTransition(transitionType, half, configuredItem);
            ElementTransitionEdits.SetTransition(element, edge, first);
            ElementTransitionEdits.SetTransition(partner, Opposite(edge), second);
        }
        else
        {
            ClipTransition transition = ElementTransitionEdits.CreateTransition(
                transitionType,
                ClipTransition.DefaultDuration,
                configuredItem
            );
            ElementTransitionEdits.SetTransition(element, edge, transition);
        }

        _historyManager.Commit(CommandNames.AddTransition);
    }

    public void RemoveTransition(Element element, ElementEdge edge)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (IsReadOnly(element))
            return;
        // Removing only this side would leave the locked element's side blending the boundary.
        if (ElementTransitionEdits.HasLockedSideAcross(element, edge))
            return;

        bool changed = ElementTransitionEdits.SetTransition(element, edge, null);
        if (ElementTransitionEdits.FindEditablePartner(element, edge) is { } partner)
        {
            changed |= ElementTransitionEdits.SetTransition(partner, Opposite(edge), null);
        }

        if (changed)
        {
            _historyManager.Commit(CommandNames.RemoveTransition);
        }
    }

    public void SetTransitionDuration(Element element, ElementEdge edge, MediaTime duration)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (IsReadOnly(element))
            return;
        if (ElementTransitionEdits.GetTransition(element, edge) is not { } transition)
            return;
        if (duration < MediaTime.Zero)
            duration = MediaTime.Zero;
        if (transition.Duration.Value == duration)
            return;

        transition.Duration.Value = duration;
        _historyManager.Commit(CommandNames.ChangeTransitionDuration);
    }

    // The clip's own lock, or recovery keeping its file (saving would not write the edit).
    private static bool IsReadOnly(Element element) => element.IsLocked.Value || element.IsRecoveryProtected;

    private static ElementEdge Opposite(ElementEdge edge) =>
        edge == ElementEdge.Start ? ElementEdge.End : ElementEdge.Start;
}
