using System.Runtime.InteropServices;
using Beutl.Audio;
using Beutl.Extensibility;
using Beutl.Media;
using Beutl.Media.Encoding;

namespace Beutl.HeadlessUITests.ComputerExports;

// Writes the pixels of every frame and all samples as they come, so that two exports can be compared, or as many small files as
// PartCount says. An export stands still before it writes anything until Release completes.
internal sealed class FrameEncoder : ControllableEncodingExtension
{
    private int _started;

    // How many exports have started to encode.
    public int Started => _started;

    public Task Release { get; set; } = Task.CompletedTask;

    public Exception? Failure { get; set; }

    public int PartCount { get; init; }

    // The names of the many files, from that of the one that was asked for, without its ending.
    public Func<string, int, string> PartName { get; init; } = static (name, i) => $"{name}_{i:0000}.parts";

    public override IEnumerable<string> SupportExtensions() => [".frames", ".samples", ".parts"];

    public override EncodingController CreateController(string file) => new Controller(file, this);

    private sealed class Controller(string file, FrameEncoder owner) : EncodingController(file)
    {
        public override bool IsVideoEnabled => Path.GetExtension(OutputFile) == ".frames";

        public override VideoEncoderSettings VideoSettings { get; } = new();

        public override AudioEncoderSettings AudioSettings { get; } = new();

        public override IReadOnlyList<string> OutputFiles => Path.GetExtension(OutputFile) != ".parts" ? base.OutputFiles
            : [.. Enumerable.Range(0, owner.PartCount).Select(i => Path.Combine(
                Path.GetDirectoryName(OutputFile)!, owner.PartName(Path.GetFileNameWithoutExtension(OutputFile), i)))];

        public override async ValueTask Encode(IFrameProvider frames, ISampleProvider samples, CancellationToken token)
        {
            Interlocked.Increment(ref owner._started);
            await owner.Release.WaitAsync(token);
            if (owner.Failure is { } failure) throw failure;

            if (Path.GetExtension(OutputFile) == ".parts")
            {
                foreach (string part in OutputFiles) File.WriteAllText(part, Path.GetFileName(part)[^10..]);
                return;
            }

            await using FileStream file = File.Create(OutputFile);
            for (long i = 0; i < frames.FrameCount; i++)
            {
                using Bitmap? frame = await frames.ReadNextFrame();
                file.Write(frame!.GetPixelSpan());
            }

            for (long left = samples.SampleCount; left > 0;)
            {
                using AudioBuffer? buffer = await samples.ReadNextSamples((int)Math.Min(left, 4096));
                if (buffer is null) break;
                for (int channel = 0; channel < buffer.ChannelCount; channel++)
                    file.Write(MemoryMarshal.AsBytes(buffer.GetChannelData(channel)));
                left -= buffer.SampleCount;
            }
        }
    }
}
