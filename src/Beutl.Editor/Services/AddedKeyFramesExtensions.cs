using Beutl.Animation;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Services;

internal static class AddedKeyFramesExtensions
{
    // The keyframe that an edit made with the playhead at time adds to animation, which added then holds; null when there is
    // one on that frame already.
    public static IKeyFrame? Add(
        this AddedKeyFrames added, IKeyFrameAnimation animation, MediaTime time, ILogger logger, Scene? scene,
        EngineObject? fallbackOwner = null)
        => added.Add(
            animation, AnimationOperations.ConvertKeyTime(animation, time, scene, fallbackOwner),
            () => AnimationOperations.InsertKeyFrame(animation, null, time, logger, fallbackOwner, scene, forEdit: true));
}
