using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Logging;
using Beutl.Extensibility;
using Beutl.Reactive;

namespace Beutl.Controls.PropertyEditors;

// The parts, pseudo-classes and text box handling of Vector2Editor, Vector3Editor and Vector4Editor, by component
// index. The derived editors set Values, which holds the values behind the text boxes.
public abstract class VectorEditorBase : PropertyEditor
{
    private static readonly string[] s_textBoxNames =
    [
        "PART_InnerFirstTextBox",
        "PART_InnerSecondTextBox",
        "PART_InnerThirdTextBox",
        "PART_InnerFourthTextBox",
    ];

    private static readonly string[] s_headerNames =
    [
        "PART_HeaderFirstTextBlock",
        "PART_HeaderSecondTextBlock",
        "PART_HeaderThirdTextBlock",
    ];

    private static readonly string[] s_focusPseudoClasses =
    [
        ":focus-1st-textbox",
        ":focus-2nd-textbox",
        ":focus-3rd-textbox",
        ":focus-4th-textbox",
    ];

    private const string FocusAnyTextBox = ":focus-any-textbox";
    private const string BorderPointerOver = ":border-pointerover";
    private const string Uniform = ":uniform";
    private const string ScrubBox = "scrub-box";

    private readonly CompositeDisposable _disposables = [];
    private readonly DirectPropertyBase<string>[] _textProperties;
    private readonly string[] _texts;
    private readonly StyledProperty<bool> _isUniformProperty;
    private readonly TextBox?[] _textBoxes;
    private readonly TextBlock?[] _componentHeaders;
    private Border? _backgroundBorder;
    private Border? _fieldBorder;
    private VectorFieldPanel? _fieldPanel;
    private VectorLetters? _letters;
    private TextBlock? _header;
    private readonly NumberBoxDrag _boxDrag;
    private readonly NumberBoxDrag _headerDrag;
    private Control? _editSource;

    // Whether the user changed a value since a box took the focus.
    private bool _edited;
    private (RoutedEventArgs Args, int EditedComponents, bool IsUnderlyingEdit)? _valueChange;

    private bool IsRelativeEdit => _editSource is not TextBox;

    // With componentHeaders, each component has a header that scrubs that component alone; otherwise only the
    // editor's header scrubs, and it scrubs every component.
    private protected VectorEditorBase(
        DirectPropertyBase<string>[] textProperties,
        StyledProperty<bool> isUniformProperty,
        bool componentHeaders
    )
    {
        _textProperties = textProperties;
        _texts = new string[textProperties.Length];
        Array.Fill(_texts, string.Empty);
        _isUniformProperty = isUniformProperty;
        _textBoxes = new TextBox?[textProperties.Length];
        _componentHeaders = componentHeaders ? new TextBlock?[textProperties.Length] : [];
        _boxDrag = new NumberBoxDrag(
            this,
            began: () => Values!.Snapshot(),
            scrub: ScrubBoxComponent,
            ended: () => Values!.RaiseConfirmedIfChanged(),
            clicked: box =>
            {
                if (box is TextBox textBox && textBox.Focus())
                    textBox.SelectAll();
            },
            // A press on a box being edited, or on a value that does not parse, goes to the text box.
            canArm: box => !box.IsKeyboardFocusWithin && !DataValidationErrors.GetHasErrors(this),
            left: () => IsPointerOverChanged(false),
            origin: this
        );
        _headerDrag = new NumberBoxDrag(
            this,
            began: () => Values!.Snapshot(),
            scrub: ScrubFromHeader,
            ended: () => Values!.RaiseConfirmedIfChanged(),
            canArm: _ => !DataValidationErrors.GetHasErrors(this),
            left: () => IsPointerOverChanged(false),
            origin: this,
            beginOnPress: true
        );
    }

    internal override bool EditsNumbers => true;

    // One number can stand for all of them, and two fit beside a short name.
    internal override double? SharedValueWidth =>
        IsUniformValue ? NumberWidth
        : _textBoxes.Length == 2 ? PairWidth
        : null;

