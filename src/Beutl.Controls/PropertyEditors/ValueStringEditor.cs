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
    private readonly NumberBoxDrag _headerDrag;
    private IValueEditorContext<TValue>? _valueContext;
    private bool _absoluteEdit;
    private bool _previewed;

    // canScrub makes dragging the header change the value.
    private protected ValueStringEditor(TValue value, bool canScrub)
    {
        _value = value;
        _oldValue = value;
        _canScrub = canScrub;
        _headerDrag = new NumberBoxDrag(
            this,
            began: () => _oldValue = Value,
            scrub: ScrubFromHeader,
            ended: () => ConfirmValue(_oldValue),
            canArm: _ => InnerTextBox is { } textBox && !DataValidationErrors.GetHasErrors(textBox),
            beginOnPress: true
        );
    }

    public TValue Value
    {
        get => _value;
        set
        {
            if (
                SetAndRaise(ValuePropertyCore, ref _value, value)
                && (_editSource == null || _editSource != InnerTextBox)
                && !IsTypingUnfinished
            )
            {
                // The text is the editor's own unless an edit already holds the source.
                using var edit = new PropertyEditorEditScope(ref _editSource, _editSource ?? this);
                using var selection = new WholeTextSelection(InnerTextBox);
                Text = FormatDisplayValue(value);
            }
        }
    }

    internal override double? SharedValueWidth => NumberWidth;

    internal override bool EditsNumbers => true;

    private protected abstract DirectPropertyBase<TValue> ValuePropertyCore { get; }

    // Whether the text being typed is no value yet, as "-" is, which a value that follows the playhead must not replace.
    private bool IsTypingUnfinished =>
        InnerTextBox is { IsKeyboardFocusWithin: true } box && DataValidationErrors.GetHasErrors(box);

    public void Connect(IValueEditorContext<TValue> context)
    {
        _valueContext = context;
        ConnectValue(context, ValuePropertyCore, () => !_absoluteEdit && _editSource != InnerTextBox);
    }

    private TValue IncrementValue => _valueContext is { } context ? context.GetIncrementValue(Value) : Value;

    private string FormatDisplayValue(TValue value) =>
        InnerTextBox?.IsKeyboardFocusWithin == true ? FormatFocusedValue(value) : FormatAtRest(value);

    private string FormatFocusedValue(TValue value) =>
        Format(
            _valueContext is { } context && context.TryGetFocusedEditValue(out TValue? focusedValue)
                ? focusedValue
                : value
        );

    // The box of a field shares its row with a name, and a value that moves changes with each frame.
    private string FormatAtRest(TValue value) =>
        EditorStyle == PropertyEditorStyle.Field ? FormatShort(value) : Format(value);

    private protected abstract string Format(TValue value);

    private protected virtual string FormatShort(TValue value) => Format(value);

    // The type's != operator, under which NaN differs from itself.
    private protected abstract bool Differs(TValue x, TValue y);

    private protected abstract bool TryParse(string? text, [MaybeNullWhen(false)] out TValue value);

    private protected abstract TValue StepByWheel(TValue value, PointerWheelEventArgs e);

    private protected virtual TValue Scrub(
        TValue value,
        ref HeaderScrubGesture scrub,
        Visual header,
        PointerEventArgs e
    )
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
        _previewed = true;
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
    // an edit comes back to the value it started from.
    internal bool ConfirmPreviewedValue { get; set; }

    // Raises ValueConfirmed when Value has moved away from oldValue, as the end of a scrub does,
    // or when an edit previewed a value and this editor asks to confirm it even if unchanged.
    internal void ConfirmValue(TValue oldValue)
    {
        bool previewed = _previewed;
        _previewed = false;
        if (HasUnconfirmedEdit || (previewed && ConfirmPreviewedValue) || Differs(Value, oldValue))
            RaiseEvent(new PropertyEditorValueChangedEventArgs<TValue>(Value, oldValue, ValueConfirmedEvent));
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
        if (InnerTextBox == null)
            return;
        InnerTextBox
            .AddDisposableHandler(PointerWheelChangedEvent, OnTextBoxPointerWheelChanged, RoutingStrategies.Tunnel)
            .DisposeWith(_disposables);

        if (!_canScrub)
            return;

        _headerDrag.SubscribeHeader(
            e.NameScope.Find<TextBlock>("PART_HeaderTextBlock"),
            _disposables,
            RoutingStrategies.Direct | RoutingStrategies.Bubble
        );
    }

    private void ScrubFromHeader(ref HeaderScrubGesture gesture, Control header, PointerEventArgs e)
    {
        if (InnerTextBox is not { IsKeyboardFocusWithin: false })
            return;

        ApplyScrub(ref gesture, header, e);
        UpdateErrors();
    }

    protected override void OnTextBoxGotFocus(FocusChangedEventArgs e)
    {
        if (InnerTextBox == null)
            return;
        _previewed = false;
        // The value can have followed the playhead while the box held a text that is no value.
        _oldValue = Value;
        if (!DataValidationErrors.GetHasErrors(InnerTextBox))
        {
            using var edit = new PropertyEditorEditScope(ref _editSource, this);
            using var selection = new WholeTextSelection(InnerTextBox);
            Text = FormatFocusedValue(Value);
        }
    }

    protected override void OnTextBoxLostFocus(RoutedEventArgs e)
    {
        if (InnerTextBox == null)
            return;
        if (DataValidationErrors.GetHasErrors(InnerTextBox))
        {
            // The text stays to be corrected, but what was typed before it stopped parsing is an edit that ends here.
            if (HasUnconfirmedEdit)
                ConfirmValue(_oldValue);
            return;
        }

        using var edit = new PropertyEditorEditScope(ref _editSource, this);
        // The value can have followed the playhead while the box had the focus, which is no edit.
        if (_previewed)
            ConfirmValue(_oldValue);
        Text = FormatAtRest(Value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == EditorStyleProperty && InnerTextBox?.IsKeyboardFocusWithin != true)
        {
            using var edit = new PropertyEditorEditScope(ref _editSource, this);
            Text = FormatAtRest(Value);
        }
    }

    protected override void OnTextBoxTextChanged(string newValue, string oldValue)
    {
        if (
            _editSource == null
            && InnerTextBox?.IsKeyboardFocusWithin == true
            && TryParseEdit(newValue, oldValue, out TValue? newValue2, out TValue? oldValue2)
        )
        {
            using var edit = new PropertyEditorEditScope(ref _editSource, InnerTextBox);
            Value = newValue2;
            _previewed = true;
            RaiseEvent(new PropertyEditorValueChangedEventArgs<TValue>(newValue2, oldValue2, ValueChangedEvent));
        }

        UpdateErrors();
    }

    // An edit applies when the new text parses and either the old text did not parse or the value changed.
    private bool TryParseEdit(
        string newText,
        string oldText,
        [MaybeNullWhen(false)] out TValue newValue,
        [MaybeNullWhen(false)] out TValue oldValue
    )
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
        if (InnerTextBox == null)
            return;
        DataValidationMessages.UpdateInvalidString(InnerTextBox, TryParse(InnerTextBox.Text, out _));
    }

    private void OnTextBoxPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (InnerTextBox == null)
            return;
        if (
            !DataValidationErrors.GetHasErrors(InnerTextBox)
            && InnerTextBox.IsKeyboardFocusWithin
            && TryParse(InnerTextBox.Text, out _)
        )
        {
            using var edit = new PropertyEditorEditScope(ref _editSource, this);
            ApplyValue(StepByWheel(IncrementValue, e));
            Text = FormatDisplayValue(Value);
            e.Handled = true;
        }
    }
}
