using System.Reactive.Disposables;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Beutl.Extensibility;
using Beutl.Reactive;

namespace Beutl.Controls.PropertyEditors;

public enum PropertyEditorStyle
{
    Normal,
    Compact,
    ListItem,
    Settings,

    /// <summary>
    /// A box with the name inside it, at its start, and the value at its end, so that two of them fit in a row of a panel.
    /// </summary>
    Field,
}

internal interface IPropertyEditorDragSession
{
    IDisposable Enter();

    void Confirm();
}

[PseudoClasses(":compact", ":list-item", ":settings", ":field", ":has-keyframes", ":visible-left-button", ":visible-right-button")]
[TemplatePart("PART_LeftButton", typeof(Button))]
[TemplatePart("PART_RightButton", typeof(Button))]
[TemplatePart("PART_DeleteButton", typeof(Button))]
[TemplatePart("PART_ReorderHandle", typeof(Control))]
public partial class PropertyEditor : TemplatedControl, IPropertyEditorContextVisitor, IListItemEditor
{
    public static readonly DirectProperty<PropertyEditor, string?> HeaderTooltipProperty =
        AvaloniaProperty.RegisterDirect<PropertyEditor, string?>(nameof(HeaderTooltip), o => o.HeaderTooltip);

    public static readonly StyledProperty<int> KeyFrameCountProperty =
        AvaloniaProperty.Register<PropertyEditor, int>(nameof(KeyFrameCount), 0, coerce: (_, v) => Math.Max(v, 0));

    public static readonly StyledProperty<Control?> ReorderHandleProperty =
        AvaloniaProperty.Register<PropertyEditor, Control?>(nameof(ReorderHandle), null);

    public static readonly RoutedEvent<PropertyEditorValueChangedEventArgs> ValueChangedEvent =
        RoutedEvent.Register<PropertyEditor, PropertyEditorValueChangedEventArgs>(nameof(ValueChanged), RoutingStrategies.Bubble);

    public static readonly RoutedEvent<PropertyEditorValueChangedEventArgs> ValueConfirmedEvent =
        RoutedEvent.Register<PropertyEditor, PropertyEditorValueChangedEventArgs>(nameof(ValueConfirmed), RoutingStrategies.Bubble);

    // The class of a field that a person has named, which shows its name even if its value says enough.
    internal const string NamedClass = "named";

    private const double AutoCompactMaxWidth = 224;
    private readonly CompositeDisposable _eventRevokers = new(3);
    private readonly SerialDisposable _connection = new();
    // The usual SharedValueWidth of a number with its unit and keyframe button, and of a choice with its arrow.
    private protected const double NumberWidth = 64;
    private protected const double ChoiceWidth = 86;
    // Of two numbers that follow each other.
    private protected const double PairWidth = 101;

    private (Control Owner, IPointer Pointer, Action Stop)? _valueDrag;
    private IPropertyEditorDragSession? _dragSession;
    private string? _headerTooltip;

    static PropertyEditor()
    {
        MarginProperty.OverrideDefaultValue<PropertyEditor>(new(4, 0));
        ContextRequestedEvent.AddClassHandler<PropertyEditor>((editor, e) => editor.KeepTextMenu(e), RoutingStrategies.Tunnel);
    }

    [GeneratedStyledProperty]
    public partial string? Header { get; set; }

    [GeneratedStyledProperty]
    public partial string? Description { get; set; }

    [GeneratedStyledProperty]
    public partial string? HoverInfo { get; set; }

    public string? HeaderTooltip => _headerTooltip;

    // The unit of the value, which the field style shows right after it. The other styles have it in the header.
    [GeneratedStyledProperty]
    public partial string? UnitSymbol { get; set; }

    // What the field style shows right behind the name.
    [GeneratedStyledProperty]
    public partial object? NameContent { get; set; }

    // What the dot right behind the name of the field style stands for, which the tooltip tells. Without it there is no dot.
    [GeneratedStyledProperty]
    public partial string? NameMark { get; set; }

    [GeneratedStyledProperty(AddOwnerFrom = typeof(TextBox))]
    public partial bool IsReadOnly { get; set; }

