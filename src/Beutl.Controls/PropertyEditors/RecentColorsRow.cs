using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using FluentAvalonia.Core;
using FluentAvalonia.UI.Media;

namespace Beutl.Controls.PropertyEditors;

// The colors used last, in one row, for a window where the palettes are a click away. It is not there while there are none.
internal sealed partial class RecentColorsRow : Panel
{
    private const int Columns = 9;
    private const double ItemHeight = 24;
    private const double Gap = 8;

    private readonly SerialDisposable _service = new();
    private Color _currentColor;

    public RecentColorsRow()
    {
        IsVisible = false;
        AddHandler(ColorPaletteItem.ClickEvent, OnItemClick);
    }

    public event TypedEventHandler<RecentColorsRow, Color>? ColorSelected;

    // False hides them even if there are any.
    [GeneratedStyledProperty(DefaultValue = true)]
    public partial bool IsWanted { get; set; }

    // Rings the color the picker shows and hands a color picked here to pick, until the result is disposed.
    internal IDisposable Connect(SimpleColorPicker picker, Action<Color2> pick)
    {
        TypedEventHandler<RecentColorsRow, Color> onSelected = (_, color) => pick(color);
        ColorSelected += onSelected;
        IDisposable follow = picker.GetObservable(SimpleColorPicker.ColorProperty).Subscribe(color =>
        {
            _currentColor = color;
            UpdateSelection();
        });
        return Disposable.Create(() =>
        {
            ColorSelected -= onSelected;
            follow.Dispose();
        });
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Follow();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _service.Disposable = null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ColorPaletteService.ServiceProperty && VisualRoot is not null) Follow();
        if (change.Property == IsWantedProperty) UpdateVisibility();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsFinite(availableSize.Width) ? availableSize.Width : (Columns * ItemHeight) + ((Columns - 1) * Gap);
        foreach (Control child in Children)
            child.Measure(new Size(ItemWidth(width), ItemHeight));
        return new Size(width, ItemHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double width = ItemWidth(finalSize.Width);
        for (int i = 0; i < Children.Count; i++)
            Children[i].Arrange(new Rect(i * (width + Gap), 0, width, ItemHeight));
        return finalSize;
    }

    private static double ItemWidth(double width) => Math.Max((width - ((Columns - 1) * Gap)) / Columns, 0);

    private void Follow()
    {
        if (ColorPaletteService.GetService(this) is not { } service)
        {
            _service.Disposable = null;
            Show([]);
            return;
        }

        EventHandler onChanged = (_, _) => Show(service.RecentColors);
        service.Changed += onChanged;
        _service.Disposable = Disposable.Create(() => service.Changed -= onChanged);
        Show(service.RecentColors);
    }

    private void Show(IEnumerable<Color> colors)
    {
        Children.Clear();
        Children.AddRange(colors.Take(Columns).Select(color => new ColorPaletteItem
        {
            Color = color,
            // Less than that of a control, as a swatch is smaller.
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderThicknessPointerOver = new Thickness(1),
            [!ColorPaletteItem.BorderBrushProperty] = new DynamicResourceExtension("ControlStrokeColorDefaultBrush"),
            [!ColorPaletteItem.BorderBrushPointerOverProperty] = new DynamicResourceExtension("ControlStrongStrokeColorDefaultBrush"),
            [!ColorPaletteItem.SelectionBrushProperty] = new DynamicResourceExtension("TextFillColorPrimaryBrush"),
            [ToolTip.TipProperty] = ((Color2)color).ToHexString(color.A < 255).ToUpperInvariant(),
        }));
        UpdateVisibility();
        UpdateSelection();
    }

    private void UpdateVisibility() => IsVisible = IsWanted && Children.Count > 0;

    private void UpdateSelection()
    {
        foreach (ColorPaletteItem item in Children.OfType<ColorPaletteItem>())
            item.IsSelected = item.Color == _currentColor;
    }

    private void OnItemClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not ColorPaletteItem item) return;

        e.Handled = true;
        ColorSelected?.Invoke(this, item.Color);
    }
}
