using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Media;

namespace Beutl.Graphics;

/// <summary>
/// Computes how <see cref="SourceImage"/> and <see cref="SourceVideo"/> media lands inside a target frame:
/// the shared <c>object-fit</c> math behind <see cref="MediaFitMode"/>, <see cref="RelativePoint"/> focal
/// positioning in the style of CSS <c>object-position</c>, and rounded-corner clipping.
/// </summary>
internal static class MediaFrameFit
{
    /// <summary>
    /// The outcome of fitting media of one natural size into a frame.
    /// </summary>
    /// <param name="FrameSize">The bounds the drawable measures and clips to: the frame when framing is
    /// active, otherwise the natural source size.</param>
    /// <param name="SourceSize">The media's natural size.</param>
    /// <param name="DisplayRect">Where the resized media lands in the drawable's own coordinates. For
    /// <see cref="MediaFitMode.Cover"/> this overflows <paramref name="FrameSize"/> on one axis and the clip
    /// keeps only the part inside.</param>
    /// <param name="Scale">The factor applied to the media on each axis.</param>
    /// <param name="Transform">Scale then translate by the focal offset; identity when nothing is framed.</param>
    /// <param name="IsFramed">Whether a positive frame size was requested for a mode other than
    /// <see cref="MediaFitMode.None"/> and the media has a usable natural size.</param>
    /// <param name="HasClip">Whether drawing clips to <paramref name="FrameSize"/>: always when framed, and
    /// whenever a corner radius rounds the corners of otherwise natural media.</param>
    internal readonly record struct Layout(
        Size FrameSize,
        Size SourceSize,
        Rect DisplayRect,
        Vector Scale,
        Matrix Transform,
        bool IsFramed,
        bool HasClip);

    /// <summary>The size <c>MeasureCore</c> reports: the frame when framing is active, the natural size otherwise.</summary>
    internal static Size ResolveBounds(Size sourceSize, MediaFitMode fitMode, float frameWidth, float frameHeight)
        => HasFrame(fitMode, frameWidth, frameHeight) ? new Size(frameWidth, frameHeight) : sourceSize;

    internal static Layout Compute(
        Size sourceSize,
        MediaFitMode fitMode,
        float frameWidth,
        float frameHeight,
        RelativePoint focalPoint,
        CornerRadius cornerRadius)
    {
        Size frameSize = ResolveBounds(sourceSize, fitMode, frameWidth, frameHeight);
        bool hasUsableSource = IsUsable(sourceSize);
        bool isFramed = hasUsableSource && HasFrame(fitMode, frameWidth, frameHeight);
        if (!isFramed)
        {
            // A corner radius on its own still rounds the natural media; everything else is untouched.
            return new Layout(
                frameSize,
                sourceSize,
                new Rect(sourceSize),
                new Vector(1, 1),
                Matrix.Identity,
                IsFramed: false,
                HasClip: hasUsableSource && HasCornerRadius(cornerRadius));
        }

        Vector scale = fitMode switch
        {
            MediaFitMode.Fill => new Vector(frameWidth / sourceSize.Width, frameHeight / sourceSize.Height),
            MediaFitMode.Cover => Uniform(MathF.Max(
                frameWidth / sourceSize.Width, frameHeight / sourceSize.Height)),
            MediaFitMode.ScaleDown => Uniform(MathF.Min(1,
                MathF.Min(frameWidth / sourceSize.Width, frameHeight / sourceSize.Height))),
            MediaFitMode.Contain => Uniform(MathF.Min(
                frameWidth / sourceSize.Width, frameHeight / sourceSize.Height)),
            _ => new Vector(1, 1),
        };
        var displayed = new Size(sourceSize.Width * scale.X, sourceSize.Height * scale.Y);
        var slack = new Size(frameSize.Width - displayed.Width, frameSize.Height - displayed.Height);

        // CSS object-position: a relative focal point takes that fraction of the slack (negative when the
        // media overflows for Cover, so 0 keeps the start, 0.5 centres and 1 keeps the end), while an
        // absolute one is a pixel offset from the frame's top-left. ToPixels resolves both against slack.
        Point offset = focalPoint.ToPixels(slack);
        Matrix transform = Matrix.CreateScale(scale.X, scale.Y) * Matrix.CreateTranslation(offset);
        return new Layout(
            frameSize,
            sourceSize,
            new Rect(offset, displayed),
            scale,
            transform,
            IsFramed: true,
            HasClip: true);
    }

    /// <summary>Whether any corner radius is set, so the frame clip is rounded instead of rectangular.</summary>
    internal static bool HasCornerRadius(CornerRadius cornerRadius)
        => cornerRadius.TopLeft != 0 || cornerRadius.TopRight != 0
           || cornerRadius.BottomRight != 0 || cornerRadius.BottomLeft != 0;

    /// <summary>Clips drawing to the layout's frame, rounded when a corner radius is set.</summary>
    internal static PushedState PushFrameClip(
        GraphicsContext2D context, Layout layout, CornerRadius cornerRadius, Geometry.Resource? roundedClip)
        => HasCornerRadius(cornerRadius) && roundedClip is not null
            ? context.PushClip(roundedClip)
            : context.PushClip(new Rect(layout.FrameSize));

    private static bool HasFrame(MediaFitMode fitMode, float frameWidth, float frameHeight)
        => fitMode != MediaFitMode.None
           && float.IsFinite(frameWidth) && float.IsFinite(frameHeight)
           && frameWidth > 0 && frameHeight > 0;

    private static bool IsUsable(Size size)
        => float.IsFinite(size.Width) && float.IsFinite(size.Height) && size.Width > 0 && size.Height > 0;

    private static Vector Uniform(float scale) => new(scale, scale);
}

/// <summary>
/// Owns the rounded-rectangle geometry a framed drawable clips to, the same way a shape owns its geometry:
/// the geometry object is created and reconfigured from the evaluated frame size and corner radius only
/// while a corner radius is set, and its resource is kept alive for as long as the owning resource is.
/// Unrounded media needs no geometry at all: drawing falls back to a rectangular clip.
/// </summary>
internal sealed class MediaFrameClip : IDisposable
{
    private RoundedRectGeometry? _geometry;
    private Geometry.Resource? _resource;

    public Geometry.Resource? Resource => _resource;

    /// <summary>Reconfigures the clip geometry; returns whether its resource changed.</summary>
    public bool Sync(Size frameSize, CornerRadius cornerRadius, CompositionContext context)
    {
        if (cornerRadius == default)
        {
            // Nothing rounds the corners, so no geometry or resource is allocated; drawing clips
            // to a plain rect instead. Drop any geometry left over from a previous rounded frame.
            bool hadClip = _resource is not null;
            _resource?.Dispose();
            _resource = null;
            _geometry = null;
            return hadClip;
        }

        _geometry ??= new RoundedRectGeometry();
        _geometry.Width.Value = Math.Max(frameSize.Width, 0);
        _geometry.Height.Value = Math.Max(frameSize.Height, 0);
        _geometry.CornerRadius.Value = cornerRadius;

        bool changed = false;
        ResourceReconciler.ReconcileResource(context, _geometry, ref _resource, ref changed);
        return changed;
    }

    public void Dispose()
    {
        _resource?.Dispose();
        _resource = null;
        _geometry = null;
    }
}
