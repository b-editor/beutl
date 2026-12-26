using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor.Components.VersionControlTab.ViewModels;

namespace Beutl.Editor.Components.VersionControlTab.Views;

internal sealed partial class VersionChangeListView : UserControl
{
    // The wide layout titles the list; the narrow one has the detail header for it.
    public static readonly StyledProperty<bool> ShowTitleProperty = AvaloniaProperty.Register<
        VersionChangeListView,
        bool
    >(nameof(ShowTitle));

    public VersionChangeListView()
    {
        InitializeComponent();
        // The list box marks Enter handled on its own, before an ordinary handler of the list box sees it.
        ChangeList.AddHandler(KeyDownEvent, OnChangeListKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    public bool ShowTitle
    {
        get => GetValue(ShowTitleProperty);
        set => SetValue(ShowTitleProperty, value);
    }

    private void OnChangeListTapped(object? sender, TappedEventArgs e)
    {
        if (
            DataContext is VersionChangeListViewModel list
            && e.Source is Visual source
            && !IsWithinButton(source)
            && source.FindAncestorOfType<ListBoxItem>(includeSelf: true)
                is { DataContext: VersionChangeRowViewModel row }
        )
        {
            list.Locate(row);
        }
    }

    // A focused button inside the row takes Enter for itself.
    private void OnChangeListKeyDown(object? sender, KeyEventArgs e)
    {
        if (
            e.Key is Key.Enter or Key.Return
            && e.KeyModifiers == KeyModifiers.None
            && DataContext is VersionChangeListViewModel list
            && e.Source is Visual source
            && !IsWithinButton(source)
            && source.FindAncestorOfType<ListBoxItem>(includeSelf: true)
                is { DataContext: VersionChangeRowViewModel row }
        )
        {
            list.Locate(row);
            e.Handled = true;
        }
    }

    private void OnRevealPropertiesClick(object? sender, RoutedEventArgs e)
    {
        if (
            DataContext is VersionChangeListViewModel list
            && sender is Control { DataContext: VersionChangeItemRowViewModel row }
        )
        {
            list.RevealProperties(row);
        }
    }

    private void OnOpenGraphEditorClick(object? sender, RoutedEventArgs e)
    {
        if (
            DataContext is VersionChangeListViewModel list
            && sender is Control { DataContext: VersionChangeItemRowViewModel row }
        )
        {
            list.OpenGraphEditor(row);
        }
    }

    private static bool IsWithinButton(Visual source)
    {
        for (Visual? visual = source; visual is not null and not ListBoxItem; visual = visual.GetVisualParent())
        {
            if (visual is Button)
            {
                return true;
            }
        }

        return false;
    }
}
