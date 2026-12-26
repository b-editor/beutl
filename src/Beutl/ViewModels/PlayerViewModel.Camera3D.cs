using System.Numerics;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Meshes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Utilities;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

public enum Viewport3DViewPreset
{
    Front,
    Back,
    Right,
    Left,
    Top,
    Bottom,
}

public partial class PlayerViewModel
{
    private Scene3D? _active3DScene;
    private readonly List<Object3D> _selected3DObjects = [];
    private Object3D? _primarySelected3DObject;
    private Light3D? _selected3DLight;
    private Viewport3DViewPreset? _activeOrthoPreset;
    private GizmoHudEditSession? _gizmoHudSession;
    private bool _gizmoHudSessionMutated;

    public ReactivePropertySlim<GizmoSpace> SelectedGizmoSpace { get; } = new(GizmoSpace.World);

    public ReactivePropertySlim<bool> IsLocalGizmoSpace { get; } = new(false);

    public ReactivePropertySlim<string> GizmoSpaceLabel { get; } = new(Strings.Gizmo_SpaceWorld);

    public ReactivePropertySlim<bool> ShowGizmoTransformHud { get; } = new(false);

    public ReactivePropertySlim<bool> ShowViewport3DProjectionBadge { get; } = new(false);

    public ReactiveProperty<bool> IsViewport3DSnapEnabled { get; private set; } = null!;

    public ReactiveProperty<float> Viewport3DTranslateSnapStep { get; private set; } = null!;

    public ReactiveProperty<float> Viewport3DRotateSnapStep { get; private set; } = null!;

    public ReactiveProperty<float> Viewport3DScaleSnapStep { get; private set; } = null!;

    public ReactivePropertySlim<bool> IsOrthographicPreview { get; } = new(false);

    public ReactivePropertySlim<string> Viewport3DProjectionLabel { get; } = new(Strings.Viewport3D_Perspective);

    public ReactivePropertySlim<bool> HasSelected3DObject { get; } = new(false);

    public ReactivePropertySlim<int> Selected3DObjectCount { get; } = new(0);

    public ReactivePropertySlim<string> Selected3DObjectLabel { get; } = new("");

    public ReactivePropertySlim<float> GizmoHudX { get; } = new(0f);

    public ReactivePropertySlim<float> GizmoHudY { get; } = new(0f);

    public ReactivePropertySlim<float> GizmoHudZ { get; } = new(0f);

    public ReactivePropertySlim<bool> IsGizmoHudRelative { get; } = new(false);

    public ReactivePropertySlim<string> GizmoHudUnit { get; } = new("");

    internal ReactivePropertySlim<(float Small, float Large)> GizmoHudSteps { get; } = new((1f, 10f));

    internal Scene3D? Active3DScene => _active3DScene;

    internal IReadOnlyList<Object3D> Selected3DObjects => _selected3DObjects;

    internal Object3D? PrimarySelected3DObject => _primarySelected3DObject;

    internal Light3D? Selected3DLight => _selected3DLight;

    internal GizmoMode ActiveGizmoMode
    {
        get
        {
            if (_selected3DLight is { } light && GetLightShape(light) is { } shape)
                return LightGizmo.GetEffectiveMode(shape, SelectedGizmoMode.Value);

            return SelectedGizmoMode.Value;
        }
    }

    internal bool IsDragging3DGizmo { get; set; }

    private void InitializeCamera3D(EditorConfig editorConfig)
    {
        IsViewport3DSnapEnabled = SettingBinding.Bind(editorConfig.IsViewport3DSnapEnabled, _disposables);
        Viewport3DTranslateSnapStep = SettingBinding.Bind(editorConfig.Viewport3DTranslateSnapStep, _disposables);
        Viewport3DRotateSnapStep = SettingBinding.Bind(editorConfig.Viewport3DRotateSnapStep, _disposables);
        Viewport3DScaleSnapStep = SettingBinding.Bind(editorConfig.Viewport3DScaleSnapStep, _disposables);

        SelectedGizmoSpace
            .Subscribe(space =>
            {
                ResetGizmoHudSession();
                IsLocalGizmoSpace.Value = space == GizmoSpace.Local;
                GizmoSpaceLabel.Value = space == GizmoSpace.Local ? Strings.Gizmo_SpaceLocal : Strings.Gizmo_SpaceWorld;
                if (IsCameraMode.Value)
                {
                    UpdateAllGizmoSpaces(space);
                    RefreshGizmoHud();
                }
            })
            .DisposeWith(_disposables);

        IsCameraMode
            .CombineLatest(HasSelected3DObject, static (camera, hasSel) => camera && hasSel)
            .Subscribe(show => ShowGizmoTransformHud.Value = show)
            .DisposeWith(_disposables);

        IsCameraMode
            .CombineLatest(IsOrthographicPreview, static (camera, ortho) => camera && ortho)
            .Subscribe(show => ShowViewport3DProjectionBadge.Value = show)
            .DisposeWith(_disposables);

        SelectedGizmoMode
            .Subscribe(_ =>
            {
                ResetGizmoHudSession();
                if (IsCameraMode.Value)
                {
                    RefreshGizmoHud();
                }
            })
            .DisposeWith(_disposables);

        CurrentFrame
            .Subscribe(_ =>
            {
                ResetGizmoHudSession();
                if (IsCameraMode.Value && (_selected3DObjects.Count > 0 || _selected3DLight is not null))
                {
                    RefreshGizmoHud();
                }
            })
            .DisposeWith(_disposables);
    }

    public void SelectGizmoMode(GizmoMode mode)
    {
        if (mode is GizmoMode.Translate or GizmoMode.Rotate or GizmoMode.Scale)
        {
            SelectedGizmoMode.Value = mode;
        }
    }

    public void ToggleGizmoSpace()
    {
        SelectedGizmoSpace.Value = SelectedGizmoSpace.Value == GizmoSpace.World ? GizmoSpace.Local : GizmoSpace.World;
    }

    public void ToggleViewport3DSnap()
    {
        IsViewport3DSnapEnabled.Value = !IsViewport3DSnapEnabled.Value;
    }

    internal static Camera3D? GetActiveCamera3D(Scene3D? scene) =>
        scene?.PreviewCameraOverride.Value ?? scene?.Camera.Value;

    internal static bool IsPreviewCameraOverrideActive(Scene3D? scene) =>
        scene?.PreviewCameraOverride.Value is not null;

    internal void SetActive3DScene(Scene3D? scene)
    {
        if (ReferenceEquals(_active3DScene, scene))
            return;

        if (_active3DScene is not null)
        {
            SetPreviewState(_active3DScene.GizmoTarget, null);
            SetPreviewState(_active3DScene.GizmoTargets, null);
            SetPreviewState(_active3DScene.GizmoLight, null);
            SetPreviewState(_active3DScene.GizmoMode, GizmoMode.None);
            SetPreviewState(_active3DScene.PreviewCameraOverride, null);
        }

        _active3DScene = scene;
        _selected3DObjects.Clear();
        _primarySelected3DObject = null;
        _selected3DLight = null;
        _activeOrthoPreset = null;
        UpdateProjectionState(scene);
        UpdateSelectionState();
    }

