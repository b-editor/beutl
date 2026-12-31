using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Audio.Graph;
using Beutl.Composition;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Engine;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.PreviewStreaming;
using Beutl.ViewModels;

namespace Beutl.Services;

// Plays a file with its own sample rate, in stereo and as loud as an element that nothing was changed on.
internal sealed class SoundFilePlayer(DecoderRegistry decoders, Action? pauseScenes = null, Func<PreviewSoundDevice>? open = null) : ISoundFilePlayer
{
    private Playback? _last;

    public ISoundFilePlayback Play(string path)
    {
        pauseScenes?.Invoke();
        _ = StopAsync();
        return _last = new Playback(decoders, open ?? PreviewSoundDevice.Open, path);
    }

    public Task StopAsync(Func<string, bool>? isMeant = null)
        => _last is { } last && isMeant?.Invoke(last.Path) != false ? last.DisposeAsync().AsTask() : Task.CompletedTask;

    private sealed class Playback : ISoundFilePlayback
    {
        private static readonly MediaTime s_buffer = MediaTime.FromSeconds(1);
        // So soon after the button is pressed the sound stops.
        private static readonly TimeSpan s_interval = TimeSpan.FromMilliseconds(20);
        // The device can be behind the clock.
        private static readonly MediaTime s_tail = MediaTime.FromSeconds(0.1);

        private readonly CancellationTokenSource _cancellation = new();
        private readonly AudioPlaybackClock _clock = new();
        private MediaTime _duration;

        public Playback(DecoderRegistry decoders, Func<PreviewSoundDevice> open, string path)
        {
            Path = path;
            Completion = Task.Run(() => PlayAsync(decoders, open, path, _cancellation.Token));
        }

        public string Path { get; }

        public Task Completion { get; }

        public double Progress
            => _clock.GetTime() is { } time ? Math.Clamp(time.ToSeconds() / _duration.ToSeconds(), 0, 1) : 0;

        private async Task PlayAsync(DecoderRegistry decoders, Func<PreviewSoundDevice> open, string path, CancellationToken token)
        {
            using SoundSource.Resource file = SoundSource.Open(path).ToResource(new CompositionContext(MediaTime.Zero) { Decoders = decoders });
            if (file.SampleRate <= 0 || file.Duration <= MediaTime.Zero)
                throw new UnsupportedMediaException($"No sound could be read from '{path}'.", path);

            _duration = file.Duration;
            using var context = new AudioContext(file.SampleRate, AudioChannelLayout.Stereo);
            AudioNode output = CreateOutput(context, file);
            var sampler = new Animation.AnimationSampler();
            using PreviewSoundDevice device = open();
            await new AudioSinkRefillLoop
            {
                Sink = device.Sink,
                Clock = _clock,
                StartTime = MediaTime.Zero,
                SampleRate = file.SampleRate,
                BufferDuration = s_buffer,
                RefillInterval = s_interval,
                Compose = time => (Read(time), file.Duration),
                Publish = static (_, _) => { },
                // The last buffer goes on after the end of a short sound.
                IsPlaying = () => !token.IsCancellationRequested && !(_clock.GetTime() > file.Duration + s_tail),
            }.RunAsync(token).ConfigureAwait(false);
            _clock.Pause();

            AudioBuffer Read(MediaTime time)
            {
                // What comes after the end of the file is silent.
                var range = new TimeRange(time, s_buffer);
                AudioBuffer buffer = output.Process(new AudioProcessContext(range, file.SampleRate, sampler, range));
                Composer.ApplyMasterStage(buffer, 1, clampToFullScale: true);
                return buffer;
            }
        }

        private static AudioNode CreateOutput(AudioContext context, SoundSource.Resource file)
        {
            var source = context.CreateSourceNode(file);
            var panner = context.CreatePannerNode(
                Property.CreateValue(0f), Property.CreateValue(0f), Property.CreateValue(0f), Property.CreateValue(0f), source.ClipLayout);
            context.Connect(source, panner);
            return panner;
        }

        public async ValueTask DisposeAsync()
        {
            await _cancellation.CancelAsync().ConfigureAwait(false);
            await Completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
