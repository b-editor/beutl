using System.Diagnostics.CodeAnalysis;
using System.Reactive.Disposables;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Extensibility;
using Beutl.Reactive;

namespace Beutl.Controls.PropertyEditors;

// The text box editing of NumberEditor, RationalEditor and MediaTimeEditor; they parse, format and step the value.
public abstract class ValueStringEditor<TValue> : StringEditorBase, IValueEditorControl<TValue>
{
    private readonly CompositeDisposable _disposables = [];
    private readonly bool _canScrub;
    private TValue _value;
    private TValue _oldValue;
    private Control? _editSource;
    private HeaderScrubGesture _scrub;
    private TextBlock? _headerText;
    private IValueEditorContext<TValue>? _valueContext;
    private bool _absoluteEdit;
    private bool _textEditPreviewed;

    // canScrub makes dragging the header change the value.
    private protected ValueStringEditor(TValue value, bool canScrub)
    {
        _value = value;
        _oldValue = value;
        _canScrub = canScrub;
    }

    public TValue Value
    {
        get => _value;
        set
        {
            if (SetAndRaise(ValuePropertyCore, ref _value, value)
                && (_editSource == null || _editSource != InnerTextBox))
            {
                // The text is the editor's own unless an edit already holds the source.
                using var edit = new PropertyEditorEditScope(ref _editSource, _editSource ?? this);
                Text = FormatDisplayValue(value);
            }
        }
    }

    private protected abstract DirectPropertyBase<TValue> ValuePropertyCore { get; }

    public void Connect(IValueEditorContext<TValue> context)
    {
        _valueContext = context;
        ConnectValue(context, ValuePropertyCore, () => !_absoluteEdit && _editSource != InnerTextBox);
    }

    private TValue IncrementValue => _valueContext is { } context ? context.GetIncrementValue(Value) : Value;

    private string FormatDisplayValue(TValue value)
        => InnerTextBox?.IsKeyboardFocusWithin == true
           && _valueContext is { } context
           && context.TryGetFocusedEditValue(out TValue? focusedValue)
            ? Format(focusedValue)
            : Format(value);

    private protected abstract string Format(TValue value);

    // The type's != operator, under which NaN differs from itself.
    private protected abstract bool Differs(TValue x, TValue y);

    private protected abstract bool TryParse(string? text, [MaybeNullWhen(false)] out TValue value);

    private protected abstract TValue StepByWheel(TValue value, PointerWheelEventArgs e);

    private protected virtual TValue Scrub(TValue value, ref HeaderScrubGesture scrub, Visual header, PointerEventArgs e)
    {
        return value;
    }

    private protected virtual void OnScrubbed(TValue oldValue, ulong timestamp) { }

    // Writes next to Value with ValueChanged, as a scrub of the header does, and says whether Value moved; for a
    // slider or a bar that edits the value in this editor's place.
    internal bool ApplyValue(TValue next)
    {
        TValue previous = Value;
        if (!Differs(next, IncrementValue))
            return false;

        Value = next;
        RaiseEvent(new PropertyEditorValueChangedEventArgs<TValue>(next, previous, ValueChangedEvent));
        return true;
    }

    // Like ApplyValue, for a fixed value such as the default: it replaces the value below an expression rather than
    // offsetting it, so it goes through even when an expression already shows it.
    internal void ApplyAbsoluteValue(TValue next)
    {
        _absoluteEdit = true;
        try
        {
            TValue previous = Value;
            Value = next;
            RaiseEvent(new PropertyEditorValueChangedEventArgs<TValue>(next, previous, ValueChangedEvent));
        }
        finally
        {
            _absoluteEdit = false;
        }
    }

    // A composite editor that previews through child editors needs their end-of-edit signal even when
    // a text edit comes back to the value it started from.
    internal bool ConfirmPreviewedText { get; set; }

    // Raises ValueConfirmed when Value has moved away from oldValue, as the end of a scrub does,
    // or when a text edit previewed a value and this editor asks to confirm it even if unchanged.
    internal void ConfirmValue(TValue oldValue)
    {
        if (HasUnconfirmedEdit || (_textEditPreviewed && ConfirmPreviewedText) || Differs(Value, oldValue))
        {
            _textEditPreviewed = false;
            RaiseEvent(new PropertyEditorValueChangedEventArgs<TValue>(Value, oldValue, ValueConfirmedEvent));
        }
    }

    // One step of a scrub of target, the header or a box that is also a slider.
    private protected void ApplyScrub(ref HeaderScrubGesture scrub, Visual target, PointerEventArgs e)
    {
        TValue oldValue = Value;
        if (ApplyValue(Scrub(IncrementValue, ref scrub, target, e)))
            OnScrubbed(oldValue, e.Timestamp);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        _disposables.Clear();
        base.OnApplyTemplate(e);
        if (InnerTextBox == null) return;
        InnerTextBox.AddDisposableHandler(PointerWheelChangedEvent, OnTextBoxPointerWheelChanged, RoutingStrategies.Tunnel)
            .DisposeWith(_disposables);

        if (!_canScrub) return;

        _headerText = e.NameScope.Find<TextBlock>("PART_HeaderTextBlock");
        new ScrubHeaderHandlers(
                OnTextBlockPointerPressed, OnTextBlockPointerReleased, OnTextBlockPointerMoved,
                OnTextBlockPointerCaptureLost, RoutingStrategies.Direct | RoutingStrategies.Bubble)
            .Subscribe(_headerText, _disposables);
    }

