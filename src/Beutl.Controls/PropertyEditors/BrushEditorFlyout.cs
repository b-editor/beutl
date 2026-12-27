using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using FluentAvalonia.UI.Controls.Primitives;
using FluentAvalonia.UI.Media;

namespace Beutl.Controls.PropertyEditors;

public enum BrushType
{
    SolidColorBrush,

    LinearGradientBrush,

    ConicGradientBrush,

    RadialGradientBrush,

    Null,

    DrawableBrush,

    Presenter,

    PerlinNoiseBrush
}

public sealed partial class BrushEditorFlyout : FAPickerFlyoutBase
{
    // What the presenter shows as it is here. The properties are made in another file, so not before all of them are.
    private static AvaloniaProperty[] Shown => field ??=
    [
        BrushProperty, OriginalBrushProperty, BackgroundStopsProperty, TitleProperty, MenuProperty, FieldsProperty, DetailsProperty,
        SolidOpacityProperty,
    ];

    private readonly SimpleColorPicker _picker = new()
    {
        [!StyledElement.ThemeProperty] = new DynamicResourceExtension("SimpleColorPickerWithFields"),
    };
    // The last color this opening of the flyout applied, if any.
    private Color? _appliedColor;
    private ColorPaletteService? _paletteService;

    [GeneratedStyledProperty(AddOwnerFrom = typeof(BrushEditorFlyoutPresenter))]
    public partial Brush? Brush { get; set; }

    [GeneratedStyledProperty(AddOwnerFrom = typeof(BrushEditorFlyoutPresenter))]
    public partial Media.Brush? OriginalBrush { get; set; }

    [GeneratedStyledProperty(AddOwnerFrom = typeof(BrushEditorFlyoutPresenter))]
    public partial GradientStops? BackgroundStops { get; set; }

    [GeneratedStyledProperty(AddOwnerFrom = typeof(BrushEditorFlyoutPresenter))]
    public partial string? Title { get; set; }

    // What the button in the head opens.
    [GeneratedStyledProperty(AddOwnerFrom = typeof(BrushEditorFlyoutPresenter))]
    public partial FlyoutBase? Menu { get; set; }

    // The settings of the brush below its colors, and those on the page behind.
    [GeneratedStyledProperty(AddOwnerFrom = typeof(BrushEditorFlyoutPresenter))]
    public partial object? Fields { get; set; }

    [GeneratedStyledProperty(AddOwnerFrom = typeof(BrushEditorFlyoutPresenter))]
    public partial object? Details { get; set; }

    [GeneratedStyledProperty(AddOwnerFrom = typeof(BrushEditorFlyoutPresenter))]
    public partial double? SolidOpacity { get; set; }

    // The field beside that of the color, in place of the color's own opacity.
    internal object? OpacityField
    {
        get => _picker.TrailingField;
        set => _picker.TrailingField = value;
    }

    // The picker of the window, for what its host puts into the field of the color.
    internal SimpleColorPicker Picker => _picker;

    // ドラッグ操作中または、Colorプロパティの変更
    public event EventHandler<(int OldIndex, int NewIndex, GradientStop Object)>? GradientStopChanged;

    // ドラッグ操作完了または、Colorプロパティの確定
    public event EventHandler<(int OldIndex, int NewIndex, GradientStop Object, ImmutableGradientStop OldObject)>? GradientStopConfirmed;

    public event EventHandler<(int Index, GradientStop Object)>? GradientStopDeleted;

    public event EventHandler<(int Index, GradientStop Object)>? GradientStopAdded;

    public event EventHandler<(Color2 OldValue, Color2 NewValue)>? ColorChanged;

    public event EventHandler<(Color2 OldValue, Color2 NewValue)>? ColorConfirmed;

    public event EventHandler<double>? SolidOpacityChanged;

    public event EventHandler<(double OldValue, double NewValue)>? SolidOpacityConfirmed;

    public event EventHandler<BrushType>? BrushTypeChanged;

    public event EventHandler? GradientFlipped;

