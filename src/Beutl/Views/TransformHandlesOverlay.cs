using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using AvaPoint = Avalonia.Point;
using AvaRect = Avalonia.Rect;
using AvaVector = Avalonia.Vector;
using BtlDrawable = Beutl.Graphics.Drawable;
using BtlMatrix = Beutl.Graphics.Matrix;
using BtlPoint = Beutl.Graphics.Point;
using BtlRect = Beutl.Graphics.Rect;
using Element = Beutl.ProjectSystem.Element;

namespace Beutl.Views;

internal sealed partial class TransformHandlesOverlay : Control
{
    private const double HandleSize = 8.0;
    private const double EdgeHandleLength = 14.0;
    private const double LineEndHandleLength = 22.0;
    private const double RotateOuterDistance = 18.0;
    private const double CenterMarkerRadius = 4.0;

    private static readonly ImmutableSolidColorBrush s_handleFill = new(Color.FromRgb(0xF0, 0xF0, 0xF0));
    private static readonly ImmutableSolidColorBrush s_accentFill = new(Color.FromRgb(0x1E, 0x90, 0xFF));
    private static readonly IPen s_handleStroke = new ImmutablePen(s_accentFill, 1.5);
    private static readonly IPen s_lineEndStroke = new ImmutablePen(s_handleFill, 1.5);
    private static readonly IPen s_boxStroke = new ImmutablePen(s_accentFill, 1.0);

    private static readonly HandleKind[] s_cornerKinds =
        [HandleKind.TopLeft, HandleKind.TopRight, HandleKind.BottomRight, HandleKind.BottomLeft];

    // The edge from corner i to corner i + 1.
    private static readonly HandleKind[] s_edgeKinds =
        [HandleKind.Top, HandleKind.Right, HandleKind.Bottom, HandleKind.Left];

    private static readonly Cursor s_cursorCorner1 = new(StandardCursorType.TopLeftCorner);
    private static readonly Cursor s_cursorCorner2 = new(StandardCursorType.TopRightCorner);
    private static readonly Cursor s_cursorWE = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor s_cursorRotate = new(StandardCursorType.Hand);
    private static readonly Cursor s_cursorMove = new(StandardCursorType.SizeAll);

    private BtlDrawable? _drawable;
    private Element? _element;
    private BtlRect _localBounds;
    private BtlMatrix _userMatrix = BtlMatrix.Identity;
    private PlayerViewportTransform? _viewport;
    private readonly AvaPoint[] _imageCorners = new AvaPoint[4];
    private AvaPoint _pivotImage;

    private bool HasShape =>
        _drawable != null
        && _localBounds.Width > 0
        && _localBounds.Height > 0
        && _viewport != null
        && _userMatrix.HasInverse;

    public enum HandleKind
    {
        None,
        TopLeft,
        Top,
        TopRight,
        Right,
        BottomRight,
        Bottom,
        BottomLeft,
        Left,
        Rotate,
        Center,
    }

    public TransformHandlesOverlay()
    {
        IsHitTestVisible = false;
    }

    public BtlDrawable? Drawable => _drawable;

    public Element? Element => _element;

    // The box in the drawable's own space, which does not have to start at its origin.
    public BtlRect LocalBounds => _localBounds;

    public BtlMatrix UserMatrix => _userMatrix;

    public double FrameScale => _viewport?.FrameScale ?? 1;

    public PlayerViewportTransform? Viewport => _viewport;

    public BtlPoint PivotLocal { get; private set; }

