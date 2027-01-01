using System.Text.Json.Nodes;
using Avalonia.Controls;
using Beutl.Animation;
using Beutl.Editor.Components.ArrangedProperties.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics3D.Materials;
using Beutl.Media;
using Reactive.Bindings;

namespace Beutl.Editor.Components.ArrangedProperties.ViewModels;

// How a material looks that has these numbers. Picture is the name of its image.
internal sealed record MaterialLook(string Name, string Picture, float Metallic, float Roughness, bool Glows = false);

// The looks to start a material from. One sets what makes it look so, and leaves the color and the pictures.
internal sealed class MaterialLooksViewModel : IPropertyRowContext
{
    private readonly PBRMaterial _material;
    private readonly IReadOnlyList<PropertyEditorViewModel> _editors;
    private readonly CompositeDisposable _subscriptions = [];

    // The editors are those of the numbers that a look sets.
    public MaterialLooksViewModel(PBRMaterial material, IReadOnlyList<PropertyEditorViewModel> editors)
    {
        _material = material;
        _editors = editors;
        CanEdit = editors.Select(editor => editor.CanEdit).CombineLatest(all => all.Any(canEdit => canEdit)).ToReadOnlyReactivePropertySlim();
        IObservable<bool> areSame = ObserveSame(editors.Where(editor => NameOf(editor) != nameof(PBRMaterial.EmissiveIntensity)));
        IObservable<bool> areAsBright = ObserveSame(editors.Where(editor => NameOf(editor) == nameof(PBRMaterial.EmissiveIntensity)));
        Observable.Merge(
                AnimationOperations.ObserveShownChanges(material.Metallic), AnimationOperations.ObserveShownChanges(material.Roughness),
                AnimationOperations.ObserveShownChanges(material.Emissive), AnimationOperations.ObserveShownChanges(material.EmissiveIntensity))
            .CombineLatest(areSame, areAsBright, (_, same, asBright) =>
                same ? Array.FindIndex(Looks, look => Has(material, look) && (asBright || !look.Glows)) : -1)
            .Subscribe(index => Selected.Value = index)
            .DisposeWith(_subscriptions);
    }

    public static MaterialLook[] Looks { get; } =
    [
        new(GraphicsStrings.MaterialLook_Matte, "matte", 0, 0.9f),
        new(GraphicsStrings.MaterialLook_Plastic, "plastic", 0, 0.3f),
        new(GraphicsStrings.MaterialLook_Metal, "metal", 1, 0.35f),
        new(GraphicsStrings.MaterialLook_Mirror, "mirror", 1, 0.04f),
        new(GraphicsStrings.MaterialLook_Glow, "glow", 0, 0.5f, Glows: true),
    ];

    // The properties that a look sets.
    public static bool Sets(IProperty property)
        => property.Name is nameof(PBRMaterial.Metallic) or nameof(PBRMaterial.Roughness) or nameof(PBRMaterial.Emissive) or nameof(PBRMaterial.EmissiveIntensity);

    // False while the element is locked. A number that follows something cannot be edited either, which leaves the others.
    public ReadOnlyReactivePropertySlim<bool> CanEdit { get; }

    // The look whose numbers the material has, or -1 for one of its own, and for several elements that differ.
    public ReactivePropertySlim<int> Selected { get; } = new(-1);

    public PropertyEditorExtension Extension => ArrangedPropertiesExtension.Instance;

    public Control CreateRow() => new MaterialLooksRow { DataContext = this };

    public void Choose(MaterialLook look)
    {
        if (!CanEdit.Value) return;

        foreach (PropertyEditorViewModel editor in _editors)
        {
            object? value = NameOf(editor) switch
            {
                nameof(PBRMaterial.Metallic) => look.Metallic,
                nameof(PBRMaterial.Roughness) => look.Roughness,
                nameof(PBRMaterial.Emissive) => look.Glows ? Colors.White : Colors.Black,
                _ => look.Glows ? 1f : null,
            };
            if (value is null) continue;

            PlacedSceneInputEdits.Prepare(editor);
            if (!editor.Mirrors((target, _) => Set(target, value), commit: false)) Set(editor, value);
        }

        _editors[0].Commit(EditNames.Change(GraphicsStrings.Object3D_Material));
    }

    // What moves or follows something keeps doing so.
    private static void Set(PropertyEditorViewModel editor, object value)
    {
        IProperty property = editor.PropertyAdapter.GetEngineProperty()!;
        if (!IsStill(property)) return;

        if (value is Color color && property.GetPropertyAnimation() is IComponentAnimation<Color> parts) parts.SetValue(color, MediaTime.Zero);
        else editor.PropertyAdapter.SetValue(value);
    }

    private static string NameOf(PropertyEditorViewModel editor) => editor.PropertyAdapter.GetEngineProperty()!.Name;

    private static IObservable<bool> ObserveSame(IEnumerable<PropertyEditorViewModel> editors)
        => editors.Select(editor => editor.ValueDifference).CombineLatest(all => all.All(difference => difference is null));

    private static bool Has(PBRMaterial material, MaterialLook look)
        => Is(material.Metallic, look.Metallic) && Is(material.Roughness, look.Roughness)
            && Is(material.Emissive, look.Glows ? Colors.White : Colors.Black) && (!look.Glows || Is(material.EmissiveIntensity, 1));

    private static bool Is<T>(IExpressionProperty<T> property, T value)
        => IsStill(property) && EqualityComparer<T>.Default.Equals(
            property.GetPropertyAnimation() is IComponentAnimation<T> parts ? parts.GetEditingValue(MediaTime.Zero) : property.Value, value);

    // A color whose components are apart is still while none of them moves.
    private static bool IsStill(IProperty property)
        => property is not IExpressionProperty { HasExpression: true } && property.GetPropertyAnimation() switch
        {
            null => true,
            IComponentAnimation parts => parts.Components.All(IsStill),
            _ => false,
        };

    public void Accept(IPropertyEditorContextVisitor visitor)
    {
    }

    public void ReadFromJson(JsonObject json)
    {
    }

    public void WriteToJson(JsonObject json)
    {
    }

    public void Dispose()
    {
        _subscriptions.Dispose();
        CanEdit.Dispose();
        Selected.Dispose();
    }
}
