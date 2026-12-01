using Beutl.Graphics;
using Beutl.Graphics.Transitions;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal sealed class ElementAttributeService : IElementAttributeService
{
    private readonly HistoryManager _historyManager;

    public ElementAttributeService(HistoryManager historyManager)
    {
        _historyManager = historyManager ?? throw new ArgumentNullException(nameof(historyManager));
    }

    public void SetTrackMatte(Element element, MatteSourceKind sourceKind, int? sourceZIndex, MatteMode mode)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (!ElementEditability.IsEditable(element)) return;
        if (element.MatteSourceKind.Value == sourceKind && element.MatteSourceZIndex.Value == sourceZIndex
            && element.MatteMode.Value == mode) return;

        element.MatteSourceKind.Value = sourceKind;
        element.MatteSourceZIndex.Value = sourceZIndex;
        element.MatteMode.Value = mode;
        _historyManager.Commit(CommandNames.ChangeTrackMatte);
    }

    public void SetVisibleInOutput(Element element, bool isVisible)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (!ElementEditability.IsEditable(element)) return;
        if (element.IsVisibleInOutput.Value == isVisible) return;

        element.IsVisibleInOutput.Value = isVisible;
        _historyManager.Commit(CommandNames.ChangeOutputVisibility);
    }

    public void SetEnabled(Element element, bool isEnabled)
    {
        ArgumentNullException.ThrowIfNull(element);
        // Same backstop as SetAccentColor: the timeline menu already refuses this on a read-only clip.
        if (IsReadOnly(element)) return;
        if (element.IsEnabled.Value == isEnabled) return;

        element.IsEnabled.Value = isEnabled;
        _historyManager.Commit(CommandNames.ChangeElementEnabled);
    }

    public void SetAccentColor(Element element, Color color)
    {
        ArgumentNullException.ThrowIfNull(element);
        // Backstop for a locked clip whose color edit slips past a UI guard (e.g. a color picker
        // confirmed after the clip was locked). Layer-lock is enforced by the caller's IsEditable,
        // which has the scene the element alone lacks.
        if (IsReadOnly(element)) return;
        if (element.AccentColor.Value == color) return;

        element.AccentColor.Value = color;
        _historyManager.Commit(CommandNames.ChangeElementColor);
    }

    public void SetLocked(Element element, bool isLocked)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (element.IsLocked.Value == isLocked) return;
        // Locking a clip whose file recovery keeps would not be saved, and it would block repairing or
        // deleting the clip until it is unlocked again. Unlocking one stays allowed.
        if (isLocked && element.IsRecoveryProtected) return;

        element.IsLocked.Value = isLocked;
        _historyManager.Commit(CommandNames.ChangeElementLocked);
    }

    public void SetName(Element element, string name)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(name);
        // Same backstop as SetAccentColor; the caller enforces the layer lock.
        if (IsReadOnly(element)) return;
        if (element.Name.Value == name) return;

        element.Name.Value = name;
        _historyManager.Commit(CommandNames.RenameElement);
    }

    public void ApplyTransition(Element element, ElementEdge edge, Type transitionType)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (!ElementTransitionEdits.IsTransitionType(transitionType))
        {
            throw new ArgumentException($"'{transitionType}' is not a transition type that can be created.", nameof(transitionType));
        }

        // Same backstop as SetAccentColor; the caller enforces the layer lock.
        if (IsReadOnly(element)) return;

        // A locked element across this edge that decides how the boundary blends keeps doing so, so
        // changing this side alone would show no difference.
        if (ElementTransitionEdits.IsDecidedAcrossLock(element, edge)) return;

        Element? partner = ElementTransitionEdits.FindEditablePartner(element, edge);
        ClipTransition? own = ElementTransitionEdits.GetTransition(element, edge);
        ClipTransition? across = partner == null ? null : ElementTransitionEdits.GetTransition(partner, Opposite(edge));
        if (own != null || across != null)
        {
            // An existing boundary keeps its timing and changes how it blends on both sides at once, so
            // the side that decides never disagrees with the other.
            bool changed = false;
            if (own != null && own.GetType() != transitionType)
            {
                changed |= ElementTransitionEdits.SetTransition(
                    element, edge, ElementTransitionEdits.ChangeType(own, transitionType));
            }

            if (across != null && across.GetType() != transitionType)
            {
                changed |= ElementTransitionEdits.SetTransition(
                    partner!, Opposite(edge), ElementTransitionEdits.ChangeType(across, transitionType));
            }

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
            ElementTransitionEdits.SetTransition(
                element, edge, ElementTransitionEdits.CreateTransition(transitionType, half));
            ElementTransitionEdits.SetTransition(
                partner, Opposite(edge), ElementTransitionEdits.CreateTransition(transitionType, half));
        }
        else
        {
            ElementTransitionEdits.SetTransition(
                element, edge, ElementTransitionEdits.CreateTransition(transitionType, ClipTransition.DefaultDuration));
        }

        _historyManager.Commit(CommandNames.AddTransition);
    }

    public void RemoveTransition(Element element, ElementEdge edge)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (IsReadOnly(element)) return;
        // Removing only this side would leave the locked element's side blending the boundary.
        if (ElementTransitionEdits.HasLockedSideAcross(element, edge)) return;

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
        if (IsReadOnly(element)) return;
        if (ElementTransitionEdits.GetTransition(element, edge) is not { } transition) return;
        if (duration < MediaTime.Zero) duration = MediaTime.Zero;
        if (transition.Duration.Value == duration) return;

        transition.Duration.Value = duration;
        _historyManager.Commit(CommandNames.ChangeTransitionDuration);
    }

    // The clip's own lock, or recovery keeping its file (saving would not write the edit).
    private static bool IsReadOnly(Element element) => element.IsLocked.Value || element.IsRecoveryProtected;

    private static ElementEdge Opposite(ElementEdge edge) => edge == ElementEdge.Start ? ElementEdge.End : ElementEdge.Start;
}