    // The direction of the lines of a text that is wrapped. The handles at their ends change how long they are, and look different.
    public Orientation? LineDirection
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            HdrOverlay.InvalidateVisual(this);
        }
    }

    public AvaPoint PivotImage => _pivotImage;

    // Whether something else is edited on the object. It keeps its place.
    public bool HidesHandles
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            HdrOverlay.InvalidateVisual(this);
        }
    }

    public void Update(
        BtlDrawable? drawable,
        Element? element,
        BtlRect localBounds,
        BtlMatrix userMatrix,
        BtlPoint pivotLocal,
        PlayerViewportTransform viewport)
    {
        if (ReferenceEquals(_drawable, drawable)
            && ReferenceEquals(_element, element)
            && _localBounds == localBounds
            && _userMatrix == userMatrix
            && ReferenceEquals(_viewport, viewport)
            && PivotLocal == pivotLocal)
        {
            return;
        }

        _drawable = drawable;
        _element = element;
        _localBounds = localBounds;
        _userMatrix = userMatrix;
        _viewport = viewport;
        PivotLocal = pivotLocal;

        RecomputeImageGeometry();
        HdrOverlay.InvalidateVisual(this);
    }

    public void Clear()
    {
        // Every new frame clears the handles again while nothing is selected, and drawing nothing again changes nothing.
        bool drewNothing = !HasShape;
        ClearEditingHandles();
        _drawable = null;
        _element = null;
        _localBounds = default;
        _userMatrix = BtlMatrix.Identity;
        if (!drewNothing)
            HdrOverlay.InvalidateVisual(this);
    }

    private void RecomputeImageGeometry()
    {
        if (!HasShape) return;

        _imageCorners[0] = LocalToImage(_localBounds.Left, _localBounds.Top);
        _imageCorners[1] = LocalToImage(_localBounds.Right, _localBounds.Top);
        _imageCorners[2] = LocalToImage(_localBounds.Right, _localBounds.Bottom);
        _imageCorners[3] = LocalToImage(_localBounds.Left, _localBounds.Bottom);
        _pivotImage = LocalToImage(PivotLocal.X, PivotLocal.Y);
    }

    private AvaPoint LocalToImage(double lx, double ly)
    {
        BtlPoint p = _userMatrix.Transform(new BtlPoint((float)lx, (float)ly));
        return _viewport!.ToPreview(p.ToAvaPoint());
    }

    private AvaPoint LocalEdgeMid(int cornerA, int cornerB)
    {
        AvaPoint a = _imageCorners[cornerA];
        AvaPoint b = _imageCorners[cornerB];
        return new AvaPoint((a.X + b.X) / 2.0, (a.Y + b.Y) / 2.0);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        RenderSelectionBoxes(context);
        RenderSnapLines(context);
        if (!HasShape) return;
        if (HidesHandles) return;
        if (!ShowsTransformHandles)
        {
            RenderEditingHandles(context);
            return;
        }

        DrawBox(context, _imageCorners);

        context.DrawEllipse(s_accentFill, null,
            new AvaRect(
                _pivotImage.X - CenterMarkerRadius,
                _pivotImage.Y - CenterMarkerRadius,
                CenterMarkerRadius * 2,
                CenterMarkerRadius * 2));

        for (int i = 0; i < 4; i++)
        {
            DrawCornerHandle(context, _imageCorners[i]);
        }

        for (int i = 0; i < 4; i++)
        {
            int next = (i + 1) % 4;
            DrawEdgeHandle(context, LocalEdgeMid(i, next), _imageCorners[next] - _imageCorners[i], IsLineEnd(i));
        }

        RenderEditingHandles(context);
    }

    private static void DrawCornerHandle(DrawingContext context, AvaPoint p)
    {
        var r = new AvaRect(p.X - HandleSize / 2, p.Y - HandleSize / 2, HandleSize, HandleSize);
        context.DrawRectangle(s_handleFill, s_handleStroke, r);
    }

    // axis is the corner→corner direction vector. Draws a slim rectangle along that axis (so it tracks rotation).
    private static void DrawEdgeHandle(DrawingContext context, AvaPoint p, Avalonia.Vector axis, bool isLineEnd)
    {
        double len = axis.Length;
        if (len < 1e-6)
        {
            DrawCornerHandle(context, p);
            return;
        }
        double angle = Math.Atan2(axis.Y, axis.X);
        using (context.PushTransform(Matrix.CreateRotation(angle) * Matrix.CreateTranslation(p.X, p.Y)))
        {
            double length = isLineEnd ? LineEndHandleLength : EdgeHandleLength;
            var r = new AvaRect(-length / 2, -HandleSize / 2, length, HandleSize);
            context.DrawRectangle(isLineEnd ? s_accentFill : s_handleFill, isLineEnd ? s_lineEndStroke : s_handleStroke, r);
        }
    }

    // Whether lines start or end at the edge from corner index to the next one.
    private bool IsLineEnd(int index)
        => LineDirection == (s_edgeKinds[index] is HandleKind.Left or HandleKind.Right ? Orientation.Horizontal : Orientation.Vertical);

    public HandleKind HitTest(AvaPoint imagePoint)
    {
        if (!HasShape || HidesHandles || !ShowsTransformHandles) return HandleKind.None;

        double tol = HandleSize / 2 + 2;
        double centerTol = CenterMarkerRadius + 2;

        if (AvaPoint.Distance(imagePoint, _pivotImage) <= centerTol)
            return HandleKind.Center;

        // On a box only a few pixels across the handles overlap, so the nearest one is the one aimed at.
        HandleKind nearest = HandleKind.None;
        double nearestDistance = double.PositiveInfinity;
        for (int i = 0; i < 4; i++)
        {
            double distance = AvaPoint.Distance(imagePoint, _imageCorners[i]);
            if (distance <= tol && distance < nearestDistance)
            {
                nearest = s_cornerKinds[i];
                nearestDistance = distance;
            }
        }

        if (nearest != HandleKind.None) return nearest;

        for (int i = 0; i < 4; i++)
        {
            double distance = EdgeHandleDistance(
                imagePoint, _imageCorners[i], _imageCorners[(i + 1) % 4], IsLineEnd(i) ? LineEndHandleLength : EdgeHandleLength);
            if (distance < nearestDistance)
            {
                nearest = s_edgeKinds[i];
                nearestDistance = distance;
            }
        }

        if (nearest != HandleKind.None) return nearest;

        if (!IsPointInsidePolygon(imagePoint))
        {
            for (int i = 0; i < 4; i++)
            {
                if (AvaPoint.Distance(imagePoint, _imageCorners[i]) <= RotateOuterDistance)
                    return HandleKind.Rotate;
            }
        }

        // Return None inside the box so selection toggling, double-click and body drags go through the
        // normal renderer hit-test.
        return HandleKind.None;
    }

    // How far p is from the edge handle between a and b, or infinity when p is outside it.
    private static double EdgeHandleDistance(AvaPoint p, AvaPoint a, AvaPoint b, double length)
    {
        AvaVector edge = b - a;
        double len = edge.Length;
        if (len < 1e-6) return double.PositiveInfinity;
        AvaVector u = edge / len;
        AvaPoint mid = new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        AvaVector d = p - mid;
        double along = d.X * u.X + d.Y * u.Y;
        double perp = d.X * -u.Y + d.Y * u.X;
        return Math.Abs(along) <= length / 2 + 2 && Math.Abs(perp) <= HandleSize / 2 + 2
            ? AvaPoint.Distance(p, mid)
            : double.PositiveInfinity;
    }

    private bool IsPointInsidePolygon(AvaPoint p)
    {
        bool inside = false;
        for (int i = 0, j = 3; i < 4; j = i++)
        {
            AvaPoint pi = _imageCorners[i];
            AvaPoint pj = _imageCorners[j];
            if (((pi.Y > p.Y) != (pj.Y > p.Y)) &&
                (p.X < (pj.X - pi.X) * (p.Y - pi.Y) / (pj.Y - pi.Y + 1e-12) + pi.X))
            {
                inside = !inside;
            }
        }
        return inside;
    }

    public static Cursor GetCursorForHandle(HandleKind kind)
    {
        return kind switch
        {
            HandleKind.TopLeft or HandleKind.BottomRight => s_cursorCorner1,
            HandleKind.TopRight or HandleKind.BottomLeft => s_cursorCorner2,
            HandleKind.Top or HandleKind.Bottom => Cursors.SizeNorthSouth,
            HandleKind.Left or HandleKind.Right => s_cursorWE,
            HandleKind.Rotate => s_cursorRotate,
            HandleKind.Center => s_cursorMove,
            _ => Cursor.Default
        };
    }
}

