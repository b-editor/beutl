using Avalonia.Media.Imaging;
using Beutl.Controls;
using Beutl.Editor;
using Beutl.Editor.Components.BackgroundMattes;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Matting;
using Beutl.Media;
using Beutl.Media.Mattes;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;
using Bitmap = Beutl.Media.Bitmap;

namespace Beutl.ViewModels;

// What the preview draws while subjects are picked: the frame of the file, uncut, where the element has it, with the subjects that
// are picked on it, what a click at the pointer would pick, and a dot for each click on the frame.
internal sealed record SubjectPickScene(
    WriteableBitmap Picture,
    // From the pixels that the picture is drawn by to those of the frame.
    Matrix ToFrame,
    PixelSize Size,
    IReadOnlyList<(int Subject, BackgroundMatte Mask)> Picked,
    BackgroundMatte? Hovered,
    IReadOnlyList<(float X, float Y, bool Adds)> Dots);

// Picks the subjects that one effect keeps, from the clicks on the preview. It runs on the UI thread. What it asks of the model waits
// in line, so that each click sees what the ones before it have picked.
internal sealed class SubjectPickingSession : IDisposable
{
    private readonly PlayerViewModel _player;
    private readonly BackgroundRemovalSession _mattes;
    private readonly HistoryManager _history;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _ended = new();
    private readonly BackgroundRemovalPicks _picksAtStart;
    // The masks of the clicks on the picture that is shown, by those clicks.
    private readonly Dictionary<string, BackgroundMatte?> _masks = new(StringComparer.Ordinal);
    // Clicks that the model has not answered yet, each with the frame it was made on.
    private readonly List<(int Frame, float X, float Y, bool Adds)> _pending = [];
    private Shown? _shown;
    private Matrix? _placement;
    private IReadOnlyList<(int Subject, BackgroundMatte Mask)> _picked = [];
    private BackgroundMatte? _hovered;
    private (float X, float Y)? _pointer;
    private bool _isHovering;
    private Task _line = Task.CompletedTask;
    private bool _isStale;
    private bool _isRefreshing;
    // Picking is over, though a click that was made before may still be on its way.
    private bool _isOver;
    // The pictures that are no longer shown, which are freed once what is drawn has let go of them.
    private readonly List<WriteableBitmap> _retired = [];

    // The picture of one frame of the file, and the model's view of it.
    private sealed record Shown(
        BackgroundMatteSubject Subject, int Frame, PixelSize Size, ISubjectPicker Picker, WriteableBitmap Picture);

    public SubjectPickingSession(
        PlayerViewModel player, BackgroundRemovalSession mattes, HistoryManager history, BackgroundRemoval effect, Element element,
        ILogger logger)
    {
        _player = player;
        _mattes = mattes;
        _history = history;
        _logger = logger;
        Effect = effect;
        Element = element;
        _picksAtStart = effect.Picks.Value;
    }

    public BackgroundRemoval Effect { get; }

    public Element Element { get; }

    // Null until the picture of the frame is there, and where the element shows none at the playhead.
    public SubjectPickScene? Scene { get; private set; }

    public event Action? Changed;

    // Raised where the model could not answer.
    public event Action? Failed;

    // Completes once the picture is up to date and every click and pointer so far has been answered, for tests.
    internal Task Settled { get; private set; } = Task.CompletedTask;

    // Looks at the frame at the playhead again, after it moved, the project was edited or the preview was drawn.
    public void Refresh()
    {
        if (_isOver) return;

        _isStale = true;
        if (!_isRefreshing) Track(RefreshAsync());
    }

    public void Hover((float X, float Y)? point)
    {
        if (_isOver) return;

        _pointer = point;
        if (point is null)
        {
            if (_hovered != null)
            {
                _hovered = null;
                Publish();
            }

            return;
        }

        // The one that waits takes the latest place of the pointer.
        if (!_isHovering && _shown != null)
        {
            _isHovering = true;
            Track(InLine(HoverAsync));
        }
    }

