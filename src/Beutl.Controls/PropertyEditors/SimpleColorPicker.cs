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

[PseudoClasses(":details", ":palette", ":color-menu", ":color-has-keyframes")]
public partial class SimpleColorPicker : TemplatedControl
{
    private readonly CompositeDisposable _disposables = [];
    private ColorSpectrum? _spectrum;
    // In place of the spectrum, in a theme that has less height than width for it.
    private ColorPlane? _plane;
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
    private ToggleButton? _paletteButton;
    private ColorPaletteView? _paletteView;
    private RecentColorsRow? _recentColors;
    private bool _ignoreColorChange;
    private Color2 _oldColor;
    private CancellationTokenSource? _cts;
    private readonly ColorPartPress _press;
    // The color before the edit a box or a key is previewing.
    private Color2? _editOldColor;

    public static readonly StyledProperty<Color2> ColorProperty =
        AvaloniaProperty.Register<SimpleColorPicker, Color2>(
            nameof(Color), Colors.Red, defaultBindingMode: BindingMode.TwoWay);

    public SimpleColorPicker()
    {
        // A press ends a box's edit before the part changes the color, which can be before the box loses the focus.
        _press = new ColorPartPress(this, () =>
        {
            ConfirmEdit();
            _oldColor = Color;
        }, ConfirmPress);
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

    // What a theme that has the color in a field puts before and after it. The one after it takes the place of the opacity.
    [GeneratedStyledProperty]
    internal partial object? LeadingField { get; set; }

    [GeneratedStyledProperty]
    internal partial object? TrailingField { get; set; }

    // What it puts into the field of a color that is a property: behind its name and at its end, as in the fields of others.
    [GeneratedStyledProperty]
    internal partial object? ColorNameContent { get; set; }

    [GeneratedStyledProperty]
    internal partial object? ColorMenu { get; set; }

    [GeneratedStyledProperty]
    internal partial bool ColorHasKeyFrames { get; set; }

    // The field of the color, for the menu that a host opens there.
    internal Control? ColorField { get; private set; }

    // Whether a spectrum, slider or previewer is being dragged.
    public bool IsDragging => _press.IsPressed;

    // Ends the drag in progress without ColorConfirmed, for a host that ended the gesture itself.
    public void StopDrag() => _press.Stop();

    // Applies a color picked elsewhere, as from a palette, as one confirmed edit. The picker shows it too, so that
    // a drag that follows starts from it.
    public void SetColor(Color2 value)
    {
        ConfirmEdit();
        Color2 oldValue = Color;
        value = CoerceAlpha(value);
        UpdateColor(value);
        ColorConfirmed?.Invoke(this, (oldValue, value));
    }

    // A color picked from the screen is opaque, so it keeps the picker's opacity.
    internal void SetScreenColor(Color2 value) => SetColor(value.WithAlphaf(Color.Af));

    // A swatch that is not transparent keeps the picker's opacity too.
    private void PickSwatch(Color2 value) => SetColor(value.A == 255 ? value.WithAlphaf(Color.Af) : value);

    private void BeginEdit() => _editOldColor ??= Color;

    private void ConfirmEdit()
    {
        if (_editOldColor is not { } oldColor) return;

        _editOldColor = null;
        ColorConfirmed?.Invoke(this, (oldColor, Color));
    }

    private Color2 CoerceAlpha(Color2 color)
    {
        return IsAlphaEnabled || color.A == 255 ? color : color.WithAlpha(255);
    }

    private Control? Box => _spectrum ?? (Control?)_plane;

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
        _plane = nameScope.Find<ColorPlane>("Plane");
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
        ColorField = nameScope.Find<Control>("ColorField");
        _paletteButton = nameScope.Find<ToggleButton>("PaletteButton");
        _paletteView = nameScope.Find<ColorPaletteView>("PaletteView");
        _recentColors = nameScope.Find<RecentColorsRow>("RecentColors");
    }

