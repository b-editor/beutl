using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Beutl.Agents;
using Beutl.Controls;
using Beutl.Editor.Components.AgentTab;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings.Extensions;

namespace Beutl.Views;

// The marks of the notes that wait to be sent to the agent, over the frame they are on while it shows without playing, and the
// mark that is being made. Like the marker pins, it is the player view's alone and takes no pointer input itself.
internal sealed partial class ReviewNoteOverlay : Control
{
    // In screen pixels, which the drawing divides by the zoom.
    internal const double BadgeRadius = 8.5;
    private const double LineThickness = 2;
    private const double PointRadius = 9;

    private static readonly Typeface s_typeface = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);
    private static readonly IImmutableSolidColorBrush s_mark = new ImmutableSolidColorBrush(
        AgentReviewSession.MarkColor
    );
    private static readonly IImmutableSolidColorBrush s_halo = new ImmutableSolidColorBrush(Colors.White);

    private PlayerViewModel? _player;
    private AgentReviewSession? _session;
    private (AgentReviewNote Note, int Number)[] _shown = [];
    private AgentNoteRegion? _pending;

    static ReviewNoteOverlay()
    {
        AffectsRender<ReviewNoteOverlay>(ZoomProperty);
    }

    public ReviewNoteOverlay()
    {
        IsHitTestVisible = false;
    }

    // The preview's zoom, which the marks divide out to keep their lines on screen.
    [GeneratedStyledProperty(DefaultValue = 1.0)]
    public partial double Zoom { get; set; }

    // The mark that is being made, or whose note is being written.
    internal AgentNoteRegion? Pending
    {
        get => _pending;
        set
        {
            if (ReferenceEquals(_pending, value))
                return;
            _pending = value;
            HdrOverlay.InvalidateVisual(this);
        }
    }

    // The number the next note gets.
    internal int NextNumber => (_session?.Notes.Value.Length ?? 0) + 1;

    internal IReadOnlyList<(AgentReviewNote Note, int Number)> ShownNotes => _shown;

    // Follows the player's frame and playback, and the notes of its editor. Disposing stops it and clears the marks.
    internal IDisposable Attach(PlayerViewModel player)
    {
        _player = player;
        _session = player.EditViewModel.GetRequiredService<AgentReviewSession>();
        var subscriptions = new CompositeDisposable();
        _session.Notes.ObserveOnUIDispatcher().Subscribe(_ => Refresh()).AddTo(subscriptions);
        player.CurrentFrame.ObserveOnUIDispatcher().Subscribe(_ => Refresh()).AddTo(subscriptions);
        player.IsPlaying.ObserveOnUIDispatcher().Subscribe(_ => Refresh()).AddTo(subscriptions);
        player.FrameRate.ObserveOnUIDispatcher().Subscribe(_ => Refresh()).AddTo(subscriptions);
        subscriptions.Add(
            Disposable.Create(() =>
            {
                _player = null;
                _session = null;
                Pending = null;
                Refresh();
            })
        );
        return subscriptions;
    }

    internal void Refresh()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Refresh);
            return;
        }

        var shown =
            _player is { IsPlaying.Value: false } player && _session is { } session
                ? session
                    .Notes.Value.Select((note, index) => (Note: note, Number: index + 1))
                    .Where(item => item.Note.Region is not null && IsOnFrame(session, item.Note, player))
                    .ToArray()
                : [];
        // An HDR preview records the layers over its frame again for every draw.
        if (shown.AsSpan().SequenceEqual(_shown))
            return;

        _shown = shown;
        HdrOverlay.InvalidateVisual(this);
    }

    private static bool IsOnFrame(AgentReviewSession session, AgentReviewNote note, PlayerViewModel player)
    {
        Rational rate = player.FrameRate.Value;
        return session.TimeOf(note, note.StartSeconds) is { } time
            && time.RoundToFrame(rate, MidpointRounding.AwayFromZero)
                == player.CurrentFrame.Value.RoundToFrame(rate, MidpointRounding.AwayFromZero);
    }

    private double? FrameScale() =>
        _player?.Scene is { } scene && scene.FrameSize.Value.Width is > 0 and var width && Bounds.Width > 0
            ? Bounds.Width / width
            : null;

    private double Unit => Zoom > 0 ? 1 / Zoom : 1;

    // The note whose number is under point of the overlay, the one drawn last where they overlap.
    internal (AgentReviewNote Note, int Number)? HitTest(Point point)
    {
        double reach = (BadgeRadius + 2) * Unit;
        foreach (var item in _shown.Reverse())
        {
            if (
                FrameScale() is { } scale
                && BadgeCenter(item.Note.Region!, scale) - point is var offset
                && offset.X * offset.X + offset.Y * offset.Y <= reach * reach
            )
                return item;
        }
        return null;
    }

    // What the editor of a new mark opens beside: the mark, or the pointer on one that takes up much of the frame.
    internal Rect PlaceEditor(AgentNoteRegion region, Point pointer)
    {
        if (FrameScale() is not { } scale)
            return new Rect(pointer, new Size(1, 1));
        Rect mark = Shape(region, scale, Unit).Bounds.Inflate(4 * Unit);
        return mark.Height <= Bounds.Height / 2 ? mark : new Rect(pointer, new Size(1, 1));
    }

    // Where the editor of the note opens, in the overlay.
    internal Rect? GetBadgeBounds(AgentReviewNote note) =>
        note.Region is { } region && FrameScale() is { } scale && BadgeCenter(region, scale) is var center
            ? new Rect(
                center.X - BadgeRadius * Unit,
                center.Y - BadgeRadius * Unit,
                BadgeRadius * 2 * Unit,
                BadgeRadius * 2 * Unit
            )
            : null;

    // At the corner of a box, at the start of a line and beside a point, and never outside of the frame.
    private Point BadgeCenter(AgentNoteRegion region, double scale)
    {
        double radius = BadgeRadius * Unit;
        Point at = region switch
        {
            { Path: [var x, var y, ..] } => new(x * scale, y * scale),
            { Width: 0, Height: 0 } => new(
                region.X * scale + (PointRadius + 3) * Unit,
                region.Y * scale - (PointRadius + 3) * Unit
            ),
            _ => new(region.X * scale, region.Y * scale),
        };
        return new Point(
            Math.Clamp(at.X, radius, Math.Max(radius, Bounds.Width - radius)),
            Math.Clamp(at.Y, radius, Math.Max(radius, Bounds.Height - radius))
        );
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (FrameScale() is not { } scale)
            return;

        foreach (var (note, number) in _shown)
            Draw(context, note.Region!, number, scale);
        if (_pending is { } pending)
            Draw(context, pending, NextNumber, scale);
    }

    private void Draw(DrawingContext context, AgentNoteRegion region, int number, double scale)
    {
        double unit = Unit;
        Geometry shape = Shape(region, scale, unit);
        context.DrawGeometry(
            null,
            new ImmutablePen(
                s_halo,
                (LineThickness + 2) * unit,
                lineCap: PenLineCap.Round,
                lineJoin: PenLineJoin.Round
            ),
            shape
        );
        context.DrawGeometry(
            null,
            new ImmutablePen(s_mark, LineThickness * unit, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round),
            shape
        );

        Point center = BadgeCenter(region, scale);
        context.DrawEllipse(
            s_mark,
            new ImmutablePen(s_halo, 1.5 * unit),
            center,
            BadgeRadius * unit,
            BadgeRadius * unit
        );
        var text = new FormattedText(
            number.ToString(CultureInfo.InvariantCulture),
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            s_typeface,
            10.5 * unit,
            s_halo
        );
        context.DrawText(text, new Point(center.X - text.Width / 2, center.Y - text.Height / 2));
    }

    private static Geometry Shape(AgentNoteRegion region, double scale, double unit)
    {
        if (region.Path is { Count: >= 4 } path)
        {
            var line = new StreamGeometry();
            using StreamGeometryContext figure = line.Open();
            figure.BeginFigure(new Point(path[0] * scale, path[1] * scale), false);
            for (int index = 2; index + 1 < path.Count; index += 2)
                figure.LineTo(new Point(path[index] * scale, path[index + 1] * scale));
            figure.EndFigure(false);
            return line;
        }

        var box = new Rect(region.X * scale, region.Y * scale, region.Width * scale, region.Height * scale);
        return region is { Width: 0, Height: 0 }
            ? new EllipseGeometry(box.Inflate(PointRadius * unit))
            : new RectangleGeometry(box);
    }
}
