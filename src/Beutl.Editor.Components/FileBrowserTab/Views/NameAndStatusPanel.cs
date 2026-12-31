using Avalonia;
using Avalonia.Controls;

namespace Beutl.Editor.Components.FileBrowserTab.Views;

// A name at the start and its status at the end, which is left out where both do not fit.
internal sealed class NameAndStatusPanel : Panel
{
    private const double Gap = 8;

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (Control child in Children)
            child.Measure(availableSize);

        double width = Children.Sum(child => child.DesiredSize.Width) + Gap;
        return new Size(Math.Min(width, availableSize.Width), Children.Max(child => child.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Control name = Children[0], status = Children[1];
        double statusWidth = status.DesiredSize.Width;
        bool fits = name.DesiredSize.Width + Gap + statusWidth <= finalSize.Width;
        name.Arrange(new Rect(finalSize).WithWidth(fits ? finalSize.Width - statusWidth - Gap : finalSize.Width));
        status.Arrange(fits
            ? new Rect(finalSize.Width - statusWidth, 0, statusWidth, finalSize.Height)
            : new Rect(finalSize.Width, 0, 0, 0));
        return finalSize;
    }
}
