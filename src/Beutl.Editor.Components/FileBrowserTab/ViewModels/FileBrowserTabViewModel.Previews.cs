using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Services;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

// Listening to a sound and looking through a video before they are on the timeline.
public sealed partial class FileBrowserTabViewModel
{
    private readonly SerialDisposable _playerWatch = new();
    private (string Path, ISoundFilePlayback Playback)? _listening;
    private (FileSystemItemViewModel Item, VideoScrubber Scrubber)? _scrubbing;
    private Task _closing = Task.CompletedTask;
    private int _closed;

    // Another sound, or none, is heard.
    internal event Action? ListeningChanged;

    private void InitializePreviews()
    {
        // What is heard has its button on the page.
        Observable.Merge(
                RootPath.Skip(1).Select(_ => 0),
                Page.Skip(1).Select(_ => 0),
                ViewMode.Skip(1).Select(_ => 0))
            .Subscribe(_ => StopListening())
            .AddTo(_disposables);
        Groups.Skip(1).Select(_ => 0).Merge(SearchText.Skip(1).Select(_ => 0))
            .Subscribe(_ => StopListeningToUnlisted())
            .AddTo(_disposables);
        _playerWatch.AddTo(_disposables);
    }

    private void StopListeningToUnlisted()
    {
        // The tree is not listed in groups, but what is searched for in it is.
        bool showsTree = Page.Value == FileBrowserPage.Folder && ViewMode.Value == FileBrowserViewMode.Tree && !IsSearching;
        if (_listening is { Path: var path } && !showsTree
            && !Groups.Value.Any(group => group.Items.Any(item => item.FullPath == path)))
        {
            StopListening();
        }
    }

    internal bool CanListen(FileSystemItemViewModel item)
        => item.IsFile && item.Kind == FileKind.Audio && _editorContext.GetService<ISoundFilePlayer>() != null;

    // The playback of the file, or null while it is not heard.
    internal ISoundFilePlayback? GetPlayback(FileSystemItemViewModel item)
        => _listening is { } listening && listening.Path == item.FullPath ? listening.Playback : null;

    // Plays the sound from its start in place of the one that is heard, or stops it.
    internal void ToggleListening(FileSystemItemViewModel item)
    {
        bool isHeard = GetPlayback(item) != null;
        StopListening();
        if (isHeard || _disposed || _closed > 0 || !CanListen(item)) return;

        UsageTelemetry.Current?.Record("tool.command", "FileBrowser", "Listen");
        // The scene and the file do not play at the same time.
        if (_editorContext.GetService<IPreviewPlayer>() is { } player)
        {
            _ = player.Pause();
            _playerWatch.Disposable = player.IsPlaying.SkipWhile(playing => playing).Where(playing => playing)
                .ObserveOnUIDispatcher()
                .Subscribe(_ => StopListening());
        }

        ISoundFilePlayback playback = _editorContext.GetRequiredService<ISoundFilePlayer>().Play(item.FullPath);
        _listening = (item.FullPath, playback);
        ListeningChanged?.Invoke();
        _ = FollowPlaybackAsync(playback, item.FileName);
    }

    private async Task FollowPlaybackAsync(ISoundFilePlayback playback, string name)
    {
        try
        {
            await playback.Completion;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to play {Name}", name);
            // Of one that was left for another sound, nobody waits to hear.
            if (!_disposed && ReferenceEquals(_listening?.Playback, playback))
                _editorContext.GetRequiredService<INotificationService>().ShowError(name, MessageStrings.AudioPlaybackException);
        }

        if (ReferenceEquals(_listening?.Playback, playback))
            StopListening();
    }

    internal void StopListening()
    {
        if (_listening is not { Playback: var playback }) return;

        _listening = null;
        _playerWatch.Disposable = null;
        CloseLater(playback);
        ListeningChanged?.Invoke();
    }

    // Shows the picture of a video at a place in it, from 0 to 1.
    internal void Scrub(FileSystemItemViewModel item, double position)
    {
        if (!ReferenceEquals(_scrubbing?.Item, item))
        {
            StopScrubbing();
            if (_disposed || _closed > 0 || !item.IsFile || item.Kind != FileKind.Video) return;

            VideoScrubber? scrubber = null;
            scrubber = new VideoScrubber(_thumbnails.Decoders, item.FullPath, FileSystemItemViewModel.PictureSize, picture =>
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (scrubber != null && ReferenceEquals(_scrubbing?.Scrubber, scrubber))
                        item.ScrubbedPicture.Value = picture;
                }));
            _scrubbing = (item, scrubber);
        }

        _scrubbing?.Scrubber.Seek(position);
    }

    internal void StopScrubbing()
    {
        if (_scrubbing is not { } scrubbing) return;

        _scrubbing = null;
        scrubbing.Item.ScrubbedPicture.Value = null;
        CloseLater(scrubbing.Scrubber);
    }

    // Lets go of the files that are looked at or listened to, as Windows neither moves nor deletes paths while they are open, and opens
    // none until the returned handle is disposed, as the pointer is often still over the file.
    private async Task<IDisposable> CloseFilesAsync(IEnumerable<string> paths)
    {
        _closed++;
        StopListening();
        StopScrubbing();
        await _closing;
        if (OperatingSystem.IsWindows())
        {
            long start = Stopwatch.GetTimestamp();
            foreach (string path in paths)
                await WaitUntilClosedAsync(path, start);
        }

        return Disposable.Create(() => _closed--);
    }

    // A decoder in another process lets go of the file a little later, and its picture can still be read. What another app keeps open is
    // not waited for any longer than that takes.
    private static async Task WaitUntilClosedAsync(string path, long start)
    {
        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(1))
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return;
            }
            catch (Exception ex) when (ex is IOException and not FileNotFoundException and not DirectoryNotFoundException)
            {
                await Task.Delay(50);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }
        }
    }

    private void CloseLater(IAsyncDisposable file)
    {
        _closing = CloseAsync(_closing);

        async Task CloseAsync(Task others)
        {
            try
            {
                await file.DisposeAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to close a file");
            }

            await others;
        }
    }
}