    // What each number is called, or null until the theme or the context names it.
    internal string?[] Letters =>
        [
            .. new[]
            {
                Vector4Editor.FirstHeaderProperty,
                Vector4Editor.SecondHeaderProperty,
                Vector4Editor.ThirdHeaderProperty,
                Vector4Editor.FourthHeaderProperty,
            }
                .Take(_textBoxes.Length)
                .Select(GetValue),
        ];

    private protected VectorValues? Values { get; init; }

    internal bool IsUniformValue => GetValue(_isUniformProperty);

    internal ITuple? HapticReferenceValues { get; set; }

    // Whether the numbers are a place, so that a drag of a field's name moves it in two dimensions. That of any other name
    // changes all of the numbers alike.
    internal bool IsPoint
    {
        get;
        set
        {
            field = value;
            UpdateHeaderCursor();
        }
    }

    // Whether the numbers are the corners of a box, for which a table has marks in place of letters.
    internal bool MarksCorners { get; set; }

    // The numbers that differ between the things the editor stands for, by their bits.
    internal int MixedNumbers
    {
        get;
        set
        {
            if (field == value)
                return;

            field = value;
            _fieldPanel?.UpdateNumbers();
        }
    }

    // The numbers of a field that a press or a drag would change where the pointer is, by their bits.
    internal int LitNumbers { get; private set; }

    // The number of a field whose text is being edited, or -1.
    internal int EditedNumber => Array.FindIndex(_textBoxes, textBox => textBox?.IsKeyboardFocusWithin == true);

    // What the numbers of a field that light up are called, which nothing says at rest.
    internal string? LitNames
    {
        get
        {
            int numbers = EditedNumber is >= 0 and int edited ? 1 << edited : LitNumbers;
            return numbers == 0 ? null : string.Join(' ', Letters.Where((_, i) => (numbers & (1 << i)) != 0));
        }
    }

    // A field takes a list of numbers in any of its boxes.
    internal bool TakesSeveralNumbers => EditorStyle == PropertyEditorStyle.Field;

    // The decimals of a field's numbers at rest, which they give up while they do not fit.
    internal int DecimalsAtRest
    {
        get;
        set
        {
            if (field == value)
                return;

            field = value;
            if (EditorStyle != PropertyEditorStyle.Field)
                return;

            for (int i = 0; i < _textBoxes.Length; i++)
            {
                // What is being typed stays, although other text in it leaves the rest more or less room.
                if (!IsTextBoxFocused(i))
                    Values?.FormatText(i, focused: false);
            }
        }
    } = NumberEditorHelper.ShortDecimals;

    private int NumbersOfHeader => IsPoint && !IsUniformValue ? 0b11 : (1 << _textBoxes.Length) - 1;

    internal string TextAtRest(int index, int decimals) => Values?.TextAtRest(index, decimals) ?? _texts[index];

    // Where the numbers of a field with three or four stand, which its letters stand above.
    internal TableRow? FieldRow
    {
        get;
        set
        {
            if (field == value)
                return;

            field = value;
            _letters?.InvalidateVisual();
        }
    }

    internal string GetText(int index) => _texts[index];

    internal void SetText(int index, string value)
    {
        // A text being typed that is no number yet, such as "-", stays while the value follows the playhead.
        if (_textBoxes[index] is { IsKeyboardFocusWithin: true } box && Values?.IsValid(box.Text) == false)
            return;

        if (_editSource == null || _editSource != _textBoxes[index])
        {
            // The text is the editor's own unless an edit already holds the source.
            using var edit = new PropertyEditorEditScope(ref _editSource, _editSource ?? this);
            using var selection = new WholeTextSelection(_textBoxes[index]);
            SetAndRaise(_textProperties[index], ref _texts[index], value);
        }
    }

    internal bool IsTextBoxFocused(int index) =>
        index >= 0 && index < _textBoxes.Length && _textBoxes[index]?.IsFocused == true;

    internal void MarkEdited() => _edited = true;