    private void RegisterEvents()
    {
        if (_spectrum != null)
        {
            _spectrum.ColorChanged += OnSpectrumColorChanged;
            _press.Add(_spectrum);
            AddKeys(_spectrum);
        }
        if (_plane != null)
        {
            _plane.ColorChanged += OnSpectrumColorChanged;
            _press.Add(_plane);
            AddKeys(_plane);
        }
        if (_ringSpectrum != null)
        {
            _ringSpectrum.ColorChanged += OnSpectrumColorChanged;
            _press.Add(_ringSpectrum);
            AddKeys(_ringSpectrum);
        }
        if (_previewer != null)
        {
            _previewer.ColorChanged += OnSpectrumColorChanged;
            _press.Add(_previewer);
            AddKeys(_previewer);
        }

        foreach (ColorSlider? item in GetColorSliders())
        {
            if (item != null)
            {
                item.ColorChanged += OnColorSliderColorChanged;
                _press.Add(item);
                AddKeys(item);
            }
        }

        if (_componentsBox != null)
        {
            _componentsBox.ValueChanged += OnComponentsBoxValueChanged;
            _componentsBox.ValueConfirmed += OnComponentsBoxValueConfirmed;
            // The boxes confirm nothing for an invalid value or one typed back, so leaving them ends the edit too.
            // Their own handlers run first, so a value they confirm is confirmed once.
            _componentsBox.AddDisposableHandler(LostFocusEvent, (_, _) => ConfirmEdit())
                .DisposeWith(_disposables);
            // A drag on an unfocused box that ends where it started confirms nothing either; its release does.
            _componentsBox.AddDisposableHandler(PointerReleasedEvent, (_, _) =>
            {
                if (!_componentsBox.IsKeyboardFocusWithin)
                    ConfirmEdit();
            }, handledEventsToo: true).DisposeWith(_disposables);
        }

        if (_hexBox != null)
        {
            _hexBox.LostFocus += OnHexBoxLostFocus;
            _hexBox.GetPropertyChangedObservable(TextBox.TextProperty)
                .Subscribe(OnHexBoxTextChanged)
                .DisposeWith(_disposables);
        }

        _opacityBox?.GetPropertyChangedObservable(TextBox.TextProperty)
            .Subscribe(OnOpacityBoxTextChanged)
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

        _paletteView?.Connect(this, PickSwatch).DisposeWith(_disposables);
        _recentColors?.Connect(this, PickSwatch).DisposeWith(_disposables);
        _paletteButton?.GetObservable(ToggleButton.IsCheckedProperty)
            .Subscribe(value => PseudoClasses.Set(":palette", value == true))
            .DisposeWith(_disposables);
        // The sliders and the ring take the place that the palettes have.
        foreach (ToggleButton button in new[] { _detailsButton, _spectrumShapeButton }.OfType<ToggleButton>())
        {
            button.AddDisposableHandler(Button.ClickEvent, (_, _) => _paletteButton?.IsChecked = false)
                .DisposeWith(_disposables);
        }
    }

    private void OnComponentsBoxValueConfirmed(object? sender, PropertyEditorValueChangedEventArgs e)
    {
        ConfirmEdit();
    }

    private void OnComponentsBoxValueChanged(object? sender, PropertyEditorValueChangedEventArgs e)
    {
        if (_componentsBox != null)
        {
            // The components leave the opacity as it is, which only the opacity box edits.
            BeginEdit();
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

    // A key moves a part without a press and its release ends the edit, but during a press it belongs to the press.
    private void AddKeys(Control part)
    {
        static bool Moves(Key key)
            => key is Key.Left or Key.Right or Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End;

        part.AddDisposableHandler(KeyDownEvent, (_, e) =>
        {
            if (Moves(e.Key) && !_press.IsPressed)
                BeginEdit();
        }, RoutingStrategies.Tunnel).DisposeWith(_disposables);
        part.AddDisposableHandler(KeyUpEvent, (_, e) =>
        {
            if (Moves(e.Key))
                ConfirmEdit();
        }, handledEventsToo: true).DisposeWith(_disposables);
        part.AddDisposableHandler(LostFocusEvent, (_, _) => ConfirmEdit())
            .DisposeWith(_disposables);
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
        else if (change.Property == ColorMenuProperty)
        {
            PseudoClasses.Set(":color-menu", ColorMenu is not null);
        }
        else if (change.Property == ColorHasKeyFramesProperty)
        {
            PseudoClasses.Set(":color-has-keyframes", ColorHasKeyFrames);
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
                    SetScreenColor(color);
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

        if (Box is { } box && _ringSpectrum != null && _previewer != null)
        {
            if (value != true)
            {
                OnToggleSpectrumShapeButtonIsCheckedChanged(_spectrumShapeButton?.IsChecked);
            }
            else
            {
                box.IsVisible = _ringSpectrum.IsVisible = false;
            }

            _previewer.IsVisible = value == true;
        }
    }

    private void OnToggleSpectrumShapeButtonIsCheckedChanged(bool? value)
    {
        if (Box is { } box && _ringSpectrum != null && _thirdComponentSlider != null)
        {
            _ringSpectrum.IsVisible = value == true;
            box.IsVisible = value != true;

            _thirdComponentSlider.ColorComponent = value == true
                ? _ringSpectrum.ThirdComponent
                : _spectrum?.ThirdComponent ?? ColorComponent.Component1;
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

            BeginEdit();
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

        ConfirmEdit();
    }

    private void OnOpacityBoxTextChanged(AvaloniaPropertyChangedEventArgs args)
    {
        if (_opacityBox != null && !_ignoreColorChange)
        {
            if (TryParseOpacity(_opacityBox.Text, out float f))
            {
                DataValidationErrors.ClearErrors(_opacityBox);
                BeginEdit();
                UpdateColor(Color.WithAlphaf(f / 100f), ignoreOpacity: _opacityBox.IsKeyboardFocusWithin || (f >= 0 && f <= 100));
            }
            else
            {
                DataValidationErrors.SetErrors(_opacityBox, DataValidationMessages.InvalidString);
            }
        }
    }

    // Only typing confirms: reading back the six digits the box shows would round the color.
    private void OnHexBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        ConfirmEdit();
    }

    private void OnHexBoxTextChanged(AvaloniaPropertyChangedEventArgs args)
    {
        if (_hexBox != null)
        {
            if (TryParseHex(_hexBox.Text, out Color2 color))
            {
                if (!_ignoreColorChange)
                    BeginEdit();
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

            if (_plane != null)
                _plane.HsvColor = hsv;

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
                _hexBox.Text = color.ToHexString(false).ToUpperInvariant();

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
        if (_plane != null)
        {
            _plane.ColorChanged -= OnSpectrumColorChanged;
            _press.Remove(_plane);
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
