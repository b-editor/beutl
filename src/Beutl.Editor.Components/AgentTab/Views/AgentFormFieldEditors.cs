using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Beutl.Agents;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AgentTab.GenerativeUi;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;
using AvaloniaFontFamily = Avalonia.Media.FontFamily;

namespace Beutl.Editor.Components.AgentTab.Views;

// One field of a form card: its label, help and input, and the inline error Submit shows when the field cannot be sent.
internal abstract class AgentFormFieldEditor
{
    private readonly TextBlock _error = new()
    {
        Name = "FormFieldError",
        FontSize = 11.5,
        TextWrapping = TextWrapping.Wrap,
        IsVisible = false,
    };

    protected AgentFormFieldEditor(AgentUiFormField field)
    {
        Field = field;
        _error.Bind(TextBlock.ForegroundProperty, _error.GetResourceObservable("SystemFillColorCriticalBrush"));
    }

    public AgentUiFormField Field { get; }
    public StackPanel Root { get; private set; } = null!;
    public string? Error => _error.IsVisible ? _error.Text : null;

    // The answer as the agent gets it, or null when the field is not answered.
    public abstract JsonNode? GetValue();

    public virtual bool HasAnswer => GetValue() is not null;

    public bool Validate()
    {
        string? error = GetValidationError();
        _error.Text = error;
        _error.IsVisible = error is not null;
        return error is null;
    }

    public abstract void FocusInput();

    public virtual void Attach(Control host) { }

    public virtual void Detach() { }

    public virtual Task LoadImagesAsync(string? projectDirectory, CancellationToken ct) => Task.CompletedTask;

    public static AgentFormFieldEditor Create(AgentUiFormField field, AgentUiSurfaceServices services) =>
        field switch
        {
            AgentUiChoiceField choice => new AgentFormChoiceEditor(choice),
            AgentUiNumberField number => new AgentFormNumberEditor(number),
            AgentUiColorField color => new AgentFormColorEditor(color),
            AgentUiPaletteField palette => new AgentFormPaletteEditor(palette),
            AgentUiDurationField duration => new AgentFormDurationEditor(duration, services),
            AgentUiFontField font => new AgentFormFontEditor(font),
            AgentUiToggleField toggle => new AgentFormToggleEditor(toggle),
            AgentUiTextField text => new AgentFormTextEditor(text),
            _ => throw new ArgumentOutOfRangeException(nameof(field), field.GetType().Name, "Unsupported form field."),
        };

    public static Border CreateSwatch(uint argb, double size)
    {
        var swatch = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(Math.Max(2, size / 5)),
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(Color.FromUInt32(argb)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        swatch.Bind(Border.BorderBrushProperty, swatch.GetResourceObservable("ControlStrongStrokeColorDefaultBrush"));
        return swatch;
    }

    protected virtual string? GetValidationError() =>
        Field.Required && !HasAnswer ? AgentStrings.SurfaceFormRequiredError : null;

    // A changed answer takes its error away until the next Submit.
    protected void ClearError() => _error.IsVisible = false;

    // TextChanged is raised after the dispatcher runs, which could clear an error that a Submit just after the edit showed.
    protected void ClearErrorOnTextChange(TextBox box) =>
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty)
                ClearError();
        };

    private Control? _helpTarget;

    // The label and help to the left of a small input, such as a switch.
    protected void BuildBeside(Control input)
    {
        Root = new StackPanel { Name = "FormField", Spacing = 4 };
        AutomationProperties.SetName(Root, Field.Label);
        var text = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        AddLabel(text);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        row.Children.Add(text);
        input.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(input, Field.Label);
        SetHelp(input);
        Grid.SetColumn(input, 1);
        row.Children.Add(input);
        Root.Children.Add(row);
        Root.Children.Add(_error);
    }

    protected void Build(Control input)
    {
        Root = new StackPanel { Name = "FormField", Spacing = 4 };
        AutomationProperties.SetName(Root, Field.Label);
        AddLabel(Root);
        AutomationProperties.SetName(input, Field.Label);
        SetHelp(input);
        Root.Children.Add(input);
        Root.Children.Add(_error);
    }

    // The info glyph shows the help to a pointer; the input and every control in it that takes focus carry it too, so
    // keyboard and screen reader users reach it from whichever part of the field they focus.
    private void SetHelp(Control input)
    {
        _helpTarget = input;
        ApplyHelp();
    }

    // Call again after adding controls to the input, such as a palette's swatches.
    protected void ApplyHelp()
    {
        if (_helpTarget is not { } input || string.IsNullOrWhiteSpace(Field.Help))
            return;
        AutomationProperties.SetHelpText(input, Field.Help);
        foreach (Control control in input.GetLogicalDescendants().OfType<Control>())
        {
            if (control.Focusable)
                AutomationProperties.SetHelpText(control, Field.Help);
        }
    }

    // The label, with the help behind an info glyph at its end rather than a line of its own.
    private void AddLabel(Panel panel)
    {
        var label = new TextBlock
        {
            Name = "FormFieldLabel",
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Inlines = [new Run(Field.Required ? Field.Label + " *" : Field.Label)],
        };
        if (!string.IsNullOrWhiteSpace(Field.Help))
        {
            Control glyph = AgentCardChrome.InfoGlyph(Field.Help);
            glyph.Margin = new Thickness(4, 0, 0, -2);
            label.Inlines.Add(new InlineUIContainer(glyph));
        }
        panel.Children.Add(label);
    }
}

