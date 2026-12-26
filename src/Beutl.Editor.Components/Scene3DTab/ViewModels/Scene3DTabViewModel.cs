using System.Collections;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Reactive;
using System.Reactive.Linq;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Composition;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.Scene3DTab.ViewModels;

internal sealed class Scene3DTabViewModel : IToolContext
{
    private readonly IEditorContext _editor;
    private readonly Scene _scene;
    private readonly IScene3DTabHost _host;
    private readonly IEditorClock? _clock;
    private readonly HistoryManager? _history;
    private readonly IEditorSelection? _selection;
    private readonly IElementObjectService? _objectService;
    private readonly IElementStructureService? _structureService;
    private readonly IElementAttributeService? _attributeService;
    private readonly ISceneLocator? _sceneLocator;
    private readonly CompositeDisposable _disposables = [];
    private readonly Dictionary<EngineObject, Scene3DItemViewModel> _rows = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Scene3DItemViewModel> _usedRows = new(ReferenceEqualityComparer.Instance);
    private readonly List<Scene3DContent> _resolved = [];
    private IDisposable? _clockSubscription;
    private IDisposable? _historySubscription;
    private bool _attached;
    private bool _disposed;
    private bool _updatingTree;
    private bool _syncingSelection;

    internal Scene3DTabViewModel(IEditorContext editor, Scene scene, IScene3DTabHost host)
    {
        _editor = editor;
        _scene = scene;
        _host = host;
        _clock = editor.GetService<IEditorClock>();
        _history = editor.GetService<HistoryManager>();
        _selection = editor.GetService<IEditorSelection>();
        _objectService = editor.GetService<IElementObjectService>();
        _structureService = editor.GetService<IElementStructureService>();
        _attributeService = editor.GetService<IElementAttributeService>();
        _sceneLocator = editor.GetService<ISceneLocator>();

        _host.SelectedItemChanged += OnHostSelectionChanged;
        IsSelected
            .Subscribe(selected =>
            {
                if (_disposed)
                    return;
                if (selected)
                    Attach();
                else
                    Detach();
            })
            .DisposeWith(_disposables);
        SearchText
            .Subscribe(_ =>
            {
                if (!_disposed)
                    UpdateSearch();
            })
            .DisposeWith(_disposables);
    }

    public ToolTabExtension Extension => Scene3DTabExtension.Instance;
    public IReactiveProperty<bool> IsSelected { get; } = new ReactivePropertySlim<bool>();
    public IReadOnlyReactiveProperty<string> Header { get; } =
        new ReactivePropertySlim<string>(GraphicsStrings.Scene3D);

    public ObservableCollection<Scene3DItemViewModel> Roots { get; } = [];
    public ObservableCollection<Scene3DItemViewModel> SearchResults { get; } = [];
    public ReactivePropertySlim<Scene3DItemViewModel?> SelectedRow { get; } = new();
    public ReactivePropertySlim<bool> IsSearchOpen { get; } = new();
    public ReactivePropertySlim<string> SearchText { get; } = new(string.Empty);
    public ReactivePropertySlim<bool> IsEmpty { get; } = new(true);
    public ReactivePropertySlim<bool> IsSearching { get; } = new();
    public ReactivePropertySlim<bool> ShowTree { get; } = new();
    public ReactivePropertySlim<bool> ShowSearchResults { get; } = new();

    internal bool IsSyncingSelection => _syncingSelection || _updatingTree;

    internal Scene3DItemViewModel? SelectedItem => SelectedRow.Value;

    private void Attach()
    {
        if (_attached || _disposed)
            return;
        _attached = true;
        if (_clock is not null)
        {
            _clockSubscription = _clock.CurrentTime.Subscribe(_ =>
            {
                if (_attached && !_disposed)
                    Refresh(force: false);
            });
        }

        if (_history is not null)
        {
            _historySubscription = _history
                .StateChanged.ObserveOnUIDispatcher()
                .Subscribe(_ =>
                {
                    if (_attached && !_disposed)
                        Refresh(force: true);
                });
        }

        Refresh(force: true);
    }

    private void Detach()
    {
        if (!_attached)
            return;
        _attached = false;
        _clockSubscription?.Dispose();
        _clockSubscription = null;
        _historySubscription?.Dispose();
        _historySubscription = null;
    }

