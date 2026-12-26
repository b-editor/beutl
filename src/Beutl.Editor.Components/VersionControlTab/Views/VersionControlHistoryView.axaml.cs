using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor.Components.VersionControlTab.ViewModels;

namespace Beutl.Editor.Components.VersionControlTab.Views;

internal sealed partial class VersionControlHistoryView : UserControl
{
    public VersionControlHistoryView()
    {
        InitializeComponent();
    }

    internal bool DrillDownOnSelection { get; set; }

    private bool _wideFooter;

    // Like the other tool tabs' footers: the buttons go beside the text once the pane is wide.
    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        bool wide = e.NewSize.Width >= 800;
        if (_wideFooter == wide)
        {
            return;
        }

        _wideFooter = wide;
        CombineFooterLayout.ColumnDefinitions = new(wide ? "*,Auto" : "*");
        CombineFooterLayout.RowDefinitions = new(wide ? "Auto" : "Auto,Auto");
        Grid.SetColumn(CombineButtons, wide ? 1 : 0);
        Grid.SetRow(CombineButtons, wide ? 0 : 1);
        CombineButtons.MinWidth = wide ? (128 * 2) + CombineButtons.ColumnSpacing : 0;
        CombineButtons.VerticalAlignment = wide
            ? Avalonia.Layout.VerticalAlignment.Center
            : Avalonia.Layout.VerticalAlignment.Stretch;
    }

    private async void OnCommitSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (
            !IsEffectivelyVisible
            || DataContext is not VersionControlTabViewModel viewModel
            || sender is not ListBox listBox
            // Pushed out by the details, the history is still in view for a moment.
            || (DrillDownOnSelection && viewModel.ShowingDetail.Value)
        )
        {
            return;
        }

        // In the combine mode a click picks where the combined snapshots end instead.
        if (viewModel.IsCombining.Value)
        {
            if (listBox.SelectedItem is VersionControlCommitViewModel picked)
            {
                viewModel.MoveCombineBoundary(picked);
            }

            return;
        }

        if (listBox.SelectedItem is VersionControlCommitViewModel commit)
        {
            if (DrillDownOnSelection)
            {
                await viewModel.RunCommandAsync(
                    () => viewModel.OpenCommitDetailAsync(commit),
                    nameof(viewModel.OpenCommitDetailAsync)
                );
            }
            else
            {
                await viewModel.RunCommandAsync(
                    () => viewModel.SelectCommitAsync(commit),
                    nameof(viewModel.SelectCommitAsync)
                );
            }
        }
        else if (!DrillDownOnSelection)
        {
            await viewModel.RunCommandAsync(
                () => viewModel.SelectCommitAsync(null),
                nameof(viewModel.SelectCommitAsync)
            );
        }
    }

    private void OnWorkingChangesSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (
            DrillDownOnSelection
            && IsEffectivelyVisible
            && DataContext is VersionControlTabViewModel { ShowingDetail.Value: false } viewModel
            && sender is ListBox { SelectedItem: VersionControlWorkingChangesRowViewModel }
        )
        {
            viewModel.OpenWorkingChangesDetail();
        }
    }

    // Back in the history, the row is still selected; tapping it opens its list again.
    private void OnWorkingChangesTapped(object? sender, TappedEventArgs e)
    {
        if (
            DrillDownOnSelection
            && IsEffectivelyVisible
            && DataContext is VersionControlTabViewModel { ShowingDetail.Value: false } viewModel
        )
        {
            viewModel.ShowWorkingChangesDetail();
        }
    }

    private void OnCommitListTapped(object? sender, TappedEventArgs e)
    {
        if (
            !DrillDownOnSelection
            || !IsEffectivelyVisible
            || DataContext is not VersionControlTabViewModel viewModel
            || viewModel.ShowingDetail.Value
            || viewModel.IsCombining.Value
            || e.Source is not Visual source
            || source.FindAncestorOfType<ListBoxItem>(includeSelf: true)
                is not { DataContext: VersionControlCommitViewModel commit }
            || !ReferenceEquals(viewModel.SelectedCommit.Value, commit)
        )
        {
            return;
        }

        viewModel.ShowSelectedCommitDetail();
    }
}
