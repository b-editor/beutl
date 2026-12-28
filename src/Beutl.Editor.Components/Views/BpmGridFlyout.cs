using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.ProjectSystem;
using FluentAvalonia.UI.Controls.Primitives;

namespace Beutl.Editor.Components.Views;

public sealed partial class BpmGridFlyout : FAPickerFlyoutBase
{
    private BooleanEditor? _enabledField;
    private NumberSliderEditor<decimal>? _bpmField;
    private ComboBox? _subdivisionCombo;
    private NumberSliderEditor<decimal>? _offsetField;
    private BpmGridOptions _initialOptions;

    public static readonly StyledProperty<decimal> BpmProperty =
        AvaloniaProperty.Register<BpmGridFlyout, decimal>(nameof(Bpm), 120m);

    [GeneratedStyledProperty]
    public partial bool IsEnabledChecked { get; set; }

    public decimal Bpm
    {
        get => GetValue(BpmProperty);
        set => SetValue(BpmProperty, value);
    }

    [GeneratedStyledProperty(DefaultValue = 4)]
    public partial int Subdivisions { get; set; }

    [GeneratedStyledProperty]
    public partial decimal OffsetSeconds { get; set; }

    public event EventHandler<BpmGridOptions>? OptionsChanged;

    // The grid flyout and the BPM estimate flyout share these fields, so both keep the same limits.
    internal static NumberSliderEditor<decimal> CreateBpmField(decimal value)
        => PopupFields.CreateNumber(Strings.BpmValue, value, 1m, 999m, 1m, "0.0#");

    internal static NumberSliderEditor<decimal> CreateOffsetField(decimal value)
        => PopupFields.CreateNumber(Strings.BpmOffset, value, 0m, 600m, 0.01m, "F3");

    protected override Control CreatePresenter()
    {
        _enabledField = new BooleanEditor
        {
            EditorStyle = PropertyEditorStyle.Field,
            Header = Strings.ShowBpmGrid,
            Value = IsEnabledChecked,
        };
        _enabledField.ValueConfirmed += (_, _) => RaiseOptionsChanged();

        _bpmField = CreateBpmField(Bpm);
        _bpmField.ValueChanged += (_, _) => RaiseOptionsChanged();

        _subdivisionCombo = new ComboBox
        {
            ItemsSource = new[] { 1, 2, 3, 4, 6, 8 },
            SelectedItem = Subdivisions,
        };
        _subdivisionCombo.SelectionChanged += (_, _) => RaiseOptionsChanged();

        _offsetField = CreateOffsetField(OffsetSeconds);
        _offsetField.ValueChanged += (_, _) => RaiseOptionsChanged();

        var pfp = new DraggablePickerFlyoutPresenter
        {
            // The label of the menu, whose ellipsis stands for this popup.
            Title = Strings.BpmGrid.TrimEnd('…'),
            Width = 300,
            ShowHideButtons = true,
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    _enabledField,
                    _bpmField,
                    PopupFields.CreateChoice(Strings.BeatSubdivisions, _subdivisionCombo),
                    _offsetField,
                }
            },
        };
        pfp.Confirmed += (_, _) => OnConfirmed();
        pfp.Dismissed += (_, _) => OnDismissed();

        return pfp;
    }

    protected override void OnOpening(CancelEventArgs args)
    {
        base.OnOpening(args);
        _initialOptions = CurrentOptions();

        if (_enabledField != null)
            _enabledField.Value = IsEnabledChecked;
        if (_bpmField != null)
            _bpmField.Value = Bpm;
        if (_subdivisionCombo != null)
            _subdivisionCombo.SelectedItem = Subdivisions;
        if (_offsetField != null)
            _offsetField.Value = OffsetSeconds;
    }

    protected override void OnConfirmed()
    {
        if (!PopupFields.CanConfirm(Popup.Child!)) return;

        SyncPropertiesFromControls();
        Hide();
    }

    private void OnDismissed()
    {
        IsEnabledChecked = _initialOptions.IsEnabled;
        Bpm = (decimal)_initialOptions.Bpm;
        Subdivisions = _initialOptions.Subdivisions;
        OffsetSeconds = (decimal)_initialOptions.Offset.ToSeconds();
        OptionsChanged?.Invoke(this, _initialOptions);
        Hide();
    }

    private void SyncPropertiesFromControls()
    {
        if (_enabledField != null)
            IsEnabledChecked = _enabledField.Value;
        if (_bpmField != null)
            Bpm = _bpmField.Value;
        if (_subdivisionCombo?.SelectedItem is int sub)
            Subdivisions = sub;
        if (_offsetField != null)
            OffsetSeconds = _offsetField.Value;
    }

    private void RaiseOptionsChanged()
    {
        SyncPropertiesFromControls();
        var options = CurrentOptions();
        OptionsChanged?.Invoke(this, options);
    }

    private BpmGridOptions CurrentOptions()
    {
        return new BpmGridOptions(
            (double)Bpm,
            Subdivisions,
            MediaTime.FromSeconds((double)OffsetSeconds),
            IsEnabledChecked);
    }
}
