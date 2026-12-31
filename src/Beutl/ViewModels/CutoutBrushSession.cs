using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Beutl.Controls;
using Beutl.Editor;
using Beutl.Editor.Components.BackgroundMattes;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Language;
using Beutl.Matting;
using Beutl.Media;
using Beutl.Media.Mattes;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;
using AvaBitmap = Avalonia.Media.Imaging.Bitmap;
using AvaPixelFormat = Avalonia.Platform.PixelFormat;
using Bitmap = Beutl.Media.Bitmap;
using PixelRect = Beutl.Media.PixelRect;
using PixelSize = Beutl.Media.PixelSize;
using Point = Beutl.Graphics.Point;

namespace Beutl.ViewModels;

// What the preview draws while a cutout is corrected: the frame of the file, uncut, where the element has it, with what goes in red.
internal sealed record CutoutBrushScene(
    AvaBitmap Picture,
    // From the pixels that the picture is drawn by to those of the frame.
    Matrix ToFrame,
    PixelSize Size,
    AvaBitmap Removed);

// Paints over the matte of one effect on the preview. It runs on the UI thread. A stroke shows at once as it is painted, and as the matte
// has it once that is there.
internal sealed class CutoutBrushSession : IDisposable
{
    // The reach that a stroke has to begin with: what is missing is mostly missing on the frames around as well, while a gap that was
    // filled has mostly moved or closed there.
    public const int KeepingReach = 25;
    // The size of the brush as a part of the shorter side of the picture.
    public const double SmallestSize = 0.01;
    public const double LargestSize = 0.4;
    // The red over what goes, by how much of it goes. It lies on a picture, so it does not follow the theme.
    private static readonly uint[] s_tints =
    [
        .. Enumerable.Range(0, 256).Select(static removed =>
        {
            double alpha = removed * 0.74 / 255;
            return ((uint)(255 * alpha) << 24) | ((uint)(96 * alpha) << 16) | ((uint)(8 * alpha) << 8) | (uint)(18 * alpha);
        }),
    ];
    // The pixels of the matte as it is shown, on each side.
    private const int Side = 768;

    private readonly PlayerViewModel _player;
    private readonly BackgroundRemovalSession _mattes;
    private readonly HistoryManager _history;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _ended = new();
    // The strokes of this painting, each with the step of the history that it made.
    private readonly List<(HistoryTransaction Step, BackgroundRemovalStroke Painted)> _steps = [];
    // The matte that is shown, or null after a stroke was painted over it.
    private BackgroundMatte? _matte;
    // The same with the stroke that is being painted, and the red over what goes by it.
    private readonly byte[] _values = new byte[Side * Side];
    private readonly WriteableBitmap _removed = new(
        new Avalonia.PixelSize(Side, Side), new Avalonia.Vector(96, 96), AvaPixelFormat.Bgra8888, AlphaFormat.Premul);
    // What is drawn of it, which does not change, as an HDR preview draws it later on another thread.
    private AvaBitmap? _tint;
    private bool _isTintStale = true;
    private bool _isPublishing;
    // The pictures that are no longer shown, which are freed once what is drawn has let go of them.
    private readonly List<AvaBitmap> _retired = [];
    private int _keepingReach = KeepingReach;
    private int _removingReach;
    private Shown? _shown;
    private Matrix? _placement;
    private Stroke? _stroke;
    private bool _isStale;
    private bool _isRefreshing;
    // The effect removes what the matte has, and keeps the rest.
    private bool _isInverted;
    // Counts what asked for a matte, as only the last answer is shown.
    private int _asked;

    private sealed record Shown(BackgroundRemovalShot Shot, PixelSize Size, AvaBitmap Picture);

    private sealed class Stroke(int frame, bool keeps, bool isInverted, float radiusX, float radiusY, int reach, byte[] before)
    {
        public int Frame => frame;

        // As the user means it, and as the matte has it, which an inverted effect uses the other way round.
        public bool Keeps => keeps != isInverted;

        public float RadiusX => radiusX;

        public float RadiusY => radiusY;

        public int Reach => reach;

        public byte[] Before => before;

        public List<Point> Points { get; } = [];

        public StrokeRaster Raster { get; } = new(Side, Side);
    }

