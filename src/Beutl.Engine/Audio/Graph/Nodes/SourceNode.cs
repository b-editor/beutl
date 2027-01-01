using System;
using Beutl.Graphics.Rendering;
using Beutl.Media.Source;

namespace Beutl.Audio.Graph.Nodes;

public sealed class SourceNode : AudioNode
{
    public (SoundSource.Resource Resource, int Version)? Source { get; set; }

    public AudioChannelLayout ClipLayout { get; set; } = AudioChannelLayout.Stereo;

    public AudioChannelMap ChannelMap { get; set; } = AudioChannelMap.Auto;

    protected override AudioBuffer CreateSilentFlush(AudioProcessContext context)
        => new(context.SampleRate, ClipLayout.ChannelCount, context.GetSampleCount());

    internal override double? GetFiniteSourceEndSample(int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        if (Source is not { } source || source.Resource.SampleRate <= 0)
            return 0;

        double seconds = source.Resource.MediaReader?.AudioInfo.Duration.ToDouble()
            ?? source.Resource.Duration.ToSeconds();
        return double.IsFinite(seconds) && seconds >= 0 ? seconds * sampleRate : null;
    }

    public override AudioBuffer Process(AudioProcessContext context)
    {
        if (Source == null)
            throw new InvalidOperationException("Source is not set.");

        var resource = Source.Value.Resource;
        var sampleCount = context.GetSampleCount();
        var buffer = new AudioBuffer(context.SampleRate, ClipLayout.ChannelCount, sampleCount);

        // An unloaded or failed-to-open source has SampleRate == 0 and is unreadable — return silence
        // (this also avoids ToSamples throwing on the non-positive rate below).
        if (resource.SampleRate <= 0)
        {
            AudioReadScope.ReportFailure();
            return buffer;
        }

        long start = context.TimeRange.Start.ToSamples(resource.SampleRate, MidpointRounding.ToZero);
        long length = context.TimeRange.Duration.ToSamples(resource.SampleRate, MidpointRounding.ToPositiveInfinity);

        // Before its beginning a source is silent, and the rest of the block is read.
        int silent = (int)Math.Clamp(-start, 0, sampleCount);
        if (silent > 0)
        {
            AudioReadScope.ReportFailure();
            start += silent;
            length -= silent;
            if (length <= 0)
                return buffer;
        }

        // Resource.Read takes int sample offsets, so an out-of-int-range start/length is unreadable —
        // return silence rather than wrapping the cast to a negative offset.
        if (start < 0 || length < 0 || start > int.MaxValue || length > int.MaxValue)
        {
            AudioReadScope.ReportFailure();
            return buffer;
        }

        try
        {
            if (resource.Read((int)start, (int)length, out AudioBuffer? audio))
            {
                using (audio)
                {
                    AudioChannelLayout layout = AudioChannelLayout.ForChannelCount(
                        resource.ChannelLayout, audio.ChannelCount);
                    var map = ChannelMap.Resolve(resource.ChannelLayout).Resolve(layout);
                    int copyLength = Math.Min(audio.SampleCount, buffer.SampleCount - silent);
                    if (map.Format != AudioChannelFormat.Auto)
                    {
                        for (int channel = 0; channel < buffer.ChannelCount; channel++)
                        {
                            int source = map.Sources[channel];
                            if (source >= 0)
                                audio.GetChannelData(source)[..copyLength].CopyTo(buffer.GetChannelData(channel)[silent..]);
                        }
                    }
                    else
                    {
                        AudioChannelMatrix.Create(layout, ClipLayout).ApplyFrames(audio, buffer, copyLength, silent);
                    }
                }
            }
            else
            {
                AudioReadScope.ReportFailure();
            }

            return buffer;
        }
        catch
        {
            // Dispose the buffer the caller never received rather than leak it.
            buffer.Dispose();
            throw;
        }
    }
}
