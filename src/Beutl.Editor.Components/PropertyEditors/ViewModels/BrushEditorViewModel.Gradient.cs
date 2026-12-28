using Avalonia.Media.Immutable;
using Beutl.Composition;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// Where a gradient lies in the coordinates of the box that it fills, as the preview shows it. From is where its first color is: the
// start of a linear one, the focus of a radial one, the center of a conic one. To is where the last color is: the end of the line,
// or a point of the circle. For a conic one it is in the direction that the colors start in.
internal readonly record struct GradientPlacement(Point From, Point To, Point Center);

// What the preview edits of a gradient. All of it writes at the playhead, as a part of the edit that is being made.
public sealed partial class BrushEditorViewModel
{
    // The index of the color that the window edits, which is marked in the preview.
    internal ReactivePropertySlim<int> SelectedStop { get; } = new();

    // What the brush fills, or draws the stroke of.
    internal EngineObject? Painted
        => PropertyAdapter.GetEngineProperty()?.GetOwnerObject() switch
        {
            Pen pen => pen.HierarchicalParent as EngineObject,
            EngineObject owner => owner,
            _ => null,
        };

    // Whether the brush is that of a stroke.
    internal bool IsOfStroke => PropertyAdapter.GetEngineProperty()?.GetOwnerObject() is Pen;

    // The colors with their places at the playhead, in the order of the brush.
    internal IReadOnlyList<ImmutableGradientStop> ReadStops()
    {
        var context = new CompositionContext(CurrentTimeValue);
        return Value.Value is GradientBrush brush
            ? [.. brush.GradientStops.Select(
                stop => new ImmutableGradientStop(stop.Offset.Evaluate(context), stop.Color.Evaluate(context).ToAvaColor()))]
            : [];
    }

    // Null for a brush without a line. The direction is where on the circle of a radial gradient the point is, as only its radius
    // is a property.
    internal GradientPlacement? ReadPlacement(Rect box, float direction)
    {
        switch (Value.Value)
        {
            case LinearGradientBrush linear:
                Point start = ReadPoint(linear.StartPoint, box);
                return new GradientPlacement(start, ReadPoint(linear.EndPoint, box), start);
            case RadialGradientBrush radial:
                Point middle = ReadPoint(radial.Center, box);
                float radius = ReadLinked(radial.Radius) / 100 * box.Width;
                return new GradientPlacement(
                    ReadPoint(radial.GradientOrigin, box), middle + (GradientLine.DirectionOf(direction) * radius), middle);
            case ConicGradientBrush conic:
                Point center = ReadPoint(conic.Center, box);
                // Above the center at 0 degrees.
                Vector towards = GradientLine.DirectionOf((ReadLinked(conic.Angle) - 90) / 360);
                return new GradientPlacement(center, center + (towards * (MathF.Min(box.Width, box.Height) / 2)), center);
            default:
                return null;
        }
    }

    // What the brush itself does to the box, about a point of it.
    internal Matrix ReadBrushTransform(Rect box)
    {
        var context = new CompositionContext(CurrentTimeValue);
        if (Value.Value is not { } brush || brush.Transform.Evaluate(context) is not { IsEnabled.Value: true } transform) return Matrix.Identity;

        Matrix origin = Matrix.CreateTranslation(brush.TransformOrigin.Evaluate(context).ToPixels(box.Size) + box.Position);
        return (-origin) * transform.CreateMatrix(context) * origin;
    }

    // A radial and a conic gradient move as they are.
    internal void MoveGradientStart(Rect box, Point point)
    {
        switch (Value.Value)
        {
            case LinearGradientBrush linear:
                PreviewPoint(linear.StartPoint, box, point);
                break;
            case RadialGradientBrush radial:
                Vector moved = point - ReadPoint(radial.GradientOrigin, box);
                PreviewPoint(radial.Center, box, ReadPoint(radial.Center, box) + moved);
                PreviewPoint(radial.GradientOrigin, box, point);
                break;
            case ConicGradientBrush conic:
                PreviewPoint(conic.Center, box, point);
                break;
        }

        InvalidateFrameCache();
    }

