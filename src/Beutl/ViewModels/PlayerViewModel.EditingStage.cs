using System.Reactive.Linq;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.NodeGraph;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

public partial class PlayerViewModel
{
    // The effect selected for editing whose handles sit on the picture it passes on (see IEditingStageProvider).
    private ReadOnlyReactivePropertySlim<IEditingStageProvider?> _editingStageEffect = null!;
    private volatile GraphEditingFrame? _graphEditingFrame;

    private sealed record GraphEditingFrame(FilterEffect Effect, MediaTime Time, Matrix? Transform);

    // The effect at whose stage the shown frame stops, the effects after it hidden; null when the frame shows them all.
    internal ReactivePropertySlim<IEditingStageProvider?> ShownEditingStage { get; } = new();

    // Whether a click makes an input of the scene from what it is on, with any tool but the hand.
    internal ReadOnlyReactivePropertySlim<bool> AddsSceneInputs { get; private set; } = null!;

    // The Move tool's handles show while paused, and give way to the path editor's points, to the frame-only view, and to the
    // adding of inputs.
    internal ReadOnlyReactivePropertySlim<bool> AreEditingHandlesShown { get; private set; } = null!;

    private void InitializeEditingStage()
    {
        var linkSelection = EditViewModel.GetRequiredService<IPropertyLinkSelection>();
        AddsSceneInputs = linkSelection.IsSelectingLinkTarget
            .Select(_ => linkSelection.Picker is SceneInputPicker { CreatesInputs: true })
            .CombineLatest(IsFrameOnlyView, static (adds, frameOnly) => adds && !frameOnly)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        // Its points would take the clicks. It stays open for an element that a pinned tab shows.
        AddsSceneInputs.Where(static adds => adds)
            .Subscribe(_ => PathEditor.FigureContext.Value = null)
            .DisposeWith(_disposables);
        // A click on an element would choose it, where adding inputs has the clicks.
        AddsSceneInputs.Where(static adds => adds)
            .Subscribe(_ => FinishMatteTools())
            .DisposeWith(_disposables);
        AreEditingHandlesShown = IsMoveMode
            .CombineLatest(IsPlaying, PathEditor.IsVisible, IsFrameOnlyView, AddsSceneInputs,
                _pickingSubjects.CombineLatest(_brushing, static (picked, brushed) => picked ?? brushed), IsReviewing,
                static (move, playing, path, frameOnly, addsInputs, picked, reviewing)
                    => move && !playing && !path && !frameOnly && !addsInputs && picked is null && !reviewing)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        // Without handles the whole chain shows.
        _editingStageEffect = _editorSelection.SelectedObject
            .CombineLatest(AreEditingHandlesShown,
                static (selected, shown) => shown ? selected as IEditingStageProvider : null)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        _editingStageEffect.Skip(1).Subscribe(_ =>
        {
            if (!IsPlaybackActive)
                QueueRender();
        }).DisposeWith(_disposables);
        ShownEditingStage.DisposeWith(_disposables);
    }

    // The effects acting on what the stage's effect gives. Null when none does, as the stage is then the whole frame.
    private static IReadOnlySet<EngineObject>? GetEditingStageDisabledEffects(IEditingStageProvider? stage)
        => stage is FilterEffect effect && FilterEffectOrder.After(effect) is { Count: > 0 } after ? after : null;

    private static EngineObject? FindEditingGraph(FilterEffect effect)
    {
        EngineObject? graph = null;
        for (IHierarchical? parent = effect.FindHierarchicalParent<GraphModel>(); parent is not null; parent = parent.HierarchicalParent)
        {
            if (parent is GraphModel { HierarchicalParent: EngineObject owner } && owner is INodeGraphHost)
                graph = owner;
        }
        return graph;
    }

    internal Matrix? GetEditingGraphTransform(FilterEffect effect, MediaTime time)
    {
        if (FindEditingGraph(effect) is null) return Matrix.Identity;

        MediaTime displayedTime = time.RoundToFrame(GetFrameRate(), MidpointRounding.AwayFromZero);
        return _graphEditingFrame is { } frame && ReferenceEquals(frame.Effect, effect) && frame.Time == displayedTime
            ? frame.Transform
            : null;
    }
}