    public CutoutBrushSession(
        PlayerViewModel player, BackgroundRemovalSession mattes, HistoryManager history, BackgroundRemoval effect, Element element,
        ILogger logger)
    {
        _player = player;
        _mattes = mattes;
        _history = history;
        _logger = logger;
        Effect = effect;
        Element = element;
        ShowAll();
        // Only this computer's tracker carries a stroke to other frames.
        CanReach = mattes.CanPickSubjects;
        if (!CanReach) _keepingReach = 0;
    }

    public BackgroundRemoval Effect { get; }

    public Element Element { get; }

    // Null until the picture of the frame is there, and where the element shows none at the playhead.
    public CutoutBrushScene? Scene { get; private set; }

    public event Action? Changed;

    // Whether the brush removes, unless the key that turns it round is held.
    public bool Removes
    {
        get;
        set
        {
            field = value;
            Changed?.Invoke();
        }
    }

    // As a part of the shorter side of the picture.
    public double Size
    {
        get;
        set
        {
            field = Math.Clamp(value, SmallestSize, LargestSize);
            Changed?.Invoke();
        }
    } = 0.07;

    // How far the strokes of the kind that the brush paints reach.
    public int Reach
    {
        get => Removes ? _removingReach : _keepingReach;
        set
        {
            if (Removes) _removingReach = value;
            else _keepingReach = value;
            Changed?.Invoke();
        }
    }

    private bool CanReach { get; }

    // Not on an image, which has no other frames.
    public bool HasReach => CanReach && _shown?.Shot.Subject.IsStill != true;

    public bool IsPainting => _stroke != null;

    // Whether there is a stroke of this painting to take back.
    public bool CanUndo => FindLastStep() >= 0;

    // How much of what was painted has been followed to the other frames, or null where nothing is left to follow.
    public double? Progress => _mattes.GetStrokeProgress(Effect);

    // Completes once the picture and its matte are up to date, for tests.
    internal Task Settled { get; private set; } = Task.CompletedTask;

    // Looks at the frame at the playhead again, after it moved or the project was edited.
    public void Refresh()
    {
        if (_ended.IsCancellationRequested) return;

        _isStale = true;
        if (!_isRefreshing) Settled = RefreshAsync();
    }

    // Takes where the picture is once the preview was drawn, or null where that did not draw it.
    public void Place(Matrix? placement)
    {
        if (_ended.IsCancellationRequested) return;

        if (_shown == null)
        {
            Refresh();
        }
        else if (placement != null && placement != _placement)
        {
            _placement = placement;
            Publish();
        }
    }

    // Half the brush on the picture, as shares of its width and its height.
    public (float X, float Y)? BrushRadius
        => _shown is { Size: { } size }
            ? ((float)(Size * Math.Min(size.Width, size.Height) / 2 / size.Width), (float)(Size * Math.Min(size.Width, size.Height) / 2 / size.Height))
            : null;

    // Begins a stroke at a point of the picture, given as shares of its width and its height.
    public void Begin(float x, float y, bool turnsRound)
    {
        if (_ended.IsCancellationRequested || _stroke != null || _shown is not { } shown || BrushRadius is not var (radiusX, radiusY)
            || Effect.Strokes.Value.Count >= BackgroundRemovalStrokes.MaxCount)
        {
            return;
        }

        bool removes = Removes != turnsRound;
        int reach = !HasReach ? 0 : removes ? _removingReach : _keepingReach;
        _stroke = new Stroke(shown.Shot.Frame, !removes, Effect.Invert.Value, radiusX, radiusY, reach, [.. _values]);
        _matte = null;
        Extend(x, y);
        Changed?.Invoke();
    }