    private MediaTime CurrentTime => _clock?.CurrentTime.Value ?? MediaTime.Zero;

    private void Refresh(bool force)
    {
        if (_disposed)
            return;
        IReadOnlyList<Scene3DContent> contents = Scene3DContents.Resolve(_scene, CurrentTime);
        if (!force && SameContents(contents))
            return;

        _resolved.Clear();
        _resolved.AddRange(contents);
        UpdateTree(contents);
        UpdateSearch();
        SyncSelectionFromHost();
    }

    private bool SameContents(IReadOnlyList<Scene3DContent> contents)
    {
        if (_resolved.Count != contents.Count)
            return false;
        for (int i = 0; i < contents.Count; i++)
        {
            Scene3DContent old = _resolved[i];
            Scene3DContent next = contents[i];
            if (
                !ReferenceEquals(old.Scene, next.Scene)
                || !ReferenceEquals(old.Element, next.Element)
                || old.IsHidden != next.IsHidden
                || old.Lights.Count != next.Lights.Count
                || old.Objects.Count != next.Objects.Count
            )
            {
                return false;
            }

            for (int j = 0; j < next.Lights.Count; j++)
            {
                Scene3DContentItem a = old.Lights[j];
                Scene3DContentItem b = next.Lights[j];
                if (
                    !ReferenceEquals(a.Object, b.Object)
                    || !ReferenceEquals(a.Element, b.Element)
                    || a.IsHidden != b.IsHidden
                )
                    return false;
            }

            for (int j = 0; j < next.Objects.Count; j++)
            {
                Scene3DContentItem a = old.Objects[j];
                Scene3DContentItem b = next.Objects[j];
                if (
                    !ReferenceEquals(a.Object, b.Object)
                    || !ReferenceEquals(a.Element, b.Element)
                    || a.IsHidden != b.IsHidden
                )
                    return false;
            }
        }

        return true;
    }

    private void UpdateTree(IReadOnlyList<Scene3DContent> contents)
    {
        _updatingTree = true;
        try
        {
            Scene3DItemViewModel? previous = SelectedRow.Value;
            _usedRows.Clear();
            var roots = new List<Scene3DItemViewModel>(contents.Count);
            foreach (Scene3DContent content in contents)
            {
                var root = GetRow(content.Scene);
                UpdateRow(
                    root,
                    content.Scene,
                    Scene3DItemKind.Scene,
                    content.Element,
                    content.Element,
                    content.Element,
                    null,
                    false,
                    content.IsHidden || !content.Scene.IsEnabled.Value,
                    null,
                    content.Scene
                );
                var children = new List<Scene3DItemViewModel>();
                if (content.Scene.Camera.Value is { } camera)
                {
                    Scene3DItemViewModel row = GetRow(camera);
                    UpdateRow(
                        row,
                        camera,
                        Scene3DItemKind.Camera,
                        null,
                        content.Element,
                        camera.FindHierarchicalParent<Element>() ?? content.Element,
                        null,
                        false,
                        !camera.IsEnabled.Value,
                        root,
                        content.Scene
                    );
                    children.Add(row);
                }

                if (content.Scene.Skybox.Value is { } skybox)
                {
                    Scene3DItemViewModel row = GetRow(skybox);
                    UpdateRow(
                        row,
                        skybox,
                        Scene3DItemKind.Skybox,
                        null,
                        content.Element,
                        skybox.FindHierarchicalParent<Element>() ?? content.Element,
                        null,
                        false,
                        !skybox.IsEnabled.Value,
                        root,
                        content.Scene
                    );
                    children.Add(row);
                }

                foreach (Scene3DContentItem item in content.Lights)
                {
                    Scene3DItemViewModel row = GetRow(item.Object);
                    IList? parentListOwner = item.Element is null ? content.Scene.Lights : null;
                    UpdateRow(
                        row,
                        item.Object,
                        Scene3DItemKind.Light,
                        item.Element,
                        item.Element ?? content.Element,
                        item.Element ?? item.Object.FindHierarchicalParent<Element>() ?? content.Element,
                        parentListOwner,
                        false,
                        item.IsHidden || !item.Object.IsEnabled.Value,
                        root,
                        content.Scene
                    );
                    children.Add(row);
                }

                foreach (Scene3DContentItem item in content.Objects)
                {
                    Scene3DItemViewModel row = GetRow(item.Object);
                    IList? parentListOwner = item.Element is null ? content.Scene.Objects : null;
                    UpdateRow(
                        row,
                        item.Object,
                        Scene3DItemKind.Object,
                        item.Element,
                        item.Element ?? content.Element,
                        item.Element ?? item.Object.FindHierarchicalParent<Element>() ?? content.Element,
                        parentListOwner,
                        false,
                        item.IsHidden || !item.Object.IsEnabled.Value,
                        root,
                        content.Scene
                    );
                    children.Add(row);
                    UpdateObjectChildren(
                        row,
                        item.Object,
                        item.Element ?? content.Element,
                        content.Scene,
                        isModelPart: false
                    );
                }

                Synchronize(root.Children, children);
                roots.Add(root);
            }

            Synchronize(Roots, roots);

            foreach (Scene3DItemViewModel removed in _rows.Values.Where(row => !_usedRows.Contains(row)).ToArray())
            {
                _rows.Remove(removed.Object);
                removed.Children.Clear();
                removed.Dispose();
            }

            if (previous is not null && _usedRows.Contains(previous))
                SetSelectedRow(previous);
            else if (SelectedRow.Value is not null)
                SetSelectedRow(null);

            IsEmpty.Value = Roots.Count == 0;
            UpdateVisibility();
        }
        finally
        {
            _updatingTree = false;
        }
    }

