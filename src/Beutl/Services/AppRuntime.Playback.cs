using Avalonia.Threading;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// One window plays at a time (#5300): the previews of all windows share one render thread, and each player opens an audio
// output of its own. An export, and a preview that renders without playing, is no playback.
internal sealed partial class AppRuntime
{
    // Called whenever a player has started, however it was started. Those that play in other windows pause, as with their own
    // pause button, and the one that has started does not wait for them. Of two that start at once the later one goes on, as
    // it finds the earlier one playing. Used on the UI thread.
    public void PauseOtherWindows(EditViewModel started)
    {
        Dispatcher.UIThread.VerifyAccess();
        _ = AppServices.GetService<ISoundFilePlayer>()?.StopAsync();
        AppServices.GetService<VideoFilePreviews>()?.PauseAll();
        if (_windows.Count < 2 && _windows.TrueForAll(static window => window.EditorService.DetachedScenes.Count == 0))
            return;

        foreach (EditViewModel editor in FindPlaying())
        {
            if (!AreInOneWindow(editor, started))
                _ = PauseAsync(editor);
        }
    }

    // For a sound of the file tab, which is heard without them.
    public void PauseScenes()
    {
        Dispatcher.UIThread.VerifyAccess();
        AppServices.GetService<VideoFilePreviews>()?.PauseAll();
        foreach (EditViewModel editor in FindPlaying())
            _ = PauseAsync(editor);
    }

    public void PauseForVideoFile()
    {
        _ = AppServices.GetService<ISoundFilePlayer>()?.StopAsync();
        PauseScenes();
    }

    // Not by IsPlaying, which is false for a moment between two rounds of a loop. One that renders is about to play.
    private EditViewModel[] FindPlaying()
        => [.. _windows.SelectMany(static window => window.EditorService.AllTabItems)
            .Select(static tab => tab.Context.Value)
            .OfType<EditViewModel>()
            .Where(static editor => !editor.IsDisposingOrDisposed && (editor.Player.IsPlaybackActive || editor.Player.IsRendering))];

    // Every editor of a main window is in that window, also one whose scene it does not show now, except for those of scenes in
    // windows of their own.
    private static bool AreInOneWindow(EditViewModel first, EditViewModel second)
        => ReferenceEquals(first.EditorService, second.EditorService)
           && ReferenceEquals(first.EditorService.FindDetached(first), second.EditorService.FindDetached(second));

    private async Task PauseAsync(EditViewModel editor)
    {
        try
        {
            await editor.Player.Pause();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to pause the playback of another window. ({SceneId})", editor.SceneId);
        }
    }
}
