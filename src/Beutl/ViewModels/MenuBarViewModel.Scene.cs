using System.Diagnostics.CodeAnalysis;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels;

public partial class MenuBarViewModel
{
    [MemberNotNull(
        nameof(NewScene),
        nameof(RenameScene),
        nameof(OpenSceneInWindow),
        nameof(ImportMedia),
        nameof(DeleteLayer),
        nameof(CutLayer),
        nameof(PasteLayer),
        nameof(CopyLayer),
        nameof(SelectAll),
        nameof(ShowSceneSettings),
        nameof(RemoveFromProject),
        nameof(ShowUndisplayableData)
    )]
    private void InitializeSceneCommands(IObservable<bool> isSceneOpened)
    {
        IObservable<bool> isProjectOpenedAndTabOpened = Follow(
            IsProjectOpened.CombineLatest(_shownTab).Select(i => i is { First: true, Second: not null })
        );

        // A scene belongs to a project.
        NewScene = new AsyncReactiveCommand(IsProjectOpened);
        RenameScene = new AsyncReactiveCommand<EditorTabItem?>(isSceneOpened);
        // For the scene the main window shows, while it has another one to show.
        OpenSceneInWindow = new ReactiveCommandSlim(
            Follow(
                _shownTab
                    .Select(static _ => Unit.Default)
                    .Merge(_editorService.DetachedScenesChanged)
                    .Select(_ => _editorService.CanDetach(_shownTab.Value))
            )
        ).WithSubscribe(() =>
        {
            if (_shownTab.Value is { } tab)
                _editorService.Detach(tab);
        });
        ImportMedia = new AsyncReactiveCommand(isSceneOpened);

        RemoveFromProject = new(isProjectOpenedAndTabOpened);

        DeleteLayer = new AsyncReactiveCommand(isSceneOpened).WithSubscribe(OnDeleteElement);

        CutLayer = new AsyncReactiveCommand(isSceneOpened).WithSubscribe(OnCutElement);
        CopyLayer = new AsyncReactiveCommand(isSceneOpened).WithSubscribe(OnCopyElement);
        PasteLayer = new AsyncReactiveCommand(isSceneOpened).WithSubscribe(OnPasteElement);
        SelectAll = new ReactiveCommandSlim(isSceneOpened).WithSubscribe(OnSelectAll);

        ShowSceneSettings = new ReactiveCommandSlim(isSceneOpened).WithSubscribe(OnShowSceneSettings);
        RelinkMedia = new AsyncReactiveCommand(isSceneOpened).WithSubscribe(async () =>
        {
            if (TryGetSelectedEditViewModel(out var editor))
                await editor.OpenMissingMediaAsync(refresh: true);
        });
        ShowUndisplayableData = new ReactiveCommandSlim(isSceneOpened).WithSubscribe(() =>
        {
            if (TryGetSelectedEditViewModel(out var editor))
                editor.OpenUndisplayableData();
        });
    }

    public AsyncReactiveCommand NewScene { get; private set; }

    public AsyncReactiveCommand<EditorTabItem?> RenameScene { get; private set; }

    internal ReactiveCommandSlim OpenSceneInWindow { get; private set; }

    public AsyncReactiveCommand ImportMedia { get; private set; }

    internal AsyncReactiveCommand ExportSubtitles { get; }

    public ReactiveCommandSlim<EditorTabItem?> RemoveFromProject { get; private set; }

    public AsyncReactiveCommand DeleteLayer { get; private set; }

    public AsyncReactiveCommand CutLayer { get; private set; }

    public AsyncReactiveCommand CopyLayer { get; private set; }

    public AsyncReactiveCommand PasteLayer { get; private set; }

    public ReactiveCommandSlim SelectAll { get; private set; }

    public ReactiveCommandSlim ShowSceneSettings { get; private set; }

    public AsyncReactiveCommand RelinkMedia { get; private set; }

    public ReactiveCommandSlim ShowUndisplayableData { get; private set; }

    private bool TryGetSelectedEditViewModel([NotNullWhen(true)] out EditViewModel? viewModel)
    {
        if (_shownTab.Value?.Context.Value is EditViewModel editViewModel)
        {
            viewModel = editViewModel;
            return true;
        }
        else
        {
            viewModel = null;
            return false;
        }
    }

    private Task OnDeleteElement()
    {
        if (
            TryGetSelectedEditViewModel(out EditViewModel? viewModel)
            && viewModel.Scene is Scene scene
            && viewModel.GetService<IEditorSelection>() is { } selection
        )
        {
            viewModel
                .GetRequiredService<IElementStructureService>()
                .Delete(
                    scene,
                    selection.GetTargetElements(scene),
                    _editorService
                        .AppServices.GetRequiredService<GlobalConfiguration>()
                        .EditorConfig.IsRippleEnabled.Value
                );
        }

        return Task.CompletedTask;
    }

    private async Task OnCutElement()
    {
        if (
            TryGetSelectedEditViewModel(out EditViewModel? viewModel)
            && viewModel.Scene is Scene scene
            && viewModel.GetService<IEditorSelection>() is { } selection
        )
        {
            await viewModel
                .GetRequiredService<IElementClipboardService>()
                .CutAsync(
                    scene,
                    selection.GetTargetElements(scene),
                    _editorService
                        .AppServices.GetRequiredService<GlobalConfiguration>()
                        .EditorConfig.IsRippleEnabled.Value
                );
        }
    }

    private async Task OnCopyElement()
    {
        if (
            TryGetSelectedEditViewModel(out EditViewModel? viewModel)
            && viewModel.Scene is Scene scene
            && viewModel.GetService<IEditorSelection>() is { } selection
        )
        {
            await viewModel
                .GetRequiredService<IElementClipboardService>()
                .CopyAsync(selection.GetTargetElements(scene));
        }
    }

    private async Task OnPasteElement()
    {
        if (!TryGetSelectedEditViewModel(out EditViewModel? viewModel))
            return;

        // An open timeline pastes where it was last clicked and scrolls to the pasted clip.
        if (viewModel.FindToolTab<TimelineTabViewModel>() is { } timeline)
        {
            await timeline.Paste.ExecuteAsync();
            return;
        }

        Scene scene = viewModel.Scene;
        (MediaTime start, int layer) = PlayheadPlacement.Find(viewModel, scene);
        try
        {
            ElementPasteOutcome outcome = await viewModel
                .GetRequiredService<IElementClipboardService>()
                .PasteAsync(scene, start, layer);
            if (outcome.AddFailure is { } failure)
            {
                TimelineTabViewModel.ShowPasteFailure(Notifications, failure);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An exception has occurred while pasting an element.");
            Notifications.ShowError(MessageStrings.UnexpectedError, ex.Message);
        }
    }

    private void OnSelectAll()
    {
        if (TryGetSelectedEditViewModel(out EditViewModel? viewModel))
            viewModel.GetService<IEditorSelection>()?.SelectAll(viewModel.Scene);
    }

    private void OnShowSceneSettings()
    {
        if (TryGetSelectedEditViewModel(out EditViewModel? viewModel))
        {
            SceneSettingsTabHelper.Show(viewModel);
        }
    }
}
