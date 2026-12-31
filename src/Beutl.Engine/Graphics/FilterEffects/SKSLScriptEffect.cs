using System.ComponentModel.DataAnnotations;
using System.Numerics;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Beutl.Language;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

using SkiaSharp;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(GraphicsStrings.SKSLScriptEffect), ResourceType = typeof(GraphicsStrings))]
public sealed partial class SKSLScriptEffect : FilterEffect, IScriptCompilableEffect
{
    private static readonly ILogger s_logger = Log.CreateLogger<SKSLScriptEffect>();

    // What the effect gives every script, before any parameter.
    private static readonly HashSet<string> s_ownUniforms =
        ["progress", "duration", "time", "width", "height", "iResolution", "iScale", "iTime"];

    public SKSLScriptEffect()
    {
        ScanProperties<SKSLScriptEffect>();
    }

    [Display(Name = nameof(GraphicsStrings.Script), ResourceType = typeof(GraphicsStrings))]
    [DataType(CustomDataTypes.Code)]
    public IExpressionProperty<string> Script { get; } = Property.CreateExpression(GetDefaultScript());

    [Display(Name = nameof(GraphicsStrings.ScriptParameters), ResourceType = typeof(GraphicsStrings))]
    [ScriptParameters(ScriptLanguage.Sksl)]
    public IListProperty<ScriptParameter> Parameters { get; } = Property.CreateList<ScriptParameter>();

    private static string GetDefaultScript()
    {
        return """
               uniform shader src;
               uniform float progress;  // 0.0 - 1.0
               uniform float duration;  // seconds
               uniform float time;      // seconds
               uniform float width;     // render target width (device px)
               uniform float height;    // render target height (device px)
               // Also available:
               // uniform float2 iResolution;  // (width, height) in device px
               // uniform float  iScale;       // working density (device px per logical px)
               // uniform float  iTime;
               // A uniform with the name of a parameter has its value:
               // float for a number, half4 for a color, float2 for a point, float (1 or 0) for a yes or no.

               half4 main(float2 fragCoord) {
                   half4 c = src.eval(fragCoord);
                   return c;
               }
               """;
    }

    public ScriptCompilationResult ValidateScript(string script)
    {
        if (string.IsNullOrWhiteSpace(script))
            return ScriptCompilationResult.Compiled;

        string? declarativeError = null;
        if (SkslSource.HasCurrentPixelEntryPoint(script))
        {
            try
            {
                var source = new SkslSource(script, ShaderDescriptionKind.CurrentPixel);
                ValidateDeclarativeUniforms(source, ShaderDescriptionKind.CurrentPixel);
                using SKRuntimeEffect? currentPixelEffect = SKRuntimeEffect.CreateShader(
                    CreateCurrentPixelProgram(source),
                    out declarativeError);
                if (currentPixelEffect is not null && string.IsNullOrEmpty(declarativeError))
                    return ScriptCompilationResult.Compiled;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                declarativeError = ex.Message;
            }
        }

        try
        {
            using var effect = SKRuntimeEffect.CreateShader(script, out string? errorText);
            if (effect is not null && string.IsNullOrEmpty(errorText))
                return ScriptCompilationResult.Compiled;

            return string.IsNullOrEmpty(declarativeError)
                ? ScriptCompilationResult.Fail(errorText ?? "Failed to compile SKSL script.")
                : ScriptCompilationResult.Fail(declarativeError);
        }
        catch (Exception ex)
        {
            return ScriptCompilationResult.Fail(declarativeError ?? ex.Message);
        }
    }

