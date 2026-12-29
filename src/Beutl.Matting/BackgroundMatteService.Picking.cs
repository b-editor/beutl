using Beutl.Media;
using Beutl.Media.Mattes;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Matting;

// Answering the clicks of the preview, on the worker thread before anything else.
public sealed partial class BackgroundMatteService
{
    private readonly LinkedList<PickRequest> _picks = [];
    private readonly HashSet<SubjectPicker> _pickers = [];
    // Those that were closed, whose pictures the worker thread lets go of.
    private readonly Queue<SubjectPicker> _closed = new();

    private sealed record PickRequest(SubjectPicker Picker, SubjectClick[] Clicks, TaskCompletionSource<BackgroundMatte?> Done);

    private sealed class SubjectPicker(BackgroundMatteService owner, SKBitmap picture) : ISubjectPicker
    {
        // The clicks answered last and the mask after each, so that one more click, or a pointer that moves, takes one look.
        private readonly List<(SubjectClick Click, TrackedMask Mask)> _chain = [];
        private IEncodedFrame? _frame;

        public bool IsDisposed { get; private set; }

        public Task<BackgroundMatte?> SelectAsync(IReadOnlyList<BackgroundRemovalPick> clicks, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(clicks);
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            return owner.Ask(this, [.. clicks.Select(pick => new SubjectClick(pick.X, pick.Y, pick.Adds))], cancellationToken);
        }

        public void Dispose()
        {
            if (IsDisposed)
                return;
            IsDisposed = true;
            owner.Close(this);
        }

        // On the worker thread.
        public BackgroundMatte? Select(ITrackerModel model, SubjectClick[] clicks)
        {
            if (clicks.Length == 0 || !clicks.Any(click => click.Adds))
                return null;

            _frame ??= model.Encode(picture);
            int kept = 0;
            while (kept < _chain.Count && kept < clicks.Length && _chain[kept].Click == clicks[kept])
                kept++;
            _chain.RemoveRange(kept, _chain.Count - kept);
            for (int count = kept + 1; count <= clicks.Length; count++)
            {
                float[]? prior = count == 1 ? null : _chain[count - 2].Mask.Logits;
                _chain.Add((clicks[count - 1], SubjectTracker.SelectNext(model, _frame, clicks.AsSpan(0, count), prior)));
            }

            TrackedMask mask = _chain[^1].Mask;
            if (mask.Presence <= 0 || !mask.Logits.Any(logit => logit > 0))
                return null;

            return ToMatte(mask.Logits);
        }

        public void Release()
        {
            _frame?.Dispose();
            _frame = null;
            picture.Dispose();
        }
    }

    // How sure the model is at each point of a mask.
    private static BackgroundMatte ToMatte(float[] logits)
    {
        var values = new byte[ITrackerModel.MaskLength];
        for (int i = 0; i < values.Length; i++)
            values[i] = (byte)((255 / (1 + MathF.Exp(-logits[i]))) + 0.5f);
        return new BackgroundMatte(ITrackerModel.MaskSide, ITrackerModel.MaskSide, values);
    }

    public IReadOnlyList<BackgroundMattePickedSubject> FindPickedSubjects(BackgroundMatteSubject subject, int frame)
    {
        ArgumentNullException.ThrowIfNull(subject);
        if (subject.Picks is not { } picks || _disposed.IsCancellationRequested)
            return [];

        string source;
        try
        {
            source = _keys.Get(subject.Path, subject.Deinterlace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Could not read a video or an image to find its subjects");
            return [];
        }

        var found = new List<BackgroundMattePickedSubject>();
        foreach (IGrouping<int, BackgroundRemovalPick> number in picks.GroupBy(pick => pick.Subject).OrderBy(group => group.Key))
        {
            SubjectAnchors anchors = SubjectAnchors.Of(new BackgroundRemovalPicks(number), subject.IsStill);
            if (anchors.IsEmpty)
                continue;

            SubjectAnchor anchor = anchors.Ruling(frame).Single();
            if (GetTrackFile(subject.Folder, source, anchor).TryGet(frame, out TrackEntry? entry))
                found.Add(new BackgroundMattePickedSubject(number.Key, entry!.IsThere ? ToMatte(entry.Logits) : null));
        }

        return found;
    }

    public bool CanPickSubjects => _models.HasTracker;

    public BackgroundMattePickerDownload? PickerDownload
    {
        get
        {
            if (!_models.HasTracker)
                return null;

            MatteModelDownload download = _models.GetDownload(MatteModelNames.Tracker);
            return download.State is MatteModelDownloadState.Downloading or MatteModelDownloadState.Failed
                ? new BackgroundMattePickerDownload(
                    download.BytesDone, download.BytesTotal > 0 ? download.BytesTotal : null, download.Failure)
                : null;
        }
    }

    public ISubjectPicker OpenPicker(Bitmap picture)
    {
        ArgumentNullException.ThrowIfNull(picture);
        if (!_models.HasTracker)
            throw new BackgroundMatteException("This computer cannot follow picked subjects.");

        var picker = new SubjectPicker(this, MattePictures.Create(picture));
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed.IsCancellationRequested, this);
            _pickers.Add(picker);
        }

