using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.Services;

// Lets the keys to the next and the previous keyframe go by the keyframes of one field alone: the field whose number is
// being typed, or else the one the pointer is on, whose keyframes the time line above the fields shows.
internal sealed class FieldKeyFrameNavigation(IEditorContext editor, Action<PropertyEditorViewModel, bool> visit)
    : IDisposable
{
    public const string NextCommandId = "editor.nextKeyFrame";
    public const string PreviousCommandId = "editor.previousKeyFrame";

    private static readonly ConditionalWeakTable<Control, Field> s_fields = [];

    // Several while one field is in another.
    private readonly List<Field> _pointed = [];
    private Window? _window;

    // The innermost pointed field that has keyframes to go to.
    public PropertyEditorViewModel? FindPointed()
    {
        Field? found = null;
        foreach (Field pointed in _pointed)
        {
            if (pointed.Animated is not null && pointed.Control.IsEffectivelyVisible
                && (found is null || !pointed.Control.IsVisualAncestorOf(found.Control)))
            {
                found = pointed;
            }
        }

        return found?.Animated;
    }

    // Follows the pointer over control, whose property is that of menu, and the keys typed into its numbers. A control
    // that is given another menu goes by that one from then on.
    public static void Follow(PropertyEditorMenu menu, Control control)
    {
        if (s_fields.TryGetValue(control, out Field? field)) field.Menu = menu;
        else s_fields.Add(control, new Field(menu, control));
    }

    public KeyGesture? GetGesture(bool forward)
        => GetCommandGestureExtension.GetKeyGesture(editor.Extension.GetType(), forward ? NextCommandId : PreviousCommandId);

    public void Visit(PropertyEditorViewModel model, bool forward)
    {
        if (editor.IsEnabled.Value) visit(model, forward);
    }

    public void Dispose()
    {
        _pointed.Clear();
        Listen(null);
    }

    private void OnNumberKeyDown(Field field, KeyEventArgs e)
    {
        // A key without these types a character or moves the caret.
        if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == 0
            || e.Source is not TextBox box
            || !ReferenceEquals(box.FindAncestorOfType<PropertyEditor>(), field.Control)
            || field.Animated is not { } model
            || FindDirection(e) is not { } forward
            || box.GetVisualDescendants().OfType<TextPresenter>().Any(presenter => presenter.PreeditText is { Length: > 0 })
            || TopLevel.GetTopLevel(box)?.FocusManager is not { } focus)
        {
            return;
        }

        e.Handled = true;
        // Every editor confirms what was typed when its box loses the focus, so it stays with the keyframe it was typed at.
        focus.Focus(null);
        try
        {
            Visit(model, forward);
        }
        finally
        {
            // The value there is selected as after a click, for the next one to be typed.
            if (box.IsAttachedToVisualTree() && box.Focus(NavigationMethod.Unspecified)) box.SelectAll();
        }
    }

    // Enter ends the edit of a field and leaves nothing with the focus, so that a key after it reaches the window alone,
    // which would move the focus with an arrow key.
    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not Window window
            || !ReferenceEquals(e.Source, window)
            || window.FocusManager?.GetFocusedElement() is not null
            || FindDirection(e) is not { } forward
            || FindPointed() is not { } model)
        {
            return;
        }

        e.Handled = true;
        Visit(model, forward);
    }

    // True for the key to the next keyframe, false for that to the previous one.
    private bool? FindDirection(KeyEventArgs e)
    {
        if (!editor.IsEnabled.Value || AppHelper.GetContextCommandManager?.Invoke() is not { } commands) return null;

        foreach (ContextCommandEntry entry in commands.GetDefinitions(editor.Extension.GetType()))
        {
            if (entry.Definition.Id is NextCommandId or PreviousCommandId && ContextCommandManager.Matches(entry, e))
                return entry.Definition.Id == NextCommandId;
        }

        return null;
    }

    private void Enter(Field field)
    {
        _pointed.Add(field);
        Listen(AppHelper.FindWindow(field.Control));
    }

    private void Leave(Field field)
    {
        _pointed.Remove(field);
        if (_pointed.Count == 0) Listen(null);
    }

    private void Listen(Window? window)
    {
        if (ReferenceEquals(_window, window)) return;

        _window?.RemoveHandler(InputElement.KeyDownEvent, OnWindowKeyDown);
        _window = window;
        _window?.AddHandler(InputElement.KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
    }

    private sealed class Field
    {
        private FieldKeyFrameNavigation? _entered;

        public Field(PropertyEditorMenu menu, Control control)
        {
            Menu = menu;
            Control = control;
            control.GetObservable(InputElement.IsPointerOverProperty).Skip(1).Subscribe(isOver =>
            {
                Leave();
                if (!isOver) return;

                _entered = Navigation;
                _entered?.Enter(this);
            });
            control.DetachedFromVisualTree += (_, _) => Leave();
            // Before the text box, which selects text with the same keys.
            if (control is PropertyEditor { EditsNumbers: true })
            {
                control.AddHandler(InputElement.KeyDownEvent, (_, e) => Navigation?.OnNumberKeyDown(this, e),
                    RoutingStrategies.Tunnel);
            }
        }

        public PropertyEditorMenu Menu { get; set; }

        public Control Control { get; }

        public PropertyEditorViewModel? Animated
            => Menu.DataContext is PropertyEditorViewModel { HasKeyFramesToVisit: true } model ? model : null;

        private FieldKeyFrameNavigation? Navigation
            => Menu.DataContext is PropertyEditorViewModel { IsDisposed: false } model
                ? model.GetService<FieldKeyFrameNavigation>()
                : null;

        private void Leave()
        {
            _entered?.Leave(this);
            _entered = null;
        }
    }
}
