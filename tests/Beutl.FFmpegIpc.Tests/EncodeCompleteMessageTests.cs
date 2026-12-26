using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.Transport;

namespace Beutl.FFmpegIpc.Tests;

// The worker's warnings, such as an H.264 level it raised to fit the stream (#5752), reach the proxy that export_video
// reads them from.
[TestFixture]
public class EncodeCompleteMessageTests
{
    [Test]
    public async Task EncodeComplete_CarriesTheWorkersWarningsToTheProxy()
    {
        FFmpegEncodingControllerProxy proxy = await CompleteAsync(
            new EncodeCompleteMessage { Success = true, Warnings = ["The H.264 level was raised from 4.0 to 4.2."] }
        );

        Assert.That(proxy.Warnings, Is.EqualTo(new[] { "The H.264 level was raised from 4.0 to 4.2." }));
    }

    [Test]
    public async Task EncodeComplete_WithoutWarningsLeavesTheProxyWithNone()
    {
        FFmpegEncodingControllerProxy proxy = await CompleteAsync(
            new EncodeCompleteMessage { Success = true, Warnings = null! }
        );

        Assert.That(proxy.Warnings, Is.Empty);
    }

    [Test]
    public async Task EncodeComplete_CarriesTheResolvedEncoderSettingsToTheProxy()
    {
        FFmpegEncodingControllerProxy proxy = await CompleteAsync(
            new EncodeCompleteMessage
            {
                Success = true,
                VideoCodecName = "libx264",
                PixelFormatName = "yuv420p",
                AudioCodecName = "aac",
                AudioBitrate = 192000,
                VideoOptions = new Dictionary<string, string> { ["preset"] = "medium", ["level"] = "4.2" },
                ColorPrimaries = "bt709",
                ColorTransfer = "bt709",
                ColorMatrix = "bt709",
                ColorRange = "tv",
            }
        );

        Assert.Multiple(() =>
        {
            Assert.That(proxy.VideoCodecName, Is.EqualTo("libx264"));
            Assert.That(proxy.PixelFormatName, Is.EqualTo("yuv420p"));
            Assert.That(proxy.AudioCodecName, Is.EqualTo("aac"));
            Assert.That(proxy.AudioBitrate, Is.EqualTo(192000));
            Assert.That(
                proxy.WrittenVideoOptions,
                Is.EquivalentTo(new Dictionary<string, string> { ["preset"] = "medium", ["level"] = "4.2" })
            );
            Assert.That(
                (
                    proxy.WrittenColorPrimaries,
                    proxy.WrittenColorTransfer,
                    proxy.WrittenColorMatrix,
                    proxy.WrittenColorRange
                ),
                Is.EqualTo(("bt709", "bt709", "bt709", "tv"))
            );
        });
    }

    [Test]
    public async Task EncodeComplete_WithoutResolvedCodecsLeavesTheProxyWithNone()
    {
        FFmpegEncodingControllerProxy proxy = await CompleteAsync(new EncodeCompleteMessage { Success = true });

        Assert.Multiple(() =>
        {
            Assert.That(proxy.VideoCodecName, Is.Null);
            Assert.That(proxy.PixelFormatName, Is.Null);
            Assert.That(proxy.AudioCodecName, Is.Null);
            Assert.That(proxy.AudioBitrate, Is.Null);
        });
    }

    private static async Task<FFmpegEncodingControllerProxy> CompleteAsync(EncodeCompleteMessage complete)
    {
        var proxy = new FFmpegEncodingControllerProxy("test.mp4", new FFmpegEncodingSettings());
        using var stream = new MemoryStream();
        await MessageSerializer.WriteMessageAsync(stream, IpcMessage.Create(1, MessageType.EncodeComplete, complete));
        stream.Position = 0;
        proxy.HandleEncodeComplete((await MessageSerializer.ReadMessageAsync(stream))!);
        return proxy;
    }
}