    private void UpdateObjectChildren(
        Scene3DItemViewModel parent,
        EngineObject obj,
        Element ownerElement,
        Scene3D scene3D,
        bool isModelPart
    )
    {
        if (obj is not Group3D group)
        {
            if (parent.Children.Count > 0)
            {
                var empty = new List<Scene3DItemViewModel>();
                Synchronize(parent.Children, empty);
            }

            return;
        }

        var children = new List<Scene3DItemViewModel>(group.Children.Count);
        foreach (Object3D child in group.Children)
        {
            Scene3DItemViewModel row = GetRow(child);
            bool childIsModelPart = isModelPart || group is Model3D;
            UpdateRow(
                row,
                child,
                Scene3DItemKind.Object,
                null,
                ownerElement,
                child.FindHierarchicalParent<Element>() ?? ownerElement,
                group.Children,
                childIsModelPart,
                !child.IsEnabled.Value,
                parent,
                scene3D
            );
            children.Add(row);
            UpdateObjectChildren(row, child, ownerElement, scene3D, childIsModelPart);
        }

        Synchronize(parent.Children, children);
    }

    private Scene3DItemViewModel GetRow(EngineObject obj)
    {
        if (!_rows.TryGetValue(obj, out Scene3DItemViewModel? row))
        {
            bool expanded = obj is Scene3D || obj is Group3D and not Model3D;
            row = new Scene3DItemViewModel(obj, KindOf(obj), expanded);
            _rows.Add(obj, row);
        }

        _usedRows.Add(row);
        return row;
    }

    private static Scene3DItemKind KindOf(EngineObject obj) =>
        obj switch
        {
            Scene3D => Scene3DItemKind.Scene,
            Camera3D => Scene3DItemKind.Camera,
            Skybox3D => Scene3DItemKind.Skybox,
            Light3D => Scene3DItemKind.Light,
            _ => Scene3DItemKind.Object,
        };

    private void UpdateRow(
        Scene3DItemViewModel row,
        EngineObject obj,
        Scene3DItemKind kind,
        Element? element,
        Element? selectionElement,
        Element? editElement,
        IList? parentList,
        bool isModelPart,
        bool hidden,
        Scene3DItemViewModel? parent,
        Scene3D rootScene
    )
    {
        row.RootScene = rootScene;
        row.Parent = parent;
        row.Element = element;
        row.SelectionElement = selectionElement;
        row.EditElement = editElement;
        row.ParentList = parentList;
        row.IsModelPart = isModelPart;

        string name = ResolveName(obj, kind, element);
        if (row.Name.Value != name)
            row.Name.Value = name;
        row.SetLayer(element?.ZIndex.Value);
        bool isHidden = hidden || !obj.IsEnabled.Value;
        if (row.IsHidden.Value != isHidden)
            row.IsHidden.Value = isHidden;
        row.HasEye.Value = kind != Scene3DItemKind.Camera;
        bool canEdit = ElementEditability.IsEditable(editElement, _scene);
        if (row.CanEdit.Value != canEdit)
            row.CanEdit.Value = canEdit;
    }

