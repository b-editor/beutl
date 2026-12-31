using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Composition;
using Beutl.Media;
using Beutl.Media.Source;

namespace Beutl.Editor.Services.LibraryThumbnails;

// What the audio visualizers show in their thumbnails: a beat under tones that swell one after the other. It repeats with
// the thumbnail and is computed, so there is no file to ship or to decode.
internal sealed class SampleMusic : Sound
{
    private const int LoopSeconds = 2;
    private const int LoopSampleRate = 22050;
    private const int Tones = 14;

    private float[]? _loop;

    public SampleMusic()
    {
        IsTimeAnchor.Value = true;
        // A visualizer also shows what came just before.
        TimeRange.Value = new TimeRange(MediaTime.FromSeconds(-LoopSeconds * 4), MediaTime.FromSeconds(LoopSeconds * 8));
    }

    public override Sound.Resource ToResource(CompositionContext context)
    {
        var resource = new Resource();
        bool versionBumped = true;
        resource.Reconcile(this, context, ref versionBumped);
        return resource;
    }

    public override void Compose(AudioContext context, Sound.Resource resource)
        => context.MarkAsOutput(context.AddNode(new LoopNode(_loop ??= CreateLoop())));

    private static float[] CreateLoop()
    {
        var loop = new float[LoopSeconds * LoopSampleRate];
        var random = new Random(1);
        for (int i = 0; i < loop.Length; i++)
        {
            double time = i / (double)LoopSampleRate;
            double beat = time * 2 % 1;
            double kick = Math.Exp(-7 * beat);
            double value = 0.6 * kick * Math.Sin(Math.Tau * ((26 * beat) + (7 * (1 - kick))));
            value += 0.16 * Math.Exp(-14 * ((beat + 0.5) % 1)) * ((2 * random.NextDouble()) - 1);
            double frequency = 130;
            for (int tone = 0; tone < Tones; tone++)
            {
                // Every tone and every swell takes a whole number of turns within the loop.
                double swell = 0.5 + (0.5 * Math.Sin(Math.Tau * ((time * (1 + (tone % 3)) / LoopSeconds) + (tone * 0.37))));
                value += 0.3 / (1 + (0.28 * tone)) * swell * swell * Math.Sin(Math.Tau * Math.Round(frequency) * time);
                frequency *= 1.4;
            }

            loop[i] = (float)Math.Clamp(value, -1, 1);
        }

        return loop;
    }

    public new sealed class Resource : Sound.Resource
    {
        public override SoundSource.Resource? GetSoundSource() => null;
    }

    private sealed class LoopNode(float[] loop) : AudioNode
    {
        public override AudioBuffer Process(AudioProcessContext context)
        {
            var buffer = new AudioBuffer(context.SampleRate, 2, context.GetSampleCount());
            Span<float> left = buffer.GetChannelData(0);
            double start = context.TimeRange.Start.ToSeconds() * LoopSampleRate;
            double step = LoopSampleRate / (double)context.SampleRate;
            for (int i = 0; i < left.Length; i++)
            {
                double position = start + (i * step);
                double index = Math.Floor(position);
                float from = loop[Wrap((long)index)], to = loop[Wrap((long)index + 1)];
                left[i] = from + ((to - from) * (float)(position - index));
            }

            left.CopyTo(buffer.GetChannelData(1));
            return buffer;
        }

        private int Wrap(long index) => (int)(((index % loop.Length) + loop.Length) % loop.Length);
    }
}