    internal void RaiseValueChanged(RoutedEventArgs args, int editedComponents, bool isUnderlyingEdit = false)
    {
        MarkEdited();
        var previous = _valueChange;
        _valueChange = (args, editedComponents, isUnderlyingEdit);
        try
        {
            RaiseEvent(args);
        }
        finally
        {
            _valueChange = previous;
        }
    }

    internal bool SetComponent<T>(DirectPropertyBase<T> property, ref T field, T value) =>
        SetAndRaise(property, ref field, value);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        _disposables.Clear();
        base.OnApplyTemplate(e);
        _textBoxes[0] = e.NameScope.Get<TextBox>(s_textBoxNames[0]);
        for (int i = 1; i < _textBoxes.Length; i++)
            _textBoxes[i] = e.NameScope.Find<TextBox>(s_textBoxNames[i]);

        for (int i = 0; i < _componentHeaders.Length; i++)
            _componentHeaders[i] = e.NameScope.Find<TextBlock>(s_headerNames[i]);

        _backgroundBorder = e.NameScope.Find<Border>("PART_BackgroundBorder");
        _fieldBorder = e.NameScope.Find<Border>("FieldBorder");
        _fieldPanel = e.NameScope.Find<VectorFieldPanel>("PART_FieldPanel");
        _letters = e.NameScope.Find<VectorLetters>("PART_Letters");
        FieldRow = null;
        DecimalsAtRest = NumberEditorHelper.ShortDecimals;
        _header = e.NameScope.Find<TextBlock>("PART_HeaderTextBlock");
        LitNumbers = 0;
        UpdateJoins();
        UpdateNumberNames();

        foreach (TextBox? textBox in _textBoxes)
        {
            if (textBox == null)
                continue;
            textBox.AddDisposableHandler(GotFocusEvent, OnInnerTextBoxFocusChanged).DisposeWith(_disposables);
            textBox.AddDisposableHandler(LostFocusEvent, OnInnerTextBoxFocusChanged).DisposeWith(_disposables);
            textBox.GetObservable(IsPointerOverProperty).Subscribe(IsPointerOverChanged).DisposeWith(_disposables);
        }

        foreach (TextBlock? header in _componentHeaders)
            header?.GetObservable(IsPointerOverProperty).Subscribe(IsPointerOverChanged).DisposeWith(_disposables);

        _backgroundBorder
            ?.GetObservable(IsPointerOverProperty)
            .Subscribe(IsPointerOverChanged)
            .DisposeWith(_disposables);

        if (Values is not { } values)
            return;

        values.FormatTexts();

        foreach (TextBox? textBox in _textBoxes)
        {
            if (textBox == null)
                continue;
            textBox.AddDisposableHandler(GotFocusEvent, OnInnerTextBoxGotFocus).DisposeWith(_disposables);
            textBox.AddDisposableHandler(LostFocusEvent, OnInnerTextBoxLostFocus).DisposeWith(_disposables);
            textBox
                .GetPropertyChangedObservable(TextBox.TextProperty)
                .Subscribe(change =>
                {
                    if (change is AvaloniaPropertyChangedEventArgs<string> args && args.Sender is TextBox sender)
                        OnInnerTextBoxTextChanged(
                            sender,
                            args.NewValue.GetValueOrDefault(),
                            args.OldValue.GetValueOrDefault()
                        );
                })
                .DisposeWith(_disposables);
            textBox
                .AddDisposableHandler(
                    PointerWheelChangedEvent,
                    OnInnerTextBoxPointerWheelChanged,
                    RoutingStrategies.Tunnel
                )
                .DisposeWith(_disposables);
            textBox
                .AddDisposableHandler(TextInputEvent, OnInnerTextBoxTextInput, RoutingStrategies.Tunnel)
                .DisposeWith(_disposables);
            textBox
                .AddDisposableHandler(TextBox.PastingFromClipboardEvent, OnInnerTextBoxPasting)
                .DisposeWith(_disposables);
        }

        RoutingStrategies headerRoutes =
            _componentHeaders.Length > 0
                ? RoutingStrategies.Tunnel
                : RoutingStrategies.Direct | RoutingStrategies.Bubble;
        foreach (TextBlock? header in _componentHeaders)
            _headerDrag.SubscribeHeader(header, _disposables, headerRoutes);

