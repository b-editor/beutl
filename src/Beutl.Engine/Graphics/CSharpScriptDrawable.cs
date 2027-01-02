using System.ComponentModel.DataAnnotations;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Scripting;
using Beutl.Serialization;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Graphics;

[Display(Name = nameof(GraphicsStrings.CSharpScriptDrawable), ResourceType = typeof(GraphicsStrings))]
public sealed partial class CSharpScriptDrawable : Drawable, IScriptCompilable
{
    private static ILogger? s_logger;
    private static ILogger Logger => Log.GetLoggerOnceConfigured(ref s_logger, typeof(CSharpScriptDrawable));

    private static readonly ScriptOptions s_scriptOptions = ScriptOptions.Default
        .AddReferences(typeof(CoreObject).Assembly, typeof(Drawable).Assembly, typeof(Enumerable).Assembly)
        .AddImports("System", "System.Linq", "Beutl.Graphics", "Beutl.Media", "Beutl.Media.Source");

    private const string DefaultScript = """
        // Draw in logical pixels. Width and Height default to the scene size.
        // Use Time, Duration, and Progress to animate the drawing.
        // Read the parameters by name: GetNumber("name"), GetColor, GetPoint, GetFlag, GetText, GetImage.
        Canvas.FillStyle = Colors.CornflowerBlue;
        Canvas.FillRect(Width / 4, Height / 4, Width / 2, Height / 2);
        """;

    public CSharpScriptDrawable()
    {
        ScanProperties<CSharpScriptDrawable>();
    }

    [Display(Name = nameof(GraphicsStrings.Script), ResourceType = typeof(GraphicsStrings))]
    [DataType(CustomDataTypes.Code)]
    public IExpressionProperty<string> Script { get; } = Property.CreateExpression(DefaultScript);

    [Display(Name = nameof(Strings.Size), ResourceType = typeof(Strings))]
    public IExpressionProperty<DrawableSizing> Sizing { get; } = Property.CreateExpression(DrawableSizing.Scene);

