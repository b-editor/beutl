using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Beutl.Controls;

// A text that ends with an ellipsis where it has no room, and is whole in its tooltip then, above its Description.
public sealed partial class TrimmedTextBlock : TextBlock
{
    public TrimmedTextBlock()
    {
        TextTrimming = TextTrimming.CharacterEllipsis;
    }

    // What the tooltip says about the text, cut off or not.
    [GeneratedStyledProperty]
    public partial string? Description { get; set; }

    protected override Type StyleKeyOverride => typeof(TextBlock);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DescriptionProperty || change.Property == TextProperty)
            InvalidateArrange();
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Size arranged = base.ArrangeOverride(finalSize);
        bool isCut = TextLayout.TextLines.Any(line => line.HasCollapsed);
        ToolTip.SetTip(this, !isCut ? Description : string.IsNullOrEmpty(Description) ? Text : $"{Text}\n{Description}");
        return arranged;
    }
}