    internal void Set3DSelection(Scene3D? scene, IReadOnlyList<Object3D> objects, Object3D? primary = null)
    {
        if (_active3DScene is not null && !ReferenceEquals(_active3DScene, scene))
        {
            SetPreviewState(_active3DScene.GizmoTarget, null);
            SetPreviewState(_active3DScene.GizmoTargets, null);
            SetPreviewState(_active3DScene.GizmoLight, null);
            SetPreviewState(_active3DScene.GizmoMode, GizmoMode.None);
        }

        _active3DScene = scene;
        _selected3DObjects.Clear();
        _selected3DLight = null;
        if (scene is not null)
        {
            SetPreviewState(scene.GizmoLight, null);
        }

        foreach (Object3D obj in objects)
        {
            if (!_selected3DObjects.Contains(obj))
                _selected3DObjects.Add(obj);
        }

        _primarySelected3DObject =
            primary is not null && _selected3DObjects.Contains(primary) ? primary
            : _selected3DObjects.Count > 0 ? _selected3DObjects[^1]
            : null;

        if (scene is not null)
        {
            if (_selected3DObjects.Count > 0 && _primarySelected3DObject is not null)
            {
                SetPreviewState(scene.GizmoTarget, _primarySelected3DObject.Id.Value);
                SetPreviewState(
                    scene.GizmoTargets,
                    _selected3DObjects.Count > 1 ? _selected3DObjects.Select(static o => o.Id.Value).ToArray() : null
                );
                SetPreviewState(scene.GizmoMode, SelectedGizmoMode.Value);
                SetPreviewState(scene.GizmoSpace, SelectedGizmoSpace.Value);
            }
            else
            {
                SetPreviewState(scene.GizmoTarget, null);
                SetPreviewState(scene.GizmoTargets, null);
                SetPreviewState(scene.GizmoMode, GizmoMode.None);
            }
        }

        UpdateProjectionState(scene);
        UpdateSelectionState();
    }

    internal void Set3DLightSelection(Scene3D scene, Light3D light)
    {
        if (_active3DScene is not null && !ReferenceEquals(_active3DScene, scene))
        {
            SetPreviewState(_active3DScene.GizmoTarget, null);
            SetPreviewState(_active3DScene.GizmoTargets, null);
            SetPreviewState(_active3DScene.GizmoLight, null);
            SetPreviewState(_active3DScene.GizmoMode, GizmoMode.None);
        }

        _active3DScene = scene;
        _selected3DObjects.Clear();
        _primarySelected3DObject = null;
        _selected3DLight = light;

        SetPreviewState(scene.GizmoTarget, null);
        SetPreviewState(scene.GizmoTargets, null);
        SetPreviewState(scene.GizmoLight, light.Id.Value);
        SetPreviewState(scene.GizmoMode, ActiveGizmoMode);
        SetPreviewState(scene.GizmoSpace, SelectedGizmoSpace.Value);
        UpdateProjectionState(scene);
        UpdateSelectionState();
    }

    public void Clear3DSelection()
    {
        Set3DSelection(_active3DScene, []);
    }

    // Runs after each history change, not while an edit is made: moving an item takes it out and puts it back in one edit.
    internal void DropDeleted3DSelection()
    {
        if (Scene is null)
            return;

        if (_active3DScene is not null && !IsInProject(_active3DScene))
        {
            SetActive3DScene(null);
            return;
        }

        if (_selected3DLight is not null && !IsInProject(_selected3DLight))
        {
            Clear3DSelection();
            return;
        }

        if (_selected3DObjects.Count == 0)
            return;

        var remaining = new List<Object3D>(_selected3DObjects.Count);
        foreach (Object3D obj in _selected3DObjects)
        {
            if (IsInProject(obj))
                remaining.Add(obj);
        }

        if (remaining.Count != _selected3DObjects.Count)
            Set3DSelection(_active3DScene, remaining, _primarySelected3DObject);
    }

    private static bool IsInProject(IHierarchical item) => item.FindHierarchicalParent<Scene>() is not null;

    private void UpdateSelectionState()
    {
        ResetGizmoHudSession();
        Light3D? light = _selected3DLight;
        int count = _selected3DObjects.Count + (light is not null ? 1 : 0);
        Selected3DObjectCount.Value = count;
        HasSelected3DObject.Value = count > 0;
        if (count == 0)
        {
            Selected3DObjectLabel.Value = "";
        }
        else if (count == 1 && light is not null)
        {
            Selected3DObjectLabel.Value = string.IsNullOrWhiteSpace(light.Name.Value)
                ? light.GetType().Name
                : light.Name.Value;
        }
        else if (count == 1)
        {
            Object3D obj = _selected3DObjects[0];
            Selected3DObjectLabel.Value = string.IsNullOrWhiteSpace(obj.Name.Value)
                ? obj.GetType().Name
                : obj.Name.Value;
        }
        else
        {
            Selected3DObjectLabel.Value = string.Format(Strings.Viewport3D_SelectedObjectsCount, count);
        }

        RefreshGizmoHud();
        _editViewModel.On3DSelectionChanged(this);
    }

    private void UpdateProjectionState(Scene3D? scene)
    {
        bool isOverride = scene?.PreviewCameraOverride.Value is not null;
        bool isOrtho = isOverride || scene?.Camera.Value is OrthographicCamera;
        IsOrthographicPreview.Value = isOverride;
        if (isOverride && _activeOrthoPreset is { } preset)
        {
            Viewport3DProjectionLabel.Value = GetPresetLabel(preset);
        }
        else
        {
            Viewport3DProjectionLabel.Value = isOrtho
                ? Strings.Viewport3D_Orthographic
                : Strings.Viewport3D_Perspective;
        }
    }

    private static string GetPresetLabel(Viewport3DViewPreset preset) =>
        preset switch
        {
            Viewport3DViewPreset.Front => Strings.Viewport3D_ViewFront,
            Viewport3DViewPreset.Back => Strings.Viewport3D_ViewBack,
            Viewport3DViewPreset.Right => Strings.Viewport3D_ViewRight,
            Viewport3DViewPreset.Left => Strings.Viewport3D_ViewLeft,
            Viewport3DViewPreset.Top => Strings.Viewport3D_ViewTop,
            Viewport3DViewPreset.Bottom => Strings.Viewport3D_ViewBottom,
            _ => Strings.Viewport3D_Orthographic,
        };

