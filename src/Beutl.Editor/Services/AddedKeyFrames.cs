using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Services;

// The keyframes one edit has added at the playhead, from its first value to its end. An edit that ends with the value the
// animation made there before takes them out again, so that it leaves nothing behind.
internal sealed class AddedKeyFrames
{
    private readonly List<Entry> _entries = [];

    // Whether each of them has the value the animation made there before.
    public bool AreUnchanged => _entries.TrueForAll(entry => entry.IsUnchanged);

    public IKeyFrame? Add(
        IKeyFrameAnimation animation,
        MediaTime time,
        ILogger logger,
        Scene? scene,
        EngineObject? fallbackOwner = null
    )
    {
        MediaTime keyTime = AnimationOperations.ConvertKeyTime(animation, time, scene, fallbackOwner);
        IKeyFrame? next = animation.GetPreviousAndNextKeyFrame(keyTime).Next;
        Easing? easing = next?.Easing.Value;
        if (AnimationOperations.InsertKeyFrame(animation, null, time, logger, fallbackOwner, scene) is not { } keyFrame)
            return null;

        _entries.Add(new Entry(animation, keyFrame, keyFrame.Value, next, easing, next?.Easing.Value));
        return keyFrame;
    }

    // Takes out those that are unchanged and gives the keyframe after each the easing it had, which adding one splits.
    public void RemoveUnchanged()
    {
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            Entry entry = _entries[i];
            if (!entry.IsUnchanged || !entry.Animation.KeyFrames.Contains(entry.KeyFrame))
                continue;

            if (entry.Next is { } next && ReferenceEquals(next.Easing.Value, entry.SplitEasing))
                next.Easing.Value = entry.Easing!;
            entry.Animation.KeyFrames.Remove(entry.KeyFrame);
            _entries.RemoveAt(i);
        }
    }

    public void Clear() => _entries.Clear();

    // Value is what the animation made at the keyframe before, and Easing what the keyframe after it had.
    private sealed record Entry(
        IKeyFrameAnimation Animation,
        IKeyFrame KeyFrame,
        object? Value,
        IKeyFrame? Next,
        Easing? Easing,
        Easing? SplitEasing
    )
    {
        public bool IsUnchanged => Equals(KeyFrame.Value, Value);
    }
}
