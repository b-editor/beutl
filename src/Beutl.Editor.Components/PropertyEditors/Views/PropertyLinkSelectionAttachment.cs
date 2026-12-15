using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Controls;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// Shows what a click does while a property is picked, at the top of a tab, and ends the picking on Esc. It also ends when
// the tab goes away, and a link to another property on a press beside the rows, except in a tab that only starts pickings:
// a property tab can cover that one.
internal sealed class PropertyLinkSelectionAttachment : IDisposable
{
    private readonly Control _view;
    private readonly RevealHost _promptHost;
    private readonly PropertyLinkSelectionPrompt _prompt = new();
    private readonly bool _hasRows;
    private IPropertyLinkSelection? _selection;
    private IDisposable? _subscription;
    private TopLevel? _topLevel;
    private bool _attached;

    public PropertyLinkSelectionAttachment(Control view, RevealHost promptHost, bool hasRows = true)
    {
        _view = view;
        _promptHost = promptHost;
        _promptHost.Child = _prompt;
        _hasRows = hasRows;
        _view.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel,
            handledEventsToo: true);
        _view.AttachedToVisualTree += OnAttachedToVisualTree;
        _view.DetachedFromVisualTree += OnDetachedFromVisualTree;
    }

    public void SetDataContext(object? dataContext)
    {
        Unsubscribe();
        // Another tab replaces this one's picking rather than retargeting it.
        if (_hasRows)
            _selection?.CancelLinkSelection();
        _selection = (dataContext as IPropertyLinkSelectionHost)?.LinkSelection;
        _promptHost.IsOpen = false;
        if (_attached)
            Subscribe();
    }

    private void Subscribe()
    {
        Unsubscribe();
        if (_selection is { } selection)
        {
            _subscription = selection.IsSelectingLinkTarget.Subscribe(selecting =>
            {
                if (selecting)
                    _prompt.Show(selection);
                _promptHost.IsOpen = selecting;
            });
        }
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

        // A detached view keeps no reference from the service, and picking ends without changes.
        Unsubscribe();
        _promptHost.IsOpen = false;
        if (_hasRows)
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
        // A picker goes on while the person opens sections and scrolls to the next row.
        if (!_hasRows || _selection is not { IsSelectingLinkTarget.Value: true, Picker: null }) return;
        // The rows' overlays take their own presses, and their menus must stay usable to cancel.
        if (e.Source is Visual source
            && source.GetSelfAndVisualAncestors().Any(v => v is PropertyLinkSelectionOverlay or PropertyEditorMenu))
        {
            return;
        }

        _selection.CancelLinkSelection();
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
