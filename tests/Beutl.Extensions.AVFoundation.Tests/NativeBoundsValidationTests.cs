using Beutl.Audio;
using Beutl.Extensions.AVFoundation.Encoding;
using Beutl.Extensions.AVFoundation.Interop;
using Beutl.Media;

namespace Beutl.Extensions.AVFoundation.Tests;

[TestFixture]
[Platform("MacOSX")]
public class NativeBoundsValidationTests
{
    private const int InvalidArgumentCode = -2;
    private const int BufferTooSmallCode = -3;

    private string _workDir = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _workDir = Path.Combine(Path.GetTempPath(), $"beutl-avf-bounds-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_workDir))
        {
            Directory.Delete(_workDir, recursive: true);
        }
    }

    [TestCase(-4, 0, BufferTooSmallCode, TestName = "Reader_NarrowRowBytesWithAmpleCapacity_ReturnsBufferTooSmall")]
    [TestCase(0, -1, BufferTooSmallCode, TestName = "Reader_CapacitySmallerThanFrame_ReturnsBufferTooSmall")]
    [TestCase(int.MinValue, 0, InvalidArgumentCode, TestName = "Reader_ZeroRowBytes_ReturnsInvalidArgument")]
    [TestCase(-1, int.MinValue, InvalidArgumentCode, TestName = "Reader_NegativeCapacity_ReturnsInvalidArgument")]
    public unsafe void ReaderReadVideo_RejectsOutOfBoundsDestination(int rowBytesDelta, int capacityDelta, int expectedCode)
    {
        string fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "marker-bframes.mp4");
        var options = new BeutlReaderOptions
        {
            MaxVideoBufferSize = 4,
            MaxAudioBufferSize = 4,
            ThresholdFrameCount = 30,
            ThresholdSampleCount = 30000,
        };

