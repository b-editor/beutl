using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;

namespace Beutl.Editor.Components.NodeGraphTab.Views;

// The rows of a node, one under another. Where several in a row only name their ports, the inputs stand at the left and the
// outputs beside them at the right, as far as the names fit, so that the wires between nodes side by side run straight.
internal sealed class NodeRowsPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        double width = 0;
        foreach (Control child in Children)
        {
            child.Measure(availableSize.WithHeight(double.PositiveInfinity));
            width = Math.Max(width, child.DesiredSize.Width);
        }

        return new Size(
            double.IsFinite(availableSize.Width) ? availableSize.Width : width,
            Rows(availableSize.Width).Select(row => row.Bottom).DefaultIfEmpty().Max());
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach ((Control child, double top, double bottom) in Rows(finalSize.Width))
            child.Arrange(new Rect(0, top, finalSize.Width, bottom - top));
        return finalSize;
    }

    private IEnumerable<(Control Child, double Top, double Bottom)> Rows(double width)
    {
        double bottom = 0;
        double namesTop = 0;
        // The names since the last row with a field.
        var names = new List<(bool IsOutput, double Top, double Bottom, double Width)>();
        foreach (Control child in Children)
        {
            var row = (child as ContentPresenter)?.Child as NodePortView;
            if (!child.IsVisible || row is { IsVisible: false }) continue;

            double top;
            if (row is { NamesPortOnly: true })
            {
                if (names.Count == 0) namesTop = bottom;
                bool isOutput = row.DataContext is OutputPortViewModel;
                top = names.Where(name => name.IsOutput == isOutput).Select(name => name.Bottom).DefaultIfEmpty(namesTop).Max();
                foreach ((bool isOther, double otherTop, double otherBottom, double otherWidth) in names)
                {
                    if (isOther != isOutput && otherTop < top + child.DesiredSize.Height && otherBottom > top
                        && otherWidth + row.NameWidth > width)
                    {
                        top = otherBottom;
                    }
                }

                names.Add((isOutput, top, top + child.DesiredSize.Height, row.NameWidth));
            }
            else
            {
                names.Clear();
                top = bottom + PropertyFieldsPanel.NodeGap;
            }

            yield return (child, top, top + child.DesiredSize.Height);
            bottom = Math.Max(bottom, top + child.DesiredSize.Height);
        }
    }
}
