using Avalonia.Media.Imaging;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Microsoft.Extensions.Logging;
using Bitmap = Avalonia.Media.Imaging.Bitmap;

namespace Beutl.Editor.Components.FileBrowserTab.Services;

// Reads the pictures of a video at the places that the pointer goes over. Only the last place counts, as reading one can take longer
// than the pointer does to get to the next.
internal sealed class VideoScrubber : IAsyncDisposable
{
    // As many places as a tile has points across.
    private const int Places = 120;

    // A pointer that is on its way to somewhere else opens no file.
    private static readonly TimeSpan s_rest = TimeSpan.FromMilliseconds(80);

    private readonly ILogger _logger = Log.CreateLogger<VideoScrubber>();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly SemaphoreSlim _sought = new(0);
    private readonly DecoderRegistry _decoders;
    private readonly string _path;
    private readonly int _size;
    private readonly Action<Bitmap> _show;
    private readonly Dictionary<int, Bitmap> _read = [];
    private readonly Task _reading;
    private int _place = -1;

    // show is called on another thread, with pictures that fit in a square of size pixels.
    public VideoScrubber(DecoderRegistry decoders, string path, int size, Action<Bitmap> show, TimeSpan? rest = null)
    {
        _decoders = decoders;
        _path = path;
        _size = size;
        _show = show;
        _reading = Task.Run(() => ReadAsync(rest ?? s_rest));
    }

    // From 0 to 1.
    public void Seek(double position)
    {
        int place = (int)Math.Round(Math.Clamp(position, 0, 1) * Places);
        if (Interlocked.Exchange(ref _place, place) != place)
            _sought.Release();
    }

    private async Task ReadAsync(TimeSpan rest)
    {
        CancellationToken token = _cancellation.Token;
        try
        {
            await Task.Delay(rest, token).ConfigureAwait(false);
            // As on the timeline: a proxy is quicker, where there is one.
            using MediaReader? reader = _decoders.OpenMediaFile(
                _path, new MediaOptions(MediaMode.Video) { IsBackground = true, PreferProxy = true, VideoThumbnailHeight = _size });
            if (reader is not { HasVideo: true }) return;

            VideoStreamInfo video = reader.VideoInfo;
            double length = video.Duration.ToDouble();
            double last = Math.Max(0, Math.Floor(length * video.FrameRate.ToDouble()) - 1);
            // Of a long video a picture nearby does, which comes much sooner.
            bool allowsKeyframe = length / Places >= 2;
            for (int shown = -1; ;)
            {
                await _sought.WaitAsync(token).ConfigureAwait(false);
                int place = Volatile.Read(ref _place);
                if (place == shown) continue;

                if (!_read.TryGetValue(place, out Bitmap? picture))
                {
                    if (!reader.ReadVideoThumbnail((int)Math.Round(last * place / Places), allowsKeyframe, out Ref<Media.Bitmap>? frame))
                        continue;

                    using (frame)
                        picture = FileThumbnailService.ToThumbnail(frame.Value.SKBitmap, _size, token);
                    if (picture is null) continue;

                    _read[place] = picture;
                }

                shown = place;
                _show(picture);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            // The first picture of the video stays.
            _logger.LogDebug(ex, "Failed to read the pictures of {Path}", _path);
        }
    }

    // Nothing may show its pictures any more.
    public async ValueTask DisposeAsync()
    {
        await _cancellation.CancelAsync().ConfigureAwait(false);
        await _reading.ConfigureAwait(false);
        foreach (Bitmap picture in _read.Values) picture.Dispose();
        _cancellation.Dispose();
        _sought.Dispose();
    }
}
