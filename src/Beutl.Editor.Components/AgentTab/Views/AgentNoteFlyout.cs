using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;

namespace Beutl.Editor.Components.AgentTab.Views;

// Asks at a mark on the preview or on the timeline what should change there. What was typed is kept when the user goes on
// elsewhere. Escape drops it, and so does closing without a word on a new mark.
internal sealed class AgentNoteFlyout : Flyout
{
    private readonly AgentNoteEditor _editor;
    private readonly string? _text;
    private readonly bool _isNew;
    private readonly Action<string?> _keep;
    private readonly Action _remove;
    private bool _isDone;

    private AgentNoteFlyout(AgentReviewNote note, int number, bool isNew, Action<string?> keep, Action remove)
    {
        (_text, _isNew, _keep, _remove) = (note.Text, isNew, keep, remove);
        _editor = new AgentNoteEditor(number, AgentReviewNoteItem.DetailOf(note), note.Text, isNew);
        _editor.KeepButton.Click += (_, _) => Finish(Keep);
        _editor.RemoveButton.Click += (_, _) => Finish(_remove);
        _editor.NoteBox.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        Content = _editor;
        Opened += (_, _) => Dispatcher.UIThread.Post(() => _editor.NoteBox.Focus(), DispatcherPriority.Input);
        Closed += (_, _) => OnClosed();
    }

    // The text of a new note or the new text of one goes to keep. remove takes away the mark of a new one, or the note.
    public static AgentNoteFlyout Show(
        Control anchor,
        Rect placement,
        AgentReviewNote note,
        int number,
        bool isNew,
        Action<string?> keep,
        Action remove
    )
    {
        var flyout = new AgentNoteFlyout(note, number, isNew, keep, remove)
        {
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            // The press that closes it already does what it is on, such as making the next mark or going on with playback.
            OverlayDismissEventPassThrough = true,
        };
        flyout.Popup.PlacementRect = placement;
        flyout.ShowAt(anchor);
        return flyout;
    }

    internal AgentNoteEditor Editor => _editor;

    // The default padding is twice the gaps of the small editor, which leaves it lost in its frame.
    protected override Control CreatePresenter()
    {
        Control presenter = base.CreatePresenter();
        if (presenter is FlyoutPresenter flyoutPresenter)
            flyoutPresenter.Padding = new Thickness(12);
        return presenter;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (AgentTabView.IsComposing(e))
            return;
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Finish(_isNew ? _remove : null);
        }
        else if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            e.Handled = true;
            Finish(Keep);
        }
    }

    private void Keep() => _keep(string.IsNullOrWhiteSpace(_editor.Text) ? null : _editor.Text.Trim());

    private void Finish(Action? action)
    {
        if (_isDone)
            return;
        _isDone = true;
        Hide();
        action?.Invoke();
    }

    private void OnClosed()
    {
        if (_isDone)
            return;
        _isDone = true;
        if (_isNew && string.IsNullOrWhiteSpace(_editor.Text))
            _remove();
        else if (_isNew || _editor.Text != _text)
            Keep();
    }
}
