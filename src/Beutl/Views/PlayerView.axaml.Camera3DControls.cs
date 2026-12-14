using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using Reactive.Bindings.Extensions;

namespace Beutl.Views;

public partial class PlayerView
{
    private bool _updatingCamera3DTextBoxes;
    private string _syncedGizmoHudXText = "";
    private string _syncedGizmoHudYText = "";
    private string _syncedGizmoHudZText = "";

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
        vm.GizmoHudX.Subscribe(_ => SyncGizmoHudTextBoxes(vm)).DisposeWith(_disposables);
        vm.GizmoHudY.Subscribe(_ => SyncGizmoHudTextBoxes(vm)).DisposeWith(_disposables);
        vm.GizmoHudZ.Subscribe(_ => SyncGizmoHudTextBoxes(vm)).DisposeWith(_disposables);

        vm.Viewport3DTranslateSnapStep.Subscribe(_ => SyncSnapStepTextBoxes(vm)).DisposeWith(_disposables);
        vm.Viewport3DRotateSnapStep.Subscribe(_ => SyncSnapStepTextBoxes(vm)).DisposeWith(_disposables);
        vm.Viewport3DScaleSnapStep.Subscribe(_ => SyncSnapStepTextBoxes(vm)).DisposeWith(_disposables);

        SyncGizmoHudTextBoxes(vm);
        SyncSnapStepTextBoxes(vm);
    }

    private void SyncGizmoHudTextBoxes(PlayerViewModel vm)
    {
        _updatingCamera3DTextBoxes = true;
        try
        {
            if (!gizmoHudXBox.IsFocused)
            {
                _syncedGizmoHudXText = FormatHudNumber(vm.GizmoHudX.Value);
                gizmoHudXBox.Text = _syncedGizmoHudXText;
            }
            if (!gizmoHudYBox.IsFocused)
            {
                _syncedGizmoHudYText = FormatHudNumber(vm.GizmoHudY.Value);
                gizmoHudYBox.Text = _syncedGizmoHudYText;
            }
            if (!gizmoHudZBox.IsFocused)
            {
                _syncedGizmoHudZText = FormatHudNumber(vm.GizmoHudZ.Value);
                gizmoHudZBox.Text = _syncedGizmoHudZText;
            }
        }
        finally
        {
            _updatingCamera3DTextBoxes = false;
        }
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

    private void OnGizmoHudKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not PlayerViewModel vm)
            return;

        if (e.Key == Key.Enter)
        {
            CommitGizmoHudBoxes(vm);
            framePanel.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SyncGizmoHudTextBoxesForce(vm);
            framePanel.Focus();
            e.Handled = true;
        }
    }

    private void OnGizmoHudLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_updatingCamera3DTextBoxes || DataContext is not PlayerViewModel vm)
            return;

        CommitGizmoHudBoxes(vm);
    }

    private void CommitGizmoHudBoxes(PlayerViewModel vm)
    {
        string xText = gizmoHudXBox.Text?.Trim() ?? "";
        string yText = gizmoHudYBox.Text?.Trim() ?? "";
        string zText = gizmoHudZBox.Text?.Trim() ?? "";

        bool xEdited = !string.Equals(xText, _syncedGizmoHudXText, StringComparison.Ordinal);
        bool yEdited = !string.Equals(yText, _syncedGizmoHudYText, StringComparison.Ordinal);
        bool zEdited = !string.Equals(zText, _syncedGizmoHudZText, StringComparison.Ordinal);

        if (!xEdited && !yEdited && !zEdited)
        {
            SyncGizmoHudTextBoxesForce(vm);
            return;
        }

        float x = vm.GizmoHudX.Value;
        float y = vm.GizmoHudY.Value;
        float z = vm.GizmoHudZ.Value;
        bool xOk = !xEdited || TryParseHudNumber(xText, out x);
        bool yOk = !yEdited || TryParseHudNumber(yText, out y);
        bool zOk = !zEdited || TryParseHudNumber(zText, out z);

        if (xOk && yOk && zOk)
        {
            vm.ApplyGizmoHudValues(x, y, z, scene => RefusesEdit(scene));
        }

        SyncGizmoHudTextBoxesForce(vm);
    }

    private void SyncGizmoHudTextBoxesForce(PlayerViewModel vm)
    {
        _updatingCamera3DTextBoxes = true;
        try
        {
            _syncedGizmoHudXText = FormatHudNumber(vm.GizmoHudX.Value);
            _syncedGizmoHudYText = FormatHudNumber(vm.GizmoHudY.Value);
            _syncedGizmoHudZText = FormatHudNumber(vm.GizmoHudZ.Value);
            gizmoHudXBox.Text = _syncedGizmoHudXText;
            gizmoHudYBox.Text = _syncedGizmoHudYText;
            gizmoHudZBox.Text = _syncedGizmoHudZText;
        }
        finally
        {
            _updatingCamera3DTextBoxes = false;
        }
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
