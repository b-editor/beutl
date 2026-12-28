using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Language;
using Beutl.Reactive;
using FluentAvalonia.UI.Media;
using Reactive.Bindings.Extensions;

namespace Beutl.Controls.PropertyEditors;

// The window of a brush: what kind it is, its colors, then the fields of its host for what is set often. The others are on a page
// behind these.
public partial class BrushEditorFlyoutPresenter : DraggablePickerFlyoutPresenter
{
    private const string Solid = ":solid";
    private const string Gradient = ":gradient";
    private const string DetailsOpen = ":details-open";
    private readonly CompositeDisposable _disposables = [];
    private TabStrip? _kindTabs;
    private TabStrip? _gradientTypeTabs;
    private Button? _rotateButton;
    private Button? _detailsButton;
    private Button? _backButton;
    private GradientStopsSlider? _gradientStopsSlider;
    // The stop whose position is being typed or dragged in its field, as it was before.
    private (int Index, double Offset)? _movedStop;
    private bool _isSyncing;

    // ドラッグ操作中
    public event EventHandler<(int OldIndex, int NewIndex, GradientStop Object)>? GradientStopChanged;

    // ドラッグ操作完了
    public event EventHandler<(int OldIndex, int NewIndex, GradientStop Object, ImmutableGradientStop OldObject)>? GradientStopConfirmed;

    public event EventHandler<(int Index, GradientStop Object)>? GradientStopDeleted;

    public event EventHandler<(int Index, GradientStop Object)>? GradientStopAdded;

    public event EventHandler<(Color2 OldValue, Color2 NewValue)>? ColorChanged;

    public event EventHandler<(Color2 OldValue, Color2 NewValue)>? ColorConfirmed;

    // While SolidOpacity is set, in percent.
    public event EventHandler<double>? SolidOpacityChanged;

    public event EventHandler<(double OldValue, double NewValue)>? SolidOpacityConfirmed;

    public event EventHandler<BrushType>? BrushTypeChanged;

    public event EventHandler? GradientFlipped;

    public event EventHandler? GradientRotated;

    public BrushEditorFlyoutPresenter()
    {
        StopPosition = new NumberSliderEditor<float>
        {
            EditorStyle = PropertyEditorStyle.Field,
            Header = Strings.GradientStop_Position,
            UnitSymbol = "%",
            [!ThemeProperty] = new DynamicResourceExtension("NumberSliderFieldEditorTheme"),
        };
        StopPosition.ValueChanged += OnStopPositionChanged;
        StopPosition.ValueConfirmed += OnStopPositionConfirmed;
        StopPosition.OpenDragSession = (owner, stop) => OpenStopPositionDrag?.Invoke(owner, () =>
        {
            stop();
            // One that is taken back is not confirmed.
            _movedStop = null;
        });
    }

    [GeneratedStyledProperty]
    public partial Brush? Brush { get; set; }

    [GeneratedStyledProperty]
    public partial Media.Brush? OriginalBrush { get; set; }

    [GeneratedStyledProperty]
    public partial GradientStops? BackgroundStops { get; set; }

    [GeneratedStyledProperty]
    public partial string? Title { get; set; }

    // What the button in the head opens.
    [GeneratedStyledProperty]
    public partial FlyoutBase? Menu { get; set; }

    [GeneratedStyledProperty]
    public partial object? Fields { get; set; }

    // The page behind the first, or null for a brush without one.
    [GeneratedStyledProperty]
    public partial object? Details { get; set; }

    [GeneratedStyledProperty]
    public partial bool IsDetailsOpen { get; set; }

    // How opaque a solid brush is, in percent, for a host that edits it apart from the color. The picker then shows it in place of
    // the opacity of the color, which stays as it is.
    [GeneratedStyledProperty]
    public partial double? SolidOpacity { get; set; }

    // Whether a stop, the number of its position, or the color picker's spectrum, sliders or previewer, is being dragged.
    public bool IsDragging
        => _gradientStopsSlider?.IsDragging == true
           || StopPosition.ValueDragOwner is not null
           || Content is SimpleColorPicker { IsDragging: true };

