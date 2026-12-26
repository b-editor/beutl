using System.Buffers;
using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Json;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Effects;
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
    private IReadOnlyList<string> _renderWarnings = [];
    private string? _lastVariablesJson;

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
    /// <para>
    /// A clip of a composition is at the time of the composition, which is the time of the scene, and not at the time of its own element:
    /// the composition says when the clip is in it, and the element is where the timeline shows that.
    /// </para>
    /// <para>
    /// The clips of one page that are next to each other on the timeline, with no Beutl element between them and no Beutl change to
    /// one of them alone (an effect, a transform, an opacity, a blend mode, a matte, a transition), are drawn in one render of the page, by
    /// the lowest of them, and the page composes them as it says. A clip that is not next to such a clip is drawn alone. The same
    /// goes for the page itself, which is the clip whose id is empty.
    /// </para>
    /// </remarks>
    [Display(Name = nameof(GraphicsStrings.HtmlClip_ClipId), ResourceType = typeof(GraphicsStrings))]
    public IProperty<string?> ClipId { get; } = Property.CreateValue<string?>(null);

    /// <summary>
    /// Raised when <see cref="RenderError"/> or <see cref="RenderWarnings"/> changes.
    /// May be raised from a render thread.
    /// </summary>
    internal event EventHandler? RenderDiagnosticsChanged;

    /// <summary>
    /// Why the clip could not draw its page the last time it was drawn, or null when it drew it. Not saved.
    /// </summary>
    public string? RenderError => Volatile.Read(ref _renderError);

    internal void ReportRenderError(string? error)
    {
        string? previous = Interlocked.Exchange(ref _renderError, error);
        if (!string.Equals(previous, error, StringComparison.Ordinal))
        {
            RenderDiagnosticsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// What the page reported while the browser drew the frame this clip showed the last time it was drawn: a script of the page that
    /// threw (its <c>seek</c> among them), a message it wrote to the console as an error, a request that was refused. The clip drew the
    /// page all the same, so these are not a <see cref="RenderError"/>, and they are why the picture may not be the one its author meant.
    /// Empty when the page had nothing to report, or when the clip drew nothing. Not saved.
    /// </summary>
    public IReadOnlyList<string> RenderWarnings => Volatile.Read(ref _renderWarnings);

    internal void ReportRenderWarnings(IReadOnlyList<string> warnings)
    {
        IReadOnlyList<string> previous = Interlocked.Exchange(ref _renderWarnings, warnings);
        if (!WarningsEqual(previous, warnings))
        {
            RenderDiagnosticsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static bool WarningsEqual(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left.Count != right.Count)
        {
            return false;
        }

        for (int i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    // The variables, as the page is handed them, of the frame that the clip last got, drawn or served from the cache: what the length of its
    // page is asked for. Null until the clip has got one, and a draw that fails leaves what it was. Not saved.
    internal void ReportVariables(string variablesJson) => Volatile.Write(ref _lastVariablesJson, variablesJson);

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

    internal static Type VariableTypeFor(HtmlVariableDeclaration declaration) =>
        declaration.Type switch
        {
            "number" => typeof(HtmlNumberVariable),
            "boolean" => typeof(HtmlBooleanVariable),
            "color" => typeof(HtmlColorVariable),
            _ => typeof(HtmlTextVariable),
        };

    internal static bool TryGetDefaultValue(HtmlVariableDeclaration declaration, out object? value)
    {
        JsonElement? fallback = declaration.Default;
        switch (declaration.Type)
        {
            case "number":
                if (
                    fallback is { ValueKind: JsonValueKind.Number } n
                    && n.TryGetSingle(out float num)
                    && float.IsFinite(num)
                )
                {
                    value = num;
                    return true;
                }

                value = 0f;
                return false;
            case "boolean":
                if (fallback is { ValueKind: JsonValueKind.True or JsonValueKind.False } b)
                {
                    value = b.GetBoolean();
                    return true;
                }

                value = false;
                return false;
            case "color":
                if (
                    fallback is { ValueKind: JsonValueKind.String } c
                    && HtmlColorVariable.TryParseCss(c.GetString(), out Color parsed)
                )
                {
                    value = parsed;
                    return true;
                }

                value = Colors.White;
                return false;
            default:
                if (fallback is { ValueKind: JsonValueKind.String } s)
                {
                    value = s.GetString() ?? string.Empty;
                    return true;
                }

                if (fallback is { ValueKind: JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } other)
                {
                    value = other.GetRawText();
                    return true;
                }

                value = string.Empty;
                return false;
        }
    }

    private static HtmlVariable CreateVariable(HtmlVariableDeclaration declaration)
    {
        bool hasDefault = TryGetDefaultValue(declaration, out object? fallback);
        switch (declaration.Type)
        {
            case "number":
                var number = new HtmlNumberVariable();
                number.Name.Value = declaration.Id;
                if (hasDefault && fallback is float value)
                {
                    number.Value.Value = value;
                }

                return number;
            case "boolean":
                var boolean = new HtmlBooleanVariable();
                boolean.Name.Value = declaration.Id;
                if (hasDefault && fallback is bool b)
                {
                    boolean.Value.Value = b;
                }

                return boolean;
            case "color":
                var color = new HtmlColorVariable();
                color.Name.Value = declaration.Id;
                if (hasDefault && fallback is Color parsed)
                {
                    color.Value.Value = parsed;
                }

                return color;
            default:
                var text = new HtmlTextVariable();
                text.Name.Value = declaration.Id;
                if (hasDefault && fallback is string str)
                {
                    text.Value.Value = str;
                }

                return text;
        }
    }

    // The length of a page is not the length of a clip of it, which the composition gives.
    public bool HasOriginalDuration() => Source.Value is not null && ClipId.Value is null;

    /// <remarks>
    /// The length comes from the page itself, so it is known once the page has been drawn; this never opens one, since
    /// it is asked while a menu opens. A page can take its length from a variable, so it is the length that the page gave for the
    /// values of the frame that this clip last got (the page says it again each time that new values load it), and, for a clip that has
    /// got none yet, or whose draws all failed, the last that any page of the file gave.
    /// </remarks>
    public bool TryGetOriginalDuration(out MediaTime timeSpan, DecoderRegistry decoders)
    {
        timeSpan = default;
        if (
            ClipId.Value is not null
            || Source.Value is not { HasUri: true } source
            || !source.Uri.IsFile
            || decoders?.HtmlPages is not { } provider
        )
        {
            return false;
        }

        string path = source.Uri.LocalPath;
        if (Path.GetDirectoryName(path) is not { } folder)
        {
            return false;
        }

        HtmlFrameService service = HtmlFrameService.For(provider);
        string file = Path.GetFileName(path);
        double seconds;
        bool known = Volatile.Read(ref _lastVariablesJson) is { } variables
            ? service.TryGetKnownDuration(folder, file, variables, out seconds)
            : service.TryGetKnownDuration(folder, file, out seconds);
        // A length that a media time cannot hold (a page that says its duration in milliseconds, or says 1e20) is no length that the timeline
        // can be given: the conversion throws for it, and the menu that asks does not look for that.
        if (!known || !(seconds > 0) || seconds >= MediaTime.MaxValue.ToSeconds())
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
        private bool _canLookahead;
        private double _remainingElementSeconds = double.PositiveInfinity;

        // What the scene decided for the frame this was evaluated in: the parts of the page that its render draws, and whether it is the
        // one that draws them. None draws its own part, as a clip does when it has no neighbour to share a render with.
        private HtmlGroupAssignment? _group;

        // The page as this clip asks for it, worked out when it is evaluated, so that the scene can tell whether two clips ask for the
        // same one before anything is drawn. Null where that cannot be known.
        private HtmlPageRequest? _plannedRequest;

        // The effect and the clip of the backdrop that the group's reading draws, for the box it was made for.
        private BackdropResources? _backdrop;
        private BackdropKey _backdropKey;

        // Whether the part's picture is drawn over a copy of what is behind it by a node of its own, so that this clip's own picture is not.
        private bool _drawsOverBackdrop;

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
            TimeRange previewRange = context.GetPreviewTimeRange(obj) is { } preview
                ? new TimeRange(preview.Start, preview.Duration)
                : obj.TimeRange.Value;
            MediaTime start = obj.ClipId.Value is not null ? MediaTime.Zero : previewRange.Start;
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

            _remainingElementSeconds =
                previewRange.Duration > MediaTime.Zero
                    ? Math.Max(0, (previewRange.End - context.Time).ToSeconds())
                    : double.PositiveInfinity;
            _canLookahead =
                obj.ClipId.Value is null
                && context.TimeRemappedTarget is null
                && IsStaticProperty(obj.Source)
                && IsStaticProperty(obj.Width)
                && IsStaticProperty(obj.Height)
                && AreVariablesStatic(obj.Variables);

            _plannedRequest = context.TargetDomain is { } domain
                ? BuildRequest(domain.Size, context.Conditions.OutputScale)
                : null;
            context.HtmlGroups?.Register(this);
        }

        private static bool IsStaticProperty(IProperty property) =>
            property is not IExpressionProperty expr || expr.Expression is null;

        private static bool AreVariablesStatic(IListProperty<HtmlVariable> variables)
        {
            foreach (HtmlVariable variable in variables)
            {
                if (!IsStaticProperty(variable.GetValueProperty()))
                {
                    return false;
                }
            }

            return true;
        }

        // The page this clip draws at the size the scene gives it, and the density the output asks for.
        private HtmlPageRequest? BuildRequest(Size available, float outputScale)
        {
            if (Source is not { IsOffline: false, Folder: { } folder, EntryFile: { } entry })
            {
                return null;
            }

            Size size = MeasureCore(available);
            int width = (int)size.Width;
            int height = (int)size.Height;
            if (width <= 0 || height <= 0 || (long)width * height > MaxPixels)
            {
                return null;
            }

            return new HtmlPageRequest(folder, entry, width, height, PageScale(outputScale, width, height));
        }

        // A page is drawn at the density it is shown at, so its text stays sharp in a zoomed or enlarged output.
        private static float PageScale(float outputScale, int width, int height)
        {
            float scale = MathF.Round(Math.Clamp(outputScale, 1f, 4f) * 4f) / 4f;
            while (scale > 1f && (long)(width * scale) * (long)(height * scale) > MaxPixels)
            {
                scale = Math.Max(1f, scale - 0.25f);
            }

            return scale;
        }

        /// <summary>
        /// Whether this clip can be drawn together with the clips next to it, and what it is to them. A clip that Beutl changes (an
        /// effect, a transform, an opacity, a blend mode) is drawn on its own, so that the change applies to it and to nothing else.
        /// </summary>
        internal bool TryGetGroupCandidate(out HtmlGroupCandidate candidate)
        {
            candidate = default;
            if (
                !IsEnabled
                || _isThumbnail
                || ClipId is not { } clipId
                || _provider is not { SupportsClipSets: true }
                || _plannedRequest is not { } request
                || Source is not { } source
            )
            {
                return false;
            }

            if (
                Opacity != 100f
                || BlendMode != Graphics.BlendMode.SrcOver
                || !IsPlain(FilterEffect)
                || (Transform is { } transform && !transform.Matrix.IsIdentity)
            )
            {
                return false;
            }

            candidate = new HtmlGroupCandidate(
                new HtmlGroupKey(
                    request.Folder,
                    request.EntryFile,
                    source.Revision,
                    request.Width,
                    request.Height,
                    request.DeviceScaleFactor,
                    _variablesJson,
                    AlignmentX,
                    AlignmentY,
                    TransformOrigin
                ),
                clipId
            );
            return true;
        }

        /// <summary>
        /// The frame that this clip asks for when it is drawn, which the scene can have drawn ahead of it together with the frames of the other
        /// clips of the page. False for a clip that draws nothing of its own (it is drawn by the clip of its group), for one that is drawn over
        /// a picture of what is behind it, which is known only when that is drawn, and for one that cannot be drawn at all.
        /// </summary>
        internal bool TryGetFrameJob(out IHtmlPageProvider provider, out HtmlFrameService.FrameJob job)
        {
            provider = null!;
            job = default;
            if (
                !IsEnabled
                || _isThumbnail
                || _provider is not { } owner
                || _plannedRequest is not { } request
                || Source is not { IsOffline: false } source
                || !(_group?.DrawsGroup ?? true)
                || _group is { Reading.Kind: HtmlReadKind.LastResort }
            )
            {
                return false;
            }

            provider = owner;
            job = new HtmlFrameService.FrameJob(
                request,
                source.Revision,
                PageSeconds,
                _frameRate,
                _variablesJson,
                _group?.Clips ?? HtmlClipSet.FromClipId(ClipId),
                _cancellationToken
            );
            return true;
        }

        /// <summary>
        /// Collects upcoming sequential frame jobs for a standalone HTML clip whose source, size, and variables do not vary with time.
        /// </summary>
        internal bool TryGetLookaheadJobs(
            int count,
            out IHtmlPageProvider provider,
            out HtmlFrameService.FrameJob current,
            List<HtmlFrameService.FrameJob> ahead
        )
        {
            provider = null!;
            current = default;
            if (count <= 0 || !_canLookahead || ClipId is not null || !TryGetFrameJob(out provider, out current))
            {
                return false;
            }

            int maxCount = Math.Min(count, 8);
            double halfFrame = 0.5 / _frameRate;
            for (int k = 1; k <= maxCount; k++)
            {
                if (k / _frameRate >= _remainingElementSeconds - halfFrame)
                {
                    break;
                }

                ahead.Add(current with { Seconds = (_frame + k) / _frameRate });
            }

            return ahead.Count > 0;
        }

        /// <summary>Whether the pages of this clip can be drawn over a picture of what is behind them, which a last resort asks of them.</summary>
        internal bool CanReadBackdrop => _provider is { SupportsBackdrop: true };

        // An effect that is not there, or is turned off, or holds only such effects, changes nothing.
        private static bool IsPlain(FilterEffect.Resource? effect) =>
            effect is null
            || !effect.IsEnabled
            || (effect is FilterEffectGroup.Resource group && group.Children.All(IsPlain));

        /// <summary>
        /// Says what the page knows of its clips at the time of this frame, or null when it cannot: where it paints each, where a clip
        /// painted above another has a greater number, and, if asked, what the style of each does to what is behind it. A page can stack
        /// its clips differently as it plays, so it is asked for every time that is drawn.
        /// </summary>
        internal IReadOnlyDictionary<string, HtmlClipPaintInfo>? GetClips(bool includeStyles)
        {
            if (
                !IsEnabled
                || _isThumbnail
                || _provider is not { SupportsClipSets: true } provider
                || _plannedRequest is not { } request
                || Source is not { } source
            )
            {
                return null;
            }

            try
            {
                return HtmlFrameService
                    .For(provider)
                    .GetClips(
                        request,
                        source.Revision,
                        PageSeconds,
                        _frameRate,
                        _variablesJson,
                        includeStyles,
                        _cancellationToken
                    );
            }
            catch (HtmlPageException)
            {
                // The page that cannot be asked cannot be drawn either, and the draw says why; until then the clips are drawn alone.
                return null;
            }
        }

        /// <summary>Gives the clip what its render draws, or none for the part of the page that is its own.</summary>
        internal void AssignGroup(HtmlGroupAssignment? group)
        {
            if (Equals(_group, group))
            {
                return;
            }

            _group = group;
            EnsureBackdrop(group?.Reading ?? HtmlClipReading.None);
            Version++;
        }

        // The effect that the filter of the backdrop is, and the clip that keeps it to the clip's box, are the clip's own, made when the
        // clip is given a reading that has a backdrop and let go when it is given another or the clip is.
        private void EnsureBackdrop(HtmlClipReading reading)
        {
            if (!reading.HasBackdrop)
            {
                DisposeBackdrop();
                return;
            }

            HtmlClipShape shape = reading.Shape;
            var key = new BackdropKey(
                reading.Backdrop,
                shape.Width,
                shape.Height,
                shape.TopLeft,
                shape.TopRight,
                shape.BottomRight,
                shape.BottomLeft
            );
            if (_backdrop is not null && _backdropKey == key)
            {
                return;
            }

            DisposeBackdrop();
            if (!HtmlCssMapping.TryParseBackdropFilter(reading.Backdrop, out List<HtmlBackdropFunction>? functions))
            {
                return;
            }

            FilterEffect.Resource effect = HtmlCssMapping
                .CreateEffect(functions)
                .ToResource(CompositionContext.Default);
            Geometry.Resource? clip = null;
            if (shape.IsRounded)
            {
                clip = new RoundedRectGeometry
                {
                    Width = { Value = shape.Width },
                    Height = { Value = shape.Height },
                    CornerRadius = { Value = shape.Radii },
                }.ToResource(CompositionContext.Default);
            }

            _backdrop = new BackdropResources(effect, clip);
            _backdropKey = key;
        }

        private void DisposeBackdrop()
        {
            _backdrop?.Dispose();
            _backdrop = null;
        }

        partial void PostDispose(bool disposing)
        {
            if (disposing)
            {
                DisposeBackdrop();
            }
        }

        private readonly record struct BackdropKey(
            string Backdrop,
            float Width,
            float Height,
            float TopLeft,
            float TopRight,
            float BottomRight,
            float BottomLeft
        );

        private sealed class BackdropResources(FilterEffect.Resource effect, Geometry.Resource? clip) : IDisposable
        {
            public FilterEffect.Resource Effect { get; } = effect;

            public Geometry.Resource? Clip { get; } = clip;

            public void Dispose()
            {
                Effect.Dispose();
                Clip?.Dispose();
            }
        }

        // A clip whose style reads what is behind it where Beutl has drawn something is drawn as the reading says: the backdrop, filtered,
        // inside the clip's box and under the picture, and the picture blended with what is behind it as the page says.
        protected override void RenderCore(GraphicsContext2D context)
        {
            if (_group is { DrawsGroup: true, Reading.Kind: HtmlReadKind.LastResort })
            {
                if (!TryRenderOverBackdrop(context))
                {
                    base.RenderCore(context);
                }

                return;
            }

            if (_group is not { DrawsGroup: true, Reading: { Kind: HtmlReadKind.Mapped } reading })
            {
                base.RenderCore(context);
                return;
            }

            Size availableSize = context.Size;
            Size size = MeasureCore(availableSize);
            Matrix transform = GetTransformMatrix(availableSize, size);
            if (reading.HasBackdrop && _backdrop is { } backdrop)
            {
                IBackdrop snapshot = context.Snapshot();
                HtmlClipShape shape = reading.Shape;
                // The element's own opacity and Beutl's: the filtered backdrop is a part of the element, and fades with it.
                float backdropOpacity = Math.Clamp(reading.BackdropOpacity * (Opacity / 100f), 0f, 1f);
                using (context.PushTransform(transform))
                using (context.PushTransform(Matrix.CreateTranslation(shape.X, shape.Y)))
                using (
                    backdrop.Clip is { } rounded
                        ? context.PushClip(rounded)
                        : context.PushClip(new Rect(0, 0, shape.Width, shape.Height))
                )
                // What the page shows of its backdrop inside the box is the filtered image and not the backdrop and the image: it replaces
                // it, unless the element is not opaque, and then the two mix.
                using (context.PushTransform(Matrix.Identity, TransformOperator.Set))
                using (context.PushBlendMode(backdropOpacity >= 0.999f ? BlendMode.Src : BlendMode.SrcOver))
                using (context.PushOpacity(backdropOpacity))
                using (context.PushFilterEffect(backdrop.Effect))
                {
                    context.DrawBackdrop(snapshot);
                }
            }

            // A blend mode that the clip was given in Beutl is what the user chose; the page's is where there is none.
            BlendMode blend = reading.Blend is { } mapped && BlendMode == BlendMode.SrcOver ? mapped : BlendMode;
            using (context.PushBlendMode(blend))
            using (context.PushTransform(transform))
            using (context.PushOpacity(Opacity / 100f))
            using (FilterEffect == null ? new() : context.PushFilterEffect(FilterEffect))
            {
                OnDraw(context);
            }
        }

        // The part is drawn by the page over a copy of what Beutl has drawn under it. The clip is where it was for the editor, and draws
        // nothing of its own: what the page made of the copy is the picture. False where this clip cannot be drawn so.
        private bool TryRenderOverBackdrop(GraphicsContext2D context)
        {
            if (
                _group?.Clips is not { } parts
                || _provider is not { SupportsBackdrop: true } provider
                || Source is not { IsOffline: false, Folder: { } folder, EntryFile: { } entry } source
            )
            {
                return false;
            }

            Size availableSize = context.Size;
            Size size = MeasureCore(availableSize);
            int width = (int)size.Width;
            int height = (int)size.Height;
            if (width <= 0 || height <= 0 || (long)width * height > MaxPixels)
            {
                return false;
            }

            var request = new HtmlPageRequest(
                folder,
                entry,
                width,
                height,
                PageScale(context.OutputScale, width, height)
            );
            var backdrop = new HtmlBackdropFrame(
                provider,
                request,
                source.Revision,
                PageSeconds,
                _frameRate,
                _variablesJson,
                parts,
                size,
                _cancellationToken,
                Report,
                ReportWarnings
            );
            using (context.PushTransform(GetTransformMatrix(availableSize, size)))
            {
                context.DrawNode(
                    (Backdrop: backdrop, Size: size),
                    static p => new HtmlBackdropRenderNode(p.Backdrop, p.Size),
                    static (node, p) => node.Update(p.Backdrop, p.Size)
                );
                _drawsOverBackdrop = true;
                try
                {
                    OnDraw(context);
                }
                finally
                {
                    _drawsOverBackdrop = false;
                }
            }

            return true;
        }

        // Reads what is under the part at the moment it is drawn, so the result is never cached: what is under it is not the node's to know.
        private sealed class HtmlBackdropRenderNode(HtmlBackdropFrame backdrop, Size size) : RenderNode
        {
            private static readonly RenderResourceSlot<HtmlBackdropFrame> s_slot = new();

            private HtmlBackdropFrame _backdrop = backdrop;
            private Size _size = size;

            public bool Update(HtmlBackdropFrame backdrop, Size size)
            {
                if (ReferenceEquals(_backdrop, backdrop) && _size == size)
                {
                    return false;
                }

                _backdrop = backdrop;
                _size = size;
                MarkChanged();
                return true;
            }

            public override void Process(RenderNodeContext context)
            {
                context.DisableRenderCache();
                RenderResource<HtmlBackdropFrame> resource = context.Borrow(_backdrop);
                // The editor picks the clip by the node that draws nothing and holds its place; this one is only the work.
                context.Publish(
                    context.RawTargetCommand(
                        RawTargetCommandDescription.Create(
                            new CommandState(resource),
                            static (session, state) =>
                                session.UseResource(state.Resource, value => value.Draw(session.Canvas)),
                            new Rect(_size),
                            RenderHitTestContract.None,
                            resources: [s_slot.Bind(resource)]
                        )
                    )
                );
            }

            private readonly record struct CommandState(RenderResource<HtmlBackdropFrame> Resource);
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

        protected override Size MeasureCore(Size availableSize) =>
            new(
                ToPixels(ResolveDimension(Width, availableSize.Width)),
                ToPixels(ResolveDimension(Height, availableSize.Height))
            );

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

            var request = new HtmlPageRequest(
                folder,
                entry,
                width,
                height,
                PageScale(context.OutputScale, width, height)
            );

            // A clip that is drawn with the clips next to it asks for all of them in one render, and only the lowest of them does.
            HtmlClipSet? parts = _group?.Clips ?? HtmlClipSet.FromClipId(ClipId);
            bool draws = (_group?.DrawsGroup ?? true) && !_drawsOverBackdrop;
            context.DrawNode(
                (
                    Clip: this,
                    Request: request,
                    Provider: provider,
                    Size: new Size(width, height),
                    Parts: parts,
                    Draws: draws
                ),
                static p => new HtmlFrameRenderNode(p.Clip, p.Request, p.Provider, p.Size, p.Parts, p.Draws),
                static (node, p) => node.Update(p.Clip, p.Request, p.Provider, p.Size, p.Parts, p.Draws)
            );
        }

        private void Report(string? error, HtmlPageFailure kind = HtmlPageFailure.Failed)
        {
            Error = error;
            if (GetOriginal() is HtmlClip original)
            {
                original.ReportRenderError(error);
                // A clip that has no frame of its page, or draws none of its own, has nothing that the page said of it.
                original.ReportRenderWarnings([]);
            }

            if (error is null)
            {
                _loggedError = null;
            }
            else if (!string.Equals(_loggedError, error, StringComparison.Ordinal))
            {
                // Once for each reason: a clip that cannot draw asks again on every frame.
                _loggedError = error;
                if (kind == HtmlPageFailure.RendererInstalling)
                {
                    // The first HTML clip of every new install finds the browser being downloaded. That is how things go, not a
                    // failure, and the error log is read for failures: a download that failed says so as one.
                    Logger.LogInformation("An HTML clip waits for its page: {Reason}", error);
                }
                else
                {
                    Logger.LogError("An HTML clip could not draw its page: {Reason}", error);
                }
            }
        }

        // What the page reported while it drew the frame that the clip shows. It follows the report that the clip drew, which clears it.
        private void ReportWarnings(IReadOnlyList<string> warnings) =>
            (GetOriginal() as HtmlClip)?.ReportRenderWarnings(warnings);

        // The clip got a frame, and it is for these variables: how long the page is, is asked for them. Not where the evaluation only
        // plans the frame (a thumbnail gets none), or where the draw fails.
        private void ReportDrawn() => (GetOriginal() as HtmlClip)?.ReportVariables(_variablesJson);

        /// <summary>Gives the frame of the clip's time, or null, with the reason in <see cref="Error"/>.</summary>
        /// <param name="parts">What the frame draws of the page: the clip's own part, or the parts of the group it draws for.</param>
        private Counter<HtmlFrame>? FetchFrame(IHtmlPageProvider provider, HtmlPageRequest request, HtmlClipSet? parts)
        {
            if (Source is not { } source)
            {
                return null;
            }

            try
            {
                Counter<HtmlFrame> frame = HtmlFrameService
                    .For(provider)
                    .GetFrame(
                        request,
                        source.Revision,
                        PageSeconds,
                        _frameRate,
                        _variablesJson,
                        parts,
                        _cancellationToken
                    );
                Report(null);
                ReportDrawn();
                // The frame may have come from the cache, and says what the page reported when it was drawn.
                ReportWarnings(frame.Value.Warnings);
                return frame;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (HtmlPageException ex)
            {
                Report(ex.Message, ex.Failure);
                return null;
            }
        }

        private sealed class HtmlFrameRenderNode : RenderNode
        {
            private (Resource Resource, int Version)? _clip;
            private HtmlPageRequest _request;
            private IHtmlPageProvider _provider;
            private Size _size;
            private HtmlClipSet? _parts;
            private bool _draws;
            private Counter<HtmlFrame>? _frame;

            public HtmlFrameRenderNode(
                Resource clip,
                HtmlPageRequest request,
                IHtmlPageProvider provider,
                Size size,
                HtmlClipSet? parts,
                bool draws
            )
            {
                _request = request;
                _provider = provider;
                _size = size;
                _parts = parts;
                _draws = draws;
                Fetch(clip);
            }

            public bool Update(
                Resource clip,
                HtmlPageRequest request,
                IHtmlPageProvider provider,
                Size size,
                HtmlClipSet? parts,
                bool draws
            )
            {
                bool sameAsked =
                    request == _request
                    && ReferenceEquals(provider, _provider)
                    && size == _size
                    && Equals(parts, _parts)
                    && draws == _draws;
                if (sameAsked && clip.Compare(_clip))
                {
                    return false;
                }

                _request = request;
                _provider = provider;
                _size = size;
                _parts = parts;
                _draws = draws;
                HtmlFrame? before = _frame?.Value;
                Fetch(clip);
                // A page that is as it was gives the frame it gave before, and what was drawn of it stays what is drawn.
                if (sameAsked && before is not null && ReferenceEquals(before, _frame?.Value))
                {
                    return false;
                }

                MarkChanged();
                return true;
            }

            private void Fetch(Resource clip)
            {
                // Drawing a page takes a few milliseconds, so it is done once, when the clip moves to another frame. A clip that a
                // group is drawn by another of does not draw: it has no frame, and no failure to report.
                Counter<HtmlFrame>? next = null;
                if (_draws)
                {
                    next = clip.FetchFrame(_provider, _request, _parts);
                }
                else
                {
                    clip.Report(null);
                }

                _frame?.Release();
                _frame = next;
                _clip = clip.Capture();
            }

            public override void Process(RenderNodeContext context)
            {
                if (_frame is not { } frame)
                {
                    if (!_draws)
                    {
                        // The group's picture is drawn by another clip, but this one is still there for the editor: it has its place in
                        // the frame, so that what is picked at a point and what is selected stay what the timeline holds.
                        context.Publish(
                            context.PaintedSource(
                                state: _size,
                                draw: static (_, _, _, _) => { },
                                fill: null,
                                pen: null,
                                outputBounds: new Rect(_size),
                                hitTest: RenderHitTestContract.OutputBounds,
                                scale: RenderScaleContract.Vector,
                                directReplayAtExactIntegerReduction: false,
                                deviceGridSensitivity: RenderDeviceGridSensitivity.Insensitive,
                                supportsDirectDstOut: true
                            )
                        );
                    }

                    return;
                }

                HtmlFrame htmlFrame = frame.Value;
                // What the draw may use is what the request borrows: the bitmap of a frame in memory, or the texture's frame.
                object borrowed = htmlFrame.Bitmap ?? (object)htmlFrame;
                context.Publish(
                    context.PaintedSource(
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
                        resources: [context.Borrow(borrowed)]
                    )
                );
            }

            protected override void OnDispose(bool disposing)
            {
                _frame?.Release();
                _frame = null;
            }
        }
    }
}