    [Display(Name = nameof(GraphicsStrings.Width), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    [UsedWhen(nameof(Sizing), DrawableSizing.Custom)]
    [CombinedEditor(nameof(Height), Name = nameof(Strings.Size), ResourceType = typeof(Strings), IsSeparatedByDefault = true)]
    public IExpressionProperty<float> Width { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.Height), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    [UsedWhen(nameof(Sizing), DrawableSizing.Custom)]
    public IExpressionProperty<float> Height { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.ScriptParameters), ResourceType = typeof(GraphicsStrings))]
    public IListProperty<ScriptParameter> Parameters { get; } = Property.CreateList<ScriptParameter>();

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);
        context.ReadSizing(Sizing, Width, Height);
    }

    public ScriptCompilationResult ValidateScript(string script) => CompileScript(script, out _);

    private static ScriptCompilationResult CompileScript(string script, out ScriptRunner<object>? runner)
    {
        runner = null;
        if (string.IsNullOrWhiteSpace(script)) return ScriptCompilationResult.Compiled;

        try
        {
            var roslynScript = CSharpScript.Create<object>(script, s_scriptOptions, typeof(CSharpScriptDrawableGlobals));
            var errors = SynchronousScriptCompiler.GetErrors(roslynScript);
            if (errors.Count != 0) return ScriptCompilationResult.Fail(string.Join(Environment.NewLine, errors));

            runner = roslynScript.CreateDelegate();
            return ScriptCompilationResult.Compiled;
        }
        catch (Exception ex)
        {
            return ScriptCompilationResult.Fail(ex.Message);
        }
    }

    public new partial class Resource
    {
        private string? _compiledScript;
        private ScriptRunner<object>? _runner;
        private ScriptTimeline _timeline;
        private FontManager? _fonts;
        private long? _fontRevision;
        private string? _lastDrawError;

        partial void PostReconcile(CSharpScriptDrawable obj, CompositionContext context)
        {
            // The generated reconciliation already detects changes to dimensions, the script and evaluated parameters.
            if (_timeline.Update(obj, context)) Version++;

            var fonts = context.Fonts;
            if (!ReferenceEquals(_fonts, fonts) || _fontRevision != fonts?.Revision)
            {
                _fonts = fonts;
                _fontRevision = fonts?.Revision;
                Version++;
            }

            if (_compiledScript == Script) return;

            _compiledScript = Script;
            _lastDrawError = null;
            ScriptCompilationResult compilation = CompileScript(Script, out _runner);
            if (compilation.Status == ScriptCompilationStatus.Failed)
                Logger.LogError("Failed to compile C# script drawable: {ErrorText}", compilation.Error);
        }

        protected override Size MeasureCore(Size availableSize) => new(
            Sizing.Resolve(Width, availableSize.Width), Sizing.Resolve(Height, availableSize.Height));

        protected override void OnDraw(GraphicsContext2D context)
        {
            Size size = MeasureCore(context.Size);
            if (_runner is null || size.Width <= 0 || size.Height <= 0) return;

            context.DrawNode((Drawable: this, Size: size),
                static p => new ScriptRenderNode(p.Drawable, p.Size),
                static (node, p) => node.Update(p.Drawable, p.Size));
        }

        private (SKPicture? Picture, bool ClearsContent) Record(Size size)
        {
            // Only a complete frame enters the render tree. A script that throws can have drawn into this recorder.
            try
            {
                using var recorder = new SKPictureRecorder();
                SKRect bounds = new Rect(size).ToSKRect();
                SKCanvas recording = recorder.BeginRecording(bounds);
                recording.ClipRect(bounds);
                using var canvas = new CSharpScriptCanvas(recording, _fonts);
                var globals = new CSharpScriptDrawableGlobals(_timeline, size, canvas, Parameters);
                _runner!(globals).GetAwaiter().GetResult();
                var picture = recorder.EndRecording();
                _lastDrawError = null;
                return (picture, canvas.ClearsContent);
            }
            catch (Exception ex)
            {
                if (_lastDrawError != ex.Message)
                {
                    _lastDrawError = ex.Message;
                    Logger.LogError(ex, "Failed to draw C# script drawable: {ErrorText}", ex.Message);
                }

                return default;
            }
        }

        private sealed class ScriptRenderNode : RenderNode
        {
            private (Resource Resource, int Version)? _drawable;
            private Size _size;
            private SKPicture? _picture;
            private bool _clearsContent;

            public ScriptRenderNode(Resource drawable, Size size) => Update(drawable, size);

            public bool Update(Resource drawable, Size size)
            {
                if (drawable.Compare(_drawable) && size == _size) return false;

                var (picture, clearsContent) = drawable.Record(size);
                _picture?.Dispose();
                _picture = picture;
                _clearsContent = clearsContent;
                _drawable = drawable.Capture();
                _size = size;
                MarkChanged();
                return true;
            }

            public override void Process(RenderNodeContext context)
            {
                if (_picture is not { } picture) return;

                context.Publish(context.PaintedSource(
                    state: (Picture: picture, ClearsContent: _clearsContent),
                    draw: static (canvas, _, _, state) =>
                    {
                        // A paint makes Skia replay the picture into a layer, so ClearRect only erases this drawable.
                        using SKPaint? paint = state.ClearsContent ? new SKPaint() : null;
                        canvas.Canvas.DrawPicture(state.Picture, paint);
                    },
                    fill: null,
                    pen: null,
                    outputBounds: new Rect(_size),
                    hitTest: RenderHitTestContract.OutputBounds,
                    scale: RenderScaleContract.Vector,
                    directReplayAtExactIntegerReduction: false,
                    supportsDirectDstOut: false,
                    resources: [context.Borrow(picture)]));
            }

            protected override void OnDispose(bool disposing)
            {
                _picture?.Dispose();
                _picture = null;
            }
        }
    }
}
