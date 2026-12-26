using System.Collections;
using System.Collections.ObjectModel;
using Beutl.Engine;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Primitives;
using Beutl.Language;
using Beutl.ProjectSystem;
using Reactive.Bindings;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.Scene3DTab.ViewModels;

internal enum Scene3DItemKind
{
    Scene,
    Camera,
    Skybox,
    Light,
    Object,
}

internal sealed class Scene3DItemViewModel : IDisposable
{
    public Scene3DItemViewModel(EngineObject obj, Scene3DItemKind kind, bool expanded)
    {
        Object = obj;
        Kind = kind;
        Icon = ResolveIcon(obj, kind);
        IsExpanded = new ReactivePropertySlim<bool>(expanded);
    }

    public EngineObject Object { get; }
    public Scene3DItemKind Kind { get; }
    public Icon Icon { get; }
    public Scene3D RootScene { get; internal set; } = null!;

    public Scene3DItemViewModel? Parent { get; internal set; }
    public ObservableCollection<Scene3DItemViewModel> Children { get; } = [];

    public Element? Element { get; internal set; }
    public Element? SelectionElement { get; internal set; }
    public Element? EditElement { get; internal set; }
    public IList? ParentList { get; internal set; }
    public bool IsModelPart { get; internal set; }

    public ReactivePropertySlim<string> Name { get; } = new(string.Empty);
    public ReactivePropertySlim<bool> IsExpanded { get; }
    public ReactivePropertySlim<bool> IsHidden { get; } = new();
    public ReactivePropertySlim<bool> HasEye { get; } = new();
    public ReactivePropertySlim<bool> CanEdit { get; } = new();
    public ReactivePropertySlim<bool> HasLayer { get; } = new();
    public ReactivePropertySlim<int?> LayerNumber { get; } = new();
    public ReactivePropertySlim<string?> LayerTooltip { get; } = new();

    public void SetLayer(int? layer)
    {
        if (LayerNumber.Value == layer)
            return;
        LayerNumber.Value = layer;
        HasLayer.Value = layer.HasValue;
        LayerTooltip.Value = layer is { } number ? string.Format(Strings.Scene3DTabLayerTooltip, number) : null;
    }

    public void Dispose()
    {
        Name.Dispose();
        IsExpanded.Dispose();
        IsHidden.Dispose();
        HasEye.Dispose();
        CanEdit.Dispose();
        HasLayer.Dispose();
        LayerNumber.Dispose();
        LayerTooltip.Dispose();
    }

    private static Icon ResolveIcon(EngineObject obj, Scene3DItemKind kind) =>
        kind switch
        {
            Scene3DItemKind.Scene => Icon.CubeTree,
            Scene3DItemKind.Camera => Icon.Camera,
            Scene3DItemKind.Skybox => Icon.Image,
            Scene3DItemKind.Light => obj switch
            {
                DirectionalLight3D => Icon.WeatherSunny,
                PointLight3D => Icon.Lightbulb,
                SpotLight3D => Icon.Flash,
                _ => Icon.Lightbulb,
            },
            _ => obj switch
            {
                Model3D => Icon.CubeMultiple,
                Group3D => Icon.Group,
                MeshObject3D => Icon.Cube,
                Extrusion3D => Icon.Shapes,
                DrawableObject3D => Icon.DrawImage,
                Cube3D or Sphere3D or Cylinder3D or Plane3D or Cone3D or Torus3D or Capsule3D => Icon.Cube,
                _ => Icon.Cube,
            },
        };
}
