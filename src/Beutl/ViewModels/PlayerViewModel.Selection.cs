using System.Reactive.Linq;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

public partial class PlayerViewModel
{
    // How far beside the original a duplicate is put, as a part of the frame's width, so that both are seen.
    private const float DuplicateOffset = 0.025f;

    private bool _selectsHere;

    // Whether what is selected was selected in the preview, which has the bar with its actions then. Whoever works in the timeline
    // has the actions there, and wants to see the frame.
    internal ReactivePropertySlim<bool> IsSelectedHere { get; } = new();

    // What can be done with what is selected, while the preview offers it.
    internal ReactivePropertySlim<PreviewSelectionViewModel?> Selection { get; } = new();

    internal ReactiveProperty<bool> ShowsPreviewBar { get; private set; } = null!;

    internal ReactiveProperty<bool> ShowsMotionPath { get; private set; } = null!;

    // None while something else is selected, such as an effect.
    internal IReadOnlyList<Element> SelectedElements => [.. _editorSelection.SelectedElements];

    // The frame that is shown while nothing plays.
    internal MediaTime DisplayedTime => _editorClock.CurrentTime.Value.RoundToFrame(GetFrameRate(), MidpointRounding.AwayFromZero);

    internal void SelectHere(Action select)
    {
        _selectsHere = true;
        try
        {
            select();
        }
        finally
        {
            _selectsHere = false;
        }

        IsSelectedHere.Value = _editorSelection.SelectedElements.Count > 0;
    }

    // Offers what can be done with the elements. The drawable is what the handles are for while there is only one.
    internal void ShowSelection(IReadOnlyList<Element> elements, Drawable? drawable)
    {
        PreviewSelectionViewModel? current = Selection.Value;
        if (current?.IsFor(elements, drawable) == true)
        {
            current.Refresh();
            return;
        }

        Selection.Value = elements.Count == 0 ? null : new PreviewSelectionViewModel(_editViewModel, elements, drawable);
        current?.Dispose();
    }

    internal void GroupSelection()
    {
        if (EditViewModel.GetRequiredService<IElementGroupService>()
                .Group(EditViewModel.Scene, _editorSelection.GetTargetElements(EditViewModel.Scene)) is { } group)
        {
            SelectHere(() => _editorSelection.SelectOnly([group]));
        }
    }

    internal void DeleteSelection()
        => EditViewModel.GetRequiredService<IElementStructureService>().Delete(
            EditViewModel.Scene, _editorSelection.GetTargetElements(EditViewModel.Scene),
            EditViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig.IsRippleEnabled.Value);

    // The duplicates are above the originals and at the same time, a little beside them, and are selected.
    internal void DuplicateSelection()
    {
        Scene scene = EditViewModel.Scene;
        INotificationService notifications = EditViewModel.GetRequiredService<INotificationService>();
        if (scene.Uri is null)
        {
            notifications.ShowWarning(Strings.Duplicate_Failed, Strings.Duplicate_ProjectNotSaved);
            return;
        }

        IReadOnlyList<Element> selected = SelectedElements;
        Element[] sources = [.. _editorSelection.GetTargetElements(scene)
            .Where(element => ElementDuplicateService.IsEligibleSource(scene, element))];
        if (sources.Length == 0) return;
        if (ElementPlacementHelper.FindFreeLayer(scene, sources, sources.Max(element => element.ZIndex.Value) + 1) is not { } layer)
        {
            notifications.ShowError(Strings.Duplicate_Failed, string.Empty);
            return;
        }

        // What a group holds moves with the group. What is linked with one of the elements does not move by itself.
        HashSet<Element> held = [.. sources.SelectMany(source => GroupElement.Of(source)?.GetMembers(scene) ?? [])];
        var context = new CompositionContext(DisplayedTime);
        float offset = MathF.Round(scene.FrameSize.Value.Width * DuplicateOffset);
        Element[] copies = [];
        EditViewModel.HistoryManager.ExecuteInTransaction(
            () =>
            {
                DuplicateOutcome outcome = EditViewModel.GetRequiredService<IElementDuplicateService>().DuplicateAtClickedPosition(
                    scene, sources, sources.Min(element => element.Start.Value), layer, sourceGroups: null);
                copies = [.. outcome.Copies.Where(pair => selected.Contains(pair.Source)).Select(pair => pair.Copy)];
                foreach (Drawable drawable in outcome.Copies.Where(pair => !held.Contains(pair.Source)).SelectMany(pair => pair.Copy.Objects.OfType<Drawable>()))
                    PlacementEdits.Shift(drawable, new Vector(offset, offset), context);
            },
            CommandNames.DuplicateElement);

        if (copies.Length == 0)
            notifications.ShowError(Strings.Duplicate_Failed, string.Empty);
        else
            SelectHere(() => _editorSelection.SelectOnly(copies));
    }

    internal void FlipSelection()
    {
        if (Selection.Value is not { Drawable: { } drawable, CanEdit.Value: true }) return;

        EditViewModel.HistoryManager.ExecuteInTransaction(
            () => PlacementEdits.FlipHorizontally(drawable, new CompositionContext(DisplayedTime)), CommandNames.TransformElement);
    }

    private void InitializeSelection()
    {
        EditorConfig config = EditViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig;
        ShowsPreviewBar = SettingBinding.Bind(config.ShowPreviewBar, _disposables);
        ShowsMotionPath = SettingBinding.Bind(config.ShowMotionPath, _disposables);
        _editorSelection.SelectedElements.CollectionChangedAsObservable().Select(_ => Unit.Default)
            .Merge(_editorSelection.SelectedObject.Skip(1).Select(_ => Unit.Default))
            .Subscribe(_ =>
            {
                if (!_selectsHere) IsSelectedHere.Value = false;
            })
            .DisposeWith(_disposables);
        IsSelectedHere.DisposeWith(_disposables);
        Disposable.Create(() => ShowSelection([], null)).DisposeWith(_disposables);
        Selection.DisposeWith(_disposables);
    }
}