    public void Click(float x, float y, bool asksToTakeAway)
    {
        if (_isOver || _shown is not { } shown) return;

        var pending = (shown.Frame, x, y, !(asksToTakeAway || SubjectPickMath.SubjectAt(_picked, x, y) != null));
        _pending.Add(pending);
        _hovered = null;
        Publish();
        Track(InLine(async () =>
        {
            try
            {
                await ClickAsync(shown, x, y, asksToTakeAway);
            }
            finally
            {
                _pending.Remove(pending);
                Publish();
            }
        }));
    }

    // Takes back the clicks that were added since picking started.
    public void Revert()
    {
        if (Effect.Picks.Value.Equals(_picksAtStart)) return;

        Effect.Picks.Value = _picksAtStart;
        _history.Commit(CommandNames.CancelPickingSubjects);
    }

    // Ends picking. With takesPending, the clicks that the model has yet to answer are still taken.
    public void End(bool takesPending)
    {
        if (_isOver) return;

        _isOver = true;
        Scene = null;
        Changed?.Invoke();
        if (takesPending && _pending.Count > 0)
        {
            Track(InLine(() =>
            {
                Dispose();
                return Task.CompletedTask;
            }));
        }
        else
        {
            Dispose();
        }
    }

    public void Dispose()
    {
        if (_ended.IsCancellationRequested) return;

        _isOver = true;
        _ended.Cancel();
        if (_shown is { } shown)
        {
            shown.Picker.Dispose();
            _retired.Add(shown.Picture);
            _shown = null;
        }

        Scene = null;
        Changed?.Invoke();
        FreeRetired();
    }

    private void Track(Task task) => Settled = Settled.IsCompleted ? task : Task.WhenAll(Settled, task);

    private void FreeRetired()
    {
        foreach (WriteableBitmap picture in _retired.Where(picture => !ReferenceEquals(Scene?.Picture, picture)).ToArray())
        {
            _retired.Remove(picture);
            picture.Dispose();
        }
    }

    // Runs after what was asked of the model before, on the UI thread.
    private Task InLine(Func<Task> action)
    {
        Task before = _line;
        var done = new TaskCompletionSource();
        _line = done.Task;
        return Run();

        async Task Run()
        {
            await before;
            try
            {
                if (!_ended.IsCancellationRequested) await action();
            }
            catch (OperationCanceledException)
            {
                // The pointer moved on, or the picture did.
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                if (!_ended.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Could not pick the subjects of a picture");
                    Failed?.Invoke();
                }
            }
            finally
            {
                done.SetResult();
            }
        }
    }