    private static string ResolveName(EngineObject obj, Scene3DItemKind kind, Element? element)
    {
        if (!string.IsNullOrWhiteSpace(obj.Name.Value))
            return obj.Name.Value;
        if (kind == Scene3DItemKind.Camera)
            return GraphicsStrings.Scene3D_Camera;
        if (kind == Scene3DItemKind.Skybox)
            return GraphicsStrings.Scene3D_Skybox;
        if (TakesNameFromElement(obj, element) && !string.IsNullOrWhiteSpace(element.Name.Value))
            return element.Name.Value;

        return TypeDisplayHelpers.GetLocalizedName(obj.GetType());
    }

    private static bool TakesNameFromElement(EngineObject obj, [NotNullWhen(true)] Element? element) =>
        element is not null && string.IsNullOrWhiteSpace(obj.Name.Value) && IsOnly3DItem(element, obj);

    private static bool IsOnly3DItem(Element element, EngineObject obj)
    {
        if (!element.Objects.Contains(obj))
            return false;
        int count = 0;
        foreach (EngineObject item in element.Objects)
        {
            if (item is Object3D or Light3D or Scene3D)
                count++;
        }

        return count == 1;
    }

    private static void Synchronize<T>(ObservableCollection<T> target, IReadOnlyList<T> source)
    {
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!ContainsReference(source, target[i]))
                target.RemoveAt(i);
        }

        for (int i = 0; i < source.Count; i++)
        {
            T item = source[i];
            int current = IndexOfReference(target, item);
            if (current < 0)
                target.Insert(i, item);
            else if (current != i)
                target.Move(current, i);
        }
    }

    private static bool ContainsReference<T>(IReadOnlyList<T> list, T item)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], item))
                return true;
        }

        return false;
    }

    private static int IndexOfReference<T>(ObservableCollection<T> list, T item)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], item))
                return i;
        }

        return -1;
    }

    private void SetSelectedRow(Scene3DItemViewModel? row)
    {
        if (ReferenceEquals(SelectedRow.Value, row))
            return;
        _syncingSelection = true;
        try
        {
            SelectedRow.Value = row;
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    internal void UserSelectRow(Scene3DItemViewModel row)
    {
        if (_disposed || _updatingTree || _syncingSelection)
            return;
        if (ReferenceEquals(SelectedRow.Value, row))
            return;
        ExpandAncestors(row);
        SetSelectedRow(row);
        _host.Select(row.RootScene, row.Object, row.SelectionElement);
    }

    private void OnHostSelectionChanged(object? sender, EventArgs e)
    {
        if (_disposed)
            return;
        if (!IsSelected.Value)
            return;
        SyncSelectionFromHost();
    }

    private void SyncSelectionFromHost()
    {
        if (_disposed)
            return;
        Scene3DItemSelection? selection = _host.SelectedItem;
        Scene3DItemViewModel? target = null;
        if (
            selection is { } selected
            && _rows.TryGetValue(selected.Item, out Scene3DItemViewModel? row)
            && ReferenceEquals(row.RootScene, selected.Scene)
            && _usedRows.Contains(row)
        )
        {
            target = row;
        }

        if (target is null)
        {
            if (SelectedRow.Value is not null)
                SetSelectedRow(null);
            return;
        }

        if (ReferenceEquals(SelectedRow.Value, target))
            return;
        ExpandAncestors(target);
        SetSelectedRow(target);
    }

    private static void ExpandAncestors(Scene3DItemViewModel row)
    {
        Scene3DItemViewModel? parent = row.Parent;
        while (parent is not null)
        {
            parent.IsExpanded.Value = true;
            parent = parent.Parent;
        }
    }

    private void UpdateVisibility()
    {
        bool searching = IsSearching.Value;
        ShowTree.Value = !IsEmpty.Value && !searching;
        ShowSearchResults.Value = !IsEmpty.Value && searching;
    }

    private void UpdateSearch()
    {
        bool searching = !string.IsNullOrEmpty(SearchText.Value);
        IsSearching.Value = searching;
        var matches = new List<Scene3DItemViewModel>();
        if (searching)
        {
            AddMatches(Roots, SearchWords.Parse(SearchText.Value), matches);
        }

        bool oldUpdating = _updatingTree;
        _updatingTree = true;
        try
        {
            Synchronize(SearchResults, matches);
        }
        finally
        {
            _updatingTree = oldUpdating;
        }

        UpdateVisibility();
    }

    private static void AddMatches(
        IEnumerable<Scene3DItemViewModel> rows,
        SearchWords words,
        List<Scene3DItemViewModel> matches
    )
    {
        foreach (Scene3DItemViewModel row in rows)
        {
            if (words.Match(row.Name.Value))
                matches.Add(row);
            AddMatches(row.Children, words, matches);
        }
    }

    internal void ToggleSearch()
    {
        if (IsSearchOpen.Value)
        {
            CloseSearch();
        }
        else
        {
            IsSearchOpen.Value = true;
        }
    }

    internal void CloseSearch()
    {
        IsSearchOpen.Value = false;
        if (SearchText.Value.Length > 0)
            SearchText.Value = string.Empty;
    }

    internal void ToggleVisibility(Scene3DItemViewModel row)
    {
        if (_disposed || !row.CanEdit.Value || !ElementEditability.IsEditable(row.EditElement, _scene))
            return;
        if (_objectService?.SetEnabled(row.Object, !row.Object.IsEnabled.Value) == true)
            row.IsHidden.Value = !row.Object.IsEnabled.Value;
    }

    internal bool CanFrameRow(Scene3DItemViewModel row) => row.Object is Object3D or Light3D && _host.CanFrame;

    internal void FrameRow(Scene3DItemViewModel row)
    {
        if (!CanFrameRow(row))
            return;
        _host.FrameSelection();
    }

    internal bool CanShowOnTimelineRow(Scene3DItemViewModel row)
    {
        Element? element = row.SelectionElement;
        return element is not null && _scene.Children.Contains(element);
    }

    internal void ShowOnTimelineRow(Scene3DItemViewModel row)
    {
        if (!CanShowOnTimelineRow(row) || _sceneLocator is null)
            return;
        _sceneLocator.Locate(
            new SceneLocation
            {
                Scene = _scene,
                Element = row.SelectionElement,
                Time = CurrentTime,
            },
            SceneLocateOptions.None
        );
    }

    internal IReadOnlyList<ModelCamera> ModelCamerasOf(Scene3DItemViewModel row) => ModelSourceOf(row)?.Cameras ?? [];

    internal IReadOnlyList<ModelLight> ModelLightsOf(Scene3DItemViewModel row) => ModelSourceOf(row)?.Lights ?? [];

    internal bool CanUseModelCamera(Scene3DItemViewModel row)
    {
        if (_disposed || ModelCamerasOf(row).Count == 0)
            return false;
        if (!ElementEditability.IsEditable(SceneElementOf(row), _scene))
            return false;
        return !row.RootScene.Camera.HasExpression;
    }

    internal void UseModelCamera(Scene3DItemViewModel row, int index)
    {
        if (!CanUseModelCamera(row) || ModelSourceOf(row) is not { } source)
            return;
        if ((uint)index >= (uint)source.Cameras.Count)
            return;
        Camera3D camera = ModelSceneItems.CreateCamera(source, index, ModelWorldMatrixOf(row));
        row.RootScene.Camera.Value = camera;
        _history?.Commit(CommandNames.EditProperty);
    }

    internal bool CanAddModelLights(Scene3DItemViewModel row)
    {
        if (_disposed || ModelLightsOf(row).Count == 0)
            return false;
        return ElementEditability.IsEditable(SceneElementOf(row), _scene);
    }

    internal void AddModelLights(Scene3DItemViewModel row)
    {
        if (!CanAddModelLights(row) || ModelSourceOf(row) is not { } source)
            return;
        IReadOnlyList<Light3D> lights = ModelSceneItems.CreateLights(source, ModelWorldMatrixOf(row));
        if (lights.Count == 0)
            return;
        foreach (Light3D light in lights)
            row.RootScene.Lights.Add(light);
        _history?.Commit(CommandNames.AddObject);
    }

    internal IReadOnlyList<int> ModelAnimationsOf(Scene3DItemViewModel row) =>
        row.Object is Model3D model ? model.AnimatableAnimationIndices() : [];

    internal bool CanApplyModelAnimation(Scene3DItemViewModel row)
    {
        if (_disposed || row.Object is not Model3D model || ModelAnimationsOf(row).Count == 0)
            return false;
        if (!row.CanEdit.Value || !ElementEditability.IsEditable(row.EditElement, _scene))
            return false;
        return model.CanApplyAnimation();
    }

    internal void ApplyModelAnimation(Scene3DItemViewModel row, int index)
    {
        if (!CanApplyModelAnimation(row) || row.Object is not Model3D model)
            return;
        if (!ModelAnimationsOf(row).Contains(index))
            return;
        model.ApplyAnimation(index);
        _history?.Commit(CommandNames.EditProperty);
    }

    internal static Matrix4x4 EvaluateModelWorldMatrix(Scene3DItemViewModel row, CompositionContext context)
    {
        Matrix4x4 world = Matrix4x4.Identity;
        for (Scene3DItemViewModel? current = row; current?.Object is Object3D obj; current = current.Parent)
        {
            world *= Object3D.ComposeMatrix(
                obj.Position.Evaluate(context),
                obj.Rotation.Evaluate(context),
                obj.Scale.Evaluate(context)
            );
        }

        return world;
    }

    private Matrix4x4 ModelWorldMatrixOf(Scene3DItemViewModel row) =>
        EvaluateModelWorldMatrix(row, new CompositionContext(CurrentTime));

    private static ModelSource? ModelSourceOf(Scene3DItemViewModel row) => (row.Object as Model3D)?.Source.Value;

    private static Element? SceneElementOf(Scene3DItemViewModel row)
    {
        Scene3DItemViewModel current = row;
        while (current.Parent is { } parent)
            current = parent;
        return current.EditElement;
    }

    internal bool CanRenameRow(Scene3DItemViewModel row) => row.CanEdit.Value && !_disposed;

    internal string? RenameTextOf(Scene3DItemViewModel row) =>
        TakesNameFromElement(row.Object, row.Element) ? row.Element.Name.Value : row.Object.Name.Value;

    internal void RenameRow(Scene3DItemViewModel row, string? text)
    {
        if (!CanRenameRow(row))
            return;
        string name = text?.Trim() ?? string.Empty;
        if (TakesNameFromElement(row.Object, row.Element))
        {
            if (row.Element.Name.Value != name)
                _attributeService?.SetName(row.Element, name);
            return;
        }

        if (row.Object.Name.Value == name)
            return;
        row.Object.Name.Value = name;
        _history?.Commit(CommandNames.EditProperty);
    }

    internal bool CanDeleteRow(Scene3DItemViewModel row)
    {
        if (_disposed || !row.CanEdit.Value)
            return false;
        if (row.Kind is Scene3DItemKind.Camera or Scene3DItemKind.Skybox)
            return false;
        if (row.IsModelPart)
            return false;
        if (row.Kind == Scene3DItemKind.Scene)
            return row.Element is not null;
        return row.Element is not null || row.ParentList is not null;
    }

    internal void DeleteRow(Scene3DItemViewModel row)
    {
        if (!CanDeleteRow(row))
            return;
        if (row.Element is { } element)
        {
            int nonPortalCount = 0;
            foreach (EngineObject obj in element.Objects)
            {
                if (obj is not PortalObject)
                    nonPortalCount++;
            }

            if (nonPortalCount == 1 && element.Objects.Contains(row.Object))
                _structureService?.Delete(_scene, [element]);
            else
                _objectService?.Remove(element, row.Object);
            return;
        }

        if (row.ParentList is { } list && list.IndexOf(row.Object) is var index and >= 0)
        {
            list.RemoveAt(index);
            _history?.Commit(CommandNames.RemoveObject);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Detach();
        _host.SelectedItemChanged -= OnHostSelectionChanged;
        _disposables.Dispose();
        foreach (Scene3DItemViewModel row in _rows.Values)
        {
            row.Children.Clear();
            row.Dispose();
        }

        _rows.Clear();
        _usedRows.Clear();
        Roots.Clear();
        SearchResults.Clear();
        SelectedRow.Dispose();
        IsSearchOpen.Dispose();
        SearchText.Dispose();
        IsEmpty.Dispose();
        IsSearching.Dispose();
        ShowTree.Dispose();
        ShowSearchResults.Dispose();
        IsSelected.Dispose();
        Header.Dispose();
    }

    public object? GetService(Type serviceType) => null;

    public void WriteToJson(JsonObject json) { }

    public void ReadFromJson(JsonObject json) { }
}
