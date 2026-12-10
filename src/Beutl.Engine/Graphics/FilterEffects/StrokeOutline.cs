using Beutl.Graphics.Rendering;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics.Effects;

/// <summary>
/// The outline of a <see cref="StrokeEffect"/> target's content, in logical units relative to the target, and the
/// stroke the last pen drew around it.
/// </summary>
/// <remarks>
/// Cutting the stroke to the pen's alignment takes far longer than drawing it: over 20 ms for a line of caption with an
/// outside pen. The stroke is made again only for another pen, and the outline is kept as long as the target is the one
/// it was traced from (<see cref="TargetAnalysisCache{T}"/>), so a pen that changes does not read the target back.
/// </remarks>
internal sealed class StrokeOutline : IDisposable
{
    private SKPath? _stroke;
    private Pen.Resource? _pen;
    private int _penVersion;
    private float[]? _dashes;

    private StrokeOutline(SKPath outline, Rect bounds)
    {
        Outline = outline;
        Bounds = bounds;
    }

    public SKPath Outline { get; }

    /// <summary>The bounds of the outline, which the pen's brush is laid out on.</summary>
    public Rect Bounds { get; }

    /// <summary>How many strokes were made around this outline. Tests read it.</summary>
    internal int Strokes { get; private set; }

    /// <summary>Traces the outline of <paramref name="alpha"/>, whose pixels are <paramref name="workingScale"/> per unit.</summary>
    public static StrokeOutline Trace(Bitmap alpha, float workingScale)
    {
        SKPath outline = ContourPaths.CreateOutline(alpha);
        try
        {
            // The outline is traced in device pixels; mapped to logical units, it takes the pen's logical width and offset.
            if (workingScale != 1f)
                outline.Transform(SKMatrix.CreateScale(1f / workingScale, 1f / workingScale));

            return new StrokeOutline(outline, outline.Bounds.ToGraphicsRect());
        }
        catch
        {
            outline.Dispose();
            throw;
        }
    }

    /// <summary>Gets the stroke <paramref name="pen"/> draws around the outline.</summary>
    /// <returns>A path this outline owns, valid until the next call with another pen or until it is disposed.</returns>
    public SKPath GetStroke(Pen.Resource pen)
    {
        // The pen's version moves with every change to it, its brush included, so any change makes a new stroke. The
        // dash list is the exception: the editor changes it in place, which leaves the version where it was.
        if (_stroke == null || !ReferenceEquals(_pen, pen) || _penVersion != pen.Version
            || !HasDashes(pen.DashArray))
        {
            SKPath stroke = PenHelper.CreateStrokePath(Outline, pen, Bounds);
            _stroke?.Dispose();
            _stroke = stroke;
            _pen = pen;
            _penVersion = pen.Version;
            _dashes = pen.DashArray is { Count: > 0 } dashes ? [.. dashes] : null;
            Strokes++;
        }

        return _stroke;
    }

    // Whether the stroke was cut with these dash values.
    private bool HasDashes(IReadOnlyList<float>? dashes)
    {
        if (dashes is not { Count: > 0 })
            return _dashes == null;
        if (_dashes == null || _dashes.Length != dashes.Count)
            return false;

        for (int i = 0; i < _dashes.Length; i++)
        {
            if (!_dashes[i].Equals(dashes[i]))
                return false;
        }

        return true;
    }

    public void Dispose()
    {
        Outline.Dispose();
        _stroke?.Dispose();
    }
}
