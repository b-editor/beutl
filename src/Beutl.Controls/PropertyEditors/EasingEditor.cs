using System.Reactive.Disposables;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Interactivity;
using Beutl.Animation.Easings;
using Beutl.Extensibility;
using Beutl.Reactive;

namespace Beutl.Controls.PropertyEditors;

public sealed class EasingItem
{
    private readonly Func<Easing>? _createInstance;

    // The preview defaults to a new instance; a type whose default is uninformative
    // (a spline starts out linear) can pass a representative curve instead.
    public EasingItem(string? displayName, string? description, Type type, Easing? preview = null)
        : this(displayName, description, type, preview, null)
    {
    }

    public EasingItem(
        string? displayName,
        string? description,
        Type type,
        Easing? preview,
        Func<Easing>? createInstance)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (!type.IsAssignableTo(typeof(Easing))
            || type.IsAbstract
            || (createInstance == null && type.GetConstructor(Type.EmptyTypes) == null))
        {
            throw new ArgumentException(
                "The type must be a concrete Easing with a public parameterless constructor, or provide an instance factory.",
                nameof(type));
        }

        DisplayName = displayName ?? type.Name;
        Description = description;
        Type = type;
        _createInstance = createInstance;
        Preview = preview ?? CreateInstance();
    }

    public string DisplayName { get; }

    public string? Description { get; }

    public Type Type { get; }

    public Easing Preview { get; }

    // Whether it is one of several that an extension registered for a type, with values of its own.
    internal bool IsPreset => _createInstance != null;

    public Easing CreateInstance() => _createInstance != null ? _createInstance() : (Easing)Activator.CreateInstance(Type)!;
}

// The name of an easing, which opens the list of them, above its curve and the values of a spring.
public partial class EasingEditor : PropertyEditor, IValueEditorControl<Easing?>
{
    private readonly CompositeDisposable _templateDisposables = [];
    private Button? _pickerButton;
    private EasingPicker? _picker;
    private Flyout? _pickerWindow;
    private Panel? _springPanel;
    private NumberEditor<float>? _springMassEditor;
    private NumberEditor<float>? _springStiffnessEditor;
    private NumberEditor<float>? _springDampingEditor;
    private NumberEditor<float>? _springInitialVelocityEditor;
    private SpringEasing? _observedSpring;
    // The spring as it was before the current panel edit began, so a confirmed edit can name it as the old value.
    private SpringEasing? _springEditOrigin;
    // The copy written by a panel preview, so Value changes from that copy keep _springEditOrigin.
    private SpringEasing? _springPreview;
    private EasingItem? _selectedItem;
    private Easing? _selectedValue;

    [GeneratedStyledProperty(DefaultBindingMode = BindingMode.TwoWay)]
    public partial Easing? Value { get; set; }

    [GeneratedStyledProperty]
    public partial IReadOnlyList<EasingItem>? Items { get; set; }

    // The easing as the button names and draws it, also one that is not among the items, as of an extension that was unloaded.
    internal EasingItem? ShownItem
    {
        get;
        private set
        {
            field = value;
            _pickerButton?.Content = value;
        }
    }

    // The item that the value is of, or null for one that none offers.
    private protected EasingItem? SelectedItem => _selectedItem;

    // The list while it is open.
    internal EasingPicker? OpenPicker => _pickerWindow is { IsOpen: true } ? _picker : null;

    public void Connect(IValueEditorContext<Easing?> context) => ConnectValue(context, ValueProperty);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        _templateDisposables.Clear();
        ObserveSpring(null);
        base.OnApplyTemplate(e);

        _pickerButton = e.NameScope.Find<Button>("PART_PickerButton");
        _pickerButton?.AddDisposableHandler(Button.ClickEvent, OnPickerButtonClick)
            .DisposeWith(_templateDisposables);

        if (e.NameScope.Find<EasingCurveEditor>("PART_CurveEditor") is { } curveEditor)
        {
            curveEditor.Editing += OnCurveEditing;
            curveEditor.Edited += OnCurveEdited;
            Disposable.Create(() =>
                {
                    curveEditor.Editing -= OnCurveEditing;
                    curveEditor.Edited -= OnCurveEdited;
                })
                .DisposeWith(_templateDisposables);
        }

        _springPanel = e.NameScope.Find<Panel>("PART_SpringPanel");
        _springMassEditor = e.NameScope.Find<NumberEditor<float>>("PART_SpringMassEditor");
        _springStiffnessEditor = e.NameScope.Find<NumberEditor<float>>("PART_SpringStiffnessEditor");
        _springDampingEditor = e.NameScope.Find<NumberEditor<float>>("PART_SpringDampingEditor");
        _springInitialVelocityEditor = e.NameScope.Find<NumberEditor<float>>("PART_SpringInitialVelocityEditor");
        foreach ((NumberEditor<float>? editor, _) in SpringEditors())
        {
            if (editor == null) continue;
            editor.ConfirmPreviewedValue = true;
            editor.AddDisposableHandler(ValueChangedEvent, OnSpringEditorPreview)
                .DisposeWith(_templateDisposables);
            editor.AddDisposableHandler(ValueConfirmedEvent, OnSpringEditorConfirmed)
                .DisposeWith(_templateDisposables);
        }

