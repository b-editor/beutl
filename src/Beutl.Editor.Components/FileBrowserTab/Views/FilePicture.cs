using Avalonia;
using Avalonia.Controls;

namespace Beutl.Editor.Components.FileBrowserTab.Views;

// Has the shape of a frame at any width.
internal sealed class FilePicture : Decorator
{
    protected override Size MeasureOverride(Size availableSize)
    {
        if (double.IsInfinity(availableSize.Width))
            return base.MeasureOverride(availableSize);

        var size = new Size(availableSize.Width, Math.Min(availableSize.Height, Math.Round(availableSize.Width * 9 / 16)));
        Child?.Measure(size);
        return size;
    }
}
