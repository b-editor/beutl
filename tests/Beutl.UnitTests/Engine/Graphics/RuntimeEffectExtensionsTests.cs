using System.Runtime.CompilerServices;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics;

// SkiaSharp's ToShader and ToColorFilter copy the uniforms into an SKData they never dispose, which left about 170 a frame to
// the finalizer during playback (#5450). MakeShader and MakeColorFilter dispose the copy once the shader or filter holds it.
[TestFixture]
[NonParallelizable]
public sealed class RuntimeEffectExtensionsTests
{
    private const int Count = 300;

    [Test]
    public void A_shader_keeps_drawing_its_uniforms_after_the_copy_is_disposed()
    {
        using SKRuntimeEffect effect = CreateShaderEffect("uniform half4 color; half4 main(float2 p) { return color; }");
        SKShader shader;
        using (var uniforms = new SKRuntimeEffectUniforms(effect))
        {
            uniforms["color"] = new[] { 0.25f, 0.5f, 0.75f, 1f };
            shader = effect.MakeShader(uniforms);
        }

        // Only the shader holds the uniforms now.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        using (shader)
        {
            AssertPixel(Draw(paint => paint.Shader = shader), 64, 128, 191);
        }
    }

    [Test]
    public void A_shader_samples_its_children()
    {
        using SKRuntimeEffect effect = CreateShaderEffect(
            "uniform shader src; uniform half scale; half4 main(float2 p) { half4 c = src.eval(p); return half4(c.rgb * scale, c.a); }");
        using SKShader child = SKShader.CreateColor(new SKColor(200, 100, 50));
        using var uniforms = new SKRuntimeEffectUniforms(effect);
        using var children = new SKRuntimeEffectChildren(effect);
        uniforms["scale"] = 0.5f;
        children["src"] = child;

        using SKShader shader = effect.MakeShader(uniforms, children);

        AssertPixel(Draw(paint => paint.Shader = shader), 100, 50, 25);
    }

    [Test]
    public void A_color_filter_applies_its_uniforms()
    {
        using SKRuntimeEffect effect = SKRuntimeEffect.CreateColorFilter(
                                           "uniform half scale; half4 main(half4 c) { return half4(c.rgb * scale, c.a); }",
                                           out string? errors)
                                       ?? throw new InvalidOperationException(errors);
        using var uniforms = new SKRuntimeEffectUniforms(effect);
        uniforms["scale"] = 0.5f;

        using SKColorFilter filter = effect.MakeColorFilter(uniforms);

        AssertPixel(Draw(paint => paint.ColorFilter = filter), 128, 128, 128);
    }

    [Test]
    public void An_effect_without_uniforms_leaves_the_shared_empty_data_alone()
    {
        // For an effect without uniforms ToData returns SKData.Empty, which all such effects share.
        using SKRuntimeEffect effect = CreateShaderEffect("half4 main(float2 p) { return half4(0, 0.5, 0, 1); }");
        nint empty = SKData.Empty.Handle;

        for (int i = 0; i < 3; i++)
        {
            using var uniforms = new SKRuntimeEffectUniforms(effect);
            using SKShader shader = effect.MakeShader(uniforms);
            AssertPixel(Draw(paint => paint.Shader = shader), 0, 128, 0);
        }

        Assert.That(SKData.Empty.Handle, Is.EqualTo(empty).And.Not.EqualTo(nint.Zero));
    }

    [Test]
    public void Making_shaders_and_color_filters_leaves_no_uniform_data_to_the_finalizer()
    {
        using var counter = new FinalizedSkDataCounter();
        counter.Drain();

        MakeShadersAndColorFilters(Count);
        long made = counter.Drain();
        FinalizedSkDataCounter.LeaveCopiesToTheFinalizer(Count);
        long left = counter.Drain();

        Assert.Multiple(() =>
        {
            Assert.That(left, Is.GreaterThanOrEqualTo(Count * 9 / 10), "The counter missed the copies SkiaSharp leaves.");
            Assert.That(made, Is.LessThan(Count / 10));
        });
    }

