using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Beutl.Controls;
using Beutl.Editor.Components.DockLayoutTab.ViewModels;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.DockLayoutTab.Views;

public partial class DockLayoutView : UserControl
{
    public DockLayoutView()
    {
        InitializeComponent();
        // The list handles Enter, which selects a row.
        BuiltInList.AddHandler(KeyDownEvent, OnListKeyDown, handledEventsToo: true);
        SavedList.AddHandler(KeyDownEvent, OnListKeyDown, handledEventsToo: true);
    }

    private DockLayoutViewModel? ViewModel => DataContext as DockLayoutViewModel;

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel || sender is not Control anchor) return;

        var flyout = new RenameFlyout { Text = viewModel.SuggestName() };
        flyout.Confirmed += (_, name) => viewModel.Save(name);
        flyout.ShowAt(anchor);
    }

    private void OnItemTapped(object? sender, TappedEventArgs e)
    {
        // A click on a row action bubbles here too. Applying on top of the action the user actually
        // pressed would be a surprise.
        if (e.Source is not ILogical source || source.GetSelfAndLogicalAncestors().OfType<Button>().Any())
            return;

        if (source.GetSelfAndLogicalAncestors().OfType<ListBoxItem>().FirstOrDefault() is { } row)
        {
            Apply(row.DataContext);
            e.Handled = true;
        }
    }

    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        // On a row action, Enter is for that action.
        if (e.Key == Key.Enter && e.Source is ListBoxItem row)
        {
            Apply(row.DataContext);
            e.Handled = true;
        }
    }

    private void Apply(object? item)
    {
        if (ViewModel is not { } viewModel) return;

        switch (item)
        {
            case BuiltInDockLayoutItem builtIn:
                UsageTelemetry.Current?.Record("tool.action", "DockLayout", "ApplyBuiltIn");
                viewModel.ApplyBuiltIn(builtIn);
                // Nothing marks a layout as the present one, as any later move of a tab changes that.
                BuiltInList.SelectedItem = null;
                viewModel.SelectedItem.Value = null;
                break;
            case DockLayoutPresetItem preset:
                UsageTelemetry.Current?.Record("tool.action", "DockLayout", "Apply");
                viewModel.Apply(preset);
                break;
        }
    }

    private void OnRenameClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel) return;
        if (sender is not Control anchor || ItemFrom(sender) is not { } item) return;

        var flyout = new RenameFlyout { Text = item.Name.Value };
        flyout.Confirmed += (_, name) => viewModel.Rename(item, name);
        flyout.ShowAt(anchor);
    }

    private void OnRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel && ItemFrom(sender) is { } item)
        {
            viewModel.Remove(item);
        }
    }

    private void OnResetClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.ResetLayout();
    }

    // The acted-on layout comes from the row's DataContext, not the list selection.
    private static DockLayoutPresetItem? ItemFrom(object? source)
    {
        return (source as Control)?.DataContext as DockLayoutPresetItem
               ?? (source as ILogical)?.GetLogicalAncestors()
               .OfType<Control>()
               .Select(c => c.DataContext)
               .OfType<DockLayoutPresetItem>()
               .FirstOrDefault();
    }
}
