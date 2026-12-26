using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Beutl.Agents;
using FluentIcons.Common;

namespace Beutl.Editor.Components.AgentTab.Views;

// The compare node: a before and an after image, either under a draggable split or side by side. Images are decoded off
// the UI thread while the card is in the visual tree and released when it leaves.
internal sealed class AgentCompareCard : Border
{
    private const int DecodeExtent = 1280;

    private readonly AgentUiCompareNode _node;
    private readonly AgentUiSurfaceServices _services;
    private readonly AgentCompareSlider _slider = new() { Name = "CompareSlider" };
    private readonly Panel _splitView;
    private readonly AgentUiColumnsPanel _sideBySideView;
    private readonly Control _splitPlaceholder = AgentUiImageSource.CreatePlaceholder();
    private readonly Side _before;
    private readonly Side _after;
    private CancellationTokenSource? _loading;

    public AgentCompareCard(AgentUiCompareNode node, AgentUiSurfaceServices services)
    {
        _node = node;
        _services = services;
        string beforeLabel = node.Before.Label ?? AgentStrings.SurfaceCompareBefore;
        string afterLabel = node.After.Label ?? AgentStrings.SurfaceCompareAfter;
        _before = new Side(beforeLabel);
        _after = new Side(afterLabel);

        AutomationProperties.SetName(_slider, AgentStrings.SurfaceCompareDivider);
        _slider.Bind(
            AgentCompareSlider.DividerBrushProperty,
            _slider.GetResourceObservable("TextFillColorPrimaryBrush")
        );
        _slider.Bind(
            AgentCompareSlider.HandleBrushProperty,
            _slider.GetResourceObservable("AccentFillColorDefaultBrush")
        );
        _slider.Bind(
            AgentCompareSlider.PlaceholderBrushProperty,
            _slider.GetResourceObservable("ControlAltFillColorTertiaryBrush")
        );
        _splitPlaceholder.IsVisible = false;
        _splitPlaceholder.IsHitTestVisible = false;
        _splitView = new Panel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                new Border
                {
                    CornerRadius = new CornerRadius(6),
                    ClipToBounds = true,
                    Child = _slider,
                },
                CreateLabel(beforeLabel, HorizontalAlignment.Left),
                CreateLabel(afterLabel, HorizontalAlignment.Right),
                _splitPlaceholder,
            },
        };

        // Side by side while each image keeps a useful width; a narrow card stacks them instead.
        _sideBySideView = new AgentUiColumnsPanel
        {
            MinColumnWidth = 180,
            MaxColumns = 2,
            Spacing = AgentCardChrome.GridGutter,
        };
        _sideBySideView.Children.Add(_before.Root);
        _sideBySideView.Children.Add(_after.Root);
        _before.Button.Click += async (_, _) => await OpenAsync(_before);
        _after.Button.Click += async (_, _) => await OpenAsync(_after);

        ModeToggle = new ToggleButton
        {
            Name = "CompareModeToggle",
            Padding = new Thickness(8, 4),
            MinHeight = 28,
            HorizontalAlignment = HorizontalAlignment.Left,
            IsChecked = node.Mode == AgentUiCompareMode.SideBySide,
            Content = AgentCardChrome.IconLabel(Icon.LayoutColumnTwo, AgentStrings.SurfaceCompareSideBySide),
        };
        AgentCardChrome.UseQuietActionTheme(ModeToggle);
        AutomationProperties.SetName(ModeToggle, AgentStrings.SurfaceCompareSideBySide);
        ModeToggle.IsCheckedChanged += (_, _) => UpdateMode();

        Child = new StackPanel
        {
            Spacing = AgentCardChrome.SectionSpacing,
            Children = { ModeToggle, _splitView, _sideBySideView },
        };
        UpdateMode();
    }

    internal AgentCompareSlider Slider => _slider;
    internal ToggleButton ModeToggle { get; }
    internal bool IsSideBySide => ModeToggle.IsChecked == true;
    internal Task ImagesLoaded { get; private set; } = Task.CompletedTask;
    internal bool ShowsPlaceholder => _splitPlaceholder.IsVisible;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _loading = new CancellationTokenSource();
        ImagesLoaded = LoadAsync(_loading.Token);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _loading?.Cancel();
        _loading?.Dispose();
        _loading = null;
        SetImages((null, null), (null, null), failed: false);
    }

    private Task LoadAsync(CancellationToken ct) =>
        AgentUiImageSource.LoadAsync(
            [_node.Before.Image, _node.After.Image],
            _services.ProjectDirectory,
            DecodeExtent,
            DecodeExtent,
            ct,
            loaded => SetImages(loaded[0], loaded[1], failed: true)
        );

    // failed shows placeholders for the images that did not load.
    private void SetImages((string? Path, Bitmap? Bitmap) before, (string? Path, Bitmap? Bitmap) after, bool failed)
    {
        Bitmap? oldBefore = _slider.Before;
        Bitmap? oldAfter = _slider.After;
        _slider.Before = before.Bitmap;
        _slider.After = after.Bitmap;
        if (oldBefore != before.Bitmap)
            oldBefore?.Dispose();
        if (oldAfter != after.Bitmap)
            oldAfter?.Dispose();
        _before.Set(before.Path, before.Bitmap, failed);
        _after.Set(after.Path, after.Bitmap, failed);
        _splitPlaceholder.IsVisible = failed && (before.Bitmap is null || after.Bitmap is null);
    }

    private void UpdateMode()
    {
        _splitView.IsVisible = !IsSideBySide;
        _sideBySideView.IsVisible = IsSideBySide;
    }

    private static Task OpenAsync(Side side) =>
        side.Path is { } path
            ? AgentUiImageSource.OpenLightboxAsync(side.Button, side.Label, path)
            : Task.CompletedTask;

    private static Control CreateLabel(string text, HorizontalAlignment alignment)
    {
        var label = new Border
        {
            Margin = new Thickness(6),
            Padding = new Thickness(6, 1, 6, 2),
            CornerRadius = new CornerRadius(4),
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Opacity = 0.9,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 160,
            },
        };
        label.Bind(BackgroundProperty, label.GetResourceObservable("SolidBackgroundFillColorBaseBrush"));
        return label;
    }

    private sealed class Side
    {
        private readonly Image _image = new() { Stretch = Stretch.Uniform, MaxHeight = 240 };
        private readonly Control _placeholder = AgentUiImageSource.CreatePlaceholder();

        public Side(string label)
        {
            Label = label;
            _placeholder.IsVisible = false;
            var box = new Border
            {
                MinHeight = 96,
                CornerRadius = new CornerRadius(6),
                ClipToBounds = true,
                Child = new Panel { Children = { _image, _placeholder } },
            };
            box.Bind(Border.BackgroundProperty, box.GetResourceObservable("ControlAltFillColorTertiaryBrush"));
            Button = new Button
            {
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = box,
            };
            AgentCardChrome.UseQuietActionTheme(Button);
            AutomationProperties.SetName(Button, label);
            Root = new StackPanel
            {
                Spacing = 3,
                Children =
                {
                    Button,
                    new TextBlock
                    {
                        Text = label,
                        Classes = { "agent-caption" },
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    },
                },
            };
        }

        public string Label { get; }
        public Button Button { get; }
        public StackPanel Root { get; }
        public string? Path { get; private set; }

        // The slider owns the bitmap's lifetime; both views show the same one.
        public void Set(string? path, Bitmap? bitmap, bool failed)
        {
            _image.Source = bitmap;
            Path = bitmap is null ? null : path;
            _placeholder.IsVisible = failed && bitmap is null;
        }
    }
}

