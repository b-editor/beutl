using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Media;
using Beutl.Media.Pixel;
using Beutl.UnitTests.Engine.Graphics.Backend;
using static Beutl.UnitTests.Engine.Graphics.Rendering.Golden.GoldenImageHarness;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

// Custom-shader scale-uniform tests: SKSL iScale, GLSL Width/Height (device px), and GLSL `scale` push constant.
[NonParallelizable]
[TestFixture]
public class ShaderScaleUniformTests
{
    private static readonly PixelSize Frame = new(200, 200);

    // ---- (a) scale-unaware SKSL: a pure UV expression, independent of device density. ----
    private const string SkslUvScript =
        """
        uniform shader src;
        uniform float2 iResolution;

        half4 main(float2 fragCoord) {
            half4 c = src.eval(fragCoord);
            float2 uv = fragCoord / iResolution;
            if (uv.y < 0.5) {
                return half4(1.0, 0.0, 0.0, 1.0);
            }
            return c;
        }
        """;

    private static FilterEffect MakeSkslUvEffect()
    {
        var e = new SKSLScriptEffect();
        e.Script.Value = SkslUvScript;
        return e;
    }

    [Test]
    public void Sksl_ScaleUnaware_ScaleOne_IsDeterministicByteIdentical()
    {
        Assert.That(new SKSLScriptEffect().ValidateScript(SkslUvScript).Error, Is.Null, "UV SKSL must compile");

        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using Drawable.Resource aResource = RotatedRect(MakeSkslUvEffect);
            using Bitmap a = GoldenImageHarness.RenderAtScale(aResource, Frame, 1f);
            using Drawable.Resource bResource = RotatedRect(MakeSkslUvEffect);
            using Bitmap b = GoldenImageHarness.RenderAtScale(bResource, Frame, 1f);
            GoldenImageHarness.AssertByteIdentical(a, b);
        });
    }

    // Vacuity guard: the UV shader must actually change the render.
    [Test]
    public void Sksl_ScaleUnaware_ChangesRender()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using Drawable.Resource shadedResource = RotatedRect(MakeSkslUvEffect);
            using Bitmap shaded = GoldenImageHarness.RenderAtScale(shadedResource, Frame, 1f);
            using Drawable.Resource plainResource = RotatedRect(() => new FilterEffectGroup());
            using Bitmap plain = GoldenImageHarness.RenderAtScale(
                plainResource, Frame, 1f);
            double ssim = ImageMetrics.Ssim(shaded, plain);
            TestContext.WriteLine($"[Sksl UV guard] shaded vs plain SSIM={ssim:F4}");
            Assert.That(ssim, Is.LessThan(0.99),
                "UV SKSL did not change the render — likely failed to compile, making the byte-identity test vacuous");
        });
    }

    // ---- (b) scale-aware SKSL reading iScale at reduced scale (s_out=0.5). ----
    private const string SkslDiscScript =
        """
        uniform shader src;
        uniform float2 iResolution;
        uniform float iScale;

        half4 main(float2 fragCoord) {
            half4 c = src.eval(fragCoord);
            float2 center = iResolution * 0.5;
            float radius = 28.0 * iScale;
            if (length(fragCoord - center) <= radius) {
                return half4(0.0, 1.0, 0.0, 1.0);
            }
            return c;
        }
        """;

    private static FilterEffect MakeSkslDiscEffect()
    {
        var e = new SKSLScriptEffect();
        e.Script.Value = SkslDiscScript;
        return e;
    }

    [Test]
    public void Sksl_iScaleAware_ReducedScale_MatchesReference()
    {
        Assert.That(new SKSLScriptEffect().ValidateScript(SkslDiscScript).Error, Is.Null, "iScale disc SKSL must compile");

        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using Drawable.Resource fullResource = RotatedRect(MakeSkslDiscEffect);
            using Bitmap full = GoldenImageHarness.RenderAtScale(fullResource, Frame, 1f);
            using Drawable.Resource halfResource = RotatedRect(MakeSkslDiscEffect);
            using Bitmap half = GoldenImageHarness.RenderAtScale(halfResource, Frame, 0.5f);
            // Upscales the 0.5 render and compares it against the 1.0 reference with the exact-effect golden
            // thresholds: the iScale-shrunk disc must occupy the same logical region.
            GoldenImageHarness.AssertReducedScaleExact(full, half);
        });
    }

    // ---- (c) GLSL anchored to device-px Width/Height. Border of fixed logical thickness (10 px). ----
    private const string GlslDevicePxBorder =
        """
        #version 450
        layout(location = 0) in vec2 fragCoord;     // normalized 0..1
        layout(location = 0) out vec4 outColor;
        layout(set = 0, binding = 0) uniform sampler2D srcTexture;
        layout(push_constant) uniform PushConstants {
            float progress;
            float duration;
            float time;
            float width;    // device px (= ceil(logicalBounds.W * w))
            float height;   // device px
        } pc;

        void main() {
            vec4 c = texture(srcTexture, fragCoord);
            vec2 devCoord = fragCoord * vec2(pc.width, pc.height);
            float w = pc.width / 200.0;         // working scale from device size vs the 200-logical-px frame
            float border = 10.0 * w;            // 10 LOGICAL px -> device px
            if (devCoord.x < border || devCoord.y < border ||
                devCoord.x >= pc.width - border || devCoord.y >= pc.height - border) {
                outColor = vec4(1.0, 0.0, 0.0, 1.0);
            } else {
                outColor = c;
            }
        }
        """;

    private static FilterEffect MakeGlslBorderEffect()
    {
        var e = new GLSLScriptEffect();
        e.FragmentShader.Value = GlslDevicePxBorder;
        return e;
    }

    // Vacuity guard: the GLSL shader must compile AND visibly change the render, so the parity test below is
    // not passing on a silent no-op.
    [Test]
    public void Glsl_DevicePx_CompilesAndApplies()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            Assert.That(new GLSLScriptEffect().ValidateScript(GlslDevicePxBorder).Error, Is.Null, "GLSL border must compile");

            using Drawable.Resource borderedResource = RotatedRect(MakeGlslBorderEffect);
            using Bitmap bordered = GoldenImageHarness.RenderAtScale(borderedResource, Frame, 1f);
            using Drawable.Resource plainResource = RotatedRect(() => new FilterEffectGroup());
            using Bitmap plain = GoldenImageHarness.RenderAtScale(
                plainResource, Frame, 1f);
            double ssim = ImageMetrics.Ssim(bordered, plain);
            TestContext.WriteLine($"[GLSL guard] bordered vs plain SSIM={ssim:F4}");
            Assert.That(ssim, Is.LessThan(0.99),
                "GLSL border did not change the render — the shader likely failed to compile/apply");
        });
    }

    [Test]
    public void Glsl_DevicePx_Supersampled_KeepsLogicalAppearance()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using Drawable.Resource r1Resource = RotatedRect(MakeGlslBorderEffect);
            using Bitmap r1 = GoldenImageHarness.RenderAtScale(r1Resource, Frame, 1f);
            using Drawable.Resource hiResource = RotatedRect(MakeGlslBorderEffect);
            using Bitmap hi = GoldenImageHarness.RenderAtScale(hiResource, Frame, 2f);
            using Bitmap delivered = GoldenImageHarness.MitchellResampleTo(hi, Frame);

            string? nonFinite = ImageMetrics.FirstNonFinite(("1:1", r1), ("2x", hi), ("2x-delivered", delivered));
            Assert.That(nonFinite, Is.Null, $"non-finite GLSL render: {nonFinite}");

            double ssim = ImageMetrics.Ssim(r1, delivered);
            TestContext.WriteLine($"[GLSL device-px border] 2x-delivered vs 1:1 SSIM={ssim:F4}");
            Assert.That(ssim, Is.GreaterThan(0.95),
                "supersampled GLSL border diverged from 1:1 — Width/Height did not carry device px (× w)");
        });
    }

    // ---- (d)/(e) scale-aware GLSL reading the `scale` push constant (GLSL analogue of SKSL iScale disc). ----
    private const string GlslScaleDisc =
        """
        #version 450
        layout(location = 0) in vec2 fragCoord;     // normalized 0..1
        layout(location = 0) out vec4 outColor;
        layout(set = 0, binding = 0) uniform sampler2D srcTexture;
        layout(push_constant) uniform PushConstants {
            float progress;
            float duration;
            float time;
            float width;    // device px
            float height;   // device px
            float scale;    // working scale w
        } pc;

        void main() {
            vec4 c = texture(srcTexture, fragCoord);
            vec2 devCoord = fragCoord * vec2(pc.width, pc.height);
            vec2 center = vec2(pc.width, pc.height) * 0.5;
            float radius = 28.0 * pc.scale;          // 28 LOGICAL px -> device px via the scale uniform
            if (length(devCoord - center) <= radius) {
                outColor = vec4(0.0, 1.0, 0.0, 1.0);
            } else {
                outColor = c;
            }
        }
        """;

    private static FilterEffect MakeGlslScaleDiscEffect()
    {
        var e = new GLSLScriptEffect();
        e.FragmentShader.Value = GlslScaleDisc;
        return e;
    }

    // Vacuity guard: the scale-aware GLSL shader must compile AND visibly change the render, so the parity
    // test below is not passing on a silent no-op.
    [Test]
    public void Glsl_ScaleAware_CompilesAndApplies()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            Assert.That(new GLSLScriptEffect().ValidateScript(GlslScaleDisc).Error, Is.Null, "scale-aware GLSL must compile");

            using Drawable.Resource discResource = RotatedRect(MakeGlslScaleDiscEffect);
            using Bitmap disc = GoldenImageHarness.RenderAtScale(discResource, Frame, 1f);
            using Drawable.Resource plainResource = RotatedRect(() => new FilterEffectGroup());
            using Bitmap plain = GoldenImageHarness.RenderAtScale(
                plainResource, Frame, 1f);
            double ssim = ImageMetrics.Ssim(disc, plain);
            TestContext.WriteLine($"[GLSL scale guard] disc vs plain SSIM={ssim:F4}");
            Assert.That(ssim, Is.LessThan(0.99),
                "scale-aware GLSL disc did not change the render — the shader likely failed to compile/apply");
        });
    }

    [Test]
    public void Glsl_ScaleAware_ReducedScale_MatchesReference()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using Drawable.Resource fullResource = RotatedRect(MakeGlslScaleDiscEffect);
            using Bitmap full = GoldenImageHarness.RenderAtScale(fullResource, Frame, 1f);
            using Drawable.Resource halfResource = RotatedRect(MakeGlslScaleDiscEffect);
            using Bitmap half = GoldenImageHarness.RenderAtScale(halfResource, Frame, 0.5f);
            // The `scale`-shrunk disc must occupy the same logical region: upscale the 0.5 render and assert it
            // matches the 1.0 reference within SSIM/MAE.
            GoldenImageHarness.AssertReducedScaleExact(full, half);
        });
    }

    // The second script declares two uniforms at once, which only the drawing without a declared shader takes.
    private const string SkslParameterUniforms =
        """
        uniform int count;
        uniform float isOn;
        uniform float2 at;
        uniform half4 ink;
        uniform float missing;
        """;

    private const string SkslParameterMain =
        "half4 main(float2 fragCoord) { return half4(ink.r, level * float(count), (at.x + at.y) * isOn + missing, 1.0); }";

    private const string GlslParameterScript =
        """
        #version 450
        layout(location = 0) out vec4 outColor;
        layout(push_constant) uniform PushConstants {
            float progress; float duration; float time; float width; float height; float scale;
            float level; int count; bool isOn; vec2 at; vec4 ink; float missing;
        } pc;
        void main() { outColor = vec4(pc.ink.r, pc.level * float(pc.count), (pc.at.x + pc.at.y) * float(pc.isOn) + pc.missing, 1.0); }
        """;

    [TestCase(typeof(SKSLScriptEffect), "uniform float level;\n" + SkslParameterUniforms + "\n" + SkslParameterMain)]
    [TestCase(typeof(SKSLScriptEffect), "uniform float other, level;\n" + SkslParameterUniforms + "\n" + SkslParameterMain)]
    [TestCase(typeof(GLSLScriptEffect), GlslParameterScript)]
    public void A_shader_takes_the_values_of_the_parameters_with_its_names(Type type, string script)
    {
        var effect = (FilterEffect)Activator.CreateInstance(type)!;
        var level = new NumberScriptParameter { Name = { Value = "level" }, Value = { Value = 0.5f } };
        var isOn = new BooleanScriptParameter { Name = { Value = "isOn" }, Value = { Value = true } };
        IListProperty<ScriptParameter> parameters = effect.Properties.OfType<IListProperty<ScriptParameter>>().Single();
        parameters.AddRange(
        [
            // A shader cannot take it, so the next one with the name counts.
            new TextScriptParameter { Name = { Value = "level" }, Value = { Value = "text" } },
            level,
            new NumberScriptParameter { Name = { Value = "count" }, Value = { Value = 2 } },
            isOn,
            new PointScriptParameter { Name = { Value = "at" }, Value = { Value = new Point(0.25f, 0.75f) } },
            new ColorScriptParameter { Name = { Value = "ink" }, Value = { Value = Color.FromRgb(128, 0, 0) } },
        ]);
        effect.Properties.OfType<IExpressionProperty<string>>().Single().Value = script;
        Assert.That(((IScriptCompilableEffect)effect).ValidateScript(script).Error, Is.Null);

        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            Assert.That(RenderCenter(effect), Is.EqualTo(Color.FromRgb(128, 255, 255)));
            level.Value.Value = 0;
            isOn.Value.Value = false;
            Assert.That(RenderCenter(effect), Is.EqualTo(Color.FromRgb(128, 0, 0)));
        });
    }

    [Test]
    public void A_callback_of_a_CSharp_script_that_misses_a_parameter_does_not_take_the_frame_away()
    {
        var effect = new CSharpScriptEffect
        {
            Script =
            {
                Value = """
                    Context.CustomEffect(0, (_, execution) =>
                    {
                        if (GetNumber("missing") != 0 || GetText("missing") != "" || GetImage("missing") != null)
                            throw new Exception();
                    });
                    """,
            },
        };

        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(
            () => Assert.That(RenderCenter(effect), Is.EqualTo(RenderCenter(new FilterEffectGroup()))));
    }

    private static Color RenderCenter(FilterEffect effect)
    {
        using Drawable.Resource resource = RotatedRect(() => effect);
        using Bitmap bitmap = RenderAtScale(resource, Frame, 1f);
        using Bitmap encoded = bitmap.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
        Bgra8888 pixel = encoded.GetRow<Bgra8888>(Frame.Height / 2)[Frame.Width / 2];
        return Color.FromArgb(pixel.A, pixel.R, pixel.G, pixel.B);
    }
}