    internal void RefreshGizmoHud(Vector3? overrideValues = null)
    {
        GizmoMode mode = ActiveGizmoMode;
        Light3D? light = _selected3DLight;
        GizmoHudUnit.Value = light is not null
            ? ""
            : mode switch
            {
                GizmoMode.Rotate => "°",
                GizmoMode.Scale => "×",
                _ => "",
            };
        GizmoHudSteps.Value = mode switch
        {
            GizmoMode.Scale => (0.01f, 0.1f),
            GizmoMode.Rotate when light is not null => (0.01f, 0.1f),
            GizmoMode.Rotate => (1f, 15f),
            _ => (1f, 10f),
        };

        int count = _selected3DObjects.Count + (light is not null ? 1 : 0);
        if (count == 0)
        {
            IsGizmoHudRelative.Value = false;
            GizmoHudX.Value = 0f;
            GizmoHudY.Value = 0f;
            GizmoHudZ.Value = 0f;
            return;
        }

        if (overrideValues is { } live)
        {
            IsGizmoHudRelative.Value = count > 1 && mode is GizmoMode.Rotate or GizmoMode.Scale;
            GizmoHudX.Value = live.X;
            GizmoHudY.Value = live.Y;
            GizmoHudZ.Value = live.Z;
            return;
        }

        var context = new CompositionContext(CurrentFrame.Value);
        if (light is not null)
        {
            IsGizmoHudRelative.Value = false;
            Vector3 value = light switch
            {
                PointLight3D point => point.Position.Evaluate(context),
                SpotLight3D spot => mode == GizmoMode.Rotate
                    ? spot.Direction.Evaluate(context)
                    : spot.Position.Evaluate(context),
                DirectionalLight3D directional => directional.Direction.Evaluate(context),
                _ => Vector3.Zero,
            };
            GizmoHudX.Value = value.X;
            GizmoHudY.Value = value.Y;
            GizmoHudZ.Value = value.Z;
            return;
        }

        if (count == 1)
        {
            IsGizmoHudRelative.Value = false;
            Object3D obj = _selected3DObjects[0];
            Vector3 value = mode switch
            {
                GizmoMode.Rotate => obj.Rotation.Evaluate(context),
                GizmoMode.Scale => obj.Scale.Evaluate(context),
                _ => obj.Position.Evaluate(context),
            };
            GizmoHudX.Value = value.X;
            GizmoHudY.Value = value.Y;
            GizmoHudZ.Value = value.Z;
        }
        else
        {
            if (mode == GizmoMode.Translate)
            {
                IsGizmoHudRelative.Value = false;
                Vector3 pivot = ComputeCurrentPivotFallback(context);
                GizmoHudX.Value = pivot.X;
                GizmoHudY.Value = pivot.Y;
                GizmoHudZ.Value = pivot.Z;
            }
            else if (mode == GizmoMode.Rotate)
            {
                IsGizmoHudRelative.Value = true;
                GizmoHudX.Value = 0f;
                GizmoHudY.Value = 0f;
                GizmoHudZ.Value = 0f;
            }
            else
            {
                IsGizmoHudRelative.Value = true;
                GizmoHudX.Value = 1f;
                GizmoHudY.Value = 1f;
                GizmoHudZ.Value = 1f;
            }
        }
    }

    private Vector3 ComputeCurrentPivotFallback(CompositionContext context)
    {
        if (_active3DScene is not null)
        {
            if (
                TryGetRenderSelectionContext(
                    _active3DScene,
                    _selected3DObjects,
                    context,
                    out RenderSelectionSnapshot snapshot
                )
            )
            {
                return snapshot.Pivot;
            }

            return BuildFallbackSelectionSnapshot(_active3DScene, context).Pivot;
        }

        Vector3 sum = Vector3.Zero;
        foreach (Object3D obj in _selected3DObjects)
            sum += obj.Position.Evaluate(context);
        return _selected3DObjects.Count > 0 ? sum / _selected3DObjects.Count : Vector3.Zero;
    }

    private void ResetGizmoHudSession()
    {
        _gizmoHudSession = null;
        _gizmoHudSessionMutated = false;
    }

    public bool PreviewGizmoHudValues(float x, float y, float z, Func<IHierarchical, bool>? refusesEdit = null)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
            return false;

        if (_active3DScene is not { } scene || Scene is null)
            return false;

        GizmoMode mode = ActiveGizmoMode;
        GizmoSpace space = SelectedGizmoSpace.Value;
        var input = new Vector3(x, y, z);
        if (_selected3DLight is { } light)
        {
            if (
                refusesEdit?.Invoke(scene) == true
                || refusesEdit?.Invoke(light) == true
                || !IsScene3DEditable(scene)
                || !IsEditable(light)
            )
            {
                return false;
            }

            if (
                _gizmoHudSession is null
                || !ReferenceEquals(_gizmoHudSession.Scene, scene)
                || _gizmoHudSession.Mode != mode
                || _gizmoHudSession.Space != space
                || !_gizmoHudSession.IsSingleObject
            )
            {
                _gizmoHudSession = new GizmoHudEditSession(scene, mode, space, null, [], IsSingleObject: true);
                _gizmoHudSessionMutated = false;
            }

            IExpressionProperty<Vector3>? property = light switch
            {
                PointLight3D point => point.Position,
                SpotLight3D spot => mode == GizmoMode.Rotate ? spot.Direction : spot.Position,
                DirectionalLight3D directional => directional.Direction,
                _ => null,
            };
            if (property is null)
                return false;
            if (
                PropertyLinks.FindEdited(property) is not IProperty<Vector3> editedProperty
                || RefusesFollowedEdit(editedProperty, refusesEdit)
            )
            {
                return false;
            }

            if (mode == GizmoMode.Rotate && input.LengthSquared() < 1e-12f)
            {
                RefreshGizmoHud();
                return false;
            }

            var lightContext = new CompositionContext(CurrentFrame.Value);
            Vector3 current = property.Evaluate(lightContext);
            Vector3 delta = input - current;
            if (delta.LengthSquared() < 1e-10f)
                return false;

            bool applied = ApplyVector3Delta(property, delta, current);
            if (applied)
                _gizmoHudSessionMutated = true;
            return applied;
        }

        if (_selected3DObjects.Count == 0)
            return false;

        if (refusesEdit?.Invoke(scene) == true || !IsScene3DEditable(scene))
            return false;

        var context = new CompositionContext(CurrentFrame.Value);
        if (_selected3DObjects.Count == 1)
        {
            Object3D obj = _selected3DObjects[0];
            if (
                _gizmoHudSession is null
                || !ReferenceEquals(_gizmoHudSession.Scene, scene)
                || _gizmoHudSession.Mode != mode
                || _gizmoHudSession.Space != space
                || !_gizmoHudSession.IsSingleObject
            )
            {
                _gizmoHudSession = new GizmoHudEditSession(scene, mode, space, null, [], IsSingleObject: true);
                _gizmoHudSessionMutated = false;
            }

            IExpressionProperty<Vector3> prop = mode switch
            {
                GizmoMode.Rotate => obj.Rotation,
                GizmoMode.Scale => obj.Scale,
                _ => obj.Position,
            };
            if (
                PropertyLinks.FindEdited(prop) is not IProperty<Vector3> editedProp
                || RefusesFollowedEdit(editedProp, refusesEdit)
            )
            {
                return false;
            }

            if (mode == GizmoMode.Scale)
            {
                input = new Vector3(
                    MathF.Max(Viewport3DTransformMath.MinScaleComponent, input.X),
                    MathF.Max(Viewport3DTransformMath.MinScaleComponent, input.Y),
                    MathF.Max(Viewport3DTransformMath.MinScaleComponent, input.Z)
                );
            }

            Vector3 current = prop.Evaluate(context);
            Vector3 delta = input - current;
            if (delta.LengthSquared() < 1e-10f)
                return false;

            bool applied = ApplyVector3Delta(prop, delta, current);
            if (applied)
                _gizmoHudSessionMutated = true;
            return applied;
        }