        _headerDrag.SubscribeHeader(_header, _disposables, headerRoutes);
        UpdateHeaderCursor();
        if (_fieldPanel is not null)
            _header?.GetObservable(IsPointerOverProperty).Subscribe(_ => UpdateLitNumbers()).DisposeWith(_disposables);

        if (EditorStyle is PropertyEditorStyle.Normal or PropertyEditorStyle.Field)
            SubscribeBoxes();

        UpdateErrors();
    }

    // A drag on a box scrubs its component as a drag of its header does, and a click edits its text. The press is taken
    // on its way to the text box, so that the many layouts of these editors need only the cursor of their boxes' theme.
    private void SubscribeBoxes()
    {
        foreach (TextBox? box in _textBoxes)
        {
            if (box == null)
                continue;

            _boxDrag.Subscribe(box, _disposables, RoutingStrategies.Tunnel);
            box.Classes.Add(ScrubBox);
            TextBoxAttachment.SetEnterDownBehavior(box, TextBoxAttachment.EnterBehaviorMode.LostFocus);
        }
    }

    // bind binds the boxes; show puts a preview's result in them and, after a confirmation, the value the context kept.
    private protected void ConnectComponents<TEdit>(
        IValueEditorContext<TEdit> context,
        Action<CompositeDisposable> bind,
        Action<TEdit> show
    )
    {
        CompositeDisposable connection = StartConnection();
        TEdit shown = default!;
        context.EditValue.Subscribe(value => shown = value).DisposeWith(connection);
        bind(connection);
        this.AddDisposableHandler(ValueChangedEvent, (s, e) =>
            {
                if (e.Expect<TEdit>(s) is { } args)
                {
                    if (_valueChange is { } change && ReferenceEquals(change.Args, e))
                    {
                        show(
                            PreviewEdit(
                                context,
                                args.NewValue,
                                change.IsUnderlyingEdit
                                    ? new ValueEditRequest { Focused = true }
                                    : new ValueEditRequest
                                    {
                                        Relative = IsRelativeEdit,
                                        EditedComponents = change.EditedComponents,
                                    }
                            )
                        );
                    }
                    else
                    {
                        show(PreviewEdit(context, args.NewValue, new ValueEditRequest { Relative = IsRelativeEdit }));
                    }
                }
            })
            .DisposeWith(connection);
        ConfirmEdits(context, connection, () => show(shown));
    }

    // Shows one component of the context's value in property.
    private protected void BindComponent<T>(
        AvaloniaProperty<T> property,
        IObservable<T> values,
        CompositeDisposable connection
    )
    {
        Bind(property, values.DistinctUntilChanged().ToBinding()).DisposeWith(connection);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == _isUniformProperty)
        {
            PseudoClasses.Set(Uniform, change.GetNewValue<bool>());
        }
        else if (change.Property == VectorFieldPanel.TableRowProperty)
        {
            UpdateJoins();
        }
        else if (
            change.Property == HeaderProperty
            || change.Property == Vector4Editor.FirstHeaderProperty
            || change.Property == Vector4Editor.SecondHeaderProperty
            || change.Property == Vector4Editor.ThirdHeaderProperty
            || change.Property == Vector4Editor.FourthHeaderProperty
        )
        {
            UpdateNumberNames();
        }
    }

    // The rows of a table meet with corners that are hardly round.
    private void UpdateJoins()
    {
        if (_fieldBorder is not { } border)
            return;

        const double joined = 3;
        border.ClearValue(Border.CornerRadiusProperty);
        if (VectorFieldPanel.GetTableRow(this) is not { } row || (!row.JoinsAbove && !row.JoinsBelow))
            return;

        CornerRadius own = border.CornerRadius;
        double top = row.JoinsAbove ? joined : own.TopLeft;
        double bottom = row.JoinsBelow ? joined : own.BottomLeft;
        border.CornerRadius = new CornerRadius(top, top, bottom, bottom);
    }

    // Says to a screen reader what the boxes of a field are, as nothing beside them does.
    private void UpdateNumberNames()
    {
        if (_fieldPanel is null)
            return;

        string?[] letters = Letters;
        for (int i = 0; i < _textBoxes.Length; i++)
        {
            if (_textBoxes[i] is { } box)
                AutomationProperties.SetName(box, $"{Header} {letters[i]}".Trim());
        }

        _fieldPanel.UpdateNumbers();
    }

    private void UpdateHeaderCursor()
    {
        if (_fieldPanel is not null && _header is not null)
            _header.Cursor = IsPoint ? PointerLockHelper.SizeAll : PointerLockHelper.SizeWestEast;
    }

    private void UpdateLitNumbers()
    {
        if (_fieldPanel is null)
            return;

        // While a box or the name is held, it keeps the light that it had under the pointer.
        if (!_headerDrag.IsHeld && !_boxDrag.IsHeld)
        {
            int over = Array.FindIndex(_textBoxes, textBox => textBox?.IsPointerOver == true);
            LitNumbers =
                over >= 0 ? 1 << over
                : _header?.IsPointerOver == true && !IsReadOnly ? NumbersOfHeader
                : 0;
        }

        _fieldPanel.UpdateNumbers();
    }

    private protected void UpdateFocusState()
    {
        for (int i = 0; i < _textBoxes.Length; i++)
            PseudoClasses.Remove(s_focusPseudoClasses[i]);

        int focused = Array.FindIndex(_textBoxes, textBox => textBox?.IsFocused == true);
        if (focused >= 0)
            PseudoClasses.Add(s_focusPseudoClasses[focused]);

        PseudoClasses.Set(FocusAnyTextBox, focused >= 0);
        UpdateLitNumbers();
    }

    private void IsPointerOverChanged(bool obj)
    {
        // A pressed box holds the pointer, which leaves it and all the rest not over anything until the release.
        bool isPointerOver =
            _headerDrag.IsHeld
            || _boxDrag.IsHeld
            || _backgroundBorder?.IsPointerOver == true
            || Array.Exists(_textBoxes, textBox => textBox?.IsPointerOver == true)
            || Array.Exists(_componentHeaders, header => header?.IsPointerOver == true);
        PseudoClasses.Set(BorderPointerOver, isPointerOver);
        UpdateLitNumbers();
    }

    private void OnInnerTextBoxFocusChanged(object? sender, RoutedEventArgs e)
    {
        UpdateFocusState();
    }

    private void OnInnerTextBoxGotFocus(object? sender, FocusChangedEventArgs e)
    {
        _edited = false;
        // The numbers can have followed the playhead while a box held a text that is none.
        Values!.Snapshot();
        if (!DataValidationErrors.GetHasErrors(this))
        {
            int index = Array.IndexOf(_textBoxes, sender as TextBox);
            if (index >= 0)
            {
                using var edit = new PropertyEditorEditScope(ref _editSource, this);
                Values.FormatText(index, focused: true);
            }
        }
    }

    private void OnInnerTextBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataValidationErrors.GetHasErrors(this))
        {
            // The text stays to be corrected, but what was typed before it stopped parsing is an edit that ends here.
            if (HasUnconfirmedEdit)
                Values!.RaiseConfirmedIfChanged();
        }
        else
        {
            int index = Array.IndexOf(_textBoxes, sender as TextBox);
            using var edit = new PropertyEditorEditScope(ref _editSource, this);
            // The values can have followed the playhead while the box had the focus, which is no edit.
            if (_edited)
                Values!.RaiseConfirmedIfChanged();
            if (index >= 0)
            {
                Values!.FormatText(index, focused: false);
            }
            else
            {
                Values!.FormatTexts();
            }
        }
    }

    private void OnInnerTextBoxTextChanged(TextBox sender, string? newValue, string? oldValue)
    {
        if (_editSource == null && sender.IsKeyboardFocusWithin)
        {
            using var edit = new PropertyEditorEditScope(ref _editSource, sender);
            Values!.Edit(Array.IndexOf(_textBoxes, sender), newValue, oldValue);
            _fieldPanel?.UpdateNumbers();
        }

        UpdateErrors();
    }

    // Replacing a selection with identical text raises no text change, but can still change the linked components.
    private void OnInnerTextBoxTextInput(object? sender, TextInputEventArgs e)
    {
        if (
            IsUniformValue
            && !IsReadOnly
            && sender is TextBox { IsReadOnly: false } box
            && e.Text is { Length: > 0 } input
            && input == box.SelectedText
        )
        {
            OnInnerTextBoxTextChanged(box, box.Text, box.Text);
        }
    }

    private async void OnInnerTextBoxPasting(object? sender, RoutedEventArgs e)
    {
        if (
            !IsUniformValue
            || IsReadOnly
            || sender is not TextBox { IsReadOnly: false, IsKeyboardFocusWithin: true } box
            || box.SelectionStart == box.SelectionEnd
            || TopLevel.GetTopLevel(box)?.Clipboard is not { } clipboard
        )
        {
            return;
        }

        e.Handled = true;
        string? input;
        try
        {
            input = await clipboard.TryGetTextAsync();
        }
        catch (Exception ex)
            when (ex is TimeoutException or OperationCanceledException or UnauthorizedAccessException or COMException)
        {
            Logger
                .TryGet(LogEventLevel.Warning, LogArea.Control)
                ?.Log(this, "Failed to read text from clipboard: {Error}", ex);
            return;
        }

        if (
            string.IsNullOrEmpty(input)
            || !box.IsKeyboardFocusWithin
            || !Array.Exists(_textBoxes, part => ReferenceEquals(part, box))
        )
            return;

        string? oldText = box.Text;
        bool hadSelection = box.SelectionStart != box.SelectionEnd;
        box.SelectedText = input;
        if (IsUniformValue && hadSelection && box.SelectionStart == box.SelectionEnd && box.Text == oldText)
            OnInnerTextBoxTextChanged(box, box.Text, oldText);
    }

    private void UpdateErrors()
    {
        VectorValues values = Values!;
        bool valid = values.IsValid(_textBoxes[0]!.Text);
        if (valid && !IsUniformValue)
        {
            for (int i = 1; i < _textBoxes.Length && valid; i++)
                valid = values.IsValid(_textBoxes[i]?.Text);
        }

        DataValidationMessages.UpdateInvalidString(this, valid);
    }

    private void OnInnerTextBoxPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!DataValidationErrors.GetHasErrors(this) && sender is TextBox textBox && textBox.IsKeyboardFocusWithin)
        {
            using var edit = new PropertyEditorEditScope(ref _editSource, this);
            if (Values!.Step(Array.IndexOf(_textBoxes, textBox), textBox.Text, e))
            {
                Values.FormatTexts();
                e.Handled = true;
            }
        }
    }

    // Scrubs the component of box, or every component while they are one value.
    private void ScrubBoxComponent(ref HeaderScrubGesture gesture, Control box, PointerEventArgs e) =>
        ScrubComponent(IsUniformValue ? -1 : Array.IndexOf(_textBoxes, box as TextBox), ref gesture, e);

    private void ScrubComponent(int index, ref HeaderScrubGesture gesture, PointerEventArgs e)
    {
        Values!.Scrub(index, ref gesture, e);
        UpdateErrors();
    }

    // The editor's own header is not among the component headers, so it scrubs every component, or moves the point that they are.
    private void ScrubFromHeader(ref HeaderScrubGesture gesture, Control header, PointerEventArgs e)
    {
        if (Array.Exists(_textBoxes, textBox => textBox?.IsKeyboardFocusWithin == true))
            return;

        int component = Array.IndexOf(_componentHeaders, header as TextBlock);
        if (component < 0 && IsPoint && !IsUniformValue && _fieldPanel is not null)
        {
            Values!.ScrubPoint(ref gesture, e);
            UpdateErrors();
            return;
        }

        ScrubComponent(component, ref gesture, e);
    }
}
