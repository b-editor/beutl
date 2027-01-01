using System.ComponentModel.DataAnnotations;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Media;

namespace Beutl.Graphics3D.Lighting;

/// <summary>
/// Base class for 3D lights.
/// </summary>
public abstract partial class Light3D : EngineObject
{
    public Light3D()
    {
        ScanProperties<Light3D>();
    }

    public override CompositionTarget GetCompositionTarget() => CompositionTarget.Graphics;

    /// <summary>
    /// Gets the color of the light.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Color), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Color> Color { get; } = Property.CreateAnimatable(Colors.White);

    /// <summary>
    /// Gets the intensity of the light.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Light3D_Intensity), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, float.MaxValue), NumberStep(0.1, 0.01)]
    public IExpressionProperty<float> Intensity { get; } = Property.CreateAnimatable(1f);

    /// <summary>
    /// Gets whether this light casts shadows.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Light3D_CastsShadow), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> CastsShadow { get; } = Property.CreateAnimatable(false);

    /// <summary>
    /// Gets the depth bias for shadow mapping to prevent shadow acne.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Light3D_ShadowBias), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 0.01f), NumberStep(0.001, 0.0001)]
    [UsedWhen(nameof(CastsShadow), true)]
    public IExpressionProperty<float> ShadowBias { get; } = Property.CreateAnimatable(0.0001f);

    /// <summary>
    /// Gets the normal bias for shadow mapping to prevent shadow acne on surfaces facing away from the light.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Light3D_ShadowNormalBias), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 10f), NumberStep(1, 0.1)]
    [UsedWhen(nameof(CastsShadow), true)]
    public IExpressionProperty<float> ShadowNormalBias { get; } = Property.CreateAnimatable(2f);

    /// <summary>
    /// Gets the shadow strength (0 = no shadow, 1 = full shadow).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Light3D_ShadowStrength), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 1f), NumberStep(0.1, 0.01)]
    [UsedWhen(nameof(CastsShadow), true)]
    public IExpressionProperty<float> ShadowStrength { get; } = Property.CreateAnimatable(1f);

    /// <summary>
    /// Gets the blur radius of shadows in texels of a Standard shadow map.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Light3D_ShadowSoftness),
        Description = nameof(GraphicsStrings.Light3D_ShadowSoftness_Description), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 20f), NumberStep(1, 0.1)]
    [UsedWhen(nameof(CastsShadow), true)]
    public IExpressionProperty<float> ShadowSoftness { get; } = Property.CreateAnimatable(1f);
}