        int openResult = BeutlAVFNative.beutl_avf_reader_open(fixture, modeFlags: 1, ref options, out AVFReaderSafeHandle handle);
        Assert.That(openResult, Is.EqualTo(0), BeutlAVFNative.GetLastErrorMessage);
        using (handle)
        {
            int infoResult = BeutlAVFNative.beutl_avf_reader_get_video_info(handle, out BeutlVideoInfo info);
            Assert.That(infoResult, Is.EqualTo(0), BeutlAVFNative.GetLastErrorMessage);

            int validRowBytes = info.Width * 4;
            int validCapacity = validRowBytes * info.Height;
            int rowBytes = rowBytesDelta == int.MinValue ? 0 : validRowBytes + rowBytesDelta;
            int capacity = capacityDelta == int.MinValue ? -1 : validCapacity + capacityDelta;

            byte[] buffer = new byte[validCapacity];
            Array.Fill(buffer, (byte)0xA5);

            int result;
            int validResult;
            fixed (byte* ptr = buffer)
            {
                result = BeutlAVFNative.beutl_avf_reader_read_video(handle, 0, (IntPtr)ptr, capacity, rowBytes);
                Assert.Multiple(() =>
                {
                    Assert.That(result, Is.EqualTo(expectedCode));
                    Assert.That(buffer, Is.All.EqualTo((byte)0xA5), "Rejected read must not write into destination buffer.");
                });

                validResult = BeutlAVFNative.beutl_avf_reader_read_video(handle, 0, (IntPtr)ptr, validCapacity, validRowBytes);
            }

            Assert.That(validResult, Is.EqualTo(0), BeutlAVFNative.GetLastErrorMessage);
        }
    }

    [TestCase(false, 4, 0, 0, TestName = "Writer_SdrWidthMismatch_ReturnsInvalidArgument")]
    [TestCase(false, 0, 4, 0, TestName = "Writer_SdrHeightMismatch_ReturnsInvalidArgument")]
    [TestCase(false, 0, 0, -4, TestName = "Writer_SdrNarrowRowBytes_ReturnsInvalidArgument")]
    [TestCase(false, int.MinValue, 0, 0, TestName = "Writer_SdrNonPositiveWidth_ReturnsInvalidArgument")]
    [TestCase(true, 0, 0, -4, TestName = "Writer_HdrNarrowRowBytes_ReturnsInvalidArgument")]
    public unsafe void WriterAppendVideo_RejectsInvalidBoundsAndPoolMismatch(
        bool isHdr,
        int widthDelta,
        int heightDelta,
        int rowBytesDelta)
    {
        const int sourceWidth = 32;
        const int sourceHeight = 16;
        int bpp = isHdr ? 8 : 4;
        string outputPath = Path.Combine(_workDir, isHdr ? "hdr.mp4" : "sdr.mp4");

        var videoConfig = new BeutlVideoEncoderConfig
        {
            Width = sourceWidth,
            Height = sourceHeight,
            SourceWidth = sourceWidth,
            SourceHeight = sourceHeight,
            Codec = (int)(isHdr ? AVFVideoEncoderSettings.VideoCodec.HEVC : AVFVideoEncoderSettings.VideoCodec.H264),
            Bitrate = 500_000,
            KeyframeInterval = 30,
            ProfileLevelH264 = 0,
            FrameRateNum = 30,
            FrameRateDen = 1,
            JpegQuality = -1,
            IsHdr = isHdr ? 1 : 0,
            ColorTransfer = (int)(isHdr ? BitmapColorTransfer.Pq : BitmapColorTransfer.Bt709),
            ColorPrimaries = (int)(isHdr ? BitmapColorPrimaries.Rec2020 : BitmapColorPrimaries.Bt709),
            YCbCrMatrix = (int)(isHdr ? BeutlYCbCrMatrix.Rec2020 : BeutlYCbCrMatrix.Bt709),
        };
        uint stereoMask = (uint)AudioChannelLayout.GetDefault(2).Speakers;
        var audioConfig = new BeutlAudioEncoderConfig
        {
            SampleRate = 48000,
            ChannelCount = 2,
            FormatFourCC = (int)AVFAudioEncoderSettings.AudioFormatType.MPEG4AAC,
            Bitrate = 128_000,
            Quality = -1,
            LinearPcmBitDepth = 16,
            LinearPcmFlags = 0,
            InputChannelCount = 2,
            InputSpeakerMask = stereoMask,
            OutputSpeakerMask = stereoMask,
        };

        int createResult = BeutlAVFNative.beutl_avf_writer_create(
            outputPath, ref videoConfig, ref audioConfig, out AVFWriterSafeHandle handle);
        Assert.That(createResult, Is.EqualTo(0), BeutlAVFNative.GetLastErrorMessage);

        using (handle)
        {
            Assert.That(BeutlAVFNative.beutl_avf_writer_start(handle), Is.EqualTo(0), BeutlAVFNative.GetLastErrorMessage);

            int testWidth = widthDelta == int.MinValue ? 0 : sourceWidth + widthDelta;
            int testHeight = sourceHeight + heightDelta;
            int testRowBytes = Math.Max(1, testWidth) * bpp + rowBytesDelta;

            byte[] frame = new byte[Math.Max(sourceWidth, testWidth) * Math.Max(sourceHeight, testHeight) * bpp];
            fixed (byte* ptr = frame)
            {
                int invalidResult = BeutlAVFNative.beutl_avf_writer_append_video(
                    handle, (IntPtr)ptr, testWidth, testHeight, testRowBytes, ptsNum: 0, ptsDen: 30);
                Assert.That(invalidResult, Is.EqualTo(InvalidArgumentCode));

                int validResult = BeutlAVFNative.beutl_avf_writer_append_video(
                    handle, (IntPtr)ptr, sourceWidth, sourceHeight, sourceWidth * bpp, ptsNum: 0, ptsDen: 30);
                Assert.That(validResult, Is.EqualTo(0), BeutlAVFNative.GetLastErrorMessage);
            }
        }
    }
}
