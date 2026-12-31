using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Backend.Vulkan;
using Beutl.Graphics.Shaders;
using Beutl.Language;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.GLSLScriptEffect), ResourceType = typeof(GraphicsStrings))]
public sealed partial class GLSLScriptEffect : FilterEffect, IScriptCompilableEffect
{
    private static readonly ILogger s_logger = Log.CreateLogger<GLSLScriptEffect>();

    public GLSLScriptEffect()
    {
        ScanProperties<GLSLScriptEffect>();
    }

    [Display(Name = nameof(GraphicsStrings.Script), ResourceType = typeof(GraphicsStrings))]
    [DataType(CustomDataTypes.Code)]
    public IExpressionProperty<string> FragmentShader { get; } = Property.CreateExpression(GetDefaultShader());

    [Display(Name = nameof(GraphicsStrings.ScriptParameters), ResourceType = typeof(GraphicsStrings))]
    [ScriptParameters(ScriptLanguage.Glsl)]
    public IListProperty<ScriptParameter> Parameters { get; } = Property.CreateList<ScriptParameter>();

    private static string GetDefaultShader()
    {
        return """
               #version 450

               layout(location = 0) in vec2 fragCoord; // 0.0 - 1.0
               layout(location = 0) out vec4 outColor;

               layout(set = 0, binding = 0) uniform sampler2D srcTexture;

               layout(push_constant) uniform PushConstants {
                   float progress;   // 0.0 - 1.0
                   float duration;   // seconds
                   float time;       // seconds
                   float width;      // render target width (device px)
                   float height;     // render target height (device px)
                   float scale;      // working scale w (1.0 = unscaled); multiply absolute-px literals by this
                   // What follows has the value of the parameter with its name:
                   // float for a number, vec4 for a color, vec2 for a point, bool or float for a yes or no.
               } pc;

               void main() {
                   vec4 c = texture(srcTexture, fragCoord);
                   outColor = c;
               }
               """;
    }

    // Checks the script exactly as the effect prepares it, so a script reported as compiled also runs.
    public ScriptCompilationResult ValidateScript(string script)
    {
        if (string.IsNullOrWhiteSpace(script))
            return ScriptCompilationResult.Compiled;

        VulkanShaderCompiler compiler;
        try
        {
            compiler = new VulkanShaderCompiler();
        }
        catch (Exception)
        {
            // Without shaderc the script cannot be checked at all, which is not the script's failure.
            return ScriptCompilationResult.Unavailable;
        }

        try
        {
            using (compiler)
            {
                _ = PrepareProgram(script, compiler);
            }

            return ScriptCompilationResult.Compiled;
        }
        catch (Exception ex)
        {
            return ScriptCompilationResult.Fail(ex.Message);
        }
    }

    private static readonly ShaderProgram s_alignDepthProgram = ShaderProgram.Fullscreen(new ShaderSource("""
        #version 450
        layout(binding = 0) uniform sampler2D sceneDepth;
        layout(binding = 1, std140) uniform DepthFrame { vec4 logical; vec4 raster; vec4 size; } depthFrame;
        layout(binding = 2, std140) uniform Destination { vec4 logical; vec4 raster; vec4 size; } dst;
        layout(location = 0) out float outDepth;

        void main() {
            vec2 position = dst.raster.xy + gl_FragCoord.xy / dst.size.z;
            vec2 uv = (position - depthFrame.raster.xy) / depthFrame.raster.zw;
            if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0) {
                outDepth = 0.0;
                return;
            }
            outDepth = texture(sceneDepth, uv).r;
        }
        """));

    // A script that is ready to run. ConstantsSize is that of its push constants, and Parameters are those of them that are not
    // the effect's own.
    internal sealed record PreparedProgram(
        ShaderProgram Program, bool UsesDepth, int ConstantsSize, ImmutableArray<ShaderValueLayout> Parameters);

    // Compiles every stage of the fullscreen program and checks it against the pass that binds it.
    private static PreparedProgram PrepareProgram(string script, VulkanShaderCompiler compiler)
    {
        var program = ShaderProgram.Fullscreen(new ShaderSource(script));
        var interfaces = program.Stages.ToDictionary(pair => pair.Key,
            pair => new ShaderInterface(compiler.CompileToSpirv(pair.Value.Text, pair.Key), pair.Key));
        bool usesDepth = interfaces.TryGetValue(ShaderStage.Fragment, out ShaderInterface? fragment)
            && fragment.Bindings.Any(static b => b.Slot == 1 && b.Type == DescriptorType.CombinedImageSampler);
        int ownSize = Unsafe.SizeOf<PushConstants>();
        int constantsSize = Math.Max(ownSize, fragment?.PushConstantSize ?? 0);
        ShaderInterface.ValidateProgram(interfaces, CreateGraph(program, new byte[constantsSize], usesDepth).Passes[^1]);
        // Only code that keeps its names tells them.
        ImmutableArray<ShaderValueLayout> parameters = constantsSize == ownSize
            ? []
            : [.. ShaderAuthoringInterface.Read(ShaderAuthoringInterface.CompileSpirv(new ShaderSource(script), ShaderStage.Fragment), ShaderStage.Fragment)
                .PushConstants.Where(constant => constant.Offset >= ownSize)];
        return new PreparedProgram(program, usesDepth, constantsSize, parameters);
    }

