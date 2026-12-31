using Beutl.Media;
using Beutl.Media.Mattes;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Matting;

// Following picked subjects on the worker thread. A track is followed frame by frame from its anchor, and the mattes of the wanted frames
// that it passes are made on the way, while their pictures are at hand.
public sealed partial class BackgroundMatteService
{
    private const string TrackExtension = ".track";
    // The tracks whose state is kept, so that going on does not read the file and the last frames again.
    private const int MaxTracks = 8;
    // Frames read at once while following backwards, as reading one before the last costs a seek.
    private const int BackwardChunk = 16;
    // Two runs, as subjects on one side and the other of the frame take turns.
    private const int MaxPictures = (2 * BackwardChunk) + 4;
    // Each takes some 16 MB, and the subjects on one frame share it.
    private const int MaxEncoded = 2;

    private readonly Dictionary<string, TrackFile> _trackFiles = new(StringComparer.Ordinal);
    // The newest first, on the worker thread alone.
    private readonly LinkedList<TrackState> _tracks = [];
    private readonly LinkedList<((string Source, int Frame) Key, SKBitmap Picture)> _pictures = [];
    private readonly LinkedList<((string Source, int Frame) Key, IEncodedFrame Frame)> _encoded = [];

    // What following needs: the file, and the files of its mattes.
    private sealed record TrackPlan(BackgroundMatteSubject Subject, MatteSources Sources)
    {
        // Where subjects are picked.
        public SubjectAnchors Anchors => Sources.Anchors!;
    }

    private sealed class TrackState(string path, int direction, SubjectTracker tracker, int last)
    {
        public string Path => path;

        public int Direction => direction;

        public SubjectTracker Tracker => tracker;

        // The frame that was followed last, and may have been skipped where it could not be read.
        public int Last { get; set; } = last;
    }

    private enum TrackStep
    {
        // The matte of the frame is there.
        Made,
        // A step was taken towards it.
        Stepped,
        // It cannot be reached: a frame on the way cannot be read, or the video ends before it.
        Unreachable,
        PastEnd,
    }

    // Takes one step towards the matte of a frame: follows one subject by one frame, or, where every subject that rules the frame has been
    // followed to it, makes the matte. isWanted says which frames passed on the way get their mattes at once.
    private TrackStep Advance(
        TrackPlan plan, int target, IMatteModel model, ITrackerModel tracker, Func<int, bool> isWanted, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The one that is farthest from the frame goes first, so that the subjects come to each frame together: it is looked at once, and
        // its matte is made on the way.
        SubjectAnchor? behind = null;
        int farthest = -1;
        foreach (SubjectAnchor anchor in plan.Anchors.Ruling(target))
        {
            if (GetTrackFile(plan, anchor).Contains(target))
                continue;

            int distance = Math.Abs(target - GetReached(plan, anchor, target));
            if (distance > farthest)
                (behind, farthest) = (anchor, distance);
        }

        if (behind != null)
        {
            return Step(
                plan, behind, GetTrackFile(plan, behind), target, tracker, frame => MakeOnTheWay(plan, frame, model, isWanted), cancellationToken);
        }

        return TryCompose(plan, target, model) ? TrackStep.Made : TrackStep.Unreachable;
    }

    // The frame that the track of an anchor has got to on the way to the target, and one before the anchor where it has not started.
    private int GetReached(TrackPlan plan, TrackAnchor anchor, int target)
    {
        int direction = target >= anchor.Frame ? 1 : -1;
        string path = GetTrackPath(plan, anchor);
        foreach (TrackState state in _tracks)
        {
            if (state.Path == path && state.Direction == direction)
                return state.Last;
        }

        TrackFile file = GetTrackFile(plan, anchor);
        return file.Contains(anchor.Frame) ? FindLast(file, anchor.Frame, direction) : anchor.Frame - direction;
    }

    // The last frame of those that follow the anchor without a gap in the file.
    private static int FindLast(TrackFile file, int anchor, int direction)
    {
        int last = anchor;
        while (last + direction >= 0 && file.Contains(last + direction))
            last += direction;
        return last;
    }