        // Multi-select batch transform around shared pivot, evaluated cumulatively from the session start snapshot.
        if (
            _gizmoHudSession is null
            || !ReferenceEquals(_gizmoHudSession.Scene, scene)
            || _gizmoHudSession.Mode != mode
            || _gizmoHudSession.Space != space
            || _gizmoHudSession.IsSingleObject
            || _gizmoHudSession.MultiSnapshot is null
        )
        {
            if (!TryGetRenderSelectionContext(scene, _selected3DObjects, context, out RenderSelectionSnapshot snapshot))
            {
                snapshot = BuildFallbackSelectionSnapshot(scene, context);
            }

            if (snapshot.Items.Count == 0)
                return false;

            var starts = new List<(
                SelectionTransformItem Item,
                Vector3 StartPos,
                Vector3 StartRot,
                Vector3 StartScale
            )>(snapshot.Items.Count);
            foreach (SelectionTransformItem item in snapshot.Items)
            {
                starts.Add(
                    (
                        item,
                        item.Object.Position.Evaluate(context),
                        item.Object.Rotation.Evaluate(context),
                        item.Object.Scale.Evaluate(context)
                    )
                );
            }

            _gizmoHudSession = new GizmoHudEditSession(scene, mode, space, snapshot, starts, IsSingleObject: false);
            _gizmoHudSessionMutated = false;
        }

        RenderSelectionSnapshot sessionSnapshot = _gizmoHudSession.MultiSnapshot!;
        var written = new HashSet<IProperty>(ReferenceEqualityComparer.Instance);
        bool changed = false;
        if (mode == GizmoMode.Translate)
        {
            Vector3 worldDelta = input - sessionSnapshot.Pivot;
            foreach ((SelectionTransformItem item, Vector3 startPos, _, _) in _gizmoHudSession.Targets)
            {
                Vector3 desiredPos = startPos + Vector3.TransformNormal(worldDelta, item.InvParentWorldMatrix);
                Vector3 currentPos = item.Object.Position.Evaluate(context);
                Vector3 posDelta = desiredPos - currentPos;
                if (ApplyEditedVector3Delta(item.Object.Position, posDelta, currentPos, written, refusesEdit))
                    changed = true;
            }
        }
        else if (mode == GizmoMode.Rotate)
        {
            Quaternion deltaLocal = Viewport3DTransformMath.EulerDegreesToQuaternion(input);
            Quaternion worldDelta =
                space == GizmoSpace.Local
                    ? Quaternion.Normalize(
                        Quaternion.Concatenate(
                            Quaternion.Concatenate(Quaternion.Inverse(sessionSnapshot.GizmoOrientation), deltaLocal),
                            sessionSnapshot.GizmoOrientation
                        )
                    )
                    : deltaLocal;

            foreach ((SelectionTransformItem item, Vector3 startPos, Vector3 startRot, _) in _gizmoHudSession.Targets)
            {
                Vector3 currentRot = item.Object.Rotation.Evaluate(context);
                (Vector3 desiredPos, Vector3 desiredRot) = Viewport3DTransformMath.ApplyWorldRotationAroundPivot(
                    startPos,
                    currentRot,
                    item.WorldPosition,
                    item.WorldOrientation,
                    item.InvParentWorldMatrix,
                    item.InvParentWorldRotation,
                    sessionSnapshot.Pivot,
                    worldDelta
                );

                Vector3 currentPos = item.Object.Position.Evaluate(context);
                Vector3 posDelta = desiredPos - currentPos;
                if (ApplyEditedVector3Delta(item.Object.Position, posDelta, currentPos, written, refusesEdit))
                    changed = true;

                Vector3 rotDelta = desiredRot - currentRot;
                if (ApplyEditedVector3Delta(item.Object.Rotation, rotDelta, currentRot, written, refusesEdit))
                    changed = true;
            }
        }
        else if (mode == GizmoMode.Scale)
        {
            Vector3 multiplier = new(
                MathF.Max(Viewport3DTransformMath.MinScaleComponent, input.X),
                MathF.Max(Viewport3DTransformMath.MinScaleComponent, input.Y),
                MathF.Max(Viewport3DTransformMath.MinScaleComponent, input.Z)
            );

            foreach ((SelectionTransformItem item, Vector3 startPos, _, Vector3 startScale) in _gizmoHudSession.Targets)
            {
                (Vector3 desiredPos, Vector3 desiredScale) = Viewport3DTransformMath.ApplyScaleAroundPivot(
                    startPos,
                    startScale,
                    item.WorldPosition,
                    item.InvParentWorldMatrix,
                    sessionSnapshot.Pivot,
                    sessionSnapshot.GizmoOrientation,
                    multiplier,
                    scalePivotOffset: true
                );

                Vector3 currentPos = item.Object.Position.Evaluate(context);
                Vector3 posDelta = desiredPos - currentPos;
                if (ApplyEditedVector3Delta(item.Object.Position, posDelta, currentPos, written, refusesEdit))
                    changed = true;

                Vector3 currentScale = item.Object.Scale.Evaluate(context);
                Vector3 scaleDelta = desiredScale - currentScale;
                if (ApplyEditedVector3Delta(item.Object.Scale, scaleDelta, currentScale, written, refusesEdit))
                    changed = true;
            }
        }

        if (changed)
            _gizmoHudSessionMutated = true;

