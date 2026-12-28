using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using Reactive.Bindings.Extensions;

namespace Beutl.Views;

public partial class PlayerView
{
    private bool _editingGizmoHud;

    private void SetupCamera3DControls()
    {
        snapTranslateStepField.Limit(0.001f, 10000, 1);
        snapRotateStepField.Limit(0.1f, 180, 1);
        snapScaleStepField.Limit(0.001f, 100, 0.01f);
        snapTranslateStepField.ShowsRange = snapRotateStepField.ShowsRange = snapScaleStepField.ShowsRange = false;
        ShowShortcutInToolTip(gizmoTranslateButton, SceneEditorExtension.GizmoTranslateCommandId);
        ShowShortcutInToolTip(gizmoRotateButton, SceneEditorExtension.GizmoRotateCommandId);
        ShowShortcutInToolTip(gizmoScaleButton, SceneEditorExtension.GizmoScaleCommandId);
        ShowShortcutInToolTip(gizmoSpaceToggle, SceneEditorExtension.ToggleGizmoSpaceCommandId);
        ShowShortcutInToolTip(viewport3DSnapToggle, SceneEditorExtension.ToggleViewport3DSnapCommandId);
        ShowShortcutInToolTip(frameSelected3DButton, SceneEditorExtension.FrameSelected3DCommandId);
        ShowShortcutInToolTip(viewport3DProjectionToggle, SceneEditorExtension.ToggleViewport3DOrthoCommandId);
    }

    private void SubscribeCamera3DControls(PlayerViewModel vm)
    {
        vm.GizmoHudX.Subscribe(_ => SyncGizmoHudEditor(vm)).DisposeWith(_disposables);
        vm.GizmoHudY.Subscribe(_ => SyncGizmoHudEditor(vm)).DisposeWith(_disposables);
        vm.GizmoHudZ.Subscribe(_ => SyncGizmoHudEditor(vm)).DisposeWith(_disposables);
        vm.GizmoHudSteps.Subscribe(steps => (gizmoHudEditor.SmallChange, gizmoHudEditor.LargeChange) = steps)
            .DisposeWith(_disposables);
        vm.EditViewModel.HistoryManager.StateChanged.Subscribe(_ =>
        {
            void Refresh()
            {
                if (!_editingGizmoHud && vm.IsCameraMode.Value && vm.HasSelected3DObject.Value)
                {
                    vm.RefreshGizmoHud();
                    SyncGizmoHudEditor(vm, force: true);
                }
            }

            if (Dispatcher.UIThread.CheckAccess())
                Refresh();
            else
                Dispatcher.UIThread.Post(Refresh);
        }).DisposeWith(_disposables);

        snapTranslateStepField.Connect(vm.Viewport3DTranslateSnapStep).DisposeWith(_disposables);
        snapRotateStepField.Connect(vm.Viewport3DRotateSnapStep).DisposeWith(_disposables);
        snapScaleStepField.Connect(vm.Viewport3DScaleSnapStep).DisposeWith(_disposables);

        SyncGizmoHudEditor(vm, force: true);
    }

    // Force also overwrites the box that has the focus.
    private void SyncGizmoHudEditor(PlayerViewModel vm, bool force = false)
    {
        if (!force && _editingGizmoHud)
            return;

        if (force || !gizmoHudEditor.Classes.Contains(":focus-1st-textbox"))
            gizmoHudEditor.FirstValue = vm.GizmoHudX.Value;
        if (force || !gizmoHudEditor.Classes.Contains(":focus-2nd-textbox"))
            gizmoHudEditor.SecondValue = vm.GizmoHudY.Value;
        if (force || !gizmoHudEditor.Classes.Contains(":focus-3rd-textbox"))
            gizmoHudEditor.ThirdValue = vm.GizmoHudZ.Value;
    }

    private void OnGizmoSpaceToggleClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlayerViewModel vm)
            vm.ToggleGizmoSpace();
    }

    private void OnFrameSelected3DClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlayerViewModel vm)
            vm.FrameSelected3D(scene => RefusesEdit(scene));
    }

    private void OnToggleOrthographicPreviewClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlayerViewModel vm)
            vm.ToggleOrthographicPreview();
    }

    private void OnViewport3DPresetClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlayerViewModel vm
            && sender is MenuItem { Tag: string tag }
            && Enum.TryParse(tag, out Viewport3DViewPreset preset))
        {
            vm.SetOrthographicViewPreset(preset);
        }
    }

    private void OnGizmoHudValueChanged(object? sender, PropertyEditorValueChangedEventArgs e)
    {
        if (DataContext is not PlayerViewModel vm
            || e is not PropertyEditorValueChangedEventArgs<(float, float, float)> args)
        {
            return;
        }

        _editingGizmoHud = true;
        try
        {
            (float x, float y, float z) = args.NewValue;
            vm.PreviewGizmoHudValues(x, y, z, scene => RefusesEdit(scene));
        }
        finally
        {
            _editingGizmoHud = false;
        }
    }

    private void OnGizmoHudValueConfirmed(object? sender, PropertyEditorValueChangedEventArgs e)
    {
        if (DataContext is not PlayerViewModel vm
            || e is not PropertyEditorValueChangedEventArgs<(float, float, float)> args)
        {
            return;
        }

        _editingGizmoHud = true;
        try
        {
            (float x, float y, float z) = args.NewValue;
            vm.ConfirmGizmoHudValues(x, y, z, scene => RefusesEdit(scene));
        }
        finally
        {
            _editingGizmoHud = false;
        }

        SyncGizmoHudEditor(vm, force: true);
    }
}
