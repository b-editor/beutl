using Avalonia.Media.Imaging;
using Avalonia.Threading;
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

// How picking ends.
internal enum SubjectPickEnd
{
    // The clicks stay, also those that the model has yet to answer.
    Keeps,
    // The clicks of this picking are taken back.
    TakesBack,
    // Picking of the same effect starts again, so nothing is decided yet.
    HandsOver,
    // The effect or its element is gone, or the editor closes: nothing is written.
    Leaves,
}

// Picks the subjects that one effect keeps, from the clicks on the preview. It runs on the UI thread. What it asks of the model waits
// in line, so that each click sees what the ones before it have picked.
internal sealed class SubjectPickingSession : IDisposable
{
    private readonly PlayerViewModel _player;
    private readonly BackgroundRemovalSession _mattes;
    private readonly HistoryManager _history;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _ended = new();
    // The masks of the clicks of the project on the picture that is shown, by those clicks.
    private readonly Dictionary<string, BackgroundMatte?> _masks = new(StringComparer.Ordinal);
    // Of what is asked for besides, as while the pointer moves, only the last is kept: a click by itself, and with the subject that
    // it touches.
    private (string Key, BackgroundMatte? Mask)? _alone;
    private (string Key, BackgroundMatte? Mask)? _joined;
    // Clicks that the model has not answered yet.
    private readonly List<PendingClick> _pending = [];
    // The steps of the history that the clicks of this picking made, each with the picks before it.
    private readonly List<(HistoryTransaction Step, BackgroundRemovalPicks Before)> _clicks = [];
    // The pickers that have not been closed.
    private readonly HashSet<ISubjectPicker> _pickers = [];
    private Shown? _shown;
    private Matrix? _placement;
    private IReadOnlyList<(int Subject, BackgroundMatte Mask)> _picked = [];
    private BackgroundMatte? _hovered;
    private (float X, float Y)? _pointer;
    private bool _isHovering;
    private Task _line = Task.CompletedTask;
    private bool _isStale;
    private bool _isRefreshing;
    // A look at the tracks waits in line, which covers all that has changed until it is its turn.
    private bool _areTracksStale;
    // Picking is over, though a click that was made before may still be on its way.
    private bool _isOver;
    // The pictures that are no longer shown, which are freed once what is drawn has let go of them.
    private readonly List<WriteableBitmap> _retired = [];

    // The picture of one frame of the file, and the model's view of it.
    private sealed record Shown(
        BackgroundMatteSubject Subject, int Frame, PixelSize Size, ISubjectPicker Picker, WriteableBitmap Picture);

    private sealed class PendingClick(int frame, float x, float y, bool adds)
    {
        public int Frame => frame;

        public float X => x;

        public float Y => y;

        public bool Adds => adds;

