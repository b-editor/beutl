using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Extensibility;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Rendering;

public class ExportJobTests
{
    private string _directory = null!;
    private string _destination = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("beutl-export-job-").FullName;
        _destination = Path.Combine(_directory, "out.mp4");
        File.WriteAllText(_destination, "previous");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [Test]
    public async Task Runs_the_steps_in_order_and_publishes_after_encoding()
    {
        var steps = new List<string>();
        var encoder = new DelegateEncoder(".mp4", (controller, frames, _, _) =>
        {
            steps.Add("encode");
            Assert.That(controller.OutputFile, Is.Not.EqualTo(_destination));
            Assert.That(frames.FrameCount, Is.EqualTo(6));
            File.WriteAllText(controller.OutputFile, "new");
            return Task.CompletedTask;
        });
        var job = new ExportJob(CreateScene(), TestFonts.Manager, new DecoderRegistry(new()))
        {
            FrameRate = new Rational(30, 1),
            SampleRate = 44100,
            PrepareAsync = (controller, _) =>
            {
                steps.Add("prepare");
                return ValueTask.CompletedTask;
            },
            ObserveProgress = (providers, _) =>
            {
                steps.Add("observe");
                Assert.That(providers.FrameProvider.FrameCount, Is.EqualTo(6));
                return new Disposed(() => steps.Add("stop observing"));
            },
            AfterEncode = (_, stagedPath) =>
            {
                steps.Add("after encode");
                Assert.That(File.ReadAllText(stagedPath), Is.EqualTo("new"));
                Assert.That(File.ReadAllText(_destination), Is.EqualTo("previous"));
            },
        };

        ExportJobResult result = await job.RunAsync(encoder, _destination, CancellationToken.None);

        Assert.That(steps, Is.EqualTo(new[] { "prepare", "observe", "encode", "stop observing", "after encode" }));
        Assert.That(File.ReadAllText(_destination), Is.EqualTo("new"));
        Assert.That(result.PublishedFiles, Is.EqualTo(new[] { _destination }));
        Assert.That(result.Controller, Is.SameAs(encoder.Controller));
        Assert.That(result.VideoEnabled, Is.True);
        Assert.That(result.FrameCount, Is.EqualTo(6));
        Assert.That(Directory.GetDirectories(_directory), Is.Empty);
    }

    [Test]
    public async Task An_audio_only_format_renders_no_frames()
    {
        var encoder = new DelegateEncoder(".mp4", (controller, frames, samples, _) =>
        {
            Assert.That(frames.FrameCount, Is.Zero);
            Assert.That(samples.SampleCount, Is.GreaterThan(0));
            File.WriteAllText(controller.OutputFile, "audio");
            return Task.CompletedTask;
        }, videoEnabled: false);

        ExportJobResult result = await CreateJob().RunAsync(encoder, _destination, CancellationToken.None);

        Assert.That(result.VideoEnabled, Is.False);
        Assert.That(result.AudioEnabled, Is.True);
        Assert.That(result.FrameCount, Is.Zero);
        Assert.That(File.ReadAllText(_destination), Is.EqualTo("audio"));
    }

    // Issue #6802.
    [Test]
    public async Task The_package_of_the_encoder_is_removed_only_after_the_export()
    {
        var provider = new ExtensionProvider(new ExtensionConfig());
        Task? removal = null;
        bool isRemoved = true;
        DelegateEncoder encoder = null!;
        encoder = new DelegateEncoder(".mp4", async (controller, _, _, _) =>
        {
            removal = provider.RemoveExtensions(1).DrainAsync().AsTask();
            await Task.Yield();
            isRemoved = removal.IsCompleted;
            File.WriteAllText(controller.OutputFile, "new");
        });
        provider.AddExtensions(1, [encoder]);

        await CreateJob().RunAsync(encoder, _destination, CancellationToken.None);

        Assert.That(isRemoved, Is.False);
        await removal!.WaitAsync(TestLimits.Hang);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await CreateJob().RunAsync(encoder, _destination, CancellationToken.None));
    }

    [Test]
    public async Task A_failed_preparation_leaves_the_destination_and_no_staging()
    {
        bool encoded = false;
        var encoder = new DelegateEncoder(".mp4", (_, _, _, _) =>
        {
            encoded = true;
            return Task.CompletedTask;
        });
        ExportJob job = new(CreateScene(), TestFonts.Manager, new DecoderRegistry(new()))
        {
            FrameRate = new Rational(30, 1),
            SampleRate = 44100,
            PrepareAsync = (_, _) => throw new InvalidOperationException("missing source"),
        };

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await job.RunAsync(encoder, _destination, CancellationToken.None));

        Assert.That(encoded, Is.False);
        Assert.That(File.ReadAllText(_destination), Is.EqualTo("previous"));
        Assert.That(Directory.GetDirectories(_directory), Is.Empty);
    }

    [TestCase("Letterbox", 64, 36)]
    [TestCase("Crop", 20, 36)]
    [TestCase("BlurredBackground", 36, 64)]
    public async Task The_encoder_gets_frames_of_the_size_that_the_fit_makes(string fit, int width, int height)
    {
        PixelSize sourceSize = default;
        PixelSize frameSize = default;
        var encoder = new DelegateEncoder(".mp4", async (controller, frames, _, _) =>
        {
            sourceSize = controller.VideoSettings.SourceSize.Value;
            using Bitmap? frame = await frames.ReadNextFrame();
            frameSize = new PixelSize(frame!.Width, frame.Height);
            File.WriteAllText(controller.OutputFile, "new");
        });
        var job = new ExportJob(new Scene(64, 36, "export") { Duration = { Value = MediaTime.FromSeconds(0.2) } },
            TestFonts.Manager, new DecoderRegistry(new()))
        {
            FrameRate = new Rational(30, 1),
            SampleRate = 44100,
            FrameFit = Enum.Parse<FrameFitMode>(fit),
            PrepareAsync = (controller, _) =>
            {
                controller.VideoSettings.SourceSize.Value = new PixelSize(64, 36);
                controller.VideoSettings.DestinationSize.Value = new PixelSize(36, 64);
                return ValueTask.CompletedTask;
            },
        };

        await job.RunAsync(encoder, _destination, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(frameSize, Is.EqualTo(new PixelSize(width, height)));
            Assert.That(sourceSize, Is.EqualTo(new PixelSize(width, height)));
        });
    }

    private static ExportJob CreateJob()
        => new(CreateScene(), TestFonts.Manager, new DecoderRegistry(new()))
        {
            FrameRate = new Rational(30, 1),
            SampleRate = 44100,
        };

    private static Scene CreateScene() => new(64, 64, "export") { Duration = { Value = MediaTime.FromSeconds(0.2) } };

    private sealed class Disposed(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }
}