    private async Task RefreshAsync()
    {
        _isRefreshing = true;
        try
        {
            while (_isStale && !_isOver)
            {
                _isStale = false;
                await FindPictureAsync();
                _placement = await _player.FindSubjectPlacementAsync(Effect);
                if (_isOver) return;

                Publish();
                if (_shown != null) Track(InLine(UpdatePickedAsync));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            if (!_ended.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Could not show a frame to pick subjects on");
                Failed?.Invoke();
            }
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
            Element, time, Effect, _shown is { } known ? (known.Subject, known.Frame) : null, _ended.Token);
        using Bitmap? picture = found?.Picture;
        if (_isOver) return;

        if (found == null)
        {
            Replace(null);
        }
        else if (picture != null)
        {
            using Bitmap shown = picture.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
            Replace(new Shown(
                found.Shot.Subject, found.Shot.Frame, found.Size, _mattes.OpenPicker(picture), shown.ToAvaWriteableBitmap()));
        }
    }

    private void Replace(Shown? next)
    {
        Shown? last = _shown;
        _shown = next;
        _masks.Clear();
        _picked = [];
        _hovered = null;
        if (last == null) return;

        _retired.Add(last.Picture);
        // After what still waits for it.
        Track(InLine(() =>
        {
            last.Picker.Dispose();
            return Task.CompletedTask;
        }));
    }

    private async Task UpdatePickedAsync()
    {
        if (_shown is not { } shown) return;

        IReadOnlyList<(int Subject, BackgroundMatte Mask)> picked = await FindPickedAsync(shown);
        if (ReferenceEquals(_shown, shown))
        {
            _picked = picked;
            Publish();
        }
    }

    // The subjects that the frame shows: by its own clicks where it has them, and else as the tracks have followed them to it.
    private async Task<IReadOnlyList<(int Subject, BackgroundMatte Mask)>> FindPickedAsync(Shown shown)
    {
        BackgroundRemovalPicks picks = Effect.Picks.Value;
        var found = new List<(int Subject, BackgroundMatte Mask)>();
        var own = new HashSet<int>();
        foreach (IGrouping<int, BackgroundRemovalPick> subject in picks
                     .Where(pick => pick.Frame == shown.Frame)
                     .GroupBy(pick => pick.Subject)
                     .Where(clicks => clicks.Any(pick => pick.Adds))
                     .OrderBy(clicks => clicks.Key))
        {
            own.Add(subject.Key);
            if (await SelectAsync(shown, [.. subject]) is { } mask) found.Add((subject.Key, mask));
        }

        if (picks.Any(pick => pick.Adds && !own.Contains(pick.Subject)))
        {
            foreach (BackgroundMattePickedSubject tracked in await _mattes.FindPickedSubjectsAsync(
                         shown.Subject with { Picks = picks }, shown.Frame))
            {
                if (!own.Contains(tracked.Subject) && tracked.Matte is { } mask) found.Add((tracked.Subject, mask));
            }
        }

        return found;
    }

    private async Task<BackgroundMatte?> SelectAsync(Shown shown, BackgroundRemovalPick[] clicks)
    {
        string key = string.Join(';', clicks.Select(pick => FormattableString.Invariant($"{pick.X:R},{pick.Y:R},{pick.Adds}")));
        if (_masks.TryGetValue(key, out BackgroundMatte? mask)) return mask;

        mask = await shown.Picker.SelectAsync(clicks, _ended.Token);
        if (ReferenceEquals(_shown, shown)) _masks[key] = mask;
        return mask;
    }

    private async Task ClickAsync(Shown shown, float x, float y, bool asksToTakeAway)
    {
        // The playhead moved on before the click was taken: it was on a picture that is gone.
        if (!ReferenceEquals(_shown, shown)) return;

        IReadOnlyList<(int Subject, BackgroundMatte Mask)> picked = await FindPickedAsync(shown);
        bool takesAway = SubjectPickMath.TakesAway(picked, x, y, asksToTakeAway);
        BackgroundMatte? alone = takesAway ? null : await SelectAsync(shown, [new(shown.Frame, x, y, true, 0)]);
        if (_ended.IsCancellationRequested) return;

        BackgroundRemovalPicks? next = SubjectPickMath.Click(
            Effect.Picks.Value, shown.Frame, x, y, asksToTakeAway, picked, alone);
        if (next == null) return;

        Effect.Picks.Value = next;
        _history.Commit(CommandNames.PickSubject);
        await UpdatePickedAsync();
    }

    // What a click at the pointer would pick. On what is picked already it would take away, and nothing more is shown.
    private async Task HoverAsync()
    {
        _isHovering = false;
        if (_shown is not { } shown || _pointer is not var (x, y)) return;

        BackgroundMatte? hovered = null;
        if (SubjectPickMath.SubjectAt(_picked, x, y) == null)
        {
            hovered = await SelectAsync(shown, [new(shown.Frame, x, y, true, 0)]);
            if (hovered != null && SubjectPickMath.FindTouched(_picked, hovered) is { } touched)
            {
                BackgroundRemovalPick[] joined =
                [
                    .. Effect.Picks.Value.Where(pick => pick.Frame == shown.Frame && pick.Subject == touched),
                    new(shown.Frame, x, y, true, touched),
                ];
                if (joined.Length > 1 && joined.Any(pick => pick.Adds)) hovered = await SelectAsync(shown, joined);
            }
        }

        if (ReferenceEquals(_shown, shown) && _pointer == (x, y))
        {
            _hovered = hovered;
            Publish();
        }
    }

    private void Publish()
    {
        if (_isOver) return;

        Scene = _shown is { } shown && _placement is { } placement
            ? new SubjectPickScene(
                shown.Picture, placement, shown.Size, _picked, _hovered,
                [
                    .. Effect.Picks.Value.Where(pick => pick.Frame == shown.Frame).Select(pick => (pick.X, pick.Y, pick.Adds)),
                    .. _pending.Where(pick => pick.Frame == shown.Frame).Select(pick => (pick.X, pick.Y, pick.Adds)),
                ])
            : null;
        Changed?.Invoke();
        FreeRetired();
    }
}
