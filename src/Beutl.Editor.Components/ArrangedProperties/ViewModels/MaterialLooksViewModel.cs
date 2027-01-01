using System.Text.Json.Nodes;
using Avalonia.Controls;
using Beutl.Animation;
using Beutl.Editor.Components.ArrangedProperties.Views;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.Services;
using Beutl.Graphics3D.Materials;
using Beutl.Media;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.ArrangedProperties.ViewModels;

// How a material looks that has these numbers. Picture is the name of its image.
internal sealed record MaterialLook(string Name, string Picture, float Metallic, float Roughness, bool Glows = false);

// The looks to start a material from. One sets what makes it look so, and leaves the color and the pictures.
internal sealed class MaterialLooksViewModel : IPropertyRowContext
{
    private readonly PBRMaterial _material;
    private readonly IServiceProvider _services;
    private readonly IDisposable _subscription;

    public MaterialLooksViewModel(PBRMaterial material, IServiceProvider services)
    {
        _material = material;
        _services = services;
        _subscription = Observable.Merge(
                AnimationOperations.ObserveShownChanges(material.Metallic), AnimationOperations.ObserveShownChanges(material.Roughness),
                AnimationOperations.ObserveShownChanges(material.Emissive), AnimationOperations.ObserveShownChanges(material.EmissiveIntensity))
            .Subscribe(_ => Selected.Value = Array.FindIndex(Looks, look => Has(material, look)));
    }

    public static MaterialLook[] Looks { get; } =
    [
        new(GraphicsStrings.MaterialLook_Matte, "matte", 0, 0.9f),
        new(GraphicsStrings.MaterialLook_Plastic, "plastic", 0, 0.3f),
        new(GraphicsStrings.MaterialLook_Metal, "metal", 1, 0.35f),
        new(GraphicsStrings.MaterialLook_Mirror, "mirror", 1, 0.04f),
        new(GraphicsStrings.MaterialLook_Glow, "glow", 0, 0.5f, Glows: true),
    ];

    // The look whose numbers the material has, or -1 for one of its own.
    public ReactivePropertySlim<int> Selected { get; } = new(-1);

    public PropertyEditorExtension Extension => ArrangedPropertiesExtension.Instance;

    public Control CreateRow() => new MaterialLooksRow { DataContext = this };

    public void Choose(MaterialLook look)
    {
        _services.GetService<IPlacedSceneInputCommands>()?.KeepForEdit();
        IReadOnlyList<PBRMaterial> materials = _services.GetService<MultiElementEditSession>()?.FindEditableTargets(_material) ?? [_material];
        foreach (PBRMaterial material in materials)
        {
            Set(material.Metallic, look.Metallic);
            Set(material.Roughness, look.Roughness);
            Set(material.Emissive, look.Glows ? Colors.White : Colors.Black);
            if (look.Glows) Set(material.EmissiveIntensity, 1);
        }

        _services.GetService<HistoryManager>()?.Commit(EditNames.Change(GraphicsStrings.Object3D_Material));
    }

    // What moves or follows something keeps doing so.
    private static void Set<T>(IExpressionProperty<T> property, T value)
    {
        if (!property.HasExpression && property.GetPropertyAnimation() is null) property.Value = value;
    }

    private static bool Has(PBRMaterial material, MaterialLook look)
        => IsStill(material.Metallic, look.Metallic) && IsStill(material.Roughness, look.Roughness)
            && IsStill(material.Emissive, look.Glows ? Colors.White : Colors.Black) && (!look.Glows || IsStill(material.EmissiveIntensity, 1));

    private static bool IsStill<T>(IExpressionProperty<T> property, T value)
        => !property.HasExpression && property.GetPropertyAnimation() is null && EqualityComparer<T>.Default.Equals(property.Value, value);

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
        _subscription.Dispose();
        Selected.Dispose();
    }
}