    public void Extend(float x, float y)
    {
        if (_stroke is not { } stroke || stroke.Points.Count >= BackgroundRemovalStroke.MaxPoints) return;

        // Past the picture the stroke goes on, so that it reaches the very edge.
        var point = new Point(Math.Clamp(x, -1, 2), Math.Clamp(y, -1, 2));
        if (stroke.Points is [.., var last])
        {
            float awayX = (point.X - last.X) / stroke.RadiusX, awayY = (point.Y - last.Y) / stroke.RadiusY;
            // What moves the brush by less changes nothing that is seen.
            if ((awayX * awayX) + (awayY * awayY) < 0.02f) return;
        }

        stroke.Points.Add(point);
        Point[] piece = stroke.Points is [.., var from, var to] ? [from, to] : [point];
        PixelRect area = stroke.Raster.Paint(piece, stroke.RadiusX, stroke.RadiusY, stroke.Keeps);
        for (int row = area.Y; row < area.Bottom; row++)
        {
            for (int i = (row * Side) + area.X, end = (row * Side) + area.Right; i < end; i++)
                _values[i] = stroke.Raster.Apply(stroke.Before[i], i);
        }

        Tint(area);
        // A fast pointer brings several points for one picture of the screen.
        if (_isPublishing) return;

        _isPublishing = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _isPublishing = false;
                Publish();
            },
            DispatcherPriority.Render);
    }

    // Writes the stroke into the project as one step.
    public void Finish()
    {
        if (_stroke is not { } stroke) return;

        BackgroundRemovalStrokes before = Effect.Strokes.Value;
        var painted = new BackgroundRemovalStroke(
            stroke.Frame, stroke.Keeps, stroke.RadiusX, stroke.RadiusY, stroke.Reach, stroke.Points);
        if (!ReferenceEquals(Effect.FindHierarchicalParent<Element>(), Element) || !before.HasRoomFor(painted))
        {
            Drop();
            return;
        }

        _stroke = null;
        HistoryTransaction? top = _history.PeekUndo();
        Effect.Strokes.Value = before.Add(painted);
        _history.Commit(CommandNames.CorrectCutout);
        if (_history.PeekUndo() is { } step && !ReferenceEquals(step, top))
            _steps.Add((step, painted));
        Refresh();
        Changed?.Invoke();
    }

    // Lets go of the stroke that is being painted. False where there is none.
    public bool Drop()
    {
        if (_stroke is not { } stroke) return false;

        _stroke = null;
        stroke.Before.CopyTo(_values, 0);
        Tint(new PixelRect(0, 0, Side, Side));
        Publish();
        return true;
    }

    // Takes back the last stroke of this painting, and nothing that was there before it.
    public void Undo()
    {
        if (Drop()) return;

        int last = FindLastStep();
        if (last < 0) return;

        (HistoryTransaction step, BackgroundRemovalStroke painted) = _steps[last];
        if (ReferenceEquals(_history.PeekUndo(), step))
        {
            _history.Undo();
        }
        else
        {
            // Something else was edited since, which stays.
            _steps.RemoveAt(last);
            Remove([painted]);
        }
    }

    // Leaves what was painted before this, and what was changed since elsewhere, such as in the panel.
    private void Remove(IReadOnlyCollection<BackgroundRemovalStroke> painted)
    {
        BackgroundRemovalStrokes strokes = Effect.Strokes.Value;
        BackgroundRemovalStroke[] left = [.. strokes.Where(stroke => !painted.Contains(stroke))];
        if (left.Length == strokes.Count) return;

        Effect.Strokes.Value = new BackgroundRemovalStrokes(left);
        _history.Commit(CommandNames.CancelCutoutBrush);
    }

    // Takes back all the strokes of this painting.
    public void TakeBack()
    {
        Drop();
        if (ReferenceEquals(Effect.FindHierarchicalParent<Element>(), Element))
            Remove([.. _steps.Select(static item => item.Painted)]);
    }

    // The analysis went on, which can have changed the matte of the frame.
    public void RefreshMatte()
    {
        if (_ended.IsCancellationRequested) return;

        if (_shown == null) Refresh();
        else Settled = ShowMatteAsync();
        Changed?.Invoke();
    }

    public void Dispose()
    {
        if (_ended.IsCancellationRequested) return;

        _ended.Cancel();
        _stroke = null;
        if (_shown is { } shown) _retired.Add(shown.Picture);
        if (_tint is { } tint) _retired.Add(tint);
        _shown = null;
        _tint = null;
        Scene = null;
        Changed?.Invoke();
        FreeRetired();
        _removed.Dispose();
    }

    private int FindLastStep()
    {
        if (_steps.Count == 0) return -1;

        HistoryTransaction[] steps = _history.GetUndoTransactionsSnapshot();
        return _steps.FindLastIndex(item => steps.Contains(item.Step));
    }

    private async Task RefreshAsync()
    {
        _isRefreshing = true;
        try
        {
            while (_isStale && !_ended.IsCancellationRequested)
            {
                _isStale = false;
                await FindPictureAsync();
                // Until the renderer has drawn the picture again, it is where it was.
                _placement = await _player.FindSubjectPlacementAsync(Effect) ?? _placement;
                if (_ended.IsCancellationRequested) return;

                await ShowMatteAsync();
                Publish();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            if (!_ended.IsCancellationRequested) _logger.LogWarning(ex, "Could not show a frame to correct its cutout");
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private async Task FindPictureAsync()
    {
        MediaTime time = _player.CurrentFrame.Value;
        BackgroundRemovalPicture? found = await _mattes.FindPictureAsync(
            Element, time, Effect, _shown is { } known ? (known.Shot.Subject, known.Shot.Frame) : null, _ended.Token);
        using Bitmap? picture = found?.Picture;
        if (_ended.IsCancellationRequested) return;

        Shown? last = _shown;
        if (found == null)
        {
            _shown = null;
        }
        else if (picture != null)
        {
            // The picture can be large, so converting it for the screen stays off the UI thread.
            AvaBitmap shown = await Task.Run(() =>
            {
                using Bitmap converted = picture.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
                return converted.ToAvaBitmap();
            });
            if (_ended.IsCancellationRequested)
            {
                shown.Dispose();
                return;
            }

            _shown = new Shown(found.Shot, found.Size, shown);
        }
        else if (last != null)
        {
            _shown = last with { Shot = found.Shot };
        }

        if (last != null && !ReferenceEquals(last.Picture, _shown?.Picture))
        {
            // A stroke belongs to the picture that it was begun on.
            Drop();
            _retired.Add(last.Picture);
        }
    }

    // Shows the matte of the frame, unless a stroke is being painted over the one before it.
    private async Task ShowMatteAsync()
    {
        if (_shown is not { } shown) return;

        int asked = ++_asked;
        BackgroundMatte? matte = await _mattes.FindMatteAsync(shown.Shot with { Subject = shown.Shot.Subject with { Strokes = Painted } });
        if (_ended.IsCancellationRequested || asked != _asked || _stroke != null || _shown?.Shot.Frame != shown.Shot.Frame) return;
        // An analysis goes on all the time, mostly on other frames.
        if (matte != null && ReferenceEquals(matte, _matte) && _isInverted == Effect.Invert.Value) return;

        _matte = matte;
        if (matte == null)
        {
            ShowAll();
        }
        else
        {
            _isInverted = Effect.Invert.Value;
            Resample(matte, _values);
        }

        Tint(new PixelRect(0, 0, Side, Side));
        Publish();
    }

    // The strokes as they are now, which the picture of the element can be behind.
    private BackgroundRemovalStrokes? Painted => Effect.Strokes.Value is { Count: > 0 } strokes ? strokes : null;

    // Until the matte is known, nothing goes.
    private void ShowAll()
    {
        _isInverted = Effect.Invert.Value;
        _values.AsSpan().Fill(_isInverted ? (byte)0 : byte.MaxValue);
    }

    private static void Resample(BackgroundMatte matte, byte[] values)
    {
        ReadOnlySpan<byte> from = matte.Values;
        if (matte.Width == Side && matte.Height == Side)
        {
            from.CopyTo(values);
            return;
        }

        for (int y = 0; y < Side; y++)
        {
            int row = y * matte.Height / Side * matte.Width;
            for (int x = 0; x < Side; x++)
                values[(y * Side) + x] = from[row + (x * matte.Width / Side)];
        }
    }

    // Draws what goes in an area of the matte.
    private unsafe void Tint(PixelRect area)
    {
        if (area.Width <= 0 || area.Height <= 0) return;

        _isTintStale = true;
        using ILockedFramebuffer locked = _removed.Lock();
        for (int y = area.Y; y < area.Bottom; y++)
        {
            var row = (uint*)(locked.Address + (y * locked.RowBytes));
            for (int x = area.X; x < area.Right; x++)
            {
                byte value = _values[(y * Side) + x];
                row[x] = s_tints[_isInverted ? value : byte.MaxValue - value];
            }
        }
    }

    private void Publish()
    {
        if (_ended.IsCancellationRequested) return;

        if (_isTintStale || _tint == null)
        {
            if (_tint is { } last) _retired.Add(last);
            _tint = _removed.ToImmutableBitmap();
            _isTintStale = false;
        }

        Scene = _shown is { } shown && _placement is { } placement
            ? new CutoutBrushScene(shown.Picture, placement, shown.Size, _tint)
            : null;
        Changed?.Invoke();
        FreeRetired();
    }

    private void FreeRetired()
    {
        foreach (AvaBitmap picture in _retired
                     .Where(picture => !ReferenceEquals(Scene?.Picture, picture) && !ReferenceEquals(Scene?.Removed, picture)).ToArray())
        {
            _retired.Remove(picture);
            picture.Dispose();
        }
    }
}
