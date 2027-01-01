using Beutl.Graphics;
using Beutl.Media;

namespace Beutl.Engine;

/// <summary>
/// A clip that remembers what it was cut from. Only a cut of a clip that a time controller of another one plays sets it, and the
/// controller plays each piece as the uncut clip at that time.
/// </summary>
internal interface ICutClip
{
    TimeRange Range { get; }

    /// <summary>How far cuts moved the start of the clip.</summary>
    MediaTime UncutOffset { get; }

    /// <summary>How long the clip was before it was cut, or zero.</summary>
    MediaTime UncutLength { get; }

    /// <summary>The clip that holds target, where it was cut and another one holds controller.</summary>
    static ICutClip? Find(DrawableTimeController controller, Drawable target)
        => Find(target) is { } clip && !ReferenceEquals(clip, FlowNode.GetClipOwner(controller)) ? clip : null;

    /// <summary>Whether the uncut clip that obj is a piece of was there at time.</summary>
    static bool WasThere(EngineObject obj, MediaTime time)
        => Find(obj) is { } clip && new TimeRange(clip.Range.Start - clip.UncutOffset, clip.UncutLength).Contains(time);

    /// <summary>The clip that obj is a piece of. An object with a time range of its own did not move with the cut.</summary>
    static ICutClip? Find(EngineObject obj)
    {
        // What is directly in a clip has its range.
        for (; obj.FindHierarchicalParent<EngineObject>() is { } parent; obj = parent)
        {
            if (obj.IsTimeAnchor.Value) return null;
        }

        return obj.HierarchicalParent is ICutClip clip && clip.UncutLength > MediaTime.Zero ? clip : null;
    }
}
