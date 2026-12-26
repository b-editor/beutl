using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Beutl.Controls;

/// <summary>
/// Attached behaviors for tool-tab navigation strips where selecting a tab resizes items
/// and can slide a neighboring tab under a stationary pointer before pointer release.
/// </summary>
public static class ToolTabNavigation
{
    private static readonly ConditionalWeakTable<TabStrip, WeakReference<TabStripItem>> s_pressedItems = [];

    public static readonly AttachedProperty<bool> PreventReleaseReselectionProperty = AvaloniaProperty.RegisterAttached<
        TabStrip,
        bool
    >("PreventReleaseReselection", typeof(ToolTabNavigation));

    static ToolTabNavigation()
    {
        PreventReleaseReselectionProperty.Changed.AddClassHandler<TabStrip>(OnPreventReleaseReselectionChanged);
    }

    public static bool GetPreventReleaseReselection(TabStrip element) =>
        element.GetValue(PreventReleaseReselectionProperty);

    public static void SetPreventReleaseReselection(TabStrip element, bool value) =>
        element.SetValue(PreventReleaseReselectionProperty, value);

    private static void OnPreventReleaseReselectionChanged(TabStrip strip, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            strip.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
            strip.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel);
        }
        else
        {
            strip.RemoveHandler(InputElement.PointerPressedEvent, OnPointerPressed);
            strip.RemoveHandler(InputElement.PointerReleasedEvent, OnPointerReleased);
            s_pressedItems.Remove(strip);
        }
    }

    private static void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not TabStrip strip)
            return;

        if (!e.GetCurrentPoint(strip).Properties.IsLeftButtonPressed)
        {
            s_pressedItems.Remove(strip);
            return;
        }

        if (FindItem(e.Source as Visual, strip) is { } item)
            s_pressedItems.AddOrUpdate(strip, new WeakReference<TabStripItem>(item));
        else
            s_pressedItems.Remove(strip);
    }

    private static void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is not TabStrip strip)
            return;

        if (!s_pressedItems.TryGetValue(strip, out WeakReference<TabStripItem>? pressedRef))
            return;

        s_pressedItems.Remove(strip);
        if (!pressedRef.TryGetTarget(out TabStripItem? pressedItem))
            return;

        TabStripItem? releasedItem = FindItem(e.Source as Visual, strip);
        if (releasedItem is not null && !ReferenceEquals(pressedItem, releasedItem))
        {
            // Selection already moved to the pressed tab on PointerPressed, which expanded/shrank tabs
            // and slid a neighbor under the pointer. Suppress ListBoxItem.OnPointerReleased so release
            // does not hijack selection onto the neighboring tab.
            e.Handled = true;
        }
    }

    private static TabStripItem? FindItem(Visual? source, TabStrip owner)
    {
        for (
            Visual? current = source;
            current is not null && !ReferenceEquals(current, owner);
            current = current.GetVisualParent()
        )
        {
            if (current is TabStripItem item)
                return item;
        }

        return null;
    }
}
