using System.Text.Json.Nodes;
using Avalonia.Input;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Transformation;
using Beutl.NodeGraph;
using Beutl.PropertyAdapters;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public enum KnownTransformType
{
    Unknown,
    Group,
    Translate,
    Rotation,
    Scale,
    Skew,
    Rotation3D,
    Presenter
}

// A transform the editor offers: its type, how to create one, its name and the resource key of its icon (null for
// none). The name is read on each use, so it follows the UI culture.
internal sealed record KnownTransform(
    KnownTransformType Kind, Type Type, Func<Transform> Create, Func<string> Name, string? IconKey);

public sealed class TransformEditorViewModel : GroupableEditorViewModel<Transform, TransformGroup, FallbackTransform>, IPresenterEditorViewModel
{
    // In the order the menus list them.
    internal static IReadOnlyList<KnownTransform> KnownTransforms { get; } =
    [
        new(KnownTransformType.Translate, typeof(TranslateTransform), () => new TranslateTransform(),
            () => GraphicsStrings.TranslateTransform, "TranslateTransformIconData"),
        new(KnownTransformType.Rotation, typeof(RotationTransform), () => new RotationTransform(),
            () => GraphicsStrings.Rotation, "RotationTransformIconData"),
        new(KnownTransformType.Scale, typeof(ScaleTransform), () => new ScaleTransform(),
            () => GraphicsStrings.Scale, "ScaleTransformIconData"),
        new(KnownTransformType.Skew, typeof(SkewTransform), () => new SkewTransform(),
            () => GraphicsStrings.SkewTransform, "SkewTransformIconData"),
        new(KnownTransformType.Rotation3D, typeof(Rotation3DTransform), () => new Rotation3DTransform(),
            () => GraphicsStrings.Rotation3DTransform, "Rotation3DTransformIconData"),
        new(KnownTransformType.Group, typeof(TransformGroup), () => new TransformGroup(),
            () => GraphicsStrings.Group, null),
        new(KnownTransformType.Presenter, typeof(TransformPresenter), () => new TransformPresenter(),
            () => Strings.Brush_Reference, null),
    ];

    internal static KnownTransform? Find(KnownTransformType type)
        => KnownTransforms.FirstOrDefault(t => t.Kind == type);

    // A drop is taken only for exactly one of these types, and not for a presenter.
    internal static KnownTransformType FromDroppedType(Type type)
        => KnownTransforms.FirstOrDefault(t => t.Type == type && t.Kind != KnownTransformType.Presenter)?.Kind
           ?? KnownTransformType.Unknown;

    private static KnownTransformType GetTransformType(Transform? obj)
    {
        if (obj is IPresenter<Transform>)
            return KnownTransformType.Presenter;

        return KnownTransforms.FirstOrDefault(t => t.Type.IsInstanceOfType(obj))?.Kind ?? KnownTransformType.Unknown;
    }

    private const string PlacementKey = "Placement";

    // The saved state of the fields that the element panel has for the transforms, by the kind of transform.
    private JsonObject _placementState = [];

    public TransformEditorViewModel(IPropertyAdapter<Transform?> property)
        : base(property)
    {
        TransformType = Value.Select(GetTransformType)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        TransformName = TransformType.Select(type => Find(type)?.Name() ?? "Null")
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        (IsPresenter, CurrentTargetName) = PresenterEditorHelper.ObservePresenter<Transform>(Value, Disposables);

        ShowsName = IsExpanded
            .CombineLatest(
                Properties,
                IsFallback,
                IsPresenter,
                ObserveExtensionProvider().Select(_ => this.GetService<GraphNode>() != null).StartWith(false),
                (expanded, properties, fallback, presenter, inNode) =>
                    !presenter && (!expanded || fallback || inNode || properties is not { Properties.Count: > 0 }))
            .ToReadOnlyReactivePropertySlim(true)
            .DisposeWith(Disposables);

        // A row shows its values as soon as its group opens, and a saved state read afterwards overrides that. Opening
        // builds the children, so it waits for Accept. A node stays compact, and so does the element panel, which has the
        // values of the common transforms in fields of their own.
        if (property is IListItemAccessor)
        {
            ObserveExtensionProvider()
                .Take(1)
                .Where(_ => this.GetService<GraphNode>() == null
                    && !PropertiesEditorViewModel.SurfaceOf(this).ShowsFields()
                    && Value.Value is not TransformGroup)
                .Subscribe(_ => IsExpanded.Value = true)
                .DisposeWith(Disposables);
        }
    }

    // The fields of the element panel, which are there only while it shows them.
    internal Action? PlacementStateRead { get; set; }

    internal Action? PlacementStateWriting { get; set; }

    internal JsonObject? FindPlacementState(string kind) => _placementState[kind] as JsonObject;

    internal void KeepPlacementState(string kind, JsonObject state)
    {
        if (state.Count > 0) _placementState[kind] = state;
        else _placementState.Remove(kind);
    }

    public override void ReadFromJson(JsonObject json)
    {
        base.ReadFromJson(json);
        if (json[PlacementKey] is not JsonObject state) return;

        _placementState = state.DeepClone().AsObject();
        PlacementStateRead?.Invoke();
    }

    public override void WriteToJson(JsonObject json)
    {
        base.WriteToJson(json);
        PlacementStateWriting?.Invoke();
        if (_placementState.Count > 0) json[PlacementKey] = _placementState.DeepClone();
    }

    public ReadOnlyReactivePropertySlim<string?> TransformName { get; }

    // Whether a row of a list has a row for its name. While open, it shows its first property there instead, unless it
    // is in a node, which stays compact, or has no property to show.
    public ReadOnlyReactivePropertySlim<bool> ShowsName { get; }

    protected override DataFormat<string>? PasteFormat => BeutlDataFormats.Transform;

    public override string LibraryFormat => KnownLibraryItemFormats.Transform;

    public ReadOnlyReactivePropertySlim<KnownTransformType> TransformType { get; }

    public ReadOnlyReactivePropertySlim<bool> IsPresenter { get; }

    public ReadOnlyReactivePropertySlim<string?> CurrentTargetName { get; }

    void ITargetPickerViewModel.SetTarget(CoreObject? target) => SetTarget(target as Transform);

    public void ChangeType(KnownTransformType type)
    {
        if (Find(type)?.Create() is { } obj)
            ChangeValue(obj);
    }

    public void AddItem(KnownTransformType type)
    {
        if (Find(type)?.Create() is { } obj)
            AddItem(obj);
    }

    protected override IListProperty<Transform> ChildrenOf(TransformGroup group) => group.Children;

    protected override string GetObjectName(Transform value)
        => value is IPresenter<Transform> ? Strings.Brush_Reference : base.GetObjectName(value);

    protected override int GetInsertionIndex(IReadOnlyList<Transform> children, Transform instance)
        => CanonicalTransformLayout.GetInsertionIndex(children, instance);
}