    private static ShaderGraphDescription CreateGraph(ShaderProgram program, byte[] constants, bool usesDepth)
        => ShaderGraphBuilder.Build((Program: program, Constants: constants, UsesDepth: usesDepth), static (graph, state) =>
        {
            ShaderImage output = graph.Image2D("script", graph.Source);
            output.RasterSource = graph.Source;
            ShaderImage? alignedDepth = null;
            if (state.UsesDepth)
            {
                ShaderImage sceneDepth = graph.SceneDepth();
                alignedDepth = graph.Image2D("script-depth", graph.Source, TextureFormat.R32Float);
                alignedDepth.RasterSource = graph.Source;
                graph.Fullscreen("align-depth", s_alignDepthProgram, pass =>
                {
                    pass.SampledImage(0, sceneDepth, SamplerState.NearestTransparent);
                    pass.ImageParameters(1, sceneDepth);
                    pass.ImageParameters(2, alignedDepth);
                    pass.ColorAttachment(0, alignedDepth);
                });
            }

            graph.Fullscreen("script", state.Program, pass =>
            {
                pass.SampledImage(0, graph.Source, SamplerState.LinearClamp);
                if (alignedDepth is not null)
                    pass.SampledImage(1, alignedDepth, SamplerState.NearestClamp);
                pass.ColorAttachment(0, output);
                pass.PushConstants((ReadOnlySpan<byte>)state.Constants);
                pass.ImageSizeConstants(output, 12);
            });
            return graph.Output(output);
        });

    // Field order must match the GLSL `layout(push_constant)` block.
    // Total size must stay within VulkanPipeline3D's 128-byte push-constant range.
    [StructLayout(LayoutKind.Sequential)]
    private struct PushConstants
    {
        public float Progress;
        public float Duration;
        public float Time;
        public float Width;
        public float Height;
        public float Scale;
    }

    public new partial class Resource
    {
        internal PreparedProgram? _program;
        private string? _recordedShader;

        private ScriptTimeline _timeline;

        public float Progress => _timeline.Progress;

        public float Duration => _timeline.Duration;

        public float Time => _timeline.Time;

        partial void PostReconcile(GLSLScriptEffect obj, CompositionContext context)
        {
            if (_timeline.Update(obj, context))
            {
                Version++;
            }

            if (_recordedShader != FragmentShader)
            {
                _recordedShader = null;
                _program = null;
                if (string.IsNullOrWhiteSpace(FragmentShader))
                {
                    _recordedShader = FragmentShader;
                    return;
                }
                try
                {
                    using var compiler = new VulkanShaderCompiler();
                    _recordedShader = FragmentShader;
                    _program = PrepareProgram(FragmentShader, compiler);
                    Version++; // A successful retry must invalidate an already recorded pass-through.
                }
                catch (Exception ex)
                {
                    // Keep user-script preparation failures local, including unsupported reflection expressions.
                    // Cache only after compiler initialization succeeds; renderer pipeline/execution errors remain visible.
                    s_logger.LogError(ex, "Failed to prepare the GLSL script; the effect is inactive.");
                }
            }
        }

        protected override void ApplyTo(FilterEffectContext context)
        {
            if (_program is not { } program)
                return;

            byte[] constants = new byte[program.ConstantsSize];
            MemoryMarshal.Write(constants, new PushConstants { Progress = Progress, Duration = Duration, Time = Time });
            foreach (ShaderValueLayout layout in program.Parameters)
                WriteParameter(constants, layout);
            context.ShaderGraph(CreateGraph(program.Program, constants, program.UsesDepth));
        }

        // A constant without a parameter for it stays zero.
        private void WriteParameter(Span<byte> constants, ShaderValueLayout layout)
        {
            if (layout is not { BitWidth: 32, Columns: 1, ArrayLength: 0 }
                || ScriptParameterUniforms.Find(Parameters, layout.Name, layout.Rows) is not { } values)
            {
                return;
            }

            Span<byte> target = constants[layout.Offset..];
            if (layout.ScalarKind == ShaderScalarKind.FloatingPoint)
                MemoryMarshal.AsBytes(values.AsSpan()).CopyTo(target);
            else if (layout is { Rows: 1, ScalarKind: not ShaderScalarKind.Aggregate })
                MemoryMarshal.Write(target, (int)MathF.Round(values[0]));
        }
    }
}