    private void OnTextBlockPointerMoved(object? sender, PointerEventArgs e)
    {
        // A move with the button up means the release never reached the header.
        if (_scrub.IsActive && !e.Properties.IsLeftButtonPressed)
        {
            CompleteScrub();
            return;
        }

        if (InnerTextBox == null) return;
        if (_headerText is not { } headerText) return;
        if (!InnerTextBox.IsKeyboardFocusWithin && _scrub.IsActive)
        {
            ApplyScrub(ref _scrub, headerText, e);
            e.Handled = true;

            UpdateErrors();
        }
    }

    private void OnTextBlockPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_scrub.IsActive)
        {
            CompleteScrub();
            e.Handled = true;
        }
    }

    // Another window, a dialog or a rebuilt header took the pointer; end as a release would.
    private void OnTextBlockPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        CompleteScrub();
    }

    private void CompleteScrub()
    {
        if (!_scrub.IsActive) return;

        // Ended before confirming, so a confirmation that rebuilds the header cannot end it twice.
        StopScrub();
        ConfirmValue(_oldValue);
        CompleteValueDrag();
    }

    private void StopScrub()
    {
        if (_scrub.IsActive)
            _scrub.End();
    }

    private void OnTextBlockPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (InnerTextBox == null) return;
        if (_headerText is not { } headerText) return;
        PointerPoint pointerPoint = e.GetCurrentPoint(headerText);
        if (pointerPoint.Properties.IsLeftButtonPressed
            && ValueDragOwner is null
            && !IsReadOnly
            && !DataValidationErrors.GetHasErrors(InnerTextBox))
        {
            EndTextEditing();
            _oldValue = Value;
            _scrub.Begin(headerText, pointerPoint.Position);
            BeginValueDrag(headerText, e.Pointer, StopScrub);
            e.Handled = true;
        }
    }

    protected override void OnTextBoxGotFocus(FocusChangedEventArgs e)
    {
        if (InnerTextBox == null) return;
        _textEditPreviewed = false;
        if (!DataValidationErrors.GetHasErrors(InnerTextBox))
        {
            _oldValue = Value;
            if (_valueContext is { } context && context.TryGetFocusedEditValue(out TValue? focusedValue))
            {
                using var edit = new PropertyEditorEditScope(ref _editSource, this);
                Text = Format(focusedValue);
            }
        }
    }

    protected override void OnTextBoxLostFocus(RoutedEventArgs e)
    {
        if (InnerTextBox == null) return;
        if (!DataValidationErrors.GetHasErrors(InnerTextBox))
        {
            using var edit = new PropertyEditorEditScope(ref _editSource, this);
            ConfirmValue(_oldValue);
            Text = Format(Value);
        }
    }

    protected override void OnTextBoxTextChanged(string newValue, string oldValue)
    {
        if (_editSource == null
            && InnerTextBox?.IsKeyboardFocusWithin == true
            && TryParseEdit(newValue, oldValue, out TValue? newValue2, out TValue? oldValue2))
        {
            using var edit = new PropertyEditorEditScope(ref _editSource, InnerTextBox);
            Value = newValue2;
            _textEditPreviewed = true;
            RaiseEvent(new PropertyEditorValueChangedEventArgs<TValue>(newValue2, oldValue2, ValueChangedEvent));
        }

        UpdateErrors();
    }

    // An edit applies when the new text parses and either the old text did not parse or the value changed.
    private bool TryParseEdit(
        string newText,
        string oldText,
        [MaybeNullWhen(false)] out TValue newValue,
        [MaybeNullWhen(false)] out TValue oldValue)
    {
        if (TryParse(newText, out newValue))
        {
            if (!TryParse(oldText, out oldValue))
            {
                oldValue = newValue;
                return true;
            }

            return Differs(newValue, oldValue);
        }

        oldValue = default;
        return false;
    }

    private void UpdateErrors()
    {
        if (InnerTextBox == null) return;
        DataValidationMessages.UpdateInvalidString(InnerTextBox, TryParse(InnerTextBox.Text, out _));
    }

    private void OnTextBoxPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (InnerTextBox == null) return;
        if (!DataValidationErrors.GetHasErrors(InnerTextBox)
            && InnerTextBox.IsKeyboardFocusWithin
            && TryParse(InnerTextBox.Text, out _))
        {
            using var edit = new PropertyEditorEditScope(ref _editSource, this);
            ApplyValue(StepByWheel(IncrementValue, e));
            Text = FormatDisplayValue(Value);
            e.Handled = true;
        }
    }
}