    // The field for the position of the selected stop.
    internal NumberSliderEditor<float> StopPosition { get; }

    // Opens what makes a drag on that field one undo step, given the control that is dragged and what stops the drag.
    internal Func<Control, Action, IPropertyEditorDragSession?>? OpenStopPositionDrag { get; set; }

    private GradientStop? SelectedStop => _gradientStopsSlider?.SelectedStop;

    internal event EventHandler? SelectedStopChanged;

    // Where the selected stop is among the others, or -1 without one.
    internal int SelectedStopIndex
    {
        get => SelectedStop is { } stop ? _gradientStopsSlider!.Stops?.IndexOf(stop) ?? -1 : -1;
        set
        {
            if (value != SelectedStopIndex && _gradientStopsSlider?.Stops is { } stops && value >= 0 && value < stops.Count)
                _gradientStopsSlider.SelectedStop = stops[value];
        }
    }

    // Ends the stop or color drag in progress without confirming it, for a host that ended the gesture itself.
    public void StopDrag()
    {
        _gradientStopsSlider?.StopDrag();
        (Content as SimpleColorPicker)?.StopDrag();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BrushProperty)
        {
            OnBrushChanged(change);
        }
        else if (change.Property == OriginalBrushProperty)
        {
            // The other page is about the kind of brush it was opened for.
            if (change.OldValue?.GetType() != change.NewValue?.GetType()) IsDetailsOpen = false;
            ShowKind();
            // The preview's stops come before this, when the picker still belongs to the kind of brush shown until now.
            if (SelectedStop is { } stop) OnSelectedStopColorChanged(stop.Color);
        }
        else if (change.Property == SolidOpacityProperty)
        {
            ShowSolidColor();
        }
        else if (change.Property == DetailsProperty || change.Property == IsDetailsOpenProperty)
        {
            ShowPage();
        }
        else if (change.Property == ContentProperty)
        {
            OnContentChanged(change);
        }
    }

    private void ShowPage()
    {
        bool showsDetails = IsDetailsOpen && Details is not null;
        if (showsDetails == PseudoClasses.Contains(DetailsOpen)) return;

        bool hasFocus = IsKeyboardFocusWithin;
        PseudoClasses.Set(DetailsOpen, showsDetails);
        // The button that was pressed is gone. Without the focus in it, the window would not get the next key, such as Escape.
        if (hasFocus) (showsDetails ? _backButton : _detailsButton)?.Focus();
    }

    private void OnBrushChanged(AvaloniaPropertyChangedEventArgs change)
    {
        if (change.OldValue is GradientBrush oldGradientBrush)
        {
            oldGradientBrush.PropertyChanged -= OnGradientBrushPropertyChanged;
            if (_gradientStopsSlider != null)
            {
                _gradientStopsSlider.Stops = null;
            }
        }

        if (change.NewValue is GradientBrush newGradientBrush)
        {
            newGradientBrush.PropertyChanged += OnGradientBrushPropertyChanged;
            ShowStops(newGradientBrush.GradientStops);
        }

        if (change.OldValue is SolidColorBrush oldSolid)
        {
            oldSolid.PropertyChanged -= OnSolidBrushPropertyChanged;
        }

        if (change.NewValue is SolidColorBrush newSolid)
        {
            newSolid.PropertyChanged += OnSolidBrushPropertyChanged;
            ShowSolidColor();
        }
    }

    private void ShowStops(GradientStops? stops)
    {
        if (_gradientStopsSlider == null) return;

        _gradientStopsSlider.Stops = stops;
        _gradientStopsSlider.SelectedStop = stops?.FirstOrDefault();
    }

    // Follows the color the model gives the brush, as after Undo or a cancelled drag.
    private void OnSolidBrushPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == SolidColorBrush.ColorProperty) ShowSolidColor();
    }

    private void ShowSolidColor()
    {
        if (Brush is SolidColorBrush solid && Content is SimpleColorPicker { IsDragging: false } picker)
            picker.Color = SolidOpacity is { } opacity ? WithAlpha(solid.Color, ToAlpha(opacity)) : solid.Color;
    }

    private static byte ToAlpha(double opacity) => (byte)Math.Round(Math.Clamp(opacity, 0, 100) * 2.55);

    private static Color WithAlpha(Color color, byte alpha) => new(alpha, color.R, color.G, color.B);

    private void OnContentChanged(AvaloniaPropertyChangedEventArgs change)
    {
        if (change.OldValue is SimpleColorPicker oldValue)
        {
            oldValue.ColorChanged -= OnColorPickerColorChanged;
            oldValue.ColorConfirmed -= OnColorPickerColorConfirmed;
        }

        if (change.NewValue is SimpleColorPicker newValue)
        {
            newValue.ColorChanged += OnColorPickerColorChanged;
            newValue.ColorConfirmed += OnColorPickerColorConfirmed;
            ShowKind();
        }
    }

    private void OnGradientBrushPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == GradientBrush.GradientStopsProperty) ShowStops(e.NewValue as GradientStops);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        _disposables.Clear();
        base.OnApplyTemplate(e);
        _kindTabs = e.NameScope.Find<TabStrip>("KindTabs");
        _gradientTypeTabs = e.NameScope.Find<TabStrip>("GradientTypeTabs");
        _rotateButton = e.NameScope.Find<Button>("RotateButton");
        _detailsButton = e.NameScope.Find<Button>("DetailsButton");
        _backButton = e.NameScope.Find<Button>("BackButton");
        _gradientStopsSlider = e.NameScope.Find<GradientStopsSlider>("GradientStopsSlider");

        ShowKind();
        _kindTabs?.AddDisposableHandler(SelectingItemsControl.SelectionChangedEvent, OnKindSelected)
            .DisposeWith(_disposables);
        _gradientTypeTabs?.AddDisposableHandler(SelectingItemsControl.SelectionChangedEvent, OnGradientTypeSelected)
            .DisposeWith(_disposables);
        OnClick(e.NameScope.Find<Button>("FlipButton"), () => GradientFlipped?.Invoke(this, EventArgs.Empty));
        OnClick(_rotateButton, () => GradientRotated?.Invoke(this, EventArgs.Empty));
        OnClick(_detailsButton, () => IsDetailsOpen = true);
        OnClick(_backButton, () => IsDetailsOpen = false);

        if (_gradientStopsSlider != null)
        {
            SubscribeGradientStopsSlider(_gradientStopsSlider);
        }

        void OnClick(Button? button, Action action)
            => button?.AddDisposableHandler(Button.ClickEvent, (_, _) => action()).DisposeWith(_disposables);
    }

    private void SubscribeGradientStopsSlider(GradientStopsSlider slider)
    {
        if (Brush is GradientBrush { GradientStops: { } stops }) ShowStops(stops);

        IObservable<GradientStop?> selected = slider.GetObservable(GradientStopsSlider.SelectedStopProperty);
        selected
            // The preview's color can arrive after the stop is selected.
            .Select(stop => stop?.GetObservable(GradientStop.ColorProperty) ?? Observable.Empty<Color>())
            .Switch()
            .Subscribe(OnSelectedStopColorChanged)
            .DisposeWith(_disposables);
        selected
            .Do(_ => _movedStop = null)
            .Select(stop => stop?.GetObservable(GradientStop.OffsetProperty) ?? Observable.Empty<double>())
            .Switch()
            .Subscribe(offset => StopPosition.Value = (float)(offset * 100))
            .DisposeWith(_disposables);
        // It has another place among the others after it was moved past one.
        selected.Select(_ => Unit.Default)
            .Merge(slider.GetObservable(GradientStopsSlider.StopsProperty)
                .Select(stops => stops?.CollectionChangedAsObservable().Select(_ => Unit.Default) ?? Observable.Empty<Unit>())
                .Switch())
            .Subscribe(_ => SelectedStopChanged?.Invoke(this, EventArgs.Empty))
            .DisposeWith(_disposables);

        Observable.FromEventPattern<(int OldIndex, int NewIndex, GradientStop Object)>(slider, nameof(slider.Changed))
            .Subscribe(t => GradientStopChanged?.Invoke(this, t.EventArgs))
            .DisposeWith(_disposables);

        Observable.FromEventPattern<(int OldIndex, int NewIndex, GradientStop Object, ImmutableGradientStop OldObject)>(slider, nameof(slider.Confirmed))
            .Subscribe(t => GradientStopConfirmed?.Invoke(this, t.EventArgs))
            .DisposeWith(_disposables);

        Observable.FromEventPattern<(int Index, GradientStop Object)>(slider, nameof(slider.Added))
            .Subscribe(t => GradientStopAdded?.Invoke(this, t.EventArgs))
            .DisposeWith(_disposables);

        Observable.FromEventPattern<(int Index, GradientStop Object)>(slider, nameof(slider.Deleted))
            .Subscribe(t => GradientStopDeleted?.Invoke(this, t.EventArgs))
            .DisposeWith(_disposables);
    }

    // The place of brush among the kinds, or -1 for one that is not offered there, such as one of an extension.
    private static int KindOf(Media.Brush? brush) => brush switch
    {
        null => 0,
        Media.SolidColorBrush => 1,
        Media.GradientBrush => 2,
        Media.DrawableBrush => 3,
        Media.PerlinNoiseBrush => 4,
        _ => -1,
    };

    private static int GradientTypeOf(Media.Brush? brush) => brush switch
    {
        Media.LinearGradientBrush => 0,
        Media.RadialGradientBrush => 1,
        Media.ConicGradientBrush => 2,
        _ => -1,
    };

    private void ShowKind()
    {
        int kind = KindOf(OriginalBrush);
        int gradientType = GradientTypeOf(OriginalBrush);
        PseudoClasses.Set(Solid, kind == 1);
        PseudoClasses.Set(Gradient, kind == 2);
        if (Content is SimpleColorPicker picker)
        {
            picker.LeadingField = kind == 2 ? StopPosition : null;
            picker.Classes.Set("tall", kind == 1);
        }

        // One color around the center looks the same however it is turned.
        _rotateButton?.IsEnabled = gradientType != 1;
        if (_kindTabs is null || _gradientTypeTabs is null) return;

        _isSyncing = true;
        try
        {
            _kindTabs.SelectedIndex = kind;
            // Another kind keeps the type for the next gradient.
            if (gradientType >= 0) _gradientTypeTabs.SelectedIndex = gradientType;
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void OnKindSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_isSyncing || _kindTabs is null || _kindTabs.SelectedIndex == KindOf(OriginalBrush)) return;

        switch (_kindTabs.SelectedIndex)
        {
            case 0:
                Ask(BrushType.Null);
                break;
            case 1:
                Ask(BrushType.SolidColorBrush);
                break;
            case 2:
                Ask(SelectedGradientType());
                break;
            case 3:
                Ask(BrushType.DrawableBrush);
                break;
            case 4:
                Ask(BrushType.PerlinNoiseBrush);
                break;
        }
    }

    private void OnGradientTypeSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (!_isSyncing && OriginalBrush is Media.GradientBrush && _gradientTypeTabs?.SelectedIndex != GradientTypeOf(OriginalBrush))
            Ask(SelectedGradientType());
    }

    private BrushType SelectedGradientType() => _gradientTypeTabs?.SelectedIndex switch
    {
        1 => BrushType.RadialGradientBrush,
        2 => BrushType.ConicGradientBrush,
        _ => BrushType.LinearGradientBrush,
    };

    // A host that turns it down keeps its brush, which the tabs then show again.
    private void Ask(BrushType type)
    {
        BrushTypeChanged?.Invoke(this, type);
        ShowKind();
    }

    private void OnStopPositionChanged(object? sender, PropertyEditorValueChangedEventArgs e)
    {
        if (e is not PropertyEditorValueChangedEventArgs<float> { NewValue: var value }
            || SelectedStop is not { } stop
            || _gradientStopsSlider?.Stops is not { } stops)
        {
            return;
        }

        int index = stops.IndexOf(stop);
        if (index < 0) return;

        _movedStop ??= (index, stop.Offset);
        stop.Offset = Math.Clamp(value, 0, 100) / 100;
        int place = stops.Index().Count(other => other.Item != stop
            && (other.Item.Offset < stop.Offset || (other.Item.Offset == stop.Offset && other.Index < index)));
        GradientStopChanged?.Invoke(this, (index, place, stop));
    }

    private void OnStopPositionConfirmed(object? sender, PropertyEditorValueChangedEventArgs e)
    {
        if (_movedStop is not { } start || SelectedStop is not { } stop || _gradientStopsSlider?.Stops is not { } stops) return;

        _movedStop = null;
        GradientStopConfirmed?.Invoke(this, (start.Index, stops.IndexOf(stop), stop, new(start.Offset, stop.Color)));
    }

    private void OnColorPickerColorConfirmed(SimpleColorPicker sender, (Color2 OldValue, Color2 NewValue) args)
    {
        if (SelectedStop is { } stop && _gradientStopsSlider?.Stops is { } stops)
        {
            stop.Color = args.NewValue;
            int index = stops.IndexOf(stop);
            GradientStopConfirmed?.Invoke(this, (index, index, stop, new(stop.Offset, args.OldValue)));
        }
        else if (Brush is SolidColorBrush solid)
        {
            if (SolidOpacity is null)
            {
                ColorConfirmed?.Invoke(this, args);
                return;
            }

            if (args.OldValue.A != args.NewValue.A)
                SolidOpacityConfirmed?.Invoke(this, (ToPercent(args.OldValue), ToPercent(args.NewValue)));
            (Color2 oldColor, Color2 newColor) = (OwnColor(args.OldValue, solid), OwnColor(args.NewValue, solid));
            if (oldColor != newColor) ColorConfirmed?.Invoke(this, (oldColor, newColor));
        }
    }

    private void OnColorPickerColorChanged(SimpleColorPicker sender, (Color2 OldValue, Color2 NewValue) args)
    {
        if (SelectedStop is { } stop && _gradientStopsSlider?.Stops is { } stops)
        {
            if (stop.Color != (Color)args.NewValue)
            {
                stop.Color = args.NewValue;
                int index = stops.IndexOf(stop);
                GradientStopChanged?.Invoke(this, (index, index, stop));
            }
        }
        // Showing the brush's own color, as on opening or when following the playhead, is not an edit.
        else if (Brush is SolidColorBrush solid)
        {
            if (SolidOpacity is { } opacity && ToAlpha(opacity) != args.NewValue.A)
                SolidOpacityChanged?.Invoke(this, ToPercent(args.NewValue));
            Color2 color = OwnColor(args.NewValue, solid);
            if (solid.Color != (Color)color)
            {
                Color2 oldColor = OwnColor(args.OldValue, solid);
                solid.Color = color;
                ColorChanged?.Invoke(this, (oldColor, color));
            }
        }
    }

    // What of the picker's color belongs to the brush's own.
    private Color2 OwnColor(Color2 picked, SolidColorBrush solid) => SolidOpacity is null ? picked : picked.WithAlpha(solid.Color.A);

    private static double ToPercent(Color2 color) => Math.Round(color.Af * 100);

    private void OnSelectedStopColorChanged(Color color)
    {
        if (Content is SimpleColorPicker { IsDragging: false } colorPicker
            && OriginalBrush is Media.GradientBrush
            && (Color)colorPicker.Color != color)
        {
            colorPicker.Color = color;
        }
    }
}
