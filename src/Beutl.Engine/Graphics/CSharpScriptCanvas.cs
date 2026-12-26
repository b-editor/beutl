using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Media.TextFormatting;
using SkiaSharp;

namespace Beutl.Graphics;

public enum CanvasTextAlign
{
    Start,
    End,
    Left,
    Right,
    Center,
}

public enum CanvasTextBaseline
{
    Alphabetic,
    Top,
    Hanging,
    Middle,
    Ideographic,
    Bottom,
}

/// <summary>The text's advance and the ink rectangle relative to the current alignment and baseline.</summary>
public readonly record struct CanvasTextMetrics(float Width, Rect InkBounds);

/// <summary>Draws a script frame in logical pixels. Angles are in radians.</summary>
public sealed class CSharpScriptCanvas : IDisposable
{
    private static readonly SKSamplingOptions s_imageSampling = new(SKCubicResampler.Mitchell);

    private readonly SKCanvas _canvas;
    private readonly FontManager? _fonts;
    private readonly SKPathBuilder _path = new();
    private readonly SKPaint _paint = new();
    private readonly Stack<Style> _savedStyles = new();
    private bool _hasSubpath;
    private Style _style = new()
    {
        Fill = Colors.Black,
        Stroke = Colors.Black,
        Alpha = 1,
        LineWidth = 1,
        FontSize = 10,
        FontWeight = FontWeight.Regular,
        FontStyle = FontStyle.Normal,
    };

    internal CSharpScriptCanvas(SKCanvas canvas, FontManager? fonts)
    {
        _canvas = canvas;
        _fonts = fonts;
    }

    internal bool ClearsContent { get; private set; }

    public Color FillStyle
    {
        get => _style.Fill;
        set => _style.Fill = value;
    }

    public Color StrokeStyle
    {
        get => _style.Stroke;
        set => _style.Stroke = value;
    }

    public float GlobalAlpha
    {
        get => _style.Alpha;
        set
        {
            if (value is >= 0 and <= 1)
                _style.Alpha = value;
        }
    }

    public float LineWidth
    {
        get => _style.LineWidth;
        set
        {
            if (float.IsFinite(value) && value > 0)
                _style.LineWidth = value;
        }
    }

    public StrokeCap LineCap
    {
        get => _style.LineCap;
        set => _style.LineCap = value;
    }

    public StrokeJoin LineJoin
    {
        get => _style.LineJoin;
        set => _style.LineJoin = value;
    }

    public CanvasTextAlign TextAlign
    {
        get => _style.TextAlign;
        set => _style.TextAlign = value;
    }

    public CanvasTextBaseline TextBaseline
    {
        get => _style.TextBaseline;
        set => _style.TextBaseline = value;
    }

    public void Save()
    {
        _savedStyles.Push(_style);
        _canvas.Save();
    }

    public void Restore()
    {
        if (_savedStyles.TryPop(out var style))
        {
            _style = style;
            _canvas.Restore();
        }
    }

    public void Translate(float x, float y) => _canvas.Translate(x, y);

    public void Rotate(double radians) => _canvas.RotateRadians((float)(radians % Math.Tau));

    public void Scale(float x, float y) => _canvas.Scale(x, y);

    public void Transform(float a, float b, float c, float d, float e, float f) =>
        _canvas.Concat(new SKMatrix(a, c, e, b, d, f, 0, 0, 1));

    public void SetLineDash(params float[] segments)
    {
        if (segments.Any(segment => segment < 0 || !float.IsFinite(segment)))
            return;
        _style.Dashes = segments.Length % 2 == 0 ? [.. segments] : [.. segments, .. segments];
    }

    public void BeginPath()
    {
        _path.Reset();
        _hasSubpath = false;
    }

    // Path coordinates are transformed when added. Save and Restore affect the style and transform, not the path.
    public void MoveTo(float x, float y) => MoveTo(Map(x, y));

    public void LineTo(float x, float y) => ConnectTo(Map(x, y));

    public void QuadraticCurveTo(float cpx, float cpy, float x, float y)
    {
        SKPoint control = Map(cpx, cpy);
        if (!_hasSubpath)
            MoveTo(control);
        _path.QuadTo(control, Map(x, y));
    }

    public void BezierCurveTo(float cp1x, float cp1y, float cp2x, float cp2y, float x, float y)
    {
        SKPoint control = Map(cp1x, cp1y);
        if (!_hasSubpath)
            MoveTo(control);
        _path.CubicTo(control, Map(cp2x, cp2y), Map(x, y));
    }

    public void Arc(float x, float y, float r, double start, double end, bool counterclockwise = false) =>
        Ellipse(x, y, r, r, 0, start, end, counterclockwise);

