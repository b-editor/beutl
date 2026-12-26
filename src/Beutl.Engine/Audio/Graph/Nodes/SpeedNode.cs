namespace Beutl.Audio.Graph.Nodes;

public sealed partial class SpeedNode : SpeedMappedNode
{
    private readonly SpeedMappedProcessing<SpeedProcessor> _processing;

    public SpeedNode()
        : base(new AudioSpeedMapping())
    {
        _processing = new(
            this,
            Mapping,
            (sampleRate, channelCount) => new SpeedProcessor(sampleRate, channelCount, this),
            roundSampleClock: false
        );
    }

    private protected override AudioBuffer ProcessMapped(AudioProcessContext context, bool draining) =>
        _processing.Process(context, ChannelCount, draining);

    private protected override void ReleaseProcessing() => _processing.Release();
}
