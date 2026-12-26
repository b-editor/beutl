using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Beutl.Controls.PropertyEditors;
using Beutl.Language;
using FluentAvalonia.UI.Controls.Primitives;

namespace Beutl.Editor.Components.GraphEditorTab.Views;

internal readonly record struct KeyFrameSpringValues(float Mass, float Stiffness, float Damping, float InitialVelocity);

internal sealed class KeyFrameSpringFlyout : FAPickerFlyoutBase
{
    private readonly NumericUpDown _mass;
    private readonly NumericUpDown _stiffness;
    private readonly NumericUpDown _damping;
    private readonly NumericUpDown _initialVelocity;
    private readonly StackPanel _content;
    private readonly KeyFrameSpringValues _initialValues;
    private bool _massEdited;
    private bool _stiffnessEdited;
    private bool _dampingEdited;
    private bool _initialVelocityEdited;

    public KeyFrameSpringFlyout(KeyFrameSpringValues values)
    {
        Placement = PlacementMode.Top;
        _initialValues = values;
        _mass = Number("Mass", GraphicsStrings.SpringEasing_Mass, values.Mass, 0.001f, 1e9f, 0.1m);
        _stiffness = Number("Stiffness", GraphicsStrings.SpringEasing_Stiffness, values.Stiffness, 0.001f, 1e9f, 1m);
        _damping = Number("Damping", GraphicsStrings.SpringEasing_Damping, values.Damping, 0f, 1e9f, 0.1m);
        _initialVelocity = Number(
            "InitialVelocity",
            GraphicsStrings.SpringEasing_InitialVelocity,
            values.InitialVelocity,
            -1e9f,
            1e9f,
            0.1m
        );
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 12 };
        columns.Children.Add(
            Column(GraphicsStrings.SpringEasing_Mass, _mass, GraphicsStrings.SpringEasing_Damping, _damping)
        );
        var right = Column(
            GraphicsStrings.SpringEasing_Stiffness,
            _stiffness,
            GraphicsStrings.SpringEasing_InitialVelocity,
            _initialVelocity
        );
        Grid.SetColumn(right, 1);
        columns.Children.Add(right);
        _content = new StackPanel { Spacing = 8, Children = { columns } };
        _mass.ValueChanged += (_, _) => OnFieldChanged(ref _massEdited);
        _stiffness.ValueChanged += (_, _) => OnFieldChanged(ref _stiffnessEdited);
        _damping.ValueChanged += (_, _) => OnFieldChanged(ref _dampingEdited);
        _initialVelocity.ValueChanged += (_, _) => OnFieldChanged(ref _initialVelocityEdited);
    }

    public event EventHandler<KeyFrameSpringValues>? ValuesChanged;

    public bool IsConfirmed { get; private set; }

    public bool HasMassEdit => _massEdited;

    public bool HasStiffnessEdit => _stiffnessEdited;

    public bool HasDampingEdit => _dampingEdited;

    public bool HasInitialVelocityEdit => _initialVelocityEdited;

    public KeyFrameSpringValues Values =>
        new(
            _massEdited && _mass.Value is { } mass ? (float)mass : _initialValues.Mass,
            _stiffnessEdited && _stiffness.Value is { } stiffness ? (float)stiffness : _initialValues.Stiffness,
            _dampingEdited && _damping.Value is { } damping ? (float)damping : _initialValues.Damping,
            _initialVelocityEdited && _initialVelocity.Value is { } initialVelocity
                ? (float)initialVelocity
                : _initialValues.InitialVelocity
        );

    private void OnFieldChanged(ref bool edited)
    {
        if (!IsOpen)
            return;
        edited = true;
        ValuesChanged?.Invoke(this, Values);
    }

    protected override Control CreatePresenter()
    {
        var presenter = new DraggablePickerFlyoutPresenter
        {
            Width = 320,
            Padding = new Thickness(8, 40, 8, 4),
            ShowHideButtons = true,
            Content = _content,
        };
        presenter.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<Panel>("DragArea") is { } header)
                header.Children.Add(
                    new TextBlock
                    {
                        Text = Strings.GraphSpring,
                        FontWeight = FontWeight.SemiBold,
                        Margin = new Thickness(8, 0, 40, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        IsHitTestVisible = false,
                    }
                );
            if (e.NameScope.Find<Button>("CloseButton") is { } close)
                close.IsVisible = true;
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(
            presenter,
            Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        );
        presenter.Confirmed += (_, _) => OnConfirmed();
        presenter.Dismissed += (_, _) => Hide();
        presenter.CloseClicked += (_, _) => Hide();
        presenter.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape)
                return;
            e.Handled = true;
            Hide();
        };
        return presenter;
    }

    protected override void OnConfirmed()
    {
        if (!IsOpen)
            return;
        IsConfirmed = true;
        Hide();
    }

    private static StackPanel Column(
        string firstLabel,
        NumericUpDown first,
        string secondLabel,
        NumericUpDown second
    ) =>
        new()
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = firstLabel, TextWrapping = TextWrapping.Wrap },
                first,
                new TextBlock { Text = secondLabel, TextWrapping = TextWrapping.Wrap },
                second,
            },
        };

    private static NumericUpDown Number(string name, string label, float value, float min, float max, decimal increment)
    {
        var number = new NumericUpDown
        {
            Name = name,
            Value = (decimal)Math.Clamp(value, min, max),
            Minimum = (decimal)min,
            Maximum = (decimal)max,
            Increment = increment,
            FormatString = "0.###",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(number, label);
        return number;
    }
}
