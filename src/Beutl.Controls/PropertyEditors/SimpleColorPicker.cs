using System.Reactive.Disposables;

using Avalonia;

using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

using Beutl.Reactive;

using FluentAvalonia.Core;
using FluentAvalonia.UI.Media;

namespace Beutl.Controls.PropertyEditors;

public enum SimpleColorPickerInputType
{
    Hex,
    Rgb,
    Hsv
}

[PseudoClasses(":details")]
public partial class SimpleColorPicker : TemplatedControl
{
    private readonly CompositeDisposable _disposables = [];
    private ColorSpectrum? _spectrum;
    private ColorSpectrum? _ringSpectrum;
    private ColorPreviewer? _previewer;
    private ColorSlider? _thirdComponentSlider;
    private ColorSlider? _spectrumAlphaSlider;
    private ColorSlider? _component1Slider, _component2Slider, _component3Slider;
    private ComboBox? _colorType;
    private ToggleButton? _dropperButton;
    private ToggleButton? _detailsButton;
    private ToggleButton? _spectrumShapeButton;
    private ColorComponentsEditor? _componentsBox;
    private TextBox? _hexBox;
    private TextBox? _opacityBox;
    private bool _ignoreColorChange;
    private bool _hexTyped;
    private Color2 _oldColor;
    private CancellationTokenSource? _cts;
    private readonly ColorPartPress _press;
    private bool _opacityEdited;
    private Color2 _opacityOldColor;

    public static readonly StyledProperty<Color2> ColorProperty =
        AvaloniaProperty.Register<SimpleColorPicker, Color2>(
            nameof(Color), Colors.Red, defaultBindingMode: BindingMode.TwoWay);

    public SimpleColorPicker()
    {
        _press = new ColorPartPress(this, () => _oldColor = Color, ConfirmPress);
    }

    public event TypedEventHandler<SimpleColorPicker, (Color2 OldValue, Color2 NewValue)>? ColorChanged;

    public event TypedEventHandler<SimpleColorPicker, (Color2 OldValue, Color2 NewValue)>? ColorConfirmed;

    public Color2 Color
    {
        get => GetValue(ColorProperty);
        set => SetValue(ColorProperty, value);
    }

    [GeneratedStyledProperty]
    public partial SimpleColorPickerInputType InputType { get; set; }

    // False keeps every color opaque, as a layer's label needs, and the theme hides the opacity.
    [GeneratedStyledProperty(DefaultValue = true)]
    public partial bool IsAlphaEnabled { get; set; }

    // Whether a spectrum, slider or previewer is being dragged.
    public bool IsDragging => _press.IsPressed;

    // Ends the drag in progress without ColorConfirmed, for a host that ended the gesture itself.
    public void StopDrag() => _press.Stop();

    // Applies a color picked elsewhere, as from a palette, as one confirmed edit. The picker shows it too, so that
    // a drag that follows starts from it.
    public void SetColor(Color2 value)
    {
        Color2 oldValue = Color;
        value = CoerceAlpha(value);
        UpdateColor(value);
        ColorConfirmed?.Invoke(this, (oldValue, value));
    }

    private Color2 CoerceAlpha(Color2 color)
    {
        return IsAlphaEnabled || color.A == 255 ? color : color.WithAlpha(255);
    }

    private ColorSlider?[] GetColorSliders() => [
        _thirdComponentSlider,
        _spectrumAlphaSlider,
        _component1Slider,
        _component2Slider,
        _component3Slider];

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        UnregisterEvents();

        base.OnApplyTemplate(e);
        FindTemplateParts(e.NameScope);
        RegisterEvents();