        public bool IsTakenBack { get; set; }
    }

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
    }

    public BackgroundRemoval Effect { get; }

    public bool IsDisposed => _ended.IsCancellationRequested;

    public Element Element { get; }

    // Null until the picture of the frame is there, and where the element shows none at the playhead.
    public SubjectPickScene? Scene { get; private set; }

    public event Action? Changed;

    // How many masks are held for the picture, for tests.
    internal int KeptMasks => _masks.Count + (_alone is null ? 0 : 1) + (_joined is null ? 0 : 1);

    // Raised where the model could not answer.
    public event Action? Failed;

    // Whether there is a click of this picking to take back.
    public bool CanUndo => !_isOver && (_pending.Count > 0 || FindLastClick() >= 0);

    // Whether anything is picked, or a click that picks something is on its way.
    public bool HasPicks => Effect.Picks.Value.Any(static pick => pick.Adds) || _pending.Any(static click => click.Adds);

    // Completes once the picture is up to date and every click and pointer so far has been answered, for tests.
    internal Task Settled { get; private set; } = Task.CompletedTask;

    // Looks at the frame at the playhead again, after it moved or the project was edited.
    public void Refresh()
    {
        if (_isOver) return;

        _isStale = true;
        if (!_isRefreshing) Track(RefreshAsync());
    }

    // Takes where the picture is once the preview was drawn, or null where that did not draw it. The analysis has the preview drawn
    // several times a second.
    public void Place(Matrix? placement)
    {
        if (_isOver) return;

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

    // Looks again at how far the subjects have been followed, after the analysis went on. Only those without clicks on the frame come
    // from there. Nothing waits for it, as an analysis goes on all the time.
    public void RefreshTracks()
    {
        if (_isOver) return;

        if (_shown is not { } shown)
        {
            Refresh();
            return;
        }

        if (_areTracksStale || Effect.Picks.Value.All(pick => pick.Frame == shown.Frame)) return;

        _areTracksStale = true;
        _ = InLine(() =>
        {
            _areTracksStale = false;
            return UpdatePickedAsync();
        });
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

        var click = new PendingClick(shown.Frame, x, y, !SubjectPickMath.TakesAway(_picked, x, y, asksToTakeAway));
        _pending.Add(click);
        _hovered = null;
        Publish();
        Track(InLine(async () =>
        {
            try
            {
                await ClickAsync(shown, click, asksToTakeAway);
            }
            finally
            {
                _pending.Remove(click);
                Publish();
            }
        }));
    }

    // Takes back the last click that the model has yet to answer, which is in no history yet. False where none waits.
    public bool TakeBackWaitingClick()
    {
        if (_isOver || _pending is not [.., var waiting]) return false;

        waiting.IsTakenBack = true;
        _pending.Remove(waiting);
        Publish();
        return true;
    }

    // Takes back the last click of this picking, and nothing that was there before it.
    public void UndoClick()
    {
        if (_isOver || TakeBackWaitingClick()) return;

        int last = FindLastClick();
        if (last < 0) return;

        (HistoryTransaction step, BackgroundRemovalPicks before) = _clicks[last];
        if (ReferenceEquals(_history.PeekUndo(), step))
        {
            _history.Undo();
        }
        else
        {
            // Something else was edited since, which stays.
            _clicks.RemoveAt(last);
            Effect.Picks.Value = before;
            _history.Commit(CommandNames.CancelPickingSubjects);
        }
    }

    // Ends picking. Where the end comes from a change that is being made, what it writes waits until that is done.
    public void End(SubjectPickEnd how, bool isWithinChange = false)
    {
        if (_isOver) return;

        _isOver = true;
        Scene = null;
        Changed?.Invoke();
        bool isTakenBack = false;
        if (how == SubjectPickEnd.TakesBack)
        {
            foreach (PendingClick click in _pending)
                click.IsTakenBack = true;
            _pending.Clear();
            // Before the first click of this picking, which comes after those that the one before it still waited for.
            if (_clicks is [var first, ..] && !Effect.Picks.Value.Equals(first.Before))
            {
                Effect.Picks.Value = first.Before;
                isTakenBack = true;
            }
        }

        bool isSettled = how is SubjectPickEnd.Keeps or SubjectPickEnd.TakesBack;
        if (how is SubjectPickEnd.Keeps or SubjectPickEnd.HandsOver && _pending.Count > 0)
        {
            Track(InLine(() =>
            {
                if (isSettled) Settle(isTakenBack);
                Dispose();
                return Task.CompletedTask;
            }));
            return;
        }

        if (isSettled)
        {
            if (isWithinChange)
                Dispatcher.UIThread.Post(() => Settle(isTakenBack));
            else
                Settle(isTakenBack);
        }

        Dispose();
    }

    // With nothing picked every subject is kept, which the switch then says, in one step with what was taken back.
    private void Settle(bool isChanged)
    {
        if (Effect.Subjects.Value == BackgroundRemovalSubjects.Picked
            && !Effect.Picks.Value.Any(static pick => pick.Adds)
            && ReferenceEquals(Effect.FindHierarchicalParent<Element>(), Element)
            && Element.HierarchicalParent != null
            && !ReferenceEquals(_player.SubjectPicking.Value?.Effect, Effect))
        {
            Effect.Subjects.Value = BackgroundRemovalSubjects.All;
            isChanged = true;
        }

        if (isChanged)
            _history.Commit(CommandNames.CancelPickingSubjects);
    }

    private int FindLastClick()
    {
        if (_clicks.Count == 0) return -1;

        HistoryTransaction[] steps = _history.GetUndoTransactionsSnapshot();
        return _clicks.FindLastIndex(click => steps.Contains(click.Step));
    }

    public void Dispose()
    {
        if (_ended.IsCancellationRequested) return;

        _isOver = true;
        _ended.Cancel();
        foreach (ISubjectPicker picker in _pickers)
            picker.Dispose();
        _pickers.Clear();
        if (_shown is { } shown)
        {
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
                // Until the renderer has drawn the picture again, it is where it was.
                _placement = await _player.FindSubjectPlacementAsync(Effect) ?? _placement;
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
            // The picture can be large. Converting it for the screen and scaling it for the model stay off the UI thread.
            Shown shown = await Task.Run(() => Open(found, picture));
            _pickers.Add(shown.Picker);
            if (_isOver)
            {
                Close(shown.Picker);
                shown.Picture.Dispose();
                return;
            }

            Replace(shown);
        }
    }

    private Shown Open(BackgroundRemovalPicture found, Bitmap picture)
    {
        using Bitmap converted = picture.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
        ISubjectPicker picker = _mattes.OpenPicker(picture);
        return new Shown(found.Shot.Subject, found.Shot.Frame, found.Size, picker, converted.ToAvaWriteableBitmap());
    }

    private void Close(ISubjectPicker picker)
    {
        if (_pickers.Remove(picker))
            picker.Dispose();
    }

    private void Replace(Shown? next)
    {
        Shown? last = _shown;
        _shown = next;
        _masks.Clear();
        _alone = null;
        _joined = null;
        _picked = [];
        _hovered = null;
        if (last == null) return;

        _retired.Add(last.Picture);
        // After what still waits for it.
        Track(InLine(() =>
        {
            Close(last.Picker);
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
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (IGrouping<int, BackgroundRemovalPick> subject in picks
                     .Where(pick => pick.Frame == shown.Frame)
                     .GroupBy(pick => pick.Subject)
                     .Where(clicks => clicks.Any(pick => pick.Adds))
                     .OrderBy(clicks => clicks.Key))
        {
            own.Add(subject.Key);
            BackgroundRemovalPick[] clicks = [.. subject];
            used.Add(KeyOf(clicks));
            if (await SelectAsync(shown, clicks, Kept.OfTheProject) is { } mask) found.Add((subject.Key, mask));
        }

        // Those of clicks that were taken back since are let go of.
        if (ReferenceEquals(_shown, shown))
        {
            foreach (string key in _masks.Keys.Where(key => !used.Contains(key)).ToArray())
                _masks.Remove(key);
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

    // What a mask that is asked for is kept as.
    private enum Kept
    {
        OfTheProject,
        Alone,
        Joined,
    }

    private static string KeyOf(BackgroundRemovalPick[] clicks)
        => string.Join(';', clicks.Select(pick => FormattableString.Invariant($"{pick.X:R},{pick.Y:R},{pick.Adds}")));

    private async Task<BackgroundMatte?> SelectAsync(Shown shown, BackgroundRemovalPick[] clicks, Kept kept)
    {
        string key = KeyOf(clicks);
        // Only the masks of the picture that is shown are held.
        BackgroundMatte? mask;
        if (ReferenceEquals(_shown, shown) && (_masks.TryGetValue(key, out mask) || TryGetLast(key, out mask)))
        {
            if (kept == Kept.OfTheProject) _masks[key] = mask;
            return mask;
        }

        mask = await shown.Picker.SelectAsync(clicks, _ended.Token);
        if (!ReferenceEquals(_shown, shown)) return mask;

        switch (kept)
        {
            case Kept.OfTheProject:
                _masks[key] = mask;
                break;
            case Kept.Alone:
                _alone = (key, mask);
                break;
            case Kept.Joined:
                _joined = (key, mask);
                break;
        }

        return mask;
    }

    private bool TryGetLast(string key, out BackgroundMatte? mask)
    {
        (string Key, BackgroundMatte? Mask)? last = _alone?.Key == key ? _alone : _joined?.Key == key ? _joined : null;
        mask = last?.Mask;
        return last != null;
    }

    // It is taken on the frame that it was made on, whose picker stays open until what waits for it is done, also where the playhead
    // has moved on.
    private async Task ClickAsync(Shown shown, PendingClick click, bool asksToTakeAway)
    {
        if (click.IsTakenBack) return;
        (float x, float y) = (click.X, click.Y);

        IReadOnlyList<(int Subject, BackgroundMatte Mask)> picked = await FindPickedAsync(shown);
        bool takesAway = SubjectPickMath.TakesAway(picked, x, y, asksToTakeAway);
        BackgroundMatte? alone = takesAway ? null : await SelectAsync(shown, [new(shown.Frame, x, y, true, 0)], Kept.Alone);
        if (_ended.IsCancellationRequested || click.IsTakenBack
            || !ReferenceEquals(Effect.FindHierarchicalParent<Element>(), Element))
        {
            return;
        }

        BackgroundRemovalPicks before = Effect.Picks.Value;
        BackgroundRemovalPicks? next = SubjectPickMath.Click(before, shown.Frame, x, y, asksToTakeAway, picked, alone);
        if (next == null) return;

        HistoryTransaction? top = _history.PeekUndo();
        Effect.Picks.Value = next;
        _history.Commit(CommandNames.PickSubject);
        if (_history.PeekUndo() is { } step && !ReferenceEquals(step, top))
            _clicks.Add((step, before));
        // From here on it is one of the project's, also while the model makes the mask of all of them.
        _pending.Remove(click);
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
            hovered = await SelectAsync(shown, [new(shown.Frame, x, y, true, 0)], Kept.Alone);
            if (hovered != null && SubjectPickMath.FindTouched(_picked, hovered) is { } touched
                && SubjectPickMath.Click(Effect.Picks.Value, shown.Frame, x, y, takesAway: false, _picked, hovered) is { } clicked)
            {
                // The subject as the click would leave it.
                BackgroundRemovalPick[] joined = [.. clicked.Where(pick => pick.Frame == shown.Frame && pick.Subject == touched)];
                if (joined.Length > 1) hovered = await SelectAsync(shown, joined, Kept.Joined);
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
