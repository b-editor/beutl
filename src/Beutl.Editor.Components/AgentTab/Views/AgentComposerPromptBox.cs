using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Beutl.Controls;

namespace Beutl.Editor.Components.AgentTab.Views;

// The agent composer's prompt box. It edits raw Markdown like any TextBox; its template swaps in
// AgentComposerTextPresenter, which shows that Markdown formatted, and the decoration layer behind it.
// This class tells the presenter when the prompt is being edited, holds the formatting still while the
// mouse selects, handles clicks on check boxes and tables, continues lists on Enter, indents list
// items on Tab and Shift+Tab, and writes a placeholder that it offers on Tab.
internal sealed class AgentComposerPromptBox : TextBox
{
    public static readonly StyledProperty<bool> IsEditingProperty = AvaloniaProperty.Register<
        AgentComposerPromptBox,
        bool
    >(nameof(IsEditing));

    public static readonly StyledProperty<bool> OffersPlaceholderProperty = AvaloniaProperty.Register<
        AgentComposerPromptBox,
        bool
    >(nameof(OffersPlaceholder));

    private AgentComposerTextPresenter? _presenter;
    private Control? _placeholder;
    private PopupFlyoutBase? _openFlyout;
    private ContextMenu? _openMenu;

    // Whether the syntax at the caret shows: while the prompt has focus, or its context menu is open.
    public bool IsEditing
    {
        get => GetValue(IsEditingProperty);
        private set => SetValue(IsEditingProperty, value);
    }

    // Whether the placeholder is a message that Tab writes into the empty prompt, as a key cap beside it says.
    public bool OffersPlaceholder
    {
        get => GetValue(OffersPlaceholderProperty);
        set => SetValue(OffersPlaceholderProperty, value);
    }

    internal AgentComposerTextPresenter? MarkdownPresenter => _presenter;

    // Whether Tab and Shift+Tab indent a list item here, so the tab leaves Shift+Tab to the prompt instead
    // of cycling the permission mode.
    internal bool TakesTabForList =>
        Text is { Length: > 0 } text
        && !IsComposing
        && AgentComposerListIndent.AppliesTo(CurrentDocument(text), SelectionStart, SelectionEnd);