    // Follows one anchor by one frame, or looks at the frame that it is on. onFollowed is told of each frame that it has got to.
    private TrackStep Step(
        TrackPlan plan, TrackAnchor anchor, TrackFile file, int target, ITrackerModel tracker, Action<int> onFollowed,
        CancellationToken cancellationToken)
    {
        int direction = target >= anchor.Frame ? 1 : -1;
        if (!file.Contains(anchor.Frame))
        {
            if (TryEncode(plan, anchor.Frame, tracker, false, out IEncodedFrame? picked) != FrameRead.Read)
                return TrackStep.Unreachable;

            file.Add(anchor.Frame, anchor.Start(tracker, picked!));
            onFollowed(anchor.Frame);
            return TrackStep.Stepped;
        }

        if (GetTrack(plan, anchor, file, direction, tracker, cancellationToken) is not { } state)
            return TrackStep.Stepped;

        // The frame was passed before and could not be read.
        if ((state.Last - target) * direction >= 0)
            return TrackStep.Unreachable;

        int next = state.Last + direction;
        FrameRead read = TryEncode(plan, next, tracker, direction < 0, out IEncodedFrame? frame);
        if (read == FrameRead.PastEnd)
            return TrackStep.PastEnd;

        // The track goes on past a frame that cannot be read, which is tried again when the track is taken up again.
        if (read != FrameRead.Read)
        {
            state.Last = next;
            return next == target ? TrackStep.Unreachable : TrackStep.Stepped;
        }

        // Only once it has been followed, so that a failure of the model has it tried again.
        file.Add(next, state.Tracker.Follow(frame!));
        state.Last = next;
        onFollowed(next);
        return TrackStep.Stepped;
    }

    // The state of a track: what is left of the last time, or taken up again from the file. Null where the record of the anchor is
    // damaged.
    private TrackState? GetTrack(
        TrackPlan plan, TrackAnchor anchor, TrackFile file, int direction, ITrackerModel tracker, CancellationToken cancellationToken)
    {
        string path = GetTrackPath(plan, anchor);
        for (LinkedListNode<TrackState>? node = _tracks.First; node != null; node = node.Next)
        {
            if (node.Value.Path == path && node.Value.Direction == direction)
            {
                _tracks.Remove(node);
                _tracks.AddFirst(node);
                return node.Value;
            }
        }

        int last = FindLast(file, anchor.Frame, direction);
        if (!file.TryGet(anchor.Frame, out TrackEntry? picked))
        {
            // The record of the anchor itself is damaged: the subject is picked again before it is followed.
            if (!file.Contains(anchor.Frame))
                return null;
            throw new BackgroundMatteException($"{plan.Subject.Path} could not be read.");
        }

        // What the memory takes up is read before the model looks at anything, as a file can come from anyone.
        var recalled = new List<(int Frame, TrackEntry Entry)>(SubjectTracker.Pointers);
        while (ReadRecalled(file, anchor.Frame, direction, last, recalled, cancellationToken) is { } damaged)
            last = damaged - direction;

        if (TryEncode(plan, anchor.Frame, tracker, false, out IEncodedFrame? pickedFrame) != FrameRead.Read)
            throw new BackgroundMatteException($"{plan.Subject.Path} could not be read.");

        var state = new TrackState(path, direction, SubjectTracker.Start(tracker, pickedFrame!, picked!), anchor.Frame);
        foreach ((int frame, TrackEntry entry) in recalled)
        {
            IEncodedFrame? encoded = null;
            if ((last - frame) * direction < SubjectTracker.Memories - 1
                && TryEncode(plan, frame, tracker, false, out encoded) != FrameRead.Read)
            {
                encoded = null;
            }

            state.Tracker.Recall(encoded, entry);
        }

        state.Last = last;
        _tracks.AddFirst(state);
        while (_tracks.Count > MaxTracks)
            _tracks.RemoveLast();
        return state;
    }

