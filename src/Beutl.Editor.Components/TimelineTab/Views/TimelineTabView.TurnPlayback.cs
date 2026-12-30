using Avalonia;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Media;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.TimelineTab.Views;

// While the preview plays what a turn of an agent changed: where that is, and where the elements were that the turn has removed.
public sealed partial class TimelineTabView
{
    private IAgentTurnPlayback? TurnPlayback => ViewModel?.EditorContext.GetService<IAgentTurnPlayback>();

    private void SubscribeTurnPlayback(TimelineTabViewModel viewModel)
    {
        if (viewModel.EditorContext.GetService<IAgentTurnPlayback>() is not { } playback) return;

        playback.State.Select(_ => 0)
            .Merge(viewModel.Scale.Select(_ => 0))
            .Merge(viewModel.LayerHeightChanged.Select(_ => 0))
            .Subscribe(_ => ShowTurnPlayback(viewModel, playback.State.Value))
            .DisposeWith(_disposables);
        Disposable.Create(() => ShowTurnPlayback(viewModel, null)).DisposeWith(_disposables);
    }

    private void ShowTurnPlayback(TimelineTabViewModel viewModel, AgentTurnPlaybackState? state)
    {
        if (state is null)
        {
            Scale.SetTurnRanges([], 0);
            overlay.SetTurn([], 0, []);
            return;
        }

        float scale = viewModel.Options.Value.Scale;
        TimeRange[] ranges = [.. state.Changes.Select(change => change.GetRange(state.ShowsBefore))];
        Scale.SetTurnRanges(ranges, state.Index);
        overlay.SetTurn(
            [.. ranges.Select(range => (range.Start.TimeToPixel(scale), range.End.TimeToPixel(scale)))],
            state.Index,
            [
                .. state.Changes.SelectMany(change => change.Parts).Where(part => part.Status == ElementChangeStatus.Removed)
                    .Select(part => (
                        new Rect(part.Before.Start.TimeToPixel(scale), viewModel.CalculateLayerTop(viewModel.Folding.GetShownRow(part.Layer)),
                            part.Before.Duration.TimeToPixel(scale), viewModel.LayerRowHeight.Value),
                        // The name of what is there now can be read instead.
                        viewModel.Scene.Children.Any(element => element.ZIndex.Value == part.Layer
                            && element.Range.Start < part.Before.End && element.Range.End > part.Before.Start) ? null : (string?)part.Name)),
            ]);
    }

    // A press on the ruler or on an element is the next thing that the user does. The playhead stays where that brings it.
    private void EndTurnPlayback(PointerPressedEventArgs e)
    {
        if (TurnPlayback is { State.Value: not null } playback && e.Source is Visual source
            && (RulerBar.IsVisualAncestorOf(source) || TimelinePanel == source || TimelinePanel.IsVisualAncestorOf(source)))
        {
            playback.Stop(goBack: false);
        }
    }
}
