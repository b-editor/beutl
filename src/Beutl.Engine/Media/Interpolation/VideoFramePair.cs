using System.Diagnostics.CodeAnalysis;
using Beutl.Media.Source;

namespace Beutl.Media.Interpolation;

// The two frames around a moment of a video, and what was made of them. It keeps copies, as a reader may give a frame that lies in its
// own buffer, so that a video that is slowed down has each of its frames read once, one after the other. read gives null for a frame that
// cannot be read, as after the last one.
internal sealed class VideoFramePair(Func<int, Ref<Bitmap>?> read) : IDisposable
{
    // How many pictures it keeps of those that were made. A video at 1 % has 63 between two frames, which take 2 GB in 4K.
    public const int MaxMade = 4;

    // By their numbers. A frame is the second one of its pair first, and then the first one of the next.
    private readonly (int Frame, Ref<Bitmap>? Picture)[] _frames = [(-1, null), (-1, null)];
    // The one that was made first comes first.
    private readonly List<(int Phase, Ref<Bitmap> Picture)> _made = [];
    private (int Frame, FrameInterpolation Kind) _madeOf = (-1, default);
    private (int Frame, FrameChange Change) _change = (-1, default);

    // The frame before the moment.
    public int Frame { get; private set; }

    public Bitmap? Before => Get(Frame);

    public Bitmap? After => Get(Frame + 1);

    // Null where one of the two cannot be read.
    public FrameChange? Change
    {
        get
        {
            if (_change.Frame == Frame)
                return _change.Change;
            if (Before is not { } before || After is not { } after)
                return null;

            // The size of the pictures can change in the middle of a stream.
            FrameChange change = before.Width != after.Width || before.Height != after.Height || before.ColorType != after.ColorType
                || before.AlphaType != after.AlphaType || before.ColorSpace != after.ColorSpace
                    ? FrameChange.Cut
                    : FrameComparer.Compare(before, after);
            _change = (Frame, change);
            return change;
        }
    }

    public void MoveTo(int frame) => Frame = frame;

    // The picture that was made of the two at phase, which stays this object's.
    public bool TryGetMade(FrameInterpolation kind, int phase, [NotNullWhen(true)] out Ref<Bitmap>? picture)
    {
        picture = _madeOf == (Frame, kind) ? _made.Find(item => item.Phase == phase).Picture : null;
        return picture != null;
    }

    public void Keep(FrameInterpolation kind, int phase, Ref<Bitmap> picture)
    {
        if (_madeOf != (Frame, kind))
        {
            ForgetMade();
            _madeOf = (Frame, kind);
        }

        int replaced = _made.FindIndex(item => item.Phase == phase);
        if (replaced < 0 && _made.Count == MaxMade)
            replaced = 0;
        if (replaced >= 0)
        {
            _made[replaced].Picture.Dispose();
            _made.RemoveAt(replaced);
        }

        _made.Add((phase, picture));
    }

    // A copy of the caller's own of a frame that may be one of the two.
    public bool TryRead(int frame, [NotNullWhen(true)] out Ref<Bitmap>? picture)
    {
        picture = null;
        if (Get(frame) == null)
            return false;
        picture = Find(frame)!.Clone();
        return true;
    }

    // The file, or how it is read, has changed.
    public void Clear()
    {
        ForgetMade();
        _change = (-1, default);
        foreach (ref (int Frame, Ref<Bitmap>? Picture) held in _frames.AsSpan())
        {
            held.Picture?.Dispose();
            held = (-1, null);
        }
    }

    public void Dispose() => Clear();

    private void ForgetMade()
    {
        foreach ((_, Ref<Bitmap> picture) in _made)
            picture.Dispose();
        _made.Clear();
        _madeOf = (-1, default);
    }

    private Ref<Bitmap>? Find(int frame)
        => _frames[0].Frame == frame ? _frames[0].Picture : _frames[1].Frame == frame ? _frames[1].Picture : null;

    private Bitmap? Get(int frame)
    {
        if (Find(frame) is { } held)
            return held.Value;
        if (frame < 0 || read(frame) is not { } picture)
            return null;

        Bitmap copy;
        using (picture)
            copy = Copy(picture.Value);

        // In place of the one that is not of the pair.
        ref (int Frame, Ref<Bitmap>? Picture) place = ref _frames[_frames[0].Frame == Frame || _frames[0].Frame == Frame + 1 ? 1 : 0];
        place.Picture?.Dispose();
        place = (frame, Ref<Bitmap>.Create(copy));
        return copy;
    }

    // With 8 or 16 bits a channel, as decoders give them, and with colors that can be mixed where the picture is transparent in part.
    private static Bitmap Copy(Bitmap picture)
    {
        BitmapColorType type = picture.ColorType is BitmapColorType.Bgra8888 or BitmapColorType.Rgba16161616
            ? picture.ColorType
            : BitmapColorType.Rgba16161616;
        BitmapAlphaType alpha = picture.AlphaType == BitmapAlphaType.Unpremul ? BitmapAlphaType.Premul : picture.AlphaType;
        return type == picture.ColorType && alpha == picture.AlphaType ? picture.Clone() : picture.Convert(type, alpha);
    }
}