    public void Ellipse(
        float x,
        float y,
        float radiusX,
        float radiusY,
        double rotation,
        double start,
        double end,
        bool counterclockwise = false
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(radiusX);
        ArgumentOutOfRangeException.ThrowIfNegative(radiusY);
        if (
            !float.IsFinite(radiusX)
            || !float.IsFinite(radiusY)
            || !double.IsFinite(rotation)
            || !double.IsFinite(start)
            || !double.IsFinite(end)
        )
            return;

        double delta = end - start;
        double sweep = counterclockwise ? -GetClockwiseSweep(-delta) : GetClockwiseSweep(delta);
        start %= Math.Tau;
        SKMatrix transform = SKMatrix.Concat(
            _canvas.TotalMatrix,
            SKMatrix.CreateRotation((float)(rotation % Math.Tau), x, y)
        );
        ConnectTo(At(start));

        // Each rational quadratic covers up to a quarter turn and stays an ellipse under affine transforms.
        int segments = (int)Math.Ceiling(Math.Abs(sweep) / (Math.PI / 2));
        for (int i = 0; i < segments; i++)
        {
            double step = sweep / segments;
            double angle = start + i * step;
            double weight = Math.Cos(step / 2);
            _path.ConicTo(At(angle + step / 2, 1 / weight), At(angle + step), (float)weight);
        }

        SKPoint At(double angle, double scale = 1) =>
            transform.MapPoint(
                x + (float)(radiusX * Math.Cos(angle) * scale),
                y + (float)(radiusY * Math.Sin(angle) * scale)
            );

        static double GetClockwiseSweep(double delta)
        {
            if (delta >= Math.Tau)
                return Math.Tau;
            double sweep = delta % Math.Tau;
            return sweep < 0 ? sweep + Math.Tau : sweep;
        }
    }

    public void Rect(float x, float y, float w, float h)
    {
        MoveTo(x, y);
        LineTo(x + w, y);
        LineTo(x + w, y + h);
        LineTo(x, y + h);
        ClosePath();
    }

    public void RoundRect(float x, float y, float w, float h, float r)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(r);
        if (r == 0 || w == 0 || h == 0)
        {
            Rect(x, y, w, h);
            return;
        }

