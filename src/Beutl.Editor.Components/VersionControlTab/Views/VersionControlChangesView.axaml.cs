using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.VersionControlTab.Views;

internal sealed partial class VersionControlChangesView : UserControl
{
    public VersionControlChangesView()
    {
        InitializeComponent();
        // UsageTracking counts button clicks, and the switch has none: a switch the user makes is recorded as the
        // Library tab records its sections. The other layout's switch follows through its binding, unrecorded.
        CommitChangesModeStrip
            .GetObservable(SelectingItemsControl.SelectedIndexProperty)
            .Skip(1)
            .Subscribe(index =>
            {
                if (
                    Enum.IsDefined(typeof(VersionCommitChangesMode), index)
                    && (CommitChangesModeStrip.IsPointerOver || CommitChangesModeStrip.IsKeyboardFocusWithin)
                )
                {
                    UsageTelemetry.Current?.Record(
                        "tool.setting",
                        "VersionControl",
                        "CommitChanges." + (VersionCommitChangesMode)index
                    );
                }
            });
    }

    private async void OnRestoreClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is VersionControlTabViewModel { SelectedCommit.Value: { } selectedCommit } viewModel)
        {
            await viewModel.RunCommandAsync(
                () => viewModel.RestoreAsync(selectedCommit.Commit),
                nameof(viewModel.RestoreAsync)
            );
        }
    }

    private async void OnRestoreToNewBranchClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is VersionControlTabViewModel { SelectedCommit.Value: { } selectedCommit } viewModel)
        {
            await viewModel.RunCommandAsync(
                () => viewModel.RestoreToNewBranchAsync(selectedCommit.Commit),
                nameof(viewModel.RestoreToNewBranchAsync)
            );
        }
    }
}