// Draws the before image left of a vertical divider and the after image right of it, both fitted into the same box.
// Drag anywhere to move the divider; Left and Right move it by a twentieth, Home and End to the edges.
internal sealed class AgentCompareSlider : Control
{
    public static readonly StyledProperty<Bitmap?> BeforeProperty = AvaloniaProperty.Register<
        AgentCompareSlider,
        Bitmap?
    >(nameof(Before));
    public static readonly StyledProperty<Bitmap?> AfterProperty = AvaloniaProperty.Register<
        AgentCompareSlider,
        Bitmap?
    >(nameof(After));
    public static readonly StyledProperty<double> SplitProperty = AvaloniaProperty.Register<AgentCompareSlider, double>(
        nameof(Split),
        0.5,
        coerce: (_, value) => double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0.5
    );
    public static readonly StyledProperty<IBrush?> DividerBrushProperty = AvaloniaProperty.Register<
        AgentCompareSlider,
        IBrush?
    >(nameof(DividerBrush));
    public static readonly StyledProperty<IBrush?> HandleBrushProperty = AvaloniaProperty.Register<
        AgentCompareSlider,
        IBrush?
    >(nameof(HandleBrush));
    public static readonly StyledProperty<IBrush?> PlaceholderBrushProperty = AvaloniaProperty.Register<
        AgentCompareSlider,
        IBrush?
    >(nameof(PlaceholderBrush));

