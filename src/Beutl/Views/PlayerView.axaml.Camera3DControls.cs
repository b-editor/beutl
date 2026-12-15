using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Beutl.Controls.PropertyEditors;
using Beutl.Graphics3D.Gizmo;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using Reactive.Bindings.Extensions;

namespace Beutl.Views;

public partial class PlayerView
{
    private bool _updatingCamera3DTextBoxes;
    private bool _editingGizmoHud;

    private void SetupCamera3DControls()
    {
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
        vm.SelectedGizmoMode.Subscribe(_ => UpdateGizmoHudStepIncrements(vm)).DisposeWith(_disposables);
        vm.Selected3DObjectLabel.Subscribe(_ => UpdateGizmoHudStepIncrements(vm)).DisposeWith(_disposables);
        vm.EditViewModel.HistoryManager.StateChanged.Subscribe(_ =>
        {
            void Refresh()
            {
                if (!_editingGizmoHud && vm.IsCameraMode.Value && vm.HasSelected3DObject.Value)
                {
                    vm.RefreshGizmoHud();
                    SyncGizmoHudEditorForce(vm);
                }
            }

            if (Dispatcher.UIThread.CheckAccess())
                Refresh();
            else
                Dispatcher.UIThread.Post(Refresh);
        }).DisposeWith(_disposables);

        vm.Viewport3DTranslateSnapStep.Subscribe(_ => SyncSnapStepTextBoxes(vm)).DisposeWith(_disposables);
        vm.Viewport3DRotateSnapStep.Subscribe(_ => SyncSnapStepTextBoxes(vm)).DisposeWith(_disposables);
        vm.Viewport3DScaleSnapStep.Subscribe(_ => SyncSnapStepTextBoxes(vm)).DisposeWith(_disposables);

        UpdateGizmoHudStepIncrements(vm);
        SyncGizmoHudEditorForce(vm);
        SyncSnapStepTextBoxes(vm);
    }

    private void UpdateGizmoHudStepIncrements(PlayerViewModel vm)
    {
        GizmoMode mode = vm.ActiveGizmoMode;
        if (vm.Selected3DLight is not null && mode == GizmoMode.Rotate)
        {
            gizmoHudEditor.SmallChange = 0.01f;
            gizmoHudEditor.LargeChange = 0.1f;
            return;
        }

        switch (mode)
        {
            case GizmoMode.Scale:
                gizmoHudEditor.SmallChange = 0.01f;
                gizmoHudEditor.LargeChange = 0.1f;
                break;
            case GizmoMode.Rotate:
                gizmoHudEditor.SmallChange = 1f;
                gizmoHudEditor.LargeChange = 15f;
                break;
            default:
                gizmoHudEditor.SmallChange = 1f;
                gizmoHudEditor.LargeChange = 10f;
                break;
        }
    }

    private void SyncGizmoHudEditor(PlayerViewModel vm)
    {
        if (_editingGizmoHud)
            return;

        if (!gizmoHudEditor.Classes.Contains(":focus-1st-textbox"))
            gizmoHudEditor.FirstValue = vm.GizmoHudX.Value;
        if (!gizmoHudEditor.Classes.Contains(":focus-2nd-textbox"))
            gizmoHudEditor.SecondValue = vm.GizmoHudY.Value;
        if (!gizmoHudEditor.Classes.Contains(":focus-3rd-textbox"))
            gizmoHudEditor.ThirdValue = vm.GizmoHudZ.Value;
    }

    private void SyncGizmoHudEditorForce(PlayerViewModel vm)
    {
        gizmoHudEditor.FirstValue = vm.GizmoHudX.Value;
        gizmoHudEditor.SecondValue = vm.GizmoHudY.Value;
        gizmoHudEditor.ThirdValue = vm.GizmoHudZ.Value;
    }

    private void SyncSnapStepTextBoxes(PlayerViewModel vm)
    {
        _updatingCamera3DTextBoxes = true;
        try
        {
            if (!snapTranslateStepBox.IsFocused)
                snapTranslateStepBox.Text = FormatHudNumber(vm.Viewport3DTranslateSnapStep.Value);
            if (!snapRotateStepBox.IsFocused)
                snapRotateStepBox.Text = FormatHudNumber(vm.Viewport3DRotateSnapStep.Value);
            if (!snapScaleStepBox.IsFocused)
                snapScaleStepBox.Text = FormatHudNumber(vm.Viewport3DScaleSnapStep.Value);
        }
        finally
        {
            _updatingCamera3DTextBoxes = false;
        }
    }

    private static string FormatHudNumber(float value)
    {
        if (!float.IsFinite(value))
            return "0";
        if (MathF.Abs(value) < 1e-4f)
            value = 0f;
        return value.ToString("0.###", CultureInfo.CurrentCulture);
    }

    private static bool TryParseHudNumber(string? text, out float value)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            value = 0f;
            return false;
        }

        string trimmed = text.Trim();
        return float.TryParse(trimmed, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
            || float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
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

        SyncGizmoHudEditorForce(vm);
    }

    private void OnSnapStepKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not PlayerViewModel vm)
            return;

        if (e.Key == Key.Enter)
        {
            CommitSnapStepBoxes(vm);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SyncSnapStepTextBoxesForce(vm);
            e.Handled = true;
        }
    }

    private void OnSnapStepLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_updatingCamera3DTextBoxes || DataContext is not PlayerViewModel vm)
            return;

        CommitSnapStepBoxes(vm);
    }

    private void CommitSnapStepBoxes(PlayerViewModel vm)
    {
        if (TryParseHudNumber(snapTranslateStepBox.Text, out float t) && t > 0f)
            vm.Viewport3DTranslateSnapStep.Value = Math.Clamp(t, 0.001f, 10000f);

        if (TryParseHudNumber(snapRotateStepBox.Text, out float r) && r > 0f)
            vm.Viewport3DRotateSnapStep.Value = Math.Clamp(r, 0.1f, 180f);

        if (TryParseHudNumber(snapScaleStepBox.Text, out float s) && s > 0f)
            vm.Viewport3DScaleSnapStep.Value = Math.Clamp(s, 0.001f, 100f);

        SyncSnapStepTextBoxesForce(vm);
    }

    private void SyncSnapStepTextBoxesForce(PlayerViewModel vm)
    {
        _updatingCamera3DTextBoxes = true;
        try
        {
            snapTranslateStepBox.Text = FormatHudNumber(vm.Viewport3DTranslateSnapStep.Value);
            snapRotateStepBox.Text = FormatHudNumber(vm.Viewport3DRotateSnapStep.Value);
            snapScaleStepBox.Text = FormatHudNumber(vm.Viewport3DScaleSnapStep.Value);
        }
        finally
        {
            _updatingCamera3DTextBoxes = false;
        }
    }
}
