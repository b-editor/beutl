using System.Buffers;
using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Json;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Microsoft.Extensions.Logging;

namespace Beutl.Graphics;

/// <summary>
/// Draws a web page that follows the HyperFrames contract: <c>window.__hf.duration</c> and <c>window.__hf.seek(t)</c>.
/// </summary>
/// <remarks>
/// <para>
/// The page is drawn at the clip's own time (zero at the start of the element), so the page decides what a moment looks
/// like and Beutl composes the result like any other picture. What the page leaves empty stays transparent.
/// </para>
/// <para>
/// A browser draws the pages. The host provides one through <see cref="DecoderRegistry.HtmlPages"/>; without it, or when
/// the browser fails, the clip draws nothing and says why in <see cref="RenderError"/>.
/// </para>
/// </remarks>
[Display(Name = nameof(GraphicsStrings.HtmlClip), ResourceType = typeof(GraphicsStrings))]
public sealed partial class HtmlClip : Drawable, IOriginalDurationProvider
{
    private string? _renderError;

    public HtmlClip()
    {
        ScanProperties<HtmlClip>();
    }

    [Display(Name = nameof(GraphicsStrings.Source), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<HtmlSource?> Source { get; } = Property.CreateExpression<HtmlSource?>();

    [Display(Name = nameof(GraphicsStrings.Width), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    [CombinedEditor(nameof(Height), Name = nameof(Strings.Size), ResourceType = typeof(Strings))]
    public IExpressionProperty<float> Width { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.Height), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> Height { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.HtmlClipVariables), ResourceType = typeof(GraphicsStrings))]
    public IListProperty<HtmlVariable> Variables { get; } = Property.CreateList<HtmlVariable>();

    /// <summary>
    /// The top-level timed clip of the page that this draws on its own, by its <c>id</c>: the element of the composition that has
    /// <c>data-start</c>. Empty for the page without any of its clips, which is what is left of a composition when its clips are
    /// elements of their own; null for the whole page, as a clip that opens one page draws it.
    /// </summary>
    /// <remarks>
    /// A clip of a composition is at the time of the composition, which is the time of the scene, and not at the time of its own element:
    /// the composition says when the clip is in it, and the element is where the timeline shows that.
    /// </remarks>
    [Display(Name = nameof(GraphicsStrings.HtmlClip_ClipId), ResourceType = typeof(GraphicsStrings))]
    public IProperty<string?> ClipId { get; } = Property.CreateValue<string?>(null);

    /// <summary>
    /// Why the clip could not draw its page the last time it was drawn, or null when it drew it. Not saved.
    /// </summary>
    public string? RenderError => Volatile.Read(ref _renderError);

    internal void ReportRenderError(string? error) => Volatile.Write(ref _renderError, error);

    /// <summary>
    /// Gives the clip a variable for each of the <paramref name="declarations"/> of its page: the ones it has keep their
    /// values, and the missing ones start at the declared default.
    /// </summary>
    /// <param name="declarations">What the page declares in <c>data-composition-variables</c>.</param>
    /// <param name="removeUndeclared">Whether the variables the page does not declare are taken off the clip.</param>
    /// <returns>Whether the variables changed.</returns>
    public bool SyncVariables(IReadOnlyList<HtmlVariableDeclaration> declarations, bool removeUndeclared = false)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        bool changed = false;

        var declared = new Dictionary<string, HtmlVariableDeclaration>(StringComparer.Ordinal);
        foreach (HtmlVariableDeclaration declaration in declarations)
        {
            declared.TryAdd(declaration.Id, declaration);
        }

        for (int i = Variables.Count - 1; i >= 0; i--)
        {
            HtmlVariable variable = Variables[i];
            bool keep = declared.TryGetValue(variable.Name.Value, out HtmlVariableDeclaration? declaration)
                ? variable.GetType() == VariableTypeFor(declaration)
                : !removeUndeclared;
            if (!keep)
            {
                Variables.RemoveAt(i);
                changed = true;
            }
        }

        var present = new HashSet<string>(Variables.Select(v => v.Name.Value), StringComparer.Ordinal);
        foreach (HtmlVariableDeclaration declaration in declared.Values)
        {
            if (present.Contains(declaration.Id))
            {
                continue;
            }

            Variables.Add(CreateVariable(declaration));
            changed = true;
        }

        return changed;
    }

    private static Type VariableTypeFor(HtmlVariableDeclaration declaration) => declaration.Type switch
    {
        "number" => typeof(HtmlNumberVariable),
        "boolean" => typeof(HtmlBooleanVariable),
        "color" => typeof(HtmlColorVariable),
        _ => typeof(HtmlTextVariable),
    };

    private static HtmlVariable CreateVariable(HtmlVariableDeclaration declaration)
    {
        JsonElement? fallback = declaration.Default;
        switch (declaration.Type)
        {
            case "number":
                var number = new HtmlNumberVariable();
                number.Name.Value = declaration.Id;
                if (fallback is { ValueKind: JsonValueKind.Number } n && n.TryGetSingle(out float value) && float.IsFinite(value))
                {
                    number.Value.Value = value;
                }

                return number;
            case "boolean":
                var boolean = new HtmlBooleanVariable();
                boolean.Name.Value = declaration.Id;
                if (fallback is { ValueKind: JsonValueKind.True or JsonValueKind.False } b)
                {
                    boolean.Value.Value = b.GetBoolean();
                }

                return boolean;
            case "color":
                var color = new HtmlColorVariable();
                color.Name.Value = declaration.Id;
                if (fallback is { ValueKind: JsonValueKind.String } c && HtmlColorVariable.TryParseCss(c.GetString(), out Color parsed))
                {
                    color.Value.Value = parsed;
                }

                return color;
            default:
                var text = new HtmlTextVariable();
                text.Name.Value = declaration.Id;
                if (fallback is { ValueKind: JsonValueKind.String } s)
                {
                    text.Value.Value = s.GetString() ?? string.Empty;
                }
                else if (fallback is { ValueKind: JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } other)
                {
                    text.Value.Value = other.GetRawText();
                }

                return text;
        }
    }

    // The length of a page is not the length of a clip of it, which the composition gives.
    public bool HasOriginalDuration() => Source.Value is not null && ClipId.Value is null;

    /// <remarks>
    /// The length comes from the page itself, so it is known once the page has been drawn; this never opens one, since
    /// it is asked while a menu opens.
    /// </remarks>
    public bool TryGetOriginalDuration(out MediaTime timeSpan, DecoderRegistry decoders)
    {
        timeSpan = default;
        if (ClipId.Value is not null
            || Source.Value is not { HasUri: true } source
            || !source.Uri.IsFile
            || decoders?.HtmlPages is not { } provider)
        {
            return false;
        }

        string path = source.Uri.LocalPath;
        if (Path.GetDirectoryName(path) is not { } folder
            || !HtmlFrameService.For(provider).TryGetKnownDuration(folder, Path.GetFileName(path), out double seconds)
            || !(seconds > 0))
        {
            return false;
        }

        timeSpan = MediaTime.FromSeconds(seconds);
        return true;
    }

    public new partial class Resource
    {
        // The page's pixels per side that a clip may ask for, and the pixels in all.
        private const int MaxSide = 8192;
        private const long MaxPixels = 1L << 26;

        private static ILogger? s_logger;

        private IHtmlPageProvider? _provider;
        private CancellationToken _cancellationToken;
        private bool _isThumbnail;
        private long _frame;
        private double _frameRate = 30;
        private string _variablesJson = "{}";
        private string? _loggedError;

        private static ILogger Logger => Log.GetLoggerOnceConfigured(ref s_logger, typeof(HtmlClip));

        /// <summary>Why the page could not be drawn the last time it was asked for, or null.</summary>
        public string? Error { get; private set; }

        /// <summary>The time in the page the clip is at, in seconds, held to a whole frame.</summary>
        public double PageSeconds => _frame / _frameRate;

        /// <summary>The variables as the page is handed them: a JSON object.</summary>
        public string VariablesJson => _variablesJson;

        partial void PostReconcile(HtmlClip obj, CompositionContext context)
        {
            IHtmlPageProvider? provider = context.Decoders?.HtmlPages;
            if (!ReferenceEquals(_provider, provider))
            {
                _provider = provider;
                Version++;
            }

            _isThumbnail = context.IsThumbnail;
            _cancellationToken = context.CancellationToken;

            // The page is at the clip's own time, and a page is drawn per frame, never between two. A clip of a composition is
            // at the composition's time, which is the scene's.
            MediaTime start = obj.ClipId.Value is not null
                ? MediaTime.Zero
                : context.GetPreviewTimeRange(obj)?.Start ?? obj.TimeRange.Value.Start;
            double fps = context.FrameRate.ToDouble();
            if (!double.IsFinite(fps) || fps <= 0)
            {
                fps = 30;
            }

            long frame = (long)Math.Round(Math.Max(0, (context.Time - start).ToSeconds()) * fps);
            if (frame != _frame || fps != _frameRate)
            {
                _frame = frame;
                _frameRate = fps;
                Version++;
            }

            string json = WriteVariables(Variables);
            if (!string.Equals(json, _variablesJson, StringComparison.Ordinal))
            {
                _variablesJson = json;
                Version++;
            }
        }

        private static string WriteVariables(IReadOnlyList<HtmlVariable.Resource> variables)
        {
            if (variables.Count == 0)
            {
                return "{}";
            }

            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                var written = new HashSet<string>(StringComparer.Ordinal);
                foreach (HtmlVariable.Resource variable in variables)
                {
                    // A name the page cannot read by, or one given twice, is passed over; the first one counts.
                    if (string.IsNullOrEmpty(variable.Name) || !written.Add(variable.Name))
                    {
                        continue;
                    }

                    writer.WritePropertyName(variable.Name);
                    variable.WriteValue(writer);
                }

                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }

        protected override Size MeasureCore(Size availableSize) => new(
            ToPixels(ResolveDimension(Width, availableSize.Width)),
            ToPixels(ResolveDimension(Height, availableSize.Height)));

        private static float ResolveDimension(float value, float available)
        {
            float extent = value == 0 ? available : value;
            return float.IsFinite(extent) ? Math.Max(extent, 0) : 0;
        }

        private static int ToPixels(float value) => (int)Math.Clamp(MathF.Round(value), 0, MaxSide);

        protected override void OnDraw(GraphicsContext2D context)
        {
            if (_isThumbnail || Source is not { } source)
            {
                return;
            }

            Size size = MeasureCore(context.Size);
            int width = (int)size.Width;
            int height = (int)size.Height;
            if (width <= 0 || height <= 0)
            {
                return;
            }

            if (source.IsOffline || source.Folder is not { } folder || source.EntryFile is not { } entry)
            {
                Report("The HTML file is not there.");
                return;
            }

            if (_provider is not { } provider)
            {
                Report("This host has no browser to draw HTML clips with.");
                return;
            }

            if ((long)width * height > MaxPixels)
            {
                Report($"The clip is {width} by {height} pixels, which is more than a page can be drawn at.");
                return;
            }

            // A page is drawn at the density it is shown at, so its text stays sharp in a zoomed or enlarged output.
            float scale = MathF.Round(Math.Clamp(context.OutputScale, 1f, 4f) * 4f) / 4f;
            while (scale > 1f && (long)(width * scale) * (long)(height * scale) > MaxPixels)
            {
                scale = Math.Max(1f, scale - 0.25f);
            }

            var request = new HtmlPageRequest(folder, entry, width, height, scale);
            context.DrawNode((Clip: this, Request: request, Provider: provider, Size: new Size(width, height)),
                static p => new HtmlFrameRenderNode(p.Clip, p.Request, p.Provider, p.Size),
                static (node, p) => node.Update(p.Clip, p.Request, p.Provider, p.Size));
        }

        private void Report(string? error)
        {
            Error = error;
            (GetOriginal() as HtmlClip)?.ReportRenderError(error);
            if (error is null)
            {
                _loggedError = null;
            }
            else if (!string.Equals(_loggedError, error, StringComparison.Ordinal))
            {
                // Once for each reason: a clip that cannot draw asks again on every frame.
                _loggedError = error;
                Logger.LogError("An HTML clip could not draw its page: {Reason}", error);
            }
        }

        /// <summary>Gives the frame of the clip's time, or null, with the reason in <see cref="Error"/>.</summary>
        private Counter<HtmlFrame>? FetchFrame(IHtmlPageProvider provider, HtmlPageRequest request)
        {
            if (Source is not { } source)
            {
                return null;
            }

            try
            {
                Counter<HtmlFrame> frame = HtmlFrameService.For(provider).GetFrame(
                    request, source.Revision, PageSeconds, _frameRate, _variablesJson, ClipId, _cancellationToken);
                Report(null);
                return frame;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (HtmlPageException ex)
            {
                Report(ex.Message);
                return null;
            }
        }

        private sealed class HtmlFrameRenderNode : RenderNode
        {
            private (Resource Resource, int Version)? _clip;
            private HtmlPageRequest _request;
            private IHtmlPageProvider _provider;
            private Size _size;
            private Counter<HtmlFrame>? _frame;

            public HtmlFrameRenderNode(Resource clip, HtmlPageRequest request, IHtmlPageProvider provider, Size size)
            {
                _request = request;
                _provider = provider;
                _size = size;
                Fetch(clip);
            }

            public bool Update(Resource clip, HtmlPageRequest request, IHtmlPageProvider provider, Size size)
            {
                if (clip.Compare(_clip) && request == _request && ReferenceEquals(provider, _provider) && size == _size)
                {
                    return false;
                }

                _request = request;
                _provider = provider;
                _size = size;
                Fetch(clip);
                MarkChanged();
                return true;
            }

            private void Fetch(Resource clip)
            {
                // Drawing a page takes a few milliseconds, so it is done once, when the clip moves to another frame.
                Counter<HtmlFrame>? next = clip.FetchFrame(_provider, _request);
                _frame?.Release();
                _frame = next;
                _clip = clip.Capture();
            }

            public override void Process(RenderNodeContext context)
            {
                if (_frame is not { } frame)
                {
                    return;
                }

                HtmlFrame htmlFrame = frame.Value;
                // What the draw may use is what the request borrows: the bitmap of a frame in memory, or the texture's frame.
                object borrowed = htmlFrame.Bitmap ?? (object)htmlFrame;
                context.Publish(context.PaintedSource(
                    state: (Frame: htmlFrame, Size: _size),
                    draw: static (canvas, fill, _, state) =>
                        canvas.DrawHtmlFrameScaled(state.Frame, new Rect(state.Size), fill),
                    fill: Brushes.Resource.White,
                    pen: null,
                    outputBounds: new Rect(_size),
                    hitTest: RenderHitTestContract.OutputBounds,
                    scale: RenderScaleContract.Custom(_request.DeviceScaleFactor, static (density, _) => density),
                    directReplayAtExactIntegerReduction: false,
                    supportsDirectDstOut: true,
                    resources: [context.Borrow(borrowed)]));
            }

            protected override void OnDispose(bool disposing)
            {
                _frame?.Release();
                _frame = null;
            }
        }
    }
}
