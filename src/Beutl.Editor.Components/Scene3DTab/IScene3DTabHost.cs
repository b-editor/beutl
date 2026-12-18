using Beutl.Engine;
using Beutl.Graphics3D;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.Scene3DTab;

internal readonly record struct Scene3DItemSelection(Scene3D Scene, EngineObject Item, Element? Element);

internal interface IScene3DTabHost
{
    Scene3DItemSelection? SelectedItem { get; }

    event EventHandler? SelectedItemChanged;

    void Select(Scene3D scene, EngineObject item, Element? element);

    void FrameSelection();

    bool CanFrame { get; }
}
