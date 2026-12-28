using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.Helpers;

// Changes the settings of a scene, from the property tab and from the command palette.
internal static class SceneSettingsEdits
{
    // Returns whether it changed something. What change leaves out keeps the scene's value as of the change, not as of the call.
    public static async Task<bool> ApplyAsync(
        IEditorContext editorContext, Scene scene, Func<SceneSettings, SceneSettings> change, CancellationToken cancellationToken)
    {
        SceneSettings current = SceneSettings.From(scene);
        SceneSettings changed = change(current);
        if (changed == current) return false;

        // Applying rebuilds the renderer, which must not happen mid-playback. Pause also returns a pause still draining the last
        // frame, which IsPlaying no longer shows. The volume alone is read with each buffer, so the playback goes on.
        if (changed with { MasterVolume = current.MasterVolume } != current && editorContext.GetService<IPreviewPlayer>() is { } player)
            await player.Pause();

        // Switching editors while pausing cancels the change; the scene left behind stays as it was.
        return !cancellationToken.IsCancellationRequested
            && editorContext.GetRequiredService<ISceneSettingsService>().Apply(scene, change(SceneSettings.From(scene)));
    }
}
