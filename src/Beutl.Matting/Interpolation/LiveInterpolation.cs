using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Interpolation;
using Beutl.Media.Mattes;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Matting.Interpolation;

// Makes the frames in between while they are drawn, where the system is fast enough for it. It gets ready for each size of frames once,
// which can take long.
internal sealed class LiveInterpolation(Func<PixelSize, ILiveInterpolator> create, TimeProvider? time = null) : IDisposable
{
    // Each holds memory of the graphics card.
    private const int MaxSizes = 2;
    // A render that waits needs every size that it draws together, and getting ready for them anew at each frame would take too long.
    private const int MaxSizesInUse = 4;
    // A size that was asked for within this time is in use, and does not make room for another one.
    private static readonly TimeSpan s_inUse = TimeSpan.FromSeconds(10);
    // Sizes that a preview drew this close to each other are taken to be in the same picture.
    private static readonly TimeSpan s_together = TimeSpan.FromSeconds(2);
    // Those that come next while the video plays are made with the one that is asked for, which takes less time than one after the other.
    private const int MaxAtOnce = VideoFramePair.MaxMade;
    private static readonly ILogger s_logger = Log.CreateLogger<LiveInterpolation>();
    private readonly Lock _lock = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    // The one that was used last comes first.
    private readonly List<Entry> _sizes = [];
    // The size that a preview asked for while all others were in use.
    private PixelSize? _leftOut;
    private long _leftOutAt;
    // Counts the draws, to tell their order.
    private long _draws, _leftOutSince, _leftOutDraw;
    // The preview was asked to draw again at this draw.
    private bool _isAsking;
    private long _askedAt, _askedTime, _answeredTime;
    private long? _lookFrom;
    private TimeSpan _lookAfter;
    // More sizes were drawn together than can be kept. Until that is over, only the timer makes room for another one, once it is
    // known which sizes are drawn with it.
    private bool _isCrowded;
    private ITimer? _later;
    private long _started;
    private bool _isDisposed;
    // A size that failed was let go of, which may have changed the state.
    private bool _droppedFailure;

    // Raised on any thread when it is ready for another size, or failed to be.
    public event Action? Changed;

    // Raised on any thread when the preview should draw again, so that it shows which sizes it needs now.
    public event Action? AsksToDrawAgain;

    public MediaAnalysisState State
    {
        get
        {
            lock (_lock)
            {
                return _sizes.Any(static item => item.Interpolator.IsFaulted) ? MediaAnalysisState.Failed
                    : _sizes.Any(static item => !item.Interpolator.IsCompleted) ? MediaAnalysisState.Running
                    : MediaAnalysisState.Done;
            }
        }
    }

    // Tries the sizes again that failed.
    public void Retry()
    {
        lock (_lock)
        {
            _sizes.RemoveAll(static item => item.Interpolator.IsFaulted);
            _isCrowded = false;
        }
        Changed?.Invoke();
    }

    // A preview draws a frame of size that was made before.
    public void Reused(PixelSize size)
    {
        lock (_lock)
        {
            if (_sizes.Find(item => item.Size == size) is { } known)
            {
                known.Drawn = _time.GetTimestamp();
                known.Draw = ++_draws;
            }
        }
    }

    // Has it ready for frames of size before they are drawn.
    public async Task PrepareAsync(PixelSize size, CancellationToken cancellationToken)
        => await Start(size, waits: true)!.WaitAsync(cancellationToken).ConfigureAwait(false);

    public IReadOnlyList<InterpolatedFrame>? FindFrames(in FrameInterpolationRequest request, VideoFramePair pair)
    {
        if (pair.Change != FrameChange.Motion)
            return null;

        var phases = new List<int> { request.Phase };
        while (request.Step > 0 && phases.Count < MaxAtOnce && phases[^1] + request.Step < FrameMoment.Phases)
            phases.Add(phases[^1] + request.Step);
        Bitmap before = pair.Before!, after = pair.After!;
        if (Make(before, after, [.. phases], request) is not { } made)
            return null;

        // Only the colors go through.
        if (IsTransparent(before) || IsTransparent(after))
        {
            using Bitmap first = GetAlpha(before), second = GetAlpha(after);
            Bitmap[] alphas = Make(first, second, [.. phases], request) ?? [];
            for (int i = 0; i < alphas.Length; i++)
            {
                SetAlpha(made[i], alphas[i]);
                alphas[i].Dispose();
            }
        }

        return [.. made.Zip(phases, static (picture, phase) => new InterpolatedFrame(phase, Ref<Bitmap>.Create(picture)))];
    }