        // The user has asked for it, so a download that failed or was canceled is tried again.
        if (_models.GetDownload(MatteModelNames.Tracker).State != MatteModelDownloadState.Ready)
            _models.Download(MatteModelNames.Tracker, isAskedFor: true);
        Changed();
        return picker;
    }

    public void CancelPickerDownload()
    {
        if (_models.HasTracker)
            _models.CancelDownload(MatteModelNames.Tracker);
        Wake();
        Changed();
    }

    private Task<BackgroundMatte?> Ask(SubjectPicker picker, SubjectClick[] clicks, CancellationToken cancellationToken)
    {
        var done = new TaskCompletionSource<BackgroundMatte?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed.IsCancellationRequested, this);
            // The pointer has moved on from what was asked before.
            for (LinkedListNode<PickRequest>? node = _picks.First; node != null;)
            {
                LinkedListNode<PickRequest>? next = node.Next;
                if (node.Value.Picker == picker)
                {
                    node.Value.Done.TrySetCanceled(CancellationToken.None);
                    _picks.Remove(node);
                }

                node = next;
            }

            _picks.AddLast(new PickRequest(picker, clicks, done));
        }

        CancellationTokenRegistration registration = cancellationToken.Register(() => done.TrySetCanceled(cancellationToken));
        done.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        Wake();
        return done.Task;
    }

    private void Close(SubjectPicker picker)
    {
        lock (_lock)
        {
            if (!_pickers.Remove(picker))
                return;
            _closed.Enqueue(picker);
            foreach (PickRequest request in _picks.Where(request => request.Picker == picker))
                request.Done.TrySetCanceled(CancellationToken.None);
        }

        if (!_disposed.IsCancellationRequested)
            Wake();
    }

    // Answers one request of the preview. False where there is none that can be answered now.
    private bool TryPick()
    {
        PickRequest? request = null;
        lock (_lock)
        {
            while (_closed.TryDequeue(out SubjectPicker? closed))
                closed.Release();
            while (_picks.First is { } first && (first.Value.Done.Task.IsCompleted || first.Value.Picker.IsDisposed))
                _picks.RemoveFirst();
            request = _picks.First?.Value;
        }

        if (request == null)
            return false;

        try
        {
            if (_models.TryGetTracker() is not { } tracker)
            {
                // It waits for the download, which wakes the thread when it ends.
                MatteModelDownload download = _models.GetDownload(MatteModelNames.Tracker);
                if (download.State == MatteModelDownloadState.Downloading)
                    return false;
                throw new BackgroundMatteException(
                    download.Failure?.Message ?? "The model that follows the subjects could not be installed.");
            }

            lock (_lock)
                _picks.Remove(request);
            request.Done.TrySetResult(request.Picker.Select(tracker, request.Clicks));
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not pick a subject");
            lock (_lock)
                _picks.Remove(request);
            request.Done.TrySetException(ex as BackgroundMatteException ?? new BackgroundMatteException("No subject could be picked.", ex));
        }

        return true;
    }

    // After the worker thread has ended.
    private void DisposePickers()
    {
        lock (_lock)
        {
            foreach (PickRequest request in _picks)
                request.Done.TrySetCanceled(CancellationToken.None);
            _picks.Clear();
            foreach (SubjectPicker picker in _pickers)
                picker.Release();
            _pickers.Clear();
            while (_closed.TryDequeue(out SubjectPicker? closed))
                closed.Release();
        }
    }
}
