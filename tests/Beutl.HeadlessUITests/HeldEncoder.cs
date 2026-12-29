using Beutl.Audio;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensibility;
using Beutl.Media.Encoding;

namespace Beutl.HeadlessUITests;

// Holds an export half way until the test releases it. It writes no video, so the export needs no renderer.
internal sealed class HeldEncoder : ControllableEncodingExtension
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override IEnumerable<string> SupportExtensions() => [".held"];

    public override EncodingController CreateController(string file) => new Controller(file, this);

    private sealed class Controller(string file, HeldEncoder owner) : EncodingController(file)
    {
        public override bool IsVideoEnabled => false;

        public override VideoEncoderSettings VideoSettings { get; } = new();

        public override AudioEncoderSettings AudioSettings { get; } = new();

        public override async ValueTask Encode(IFrameProvider frames, ISampleProvider samples, CancellationToken token)
        {
            // A report that follows the start too closely is not published, but on a slow machine it may come later than
            // that. One read after the wait gives one report on any machine.
            await Task.Delay(OutputProgressTracker.PublishInterval * 2, token);
            using AudioBuffer? firstHalf = await samples.ReadNextSamples((int)(samples.SampleCount / 2));
            owner.Started.TrySetResult();
            await owner.Release.Task.WaitAsync(token);
            await File.WriteAllTextAsync(OutputFile, "encoded", token);
        }
    }
}
