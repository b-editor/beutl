using Beutl.Audio;
using Beutl.Extensions.FFmpeg.Decoding;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.Media;
using Beutl.Media.Decoding;

namespace Beutl.UnitTests.Extensions.FFmpeg;

// A suspended reader releases its file, so the file can be replaced before it reopens. The proxy keeps the
// VideoInfo/AudioInfo of the first open, so it must only adopt a reopened reader with identical streams.
[TestFixture]
public class FFmpegReaderProxyStreamMatchTests
{
    [Test]
    public void IdenticalStreams_Match()
    {
        Assert.That(FFmpegReaderProxy.HasSameStreams(CreateResponse(), CreateResponse()), Is.True);
    }

    private static readonly (string Name, Action<OpenFileResponse> Change)[] s_changes =
    [
        ("FrameRate", r => r.FrameRateNum = 60),
        ("Width", r => r.VideoWidth = 3840),
        ("Height", r => r.VideoHeight = 2160),
        ("Duration", r => r.DurationNum = 20),
        ("NumFrames", r => r.VideoNumFrames = 600),
        ("VideoCodec", r => r.VideoCodecName = "hevc"),
        ("VideoTransfer", r => r.VideoColorTags = r.VideoColorTags with { Transfer = BitmapColorTransfer.Pq }),
        ("VideoPrimaries", r => r.VideoColorTags = r.VideoColorTags with { Primaries = BitmapColorPrimaries.Rec2020 }),
        ("VideoMatrix", r => r.VideoColorTags = r.VideoColorTags with { Matrix = VideoColorMatrix.Bt601 }),
        ("VideoRange", r => r.VideoColorTags = r.VideoColorTags with { Range = VideoColorRange.Full }),
        ("VideoIccProfile", r => r.VideoHasIccProfile = true),
        ("DetectedFieldOrder", r => r.DetectedFieldOrder = VideoFieldOrder.BottomFieldFirst),
        ("DeinterlaceStatus", r => r.DeinterlaceStatus = DeinterlaceApplicationStatus.UnsupportedByBackend),
        ("SampleRate", r => r.AudioSampleRate = 44100),
        ("Channels", r => r.AudioNumChannels = 6),
        ("SpeakerMask", r => r.AudioSpeakerMask = (uint)(AudioSpeakers.SideLeft | AudioSpeakers.SideRight)),
        ("AudioDuration", r => r.AudioDurationNum = 20),
        ("AudioCodec", r => r.AudioCodecName = "opus"),
        ("NoAudio", r => r.HasAudio = false),
        ("NoVideo", r => r.HasVideo = false),
    ];

    [TestCaseSource(nameof(s_changes))]
    public void ChangedStreamProperty_DoesNotMatch((string Name, Action<OpenFileResponse> Change) change)
    {
        OpenFileResponse reopened = CreateResponse();
        change.Change(reopened);

        Assert.That(FFmpegReaderProxy.HasSameStreams(CreateResponse(), reopened), Is.False, change.Name);
    }

    // The comparison is that of the VideoStreamInfo the reader exposes, which compares rates by their value.
    [Test]
    public void RatesWrittenInOtherTerms_Match()
    {
        OpenFileResponse reopened = CreateResponse();
        reopened.FrameRateNum = 60;
        reopened.FrameRateDen = 2;
        reopened.DurationNum = 20;
        reopened.DurationDen = 2;

        Assert.That(FFmpegReaderProxy.HasSameStreams(CreateResponse(), reopened), Is.True);
    }

    [Test]
    public void ReaderSpecificFields_AreIgnored()
    {
        OpenFileResponse reopened = CreateResponse();
        reopened.ReaderId = 42;
        reopened.VideoSharedMemoryName = "other-video";
        reopened.AudioSharedMemoryName = "other-audio";

        Assert.That(FFmpegReaderProxy.HasSameStreams(CreateResponse(), reopened), Is.True);
    }

    private static OpenFileResponse CreateResponse() =>
        new()
        {
            ReaderId = 1,
            HasVideo = true,
            HasAudio = true,
            VideoSharedMemoryName = "video",
            AudioSharedMemoryName = "audio",
            VideoCodecName = "h264",
            VideoNumFrames = 300,
            VideoWidth = 1920,
            VideoHeight = 1080,
            FrameRateNum = 30,
            FrameRateDen = 1,
            DurationNum = 10,
            DurationDen = 1,
            VideoColorTags = new VideoColorTags(
                BitmapColorTransfer.Bt709,
                BitmapColorPrimaries.Bt709,
                VideoColorMatrix.Bt709,
                VideoColorRange.Limited
            ),
            DetectedFieldOrder = VideoFieldOrder.TopFieldFirst,
            DeinterlaceStatus = DeinterlaceApplicationStatus.Applied,
            AudioCodecName = "aac",
            AudioSampleRate = 48000,
            AudioNumChannels = 2,
            AudioSpeakerMask = (uint)AudioChannelLayout.Stereo.Speakers,
            AudioDurationNum = 10,
            AudioDurationDen = 1,
        };
}
