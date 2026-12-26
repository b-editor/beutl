using Beutl.Audio;
using Beutl.Extensions.AVFoundation.Encoding;
using Beutl.Extensions.AVFoundation.Interop;

namespace Beutl.Extensions.AVFoundation.Tests;

// AVAssetWriterInput raises an Objective-C exception for a setting it cannot take, which ends the process.
[TestFixture]
[Platform("MacOSX")]
public class WriterSettingsTests
{
    [TestCase(AVFVideoEncoderSettings.VideoCodec.JPEG, 5f)]
    public void CreatingTheWriterReportsVideoSettingsItCannotTake(
        AVFVideoEncoderSettings.VideoCodec codec,
        float jpegQuality
    )
    {
        string path = Path.Combine(Path.GetTempPath(), $"beutl-avf-settings-{Guid.NewGuid():N}.mov");
        var controller = new AVFEncodingController(path);
        controller.AudioSettings.Channels.Value = 2;
        var video = new BeutlVideoEncoderConfig
        {
            Width = 64,
            Height = 64,
            SourceWidth = 64,
            SourceHeight = 64,
            Codec = (int)codec,
            Bitrate = -1,
            KeyframeInterval = -1,
            FrameRateNum = 30,
            FrameRateDen = 1,
            JpegQuality = jpegQuality,
        };
        BeutlAudioEncoderConfig audio = controller.BuildAudioConfig(44100, AudioChannelLayout.Stereo);

        try
        {
            int status = BeutlAVFNative.beutl_avf_writer_create(
                path,
                ref video,
                ref audio,
                out AVFWriterSafeHandle handle
            );
            using (handle)
            {
                Assert.Multiple(() =>
                {
                    Assert.That(status, Is.Not.Zero);
                    Assert.That(BeutlAVFNative.GetLastErrorMessage(), Does.Contain("video settings"));
                });
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void JpegQualityStaysInTheRangeTheWriterTakes()
    {
        var settings = new AVFVideoEncoderSettings { JPEGQuality = { Value = 5 } };

        Assert.That(settings.JPEGQuality.Value, Is.EqualTo(1));
        settings.JPEGQuality.Value = -1;
        Assert.That(settings.JPEGQuality.Value, Is.EqualTo(-1), "Unspecified is kept.");
    }
}