    internal void MoveGradientEnd(Rect box, Point point)
    {
        switch (Value.Value)
        {
            case LinearGradientBrush linear:
                PreviewPoint(linear.EndPoint, box, point);
                break;
            case RadialGradientBrush radial when box.Width > 0:
                Vector radius = point - ReadPoint(radial.Center, box);
                Preview(radial.Radius, MathF.Round(radius.Length / box.Width * 100, 2));
                break;
            case ConicGradientBrush conic when point != ReadPoint(conic.Center, box):
                float angle = (GradientLine.TurnsOf(point - ReadPoint(conic.Center, box)) * 360) + 90;
                Preview(conic.Angle, MathF.Round((angle + 360) % 360, 2) % 360);
                break;
        }

        InvalidateFrameCache();
    }

    // The stop goes past the others that it is moved over, and stays the selected one.
    internal void MoveStop(float offset)
    {
        int index = SelectedStop.Value;
        if (Value.Value is not GradientBrush { GradientStops: { } stops } || index >= stops.Count
            || PropertyLinks.FindEditable(stops[index].Offset) is not { } edited)
        {
            return;
        }

        BeginPreview();
        WriteAtPlayhead(edited, offset, AddedKeyFrames);
        // An expression can give the others their places.
        IReadOnlyList<ImmutableGradientStop> placed = ReadStops();
        int place = index;
        while (place > 0 && placed[place - 1].Offset > offset) place--;
        while (place < stops.Count - 1 && placed[place + 1].Offset < offset) place++;
        if (place != index) stops.Move(index, place);
        SelectedStop.Value = place;
        InvalidateFrameCache();
    }

    // The new stop has the color that is there already, so that nothing changes until it is moved.
    internal void AddStop(float offset)
    {
        if (Value.Value is not GradientBrush { GradientStops: { } stops }
            || AvaloniaBrush.Value is not Avalonia.Media.GradientBrush { GradientStops: { } shown })
        {
            return;
        }

        (Avalonia.Media.Color color, int index) = GradientStopsSlider.ResolveInsertedStop(shown, offset);
        if (DisplayStops.Value is { } display) color = GradientStopsSlider.ResolveInsertedStop(display, offset).Color;
        BeginPreview();
        stops.Insert(index, new GradientStop(color.ToBtlColor(), offset));
        SelectedStop.Value = index;
        InvalidateFrameCache();
    }

    internal void RemoveSelectedStop()
    {
        if (Value.Value is not GradientBrush { GradientStops: { Count: > GradientStopsSlider.MinimumStopCount } stops }) return;

        BeginPreview();
        stops.RemoveAt(SelectedStop.Value);
        SelectedStop.Value = Math.Min(SelectedStop.Value, stops.Count - 1);
        InvalidateFrameCache();
    }

    private Point ReadPoint(IExpressionProperty<RelativePoint> property, Rect box) => ReadLinked(property).ToPixels(box.Size) + box.Position;

    private void PreviewPoint(IExpressionProperty<RelativePoint> property, Rect box, Point point)
        => Preview(property, GradientLine.ToRelative(point - box.Position, ReadLinked(property).Unit, box.Size));

    // What cannot be edited here, such as the value of an expression, still shows where the gradient is drawn.
    private T? ReadLinked<T>(IExpressionProperty<T> property)
        => PropertyLinks.FindEditable(property) is { } edited
            ? ReadAtPlayhead(edited)
            : property.Evaluate(new CompositionContext(CurrentTimeValue));

    private void Preview<T>(IProperty<T> property, T value)
    {
        if (PropertyLinks.FindEditable(property) is not { } edited) return;

        BeginPreview();
        WriteAtPlayhead(edited, value, AddedKeyFrames);
    }
}
