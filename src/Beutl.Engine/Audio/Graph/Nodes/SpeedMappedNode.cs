using Beutl.Engine;

namespace Beutl.Audio.Graph.Nodes;

// The frame SpeedNode and TimeStretchNode share: a derived node supplies the speed mapping and the processing that
// plays its input through it.
public abstract class SpeedMappedNode : AudioNode, IAudioTimeMappingNode
{
    private protected SpeedMappedNode(AudioSpeedMapping mapping)
    {
        Mapping = mapping;
    }

    public int ChannelCount { get; set; } = 2;

    public IProperty<float>? Speed
    {
        get => Mapping.Speed;
        set => Mapping.Speed = value;
    }

    private protected AudioSpeedMapping Mapping { get; }

    internal override double? GetFiniteSourceEndSample(int sampleRate)
        => Mapping.GetFiniteSourceEndSample(base.GetFiniteSourceEndSample(sampleRate), sampleRate);

    public override int GetTotalLatencySamples(int sampleRate)
        => Mapping.GetTotalLatencySamples(sampleRate, GetMaxInputLatency(sampleRate, drain: false));

    internal override bool HasFixedLatency(int sampleRate)
        => base.HasFixedLatency(sampleRate)
            && (!Mapping.ChangesOverTime || GetMaxInputLatency(sampleRate, drain: false) == 0);

    public override int GetDrainLatencySamples(int sampleRate)
        => Mapping.GetDrainLatencySamples(sampleRate, GetMaxInputLatency(sampleRate, drain: true));

    bool IAudioTimeMappingNode.RemapsTime => Mapping.RemapsTime;

    bool IAudioTimeMappingNode.TryGetDrainSpeedFactor(int sampleRate, out double speed)
        => Mapping.TryGetDrainSpeedFactor(sampleRate, out speed);

    void IAudioTimeMappingNode.SetPreviewStartDelta(MediaTime delta) => Mapping.PreviewStartDelta = delta;

    public override AudioBuffer Process(AudioProcessContext context)
        => RecordProcessedOutput(ProcessMapped(context, draining: false));

    public override AudioBuffer Flush(AudioProcessContext context)
        => RecordProcessedOutput(ProcessMapped(context, draining: true));

    private protected abstract AudioBuffer ProcessMapped(AudioProcessContext context, bool draining);

    private protected abstract void ReleaseProcessing();

    protected override void Dispose(bool disposing)
    {
        Mapping.Dispose();
        ReleaseProcessing();
        base.Dispose(disposing);
    }
}