        SyncSelection();
        ObserveSpring(VisualRoot is not null ? Value as SpringEasing : null);
        UpdateSpringPanel();
    }

    private protected IEnumerable<(NumberEditor<float>? Editor, string Parameter)> SpringEditors()
    {
        yield return (_springMassEditor, nameof(SpringEasing.Mass));
        yield return (_springStiffnessEditor, nameof(SpringEasing.Stiffness));
        yield return (_springDampingEditor, nameof(SpringEasing.Damping));
        yield return (_springInitialVelocityEditor, nameof(SpringEasing.InitialVelocity));
    }

    // A panel edit replaces the spring with a copy carrying the new parameter, as a curve drag
    // replaces a spline, so the confirming pipeline records it whatever property holds the easing.
    // In-place parameter changes (from the operation observer's side) still arrive through Changed.
    private void OnSpringEditorPreview(object? sender, PropertyEditorValueChangedEventArgs e)
    {
        if (e.Expect<float>(sender) is not { } args) return;
        e.Handled = true;
        if (Value is not SpringEasing spring || IsReadOnly) return;
        if (SpringParameterOf(sender) is not { } parameter) return;

        if (!TryReplaceSpring(spring, parameter, args.NewValue, out SpringEasing? copy))
        {
            SyncSpringEditors();
            return;
        }

        if (copy.ValuesEqual(spring)) return;

        _springEditOrigin ??= spring;
        _springPreview = copy;
        try
        {
            Value = copy;
            RaiseEvent(new PropertyEditorValueChangedEventArgs<Easing?>(copy, spring, ValueChangedEvent));
        }
        finally
        {
            _springPreview = null;
        }
    }

    private void OnSpringEditorConfirmed(object? sender, PropertyEditorValueChangedEventArgs e)
    {
        if (e.Expect<float>(sender) is not { } args) return;
        e.Handled = true;
        if (Value is not SpringEasing spring || IsReadOnly) return;
        if (SpringParameterOf(sender) is not { } parameter) return;

        SpringEasing origin = _springEditOrigin ?? spring;
        _springEditOrigin = null;

        // A confirmation without a preview (a wheel step) still has to land on the spring.
        if (spring.TryGetParameter(parameter, out float current) && current != args.NewValue)
        {
            if (!TryReplaceSpring(spring, parameter, args.NewValue, out SpringEasing? copy))
            {
                SyncSpringEditors();
                if (spring.ValuesEqual(origin))
                {
                    return;
                }
            }
            else
            {
                spring = copy;
                Value = copy;
            }
        }

        if (spring.ValuesEqual(origin))
        {
            // The edit ended where it began: put the original instance back and confirm that, so
            // the pipeline drops the pending previews instead of recording them.
            spring = origin;
            Value = origin;
        }

        RaiseEvent(new PropertyEditorValueChangedEventArgs<Easing?>(spring, origin, ValueConfirmedEvent));
    }

    private static bool TryReplaceSpring(SpringEasing spring, string parameter, float value, out SpringEasing copy)
    {
        copy = (SpringEasing)spring.Copy();
        try
        {
            return copy.TrySetParameter(parameter, value);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private string? SpringParameterOf(object? sender)
        => ReferenceEquals(sender, _springMassEditor) ? nameof(SpringEasing.Mass)
            : ReferenceEquals(sender, _springStiffnessEditor) ? nameof(SpringEasing.Stiffness)
            : ReferenceEquals(sender, _springDampingEditor) ? nameof(SpringEasing.Damping)
            : ReferenceEquals(sender, _springInitialVelocityEditor) ? nameof(SpringEasing.InitialVelocity)
            : null;

    private void ObserveSpring(SpringEasing? spring)
    {
        if (ReferenceEquals(_observedSpring, spring)) return;

        if (_observedSpring != null)
        {
            _observedSpring.Changed -= OnSpringChanged;
        }

        _observedSpring = spring;
        if (spring != null)
        {
            spring.Changed += OnSpringChanged;
        }
    }

    private void OnSpringChanged(object? sender, EventArgs e)
    {
        SyncSpringEditors();
        SyncSelection();
    }

    private void SyncSpringEditors()
    {
        if (Value is not SpringEasing spring)
        {
            ObserveSpring(null);
            return;
        }

        if (_springMassEditor != null) _springMassEditor.Value = spring.Mass;
        if (_springStiffnessEditor != null) _springStiffnessEditor.Value = spring.Stiffness;
        if (_springDampingEditor != null) _springDampingEditor.Value = spring.Damping;
        if (_springInitialVelocityEditor != null) _springInitialVelocityEditor.Value = spring.InitialVelocity;
    }

    private void UpdateSpringPanel()
    {
        if (_springPanel == null) return;

        _springPanel.IsVisible = Value is SpringEasing;
        _springPanel.IsEnabled = !IsReadOnly;
        if (_springPanel.IsVisible)
        {
            SyncSpringEditors();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Size measured = base.MeasureOverride(availableSize);
        UpdateAutoCompact(availableSize);
        return measured;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ObserveSpring(Value as SpringEasing);
        SyncSpringEditors();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ObserveSpring(null);
        _pickerWindow?.Hide();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty || change.Property == ItemsProperty)
        {
            SyncSelection();
        }

        if (change.Property == ValueProperty)
        {
            if (Value is not SpringEasing
                || (_springPreview is null && !ReferenceEquals(Value, _springEditOrigin)))
            {
                _springEditOrigin = null;
            }

            ObserveSpring(VisualRoot is not null ? Value as SpringEasing : null);
        }

        if (change.Property == ValueProperty || change.Property == IsReadOnlyProperty)
        {
            UpdateSpringPanel();
            _picker?.Value = Value;
            _picker?.IsReadOnly = IsReadOnly;
        }
    }

    private void SyncSelection()
    {
        _selectedItem = FindItem();
        _selectedValue = _selectedItem is null ? null : Value;
        ShownItem = Value is { } value
            ? new EasingItem(
                _selectedItem?.DisplayName ?? TypeDisplayHelpers.GetLocalizedName(value.GetType()),
                _selectedItem?.Description, value.GetType(), value, () => value)
            : null;
        OnSelectionSynced();
    }

    private protected virtual void OnSelectionSynced()
    {
    }

    private EasingItem? FindItem()
    {
        if (Items is not { } items || Value is not { } value) return null;

        // The item that was picked wins over the first one of its type.
        if (_selectedItem is { } picked && ReferenceEquals(value, _selectedValue) && items.Contains(picked)) return picked;

        // A spline that goes straight is what a keyframe starts with, and not one that somebody chose.
        if (EasingFamilies.IsStraightSpline(value) && items.FirstOrDefault(item => item.Type == typeof(LinearEasing)) is { } linear)
            return linear;

        return items.FirstOrDefault(item => item.Type == value.GetType());
    }

    // Takes what item offers.
    private protected void Choose(EasingItem item, Easing newValue)
    {
        Easing? oldValue = Value;
        _selectedItem = item;
        _selectedValue = newValue;
        Value = newValue;
        RaiseEvent(new PropertyEditorValueChangedEventArgs<Easing?>(newValue, oldValue, ValueConfirmedEvent));
    }

    private void OnPickerButtonClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Control button || _pickerWindow is { IsOpen: true }) return;

        var picker = new EasingPicker { Items = Items, Value = Value, IsReadOnly = IsReadOnly, Width = EasingPicker.UsualWidth };
        // The list edits what this does, with the same steps. What it raises would otherwise go on to this through the popup.
        picker.ValueChanged += (_, args) => Forward(args, ValueChangedEvent);
        picker.ValueConfirmed += (_, args) => Forward(args, ValueConfirmedEvent);
        var window = new Flyout { Content = picker, Placement = PlacementMode.BottomEdgeAlignedRight };
        window.Closed += (_, _) =>
        {
            if (_pickerWindow != window) return;

            _pickerWindow = null;
            _picker = null;
        };
        _picker = picker;
        _pickerWindow = window;
        window.ShowAt(button);

        void Forward(PropertyEditorValueChangedEventArgs e, RoutedEvent<PropertyEditorValueChangedEventArgs> routedEvent)
        {
            e.Handled = true;
            if (e is not PropertyEditorValueChangedEventArgs<Easing?> args) return;

            _selectedItem = picker.SelectedItem;
            _selectedValue = args.NewValue;
            Value = args.NewValue;
            RaiseEvent(new PropertyEditorValueChangedEventArgs<Easing?>(args.NewValue, args.OldValue, routedEvent));
            // The value can have been turned down or changed.
            picker.Value = Value;
        }
    }

    private void OnCurveEditing(object? sender, EasingCurveEditedEventArgs e)
    {
        Value = e.NewValue;
        RaiseEvent(new PropertyEditorValueChangedEventArgs<Easing?>(e.NewValue, e.OldValue, ValueChangedEvent));
    }

    private void OnCurveEdited(object? sender, EasingCurveEditedEventArgs e)
    {
        Value = e.NewValue;
        RaiseEvent(new PropertyEditorValueChangedEventArgs<Easing?>(e.NewValue, e.OldValue, ValueConfirmedEvent));
    }
}
