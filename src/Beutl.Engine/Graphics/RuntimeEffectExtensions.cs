using System.Runtime.CompilerServices;
using SkiaSharp;

namespace Beutl.Graphics;

/// <summary>Makes shaders and color filters from runtime effects without leaving their uniforms to the finalizer.</summary>
/// <remarks>
/// SkiaSharp's <c>ToShader</c> and <c>ToColorFilter</c> overloads that take <see cref="SKRuntimeEffectUniforms"/> copy the
/// uniforms into a new <see cref="SKData"/> and never dispose it, so each call left one to the finalizer (#5450). The native
/// shader or filter takes its own reference to the data (<c>sk_runtimeeffect_make_shader</c> in mono/skia), so these dispose
/// the copy as soon as the call returns.
/// </remarks>
internal static class RuntimeEffectExtensions
{
    public static unsafe SKShader MakeShader(
        this SKRuntimeEffect effect,
        SKRuntimeEffectUniforms uniforms,
        SKRuntimeEffectChildren? children = null
    )
    {
        // For an effect without uniforms this is the shared SKData.Empty, which ignores Dispose.
        using SKData data = uniforms.ToData();
        return ToShader(effect, data, children?.ToArray(), null);
    }

    public static SKColorFilter MakeColorFilter(this SKRuntimeEffect effect, SKRuntimeEffectUniforms uniforms)
    {
        using SKData data = uniforms.ToData();
        return ToColorFilter(effect, data, null);
    }

    // SkiaSharp keeps the overloads that take the data private.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ToShader")]
    private static extern unsafe SKShader ToShader(
        SKRuntimeEffect effect,
        SKData? uniforms,
        SKObject[]? children,
        SKMatrix* localMatrix
    );

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ToColorFilter")]
    private static extern SKColorFilter ToColorFilter(SKRuntimeEffect effect, SKData? uniforms, SKObject[]? children);
}