        var rect = GetRect(x, y, w, h);
        float radius = Math.Min(r, Math.Min(rect.Width, rect.Height) / 2);
        var direction = (w < 0) == (h < 0) ? SKPathDirection.Clockwise : SKPathDirection.CounterClockwise;
        using var rounded = new SKPathBuilder();
        rounded.AddRoundRect(rect, radius, radius, direction);
        using SKPath path = rounded.Detach();
        _path.AddPath(path, _canvas.TotalMatrix);
        _hasSubpath = true;
    }

    public void ClosePath() => _path.Close();

    public void Fill()
    {
        using SKPath path = _path.Snapshot();
        using var restore = new SKAutoCanvasRestore(_canvas);
        _canvas.ResetMatrix();
        _canvas.DrawPath(path, GetPaint(FillStyle));
    }

    public void Stroke()
    {
        if (!_canvas.TotalMatrix.TryInvert(out SKMatrix inverse))
            return;
        using SKPath path = _path.Snapshot();
        // The path is fixed in canvas space, while the stroke width and dashes use the current transform.
        path.Transform(inverse);
        _canvas.DrawPath(path, GetPaint(StrokeStyle, stroke: true));
    }

    public void FillRect(float x, float y, float w, float h) =>
        _canvas.DrawRect(GetRect(x, y, w, h), GetPaint(FillStyle));

    public void StrokeRect(float x, float y, float w, float h) =>
        _canvas.DrawRect(GetRect(x, y, w, h), GetPaint(StrokeStyle, stroke: true));

    public void ClearRect(float x, float y, float w, float h)
    {
        ClearsContent = true;
        SKPaint paint = GetPaint(Colors.Black);
        paint.Color = SKColors.Black;
        paint.BlendMode = SKBlendMode.Clear;
        _canvas.DrawRect(GetRect(x, y, w, h), paint);
    }

    public void SetFont(
        string family,
        float size,
        FontWeight weight = FontWeight.Regular,
        FontStyle style = FontStyle.Normal
    )
    {
        if (!float.IsFinite(size) || size <= 0)
            return;
        _style.Font = string.IsNullOrWhiteSpace(family) ? FontFamily.Default : new FontFamily(family);
        _style.FontSize = size;
        _style.FontWeight = weight;
        _style.FontStyle = style;
    }

    public CanvasTextMetrics MeasureText(string text)
    {
        using FormattedText formatted = ShapeText(text);
        return new CanvasTextMetrics(formatted.Bounds.Width, formatted.ActualBounds.Translate(TextOffset(formatted)));
    }

    public void FillText(string text, float x, float y)
    {
        using FormattedText formatted = ShapeText(text);
        if (formatted.GetTextBlob() is { } blob)
        {
            Vector offset = TextOffset(formatted);
            SKPaint paint = GetPaint(FillStyle);
            // The picture is replayed on the GPU as well, where a glyph's color would round as TextBlock's once did.
            ImmediateCanvas.KeepTextColorExactOnGpu(paint);
            _canvas.DrawText(blob, x + offset.X, y + offset.Y, paint);
        }
    }

    public void StrokeText(string text, float x, float y)
    {
        using FormattedText formatted = ShapeText(text);
        using var restore = new SKAutoCanvasRestore(_canvas);
        Vector offset = TextOffset(formatted);
        _canvas.Translate(x + offset.X, y + offset.Y);
        _canvas.DrawPath(formatted.GetFillPath(), GetPaint(StrokeStyle, stroke: true));
    }

    public void DrawImage(ImageSource.Resource? image, float x, float y)
    {
        if (image is not null)
            DrawImage(image, x, y, image.FrameSize.Width, image.FrameSize.Height);
    }

    public void DrawImage(ImageSource.Resource? image, float x, float y, float w, float h)
    {
        if (image is null || image.FrameSize.Width == 0 || image.FrameSize.Height == 0 || w == 0 || h == 0)
            return;

        SKRect destination = GetRect(x, y, w, h);
        if (image.Picture is { } picture)
        {
            using var restore = new SKAutoCanvasRestore(_canvas);
            _canvas.ClipRect(destination);
            _canvas.Translate(destination.Left, destination.Top);
            _canvas.Scale(destination.Width / image.FrameSize.Width, destination.Height / image.FrameSize.Height);
            _canvas.DrawPicture(picture, GlobalAlpha == 1 ? null : GetPaint(Colors.White));
        }
        else if (image.CachedImage is { } pixels)
        {
            _canvas.DrawImage(pixels, destination, s_imageSampling, GetPaint(Colors.White));
        }
    }

    private void MoveTo(SKPoint point)
    {
        _path.MoveTo(point);
        _hasSubpath = true;
    }

    private void ConnectTo(SKPoint point)
    {
        if (_hasSubpath)
            _path.LineTo(point);
        else
            MoveTo(point);
    }

    private SKPoint Map(float x, float y) => _canvas.TotalMatrix.MapPoint(x, y);

    private static SKRect GetRect(float x, float y, float w, float h) =>
        new(x + Math.Min(w, 0), y + Math.Min(h, 0), x + Math.Max(w, 0), y + Math.Max(h, 0));

    private SKPaint GetPaint(Color color, bool stroke = false)
    {
        _paint.Reset();
        _paint.IsAntialias = true;
        _paint.Color = color.ToSKColor().WithAlpha((byte)MathF.Round(color.A * GlobalAlpha));
        if (stroke)
        {
            _paint.Style = SKPaintStyle.Stroke;
            _paint.StrokeWidth = LineWidth;
            _paint.StrokeCap = (SKStrokeCap)LineCap;
            _paint.StrokeJoin = (SKStrokeJoin)LineJoin;
            _paint.StrokeMiter = 10;
            if (_style.Dashes is { Length: > 0 } dashes)
            {
                using SKPathEffect? effect = SKPathEffect.CreateDash(dashes, 0);
                _paint.PathEffect = effect;
            }
        }

        return _paint;
    }

    private FormattedText ShapeText(string text) =>
        new(_fonts ?? throw new InvalidOperationException("Script text requires CompositionContext.Fonts."))
        {
            Text = text.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Replace('\f', ' '),
            Font = _style.Font ?? FontFamily.Default,
            Size = _style.FontSize,
            Weight = _style.FontWeight,
            Style = _style.FontStyle,
        };

    private Vector TextOffset(FormattedText text)
    {
        float x = TextAlign switch
        {
            CanvasTextAlign.Center => -text.Bounds.Width / 2,
            CanvasTextAlign.Right or CanvasTextAlign.End => -text.Bounds.Width,
            _ => 0,
        };
        FontMetrics metrics = text.Metrics;
        float y = TextBaseline switch
        {
            CanvasTextBaseline.Top => -metrics.Ascent,
            CanvasTextBaseline.Hanging => -metrics.Ascent * 0.8f,
            CanvasTextBaseline.Middle => -(metrics.Ascent + metrics.Descent) / 2,
            CanvasTextBaseline.Ideographic or CanvasTextBaseline.Bottom => -metrics.Descent,
            _ => 0,
        };
        return new Vector(x, y);
    }

    void IDisposable.Dispose()
    {
        _paint.Dispose();
        _path.Dispose();
    }

    private struct Style
    {
        public Color Fill;
        public Color Stroke;
        public float Alpha;
        public float LineWidth;
        public StrokeCap LineCap;
        public StrokeJoin LineJoin;
        public float[]? Dashes;
        public FontFamily? Font;
        public float FontSize;
        public FontWeight FontWeight;
        public FontStyle FontStyle;
        public CanvasTextAlign TextAlign;
        public CanvasTextBaseline TextBaseline;
    }
}