    internal const double KeyStep = 0.05;
    private const double MaxImageHeight = 320;
    private const double DefaultAspect = 9.0 / 16.0;
    private bool _dragging;

    static AgentCompareSlider()
    {
        AffectsRender<AgentCompareSlider>(
            BeforeProperty,
            AfterProperty,
            SplitProperty,
            DividerBrushProperty,
            HandleBrushProperty,
            PlaceholderBrushProperty,
            IsFocusedProperty
        );
        AffectsMeasure<AgentCompareSlider>(BeforeProperty, AfterProperty);
        FocusableProperty.OverrideDefaultValue<AgentCompareSlider>(true);
        CursorProperty.OverrideDefaultValue<AgentCompareSlider>(new Cursor(StandardCursorType.SizeWestEast));
    }

    public Bitmap? Before
    {
        get => GetValue(BeforeProperty);
        set => SetValue(BeforeProperty, value);
    }
    public Bitmap? After
    {
        get => GetValue(AfterProperty);
        set => SetValue(AfterProperty, value);
    }
    public double Split
    {
        get => GetValue(SplitProperty);
        set => SetValue(SplitProperty, value);
    }
    public IBrush? DividerBrush
    {
        get => GetValue(DividerBrushProperty);
        set => SetValue(DividerBrushProperty, value);
    }
    public IBrush? HandleBrush
    {
        get => GetValue(HandleBrushProperty);
        set => SetValue(HandleBrushProperty, value);
    }
    public IBrush? PlaceholderBrush
    {
        get => GetValue(PlaceholderBrushProperty);
        set => SetValue(PlaceholderBrushProperty, value);
    }

    private double Aspect
    {
        get
        {
            PixelSize? size = (After ?? Before)?.PixelSize;
            return size is { Width: > 0, Height: > 0 } pixels ? (double)pixels.Height / pixels.Width : DefaultAspect;
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsFinite(availableSize.Width) ? availableSize.Width : 320;
        double height = width * Aspect;
        if (height > MaxImageHeight)
        {
            height = MaxImageHeight;
            width = height / Aspect;
        }
        return new Size(width, height);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        double x = Math.Round(bounds.Width * Split);
        if (PlaceholderBrush is { } placeholder)
            context.FillRectangle(placeholder, bounds);
        if (After is { } after)
            DrawFitted(context, after, bounds);
        if (Before is { } before)
        {
            using (context.PushClip(new Rect(0, 0, x, bounds.Height)))
            {
                if (PlaceholderBrush is { } beforeFill)
                    context.FillRectangle(beforeFill, bounds);
                DrawFitted(context, before, bounds);
            }
        }
        else if (PlaceholderBrush is { } beforeFill)
        {
            context.FillRectangle(beforeFill, new Rect(0, 0, x, bounds.Height));
        }

        if (DividerBrush is { } divider)
            context.FillRectangle(divider, new Rect(x - 1, 0, 2, bounds.Height));
        if (HandleBrush is { } handle)
        {
            var knob = new Rect(x - 4, bounds.Height / 2 - 14, 8, 28);
            context.DrawRectangle(
                handle,
                IsFocused && DividerBrush is { } ring ? new Pen(ring, 1.5) : null,
                knob,
                4,
                4
            );
        }
    }

    private static void DrawFitted(DrawingContext context, Bitmap bitmap, Rect bounds)
    {
        var source = new Rect(bitmap.Size);
        double scale = Math.Min(bounds.Width / source.Width, bounds.Height / source.Height);
        var size = new Size(source.Width * scale, source.Height * scale);
        var destination = new Rect(
            bounds.X + (bounds.Width - size.Width) / 2,
            bounds.Y + (bounds.Height - size.Height) / 2,
            size.Width,
            size.Height
        );
        context.DrawImage(bitmap, source, destination);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        _dragging = true;
        e.Pointer.Capture(this);
        Focus(NavigationMethod.Pointer);
        MoveTo(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging)
            return;
        MoveTo(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging)
            return;
        _dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragging = false;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        double? split = e.Key switch
        {
            Key.Left => Split - KeyStep,
            Key.Right => Split + KeyStep,
            Key.Home => 0,
            Key.End => 1,
            _ => null,
        };
        if (split is { } value)
        {
            Split = value;
            e.Handled = true;
        }
    }

    private void MoveTo(double x)
    {
        if (Bounds.Width > 0)
            Split = x / Bounds.Width;
    }
}
