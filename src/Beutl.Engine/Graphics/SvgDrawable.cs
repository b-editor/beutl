using System.ComponentModel.DataAnnotations;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.Graphics;

/// <summary>
/// Displays an SVG vector graphic, either from an <see cref="ImageSource"/> file or from inline
/// <see cref="SvgContent"/> markup. The drawing is recorded as an Skia picture, so it stays sharp at any
/// size: <see cref="Width"/> and <see cref="Height"/> scale the vectors, never a rasterized bitmap.
/// </summary>
[Display(Name = nameof(GraphicsStrings.SvgDrawable), ResourceType = typeof(GraphicsStrings))]
[SuppressResourceClassGeneration]
public partial class SvgDrawable : Drawable
{
    public SvgDrawable()
    {
        ScanProperties<SvgDrawable>();
    }

    /// <summary>The SVG file to display. Ignored while <see cref="SvgContent"/> holds markup.</summary>
    [Display(Name = nameof(GraphicsStrings.Source), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<ImageSource?> Source { get; } = Property.CreateExpression<ImageSource?>();

    /// <summary>
    /// Inline SVG markup, so icons and diagrams can be authored directly in the project without a file.
    /// Non-empty markup takes precedence over <see cref="Source"/>.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.SvgDrawable_SvgContent), ResourceType = typeof(GraphicsStrings))]
    [DataType(DataType.MultilineText)]
    public IExpressionProperty<string?> SvgContent { get; } = Property.CreateExpression<string?>(string.Empty);

    /// <summary>
    /// The display width in logical pixels. 0 (the default) uses the SVG's intrinsic width; setting only
    /// one of <see cref="Width"/> and <see cref="Height"/> scales uniformly, preserving the aspect ratio.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Width), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    [CombinedEditor(nameof(Height), Name = nameof(Strings.Size), ResourceType = typeof(Strings))]
    public IExpressionProperty<float> Width { get; } = Property.CreateAnimatable<float>();

    /// <summary>
    /// The display height in logical pixels. 0 (the default) uses the SVG's intrinsic height; setting only
    /// one of <see cref="Width"/> and <see cref="Height"/> scales uniformly, preserving the aspect ratio.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Height), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> Height { get; } = Property.CreateAnimatable<float>();

    /// <summary>
    /// How the SVG fits when both <see cref="Width"/> and <see cref="Height"/> are set, as CSS
    /// <c>object-fit</c>. The default <see cref="MediaFitMode.Contain"/> applies only while a size is set;
    /// <see cref="MediaFitMode.None"/> keeps the intrinsic size and ignores <see cref="Width"/> and
    /// <see cref="Height"/>.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.MediaFrameFit_FitMode), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<MediaFitMode> FitMode { get; } = Property.CreateAnimatable(MediaFitMode.Contain);

    /// <summary>Where the SVG sits inside the frame when both dimensions are set (CSS <c>object-position</c>).</summary>
    [Display(Name = nameof(GraphicsStrings.MediaFrameFit_FocalPoint), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<RelativePoint> FocalPoint { get; } = Property.CreateAnimatable(RelativePoint.Center);

    /// <summary>
    /// Recolors the drawing with this color, keeping its alpha shape (an <c>SrcIn</c> blend): the usual way
    /// to tint a monochrome SVG icon. Null (the default) keeps the colors the SVG declares.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.SvgDrawable_Tint), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Color?> Tint { get; } = Property.CreateExpression<Color?>();

    public override Resource ToResource(CompositionContext context)
    {
        var resource = new Resource();
        bool versionBumped = true;
        try
        {
            resource.Reconcile(this, context, ref versionBumped);
            return resource;
        }
        catch
        {
            resource.Dispose();
            throw;
        }
    }

    /// <summary>The outcome of fitting an SVG's natural size into the requested display size.</summary>
    /// <param name="FrameSize">The bounds this drawable measures to.</param>
    /// <param name="SourceSize">The SVG's intrinsic size.</param>
    /// <param name="Transform">Scale then translate into the frame; identity at natural size.</param>
    /// <param name="IsFramed">Whether a display size was requested and applied.</param>
    internal readonly record struct Layout(Size FrameSize, Size SourceSize, Matrix Transform, bool IsFramed);

    internal static Layout ComputeLayout(
        Size naturalSize,
        float width,
        float height,
        MediaFitMode fitMode,
        RelativePoint focalPoint)
    {
        bool hasWidth = float.IsFinite(width) && width > 0;
        bool hasHeight = float.IsFinite(height) && height > 0;
        bool hasNatural = float.IsFinite(naturalSize.Width) && float.IsFinite(naturalSize.Height)
                          && naturalSize.Width > 0 && naturalSize.Height > 0;
        if (!hasNatural)
        {
            // Nothing to draw, but an explicit size still reserves its box.
            return new Layout(
                new Size(hasWidth ? width : 0, hasHeight ? height : 0),
                naturalSize,
                Matrix.Identity,
                IsFramed: hasWidth || hasHeight);
        }

        if (fitMode == MediaFitMode.None || (!hasWidth && !hasHeight))
        {
            return new Layout(naturalSize, naturalSize, Matrix.Identity, IsFramed: false);
        }

        if (hasWidth != hasHeight)
        {
            // One dimension pins the uniform scale; the other follows, preserving the aspect ratio.
            float scale = hasWidth ? width / naturalSize.Width : height / naturalSize.Height;
            return new Layout(
                naturalSize * scale,
                naturalSize,
                Matrix.CreateScale(scale, scale),
                IsFramed: true);
        }

        MediaFrameFit.Layout frame = MediaFrameFit.Compute(
            naturalSize, fitMode, width, height, focalPoint, default);
        return new Layout(frame.FrameSize, naturalSize, frame.Transform, frame.IsFramed);
    }

    public new partial class Resource : Drawable.Resource
    {
        private ImageSource? _sourceOriginal;
        private LoadedImage? _inlineImage;
        private string? _inlineContent;
        private string? _svgContent;
        private float _width;
        private float _height;
        private MediaFitMode _fitMode = MediaFitMode.Contain;
        private RelativePoint _focalPoint = RelativePoint.Center;
        private Color? _tint;

        /// <summary>The file resource behind <see cref="SvgDrawable.Source"/>; null while inline markup wins.</summary>
        public ImageSource.Resource? Source { get; private set; }

        public string? SvgContent => _svgContent;

        public float Width => _width;

        public float Height => _height;

        public MediaFitMode FitMode => _fitMode;

        public RelativePoint FocalPoint => _focalPoint;

        public Color? Tint => _tint;

        internal bool HasInlineContent => !string.IsNullOrWhiteSpace(_svgContent);

        internal SKPicture? Picture => _inlineImage?.Picture ?? Source?.Picture;

        internal Size NaturalSize
        {
            get
            {
                SKPicture? picture = Picture;
                if (picture is null)
                {
                    return Size.Empty;
                }

                SKRect cull = picture.CullRect;
                return float.IsFinite(cull.Width) && float.IsFinite(cull.Height) && cull.Width > 0 && cull.Height > 0
                    ? new Size(cull.Width, cull.Height)
                    : Size.Empty;
            }
        }

        public new SvgDrawable? GetOriginal() => (SvgDrawable?)base.GetOriginal();

        public new SvgDrawable RequireOriginal() => (SvgDrawable)base.RequireOriginal();

        private Layout CurrentLayout
            => ComputeLayout(NaturalSize, _width, _height, _fitMode, _focalPoint);

        protected override Size MeasureCore(Size availableSize) => CurrentLayout.FrameSize;

        protected override void OnDraw(GraphicsContext2D context)
        {
            if (Picture is null)
            {
                return;
            }

            Layout layout = CurrentLayout;
            if (!layout.IsFramed)
            {
                context.DrawSvg(this);
                return;
            }

            using (context.PushClip(new Rect(layout.FrameSize)))
            using (layout.Transform.IsIdentity ? default(PushedState) : context.PushTransform(layout.Transform))
            {
                context.DrawSvg(this);
            }
        }

        public override void Reconcile(EngineObject obj, CompositionContext context, ref bool versionBumped)
        {
            base.Reconcile(obj, context, ref versionBumped);
            var svg = (SvgDrawable)obj;
            ResourceReconciler.ReconcileValue(this, context, svg.SvgContent, ref _svgContent, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, svg.Width, ref _width, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, svg.Height, ref _height, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, svg.FitMode, ref _fitMode, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, svg.FocalPoint, ref _focalPoint, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, svg.Tint, ref _tint, ref versionBumped);

            if (HasInlineContent)
            {
                ReleaseFileSource(ref versionBumped);
                if (!string.Equals(_svgContent, _inlineContent, StringComparison.Ordinal))
                {
                    _inlineContent = _svgContent;
                    _inlineImage?.Dispose();
                    _inlineImage = null;
                    try
                    {
                        _inlineImage = LoadedImage.OpenSvgContent(_svgContent!);
                    }
                    catch
                    {
                        // Invalid or empty markup draws nothing instead of failing the frame.
                        _inlineImage = null;
                    }

                    BumpVersion(ref versionBumped);
                }
            }
            else
            {
                if (_inlineImage is not null)
                {
                    _inlineImage.Dispose();
                    _inlineImage = null;
                    _inlineContent = null;
                    BumpVersion(ref versionBumped);
                }

                ReconcileFileSource(svg, context, ref versionBumped);
            }

            if (GetType() == typeof(Resource))
            {
                CompleteReconciliation(context);
            }
        }

        private void ReconcileFileSource(SvgDrawable svg, CompositionContext context, ref bool versionBumped)
        {
            ImageSource? source = context.Get(svg.Source);
            if (source == null ? Source != null : !ReferenceEquals(source, _sourceOriginal))
            {
                ImageSource.Resource? previous = Source;
                _sourceOriginal = source;
                Source = source?.ToResource(context);
                previous?.Dispose();
                BumpVersion(ref versionBumped);
            }
            else if (source != null && Source is { } resource)
            {
                bool sourceChanged = false;
                resource.Reconcile(source, context, ref sourceChanged);
                if (sourceChanged)
                {
                    BumpVersion(ref versionBumped);
                }
            }
        }

        private void ReleaseFileSource(ref bool versionBumped)
        {
            if (Source is null)
            {
                return;
            }

            Source.Dispose();
            Source = null;
            _sourceOriginal = null;
            BumpVersion(ref versionBumped);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Source?.Dispose();
                Source = null;
                _inlineImage?.Dispose();
                _inlineImage = null;
            }

            base.Dispose(disposing);
        }
    }
}
