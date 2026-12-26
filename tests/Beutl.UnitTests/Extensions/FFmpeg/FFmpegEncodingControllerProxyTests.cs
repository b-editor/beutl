using System.Text.Json.Nodes;
using Beutl.Audio;
using Beutl.Extensibility;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.Media;
using Beutl.Serialization;

namespace Beutl.UnitTests.Extensions.FFmpeg;

[TestFixture]
public sealed class FFmpegEncodingControllerProxyTests
{
    [TestCase("out.wav", false)]
    [TestCase("out.WAV", false)]
    [TestCase("out.mp3", false)]
    [TestCase("out.mp4", true)]
    [TestCase("out.mov", true)]
    [TestCase("out.mkv", true)]
    public void IsVideoEnabled_FollowsTheContainer(string file, bool expected)
    {
        var controller = new FFmpegEncodingControllerProxy(file, new FFmpegEncodingSettings());

        Assert.That(controller.IsVideoEnabled, Is.EqualTo(expected));
    }

    [Test]
    public void CreateStartRequest_CarriesContainerOptionsStrictFlagAndPixelFormatName()
    {
        var controller = new FFmpegEncodingControllerProxy("out.mp4", new FFmpegEncodingSettings());
        controller.VideoSettings.ContainerOptions.Value.Add(new AdditionalOption("movflags", "+faststart"));
        controller.VideoSettings.ContainerOptions.Value.Add(new AdditionalOption("movflags", "+frag_keyframe"));
        controller.VideoSettings.ContainerOptions.Value.Add(new AdditionalOption(" ", "ignored"));
        controller.RejectUnknownOptions = true;
        controller.PixelFormatName = "yuv420p";
        using var provider = new Provider();

        EncodeStartRequest request = controller.CreateStartRequest(provider, provider);

        Assert.Multiple(() =>
        {
            Assert.That(
                request.ContainerOptions,
                Is.EquivalentTo(new Dictionary<string, string> { ["movflags"] = "+frag_keyframe" })
            );
            Assert.That(request.RejectUnknownOptions, Is.True);
            Assert.That(request.PixelFormatName, Is.EqualTo("yuv420p"));
        });
    }

    [Test]
    public void CreateStartRequest_KeepsTheLastValueOfADuplicateVideoOptionName()
    {
        var controller = new FFmpegEncodingControllerProxy("out.mp4", new FFmpegEncodingSettings());
        controller.VideoSettings.Options.Value.Clear();
        controller.VideoSettings.Options.Value.Add(new AdditionalOption("crf", "18"));
        controller.VideoSettings.Options.Value.Add(new AdditionalOption("crf", "23"));
        using var provider = new Provider();

        EncodeStartRequest request = controller.CreateStartRequest(provider, provider);

        Assert.That(request.VideoOptions["crf"], Is.EqualTo("23"));
    }

    [Test]
    public void ContainerOptions_SurviveASerializeDeserializeRoundTrip()
    {
        var settings = new FFmpegVideoEncoderSettings();
        settings.ContainerOptions.Value.Add(new AdditionalOption("movflags", "+faststart"));
        JsonObject json = CoreSerializer.SerializeToJsonObject(settings);

        var restored = new FFmpegVideoEncoderSettings();
        CoreSerializer.PopulateFromJsonObject(restored, json);

        Assert.Multiple(() =>
        {
            Assert.That(
                restored.ContainerOptions.Value.Select(option => (option.Name.Value, option.Value.Value)),
                Is.EqualTo(new[] { ("movflags", "+faststart") })
            );
            Assert.That(new FFmpegVideoEncoderSettings().ContainerOptions.Value, Is.Empty);
        });
    }

    private sealed class Provider : IFrameProvider, ISampleProvider
    {
        public AudioChannelLayout ChannelLayout => AudioChannelLayout.Stereo;
        public long SampleCount => 0;
        public long SampleRate => 44100;
        public long FrameCount => 1;
        public Rational FrameRate => new(30);

        public ValueTask<AudioBuffer?> ReadNextSamples(int length) => ValueTask.FromResult<AudioBuffer?>(null);

        public ValueTask<Bitmap?> ReadNextFrame() => ValueTask.FromResult<Bitmap?>(null);

        public void Dispose() { }
    }
}
