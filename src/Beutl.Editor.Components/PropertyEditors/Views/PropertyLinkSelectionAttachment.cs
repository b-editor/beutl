using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// Shows the picking prompt at the top of a tab and ends picking on Esc, on a press outside the rows when no picker is
// on, or when the tab goes away unless the tab keeps picking while it is away.
internal sealed class PropertyLinkSelectionAttachment : IDisposable
{
    private readonly Control _view;
    private readonly PropertyLinkSelectionPrompt _prompt;
    private readonly bool _keepsSelection;
    private IPropertyLinkSelection? _selection;
    private IDisposable? _subscription;
    private TopLevel? _topLevel;
    private bool _attached;

    public PropertyLinkSelectionAttachment(Control view, PropertyLinkSelectionPrompt prompt, bool keepsSelection = false)
    {
        _view = view;
        _prompt = prompt;
        _keepsSelection = keepsSelection;
        _prompt.IsOpen = false;
        _view.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel,
            handledEventsToo: true);
        _view.AttachedToVisualTree += OnAttachedToVisualTree;
        _view.DetachedFromVisualTree += OnDetachedFromVisualTree;
    }

    public void SetDataContext(object? dataContext)
    {
        Unsubscribe();
        // A property tab replaces this one's picking rather than retargeting it.
        if (!_keepsSelection)
            _selection?.CancelLinkSelection();
        _selection = (dataContext as IPropertyLinkSelectionHost)?.LinkSelection;
        _prompt.ClosePrompt();
        if (_attached)
            Subscribe();
    }

    private void Subscribe()
    {
        Unsubscribe();
        if (_selection is { } selection)
            _subscription = selection.IsSelectingLinkTarget.Subscribe(selecting =>
            {
                if (selecting)
                    _prompt.ShowFor(selection);
                else
                    _prompt.ClosePrompt();
            });
    }

    private void Unsubscribe()
    {
        _subscription?.Dispose();
        _subscription = null;
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _attached = true;
        _topLevel = TopLevel.GetTopLevel(_view);
        _topLevel?.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel,
            handledEventsToo: true);
        // A tab that is shown again follows the service again, from its current state.
        Subscribe();
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        if (_topLevel is not null)
        {
            _topLevel.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
            _topLevel = null;
        }

        // A detached view stops following the service, and picking ends without changes unless this tab keeps it.
        Unsubscribe();
        _prompt.ClosePrompt();
        if (!_keepsSelection)
            _selection?.CancelLinkSelection();
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _selection is not { IsSelectingLinkTarget.Value: true }) return;

        _selection.FinishLinkSelection();
        e.Handled = true;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_selection is not { IsSelectingLinkTarget.Value: true } selection) return;
        if (_keepsSelection || selection.Picker is not null) return;
        // The rows' overlays take their own presses, and their menus must stay usable to cancel.
        if (e.Source is Visual source
            && source.GetSelfAndVisualAncestors().Any(v => v is PropertyLinkSelectionOverlay or PropertyEditorMenu))
        {
            return;
        }

        selection.CancelLinkSelection();
    }

    public void Dispose()
    {
        _attached = false;
        _view.RemoveHandler(InputElement.PointerPressedEvent, OnPointerPressed);
        _view.AttachedToVisualTree -= OnAttachedToVisualTree;
        _view.DetachedFromVisualTree -= OnDetachedFromVisualTree;
        if (_topLevel is not null)
        {
            _topLevel.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
            _topLevel = null;
        }

        Unsubscribe();
        _selection = null;
    }
}