    [GeneratedStyledProperty(DefaultValue = PropertyEditorStyle.Normal)]
    public partial PropertyEditorStyle EditorStyle { get; set; }

    [GeneratedStyledProperty]
    public partial object? MenuContent { get; set; }

    [GeneratedStyledProperty]
    public partial IDataTemplate? MenuContentTemplate { get; set; }

    [GeneratedStyledProperty(DefaultValue = 0)]
    public partial float KeyFrameIndex { get; set; }

    public int KeyFrameCount
    {
        get => GetValue(KeyFrameCountProperty);
        set => SetValue(KeyFrameCountProperty, value);
    }

    public Control? ReorderHandle
    {
        get => GetValue(ReorderHandleProperty);
        private set => SetValue(ReorderHandleProperty, value);
    }

    public event EventHandler? DeleteRequested;

    public event EventHandler<PropertyEditorValueChangedEventArgs> ValueChanged
    {
        add => AddHandler(ValueChangedEvent, value);
        remove => RemoveHandler(ValueChangedEvent, value);
    }

    public event EventHandler<PropertyEditorValueChangedEventArgs> ValueConfirmed
    {
        add => AddHandler(ValueConfirmedEvent, value);
        remove => RemoveHandler(ValueConfirmedEvent, value);
    }

    // Whether the field style had no room for the whole name, which the tooltip then starts with.
    internal bool IsNameCut
    {
        get;
        set
        {
            if (field == value) return;

            field = value;
            UpdateHeaderTooltip();
        }
    }

    // The room that the field style needs beside its name to share a row of a panel with another field: that of a value of
    // the usual length and what follows it. Null for an editor that needs the whole row, as a line of text does.
    internal virtual double? SharedValueWidth => null;

    // The name that the field style shows, or null for one whose value says enough.
    internal virtual string? FieldName => Header;

    // Opens the window of a picker for the field that is given, in place of the window's usual place below it.
    internal Action<PopupFlyoutBase, Control>? ShowWindow { get; set; }

    // Whether the value is made of numbers, which people set in motion most.
    internal virtual bool EditsNumbers => false;

    public virtual void Visit(IPropertyEditorContext context)
    {
    }

    // Shows the context's value in valueProperty, confirms the edits this editor raises and shows the context's value
    // again after each, as one it turned down changes nothing; an earlier connection ends.
    private protected CompositeDisposable ConnectConfirmedValue<TEdit>(
        IValueEditorContext<TEdit> context, AvaloniaProperty<TEdit> valueProperty)
    {
        CompositeDisposable connection = StartConnection();
        TEdit shown = default!;
        context.EditValue.Subscribe(value => shown = value).DisposeWith(connection);
        Bind(valueProperty, context.EditValue.ToBinding()).DisposeWith(connection);
        ConfirmEdits(context, connection, () => SetValue(valueProperty, shown));
        return connection;
    }

    // Also previews the value while the user changes it and shows the value the context kept.
    private protected CompositeDisposable ConnectValue<TEdit>(
        IValueEditorContext<TEdit> context, AvaloniaProperty<TEdit> valueProperty, Func<bool>? relative = null)
    {
        CompositeDisposable connection = ConnectConfirmedValue(context, valueProperty);
        this.AddDisposableHandler(
                ValueChangedEvent,
                (_, _) => SetValue(valueProperty, PreviewEdit(context, AvaloniaObjectExtensions.GetValue(this, valueProperty),
                    new ValueEditRequest { Relative = relative?.Invoke() ?? false })))
            .DisposeWith(connection);
        return connection;
    }

    // Ends the typing in a text box, for a press on a box that starts a drag, so that what was typed is confirmed in an
    // undo step of its own. The focus goes to the nearest parent that takes it, as for a press on anything else; with
    // none, as in a floated property tab, it goes nowhere rather than stay in the text box.
    internal void EndTextEditing()
    {
        foreach (InputElement ancestor in this.GetVisualAncestors().OfType<InputElement>())
        {
            if (ancestor.Focus(NavigationMethod.Pointer))
                return;
        }

        if (TopLevel.GetTopLevel(this)?.FocusManager is { } focusManager && focusManager.GetFocusedElement() is TextBox)
            focusManager.Focus(null);
    }

