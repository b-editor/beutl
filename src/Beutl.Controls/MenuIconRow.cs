using System.Collections.Specialized;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Metadata;
using FluentAvalonia.UI.Controls;

namespace Beutl.Controls;

// A row of icons in a menu, for what the menu is opened for most often. Its items are menu items that show only their icon,
// and name themselves in a tooltip.
public class MenuIconRow : FAMenuFlyoutItemBase
{
    private const double ItemHeight = 34;
    private const double MinItemWidth = 40;
    private const double Spacing = 2;
    private bool _isLeaving;

    static MenuIconRow()
    {
        PaddingProperty.OverrideDefaultValue<MenuIconRow>(new Thickness(5, 3));
    }

    public MenuIconRow()
    {
        Items.CollectionChanged += OnItemsChanged;
    }

    [Content]
    public AvaloniaList<MenuIconRowItem> Items { get; } = new() { ResetBehavior = ResetBehavior.Remove };

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = MinItemWidth;
        foreach (MenuIconRowItem item in Items)
        {
            item.Measure(new Size(double.PositiveInfinity, ItemHeight));
            width = Math.Max(width, item.DesiredSize.Width);
        }

        double spacing = Spacing * Math.Max(0, Items.Count - 1);
        return new Size((width * Items.Count) + spacing, ItemHeight).Inflate(Padding);
    }

    // The items share the width that the longest name in the menu gives it.
    protected override Size ArrangeOverride(Size finalSize)
    {
        Rect content = new Rect(finalSize).Deflate(Padding);
        double width = (content.Width - (Spacing * Math.Max(0, Items.Count - 1))) / Math.Max(1, Items.Count);
        for (int i = 0; i < Items.Count; i++)
        {
            Items[i].Arrange(new Rect(content.X + ((width + Spacing) * i), content.Y, Math.Max(0, width), content.Height));
        }

        return finalSize;
    }

    // The menu moves the focus between its own items, and the row hands it on to an icon.
    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (!_isLeaving && ReferenceEquals(e.Source, this))
            Items.FirstOrDefault(CanFocus)?.Focus(e.NavigationMethod, e.KeyModifiers);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Source is not MenuIconRowItem item) return;

        switch (e.Key)
        {
            case Key.Left or Key.Right:
                int step = e.Key == Key.Right ? 1 : Items.Count - 1;
                for (int i = (Items.IndexOf(item) + step) % Items.Count; Items[i] != item; i = (i + step) % Items.Count)
                {
                    if (!CanFocus(Items[i])) continue;

                    Items[i].Focus(NavigationMethod.Directional);
                    break;
                }

                e.Handled = true;
                break;

            // The menu looks for the next item from the one with the focus, and knows only the row.
            case Key.Up or Key.Down:
                _isLeaving = true;
                Focus();
                _isLeaving = false;
                break;
        }
    }

    private static bool CanFocus(MenuIconRowItem item) => item.IsVisible && item.IsEffectivelyEnabled;

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (MenuIconRowItem item in e.OldItems?.OfType<MenuIconRowItem>() ?? [])
        {
            LogicalChildren.Remove(item);
            VisualChildren.Remove(item);
        }

        foreach (MenuIconRowItem item in e.NewItems?.OfType<MenuIconRowItem>() ?? [])
        {
            LogicalChildren.Add(item);
            VisualChildren.Add(item);
        }

        InvalidateMeasure();
    }
}

public class MenuIconRowItem : FAMenuFlyoutItem
{
    protected override Type StyleKeyOverride => typeof(MenuIconRowItem);

    // What the tooltip says in place of the name, where the name alone leaves something open.
    public string? Description
    {
        get;
        set
        {
            field = value;
            UpdateToolTip();
        }
    }

    // The menu tracks the pointer over its own items, which the row is and an icon is not.
    protected override void OnPointerEntered(PointerEventArgs e)
    {
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty || change.Property == InputGestureProperty)
        {
            AutomationProperties.SetName(this, Text);
            UpdateToolTip();
        }
    }

    private void UpdateToolTip()
    {
        string? text = Description ?? Text;
        ToolTip.SetTip(this, InputGesture is { } gesture ? $"{text} ({gesture.ToString("p", null)})" : text);
    }
}
