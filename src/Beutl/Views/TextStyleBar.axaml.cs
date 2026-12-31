using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using FluentAvalonia.UI.Media;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Views;

// Floats beside a text that is edited in the preview, and changes the letters that are selected, or all of them.
internal sealed partial class TextStyleBar : UserControl
{
    private static readonly Color[] s_colors =
    [
        Color.Parse("#ffffff"), Color.Parse("#ffd166"), Color.Parse("#ff9f1c"), Color.Parse("#ef476f"),
        Color.Parse("#7c3aed"), Color.Parse("#2563eb"), Color.Parse("#14b8a6"), Color.Parse("#111111"),
    ];

    private SimpleColorPickerFlyout? _picker;
    private Color _color = Colors.White;

    public TextStyleBar()
    {
        InitializeComponent();
        foreach (Color color in s_colors)
        {
            string name = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
            var button = new Button
            {
                Content = new Border { Classes = { "swatch" }, Child = new Border { Background = new ImmutableSolidColorBrush(color), CornerRadius = new(3) } },
            };
            AutomationProperties.SetName(button, name);
            button.Click += (_, _) => Choose(color);
            colorButtons.Children.Add(button);
        }

        var other = new Button { Content = new FluentIcon { Icon = Icon.MoreHorizontal } };
        AutomationProperties.SetName(other, Strings.TextStyle_OtherColor);
        ToolTip.SetTip(other, Strings.TextStyle_OtherColor);
        other.Click += (_, _) => OpenPicker();
        colorButtons.Children.Add(other);
    }

    public event Action<Color>? ColorChosen;

    public event Action? BoldToggled;

    public event Action? ItalicToggled;

    // True for larger letters.
    public event Action<bool>? SizeStepped;

    // The window for another color closed, which had the focus.
    public event Action? PickerClosed;

    public bool IsPickerOpen => _picker is { IsOpen: true };

    // Where the text is, for the parent of the bar.
    public Rect TextBounds { get; set; }

    // The brush is that of a fill that is not one color.
    public void Show(Color? color, IBrush? brush, bool isBold, bool isItalic, float size)
    {
        if (color is { } own) _color = own;
        colorSwatch.Background = color is { } solid ? new ImmutableSolidColorBrush(solid) : brush;
        boldButton.IsChecked = isBold;
        italicButton.IsChecked = isItalic;
        sizeText.Text = Math.Round(size).ToString("0");
    }

    public void Reset()
    {
        _picker?.Hide();
        ShowColors(false);
    }

    private void ShowColors(bool shows)
    {
        styleButtons.IsVisible = !shows;
        colorButtons.IsVisible = shows;
    }

    private void Choose(Color color)
    {
        ShowColors(false);
        ColorChosen?.Invoke(color);
    }

    private void OpenPicker()
    {
        if (_picker is null)
        {
            _picker = new SimpleColorPickerFlyout { Placement = PlacementMode.Custom, CustomPopupPlacementCallback = PlacePicker };
            _picker.ShowHideButtons(false);
            _picker.ColorPicker.ColorChanged += (_, e) =>
            {
                if (IsPickerOpen) ColorChosen?.Invoke(e.NewValue);
            };
            _picker.Closed += (_, _) =>
            {
                ShowColors(false);
                PickerClosed?.Invoke();
            };
        }

        _picker.ColorPicker.Color = _color;
        _picker.ShowAt(this);
    }

    // Beside the text, which has the color at once, and beside the bar.
    private void PlacePicker(CustomPopupPlacement placement)
    {
        if (this.GetVisualParent() is not { } parent || TopLevel.GetTopLevel(this) is not { } window
            || parent.TransformToVisual(window) is not { } toWindow)
        {
            return;
        }

        Rect taken = Bounds.Union(TextBounds.Intersect(new Rect(parent.Bounds.Size)));
        placement.AnchorRectangle = taken.Inflate(new Thickness(8, 0)).TransformToAABB(toWindow);
        placement.Anchor = PopupAnchor.TopRight;
        placement.Gravity = PopupGravity.BottomRight;
        placement.ConstraintAdjustment = PopupPositionerConstraintAdjustment.FlipX
            | PopupPositionerConstraintAdjustment.SlideX | PopupPositionerConstraintAdjustment.SlideY;
    }

    private void OnColorClick(object? sender, RoutedEventArgs e) => ShowColors(true);

    private void OnBoldClick(object? sender, RoutedEventArgs e) => BoldToggled?.Invoke();

    private void OnItalicClick(object? sender, RoutedEventArgs e) => ItalicToggled?.Invoke();

    private void OnSmallerClick(object? sender, RoutedEventArgs e) => SizeStepped?.Invoke(false);

    private void OnLargerClick(object? sender, RoutedEventArgs e) => SizeStepped?.Invoke(true);
}
