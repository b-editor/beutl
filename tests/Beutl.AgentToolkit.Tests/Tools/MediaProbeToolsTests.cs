using System.Diagnostics.CodeAnalysis;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using NAudio.Wave;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class MediaProbeToolsTests
{
    [Test]
    public async Task ProbesImageAndAudioWithoutASessionAndKeepsBatchErrorsInPlace()
    {
        DirectoryInfo dir = Directory.CreateTempSubdirectory();
        try
        {
            string image = Path.Combine(dir.FullName, "still.png");
            using (var bitmap = new SKBitmap(9, 6))
            using (SKData png = bitmap.Encode(SKEncodedImageFormat.Png, 100))
            using (var output = File.Create(image))
                png.SaveTo(output);

            string wave = Path.Combine(dir.FullName, "tone.wav");
            using (var writer = new WaveFileWriter(wave, new WaveFormat(8000, 16, 1)))
                writer.Write(new byte[16000], 0, 16000);

            var decoders = new DecoderRegistry(new ExtensionConfig());
            BuiltInDecoders.Register(decoders);
            var tools = new MediaProbeTools(decoders);
            var result = await tools.ProbeMedia([image, "https://example.invalid/movie.mp4", wave, dir.FullName]);
            Assert.That(result.Error, Is.Null);

            var files = result.Value!.Files;
            Assert.Multiple(() =>
            {
                Assert.That(files, Has.Count.EqualTo(4));
                Assert.That(files[0].Image, Is.EqualTo(new ProbedImage(9, 6, "Png", "TopLeft")));
                Assert.That(files[0].Video, Is.Null);
                Assert.That(files[1].Error, Is.Not.Null);
                Assert.That(files[2].Audio?.DurationSeconds, Is.EqualTo(1));
                Assert.That(files[2].Audio?.Channels, Is.EqualTo(1));
                Assert.That(files[2].Audio?.SampleRate, Is.EqualTo(8000));
                Assert.That(files[2].Image, Is.Null);
                Assert.That(files[3].Error, Is.Not.Null);
            });
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ReturnsVideoStreamTagsWithoutDecodingFramesOrUsingAProxy()
    {
        DirectoryInfo dir = Directory.CreateTempSubdirectory();
        try
        {
            string media = Path.Combine(dir.FullName, "test.testvideo");
            File.WriteAllText(media, "fake video");
            var decoders = new DecoderRegistry(new ExtensionConfig());
            var decoder = new TestVideoDecoder();
            decoders.Register(decoder);

            var result = await new MediaProbeTools(decoders).ProbeMedia([media]);
            Assert.That(result.Error, Is.Null);
            MediaProbeEntry entry = result.Value!.Files.Single();
            Assert.Multiple(() =>
            {
                Assert.That(entry.Error, Is.Null);
                Assert.That(
                    entry.Video,
                    Is.EqualTo(
                        new ProbedVideo(
                            1920,
                            1080,
                            3,
                            30000,
                            1001,
                            "test-codec",
                            "Rec2020",
                            "Pq",
                            "Bt2020",
                            null,
                            false
                        )
                    )
                );
                Assert.That(entry.Audio, Is.Null);
                Assert.That(decoder.Reader.IsDisposed, Is.True);
                Assert.That(decoder.Options?.PreferProxy, Is.False);
            });
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task RejectsAnEmptyOrOversizedBatch()
    {
        var tools = new MediaProbeTools(new DecoderRegistry(new ExtensionConfig()));
        Assert.That((await tools.ProbeMedia([])).Error, Is.Not.Null);
        Assert.That((await tools.ProbeMedia(new string[33])).Error, Is.Not.Null);
    }

    private sealed class TestVideoDecoder : IDecoderInfo
    {
        public TestVideoReader Reader { get; } = new();
        public MediaOptions? Options { get; private set; }
        public string Name => "Test video";

        public IEnumerable<string> VideoExtensions() => [".testvideo"];

        public IEnumerable<string> AudioExtensions() => [];

        public MediaReader Open(string file, MediaOptions options)
        {
            Options = options;
            return Reader;
        }
    }

    private sealed class TestVideoReader : MediaReader
    {
        public override VideoStreamInfo VideoInfo { get; } =
            new("test-codec", new Rational(3), new PixelSize(1920, 1080), new Rational(30000, 1001))
            {
                ColorTags = new VideoColorTags(
                    BitmapColorTransfer.Pq,
                    BitmapColorPrimaries.Rec2020,
                    VideoColorMatrix.Bt2020,
                    VideoColorRange.Unknown
                ),
            };

        public override AudioStreamInfo AudioInfo => throw new InvalidOperationException();
        public override bool HasVideo => true;
        public override bool HasAudio => false;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image) =>
            throw new InvalidOperationException("The probe must not request decoded video frames.");

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound) =>
            throw new InvalidOperationException("The probe must not request decoded audio samples.");
    }
}