    // The edges of the matte move with the picture. It is made at the size of the frames, for which there is an interpolator already.
    public BackgroundMatte? FindMatte(in FrameInterpolationRequest request, VideoFramePair pair, BackgroundMatte before, BackgroundMatte after)
    {
        if (pair.Before is not { } picture)
            return null;

        using Bitmap first = Draw(before, picture.Width, picture.Height), second = Draw(after, picture.Width, picture.Height);
        if (Make(first, second, [request.Phase], request) is not [var made])
            return null;

        using (made)
        {
            using var small = new SKBitmap(new SKImageInfo(before.Width, before.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));
            using (var canvas = new SKCanvas(small))
            using (SKImage image = SKImage.FromPixels(made.SKBitmap.PeekPixels()))
            {
                canvas.DrawImage(
                    image, new SKRect(0, 0, small.Width, small.Height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            }

            var values = new byte[before.Width * before.Height];
            ReadOnlySpan<byte> pixels = small.GetPixelSpan();
            for (int i = 0; i < values.Length; i++)
                values[i] = pixels[(i * 4) + 1];
            return new BackgroundMatte(before.Width, before.Height, values);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _isDisposed = true;
            foreach (Entry entry in _sizes)
                Release(entry.Interpolator);
            _sizes.Clear();
            _later?.Dispose();
        }
    }

    // Null while it gets ready, or where it could not, unless the request waits.
    private Bitmap[]? Make(Bitmap before, Bitmap after, int[] phases, in FrameInterpolationRequest request)
    {
        while (true)
        {
            if (Start(new PixelSize(before.Width, before.Height), request.Waits) is not { } starting)
                return null;
            if (request.Waits)
                starting.WaitAsync(request.CancellationToken).GetAwaiter().GetResult();
            else if (!starting.IsCompletedSuccessfully)
                return null;

            // One at a time, and none is let go of while it is used.
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_isDisposed, this);
                // While it got ready, others may have asked for so many other sizes that it was let go of.
                if (!_sizes.Exists(item => item.Interpolator == starting))
                    continue;

                try
                {
                    return starting.Result.Make(before, after, Array.ConvertAll(phases, static phase => new FrameMoment(0, phase).Time));
                }
                catch (FrameInterpolationException ex) when (!request.Waits)
                {
                    s_logger.LogWarning(ex, "A frame could not be interpolated");
                    return null;
                }
            }
        }
    }

    // Null for a preview where all the sizes that can be kept are in use: taking turns with them would get none of them ready.
    private Task<ILiveInterpolator>? Start(PixelSize size, bool waits)
    {
        try
        {
            return StartCore(size, waits);
        }
        finally
        {
            TellIfNoLongerFailed();
        }
    }

