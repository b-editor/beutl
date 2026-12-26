namespace Beutl.Audio.Graph.Nodes;

/// <summary>Changes playback speed while preserving the input pitch.</summary>
public sealed partial class TimeStretchNode : SpeedMappedNode
{
    private readonly SpeedMappedProcessing<TimeStretchProcessor> _processing;

    public TimeStretchNode()
        : base(
            new AudioSpeedMapping(
                Effects.TimeStretchParameters.Normalize,
                Effects.TimeStretchParameters.MinSpeed / 100d
            )
        )
    {
        _processing = new(
            this,
            Mapping,
            (sampleRate, channelCount) => new TimeStretchProcessor(sampleRate, channelCount, this),
            roundSampleClock: true
        );
    }

    private protected override AudioBuffer ProcessMapped(AudioProcessContext context, bool draining) =>
        _processing.Process(context, ChannelCount, draining);

    private protected override void ReleaseProcessing() => _processing.Release();
}
