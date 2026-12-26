using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using Beutl.Editor.Components.ElementPropertyTab.Views;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// Opens a small window for a field beside the element panel instead of over it, so that the other fields stay in view.
internal static class SideWindow
{
    private const double Gap = 8;

    public static void Show(PopupFlyoutBase window, Control field)
    {
        // The field can be in either column, and the window starts at the panel's edge.
        if (
            field.FindAncestorOfType<ElementPropertyTabView>() is { } panel
            && field.TranslatePoint(default, panel) is { } inPanel
            && TopLevel.GetTopLevel(panel) is { } topLevel
            && panel.TranslatePoint(default, topLevel) is { } place
        )
        {
            bool opensLeft = place.X >= topLevel.Bounds.Width - place.X - panel.Bounds.Width;
            window.Placement = opensLeft ? PlacementMode.LeftEdgeAlignedTop : PlacementMode.RightEdgeAlignedTop;
            window.HorizontalOffset = opensLeft
                ? -(inPanel.X + Gap)
                : panel.Bounds.Width - inPanel.X - field.Bounds.Width + Gap;
        }
        else
        {
            window.Placement = PlacementMode.BottomEdgeAlignedLeft;
            window.HorizontalOffset = 0;
        }

        window.ShowAt(field);
    }
}
