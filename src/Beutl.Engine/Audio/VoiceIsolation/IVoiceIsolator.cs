namespace Beutl.Audio.VoiceIsolation;

// Keeps the voices of one channel at 48 kHz and takes the rest away, block after block.
internal interface IVoiceIsolator : IDisposable
{
    const int SampleRate = 48000;

    // How many samples Process takes and gives.
    int BlockSize { get; }

    // How many samples later than its input the voice comes out.
    int Delay { get; }

    void Process(ReadOnlySpan<float> input, Span<float> output);

    // Goes on from what the other one, made by the same provider, has heard.
    void CopyFrom(IVoiceIsolator other);

    // Forgets what it has heard.
    void Reset();
}