    [Test]
    public void Opacities_the_filter_cache_misses_leave_no_uniform_data_to_the_finalizer()
    {
        using var counter = new FinalizedSkDataCounter();
        counter.Drain();

        DrawWithDistinctOpacities(Count);
        long drawn = counter.Drain();
        FinalizedSkDataCounter.LeaveCopiesToTheFinalizer(Count);
        long left = counter.Drain();

        Assert.Multiple(() =>
        {
            Assert.That(left, Is.GreaterThanOrEqualTo(Count * 9 / 10), "The counter missed the copies SkiaSharp leaves.");
            Assert.That(drawn, Is.LessThan(Count / 10));
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MakeShadersAndColorFilters(int count)
    {
        using SKRuntimeEffect shaderEffect = CreateShaderEffect(
            "uniform shader src; uniform half scale; half4 main(float2 p) { return src.eval(p) * scale; }");
        using SKRuntimeEffect filterEffect = SKRuntimeEffect.CreateColorFilter(
                                                 "uniform half scale; half4 main(half4 c) { return c * scale; }", out string? errors)
                                             ?? throw new InvalidOperationException(errors);
        using SKShader child = SKShader.CreateColor(SKColors.Gray);
        using var shaderUniforms = new SKRuntimeEffectUniforms(shaderEffect);
        using var children = new SKRuntimeEffectChildren(shaderEffect);
        using var filterUniforms = new SKRuntimeEffectUniforms(filterEffect);
        children["src"] = child;
        for (int i = 0; i < count; i++)
        {
            shaderUniforms["scale"] = i / (float)count;
            filterUniforms["scale"] = i / (float)count;
            using SKShader withChildren = shaderEffect.MakeShader(shaderUniforms, children);
            using SKColorFilter filter = filterEffect.MakeColorFilter(filterUniforms);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DrawWithDistinctOpacities(int count)
    {
        using var target = new CpuRenderTarget(new PixelSize(8, 8));
        using var canvas = new ImmediateCanvas(target, RenderIntent.Preview);
        for (int i = 0; i < count; i++)
        {
            // Values no other test uses, so the shared filter cache misses each one.
            using (canvas.PushDirectOpacity(0.31f + i / 8192f))
            {
                canvas.DrawRectangle(new Rect(0, 0, 8, 8), Brushes.Resource.White, null);
            }
        }
    }

    private static SKRuntimeEffect CreateShaderEffect(string source)
        => SKRuntimeEffect.CreateShader(source, out string? errors) ?? throw new InvalidOperationException(errors);

    private static SKColor Draw(Action<SKPaint> configure)
    {
        var info = new SKImageInfo(4, 4, SKColorType.Rgba8888, SKAlphaType.Premul);
        using SKSurface surface = SKSurface.Create(info);
        using (var paint = new SKPaint())
        {
            configure(paint);
            paint.Color = SKColors.White;
            surface.Canvas.DrawPaint(paint);
        }

        using var bitmap = new SKBitmap(info);
        Assert.That(surface.ReadPixels(info, bitmap.GetPixels(), info.RowBytes, 0, 0), Is.True);
        return bitmap.GetPixel(2, 2);
    }

    private static void AssertPixel(SKColor actual, byte red, byte green, byte blue)
    {
        Assert.That(
            new[] { actual.Red, actual.Green, actual.Blue, actual.Alpha },
            Is.EqualTo(new[] { red, green, blue, (byte)255 }).Within(1),
            $"drew {actual}");
    }

    // Where the allocator hands out freed memory as it was, a uniform that nobody sets had what was there before (#6744).
    [Test]
    public void A_uniform_of_a_builder_is_zero_until_it_is_set()
    {
        using SKSLShader shader = SKSLShader.Create("uniform float4 a, b, c, d; half4 main(float2 p) { return half4(a + b + c + d); }");
        for (int i = 0; i < 64; i++)
        {
            using (SKData used = SKData.Create(64))
                used.Span.Fill(0xFF);

            using SKSLShaderBuilder builder = shader.CreateBuilder();
            using SKData data = builder.Uniforms.ToData();
            Assert.That(data.ToArray(), Is.EqualTo(new byte[64]));
        }
    }
}
