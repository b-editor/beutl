using Beutl.Audio.VoiceIsolation;

namespace Beutl.UnitTests.Engine.Audio;

// Stands in for the model: the voice is a quarter of the input, as late as the real one is.
internal sealed class TestVoiceIsolation : IVoiceIsolationProvider
{
    public const float Voice = 0.25f;

    public bool IsAvailable { get; set; } = true;

    public bool IsInstalled { get; set; } = true;

    public bool CanLoad { get; set; } = true;

    public bool IsReady => IsInstalled;

    public List<Isolator> Isolators { get; } = [];

    public int Asked { get; private set; }

    public IVoiceIsolator? TryCreate()
    {
        Asked++;
        if (!IsInstalled || !CanLoad)
            return null;
        var isolator = new Isolator();
        Isolators.Add(isolator);
        return isolator;
    }

    public int Prepared { get; private set; }

    public Task PrepareAsync(IProgress<VoiceIsolationProgress>? progress, CancellationToken cancellationToken)
    {
        Prepared++;
        IsInstalled = true;
        return CanLoad ? Task.CompletedTask : Task.FromException(new VoiceIsolationException("The model could not be loaded."));
    }

    internal sealed class Isolator : IVoiceIsolator
    {
        private readonly Queue<float> _late = [];

        public Isolator() => Reset();

        public int BlockSize => 480;

        public int Delay => 2400;

        public int Blocks { get; private set; }

        public int Copies { get; private set; }

        public bool IsDisposed { get; private set; }

        public void Process(ReadOnlySpan<float> input, Span<float> output)
        {
            Blocks++;
            for (int i = 0; i < input.Length; i++)
            {
                _late.Enqueue(input[i] * Voice);
                output[i] = _late.Dequeue();
            }
        }

        public void CopyFrom(IVoiceIsolator other)
        {
            Copies++;
            _late.Clear();
            foreach (float sample in ((Isolator)other)._late)
                _late.Enqueue(sample);
        }

        public void Reset()
        {
            _late.Clear();
            for (int i = 0; i < Delay; i++)
                _late.Enqueue(0);
        }

        public void Dispose() => IsDisposed = true;
    }
}
