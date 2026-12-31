namespace Beutl.Audio.Graph;

// What NoiseReductionNode puts its input through: a stream addressed by absolute sample positions, read ahead of its output.
internal interface INoiseReducer : IReadAheadInput
{
    int ChannelCount { get; }

    int HopSize { get; }

    // The position of the next sample that Read gives.
    long OutputPosition { get; }

    // How far the input has to reach for the output up to outputEnd.
    long GetRequiredInputEnd(long outputEnd);

    // Starts a new stream. Its input begins at origin, a multiple of the hop, and its output at outputStart.
    void Reset(long origin, long outputStart);

    // settingsAt gets positions on the way.
    void Read(AudioBuffer output, Func<long, NoiseReductionSettings> settingsAt);
}
