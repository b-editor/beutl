using Beutl.Editor.Components.ObjectPropertyTab.ViewModels;
using Beutl.Editor.Components.Scene3DTab;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Skyboxes;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.ViewModels;

public partial class EditViewModel : IScene3DTabHost
{
    private Scene3D? _selected3DScene;
    private EngineObject? _selected3DItem;
    private Element? _selected3DElement;
    private bool _updating3DSelectionFromTab;
    private event EventHandler? _selected3DItemChanged;

    Scene3DItemSelection? IScene3DTabHost.SelectedItem =>
        _selected3DScene is { } scene && _selected3DItem is { } item
            ? new Scene3DItemSelection(scene, item, _selected3DElement)
            : null;

    event EventHandler? IScene3DTabHost.SelectedItemChanged
    {
        add => _selected3DItemChanged += value;
        remove => _selected3DItemChanged -= value;
    }

    bool IScene3DTabHost.CanFrame =>
        !IsDisposingOrDisposed
        && Player is not null
        && Player.IsCameraMode.Value
        && _selected3DItem is Object3D or Light3D;

    void IScene3DTabHost.Select(Scene3D scene, EngineObject item, Element? element)
    {
        if (IsDisposingOrDisposed || Player is null)
            return;

        _updating3DSelectionFromTab = true;
        try
        {
            if (item is Object3D obj)
                Player.Set3DSelection(scene, [obj], obj);
            else if (item is Light3D light)
                Player.Set3DLightSelection(scene, light);
            else
                Player.Set3DSelection(scene, []);

            _selected3DScene = scene;
            _selected3DItem = item;
            _selected3DElement = element
                ?? item.FindHierarchicalParent<Element>()
                ?? scene.FindHierarchicalParent<Element>();
        }
        finally
        {
            _updating3DSelectionFromTab = false;
        }

        Element? owner = _selected3DElement;
        KeepingFrontTabs(() =>
        {
            if (owner is not null)
                _editorSelection.Select(owner, notifyIfSelected: true);
            if (
                item is ICoreObject coreObject
                && ObjectPropertyTabViewModel.FindReusable(this, coreObject) is { } objectTab
            )
            {
                objectTab.NavigateCore(coreObject, false, null);
            }
        });
        _selected3DItemChanged?.Invoke(this, EventArgs.Empty);
    }

    void IScene3DTabHost.FrameSelection()
    {
        if (IsDisposingOrDisposed || !((IScene3DTabHost)this).CanFrame)
            return;
        ContextCommandDefinition<EditViewModel>? command = SceneEditorExtension
            .Instance.ContextCommands.OfType<ContextCommandDefinition<EditViewModel>>()
            .FirstOrDefault(definition => definition.Id == SceneEditorExtension.FrameSelected3DCommandId);
        command
            ?.ExecuteOnAsync(this, new ContextCommandExecution(command.Id) { EditorContext = this })
            .GetAwaiter()
            .GetResult();
    }

    internal void On3DSelectionChanged(PlayerViewModel player)
    {
        if (IsDisposingOrDisposed || _updating3DSelectionFromTab)
            return;
        if (Player is null || !ReferenceEquals(Player, player))
            return;

        Scene3D? active = player.Active3DScene;
        EngineObject? item = (EngineObject?)player.Selected3DLight ?? player.PrimarySelected3DObject;
        if (item is not null)
        {
            if (ReferenceEquals(_selected3DScene, active) && ReferenceEquals(_selected3DItem, item))
                return;
            _selected3DScene = active;
            _selected3DItem = item;
            _selected3DElement = null;
            _selected3DItemChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (_selected3DItem is null)
            return;
        bool keep =
            active is not null
            && ReferenceEquals(_selected3DScene, active)
            && _selected3DItem is Scene3D or Camera3D or Skybox3D
            && (
                ReferenceEquals(_selected3DItem, active)
                || ReferenceEquals(_selected3DItem, active.Camera.Value)
                || ReferenceEquals(_selected3DItem, active.Skybox.Value)
            );
        if (keep)
            return;

        _selected3DScene = active;
        _selected3DItem = null;
        _selected3DElement = null;
        _selected3DItemChanged?.Invoke(this, EventArgs.Empty);
    }
}
