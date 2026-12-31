using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using FluentIcons.Avalonia.Fluent;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Views;

// Over the preview while inputs of the scene are added: the element that a click would open the menu of, with its name, and
// on each element how many inputs were made from it. The points are those of the preview, so all keeps its size at any zoom.
internal sealed class SceneInputPickOverlay : Canvas
{
    private const double BadgeSize = 18;
    private const double TagHeight = 24;
    // Between the tag and the box, and between the tag and the edge of the preview.
    private const double Gap = 6;

    // They lie on the picture, which can have any color.
    private static readonly IImmutableSolidColorBrush s_accent = new ImmutableSolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB));
    private static readonly IImmutableSolidColorBrush s_line = new ImmutableSolidColorBrush(Color.FromRgb(0x5B, 0x9B, 0xFF));
    private static readonly IImmutableSolidColorBrush s_shade = new ImmutableSolidColorBrush(Color.FromArgb(0x73, 0, 0, 0));
    private static readonly IImmutableSolidColorBrush s_tint = new ImmutableSolidColorBrush(Color.FromArgb(0x24, 0x25, 0x63, 0xEB));

    private readonly Polygon _edge = new() { Stroke = s_shade, StrokeThickness = 3.5, StrokeJoin = PenLineJoin.Round };
    private readonly Polygon _box = new() { Stroke = s_line, StrokeThickness = 1.5, StrokeJoin = PenLineJoin.Round, Fill = s_tint };
    private readonly FluentIcon _icon = new() { FontSize = 14, Foreground = Brushes.White };
    private readonly TextBlock _name = new()
    {
        FontSize = 12,
        Foreground = Brushes.White,
        MaxWidth = 240,
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private readonly Border _tag;
    private readonly List<Border> _badges = [];
    private readonly List<Polygon> _outlines = [];

    public SceneInputPickOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        _tag = new Border
        {
            Height = TagHeight,
            Padding = new Thickness(6, 0, 8, 0),
            Background = s_accent,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { _icon, _name } },
        };
        _tag[!Border.CornerRadiusProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("ControlCornerRadius");
        Children.AddRange([_edge, _box, _tag]);
        ShowTarget(null, null);
    }

    // The element whose box shows.
    internal Element? Target { get; private set; }

    internal IReadOnlyList<Point> TargetCorners => Target is null ? [] : [.. _box.Points];

    internal bool IsBoxShown => _box.IsVisible;

    internal string? TagText => Target is null ? null : _name.Text;

    internal IReadOnlyList<(string? Text, Point Center)> Badges
        => [.. _badges.Select(badge => ((badge.Child as TextBlock)?.Text, new Point(GetLeft(badge) + (BadgeSize / 2), GetTop(badge) + (BadgeSize / 2))))];

    public void ShowTarget(Element? element, IReadOnlyList<Point>? corners)
    {
        Target = corners is not null ? element : null;
        if (Target is null)
        {
            ShowBox(null, null, default);
            return;
        }

        ShowBox(
            corners, ElementKind.GetLabel(Target),
            ElementEditability.IsEditable(Target) ? ElementKind.GetIcon(ElementKind.FindMainObject(Target)) : Icon.LockClosed);
    }

    // Thin boxes around whatever else a click could be for.
    public void ShowOutlines(IReadOnlyList<IReadOnlyList<Point>> boxes)
    {
        Children.RemoveAll(_outlines);
        _outlines.Clear();
        foreach (IReadOnlyList<Point> corners in boxes)
        {
            _outlines.Add(new Polygon { Points = [.. corners], Stroke = s_shade, StrokeThickness = 3, StrokeJoin = PenLineJoin.Round });
            _outlines.Add(new Polygon { Points = [.. corners], Stroke = Brushes.White, StrokeThickness = 1, StrokeJoin = PenLineJoin.Round });
        }

        Children.InsertRange(0, _outlines);
    }

    // What a click is for, at any part of the picture.
    public void ShowBox(IReadOnlyList<Point>? corners, string? text, Icon icon)
    {
        _edge.IsVisible = _box.IsVisible = _tag.IsVisible = corners is not null;
        if (corners is null) return;

        _edge.Points = _box.Points = [.. corners];
        _name.Text = text;
        _icon.Icon = icon;

        Rect bounds = FindBounds(corners);
        _tag.Measure(Size.Infinity);
        double top = bounds.Top - Gap - TagHeight;
        // Within the box where the preview has no room above it.
        if (top < Gap) top = Math.Max(Gap, bounds.Top + Gap);
        SetTop(_tag, Math.Round(top));
        SetLeft(_tag, Math.Round(Math.Clamp(bounds.Left, Gap, Math.Max(Gap, Bounds.Width - _tag.DesiredSize.Width - Gap))));
    }

    // Each at the upper right corner of its box, as far as that is in the frame.
    public void ShowBadges(IReadOnlyList<(IReadOnlyList<Point> Corners, int Count)> badges, Rect frame)
    {
        Children.RemoveAll(_badges);
        _badges.Clear();
        Rect room = frame.Intersect(new Rect(Bounds.Size)).Deflate(BadgeSize / 2);
        if (room.Width <= 0 || room.Height <= 0) return;

        foreach ((IReadOnlyList<Point> corners, int count) in badges)
        {
            Rect bounds = FindBounds(corners);
            var badge = new Border
            {
                Width = BadgeSize,
                Height = BadgeSize,
                // A circle.
                CornerRadius = new CornerRadius(BadgeSize / 2),
                Background = s_accent,
                BoxShadow = new BoxShadows(new BoxShadow { Spread = 1.5, Color = Colors.White }),
                Child = new TextBlock
                {
                    Text = count.ToString(CultureInfo.CurrentCulture),
                    FontSize = 12,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            SetLeft(badge, Math.Round(Math.Clamp(bounds.Right, room.Left, room.Right) - (BadgeSize / 2)));
            SetTop(badge, Math.Round(Math.Clamp(bounds.Top, room.Top, room.Bottom) - (BadgeSize / 2)));
            _badges.Add(badge);
        }

        Children.AddRange(_badges);
    }

    private static Rect FindBounds(IReadOnlyList<Point> corners)
        => new(new Point(corners.Min(corner => corner.X), corners.Min(corner => corner.Y)),
            new Point(corners.Max(corner => corner.X), corners.Max(corner => corner.Y)));
}
