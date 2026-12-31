using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Beutl.Controls;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using SkiaSharp;
using BtlMatrix = Beutl.Graphics.Matrix;
using BtlRect = Beutl.Graphics.Rect;
using Point = Avalonia.Point;
using Rect = Avalonia.Rect;
using Vector = Avalonia.Vector;

namespace Beutl.Views;

// The caret and the selection of the text that is edited in the preview. The points are those of the preview image, and lines have
// the same width at any zoom.
internal sealed partial class TextEditOverlay : Control
{
    private const double CaretWidth = 2;
    // Between the letters and the box around them, in pixels of the screen.
    private const double BoxMargin = 5;
    private static readonly TimeSpan s_blinkTime = TimeSpan.FromMilliseconds(530);
    private static readonly Color s_accentColor = Color.FromRgb(0x1E, 0x90, 0xFF);
    private static readonly IImmutableSolidColorBrush s_accent = new ImmutableSolidColorBrush(s_accentColor);
    // Under the caret, which would not be seen on a picture of its color.
    private static readonly IImmutableSolidColorBrush s_halo = new ImmutableSolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));

    private readonly DispatcherTimer _blink;
    private Content? _content;

    static TextEditOverlay()
    {
        AffectsRender<TextEditOverlay>(ZoomProperty);
    }

    public TextEditOverlay()
    {
        IsHitTestVisible = false;
        _blink = new DispatcherTimer(s_blinkTime, DispatcherPriority.Background, (_, _) =>
        {
            IsCaretVisible = !IsCaretVisible;
            HdrOverlay.InvalidateVisual(this);
        });
        _blink.Stop();
    }

    // The preview's zoom.
    [GeneratedStyledProperty(DefaultValue = 1.0)]
    public partial double Zoom { get; set; }

    // The selection goes from Start to End, and the letters from ComposedStart to ComposedEnd are not decided yet.
    internal sealed record Content(
        TextCharacterMap Map, BtlMatrix ToImage, int Start, int End, int Caret, bool IsAtLineEnd, int ComposedStart, int ComposedEnd);

    internal Content? Shown => _content;

    internal bool IsCaretVisible { get; private set; }

    public void Show(Content? content)
    {
        if (Equals(_content, content)) return;

        _content = content;
        // A caret that moves is seen all the time.
        _blink.Stop();
        IsCaretVisible = content is not null && content.Start == content.End;
        if (IsCaretVisible) _blink.Start();
        HdrOverlay.InvalidateVisual(this);
    }

    // The corners of the box around the letters.
    internal Point[] GetBox(Content content)
    {
        double margin = BoxMargin / Zoom;
        Point[] corners = ToPoints(content, new BtlRect(content.Map.EditedSize));
        // Out along the sides of the text, also where it is turned, stretched or empty.
        Point[] unit = ToPoints(content, new BtlRect(0, 0, 1, 1));
        Vector across = Direction(unit[0], unit[1]) * margin, down = Direction(unit[0], unit[3]) * margin;
        return [corners[0] - across - down, corners[1] + across - down, corners[2] + across + down, corners[3] - across + down];

        static Vector Direction(Point from, Point to)
        {
            Vector side = to - from;
            return side.SquaredLength > 0 ? side / side.Length : default;
        }
    }

    // Whether a press on the point is for the text.
    internal bool Contains(Point point)
    {
        if (_content is not { } content) return false;

        Point[] box = GetBox(content);
        bool inside = false;
        for (int i = 0, j = 3; i < 4; j = i++)
        {
            if (box[i].Y > point.Y != box[j].Y > point.Y
                && point.X < ((box[j].X - box[i].X) * (point.Y - box[i].Y) / (box[j].Y - box[i].Y)) + box[i].X)
            {
                inside = !inside;
            }
        }

        return inside;
    }

    // The ends of the caret.
    internal (Point From, Point To) GetCaret(Content content)
    {
        Point[] corners = ToPoints(content, content.Map.GetCaret(content.Caret, content.IsAtLineEnd));
        return (corners[0], corners[2]);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_content is not { } content) return;

        context.DrawGeometry(null, new ImmutablePen(s_accent, 1 / Zoom), new PolylineGeometry(GetBox(content), isFilled: true));
        if (content.Start != content.End) context.Custom(new SelectionDrawOperation(new Rect(Bounds.Size), content));
        foreach (BtlRect box in content.Map.GetBoxes(content.ComposedStart, content.ComposedEnd))
        {
            // Below the letters of a row, and to the right of those of a column.
            Point[] corners = ToPoints(content, box);
            DrawLine(context, content.Map.IsVertical ? corners[1] : corners[3], corners[2]);
        }

        if (!IsCaretVisible) return;

        (Point from, Point to) = GetCaret(content);
        DrawLine(context, from, to);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _blink.Stop();
    }

    private void DrawLine(DrawingContext context, Point from, Point to)
    {
        context.DrawLine(new ImmutablePen(s_halo, (CaretWidth + 1) / Zoom), from, to);
        context.DrawLine(new ImmutablePen(s_accent, CaretWidth / Zoom), from, to);
    }

    private static Point[] ToPoints(Content content, BtlRect box)
        => [.. new[] { box.TopLeft, box.TopRight, box.BottomRight, box.BottomLeft }.Select(corner => content.ToImage.Transform(corner).ToAvaPoint())];

    // The selection looks as if it was behind the letters, which keep their colors: it leaves out what they cover. Only letters that
    // are pictures have a light tint, as their shape is not known.
    private sealed class SelectionDrawOperation(Rect bounds, Content content) : ICustomDrawOperation
    {
        private static readonly SKColor s_color = new(0x25, 0x63, 0xEB, 0x99);
        private static readonly SKColor s_tint = new(0x25, 0x63, 0xEB, 0x4D);

        private readonly Content _content = content;

        public Rect Bounds { get; } = bounds;

        public void Dispose()
        {
        }

        public bool Equals(ICustomDrawOperation? other)
            => other is SelectionDrawOperation draw && draw.Bounds == Bounds && draw._content == _content;

        public bool HitTest(Point p) => false;

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } leaseFeature) return;

            using ISkiaSharpApiLease lease = leaseFeature.Lease();
            SKCanvas canvas = lease.SkCanvas;
            TextCharacterMap map = _content.Map;
            // As one path, the boxes of two lines have no seam between them.
            using var builder = new SKPathBuilder();
            foreach (BtlRect box in map.GetBoxes(_content.Start, _content.End)) builder.AddRect(box.ToSKRect());
            using SKPath boxes = builder.Detach();
            using var paint = new SKPaint { IsAntialias = true };

            int count = canvas.Save();
            canvas.Concat(_content.ToImage.ToSKMatrix());
            canvas.Save();
            foreach (string outline in map.Outlines)
            {
                using SKPath letters = SKPath.ParseSvgPathData(outline);
                canvas.ClipPath(letters, SKClipOperation.Difference, antialias: true);
            }

            foreach (BtlRect picture in map.Pictures) canvas.ClipRect(picture.ToSKRect(), SKClipOperation.Difference, antialias: true);
            paint.Color = s_color;
            canvas.DrawPath(boxes, paint);
            canvas.Restore();

            paint.Color = s_tint;
            canvas.ClipPath(boxes, antialias: true);
            foreach (BtlRect picture in map.Pictures) canvas.DrawRect(picture.ToSKRect(), paint);
            canvas.RestoreToCount(count);
        }
    }
}