    public event EventHandler? GradientRotated;

    protected override Control CreatePresenter()
    {
        var pfp = new BrushEditorFlyoutPresenter { Content = _picker };
        CopyStateTo(pfp);
        pfp.CloseClicked += (_, _) => Hide();
        pfp.KeyDown += (_, e) => OnKeyDown(pfp, e);
        pfp.GradientStopChanged += (_, t) => GradientStopChanged?.Invoke(this, t);
        pfp.GradientStopConfirmed += (_, t) =>
        {
            // A stop moved without changing its color uses no color.
            if (t.Object.Color != t.OldObject.Color)
            {
                _appliedColor = t.Object.Color;
            }

            GradientStopConfirmed?.Invoke(this, t);
        };
        pfp.GradientStopDeleted += (_, t) => GradientStopDeleted?.Invoke(this, t);
        pfp.GradientStopAdded += (_, t) => GradientStopAdded?.Invoke(this, t);
        pfp.ColorChanged += (_, t) => ColorChanged?.Invoke(this, t);
        pfp.ColorConfirmed += (_, t) =>
        {
            _appliedColor = (Color)t.NewValue;
            ColorConfirmed?.Invoke(this, t);
        };
        pfp.SolidOpacityChanged += (_, t) => SolidOpacityChanged?.Invoke(this, t);
        pfp.SolidOpacityConfirmed += (_, t) => SolidOpacityConfirmed?.Invoke(this, t);
        pfp.BrushTypeChanged += (_, t) => BrushTypeChanged?.Invoke(this, t);
        pfp.GradientFlipped += (_, _) => GradientFlipped?.Invoke(this, EventArgs.Empty);
        pfp.GradientRotated += (_, _) => GradientRotated?.Invoke(this, EventArgs.Empty);
        pfp.GetObservable(BrushEditorFlyoutPresenter.BrushProperty)
            .Subscribe(b => Brush = b);

        return pfp;
    }

    // Enter ends what is typed and stays in the window; otherwise it closes it, as Escape does from the first page.
    private void OnKeyDown(BrushEditorFlyoutPresenter presenter, KeyEventArgs e)
    {
        if (e.Handled || e.Key is not (Key.Enter or Key.Escape)) return;

        e.Handled = true;
        if (e.Key == Key.Enter && e.Source is TextBox)
            TopLevel.GetTopLevel(presenter)?.FocusManager?.Focus(null);
        else if (e.Key == Key.Escape && presenter.IsDetailsOpen)
            presenter.IsDetailsOpen = false;
        else
            Hide();
    }

    protected override void OnConfirmed()
    {
        Hide();
    }

    protected override void OnOpened()
    {
        base.OnOpened();
        _appliedColor = null;
        _paletteService = ColorPaletteService.GetService(Popup);
    }

    // The last color the flyout applied joins the recent colors, rather than each step of a drag.
    protected override void OnClosed()
    {
        base.OnClosed();
        ColorPaletteService? palettes = _paletteService;
        _paletteService = null;
        if (_appliedColor is { } color)
        {
            _appliedColor = null;
            palettes?.AddRecentColor(color);
        }
    }

    protected override void OnOpening(CancelEventArgs args)
    {
        base.OnOpening(args);

        if (Popup.Child is BrushEditorFlyoutPresenter pfp)
        {
            pfp.ShowHideButtons = ShouldShowConfirmationButtons();
            pfp.IsDetailsOpen = false;
            CopyStateTo(pfp);
        }

        Popup.IsLightDismissEnabled = false;
    }

    private void CopyStateTo(BrushEditorFlyoutPresenter presenter)
    {
        foreach (AvaloniaProperty property in Shown)
            presenter.SetValue(property, GetValue(property));
    }

    protected override bool ShouldShowConfirmationButtons() => false;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (Popup.Child is BrushEditorFlyoutPresenter pfp && Shown.Contains(change.Property))
            pfp.SetValue(change.Property, change.NewValue);
    }
}
