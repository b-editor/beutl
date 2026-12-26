using Beutl.Editor.Components.AgentTab;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

internal enum PreviewTool
{
    Move,
    Hand,
    Crop,
    Camera3D,
    Note,
}

public partial class PlayerViewModel
{
    private PreviewTool? _toolAfterTemporaryHand;

    // The tool that marks the frame for a note to the agent. It also has the timeline's ruler take ranges.
    public ReactivePropertySlim<bool> IsNoteMode { get; } = new(false);

    // Whether a drag with it draws a line by hand instead of a box.
    public ReactivePropertySlim<bool> DrawsNoteByHand { get; } = new(false);

    public bool CanMarkNotes => EditViewModel.GetService<IAgentWorkspaceHost>() is not null;

    private void InitializeNoteTool()
    {
        var session = EditViewModel.GetRequiredService<AgentReviewSession>();
        IsNoteMode
            .CombineLatest(IsFrameOnlyView, static (isOn, frameOnly) => isOn && !frameOnly)
            .Subscribe(isMarking => session.IsMarking.Value = isMarking)
            .DisposeWith(_disposables);
    }

    internal void SelectPreviewTool(PreviewTool tool)
    {
        if (_toolAfterTemporaryHand.HasValue)
        {
            // A selection made while panning takes effect at the end of the gesture.
            _toolAfterTemporaryHand = tool;
            return;
        }

        ApplyPreviewTool(tool);
    }

    internal void BeginTemporaryHand()
    {
        _toolAfterTemporaryHand ??= (IsHandMode.Value, IsCropMode.Value, IsCameraMode.Value, IsNoteMode.Value) switch
        {
            (true, _, _, _) => PreviewTool.Hand,
            (_, true, _, _) => PreviewTool.Crop,
            (_, _, true, _) => PreviewTool.Camera3D,
            (_, _, _, true) => PreviewTool.Note,
            _ => PreviewTool.Move,
        };
        ApplyPreviewTool(PreviewTool.Hand);
    }

    internal void EndTemporaryHand()
    {
        if (_toolAfterTemporaryHand is not { } tool)
            return;

        _toolAfterTemporaryHand = null;
        ApplyPreviewTool(tool);
    }

    private void ApplyPreviewTool(PreviewTool tool)
    {
        IsMoveMode.Value = tool == PreviewTool.Move;
        IsHandMode.Value = tool == PreviewTool.Hand;
        IsCropMode.Value = tool == PreviewTool.Crop;
        IsCameraMode.Value = tool == PreviewTool.Camera3D;
        IsNoteMode.Value = tool == PreviewTool.Note;
    }
}