    // Reads what the memory keeps of the frames up to last that were followed: the pointers of the last ones, and the pictures of the
    // very last. Where records among them turn out to be damaged, which forgets them, the first of those frames: the track ends
    // before it, and is followed again from there.
    private int? ReadRecalled(
        TrackFile file, int anchor, int direction, int last, List<(int Frame, TrackEntry Entry)> recalled,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed.IsCancellationRequested, this);
        recalled.Clear();
        int first = direction > 0
            ? Math.Max(anchor + 1, last - (SubjectTracker.Pointers - 2))
            : Math.Min(anchor - 1, last + (SubjectTracker.Pointers - 2));
        int? damaged = null;
        for (int frame = first; (last - frame) * direction >= 0; frame += direction)
        {
            if (file.TryGet(frame, out TrackEntry? entry))
                recalled.Add((frame, entry!));
            else if (!file.Contains(frame))
                damaged ??= frame;
            else
                break;
        }

        return damaged;
    }

    private void MakeOnTheWay(TrackPlan plan, int frame, IMatteModel model, Func<int, bool> isWanted)
    {
        if (isWanted(frame) && plan.Anchors.Ruling(frame).All(anchor => GetTrackFile(plan, anchor).Contains(frame)))
            TryCompose(plan, frame, model);
    }

    // Makes the matte of a frame to which every subject that rules it has been followed, unless it is there already.
    private bool TryCompose(TrackPlan plan, int frame, IMatteModel model)
    {
        MatteFile file = plan.Sources.Own(frame);
        if (file.Contains((UInt128)frame))
            return true;

        var masks = new List<float[]>();
        foreach (SubjectAnchor anchor in plan.Anchors.Ruling(frame))
        {
            if (!GetTrackFile(plan, anchor).TryGet(frame, out TrackEntry? entry))
                return false;
            if (entry!.IsThere)
                masks.Add(entry.Logits);
        }

        if (ReadPicture(plan, frame, false, out SKBitmap? picture) != FrameRead.Read)
            return false;

        BackgroundMatte matte = SubjectMatte.Compose(picture!, masks, model);
        file.Add((UInt128)frame, matte);
        OnAdded(file, (UInt128)frame, matte);
        NotifyPicked(file, frame);
        return true;
    }

    // Whether every subject that rules a frame has been followed to it, so that its matte takes no more than one look by the matte model.
    private bool IsFollowed(TrackPlan plan, int frame)
        => plan.Anchors.Ruling(frame).All(anchor => GetTrackFile(plan, anchor).Contains(frame));

    // Whether one of the picked subjects is not on a frame, as far as it has been followed to it.
    private bool IsHidden(TrackPlan plan, int frame)
        => plan.Anchors.Ruling(frame).Any(anchor => GetTrackFile(plan, anchor).TryGetPresence(frame, out bool isThere) && !isThere);

    private void NotifyPicked(MatteFile file, int frame)
    {
        bool wasMissed;
        lock (_lock)
        {
            // The frames around those that the preview asked for steady them, so they are drawn again as well.
            wasMissed = _missed.Remove((file, (UInt128)frame))
                || _missed.Any(missed => missed.Key <= int.MaxValue && Math.Abs((int)missed.Key - frame) <= 2);
        }

        if (wasMissed)
            MatteAdded?.Invoke(this, EventArgs.Empty);
    }

    private string GetTrackPath(TrackPlan plan, TrackAnchor anchor) => GetTrackPath(plan.Subject.Folder, plan.Sources.Source, anchor);

    private string GetTrackPath(string? folder, string source, TrackAnchor anchor)
    {
        string name = $"{source}-{MatteModelNames.Tracker}-{anchor.Hash}{TrackExtension}";
        return ProjectCache.GetFolder(folder, FolderName) is { } own ? Path.Combine(own, name) : Path.Combine(_cacheFolder, name);
    }

    private TrackFile GetTrackFile(TrackPlan plan, TrackAnchor anchor)
        => GetTrackFile(plan.Subject.Folder, plan.Sources.Source, anchor);

    private TrackFile GetTrackFile(string? folder, string source, TrackAnchor anchor)
    {
        string path = GetTrackPath(folder, source, anchor);
        string cached = Path.Combine(_cacheFolder, Path.GetFileName(path));
        lock (_lock)
        {
            if (!_trackFiles.TryGetValue(path, out TrackFile? file))
                _trackFiles[path] = file = new TrackFile(path, path == cached ? null : cached);
            return file;
        }
    }

    private enum FrameRead
    {
        Read,
        Failed,
        PastEnd,
    }

    private FrameRead TryEncode(TrackPlan plan, int index, ITrackerModel tracker, bool isBackwards, out IEncodedFrame? frame)
    {
        (string, int) key = (plan.Sources.Source, index);
        for (LinkedListNode<((string, int) Key, IEncodedFrame Frame)>? node = _encoded.First; node != null; node = node.Next)
        {
            if (node.Value.Key == key)
            {
                _encoded.Remove(node);
                _encoded.AddFirst(node);
                frame = node.Value.Frame;
                return FrameRead.Read;
            }
        }

        frame = null;
        FrameRead read = ReadPicture(plan, index, isBackwards, out SKBitmap? picture);
        if (read != FrameRead.Read)
            return read;

        frame = tracker.Encode(picture!);
        _encoded.AddFirst((key, frame));
        while (_encoded.Count > MaxEncoded)
        {
            _encoded.Last!.Value.Frame.Dispose();
            _encoded.RemoveLast();
        }

        return FrameRead.Read;
    }

    // The picture stays the cache's. Backwards, the frames before it are read along with it.
    private FrameRead ReadPicture(TrackPlan plan, int index, bool isBackwards, out SKBitmap? picture)
    {
        if (FindPicture((plan.Sources.Source, index), out picture))
            return FrameRead.Read;

        int first = isBackwards && !plan.Subject.IsStill ? Math.Max(0, index - BackwardChunk + 1) : index;
        for (int number = first; number < index; number++)
        {
            if (!FindPicture((plan.Sources.Source, number), out _))
                Read(plan, number);
        }

        FrameRead read = Read(plan, index);
        FindPicture((plan.Sources.Source, index), out picture);
        return read;
    }

    private FrameRead Read(TrackPlan plan, int index)
    {
        BackgroundMatteSubject subject = plan.Subject;
        var frame = new MediaFrame(subject.Path, subject.IsStill ? null : index, subject.Deinterlace);
        SKBitmap? picture;
        try
        {
            if (!TryReadPicture(frame, plan.Sources.Source, out picture))
                return FrameRead.Failed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BackgroundMatteException)
        {
            s_logger.LogWarning(ex, "Could not read a frame to follow subjects on");
            return FrameRead.Failed;
        }

        if (picture == null)
            return FrameRead.PastEnd;

        _pictures.AddFirst(((plan.Sources.Source, index), picture));
        while (_pictures.Count > MaxPictures)
        {
            _pictures.Last!.Value.Picture.Dispose();
            _pictures.RemoveLast();
        }

        return FrameRead.Read;
    }

    private bool FindPicture((string, int) key, out SKBitmap? picture)
    {
        for (LinkedListNode<((string, int) Key, SKBitmap Picture)>? node = _pictures.First; node != null; node = node.Next)
        {
            if (node.Value.Key == key)
            {
                _pictures.Remove(node);
                _pictures.AddFirst(node);
                picture = node.Value.Picture;
                return true;
            }
        }

        picture = null;
        return false;
    }

    // What following takes up again from the files and the video. On the worker thread, or after it has ended.
    private void ReleaseTracks()
    {
        _tracks.Clear();
        foreach (((string, int) _, IEncodedFrame frame) in _encoded)
            frame.Dispose();
        _encoded.Clear();
        foreach (((string, int) _, SKBitmap picture) in _pictures)
            picture.Dispose();
        _pictures.Clear();
    }

    private void DisposeTracks()
    {
        ReleaseTracks();
        foreach (TrackFile file in _trackFiles.Values)
            file.Dispose();
    }
}