        UpdateColor(Color);
        OnInputTypeChanged();
    }

    private void FindTemplateParts(INameScope nameScope)
    {
        _spectrum = nameScope.Find<ColorSpectrum>("Spectrum");
        _ringSpectrum = nameScope.Find<ColorSpectrum>("RingSpectrum");
        _previewer = nameScope.Find<ColorPreviewer>("Previewer");
        _thirdComponentSlider = nameScope.Find<ColorSlider>("ThirdComponentSlider");
        _spectrumAlphaSlider = nameScope.Find<ColorSlider>("SpectrumAlphaSlider");
        _component1Slider = nameScope.Find<ColorSlider>("Component1Slider");
        _component2Slider = nameScope.Find<ColorSlider>("Component2Slider");
        _component3Slider = nameScope.Find<ColorSlider>("Component3Slider");

        _colorType = nameScope.Find<ComboBox>("ColorType");
        _dropperButton = nameScope.Find<ToggleButton>("ColorDropperButton");
        _detailsButton = nameScope.Find<ToggleButton>("ToggleDetailsButton");
        _spectrumShapeButton = nameScope.Find<ToggleButton>("ToggleSpectrumShapeButton");
        _componentsBox = nameScope.Find<ColorComponentsEditor>("ColorComponentsBox");
        _hexBox = nameScope.Find<TextBox>("HexBox");
        _opacityBox = nameScope.Find<TextBox>("OpacityBox");
    }

    private void RegisterEvents()
    {
        if (_spectrum != null)
        {
            _spectrum.ColorChanged += OnSpectrumColorChanged;
            _press.Add(_spectrum);
        }
        if (_ringSpectrum != null)
        {
            _ringSpectrum.ColorChanged += OnSpectrumColorChanged;
            _press.Add(_ringSpectrum);
        }
        if (_previewer != null)
        {
            _previewer.ColorChanged += OnSpectrumColorChanged;
            _press.Add(_previewer);
        }

        foreach (ColorSlider? item in GetColorSliders())
        {
            if (item != null)
            {
                item.ColorChanged += OnColorSliderColorChanged;
                _press.Add(item);
            }
        }

        if (_componentsBox != null)
        {
            _componentsBox.ValueChanged += OnComponentsBoxValueChanged;
            _componentsBox.ValueConfirmed += OnComponentsBoxValueConfirmed;
        }

        if (_hexBox != null)
        {
            _hexBox.LostFocus += OnHexBoxLostFocus;
            _hexBox.GotFocus += OnHexBoxGotFocus;
            _hexBox.GetPropertyChangedObservable(TextBox.TextProperty)
                .Subscribe(OnHexBoxTextChanged)
                .DisposeWith(_disposables);
        }

        _opacityBox?.GetPropertyChangedObservable(TextBox.TextProperty)
            .Subscribe(OnOpacityBoxTextChanged)
            .DisposeWith(_disposables);

        _opacityBox?.AddDisposableHandler(GotFocusEvent, OnOpacityBoxGotFocus)
            .DisposeWith(_disposables);

        _opacityBox?.AddDisposableHandler(LostFocusEvent, OnOpacityBoxLostFocus)
            .DisposeWith(_disposables);

        _opacityBox?.AddDisposableHandler(PointerWheelChangedEvent, OnOpacityBoxPointerWheelChanged, RoutingStrategies.Tunnel)
            .DisposeWith(_disposables);

        _colorType?.GetPropertyChangedObservable(SelectingItemsControl.SelectedIndexProperty)
            .Subscribe(_ => OnColorTypeChanged())
            .DisposeWith(_disposables);

        if (ColorDropper.IsSupported && _dropperButton != null)
        {
            _dropperButton.AddDisposableHandler(Button.ClickEvent, OnDropperButtonClick)
                .DisposeWith(_disposables);

            _dropperButton.IsVisible = true;
        }
        if (_detailsButton != null)
        {
            _detailsButton.GetObservable(ToggleButton.IsCheckedProperty)
                .Subscribe(OnToggleDetailsButtonIsCheckedChanged)
                .DisposeWith(_disposables);
        }

        if (_spectrumShapeButton != null)
        {
            _spectrumShapeButton.GetObservable(ToggleButton.IsCheckedProperty)
                .Subscribe(OnToggleSpectrumShapeButtonIsCheckedChanged)
                .DisposeWith(_disposables);
        }
    }

    private void OnComponentsBoxValueConfirmed(object? sender, PropertyEditorValueChangedEventArgs e)
    {
        if (_componentsBox != null)
        {
            // The components leave the opacity as it is, which only the opacity box edits.
            Color2 ToColor2((int, int, int) tuple)
            {
                if (_componentsBox.Rgb)
                {
                    return Color2.FromRGB((byte)tuple.Item1, (byte)tuple.Item2, (byte)tuple.Item3).WithAlphaf(Color.Af);
                }
                else
                {
                    return Color2.FromHSV(tuple.Item1, tuple.Item2, tuple.Item3).WithAlphaf(Color.Af);
                }
            }

            if (e is PropertyEditorValueChangedEventArgs<(int, int, int)> ee)
            {
                (int, int, int) oldValue = ee.OldValue;
                (int, int, int) newValue = ee.NewValue;
                ColorConfirmed?.Invoke(this, (ToColor2(oldValue), ToColor2(newValue)));
            }
        }
    }

    private void OnComponentsBoxValueChanged(object? sender, PropertyEditorValueChangedEventArgs e)
    {
        if (_componentsBox != null)
        {
            UpdateColor(_componentsBox.Color, ignoreComponents: true);
        }
    }

    private void ConfirmPress()
    {
        Color2 color = Color.ToRGB();
        Color2 oldColor = _oldColor.ToRGB();
        if (oldColor != color)
        {
            ColorConfirmed?.Invoke(this, (oldColor, color));
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ColorProperty)
        {
            UpdateColor(Color);
        }
        else if (change.Property == InputTypeProperty)
        {
            OnInputTypeChanged();
        }
        else if (change.Property == IsAlphaEnabledProperty)
        {
            UpdateColor(Color);
        }
    }

    private async void OnDropperButtonClick(object? sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        if (_dropperButton != null && _dropperButton.IsChecked == true)
        {
            var toplevel = TopLevel.GetTopLevel(this) as Window;
            if (toplevel != null)
                toplevel.Topmost = true;

            try
            {
                (Color2 color, int x, int y) = await ColorDropper.Run(_cts.Token);
                Point clientPoint = _dropperButton.PointToClient(new(x, y));
                if (!new Rect(_dropperButton.Bounds.Size).Contains(clientPoint))
                {
                    Color2 oldColor = Color;
                    UpdateColor(color);
                    ColorConfirmed?.Invoke(this, (oldColor, color));
                    _dropperButton.IsChecked = false;
                }
            }
            catch
            {
                _dropperButton.IsChecked = false;
            }
            finally
            {
                if (toplevel != null)
                    toplevel.Topmost = false;
            }
        }
    }

    private void OnToggleDetailsButtonIsCheckedChanged(bool? value)
    {
        PseudoClasses.Set(":details", value == true);

        if (_spectrum != null && _ringSpectrum != null && _previewer != null)
        {
            if (value != true)
            {
                OnToggleSpectrumShapeButtonIsCheckedChanged(_spectrumShapeButton?.IsChecked);
            }
            else
            {
                _spectrum.IsVisible = _ringSpectrum.IsVisible = false;
            }

            _previewer.IsVisible = value == true;
        }
    }

    private void OnToggleSpectrumShapeButtonIsCheckedChanged(bool? value)
    {
        if (_spectrum != null && _ringSpectrum != null && _thirdComponentSlider != null)
        {
            _ringSpectrum.IsVisible = value == true;
            _spectrum.IsVisible = value != true;

            _thirdComponentSlider.ColorComponent = value == true
                ? _ringSpectrum.ThirdComponent
                : _spectrum.ThirdComponent;
        }
    }

    private void OnColorTypeChanged()
    {
        if (_colorType != null)
        {
            InputType = _colorType.SelectedIndex switch
            {
                1 => SimpleColorPickerInputType.Rgb,
                2 => SimpleColorPickerInputType.Hsv,
                _ => SimpleColorPickerInputType.Hex,
            };
        }
    }

    private void OnInputTypeChanged()
    {
        int index = InputType switch
        {
            SimpleColorPickerInputType.Hex => 0,
            SimpleColorPickerInputType.Rgb => 1,
            SimpleColorPickerInputType.Hsv => 2,
            _ => 0,
        };

        if (_colorType != null)
        {
            _colorType.SelectedIndex = index;
        }

        if (index is 1 or 2)
        {
            if (_componentsBox != null)
            {
                _componentsBox.IsVisible = true;
                _componentsBox.Rgb = InputType == SimpleColorPickerInputType.Rgb;
            }

            if (_hexBox != null)
            {
                _hexBox.IsVisible = false;
            }
        }
        else
        {
            if (_componentsBox != null)
            {
                _componentsBox.IsVisible = false;
            }

            if (_hexBox != null)
            {
                _hexBox.IsVisible = true;
            }
        }
    }

    private void OnOpacityBoxPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_opacityBox != null
            && !DataValidationErrors.GetHasErrors(_opacityBox)
            && _opacityBox.IsKeyboardFocusWithin
            && TryParseOpacity(_opacityBox.Text, out float value))
        {
            float delta = 10;
            var wheelDelta = e.Delta.Y;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                delta = 1;
                wheelDelta = -e.Delta.X;
            }

            value = wheelDelta switch
            {
                < 0 => value - delta,
                > 0 => value + delta,
                _ => value
            };

            _opacityEdited = true;
            UpdateColor(Color.WithAlphaf(value / 100f));

            e.Handled = true;
        }
    }

    private static bool TryParseOpacity(string? s, out float r)
    {
        if (!RelativeUnitParser.TryStripPercentUnits(s, out string expression, out _))
        {
            r = 0;
            return false;
        }

        return NumberEditorHelper.TryParse(expression, out r);
    }

    private void OnOpacityBoxGotFocus(object? sender, FocusChangedEventArgs e)
    {
        _opacityOldColor = Color;
        _opacityEdited = false;
    }

    private void OnOpacityBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_opacityBox != null && !_ignoreColorChange && !DataValidationErrors.GetHasErrors(_opacityBox))
        {
            try
            {
                _ignoreColorChange = true;
                _opacityBox.Text = Color.Af.ToString("P0");
            }
            finally
            {
                _ignoreColorChange = false;
            }
        }

        ConfirmOpacity();
    }

    // Typing or the wheel in the opacity box only previewed it; leaving the box confirms it, as the other boxes do.
    private void ConfirmOpacity()
    {
        if (!_opacityEdited)
            return;

        _opacityEdited = false;
        ColorConfirmed?.Invoke(this, (_opacityOldColor, Color));
    }

    private void OnOpacityBoxTextChanged(AvaloniaPropertyChangedEventArgs args)
    {
        if (_opacityBox != null && !_ignoreColorChange)
        {
            if (TryParseOpacity(_opacityBox.Text, out float f))
            {
                DataValidationErrors.ClearErrors(_opacityBox);
                _opacityEdited = true;
                UpdateColor(Color.WithAlphaf(f / 100f), ignoreOpacity: _opacityBox.IsKeyboardFocusWithin || (f >= 0 && f <= 100));
            }
            else
            {
                DataValidationErrors.SetErrors(_opacityBox, DataValidationMessages.InvalidString);
            }
        }
    }

    private void OnHexBoxGotFocus(object? sender, FocusChangedEventArgs e)
    {
        _oldColor = Color;
        _hexTyped = false;
    }

    // Only typing confirms: reading back the six digits the box shows would round the color.
    private void OnHexBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_hexTyped
            && _hexBox != null
            && TryParseHex(_hexBox.Text, out Color2 color))
        {
            ColorConfirmed?.Invoke(this, (_oldColor, CoerceAlpha(color)));
        }

        _hexTyped = false;
    }

    private void OnHexBoxTextChanged(AvaloniaPropertyChangedEventArgs args)
    {
        if (_hexBox != null)
        {
            if (TryParseHex(_hexBox.Text, out Color2 color))
            {
                _hexTyped |= !_ignoreColorChange;
                UpdateColor(color, ignoreHex: true);
            }
            else
            {
                DataValidationErrors.SetErrors(_hexBox, DataValidationMessages.InvalidString);
            }
        }
    }

    // The box shows no opacity, so its color keeps the picker's unless the text gives one: #AARRGGBB or rgb(r, g, b, a).
    private bool TryParseHex(string? text, out Color2 color)
    {
        if (text is null || !Color2.TryParse(text, out color))
        {
            color = default;
            return false;
        }

        bool givesAlpha = text.StartsWith('#') ? text.Length == 9 : text.Count(c => c == ',') == 3;
        if (!givesAlpha)
            color = color.WithAlphaf(Color.Af);

        return true;
    }

    private void OnColorSliderColorChanged(object? sender, ColorChangedEventArgs args)
    {
        if (_ignoreColorChange) return;

        Color2 newColor = args.NewColor;
        if (sender is ColorSlider { ColorModel: ColorModel.Hsva } slider)
        {
            HsvColor hsv = slider.HsvColor;
            Color2 oldColor = Color;
            newColor = Color2.FromHSVf((float)hsv.H, (float)hsv.S, (float)hsv.V, Color.Af);

            if (slider is { ColorComponent: Avalonia.Controls.ColorComponent.Component3 })
            {
                newColor = Color2.FromHSV(oldColor.Hue, oldColor.Saturation, newColor.Value, Color.A);
            }
            else if (slider is { ColorComponent: Avalonia.Controls.ColorComponent.Component2 })
            {
                newColor = Color2.FromHSV(oldColor.Hue, newColor.Saturation, oldColor.Value, Color.A);
            }
            else if (slider is { ColorComponent: Avalonia.Controls.ColorComponent.Component1 })
            {
                newColor = Color2.FromHSV(newColor.Hue, oldColor.Saturation, oldColor.Value, Color.A);
            }
        }

        UpdateColor(newColor);
    }

    private void OnSpectrumColorChanged(object? sender, ColorChangedEventArgs args)
    {
        HsvColor color = ColorPickerParts.GetHsvColor(sender, args);

        UpdateColor(Color2.FromHSVf((float)color.H, (float)color.S, (float)color.V, Color.Af));
    }

    private void UpdateColor(Color2 color, bool ignoreOpacity = false, bool ignoreComponents = false, bool ignoreHex = false)
    {
        if (_ignoreColorChange) return;

        color = CoerceAlpha(color);

        try
        {
            _ignoreColorChange = true;
            Color2 oldColor = Color;
            Color = color;
            HsvColor hsv = HsvColor.FromHsv(color.Hue, color.Saturationf, color.Valuef);

            if (_spectrum != null)
                _spectrum.HsvColor = hsv;

            if (_ringSpectrum != null)
                _ringSpectrum.HsvColor = hsv;

            if (_previewer != null)
                _previewer.HsvColor = hsv;

            foreach (ColorSlider? item in GetColorSliders())
            {
                if (item != null)
                {
                    if (item.ColorModel == ColorModel.Hsva)
                    {
                        item.HsvColor = hsv;
                    }
                    else
                    {
                        item.Color = color;
                    }
                }
            }

            if (_componentsBox != null && !ignoreComponents)
                _componentsBox.Color = color;

            if (_hexBox != null && !ignoreHex)
                _hexBox.Text = color.ToHexString(false);

            if (_opacityBox != null && !ignoreOpacity)
                _opacityBox.Text = color.Af.ToString("P0");

            ColorChanged?.Invoke(this, (oldColor, color));
        }
        finally
        {
            _ignoreColorChange = false;
        }
    }

    private void UnregisterEvents()
    {
        _disposables.Clear();

        if (_spectrum != null)
        {
            _spectrum.ColorChanged -= OnSpectrumColorChanged;
            _press.Remove(_spectrum);
        }
        if (_ringSpectrum != null)
        {
            _ringSpectrum.ColorChanged -= OnSpectrumColorChanged;
            _press.Remove(_ringSpectrum);
        }
        if (_previewer != null)
        {
            _previewer.ColorChanged -= OnSpectrumColorChanged;
            _press.Remove(_previewer);
        }
        if (_componentsBox != null)
        {
            _componentsBox.ValueChanged -= OnComponentsBoxValueChanged;
            _componentsBox.ValueConfirmed -= OnComponentsBoxValueConfirmed;
        }
        if (_hexBox != null)
        {
            _hexBox.LostFocus -= OnHexBoxLostFocus;
            _hexBox.GotFocus -= OnHexBoxGotFocus;
        }

        foreach (ColorSlider? item in GetColorSliders())
        {
            if (item != null)
            {
                item.ColorChanged -= OnColorSliderColorChanged;
                _press.Remove(item);
            }
        }
    }
}
