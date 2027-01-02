using Beutl.PreviewStreaming;
using Beutl.ViewModels;

namespace Beutl.Services;

// The previews of video files in all windows, of which one plays at a time, and none while a scene or a sound of the file tab does.
// Used on the UI thread.
internal sealed class VideoFilePreviews(Func<PreviewSoundDevice?>? openSound = null)
{
    private readonly List<VideoFilePreviewTabViewModel> _open = [];
    private Task _closing = Task.CompletedTask;

    public Func<PreviewSoundDevice?> OpenSound { get; set; } = openSound ?? PreviewSoundDevice.Open;

    public Action? PauseOthers { get; set; }

    public void Add(VideoFilePreviewTabViewModel preview) => _open.Add(preview);

    public void Remove(VideoFilePreviewTabViewModel preview, Task closing)
    {
        _open.Remove(preview);
        _closing = Task.WhenAll(_closing, closing);
    }

    public void Started(VideoFilePreviewTabViewModel preview)
    {
        PauseOthers?.Invoke();
        PauseAll(preview);
    }

    public void PauseAll(VideoFilePreviewTabViewModel? except = null)
    {
        foreach (VideoFilePreviewTabViewModel preview in _open)
        {
            if (!ReferenceEquals(preview, except)) preview.Pause();
        }
    }

    public Task CloseAsync(Func<string, bool> isMeant)
    {
        foreach (VideoFilePreviewTabViewModel preview in _open.Where(preview => isMeant(preview.FilePath)).ToArray())
            preview.Close();
        // The others may have shown one of them before.
        return Task.WhenAll([_closing, .. _open.Select(preview => preview.WhenReleasedAsync(isMeant))]);
    }
}