    // Ends the earlier connection and returns the one that holds the new connection's subscriptions.
    private protected CompositeDisposable StartConnection()
    {
        _dragSession?.Confirm();
        StopValueDrag();
        HasUnconfirmedEdit = false;
        var connection = new CompositeDisposable();
        _connection.Disposable = connection;
        return connection;
    }

    internal bool HasUnconfirmedEdit { get; private set; }

    internal Func<Control, Action, IPropertyEditorDragSession?>? OpenDragSession { get; set; }

    internal Control? ValueDragOwner => _valueDrag?.Owner;

    internal void BeginValueDrag(Control owner, IPointer pointer, Action stop)
    {
        _valueDrag = (owner, pointer, stop);
        _dragSession = OpenDragSession?.Invoke(owner, StopValueDrag);
    }

    internal void CompleteValueDrag()
    {
        _dragSession?.Confirm();
        _valueDrag = null;
    }

    // An interrupted gesture clears its state before releasing capture, which can call the pointer handlers again.
    internal void StopValueDrag()
    {
        if (_valueDrag is not { } drag)
            return;

        _valueDrag = null;
        _dragSession = null;
        HasUnconfirmedEdit = false;
        drag.Stop();
        if (drag.Pointer.Captured == drag.Owner)
            drag.Pointer.Capture(null);
    }

    private protected TEdit PreviewEdit<TEdit>(IValueEditorContext<TEdit> context, TEdit value, ValueEditRequest request)
    {
        using var drag = _dragSession?.Enter();
        HasUnconfirmedEdit = true;
        return context.PreviewEdit(value, request);
    }

    // Hands the edits this editor confirms to the context, then runs afterConfirm.
    private protected void ConfirmEdits<TEdit>(
        IValueEditorContext<TEdit> context, CompositeDisposable connection, Action? afterConfirm = null)
    {
        this.AddDisposableHandler(
                ValueConfirmedEvent,
                (s, e) =>
                {
                    if (e.Expect<TEdit>(s) is { } args)
                    {
                        HasUnconfirmedEdit = false;
                        if (_dragSession is null)
                            context.ConfirmEdit(args.OldValue, args.NewValue);
                        afterConfirm?.Invoke();
                    }
                })
            .DisposeWith(connection);
    }

    private void UpdateStyle()
    {
        PseudoClasses.Remove(":compact");
        PseudoClasses.Remove(":list-item");
        PseudoClasses.Remove(":settings");
        PseudoClasses.Remove(":field");
        switch (EditorStyle)
        {
            case PropertyEditorStyle.Compact:
                PseudoClasses.Add(":compact");
                break;

            case PropertyEditorStyle.ListItem:
                PseudoClasses.Add(":list-item");
                break;

            case PropertyEditorStyle.Settings:
                PseudoClasses.Add(":settings");
                break;

            case PropertyEditorStyle.Field:
                PseudoClasses.Add(":field");
                break;
        }
    }

    // Puts the name above the value up to a width, which is larger for a value that needs more room.
    private protected void UpdateAutoCompact(Size availableSize, double maxWidth = AutoCompactMaxWidth)
    {
        // A field has its name inside the box, so there is nothing to put above it.
        if (!double.IsInfinity(availableSize.Width) && EditorStyle != PropertyEditorStyle.Field)
        {
            if (availableSize.Width <= maxWidth)
            {
                if (!PseudoClasses.Contains(":compact"))
                {
                    PseudoClasses.Add(":compact");
                }
            }
            else
            {
                if (EditorStyle != PropertyEditorStyle.Compact)
                    PseudoClasses.Remove(":compact");
            }
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == EditorStyleProperty)
        {
            UpdateStyle();
        }
        else if (change.Property == MenuContentProperty)
        {
            if (change.OldValue is ILogical oldChild)
            {
                LogicalChildren.Remove(oldChild);
            }

            if (change.NewValue is ILogical newChild)
            {
                LogicalChildren.Add(newChild);
            }
        }
        else if (change.Property == KeyFrameIndexProperty
            || change.Property == KeyFrameCountProperty)
        {
            UpdateKeyFrameProperty();
        }
        else if (change.Property == DescriptionProperty || change.Property == HoverInfoProperty || change.Property == NameMarkProperty
            || change.Property == HeaderProperty && IsNameCut)
        {
            UpdateHeaderTooltip();
        }
    }