// Options as toggle chips, each with an optional image, color swatch or aspect-ratio chip.
internal sealed class AgentFormChoiceEditor : AgentFormFieldEditor
{
    private const int PreviewDecodeWidth = 320;
    private const int PreviewDecodeHeight = 180;
    private readonly AgentUiChoiceField _field;
    private readonly ToggleButton[] _buttons;
    private readonly Dictionary<int, (Image Image, Control Placeholder)> _previews = [];
    private bool _updating;

    public AgentFormChoiceEditor(AgentUiChoiceField field)
        : base(field)
    {
        _field = field;
        var panel = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        _buttons = new ToggleButton[field.Options.Count];
        for (int i = 0; i < field.Options.Count; i++)
        {
            AgentUiChoiceOption option = field.Options[i];
            var button = new ToggleButton
            {
                Name = "FormChoiceOption",
                Padding = option.Image is null ? new Thickness(9, 5) : new Thickness(5, 5, 5, 6),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                IsChecked = field.Default?.Contains(option.Id) == true,
                Content = CreateContent(option, i),
            };
            // The quiet outline shows a choice is interactive even before hovering.
            AgentCardChrome.UseQuietActionTheme(button);
            AutomationProperties.SetName(button, option.Label);
            int index = i;
            button.IsCheckedChanged += (_, _) => OnCheckedChanged(index);
            _buttons[i] = button;
            panel.Children.Add(button);
        }
        Build(panel);
    }

    internal IReadOnlyList<ToggleButton> OptionButtons => _buttons;
    internal IReadOnlyList<bool> PlaceholderStates =>
        _previews.OrderBy(pair => pair.Key).Select(pair => pair.Value.Placeholder.IsVisible).ToArray();