    private static void OnApplyTo(
        (float progress, float duration, float time, SKSLShader shader, (string Name, float[] Values, bool IsInteger)[] parameters) data,
        CustomFilterEffectContext c)
    {
        for (int i = 0; i < c.Targets.Count; i++)
        {
            EffectTarget effectTarget = c.Targets[i];
            EffectTarget output = c.CreateTargetLike(effectTarget);
            try
            {
                RenderTarget? outputRenderTarget = output.RenderTarget;
                if (outputRenderTarget is null || output.Placement.Scale.IsUnbounded)
                {
                    output.Dispose();
                    continue;
                }

                using SKSLShaderBuilder builder = data.shader.CreateBuilder();

                if (builder.Uniforms.Contains("progress"))
                    builder.Uniforms["progress"] = data.progress;
                if (builder.Uniforms.Contains("duration"))
                    builder.Uniforms["duration"] = data.duration;
                if (builder.Uniforms.Contains("time"))
                    builder.Uniforms["time"] = data.time;

                float w = output.Placement.Scale.Value;
                int deviceWidth = outputRenderTarget.Width;
                int deviceHeight = outputRenderTarget.Height;
                if (builder.Uniforms.Contains("width"))
                    builder.Uniforms["width"] = (float)deviceWidth;
                if (builder.Uniforms.Contains("height"))
                    builder.Uniforms["height"] = (float)deviceHeight;
                if (builder.Uniforms.Contains("iResolution"))
                    builder.Uniforms["iResolution"] = new SKPoint(deviceWidth, deviceHeight);
                if (builder.Uniforms.Contains("iScale"))
                    builder.Uniforms["iScale"] = w;
                if (builder.Uniforms.Contains("iTime"))
                    builder.Uniforms["iTime"] = data.time;

                foreach ((string name, float[] values, bool isInteger) in data.parameters)
                {
                    builder.Uniforms[name] = values switch
                    {
                        [var number] when isInteger => (int)MathF.Round(number),
                        [var number] => number,
                        _ => values,
                    };
                }

                if (builder.Children.Contains("src"))
                {
                    bool rendered = c.UseMappedInputShader(
                        effectTarget,
                        output,
                        (Builder: builder, Shader: data.shader, Context: c, Output: output),
                        static (state, mappedSource) =>
                        {
                            state.Builder.Children["src"] = mappedSource;
                            state.Shader.RenderToTarget(state.Context, state.Builder, state.Output);
                        },
                        SKShaderTileMode.Clamp,
                        SKShaderTileMode.Clamp);
                    if (!rendered)
                    {
                        output.Dispose();
                        continue;
                    }
                }
                else
                {
                    data.shader.RenderToTarget(c, builder, output);
                }

                c.Targets[i] = output;
            }
            catch
            {
                output.Dispose();
                throw;
            }
        }
    }

