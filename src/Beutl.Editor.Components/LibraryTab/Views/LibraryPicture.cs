using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Beutl.Controls;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.LibraryThumbnails;
using FluentIcons.Avalonia.Fluent;

namespace Beutl.Editor.Components.LibraryTab.Views;

// What an entry of the library looks like: its moving picture, the curve of an easing, a drawing, or an icon, which also
// takes the place of a picture that cannot be drawn.
internal sealed partial class LibraryPicture : Decorator
{
    private IAnimatedThumbnailSource? _source;

    [GeneratedStyledProperty]
    public partial LibraryEntryViewModel? Entry { get; set; }

    [GeneratedStyledProperty]
    public partial bool IsPlaying { get; set; }

    [GeneratedStyledProperty(DefaultValue = 24)]
    public partial double IconSize { get; set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == EntryProperty)
            Update();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Watch(Entry?.Thumbnail);
        Update();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Watch(null);
    }

    // Sixteen by nine, as the pictures are, unless it is given a height to fill.
    protected override Size MeasureOverride(Size availableSize)
    {
        if (double.IsInfinity(availableSize.Width))
            return base.MeasureOverride(availableSize);

        var size = new Size(
            availableSize.Width, double.IsInfinity(availableSize.Height) ? availableSize.Width * 9 / 16 : availableSize.Height);
        Child?.Measure(size);
        return size;
    }

    private void Watch(IAnimatedThumbnailSource? source)
    {
        _source?.Changed -= OnSourceChanged;
        _source = source;
        _source?.Changed += OnSourceChanged;
    }

    private void OnSourceChanged(object? sender, EventArgs e)
    {
        if (Child is AnimatedThumbnail == IsUndrawable(_source))
            Update();
    }

    private static bool IsUndrawable(IAnimatedThumbnailSource? source)
        => source is null or LibraryThumbnailSource { Failed: true, Still: null };

    private void Update()
    {
        if (VisualRoot == null) return;

        if (!ReferenceEquals(_source, Entry?.Thumbnail))
            Watch(Entry?.Thumbnail);

        Child = Entry switch
        {
            null => null,
            { Easing: { } easing } => CreateCurve(easing),
            _ when !IsUndrawable(_source) => CreateThumbnail(_source!),
            { Drawing: { } drawing } => CreateDrawing(drawing),
            _ => CreateIcon(Entry),
        };
    }

    private Control CreateThumbnail(IAnimatedThumbnailSource source)
        => new AnimatedThumbnail { Source = source, [!AnimatedThumbnail.IsPlayingProperty] = this[!IsPlayingProperty] };

    private Control CreateCurve(Animation.Easings.Easing easing)
        => new LibraryEasingCurve
        {
            Easing = easing,
            [!LibraryEasingCurve.IsPlayingProperty] = this[!IsPlayingProperty],
            [!LibraryEasingCurve.StrokeProperty] = this.GetResourceObservable("TextFillColorPrimaryBrush").ToBinding(),
            [!LibraryEasingCurve.GuideStrokeProperty] = this.GetResourceObservable("TextFillColorTertiaryBrush").ToBinding(),
            [!LibraryEasingCurve.DotFillProperty] = this.GetResourceObservable("AccentFillColorDefaultBrush").ToBinding(),
        };

    private Control CreateDrawing(LibraryDrawing drawing)
    {
        Avalonia.Controls.Shapes.Path CreatePath(Geometry data, string brush, double thickness)
            => new()
            {
                Data = data,
                StrokeThickness = thickness,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round,
                [!Avalonia.Controls.Shapes.Shape.StrokeProperty] = this.GetResourceObservable(brush).ToBinding(),
            };

        var canvas = new Canvas { Width = LibraryDrawing.Width, Height = LibraryDrawing.Height };
        if (drawing.CreateGuides() is { } guides)
        {
            Avalonia.Controls.Shapes.Path path = CreatePath(guides, "TextFillColorTertiaryBrush", 1.2);
            path.StrokeDashArray = [2, 3];
            canvas.Children.Add(path);
        }

        canvas.Children.Add(CreatePath(drawing.CreateLines(), "TextFillColorPrimaryBrush", 1.6));
        // The drawing takes 62 % of the width, as the icons take the middle.
        return new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("19*,62*,19*"),
            Children = { new Viewbox { Child = canvas, [Grid.ColumnProperty] = 1 } },
        };
    }

    private Control CreateIcon(LibraryEntryViewModel entry)
        => new FluentIcon
        {
            Icon = entry.Icon,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            [!FluentIcon.FontSizeProperty] = this[!IconSizeProperty],
        };
}