    public override JsonNode? GetValue()
    {
        string[] chosen = _field
            .Options.Where((_, i) => _buttons[i].IsChecked == true)
            .Select(option => option.Id)
            .ToArray();
        // An unanswered field is null, as present_ui documents, whether it takes one option or several.
        if (chosen.Length == 0)
            return null;
        if (_field.Multiple)
            return new JsonArray(chosen.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
        return JsonValue.Create(chosen[0]);
    }

    public override bool HasAnswer => _buttons.Any(button => button.IsChecked == true);

    public override void FocusInput() => _buttons[0].Focus();

    public override async Task LoadImagesAsync(string? projectDirectory, CancellationToken ct)
    {
        if (_previews.Count == 0)
            return;
        int[] indices = _previews.Keys.ToArray();
        string?[] images = indices.Select(index => _field.Options[index].Image).ToArray();
        await AgentUiImageSource.LoadAsync(
            images,
            projectDirectory,
            PreviewDecodeWidth,
            PreviewDecodeHeight,
            ct,
            loaded =>
            {
                for (int i = 0; i < indices.Length; i++)
                {
                    (Image image, Control placeholder) = _previews[indices[i]];
                    (image.Source as IDisposable)?.Dispose();
                    image.Source = loaded[i].Bitmap;
                    placeholder.IsVisible = loaded[i].Bitmap is null;
                }
            }
        );
    }

    public override void Detach()
    {
        foreach ((Image image, _) in _previews.Values)
        {
            (image.Source as IDisposable)?.Dispose();
            image.Source = null;
        }
    }

    private void OnCheckedChanged(int index)
    {
        if (_updating)
            return;
        _updating = true;
        try
        {
            if (!_field.Multiple && _buttons[index].IsChecked == true)
            {
                for (int i = 0; i < _buttons.Length; i++)
                {
                    if (i != index)
                        _buttons[i].IsChecked = false;
                }
            }
        }
        finally
        {
            _updating = false;
        }
        ClearError();
    }

    private Control CreateContent(AgentUiChoiceOption option, int index)
    {
        var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(
            new TextBlock
            {
                Text = option.Label,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
            }
        );
        string? detail = option.Detail;
        if (option.Aspect is { } aspect && !option.Label.Contains(aspect, StringComparison.Ordinal))
            detail = detail is null ? aspect : aspect + " · " + detail;
        if (!string.IsNullOrWhiteSpace(detail))
            text.Children.Add(AgentCardChrome.Line(detail, className: "agent-caption"));

        if (option.Image is not null)
        {
            var image = new Image { Stretch = Stretch.UniformToFill };
            Control placeholder = new FluentIcon
            {
                Icon = Icon.ImageProhibited,
                FontSize = 18,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = false,
            };
            _previews[index] = (image, placeholder);
            var preview = new Border
            {
                Width = 128,
                Height = 72,
                CornerRadius = new CornerRadius(4),
                ClipToBounds = true,
                Child = new Panel { Children = { image, placeholder } },
            };
            preview.Bind(Border.BackgroundProperty, preview.GetResourceObservable("ControlAltFillColorTertiaryBrush"));
            text.MaxWidth = 128;
            return new StackPanel { Spacing = 5, Children = { preview, text } };
        }

        Control? visual = null;
        if (AgentUiFormValues.TryParseColor(option.Color, out uint argb))
            visual = CreateSwatch(argb, 16);
        else if (AgentUiFormValues.TryParseAspect(option.Aspect, out double ratio))
            visual = CreateAspectChip(ratio);
        if (visual is null)
            return text;

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 7 };
        grid.Children.Add(visual);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    // A frame of the ratio's shape inside a 20 px square.
    private static Control CreateAspectChip(double ratio)
    {
        const double box = 20;
        var frame = new Border
        {
            Width = ratio >= 1 ? box : Math.Max(4, box * ratio),
            Height = ratio >= 1 ? Math.Max(4, box / ratio) : box,
            CornerRadius = new CornerRadius(2),
            BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        frame.Bind(Border.BorderBrushProperty, frame.GetResourceObservable("TextFillColorSecondaryBrush"));
        return new Panel
        {
            Width = box,
            Height = box,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { frame },
        };
    }
}

// A slider with the value beside it in a box the user can type into.
internal sealed class AgentFormNumberEditor : AgentFormFieldEditor
{
    private readonly AgentUiNumberField _field;
    private readonly int _decimals;
    private bool _updating;

    public AgentFormNumberEditor(AgentUiNumberField field)
        : base(field)
    {
        _field = field;
        // The grid starts at Min, so its values carry Min's decimals as well as Step's; rounding to fewer would move a value
        // off the grid or out of range.
        _decimals = field.Step is { } step ? AgentFormAnswers.GetDecimals(field, step) : 3;
        Value = Snap(field.Default ?? field.Min);
        double increment = field.Step ?? (field.Max - field.Min) / 100;

        Slider = new Slider
        {
            Name = "FormNumberSlider",
            Minimum = field.Min,
            Maximum = field.Max,
            SmallChange = increment,
            LargeChange = increment * 10,
            Value = Value,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Box = new NumericUpDown
        {
            Name = "FormNumberBox",
            Minimum = (decimal)field.Min,
            Maximum = (decimal)field.Max,
            Increment = (decimal)increment,
            Value = (decimal)Value,
            FormatString = field.Step is null ? "0.###" : "F" + _decimals,
            ShowButtonSpinner = false,
            Width = 84,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(Box, field.Label);
        Slider.ValueChanged += (_, e) => SetValue(e.NewValue);
        Box.ValueChanged += (_, e) =>
        {
            if (e.NewValue is { } value)
                SetValue((double)value);
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        grid.Children.Add(Slider);
        Grid.SetColumn(Box, 1);
        grid.Children.Add(Box);
        if (field.Unit is { } unit)
        {
            var unitText = new TextBlock
            {
                Text = unit,
                Classes = { "agent-secondary" },
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(unitText, 2);
            grid.Children.Add(unitText);
        }
        Build(grid);
    }

    internal Slider Slider { get; }
    internal NumericUpDown Box { get; }
    internal double Value { get; private set; }

    public override JsonNode? GetValue() => JsonValue.Create(Value);

    public override void FocusInput() => Box.Focus();

    private void SetValue(double value)
    {
        if (_updating || !double.IsFinite(value))
            return;
        _updating = true;
        try
        {
            Value = Snap(value);
            Slider.Value = Value;
            Box.Value = (decimal)Value;
        }
        finally
        {
            _updating = false;
        }
        ClearError();
    }

    private double Snap(double value)
    {
        value = Math.Clamp(value, _field.Min, _field.Max);
        if (_field.Step is { } step)
        {
            // When the range is not a whole number of steps, the last grid point lies below Max; never round up past it.
            // The tolerance keeps a decimal Max such as 0.3 = 3 × 0.1 reachable despite floating-point error.
            double tolerance = step * 1e-9;
            double steps = Math.Round((value - _field.Min) / step);
            if (_field.Min + steps * step > _field.Max + tolerance)
                steps = Math.Floor((_field.Max - _field.Min + tolerance) / step);
            value = Math.Clamp(_field.Min + steps * step, _field.Min, _field.Max);
        }
        return Math.Clamp(Math.Round(value, _decimals), _field.Min, _field.Max);
    }
}

// A swatch button that opens Beutl's color picker; the color follows the picker as it changes.
internal sealed class AgentFormColorEditor : AgentFormFieldEditor
{
    private readonly Border _swatch;
    private readonly TextBlock _text = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly AgentFormColorPicker _picker = new();

    public AgentFormColorEditor(AgentUiColorField field)
        : base(field)
    {
        _swatch = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _swatch.Bind(Border.BorderBrushProperty, _swatch.GetResourceObservable("ControlStrongStrokeColorDefaultBrush"));
        Button = new Button
        {
            Name = "FormColorButton",
            Padding = new Thickness(5, 4, 10, 4),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                Children = { _swatch, _text },
            },
        };
        AgentCardChrome.UseQuietActionTheme(Button);
        Button.Click += (_, _) => _picker.Toggle(Button, Color ?? 0xFFFFFFFF, SetColor);
        Color = AgentUiFormValues.TryParseColor(field.Default, out uint argb) ? argb : null;
        UpdateView();
        Build(Button);
    }

    internal Button Button { get; }
    internal uint? Color { get; private set; }
    internal SimpleColorPickerFlyout? Flyout => _picker.Flyout;

    public override JsonNode? GetValue() =>
        Color is { } argb ? JsonValue.Create(AgentUiFormValues.FormatColor(argb)) : null;

    public override void FocusInput() => Button.Focus();

    public override void Detach() => _picker.Hide();

    internal void SetColor(uint argb)
    {
        Color = argb;
        UpdateView();
        ClearError();
    }

    private void UpdateView()
    {
        if (Color is { } argb)
        {
            _swatch.Background = new SolidColorBrush(Avalonia.Media.Color.FromUInt32(argb));
            _text.Text = AgentUiFormValues.FormatColor(argb);
            _text.Classes.Set("agent-caption", false);
        }
        else
        {
            _swatch.Bind(Border.BackgroundProperty, _swatch.GetResourceObservable("ControlAltFillColorTertiaryBrush"));
            _text.Text = AgentStrings.SurfaceFormPickColor;
            _text.Classes.Set("agent-caption", true);
        }
    }
}

// Swatches that each open the color picker, with a remove button beside each and an add button up to the maximum.
internal sealed class AgentFormPaletteEditor : AgentFormFieldEditor
{
    private readonly AgentUiPaletteField _field;
    private readonly List<uint> _colors = [];
    private readonly WrapPanel _panel = new() { ItemSpacing = 6, LineSpacing = 6 };
    private readonly AgentFormColorPicker _picker = new();

    public AgentFormPaletteEditor(AgentUiPaletteField field)
        : base(field)
    {
        _field = field;
        foreach (string color in field.Default ?? [])
        {
            if (AgentUiFormValues.TryParseColor(color, out uint argb))
                _colors.Add(argb);
        }
        AddButton = AgentCardChrome.TextButton(
            "PaletteAdd",
            Icon.Add,
            AgentStrings.SurfaceFormPaletteAdd,
            primary: false
        );
        AddButton.Click += (_, _) => AddColor(_colors.Count > 0 ? _colors[^1] : 0xFFFFFFFF, openPicker: true);
        Rebuild();
        Build(_panel);
    }

    internal Button AddButton { get; }
    internal IReadOnlyList<uint> Colors => _colors;
    internal SimpleColorPickerFlyout? Flyout => _picker.Flyout;
    internal IReadOnlyList<Button> SwatchButtons =>
        _panel.Children.OfType<StackPanel>().Select(group => group.Children.OfType<Button>().First()).ToArray();

    public override JsonNode? GetValue() =>
        _colors.Count == 0
            ? null
            : new JsonArray(
                _colors.Select(argb => (JsonNode?)JsonValue.Create(AgentUiFormValues.FormatColor(argb))).ToArray()
            );

    public override bool HasAnswer => _colors.Count > 0;

    public override void FocusInput() => (SwatchButtons.FirstOrDefault() ?? AddButton).Focus();

    public override void Detach() => _picker.Hide();

    internal void AddColor(uint argb, bool openPicker = false)
    {
        if (_colors.Count >= _field.MaxColors)
            return;
        _colors.Add(argb);
        Rebuild();
        ClearError();
        if (openPicker)
            Edit(_colors.Count - 1);
    }

    internal void SetColor(int index, uint argb)
    {
        if (index < 0 || index >= _colors.Count)
            return;
        _colors[index] = argb;
        if (SwatchButtons[index].Content is Border swatch)
            swatch.Background = new SolidColorBrush(Color.FromUInt32(argb));
        ToolTip.SetTip(SwatchButtons[index], AgentUiFormValues.FormatColor(argb));
        ClearError();
    }

    internal void RemoveColor(int index)
    {
        if (index < 0 || index >= _colors.Count)
            return;
        _picker.Hide();
        _colors.RemoveAt(index);
        Rebuild();
    }

    private void Edit(int index)
    {
        Button swatch = SwatchButtons[index];
        _picker.Toggle(swatch, _colors[index], argb => SetColor(index, argb));
    }

    private void Rebuild()
    {
        _panel.Children.Clear();
        for (int i = 0; i < _colors.Count; i++)
        {
            int index = i;
            string hex = AgentUiFormValues.FormatColor(_colors[i]);
            var swatch = new Button
            {
                Name = "PaletteSwatch",
                Padding = new Thickness(3),
                Content = CreateSwatch(_colors[i], 22),
            };
            swatch.Bind(StyledElement.ThemeProperty, swatch.GetResourceObservable("TransparentButton"));
            AutomationProperties.SetName(swatch, hex);
            ToolTip.SetTip(swatch, hex);
            swatch.Click += (_, _) => Edit(index);

            var remove = new Button
            {
                Name = "PaletteRemove",
                Padding = new Thickness(3),
                MinHeight = 0,
                VerticalAlignment = VerticalAlignment.Center,
                Content = new FluentIcon { Icon = Icon.Dismiss, FontSize = 10 },
            };
            remove.Bind(StyledElement.ThemeProperty, remove.GetResourceObservable("TransparentButton"));
            AutomationProperties.SetName(remove, AgentStrings.SurfaceFormPaletteRemove);
            ToolTip.SetTip(remove, AgentStrings.SurfaceFormPaletteRemove);
            remove.Click += (_, _) => RemoveColor(index);

            _panel.Children.Add(
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 1,
                    Children = { swatch, remove },
                }
            );
        }
        AddButton.IsEnabled = _colors.Count < _field.MaxColors;
        _panel.Children.Add(AddButton);
        ApplyHelp();
    }
}

// Opens Beutl's color picker under a button and reports each color it shows until it closes.
internal sealed class AgentFormColorPicker
{
    private Action<uint>? _apply;

    public SimpleColorPickerFlyout? Flyout { get; private set; }

    public void Toggle(Control target, uint argb, Action<uint> apply)
    {
        if (Flyout is { IsOpen: true } open)
        {
            bool sameTarget = ReferenceEquals(open.Target, target);
            open.Hide();
            if (sameTarget)
                return;
        }

        if (Flyout is null)
        {
            Flyout = new SimpleColorPickerFlyout();
            Flyout.ColorPicker.ColorChanged += (_, args) => _apply?.Invoke(ToArgb(args.NewValue));
            Flyout.ColorPicker.ColorConfirmed += (_, args) => _apply?.Invoke(ToArgb(args.NewValue));
            Flyout.Closed += (_, _) => _apply = null;
        }

        _apply = null;
        Flyout.ColorPicker.Color = Color.FromUInt32(argb);
        _apply = apply;
        Flyout.ShowHideButtons(false);
        Flyout.Placement = PlacementMode.Bottom;
        Flyout.ShowAt(target);
    }

    public void Hide()
    {
        if (Flyout is { IsOpen: true } flyout)
            flyout.Hide();
    }

    private static uint ToArgb(FluentAvalonia.UI.Media.Color2 color) => ((Color)color).ToUInt32();
}

// A time typed as Beutl's timecodes are, read at the scene's frame rate and answered in seconds.
internal sealed class AgentFormDurationEditor : AgentFormFieldEditor
{
    private readonly string? _defaultText;
    private readonly AgentUiDurationField _field;
    private readonly AgentUiSurfaceServices _services;

    public AgentFormDurationEditor(AgentUiDurationField field, AgentUiSurfaceServices services)
        : base(field)
    {
        _field = field;
        _services = services;
        Box = new TextBox
        {
            Name = "FormDurationBox",
            PlaceholderText = "00:00:02.50 · 75f · 2.5s",
            Text = _defaultText =
                field.Default is { } seconds ? AgentFormAnswers.FormatDuration(seconds, services.FrameRate) : null,
            MaxLength = 64,
        };
        ClearErrorOnTextChange(Box);
        Build(Box);
    }

    internal TextBox Box { get; }

    // The default is shown rounded to the display format, so an untouched box answers the exact default.
    public override JsonNode? GetValue() =>
        _field.Default is { } exact && Box.Text == _defaultText ? JsonValue.Create(exact)
        : AgentFormAnswers.TryParseDuration(Box.Text, _services.FrameRate, out double seconds) && IsInRange(seconds)
            ? JsonValue.Create(seconds)
        : null;

    public override bool HasAnswer => !string.IsNullOrWhiteSpace(Box.Text);

    public override void FocusInput() => Box.Focus();

    protected override string? GetValidationError()
    {
        if (string.IsNullOrWhiteSpace(Box.Text))
            return Field.Required ? AgentStrings.SurfaceFormRequiredError : null;
        Rational frameRate = _services.FrameRate;
        if (!AgentFormAnswers.TryParseDuration(Box.Text, frameRate, out double seconds))
            return AgentStrings.SurfaceFormDurationInvalid;
        if (!IsInRange(seconds))
        {
            return string.Format(
                CultureInfo.CurrentCulture,
                AgentStrings.SurfaceFormOutOfRange,
                AgentFormAnswers.FormatDuration(_field.Min ?? 0, frameRate),
                AgentFormAnswers.FormatDuration(_field.Max ?? AgentUiSurfaceLimits.MaxKeyTimeSeconds, frameRate)
            );
        }
        return null;
    }

    private bool IsInRange(double seconds) =>
        seconds >= (_field.Min ?? 0) && seconds <= (_field.Max ?? AgentUiSurfaceLimits.MaxKeyTimeSeconds);
}

// The candidate families, each written in its own font when it is installed.
internal sealed class AgentFormFontEditor : AgentFormFieldEditor
{
    private readonly AgentUiFontField _field;
    private readonly TextBlock[] _names;
    private readonly ComboBoxItem[] _items;
    private readonly bool[] _installed;

    public AgentFormFontEditor(AgentUiFontField field)
        : base(field)
    {
        _field = field;
        _names = new TextBlock[field.Options.Count];
        _items = new ComboBoxItem[field.Options.Count];
        _installed = Enumerable.Repeat(true, field.Options.Count).ToArray();
        for (int i = 0; i < field.Options.Count; i++)
        {
            _names[i] = new TextBlock
            {
                Text = field.Options[i],
                FontSize = 14,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            _items[i] = new ComboBoxItem { Name = "FormFontOption", Content = _names[i] };
            AutomationProperties.SetName(_items[i], field.Options[i]);
        }
        Picker = new ComboBox
        {
            Name = "FormFontPicker",
            ItemsSource = _items,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = AgentStrings.SurfaceFormChooseFont,
            SelectedIndex = field.Default is { } value ? field.Options.ToList().IndexOf(value) : -1,
        };
        Picker.SelectionChanged += (_, _) => ClearError();
        Build(Picker);
    }

    internal ComboBox Picker { get; }
    internal IReadOnlyList<TextBlock> OptionNames => _names;
    internal IReadOnlyList<bool> InstalledStates => _installed;

    public override JsonNode? GetValue() =>
        Picker.SelectedIndex >= 0 ? JsonValue.Create(_field.Options[Picker.SelectedIndex]) : null;

    public override void FocusInput() => Picker.Focus();

    // Beutl's own fonts are reachable only from the tree the card is in.
    public override void Attach(Control host)
    {
        Beutl.Media.FontManager? fonts = ControlFonts.GetFonts(host);
        var system = FontManager.Current.SystemFonts;
        for (int i = 0; i < _field.Options.Count; i++)
        {
            string name = _field.Options[i];
            bool installed =
                system.TryGetGlyphTypeface(name, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, out _)
                || fonts?.FontFamilies.Any(family => family.Name == name) == true;
            _names[i].FontFamily = installed
                ? BeutlFontFamilyToAvaloniaConverter.ToAvalonia(new Beutl.Media.FontFamily(name), fonts)
                : AvaloniaFontFamily.Default;
            // A family that is not installed is dimmed, and its tooltip says why.
            _installed[i] = installed;
            _names[i].Opacity = installed ? 1 : 0.5;
            ToolTip.SetTip(_items[i], installed ? null : AgentStrings.SurfaceFormFontNotInstalled);
            AutomationProperties.SetHelpText(_items[i], installed ? null : AgentStrings.SurfaceFormFontNotInstalled);
        }
    }
}

internal sealed class AgentFormToggleEditor : AgentFormFieldEditor
{
    public AgentFormToggleEditor(AgentUiToggleField field)
        : base(field)
    {
        Switch = new ToggleSwitch
        {
            Name = "FormToggle",
            IsChecked = field.Default,
            OnContent = AgentStrings.SurfaceFormOn,
            OffContent = AgentStrings.SurfaceFormOff,
        };
        // The switch sits beside its label, so its own top and bottom margins add no gap above it.
        Switch.HorizontalAlignment = HorizontalAlignment.Right;
        BuildBeside(Switch);
    }

    internal ToggleSwitch Switch { get; }

    public override JsonNode? GetValue() => JsonValue.Create(Switch.IsChecked == true);

    public override void FocusInput() => Switch.Focus();
}

internal sealed class AgentFormTextEditor : AgentFormFieldEditor
{
    public AgentFormTextEditor(AgentUiTextField field)
        : base(field)
    {
        Box = new TextBox
        {
            Name = "FormTextBox",
            Text = field.Default,
            PlaceholderText = field.Placeholder,
            MaxLength = field.MaxLength,
            TextWrapping = TextWrapping.Wrap,
        };
        ClearErrorOnTextChange(Box);
        Build(Box);
    }

    internal TextBox Box { get; }

    public override JsonNode? GetValue() => Box.Text?.Trim() is { Length: > 0 } text ? JsonValue.Create(text) : null;

    public override void FocusInput() => Box.Focus();
}