        return changed;
    }

    public bool ConfirmGizmoHudValues(float x, float y, float z, Func<IHierarchical, bool>? refusesEdit = null)
    {
        PreviewGizmoHudValues(x, y, z, refusesEdit);
        bool committed = _gizmoHudSessionMutated;
        ResetGizmoHudSession();
        if (committed)
        {
            EditViewModel.HistoryManager.Commit(CommandNames.TransformElement);
        }

        RefreshGizmoHud();
        return committed;
    }

    public bool ApplyGizmoHudValues(float x, float y, float z, Func<IHierarchical, bool>? refusesEdit = null) =>
        ConfirmGizmoHudValues(x, y, z, refusesEdit);

    public bool FrameSelected3D(Func<Scene3D, bool>? refusesEdit = null)
    {
        Scene3D? scene = ResolveActiveScene3D();
        if (scene is null)
            return false;

        bool isOverride = IsPreviewCameraOverrideActive(scene);
        Camera3D? camera = GetActiveCamera3D(scene);
        if (camera is null)
            return false;

        if (!isOverride && (refusesEdit?.Invoke(scene) == true || !IsScene3DEditable(scene)))
            return false;

        var context = new CompositionContext(CurrentFrame.Value);
        float renderWidth = MathF.Max(scene.RenderWidth.Evaluate(context), 1f);
        float renderHeight = MathF.Max(scene.RenderHeight.Evaluate(context), 1f);
        float aspect = renderWidth / renderHeight;

        BoundingBox bounds;
        if (!TryComputeSelectionWorldBounds(scene, context, out bounds))
        {
            Vector3 fallbackCenter = _selected3DObjects.Count > 0 ? ComputeCurrentPivotFallback(context) : Vector3.Zero;
            bounds = new BoundingBox(fallbackCenter - new Vector3(100f), fallbackCenter + new Vector3(100f));
        }

        Vector3 currentPos = camera.Position.Evaluate(context);
        Vector3 currentTarget = camera.Target.Evaluate(context);
        Vector3 currentUp = camera.Up.Evaluate(context);
        Vector3 forward = currentTarget - currentPos;
        if (forward.LengthSquared() < 1e-6f)
            forward = Vector3.UnitZ;

        if (camera is PerspectiveCamera perspective)
        {
            float fov = perspective.FieldOfView.Evaluate(context);
            float near = perspective.NearPlane.Evaluate(context);
            float far = perspective.FarPlane.Evaluate(context);
            (Vector3 newPos, Vector3 newTarget) = Viewport3DTransformMath.ComputeFramedPerspectiveCamera(
                bounds,
                forward,
                fov,
                aspect,
                near,
                far
            );

            if (isOverride)
            {
                perspective.Position.Value = newPos;
                perspective.Target.Value = newTarget;
                InvalidateElementFrames(scene.PreviewCameraOverride);
                return true;
            }

            bool written = ApplyVector3Delta(perspective.Position, newPos - currentPos, currentPos);
            written |= ApplyVector3Delta(perspective.Target, newTarget - currentTarget, currentTarget);
            if (written)
                EditViewModel.HistoryManager.Commit(CommandNames.TransformElement);
            return written;
        }
        else if (camera is OrthographicCamera ortho)
        {
            float near = ortho.NearPlane.Evaluate(context);
            float far = ortho.FarPlane.Evaluate(context);
            float currentWidth = ortho.Width.Evaluate(context);
            (Vector3 newPos, Vector3 newTarget, float newWidth) =
                Viewport3DTransformMath.ComputeFramedOrthographicCamera(
                    bounds,
                    forward,
                    currentUp,
                    aspect,
                    near,
                    farPlane: far
                );

            float radius = Vector3.Distance(bounds.Min, bounds.Max) * 0.5f;
            if (!float.IsFinite(radius) || radius < 1e-3f)
                radius = Viewport3DTransformMath.DefaultEmptyBoundsRadius;
            float requiredFar = Vector3.Distance(newPos, newTarget) + radius * 1.2f;
            float newFar = MathF.Max(far, requiredFar);

            if (isOverride)
            {
                ortho.Position.Value = newPos;
                ortho.Target.Value = newTarget;
                ortho.Width.Value = newWidth;
                if (newFar > far)
                    ortho.FarPlane.Value = newFar;
                InvalidateElementFrames(scene.PreviewCameraOverride);
                return true;
            }

            bool written = ApplyVector3Delta(ortho.Position, newPos - currentPos, currentPos);
            written |= ApplyVector3Delta(ortho.Target, newTarget - currentTarget, currentTarget);
            written |= ApplyScalarDelta(ortho.Width, newWidth - currentWidth, currentWidth);
            if (newFar > far)
                written |= ApplyScalarDelta(ortho.FarPlane, newFar - far, far);
            if (written)
                EditViewModel.HistoryManager.Commit(CommandNames.TransformElement);
            return written;
        }
        else
        {
            return false;
        }
    }

    public bool ToggleOrthographicPreview()
    {
        Scene3D? scene = ResolveActiveScene3D();
        if (scene is null)
            return false;

        _active3DScene = scene;
        if (scene.PreviewCameraOverride.Value is not null)
        {
            SetPreviewState(scene.PreviewCameraOverride, null);
            _activeOrthoPreset = null;
            UpdateProjectionState(scene);
            return true;
        }

        Camera3D? baseCamera = scene.Camera.Value;
        if (baseCamera is null)
            return false;

        var context = new CompositionContext(CurrentFrame.Value);
        Vector3 pos = baseCamera.Position.Evaluate(context);
        Vector3 target = baseCamera.Target.Evaluate(context);
        Vector3 up = baseCamera.Up.Evaluate(context);
        float near = baseCamera.NearPlane.Evaluate(context);
        float far = baseCamera.FarPlane.Evaluate(context);
        float renderWidth = MathF.Max(scene.RenderWidth.Evaluate(context), 1f);
        float renderHeight = MathF.Max(scene.RenderHeight.Evaluate(context), 1f);
        float aspect = renderWidth / renderHeight;

        float orthoWidth = baseCamera switch
        {
            PerspectiveCamera perspective => Viewport3DTransformMath.ComputeEquivalentOrthoWidth(
                pos,
                target,
                perspective.FieldOfView.Evaluate(context),
                aspect,
                renderWidth
            ),
            OrthographicCamera ortho => ortho.Width.Evaluate(context),
            _ => renderWidth,
        };

        var previewOrtho = new OrthographicCamera();
        previewOrtho.Position.Value = pos;
        previewOrtho.Target.Value = target;
        previewOrtho.Up.Value = up;
        previewOrtho.NearPlane.Value = near;
        previewOrtho.FarPlane.Value = far;
        previewOrtho.Width.Value = orthoWidth;

        _activeOrthoPreset = null;
        SetPreviewState(scene.PreviewCameraOverride, previewOrtho);
        UpdateProjectionState(scene);
        return true;
    }

    public bool SetOrthographicViewPreset(Viewport3DViewPreset preset)
    {
        Scene3D? scene = ResolveActiveScene3D();
        if (scene is null)
            return false;

        _active3DScene = scene;
        Camera3D? baseCamera = GetActiveCamera3D(scene);
        if (baseCamera is null)
            return false;

        var context = new CompositionContext(CurrentFrame.Value);
        float renderWidth = MathF.Max(scene.RenderWidth.Evaluate(context), 1f);
        float renderHeight = MathF.Max(scene.RenderHeight.Evaluate(context), 1f);
        float aspect = renderWidth / renderHeight;
        float near = baseCamera.NearPlane.Evaluate(context);
        float far = baseCamera.FarPlane.Evaluate(context);

        (Vector3 forward, Vector3 up) = preset switch
        {
            Viewport3DViewPreset.Front => (Vector3.UnitZ, -Vector3.UnitY),
            Viewport3DViewPreset.Back => (-Vector3.UnitZ, -Vector3.UnitY),
            Viewport3DViewPreset.Right => (-Vector3.UnitX, -Vector3.UnitY),
            Viewport3DViewPreset.Left => (Vector3.UnitX, -Vector3.UnitY),
            Viewport3DViewPreset.Top => (Vector3.UnitY, Vector3.UnitZ),
            Viewport3DViewPreset.Bottom => (-Vector3.UnitY, -Vector3.UnitZ),
            _ => (Vector3.UnitZ, -Vector3.UnitY),
        };

        Vector3 newPos;
        Vector3 newTarget;
        float newWidth;
        if (TryComputeSelectionWorldBounds(scene, context, out BoundingBox bounds))
        {
            (newPos, newTarget, newWidth) = Viewport3DTransformMath.ComputeFramedOrthographicCamera(
                bounds,
                forward,
                up,
                aspect,
                near
            );
        }
        else
        {
            newTarget = baseCamera.Target.Evaluate(context);
            float dist = MathF.Max(
                Vector3.Distance(baseCamera.Position.Evaluate(context), newTarget),
                Camera3D.DefaultDistance
            );
            newPos = newTarget - forward * dist;
            newWidth = baseCamera switch
            {
                OrthographicCamera ortho => ortho.Width.Evaluate(context),
                PerspectiveCamera perspective => Viewport3DTransformMath.ComputeEquivalentOrthoWidth(
                    baseCamera.Position.Evaluate(context),
                    newTarget,
                    perspective.FieldOfView.Evaluate(context),
                    aspect,
                    renderWidth
                ),
                _ => renderWidth,
            };
        }

        OrthographicCamera previewOrtho =
            scene.PreviewCameraOverride.Value as OrthographicCamera ?? new OrthographicCamera();
        previewOrtho.Position.Value = newPos;
        previewOrtho.Target.Value = newTarget;
        previewOrtho.Up.Value = up;
        previewOrtho.NearPlane.Value = near;
        previewOrtho.FarPlane.Value = MathF.Max(far, Vector3.Distance(newPos, newTarget) * 4f);
        previewOrtho.Width.Value = newWidth;

        _activeOrthoPreset = preset;
        if (!ReferenceEquals(scene.PreviewCameraOverride.Value, previewOrtho))
            scene.PreviewCameraOverride.Value = previewOrtho;
        // The preset can have written the camera the scene already holds, which leaves the property as it was.
        InvalidateElementFrames(scene.PreviewCameraOverride);
        UpdateProjectionState(scene);
        return true;
    }

    internal Scene3D? ResolveActiveScene3D()
    {
        if (Scene is null)
            return null;

        if (_active3DScene is not null && SceneContains(_active3DScene))
            return _active3DScene;

        if (_editViewModel.GetRequiredService<IEditorSelection>().SelectedObject.Value is Element selectedElement)
        {
            Scene3D? onSelected = selectedElement.Objects.OfType<Scene3D>().FirstOrDefault();
            if (onSelected is not null)
                return onSelected;
        }

        MediaTime now = CurrentFrame.Value;
        foreach (Element element in Scene.Children)
        {
            if (
                !element.IsEnabled.Value
                || now < element.Start.Value
                || now >= element.Start.Value + element.Length.Value
            )
                continue;

            Scene3D? candidate = element.Objects.OfType<Scene3D>().FirstOrDefault(static s => s.IsEnabled.Value);
            if (candidate is not null)
                return candidate;
        }

        return Scene.Children.SelectMany(static e => e.Objects).OfType<Scene3D>().FirstOrDefault();
    }

    private bool SceneContains(Scene3D target)
    {
        if (Scene is null)
            return false;

        foreach (Element element in Scene.Children)
        {
            foreach (EngineObject obj in element.Objects)
            {
                if (ReferenceEquals(obj, target))
                    return true;
            }
        }

        return false;
    }

    private static bool IsScene3DEditable(Scene3D scene) => IsEditable(scene);

    private static bool IsEditable(IHierarchical target)
    {
        Element? element = target as Element ?? target.FindHierarchicalParent<Element>();
        return element is null || ElementEditability.IsEditable(element);
    }

    private static LightMarkerShape? GetLightShape(Light3D light) =>
        light switch
        {
            PointLight3D => LightMarkerShape.Point,
            SpotLight3D => LightMarkerShape.Spot,
            DirectionalLight3D => LightMarkerShape.Directional,
            _ => null,
        };

    private void UpdateAllGizmoSpaces(GizmoSpace space)
    {
        if (Scene == null)
            return;

        foreach (
            Scene3D scene3D in Scene
                .Children.SelectMany(static e => e.Objects)
                .OfType<Scene3D>()
                .Where(static s => s.GizmoTarget.Value.HasValue || s.GizmoLight.Value.HasValue)
        )
        {
            SetPreviewState(scene3D.GizmoSpace, space);
        }
    }

    private void ClearAllCamera3DEditorState()
    {
        _active3DScene = null;
        _selected3DObjects.Clear();
        _primarySelected3DObject = null;
        _selected3DLight = null;
        _activeOrthoPreset = null;
        IsOrthographicPreview.Value = false;
        Viewport3DProjectionLabel.Value = Strings.Viewport3D_Perspective;
        UpdateSelectionState();
    }

    private bool RefusesFollowedEdit(IProperty property, Func<IHierarchical, bool>? refusesEdit)
    {
        if (property.GetOwnerObject() is not IHierarchical owner || IsEditable(owner))
            return false;
        refusesEdit?.Invoke(owner);
        return true;
    }

    private bool ApplyEditedVector3Delta(
        IProperty<Vector3> property,
        Vector3 delta,
        Vector3 currentValue,
        HashSet<IProperty> written,
        Func<IHierarchical, bool>? refusesEdit
    )
    {
        if (PropertyLinks.FindEdited(property) is not IProperty<Vector3> edited)
            return false;
        // The first item claims the followed property even when it has nothing left to change, as on a confirm that
        // repeats the preview, so a later item cannot write its own value there.
        if (!written.Add(edited))
            return false;
        if (delta.LengthSquared() <= 1e-10f)
            return false;
        if (RefusesFollowedEdit(edited, refusesEdit))
            return false;
        return ApplyVector3Delta(property, delta, currentValue);
    }

    // For what the history does not drop frames for: an element that follows through a link, or an uncommitted write.
    internal void InvalidateElementFrames(IProperty property)
    {
        if (
            (property.GetOwnerObject() as IHierarchical)?.FindHierarchicalParent<Element>(includeSelf: true) is
            { } element
        )
            ((IFrameCacheInvalidator)EditViewModel).Invalidate(element.Range);
    }

    // The preview camera, the gizmo and the light markers are drawn into the frame but never recorded, so nothing else
    // drops the cached frames that show them.
    internal void SetPreviewState<T>(IProperty<T> property, T value)
    {
        if (EqualityComparer<T>.Default.Equals(property.Value, value))
            return;

        property.Value = value;
        InvalidateElementFrames(property);
    }

    private bool ApplyVector3Delta(IProperty<Vector3> property, Vector3 delta, Vector3 currentValue)
    {
        if (Scene is null)
            return false;
        if (PropertyLinks.FindEdited(property) is not IProperty<Vector3> edited)
            return false;
        if (edited.GetOwnerObject() is IHierarchical owner && !IsEditable(owner))
            return false;
        WriteVector3Delta(edited, delta, currentValue);
        // A preview is not recorded, so nothing else drops the frames of what it wrote, or of what follows it.
        InvalidateElementFrames(edited);
        if (!ReferenceEquals(edited, property))
            InvalidateElementFrames(property);
        return true;
    }

    private void WriteVector3Delta(IProperty<Vector3> edited, Vector3 delta, Vector3 currentValue)
    {
        Rational rate = Scene!.GetFrameRate();
        MediaTime globalKeyTime = CurrentFrame.Value;

        if (edited.GetPropertyAnimation() is IComponentAnimation<Vector3> components)
        {
            components.TransformValues(value => value + delta, globalKeyTime);
            return;
        }

        if (edited.GetKeyFrameAnimation() is KeyFrameAnimation<Vector3> animation)
        {
            MediaTime keyTime = animation.ToLocal(globalKeyTime).RoundToFrame(rate, MidpointRounding.AwayFromZero);
            if (animation.KeyFrames.FindKeyFrameOnFrame(keyTime, rate) is KeyFrame<Vector3> atFrame)
            {
                atFrame.Value.Value += delta;
                return;
            }

            (IKeyFrame? prev, IKeyFrame? next) = animation.KeyFrames.GetPreviousAndNextKeyFrame(keyTime);
            if (prev is KeyFrame<Vector3> prevKf || next is KeyFrame<Vector3> nextKf)
            {
                if (prev is KeyFrame<Vector3> p)
                    p.Value.Value += delta;
                if (next is KeyFrame<Vector3> n)
                    n.Value.Value += delta;
                return;
            }
        }

        edited.Value = currentValue + delta;
    }

    private bool ApplyScalarDelta(IProperty<float> property, float delta, float currentValue)
    {
        if (Scene is null)
            return false;
        if (PropertyLinks.FindEdited(property) is not IProperty<float> edited)
            return false;
        if (edited.GetOwnerObject() is IHierarchical owner && !IsEditable(owner))
            return false;
        WriteScalarDelta(edited, delta, currentValue);
        // A preview is not recorded, so nothing else drops the frames of what it wrote, or of what follows it.
        InvalidateElementFrames(edited);
        if (!ReferenceEquals(edited, property))
            InvalidateElementFrames(property);
        return true;
    }

    private void WriteScalarDelta(IProperty<float> edited, float delta, float currentValue)
    {
        Rational rate = Scene!.GetFrameRate();
        MediaTime globalKeyTime = CurrentFrame.Value;

        if (edited.GetKeyFrameAnimation() is KeyFrameAnimation<float> animation)
        {
            MediaTime keyTime = animation.ToLocal(globalKeyTime).RoundToFrame(rate, MidpointRounding.AwayFromZero);
            if (animation.KeyFrames.FindKeyFrameOnFrame(keyTime, rate) is KeyFrame<float> atFrame)
            {
                atFrame.Value.Value += delta;
                return;
            }

            (IKeyFrame? prev, IKeyFrame? next) = animation.KeyFrames.GetPreviousAndNextKeyFrame(keyTime);
            if (prev is KeyFrame<float> || next is KeyFrame<float>)
            {
                if (prev is KeyFrame<float> p)
                    p.Value.Value += delta;
                if (next is KeyFrame<float> n)
                    n.Value.Value += delta;
                return;
            }
        }

        edited.Value = currentValue + delta;
    }

    private sealed record SelectionTransformItem(
        Object3D Object,
        Vector3 WorldPosition,
        Quaternion WorldOrientation,
        Matrix4x4 InvParentWorldMatrix,
        Quaternion InvParentWorldRotation
    );

    private sealed record RenderSelectionSnapshot(
        Vector3 Pivot,
        Quaternion GizmoOrientation,
        List<SelectionTransformItem> Items
    );

    private sealed record GizmoHudEditSession(
        Scene3D Scene,
        GizmoMode Mode,
        GizmoSpace Space,
        RenderSelectionSnapshot? MultiSnapshot,
        List<(SelectionTransformItem Item, Vector3 StartPos, Vector3 StartRot, Vector3 StartScale)> Targets,
        bool IsSingleObject
    );

    private RenderSelectionSnapshot BuildFallbackSelectionSnapshot(Scene3D scene, CompositionContext context)
    {
        var selectedSet = new HashSet<Object3D>(_selected3DObjects, ReferenceEqualityComparer.Instance);
        var items = new List<SelectionTransformItem>(_selected3DObjects.Count);
        Vector3 sum = Vector3.Zero;
        Quaternion primaryOrientation = Quaternion.Identity;
        bool foundPrimary = false;

        void Visit(IList<Object3D> objects, Matrix4x4 parentWorld, bool ancestorSelected)
        {
            foreach (Object3D obj in objects)
            {
                Vector3 localPos = obj.Position.Evaluate(context);
                Vector3 localRotDeg = obj.Rotation.Evaluate(context);
                Vector3 localScale = obj.Scale.Evaluate(context);
                Quaternion localRot = Viewport3DTransformMath.EulerDegreesToQuaternion(localRotDeg);
                Matrix4x4 localMat =
                    Matrix4x4.CreateScale(localScale)
                    * Matrix4x4.CreateFromYawPitchRoll(
                        MathUtilities.Deg2Rad(localRotDeg.Y),
                        MathUtilities.Deg2Rad(localRotDeg.X),
                        MathUtilities.Deg2Rad(localRotDeg.Z)
                    )
                    * Matrix4x4.CreateTranslation(localPos);
                Matrix4x4 worldMat = localMat * parentWorld;
                Quaternion parentRot = Renderer3D.GetRotation(parentWorld);
                Quaternion worldRot = Quaternion.Normalize(Quaternion.Concatenate(localRot, parentRot));
                Vector3 worldPos = Vector3.Transform(localPos, parentWorld);

                bool isSelected = selectedSet.Contains(obj);
                if (ReferenceEquals(obj, _primarySelected3DObject))
                {
                    primaryOrientation = worldRot;
                    foundPrimary = true;
                }

                if (isSelected && !ancestorSelected)
                {
                    if (!Matrix4x4.Invert(parentWorld, out Matrix4x4 invParentMat))
                        invParentMat = Matrix4x4.Identity;
                    Quaternion invParentRot = Quaternion.Inverse(parentRot);
                    items.Add(new SelectionTransformItem(obj, worldPos, worldRot, invParentMat, invParentRot));
                    sum += worldPos;
                }

                if (obj is Group3D group && group.Children.Count > 0)
                {
                    Visit(group.Children, worldMat, ancestorSelected || isSelected);
                }
            }
        }

        Visit(scene.Objects, Matrix4x4.Identity, ancestorSelected: false);

        if (items.Count == 1)
            primaryOrientation = items[0].WorldOrientation;
        else if (!foundPrimary && items.Count > 0)
            primaryOrientation = items[^1].WorldOrientation;

        Vector3 pivot = items.Count > 0 ? sum / items.Count : Vector3.Zero;
        return new RenderSelectionSnapshot(pivot, primaryOrientation, items);
    }

    private bool TryGetRenderSelectionContext(
        Scene3D scene,
        IReadOnlyList<Object3D> selectedObjects,
        CompositionContext context,
        out RenderSelectionSnapshot snapshot
    )
    {
        snapshot = default!;
        var livePositions = new Dictionary<Object3D, Vector3>(
            selectedObjects.Count,
            ReferenceEqualityComparer.Instance
        );
        foreach (Object3D obj in selectedObjects)
        {
            livePositions[obj] = obj.Position.Evaluate(context);
        }

        try
        {
            RenderSelectionSnapshot? result = RenderThread.Dispatcher.Invoke(
                () =>
                {
                    Scene3D.Resource? sceneResource = FindScene3DResourceOnRenderThread(scene);
                    if (sceneResource is null)
                        return null;

                    var matched = new List<Object3D.Resource>(selectedObjects.Count);
                    foreach (Object3D obj in selectedObjects)
                    {
                        if (FindObjectResourceById(sceneResource.Objects, obj.Id.Value) is { } res)
                            matched.Add(res);
                    }

                    if (matched.Count == 0)
                        return null;

                    List<Object3D.Resource> topmost = Renderer3D.FilterTopmostSelected(sceneResource.Objects, matched);
                    if (topmost.Count == 0)
                        topmost = matched;

                    Object3D.Resource primaryRes =
                        topmost.Count == 1
                            ? topmost[0]
                            : (
                                _primarySelected3DObject is not null
                                    ? FindObjectResourceById(sceneResource.Objects, _primarySelected3DObject.Id.Value)
                                    : null
                            ) ?? topmost[^1];
                    Quaternion gizmoOrientation = Renderer3D.GetWorldOrientation(sceneResource.Objects, primaryRes);

                    var items = new List<SelectionTransformItem>(topmost.Count);
                    Vector3 pivotSum = Vector3.Zero;
                    foreach (Object3D.Resource res in topmost)
                    {
                        if (res.GetOriginal() is not Object3D original)
                            continue;

                        Vector3 worldPos = Renderer3D.GetWorldPosition(sceneResource.Objects, res);
                        Quaternion worldRot = Renderer3D.GetWorldOrientation(sceneResource.Objects, res);
                        Matrix4x4 parentMat = Renderer3D.GetParentWorldMatrix(sceneResource.Objects, res);
                        if (livePositions.TryGetValue(original, out Vector3 livePos))
                        {
                            worldPos += Vector3.TransformNormal(livePos - res.Position, parentMat);
                        }

                        if (!Matrix4x4.Invert(parentMat, out Matrix4x4 invParentMat))
                            invParentMat = Matrix4x4.Identity;
                        Quaternion parentRot = Renderer3D.GetRotation(parentMat);
                        Quaternion invParentRot = Quaternion.Inverse(parentRot);
                        items.Add(new SelectionTransformItem(original, worldPos, worldRot, invParentMat, invParentRot));
                        pivotSum += worldPos;
                    }

                    Vector3 pivot =
                        items.Count > 0
                            ? pivotSum / items.Count
                            : Renderer3D.ComputeSelectionPivot(sceneResource.Objects, topmost);

                    return new RenderSelectionSnapshot(pivot, gizmoOrientation, items);
                },
                PlayerView.RenderThreadWait
            );

            if (result is not null)
            {
                snapshot = result;
                return true;
            }
        }
        catch (TimeoutException) { }

        return false;
    }

    private bool TryComputeSelectionWorldBounds(Scene3D scene, CompositionContext context, out BoundingBox bounds)
    {
        Vector3? lightPosition = _selected3DLight switch
        {
            PointLight3D point => point.Position.Evaluate(context),
            SpotLight3D spot => spot.Position.Evaluate(context),
            _ => null,
        };
        if (lightPosition is { } position)
        {
            bounds = new BoundingBox(position - new Vector3(100f), position + new Vector3(100f));
            return true;
        }

        // A directional light has no place of its own, so no selected objects means the whole scene is framed.
        return TryComputeTargetWorldBounds(scene, _selected3DObjects, out bounds);
    }

    private bool TryComputeTargetWorldBounds(
        Scene3D scene,
        IReadOnlyList<Object3D> selectedObjects,
        out BoundingBox bounds
    )
    {
        bounds = default;
        try
        {
            BoundingBox? computed = RenderThread.Dispatcher.Invoke(
                () =>
                {
                    Scene3D.Resource? sceneResource = FindScene3DResourceOnRenderThread(scene);
                    if (sceneResource is null)
                        return (BoundingBox?)null;

                    List<Object3D.Resource>? targetResources = null;
                    if (selectedObjects.Count > 0)
                    {
                        targetResources = new List<Object3D.Resource>(selectedObjects.Count);
                        foreach (Object3D obj in selectedObjects)
                        {
                            if (FindObjectResourceById(sceneResource.Objects, obj.Id.Value) is { } res)
                                targetResources.Add(res);
                        }
                    }

                    return Renderer3D.TryComputeWorldBounds(sceneResource.Objects, targetResources, out BoundingBox box)
                        ? box
                        : (BoundingBox?)null;
                },
                PlayerView.RenderThreadWait
            );

            if (computed is { } result)
            {
                bounds = result;
                return true;
            }
        }
        catch (TimeoutException) { }

        return false;
    }

    private Scene3D.Resource? FindScene3DResourceOnRenderThread(Scene3D scene)
    {
        SceneRenderer renderer = EditViewModel.Renderer.Value;
        RenderNode? node = renderer.FindRenderNode(scene);
        return node is null ? null : FindScene3DRenderNode(node)?.Scene?.Resource;

        static Scene3DRenderNode? FindScene3DRenderNode(RenderNode rn)
        {
            if (rn is Scene3DRenderNode sceneNode)
                return sceneNode;
            if (rn is ContainerRenderNode container)
            {
                foreach (RenderNode child in container.Children)
                {
                    if (FindScene3DRenderNode(child) is { } found)
                        return found;
                }
            }

            return null;
        }
    }

    internal static Object3D.Resource? FindObjectResourceById(IReadOnlyList<Object3D.Resource> objects, Guid id)
    {
        foreach (Object3D.Resource item in objects)
        {
            if (!item.IsEnabled)
                continue;

            if (item.GetOriginal()?.Id.Value == id)
                return item;

            if (FindObjectResourceById(item.GetChildResources(), id) is { } child)
                return child;
        }

        return null;
    }
}