    internal bool IsComposing => !string.IsNullOrEmpty(_presenter?.PreeditText);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _presenter = e.NameScope.Find<AgentComposerTextPresenter>("PART_TextPresenter");
        _placeholder = e.NameScope.Find<Control>("PART_PlaceholderHost");
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PlaceholderTextProperty && _placeholder is { IsEffectivelyVisible: true } placeholder)
            UiMotion.FadeIn(placeholder, UiMotion.Normal);
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        // A click that focuses the prompt places the caret against what is shown now; the syntax
        // around the caret shows once the button is released.
        if (e.NavigationMethod == NavigationMethod.Pointer)
            _presenter?.HoldReveal();

        base.OnGotFocus(e);
        StopWatchingMenus();
        IsEditing = true;
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        _presenter?.ReleaseReveal();

        // Like TextBox keeps the selection while its context menu is open, keep the syntax as it is.
        if (ContextFlyout is PopupFlyoutBase { IsOpen: true } flyout)
        {
            WatchMenu(flyout, null);
        }
        else if (ContextMenu is { IsOpen: true } menu)
        {
            WatchMenu(null, menu);
        }
        else
        {
            IsEditing = false;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (
            _presenter is { } presenter
            && !IsReadOnly
            && e.ClickCount == 1
            && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            && e.KeyModifiers == KeyModifiers.None
            && presenter.TryHitWidget(e.GetPosition(presenter), out AgentComposerMarker? marker, out int position)
            && marker is not null
        )
        {
            e.Handled = true;
            Focus(NavigationMethod.Pointer);
            presenter.ReleaseReveal();
            if (marker.Kind == AgentComposerMarkerKind.Task)
                ToggleTask(marker);
            else
                MoveCaret(position);
            return;
        }

        // Only a left button drags a selection; another button must not leave the syntax held.
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            _presenter?.HoldReveal();
        else
            _presenter?.ReleaseReveal();

        base.OnPointerPressed(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _presenter?.ReleaseReveal();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _presenter?.ReleaseReveal();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        _presenter?.ReleaseReveal();

        // The composer has already taken the Enter that sends, so an Enter that gets here breaks the line.
        if (e.Key == Key.Enter && (e.KeyModifiers & ~KeyModifiers.Shift) == KeyModifiers.None && TryEnterInList(e))
            return;

        if (
            e.Key == Key.Tab
            && (e.KeyModifiers & ~KeyModifiers.Shift) == KeyModifiers.None
            && TryIndentList(outdent: e.KeyModifiers == KeyModifiers.Shift)
        )
        {
            e.Handled = true;
            return;
        }

        if (e is { Key: Key.Tab, KeyModifiers: KeyModifiers.None } && TryTakePlaceholder())
        {
            e.Handled = true;
            return;
        }

        // Hidden syntax is drawn as one object, so the caret steps over it whole. Avalonia's TextBox deletes
        // text by segmentation on Backspace, which would take one character of the syntax and leave the
        // rest, so the composer takes the key here.
        if (
            e.Key == Key.Back
            && (e.KeyModifiers & ~KeyModifiers.Shift) == KeyModifiers.None
            && TryBackspaceHiddenSyntax()
        )
        {
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    // Writes the placeholder that is offered as one edit, to be changed or sent.
    private bool TryTakePlaceholder()
    {
        if (
            !OffersPlaceholder
            || IsReadOnly
            || !string.IsNullOrEmpty(Text)
            || IsComposing
            || string.IsNullOrEmpty(PlaceholderText)
        )
            return false;

        SelectedText = PlaceholderText;
        return true;
    }

    // Removes the hidden syntax that ends at the caret as one edit, so the bullet, number or box it draws
    // does not lose only part of itself.
    private bool TryBackspaceHiddenSyntax()
    {
        if (IsReadOnly || SelectionStart != SelectionEnd || IsComposing || _presenter is not { } presenter)
            return false;

        int caret = CaretIndex;
        if (caret <= 0)
            return false;

        int start = presenter.HiddenSyntaxStartBefore(caret);
        if (start < 0 || start >= caret)
            return false;

        SelectionStart = start;
        SelectionEnd = caret;
        SelectedText = string.Empty;
        CaretIndex = start;
        return true;
    }

    // Enter in a list item or a quote continues it. The line break is TextBox's own, so it undoes as any line
    // break does, and the next item's marker is typed after it.
    private bool TryEnterInList(KeyEventArgs e)
    {
        if (
            IsReadOnly
            || !AcceptsReturn
            || SelectionStart != SelectionEnd
            || Text is not { Length: > 0 } text
            || IsComposing
        )
            return false;

        switch (AgentComposerListEnter.For(CurrentDocument(text), CaretIndex))
        {
            case AgentComposerListEnter.Continue next:
                base.OnKeyDown(e);
                if ((Text?.Length ?? 0) > text.Length)
                    SelectedText = next.Prefix;
                return true;
            case AgentComposerListEnter.Replace replace:
                SelectionStart = replace.Start;
                SelectionEnd = replace.End;
                SelectedText = replace.Text;
                if (replace.BreaksLine)
                    base.OnKeyDown(e);
                e.Handled = true;
                return true;
            default:
                return false;
        }
    }

    // Tab nests the list item at the caret, and Shift+Tab moves it out, as one edit that keeps the
    // selection on the same text. In a list item the key is taken even when the item cannot move.
    private bool TryIndentList(bool outdent)
    {
        if (
            IsReadOnly
            || Text is not { Length: > 0 } text
            || IsComposing
            || AgentComposerListIndent.For(CurrentDocument(text), SelectionStart, SelectionEnd, outdent)
                is not { } indent
        )
        {
            return false;
        }

        if (indent.Changes)
        {
            SelectionStart = indent.Start;
            SelectionEnd = indent.End;
            SelectedText = indent.Text;

            // SelectionEnd is the end the caret is at; setting the caret collapses the selection, so the
            // selection's other end is put back after it.
            CaretIndex = indent.SelectionEnd;
            SelectionStart = indent.SelectionStart;
            SelectionEnd = indent.SelectionEnd;
        }

        return true;
    }

    // The parsed prompt: the one the presenter shows when it is current.
    private AgentComposerMarkdownDocument CurrentDocument(string text) =>
        _presenter?.Display?.Document is { } shown && shown.Text == text
            ? shown
            : AgentComposerMarkdownDocument.Parse(text);

    // Checks or clears a task as one undoable edit of its box character.
    private void ToggleTask(AgentComposerMarker marker)
    {
        if (Text is not { } text || marker.Start + 1 >= text.Length)
            return;

        int caret = CaretIndex;
        int selectionStart = SelectionStart;
        int selectionEnd = SelectionEnd;
        SelectionStart = marker.Start + 1;
        SelectionEnd = marker.Start + 2;
        SelectedText = marker.IsChecked ? " " : "x";
        // Setting the caret collapses the selection, so the selection is put back after it.
        CaretIndex = caret;
        SelectionStart = selectionStart;
        SelectionEnd = selectionEnd;
    }

    private void MoveCaret(int position)
    {
        int clamped = Math.Clamp(position, 0, Text?.Length ?? 0);
        SelectionStart = clamped;
        SelectionEnd = clamped;
        CaretIndex = clamped;
    }

    private void WatchMenu(PopupFlyoutBase? flyout, ContextMenu? menu)
    {
        StopWatchingMenus();
        _openFlyout = flyout;
        _openMenu = menu;
        if (flyout is not null)
            flyout.Closed += OnMenuClosed;
        if (menu is not null)
            menu.Closed += OnMenuClosed;
    }

    private void StopWatchingMenus()
    {
        if (_openFlyout is not null)
            _openFlyout.Closed -= OnMenuClosed;
        if (_openMenu is not null)
            _openMenu.Closed -= OnMenuClosed;
        _openFlyout = null;
        _openMenu = null;
    }

    private void OnMenuClosed(object? sender, EventArgs e)
    {
        StopWatchingMenus();
        IsEditing = IsFocused;
    }
}