    // The text of a field has a menu only while it is edited, and that menu takes the focus. The box keeps it until it closes, as
    // a box without a menu drops its selection with the focus.
    private void KeepTextMenu(ContextRequestedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<TextBox>(includeSelf: true) is not { IsFocused: true, ContextFlyout: { } standard } box
            || (EditorStyle != PropertyEditorStyle.Field && TextMenu is null))
        {
            return;
        }

        FlyoutBase menu = TextMenu ?? standard;
        box.ContextFlyout = menu;
        menu.Closed += Release;
        // Something else can have taken the request.
        Dispatcher.UIThread.Post(() =>
        {
            if (!menu.IsOpen) Release(null, EventArgs.Empty);
        });

        void Release(object? sender, EventArgs args)
        {
            menu.Closed -= Release;
            box.ClearValue(ContextFlyoutProperty);
        }
    }

    // The menu for the text while it is edited, in place of the one of any text box.
    internal virtual FlyoutBase? TextMenu => null;

    // What the tooltip ends with, for a value that the field style does not show whole.
    private protected virtual string? ValueTooltip => null;

    private protected void UpdateHeaderTooltip()
    {
        string[] lines = [.. new[] { IsNameCut ? Header : null, HoverInfo ?? Description, ValueTooltip, NameMark }.OfType<string>().Where(line => line.Length > 0)];
        SetAndRaise(HeaderTooltipProperty, ref _headerTooltip, lines.Length > 0 ? string.Join('\n', lines) : null);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        _eventRevokers.Clear();
        base.OnApplyTemplate(e);
        Button? leftButton = e.NameScope.Find<Button>("PART_LeftButton");
        Button? rightButton = e.NameScope.Find<Button>("PART_RightButton");
        if (leftButton == null ^ rightButton == null)
        {
            throw new Exception("Cannot include only one of the buttons");
        }

        if (leftButton != null && rightButton != null)
        {
            leftButton.AddDisposableHandler(Button.ClickEvent, OnLeftButtonClick).DisposeWith(_eventRevokers);
            rightButton.AddDisposableHandler(Button.ClickEvent, OnRightButtonClick).DisposeWith(_eventRevokers);
        }

        ReorderHandle = e.NameScope.Find<Control>("PART_ReorderHandle");
        Button? deleteButton = e.NameScope.Find<Button>("PART_DeleteButton");
        deleteButton?.AddDisposableHandler(Button.ClickEvent, OnDeleteButtonClick).DisposeWith(_eventRevokers);
    }

    private void OnDeleteButtonClick(object? sender, RoutedEventArgs e)
    {
        DeleteRequested?.Invoke(this, e);
    }

    private void OnLeftButtonClick(object? sender, RoutedEventArgs e)
    {
        float value = MathF.Ceiling(KeyFrameIndex) - 1;
        if (0 <= value)
        {
            KeyFrameIndex = value;
        }
    }

    private void OnRightButtonClick(object? sender, RoutedEventArgs e)
    {
        float value = MathF.Floor(KeyFrameIndex) + 1;
        if (value < KeyFrameCount)
        {
            KeyFrameIndex = value;
        }
    }

    private void UpdateKeyFrameProperty()
    {
        PseudoClasses.Remove(":visible-left-button");
        PseudoClasses.Remove(":visible-right-button");
        PseudoClasses.Set(":has-keyframes", KeyFrameCount > 0);

        if (0 < KeyFrameIndex)
        {
            PseudoClasses.Add(":visible-left-button");
        }

        if (KeyFrameIndex < KeyFrameCount - 1)
        {
            PseudoClasses.Add(":visible-right-button");
        }
    }
}
