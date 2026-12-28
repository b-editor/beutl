using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;

namespace Beutl.Views;

// Takes the keys, the input method and the clipboard for a text that is edited in the preview, where the picture shows what is typed.
// It is not seen itself.
internal sealed class PreviewTextInput : TextBox
{
    private TextPresenter? _presenter;
    private bool _isShowing;
    private int _events;
    private bool _isSelectionChanged;

    public PreviewTextInput()
    {
        AcceptsReturn = true;
        NewLine = "\n";
        ClearSelectionOnLostFocus = false;
        IsUndoEnabled = false;
        IsHitTestVisible = false;
        IsTabStop = false;
        Opacity = 0;
        MinWidth = 0;
        MinHeight = 0;
        Template = new FuncControlTemplate<PreviewTextInput>((_, scope) => new TextPresenter
        {
            Name = "PART_TextPresenter",
            [!TextPresenter.TextProperty] = new TemplateBinding(TextProperty) { Mode = BindingMode.TwoWay },
            [!TextPresenter.CaretIndexProperty] = new TemplateBinding(CaretIndexProperty) { Mode = BindingMode.TwoWay },
            [!TextPresenter.SelectionStartProperty] = new TemplateBinding(SelectionStartProperty) { Mode = BindingMode.TwoWay },
            [!TextPresenter.SelectionEndProperty] = new TemplateBinding(SelectionEndProperty) { Mode = BindingMode.TwoWay },
        }.RegisterInNameScope(scope));
    }

    // Some of the text was replaced: where, how much of it, and what is there now.
    public event Action<int, int, string>? Edited;

    // The end of the selection that stays, and the one with the caret.
    public event Action<int, int>? Selected;

    // What the input method shows until its text is decided, with the caret in it.
    public event Action<string?, int?>? Composed;

    // Takes the keys that the text box would use in its own way. It gets none while the input method has them.
    public Func<KeyEventArgs, bool>? KeyHandler { get; set; }

    // The place of the caret in this control, which the window of the input method is put below.
    public Rect CaretBounds => _presenter?.CursorRectangle ?? default;

    // Gives it the text and the selection, without reporting them.
    public void Show(string text, int anchor, int caret)
    {
        if (_events > 0) return;

        _isShowing = true;
        try
        {
            Text = text;
            CaretIndex = caret;
            SelectionStart = anchor;
            SelectionEnd = caret;
        }
        finally
        {
            _isShowing = false;
        }
    }

    protected override void OnApplyTemplate(Avalonia.Controls.Primitives.TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _presenter = e.NameScope.Find<TextPresenter>("PART_TextPresenter");
        _presenter?.PropertyChanged += OnPresenterPropertyChanged;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_presenter?.PreeditText is not { Length: > 0 } && KeyHandler?.Invoke(e) == true)
        {
            e.Handled = true;
            return;
        }

        Report(() => base.OnKeyDown(e));
    }

    protected override void OnTextInput(TextInputEventArgs e) => Report(() => base.OnTextInput(e));

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        // The selection is still that of the text before.
        if (change.Property == TextProperty && !_isShowing)
            ReportEdit(change.GetOldValue<string?>() ?? string.Empty, change.GetNewValue<string?>() ?? string.Empty);

        base.OnPropertyChanged(change);
        if (_isShowing || (change.Property != SelectionStartProperty && change.Property != SelectionEndProperty && change.Property != CaretIndexProperty)) return;

        // The text box moves the ends one after the other.
        if (_events > 0) _isSelectionChanged = true;
        else Selected?.Invoke(SelectionStart, SelectionEnd);
    }

    private void Report(Action act)
    {
        _events++;
        try
        {
            act();
        }
        finally
        {
            _events--;
        }

        if (_events > 0 || !_isSelectionChanged) return;

        _isSelectionChanged = false;
        Selected?.Invoke(SelectionStart, SelectionEnd);
    }

    private void ReportEdit(string before, string after)
    {
        int start = Math.Min(SelectionStart, SelectionEnd);
        int end = Math.Max(SelectionStart, SelectionEnd);
        int inserted = after.Length - before.Length + end - start;
        // What was selected is replaced, or a part before or after the caret is gone. The same letters can stand beside it, so that a
        // comparison alone would find another place.
        if (end <= before.Length && inserted >= 0 && Matches(start, end - start, inserted))
            Raise(start, end - start, inserted);
        else if (after.Length < before.Length && Matches(start - (before.Length - after.Length), before.Length - after.Length, 0))
            Raise(start - (before.Length - after.Length), before.Length - after.Length, 0);
        else if (after.Length < before.Length && Matches(start, before.Length - after.Length, 0))
            Raise(start, before.Length - after.Length, 0);
        else
        {
            int same = before.AsSpan().CommonPrefixLength(after);
            int tail = 0;
            while (tail < Math.Min(before.Length, after.Length) - same && before[^(tail + 1)] == after[^(tail + 1)]) tail++;
            Raise(same, before.Length - same - tail, after.Length - same - tail);
        }

        bool Matches(int at, int removed, int added)
            => at >= 0 && at + removed <= before.Length && at + added <= after.Length
                && before.AsSpan(0, at).SequenceEqual(after.AsSpan(0, at)) && before.AsSpan(at + removed).SequenceEqual(after.AsSpan(at + added));

        void Raise(int at, int removed, int added)
        {
            _events++;
            try
            {
                Edited?.Invoke(at, removed, after.Substring(at, added));
            }
            finally
            {
                _events--;
            }
        }
    }

    private void OnPresenterPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextPresenter.PreeditTextProperty || e.Property == TextPresenter.PreeditTextCursorPositionProperty)
            Composed?.Invoke(_presenter!.PreeditText, _presenter.PreeditTextCursorPosition);
    }
}
