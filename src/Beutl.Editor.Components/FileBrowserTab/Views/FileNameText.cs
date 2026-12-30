using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Beutl.Editor.Components.FileBrowserTab.Views;

// The name of a file in the middle below its picture. A long one is cut off before its last letters, where the names of takes
// and of the pictures of a camera differ.
internal sealed partial class FileNameText : Panel
{
    private const int MinLength = 14;
    private const int EndLength = 6;

    private readonly TextBlock _start = new() { FontSize = 12, LineHeight = 16, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _end = new() { FontSize = 12, LineHeight = 16 };

    public FileNameText()
    {
        Children.Add(_start);
        Children.Add(_end);
    }

    [GeneratedStyledProperty]
    public partial string? Text { get; set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != TextProperty) return;

        string text = Text ?? string.Empty;
        // A letter can have marks of its own, which stay with it.
        int[] letters = StringInfo.ParseCombiningCharacters(text);
        int split = letters.Length > MinLength ? letters[^EndLength] : text.Length;
        _start.Text = text[..split];
        _end.Text = text[split..];
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _end.Measure(Size.Infinity);
        _start.Measure(new Size(Math.Max(0, availableSize.Width - _end.DesiredSize.Width), double.PositiveInfinity));
        return new Size(
            Math.Min(availableSize.Width, _start.DesiredSize.Width + _end.DesiredSize.Width),
            Math.Max(_start.DesiredSize.Height, _end.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double start = Math.Min(_start.DesiredSize.Width, Math.Max(0, finalSize.Width - _end.DesiredSize.Width));
        double left = Math.Max(0, (finalSize.Width - start - _end.DesiredSize.Width) / 2);
        _start.Arrange(new Rect(left, 0, start, finalSize.Height));
        _end.Arrange(new Rect(left + start, 0, _end.DesiredSize.Width, finalSize.Height));
        return finalSize;
    }
}
