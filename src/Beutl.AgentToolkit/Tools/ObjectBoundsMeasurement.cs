namespace Beutl.AgentToolkit.Tools;

public sealed record ObjectBoundsMeasurement(
    string ElementId,
    string ElementName,
    string ElementStart,
    string ElementLength,
    int ElementZIndex,
    string ObjectId,
    string ObjectName,
    string Type,
    bool IsEnabled,
    string AlignmentX,
    string AlignmentY,
    string MeasurementKind,
    ObjectBoundsRect LocalBounds,
    ObjectBoundsRect TransformedBounds,
    ObjectBoundsPoint Center,
    ObjectBoundsPoint? UserTranslate,
    ObjectTransformMatrix UserTransformMatrix,
    string? Note = null,
    ObjectBoundsPoint? GeometryBoundsOrigin = null,
    TextLayoutMeasurement? TextLayout = null);

/// <summary>
/// How a TextBlock is laid out: its lines as they are drawn, the font size it has shrunk to, and whether a line is longer than
/// its box, which only text that may not be split can be.
/// </summary>
public sealed record TextLayoutMeasurement(IReadOnlyList<string> Lines, double FontSize, bool OverflowsBox);