    private Task<ILiveInterpolator>? StartCore(PixelSize size, bool waits)
    {
        Entry entry;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            int index = _sizes.FindIndex(item => item.Size == size);
            if (waits)
                _isCrowded = false;
            if (index >= 0)
            {
                Entry known = _sizes[index];
                known.Used = _time.GetTimestamp();
                known.Drawn = known.Used;
                known.Draw = ++_draws;
                _sizes.RemoveAt(index);
                _sizes.Insert(0, known);
                // What a render that waited kept beyond the usual.
                ReleaseResting(MaxSizes);
                return known.Interpolator;
            }

            if (_isCrowded && _sizes.Count >= MaxSizes)
            {
                LeaveOut(size, s_together);
                return null;
            }

            ReleaseResting(MaxSizes - 1);
            if (_sizes.Count >= MaxSizes)
            {
                if (!waits)
                {
                    LeaveOut(size, s_inUse);
                    return null;
                }

                if (_sizes.Count >= MaxSizesInUse)
                {
                    // The one that was kept longest stays, so that at least one size is there at every frame.
                    Entry gone = _sizes.MaxBy(static item => item.Order)!;
                    Release(gone.Interpolator);
                    _sizes.Remove(gone);
                }
            }

            if (_leftOut == size)
            {
                _leftOut = null;
                _isAsking = false;
            }

            entry = new Entry(size, ++_started) { Used = _time.GetTimestamp() };
            entry.Drawn = entry.Used;
            entry.Draw = ++_draws;
            entry.Interpolator = Task.Factory.StartNew(
                () =>
                {
                    try
                    {
                        return create(size);
                    }
                    finally
                    {
                        // Getting ready can take longer than a size counts as in use. This comes before the task is seen as done.
                        lock (_lock)
                            entry.Used = _time.GetTimestamp();
                    }
                },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            _sizes.Insert(0, entry);
            if (_sizes.Count > MaxSizes)
                LookAgainLater(s_inUse);
        }

        entry.Interpolator.ContinueWith(
            finished =>
            {
                if (finished.Exception is { } exception)
                    s_logger.LogWarning(exception.InnerException, "Frames of {Size} cannot be interpolated", size);
                Changed?.Invoke();
            },
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        Changed?.Invoke();
        return entry.Interpolator;
    }

    private bool IsResting(Entry entry) => entry.Interpolator.IsCompleted && _time.GetElapsedTime(entry.Used) >= s_inUse;

    private void ReleaseResting(int kept)
    {
        for (int i = _sizes.Count - 1; i >= 0 && _sizes.Count > kept; i--)
        {
            if (!IsResting(_sizes[i]))
                continue;
            _droppedFailure |= _sizes[i].Interpolator.IsFaulted;
            Release(_sizes[i].Interpolator);
            _sizes.RemoveAt(i);
        }
    }

    // Outside the lock, as whoever listens may ask again.
    private void TellIfNoLongerFailed()
    {
        lock (_lock)
        {
            if (!_droppedFailure)
                return;
            _droppedFailure = false;
            if (_isDisposed || _sizes.Exists(static item => item.Interpolator.IsFaulted))
                return;
        }

        Changed?.Invoke();
    }

    private void LeaveOut(PixelSize size, TimeSpan after)
    {
        long now = _time.GetTimestamp();
        if (_leftOut != size)
        {
            // One at a time, where several are left out.
            if (_leftOut != null && _isAsking)
                return;
            _leftOut = size;
            _leftOutSince = _draws;
            foreach (Entry entry in _sizes)
                entry.WasBetween = false;
            _isAsking = false;
        }

        if (_isAsking && _leftOutDraw < _askedAt)
            _answeredTime = now;
        foreach (Entry entry in _sizes)
            entry.WasBetween |= entry.Draw > _leftOutSince;
        _leftOutAt = now;
        _leftOutDraw = ++_draws;
        LookAgainLater(after);
    }

    // A preview that stands still does not ask again by itself, and neither does a render that has ended. Asking again does not put off
    // a look that is due.
    private void LookAgainLater(TimeSpan after)
    {
        _later ??= _time.CreateTimer(_ => LookAgain(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        long now = _time.GetTimestamp();
        if (_lookFrom is { } from && _time.GetElapsedTime(from, now) + after >= _lookAfter)
            return;
        _lookFrom = now;
        _lookAfter = after;
        _later.Change(after, Timeout.InfiniteTimeSpan);
    }

    private bool IsDrawnWithLeftOut(Entry entry)
        => _isAsking ? entry.Draw > _askedAt : _time.GetElapsedTime(entry.Drawn, _leftOutAt).Duration() <= s_together;

    private void LookAgain()
    {
        if (LookAgainCore())
            AsksToDrawAgain?.Invoke();
        TellIfNoLongerFailed();
    }

    // True where the preview is to be drawn again, to see which sizes it shows now.
    private bool LookAgainCore()
    {
        PixelSize size;
        lock (_lock)
        {
            _lookFrom = null;
            if (_isDisposed)
                return false;
            ReleaseResting(MaxSizes);
            if (_sizes.Count > MaxSizes)
                LookAgainLater(s_inUse);
            if (_leftOut is not { } leftOut)
                return false;
            if (_sizes.Count >= MaxSizes)
            {
                if (_isAsking && _leftOutDraw < _askedAt)
                {
                    // The preview may take a while to be drawn again, or show something else by now.
                    if (_time.GetElapsedTime(_askedTime) < s_inUse)
                    {
                        LookAgainLater(s_together);
                    }
                    else
                    {
                        _leftOut = null;
                        _isAsking = false;
                    }

                    return false;
                }

                // The rest of that picture may still be on its way.
                if (_isAsking && _time.GetElapsedTime(_answeredTime) < s_together / 2)
                {
                    LookAgainLater(s_together / 2);
                    return false;
                }

                // Taking the place of a size in the same picture would only have that one ask for its place back.
                if (_sizes.TrueForAll(IsDrawnWithLeftOut))
                {
                    // Sizes drawn in turns with the one left out are in the same picture. Those drawn only before it may be of an
                    // earlier one, so the preview is asked to draw what it shows now.
                    if (!_isAsking && AsksToDrawAgain != null
                        && !_sizes.TrueForAll(static item => item.WasBetween))
                    {
                        _isAsking = true;
                        _askedAt = ++_draws;
                        _askedTime = _time.GetTimestamp();
                        _isCrowded = true;
                        LookAgainLater(s_together);
                        return true;
                    }

                    _isCrowded = true;
                    _isAsking = false;
                    _leftOut = null;
                    return false;
                }

                int free = _sizes.FindLastIndex(item => IsResting(item) && !IsDrawnWithLeftOut(item));
                if (free < 0)
                {
                    LookAgainLater(s_inUse);
                    return false;
                }

                while (_sizes.Count >= MaxSizes && free >= 0)
                {
                    _droppedFailure |= _sizes[free].Interpolator.IsFaulted;
                    Release(_sizes[free].Interpolator);
                    _sizes.RemoveAt(free);
                    free = _sizes.FindLastIndex(item => IsResting(item) && !IsDrawnWithLeftOut(item));
                }
            }

            _isCrowded = false;
            _isAsking = false;
            _leftOut = null;
            size = leftOut;
        }

        try
        {
            Start(size, waits: false);
        }
        catch (ObjectDisposedException)
        {
        }

        return false;
    }

    private sealed class Entry(PixelSize size, long order)
    {
        public PixelSize Size { get; } = size;

        // Set once, before the entry is kept.
        public Task<ILiveInterpolator> Interpolator { get; set; } = null!;

        public long Order { get; } = order;

        public long Used { get; set; }

        // When a frame of it was last asked for or drawn again.
        public long Drawn { get; set; }

        public long Draw { get; set; }

        // Drawn between two requests for the size that is left out.
        public bool WasBetween { get; set; }
    }

    private static void Release(Task<ILiveInterpolator> interpolator)
        => interpolator.ContinueWith(
            static finished => finished.Result.Dispose(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion,
            TaskScheduler.Default);

    private static Bitmap Draw(BackgroundMatte matte, int width, int height)
    {
        var picture = new Bitmap(width, height, BitmapColorType.Bgra8888, BitmapAlphaType.Opaque);
        using var canvas = new SKCanvas(picture.SKBitmap);
        canvas.DrawImage(
            matte.Image, new SKRect(0, 0, matte.Width, matte.Height), new SKRect(0, 0, width, height),
            new SKSamplingOptions(SKFilterMode.Linear), s_white);
        return picture;
    }

    private static readonly SKPaint s_white = new() { Color = SKColors.White };

    private static bool IsTransparent(Bitmap picture)
    {
        if (picture.AlphaType == BitmapAlphaType.Opaque)
            return false;

        for (int y = 0; y < picture.Height; y++)
        {
            if (picture.ColorType == BitmapColorType.Bgra8888)
            {
                foreach (Bgra8888 pixel in picture.GetRow<Bgra8888>(y))
                {
                    if (pixel.A != byte.MaxValue)
                        return true;
                }
            }
            else
            {
                ReadOnlySpan<ushort> row = picture.GetRow<ushort>(y);
                for (int i = 3; i < row.Length; i += 4)
                {
                    if (row[i] != ushort.MaxValue)
                        return true;
                }
            }
        }

        return false;
    }

    // How opaque picture is, as a gray one with the same pixels.
    private static Bitmap GetAlpha(Bitmap picture)
    {
        var alpha = Bitmap.CreateUninitialized(picture.Width, picture.Height, picture.ColorType, BitmapAlphaType.Opaque, picture.ColorSpace);
        for (int y = 0; y < picture.Height; y++)
        {
            if (picture.ColorType == BitmapColorType.Bgra8888)
                Spread<byte>(picture.GetRow(y), alpha.GetRow(y), byte.MaxValue);
            else
                Spread<ushort>(picture.GetRow<ushort>(y), alpha.GetRow<ushort>(y), ushort.MaxValue);
        }

        return alpha;
    }

    private static void Spread<T>(ReadOnlySpan<T> source, Span<T> result, T opaque)
        where T : struct
    {
        for (int i = 0; i + 3 < source.Length; i += 4)
        {
            result[i] = result[i + 1] = result[i + 2] = source[i + 3];
            result[i + 3] = opaque;
        }
    }

    // The colors are multiplied by the alpha, so none of them is above it.
    private static void SetAlpha(Bitmap picture, Bitmap alpha)
    {
        for (int y = 0; y < picture.Height; y++)
        {
            if (picture.ColorType == BitmapColorType.Bgra8888)
                Limit<byte>(alpha.GetRow(y), picture.GetRow(y));
            else
                Limit<ushort>(alpha.GetRow<ushort>(y), picture.GetRow<ushort>(y));
        }
    }

    private static void Limit<T>(ReadOnlySpan<T> alpha, Span<T> row)
        where T : struct, System.Numerics.INumber<T>
    {
        for (int i = 0; i + 3 < row.Length; i += 4)
        {
            T limit = alpha[i + 1];
            row[i] = T.Min(row[i], limit);
            row[i + 1] = T.Min(row[i + 1], limit);
            row[i + 2] = T.Min(row[i + 2], limit);
            row[i + 3] = limit;
        }
    }
}