    public new partial class Resource
    {
        internal SKSLShader? _shader;
        internal SkslSource? _source;
        internal string? _compiledScript;
        internal string? _compileError;

        private ScriptTimeline _timeline;

        public float Progress => _timeline.Progress;

        public float Duration => _timeline.Duration;

        public float Time => _timeline.Time;

        partial void PostReconcile(SKSLScriptEffect obj, CompositionContext context)
        {
            if (_timeline.Update(obj, context))
            {
                Version++;
            }

            CompileScript(Script);
        }

        private void CompileScript(string script)
        {
            if (_compiledScript == script)
                return;

            _shader?.Dispose();
            _shader = null;
            _source = null;
            var prevError = _compileError;
            _compileError = null;
            _compiledScript = script;

            if (string.IsNullOrWhiteSpace(script))
                return;

            bool hasCurrentPixelEntryPoint = SkslSource.HasCurrentPixelEntryPoint(script);
            if (TryAdoptDeclarativeSource(script, hasCurrentPixelEntryPoint, out string? declarativeError))
                return;

            if (!SKSLShader.TryCreate(script, out _shader, out string? effectItemError))
            {
                SetCompileError(declarativeError ?? effectItemError, prevError);
                return;
            }

            // A valid effect-item program can remain here only when the stricter declarative source or binding contract
            // could not represent it.
        }

        /// <summary>
        /// Adopts <paramref name="script"/> as a declarative current-pixel or whole-source shader when it parses,
        /// binds and compiles as one.
        /// </summary>
        /// <param name="error">Why the declarative form was rejected, when it was.</param>
        private bool TryAdoptDeclarativeSource(string script, bool currentPixel, out string? error)
        {
            try
            {
                SkslSource source = currentPixel ? ParseCurrentPixelSource(script) : ParseWholeSource(script);
                // Building one description here settles the binding contract while a failure can still
                // fall back to the effect-item program, instead of during a recording that cannot.
                _ = CreateDescription(source, default);
                if (TryCompileProgram(currentPixel ? CreateCurrentPixelProgram(source) : source.Text, out error))
                {
                    _source = source;
                    return true;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                error = ex.Message;
            }

            return false;
        }

        private static SkslSource ParseCurrentPixelSource(string script)
        {
            var source = new SkslSource(script, ShaderDescriptionKind.CurrentPixel);
            ValidateDeclarativeUniforms(source, ShaderDescriptionKind.CurrentPixel);
            return source;
        }

        private static SkslSource ParseWholeSource(string script)
        {
            string declarativeSource = SkslSource.HasUniformDeclaration(script, "src")
                ? script
                : "uniform shader src;\n" + script;
            var source = new SkslSource(declarativeSource, ShaderDescriptionKind.WholeSource);

            ValidateDeclarativeUniforms(source, ShaderDescriptionKind.WholeSource);
            return source;
        }

        internal static ShaderDescription CreateDescription(SkslSource source, ScriptUniformState state)
            => source.Kind == ShaderDescriptionKind.WholeSource
                ? ShaderDescription.WholeSource(
                    source,
                    // A script that samples src only where it draws needs no more of its input than of its output.
                    source.ReadsSourceOnlyAtEntryCoordinate
                        ? RenderBoundsContract.Identity
                        : RenderBoundsContract.FullInput,
                    builder => BindUniforms(builder, source, state, isWholeSource: true),
                    SKShaderTileMode.Clamp,
                    hitTest: RenderHitTestContract.OutputBounds)
                : ShaderDescription.CurrentPixel(
                    source,
                    builder => BindUniforms(builder, source, state, isWholeSource: false),
                    hitTest: RenderHitTestContract.OutputBounds);

        private static void BindUniforms(
            ShaderBindingBuilder builder,
            SkslSource source,
            ScriptUniformState state,
            bool isWholeSource)
        {
            foreach ((string name, SkslUniformDeclaration declaration) in source.Uniforms)
            {
                if (isWholeSource && name == "src" && declaration.IsShader)
                    continue;

                switch (name)
                {
                    case "progress":
                        builder.Uniform(name, state.Progress);
                        break;
                    case "duration":
                        builder.Uniform(name, state.Duration);
                        break;
                    case "time":
                    case "iTime":
                        builder.Uniform(name, state.Time);
                        break;
                    case "width":
                        builder.Uniform(name, 0f, BindWidth);
                        break;
                    case "height":
                        builder.Uniform(name, 0f, BindHeight);
                        break;
                    case "iResolution":
                        builder.Uniform(name, default(Vector2), BindResolution);
                        break;
                    case "iScale":
                        builder.Uniform(name, 0f, BindScale);
                        break;
                    default:
                        if (FindParameter(state.Parameters ?? [], name, declaration) is { } values)
                            BindParameter(builder, name, declaration, values);
                        else
                            BindZero(builder, name, declaration);
                        break;
                }
            }
        }

        private static void BindWidth(ShaderUniformWriter writer, float _, ShaderExecutionContext context)
            => writer.Set((float)context.SemanticOutputSize.Width);

        private static void BindHeight(ShaderUniformWriter writer, float _, ShaderExecutionContext context)
            => writer.Set((float)context.SemanticOutputSize.Height);

        private static void BindResolution(ShaderUniformWriter writer, Vector2 _, ShaderExecutionContext context)
            => writer.Set(new Vector2(context.SemanticOutputSize.Width, context.SemanticOutputSize.Height));

        private static void BindScale(ShaderUniformWriter writer, float _, ShaderExecutionContext context)
            => writer.Set(context.OutputPlacement.Scale.Value);

        private void SetCompileError(string? error, string? previousError)
        {
            _compileError = error ?? "Failed to compile SKSL script.";
            if (previousError != _compileError)
                s_logger.LogError("Failed to compile SKSL script: {Error}", _compileError);
        }

        partial void PostDispose(bool disposing)
        {
            _shader?.Dispose();
            _shader = null;
            _source = null;
            _compileError = null;
        }

        private static void BindZero(
            ShaderBindingBuilder builder,
            string name,
            SkslUniformDeclaration declaration)
        {
            (ZeroBindingKind kind, int componentCount) = GetZeroBindingKind(declaration);
            switch (kind)
            {
                case ZeroBindingKind.FloatingPoint:
                    builder.Uniform(name, new float[componentCount]);
                    break;
                case ZeroBindingKind.Integer:
                    builder.Uniform(name, 0);
                    break;
                case ZeroBindingKind.Boolean:
                    builder.Uniform(name, false);
                    break;
                default:
                    throw new InvalidOperationException("The zero-binding kind is invalid.");
            }
        }

        private static void BindParameter(
            ShaderBindingBuilder builder, string name, SkslUniformDeclaration declaration, float[] values)
        {
            switch (declaration.Type)
            {
                case "int":
                    builder.Uniform(name, (int)MathF.Round(values[0]));
                    break;
                case "bool":
                    builder.Uniform(name, values[0] != 0);
                    break;
                default:
                    builder.Uniform(name, values);
                    break;
            }
        }

        // Parameters is null while only the source is checked.
        internal readonly record struct ScriptUniformState(
            float Progress, float Duration, float Time, IReadOnlyList<ScriptParameter.Resource>? Parameters);

        // Those that the script has a uniform for. It runs later, when the parameters may hold what another frame shows.
        private (string, float[], bool)[] CopyParameters()
        {
            var copied = new List<(string, float[], bool)>();
            foreach ((string name, SkslUniformDeclaration declaration) in SkslSource.FindUniforms(_compiledScript!))
            {
                if (!s_ownUniforms.Contains(name) && FindParameter(Parameters, name, declaration) is { } values)
                    copied.Add((name, values, declaration.Type is "int" or "bool"));
            }

            return [.. copied];
        }

        protected override void ApplyTo(FilterEffectContext context)
        {
            if (_source is { } source)
            {
                context.Shader(Resource.CreateDescription(
                    source,
                    new Resource.ScriptUniformState(Progress, Duration, Time, Parameters)));
                return;
            }

            if (_shader is not null)
            {
                context.CustomEffect(
                    (Resource: Progress, duration: Duration, time: Time, shader: _shader, parameters: CopyParameters()),
                    OnApplyTo,
                    static (_, r) => r);
            }
        }
    }

    // The numbers that a uniform takes from the parameter with its name, or null.
    private static float[]? FindParameter(
        IReadOnlyList<ScriptParameter.Resource> parameters, string name, SkslUniformDeclaration declaration)
    {
        int count = declaration.ArrayExtent is not null ? 0 : declaration.Type switch
        {
            "float" or "half" or "int" or "bool" => 1,
            "float2" or "half2" or "vec2" => 2,
            "float3" or "half3" or "vec3" => 3,
            "float4" or "half4" or "vec4" => 4,
            _ => 0,
        };
        return ScriptParameterUniforms.Find(parameters, name, count);
    }

    private static void ValidateDeclarativeUniforms(SkslSource source, ShaderDescriptionKind kind)
    {
        foreach ((string name, SkslUniformDeclaration declaration) in source.Uniforms)
        {
            if (kind == ShaderDescriptionKind.WholeSource && name == "src" && declaration.IsShader)
                continue;

            switch (name)
            {
                case "progress":
                case "duration":
                case "time":
                case "width":
                case "height":
                case "iScale":
                case "iTime":
                    if (declaration.ArrayExtent is not null || declaration.Type is not ("float" or "half"))
                        throw new InvalidOperationException($"Uniform '{name}' must be a floating-point scalar.");
                    break;
                case "iResolution":
                    if (declaration.ArrayExtent is not null || declaration.Type is not ("float2" or "half2"))
                        throw new InvalidOperationException("Uniform 'iResolution' must be a floating-point vector2.");
                    break;
                default:
                    _ = GetZeroBindingKind(declaration);
                    break;
            }
        }
    }

    private static (ZeroBindingKind Kind, int ComponentCount) GetZeroBindingKind(
        SkslUniformDeclaration declaration)
    {
        int componentCount = declaration.Type switch
        {
            "float" or "half" => 1,
            "float2" or "half2" => 2,
            "float3" or "half3" => 3,
            "float4" or "half4" => 4,
            "float2x2" or "half2x2" or "mat2" => 4,
            "float3x3" or "half3x3" or "mat3" => 9,
            "float4x4" or "half4x4" or "mat4" => 16,
            _ => 0,
        };
        if (componentCount > 0)
        {
            return (
                ZeroBindingKind.FloatingPoint,
                checked(componentCount * (declaration.ArrayExtent ?? 1)));
        }

        if (declaration.ArrayExtent is null && declaration.Type == "int")
            return (ZeroBindingKind.Integer, 1);
        if (declaration.ArrayExtent is null && declaration.Type == "bool")
            return (ZeroBindingKind.Boolean, 1);

        throw new InvalidOperationException(
            $"Uniform type '{declaration.Type}' does not have a canonical declarative zero value.");
    }

    private static bool TryCompileProgram(string source, out string? errorText)
    {
        if (!SKSLShader.TryCreate(source, out SKSLShader? shader, out errorText))
            return false;

        shader!.Dispose();
        return true;
    }

    private static string CreateCurrentPixelProgram(SkslSource source)
        => SkslSource.CreateStandaloneCurrentPixelProgram(source.Text);

    private enum ZeroBindingKind : byte
    {
        FloatingPoint,
        Integer,
        Boolean,
    }
}
