using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>
/// One-shot apply of the Scene-level metadata from the Scene Settings tab
/// (frame size, start, duration, rates, channel layout and master volume). Key behavior: change detection
/// (skip commit when nothing differs) and atomicity (writes collapse into one entry).
/// </summary>
public interface ISceneSettingsService
{
    /// <summary>Applies <paramref name="settings"/> to <paramref name="scene"/>. Returns true and
    /// commits one <c>ChangeSceneSettings</c> when at least one value differs;
    /// otherwise false and no commit.</summary>
    bool Apply(Scene scene, SceneSettings settings);
}

/// <summary>The scene-level values that <see cref="ISceneSettingsService"/> applies.</summary>
public sealed record SceneSettings(
    PixelSize FrameSize,
    MediaTime Start,
    MediaTime Duration,
    Rational FrameRate,
    int SampleRate,
    SpeakerLayout ChannelLayout,
    float MasterVolume
)
{
    /// <summary>The values <paramref name="scene"/> has now, to change some of them with a <c>with</c> expression.</summary>
    public static SceneSettings From(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        return new SceneSettings(
            scene.FrameSize.Value,
            scene.Start.Value,
            scene.Duration.Value,
            scene.FrameRate.Value,
            scene.SampleRate.Value,
            scene.ChannelLayout.Value,
            scene.MasterVolume.Value
        );
    }
}
