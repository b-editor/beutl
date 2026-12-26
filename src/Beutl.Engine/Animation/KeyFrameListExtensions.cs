using Beutl.Collections;
using Beutl.JsonConverters;

namespace Beutl.Animation;

// The lookups by time over a key frame list, which is kept in time order.
public static class KeyFrameListExtensions
{
    public static void Add(this ICoreList<IKeyFrame> keyFrames, IKeyFrame item, out int index)
    {
        index = keyFrames.IndexAtOrCount(item.KeyTime.Value);
        keyFrames.Insert(index, item);
    }

    // The keyframe at keyTime, where a key time within a tick of a frame, as a template's can be, is at that frame.
    internal static IKeyFrame? FindKeyFrameOnFrame(this IEnumerable<IKeyFrame> keyFrames, MediaTime keyTime, Rational rate)
    {
        MediaTime at = MediaTimeJsonConverter.SnapToFrame(keyTime, rate);
        return keyFrames.FirstOrDefault(k => MediaTimeJsonConverter.SnapToFrame(k.KeyTime.Value, rate) == at);
    }

    public static (IKeyFrame? Previous, IKeyFrame? Next) GetPreviousAndNextKeyFrame(
        this ICoreList<IKeyFrame> keyFrames, IKeyFrame keyframe)
    {
        int index = keyFrames.IndexOf(keyframe);
        IKeyFrame? prev = null;
        IKeyFrame? next = null;

        if (index >= 0)
        {
            int prevIndex = index - 1;
            int nextIndex = index + 1;
            if (0 <= prevIndex && prevIndex < keyFrames.Count)
            {
                prev = keyFrames[prevIndex];
            }
            if (0 <= nextIndex && nextIndex < keyFrames.Count)
            {
                next = keyFrames[nextIndex];
            }
        }

        return (prev, next);
    }

    public static (IKeyFrame? Previous, IKeyFrame? Next) GetPreviousAndNextKeyFrame(
        this ICoreList<IKeyFrame> keyFrames, MediaTime timeSpan)
    {
        int index = keyFrames.IndexAtOrCount(timeSpan);
        IKeyFrame? prev = index > 0 ? keyFrames[index - 1] : null;
        IKeyFrame? next = index < keyFrames.Count ? keyFrames[index] : null;
        return (prev, next);
    }

    public static int IndexAt(this ICoreList<IKeyFrame> keyFrames, MediaTime timeSpan)
    {
        // Past the last keyframe this is the last index, and -1 on an empty list.
        return Math.Min(keyFrames.IndexAtOrCount(timeSpan), keyFrames.Count - 1);
    }

    public static int IndexAtOrCount(this ICoreList<IKeyFrame> keyFrames, MediaTime timeSpan)
    {
        int lo = 0;
        int hi = keyFrames.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (timeSpan <= keyFrames[mid].KeyTime.Value)
            {
                hi = mid;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return lo;
    }
}
