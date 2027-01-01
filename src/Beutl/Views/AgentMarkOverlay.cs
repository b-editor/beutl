using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Editor.Components.AgentTab;
using FluentIcons.Avalonia.Fluent;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Views;

internal enum AgentFrameStyle
{
    // Around what the agent has just changed.
    Strong,
    // Around what it changed before it was done, and around each of many.
    Faint,
    // Where an element was that is gone.
    Dashed,
}

// Over the preview: what agents have just changed, each agent in a color of its own. The points are those of the preview, so all
// keeps its size at any zoom.
internal sealed class AgentMarkOverlay : Canvas
{
    internal const double TagHeight = 24;
    private const double ChipHeight = 30;
    // Between a frame and its tag, and between a tag and the edge of the preview.
    private const double Gap = 4;
    private const double ChipInset = 10;

    private static readonly IImmutableSolidColorBrush s_shade = new ImmutableSolidColorBrush(Color.FromArgb(0x59, 0, 0, 0));
    private static readonly IImmutableSolidColorBrush s_text = new ImmutableSolidColorBrush(AgentEditMarks.TextColor);

    private IReadOnlyList<Chip> _chips = [];

    public AgentMarkOverlay() => ClipToBounds = true;

    public event Action<Chip>? ChipClicked;

    internal sealed record Frame(Color Color, IReadOnlyList<Point> Corners, AgentFrameStyle Style);

    // Above the bounds of what it is for, or below them. Without bounds, it is at the upper left of the preview, below Row others.
    internal new sealed record Tag(Color Color, string Text, Rect? Bounds, bool IsBelow, int Row);

    // For what does not show at this time. A click goes to Time, which is null for what never shows.
    internal sealed record Chip(Color Color, string Text, string? TimeText, MediaTime? Time);

    internal IReadOnlyList<Frame> Frames { get; private set; } = [];

    internal IReadOnlyList<Tag> Tags { get; private set; } = [];

    internal IReadOnlyList<Chip> Chips => _chips;

    public void Show(IReadOnlyList<Frame> frames, IReadOnlyList<Tag> tags, IReadOnlyList<Chip> chips)
    {
        if (frames.Count == 0 && tags.Count == 0 && chips.Count == 0 && Children.Count == 0) return;

        // A chip that stays keeps the pointer on it.
        bool keepsChips = _chips.SequenceEqual(chips);
        Children.RemoveAll([.. Children.Where(child => !keepsChips || child is not Button)]);
        Frames = frames;
        Tags = tags;
        _chips = chips;
        Children.InsertRange(0, [.. frames.SelectMany(CreateFrame), .. tags.Select(CreateTag)]);
        if (!keepsChips) Children.AddRange(chips.Select(CreateChip));
        PlaceChips();
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        PlaceChips();
        return base.ArrangeOverride(finalSize);
    }

    private void PlaceChips()
    {
        int row = 0;
        foreach (Button chip in Children.OfType<Button>())
        {
            SetLeft(chip, ChipInset);
            SetBottom(chip, ChipInset + (row++ * (ChipHeight + Gap)));
        }
    }

    private static IEnumerable<Control> CreateFrame(Frame frame)
    {
        double thickness = frame.Style == AgentFrameStyle.Faint ? 1 : 2;
        yield return new Polygon
        {
            Points = [.. frame.Corners],
            Stroke = s_shade,
            StrokeThickness = thickness + 2,
            StrokeJoin = PenLineJoin.Round,
            IsHitTestVisible = false,
        };
        yield return new Polygon
        {
            Points = [.. frame.Corners],
            Stroke = new ImmutableSolidColorBrush(frame.Color, frame.Style == AgentFrameStyle.Faint ? 0.75 : 1),
            StrokeThickness = thickness,
            StrokeJoin = PenLineJoin.Round,
            StrokeDashArray = frame.Style == AgentFrameStyle.Dashed ? [4, 3] : null,
            IsHitTestVisible = false,
        };
    }

    private Border CreateTag(Tag tag)
    {
        var control = new Border
        {
            Height = TagHeight,
            Padding = new Thickness(6, 0, 8, 0),
            Background = new ImmutableSolidColorBrush(tag.Color),
            IsHitTestVisible = false,
            Child = CreateContent(tag.Text),
        };
        control[!Border.CornerRadiusProperty] = new DynamicResourceExtension("ControlCornerRadius");
        control.Measure(Size.Infinity);
        double left = ChipInset;
        double top = ChipInset + (tag.Row * (TagHeight + Gap));
        if (tag.Bounds is { } bounds)
        {
            double room = Math.Max(Gap, Bounds.Height - TagHeight - Gap);
            left = Math.Clamp(bounds.Left, Gap, Math.Max(Gap, Bounds.Width - control.DesiredSize.Width - Gap));
            top = Math.Clamp(tag.IsBelow ? bounds.Bottom + Gap : bounds.Top - Gap - TagHeight, Gap, room);
        }

        SetLeft(control, Math.Round(left));
        SetTop(control, Math.Round(top));
        return control;
    }

    private Button CreateChip(Chip chip)
    {
        StackPanel content = CreateContent(chip.TimeText is { } time ? $"{time}  {chip.Text}" : chip.Text);
        if (chip.Time is not null) content.Children.Add(new FluentIcon { Icon = Icon.ArrowRight, FontSize = 14, Foreground = s_text });
        var button = new Button
        {
            Theme = this.FindResource("TransparentButton") as Avalonia.Styling.ControlTheme,
            Height = ChipHeight,
            Padding = new Thickness(9, 0, 11, 0),
            Background = new ImmutableSolidColorBrush(chip.Color),
            // The keys of the preview keep working after a click.
            Focusable = false,
            IsHitTestVisible = chip.Time is not null,
            Content = content,
        };
        button[!Avalonia.Controls.Primitives.TemplatedControl.CornerRadiusProperty] = new DynamicResourceExtension("ControlCornerRadius");
        Avalonia.Automation.AutomationProperties.SetName(button, chip.Text);
        button.Click += (_, _) => ChipClicked?.Invoke(chip);
        return button;
    }

    private static StackPanel CreateContent(string text) => new()
    {
        Orientation = Orientation.Horizontal,
        VerticalAlignment = VerticalAlignment.Center,
        Spacing = 5,
        Children =
        {
            new FluentIcon { Icon = Icon.Bot, FontSize = 14, Foreground = s_text },
            new TextBlock
            {
                Text = text,
                FontSize = 12,
                Foreground = s_text,
                MaxWidth = 280,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            },
        },
    };
}
