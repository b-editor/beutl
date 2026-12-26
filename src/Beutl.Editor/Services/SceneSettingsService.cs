using Beutl.Language;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal sealed class SceneSettingsService : ISceneSettingsService
{
    private readonly HistoryManager _historyManager;

    public SceneSettingsService(HistoryManager historyManager)
    {
        _historyManager = historyManager ?? throw new ArgumentNullException(nameof(historyManager));
    }

    public bool Apply(Scene scene, SceneSettings settings)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(settings);

        if (
            scene.FrameSize.Value == settings.FrameSize
            && scene.Start.Value == settings.Start
            && scene.Duration.Value == settings.Duration
            && scene.FrameRate.Value == settings.FrameRate
            && scene.SampleRate.Value == settings.SampleRate
            && scene.ChannelLayout.Value == settings.ChannelLayout
            && scene.MasterVolume.Value == settings.MasterVolume
        )
        {
            return false;
        }

        // These writes batch into one transaction, collapsing to a single history entry on Commit.
        scene.FrameSize.Value = settings.FrameSize;
        scene.Start.Value = settings.Start;
        scene.Duration.Value = settings.Duration;
        scene.FrameRate.Value = settings.FrameRate;
        scene.SampleRate.Value = settings.SampleRate;
        scene.ChannelLayout.Value = settings.ChannelLayout;
        scene.MasterVolume.Value = settings.MasterVolume;
        _historyManager.Commit(CommandNames.ChangeSceneSettings);
        return true;
    }
}
