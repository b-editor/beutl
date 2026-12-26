using System.Buffers;
using System.Runtime.Versioning;
using Beutl.Audio;
using Beutl.Extensibility;
using Beutl.Extensions.AVFoundation.Interop;
using Beutl.Logging;
using Beutl.Media;
using Microsoft.Extensions.Logging;

namespace Beutl.Extensions.AVFoundation.Encoding;

[SupportedOSPlatform("macos")]
public class AVFEncodingController : EncodingController
{
    public AVFEncodingController(string outputFile)
        : base(outputFile) { }

    private const int AudioFrameSize = 1024;

    public override AVFVideoEncoderSettings VideoSettings { get; } = new();

    public override AVFAudioEncoderSettings AudioSettings { get; } = new();

    public override BitmapColorSpace? PreferredSdrFrameColorSpace
    {
        get
        {
            if (!IsVideoEnabled || VideoSettings.IsHdr)
                return null;
            return GetTargetColorSpace(isHdr: false, BuildVideoConfig());
        }
    }

    // Convert pixels to the same transfer/primaries as the encoded stream, including SDR.
    private static BitmapColorSpace GetTargetColorSpace(bool isHdr, in BeutlVideoEncoderConfig videoConfig) =>
        ColorSpaceMapper.BuildColorSpace(
            isHdr,
            (BitmapColorTransfer)videoConfig.ColorTransfer,
            (BitmapColorPrimaries)videoConfig.ColorPrimaries
        );

    public override async ValueTask Encode(
        IFrameProvider frameProvider,
        ISampleProvider sampleProvider,
        CancellationToken cancellationToken
    )
    {
        ValidateAudioChannels(AudioSettings.Format.Value, AudioSettings.Channels.Value);
        BeutlAVFNative.EnsureCompatibleVersion();
        var videoConfig = BuildVideoConfig();
        var audioConfig = BuildAudioConfig((int)sampleProvider.SampleRate, sampleProvider.ChannelLayout);

        bool isHdr = VideoSettings.IsHdr;
        BitmapColorSpace targetColorSpace = GetTargetColorSpace(isHdr, videoConfig);

        BeutlAVFException.ThrowIfFailed(
            BeutlAVFNative.beutl_avf_writer_create(
                OutputFile,
                ref videoConfig,
                ref audioConfig,
                out AVFWriterSafeHandle handle
            )
        );

        using (handle)
        {
            int bitrate = BeutlAVFNative.beutl_avf_writer_audio_bitrate(handle);
            if (bitrate > audioConfig.Bitrate && audioConfig.Bitrate > 0)
            {
                Log.CreateLogger<AVFEncodingController>()
                    .LogWarning(
                        "AVFoundation raised the audio bitrate from {Requested} to {Actual} bit/s for {Channels} channels.",
                        audioConfig.Bitrate,
                        bitrate,
                        AudioSettings.Channels.Value
                    );
                AudioSettings.Bitrate.Value = bitrate;
            }
            BeutlAVFException.ThrowIfFailed(BeutlAVFNative.beutl_avf_writer_start(handle));

            bool encodeVideo = true;
            bool encodeAudio = true;
            long sampleCount = 0;
            long frameCount = 0;

            long frameRateNum = VideoSettings.FrameRate.Value.Numerator;
            long frameRateDen = VideoSettings.FrameRate.Value.Denominator;

            while ((encodeVideo || encodeAudio) && !cancellationToken.IsCancellationRequested)
            {
                long videoTs = frameRateNum > 0 ? frameCount * frameRateDen / frameRateNum : 0;
                long audioTs = sampleProvider.SampleRate > 0 ? sampleCount / sampleProvider.SampleRate : 0;

                if (encodeVideo && (!encodeAudio || videoTs <= audioTs))
                {
                    encodeVideo = await WriteVideoFrameAsync(
                        handle,
                        frameProvider,
                        frameCount,
                        frameRateNum,
                        frameRateDen,
                        targetColorSpace,
                        isHdr
                    );
                    frameCount++;
                    if (frameCount >= frameProvider.FrameCount)
                    {
                        encodeVideo = false;
                    }
                }
                else
                {
                    encodeAudio = await WriteAudioFrameAsync(handle, sampleProvider, sampleCount, AudioFrameSize);
                    sampleCount += AudioFrameSize;
                    if (sampleCount >= sampleProvider.SampleCount)
                    {
                        encodeAudio = false;
                    }
                }
            }

            // Report cancellation as OperationCanceledException, not a finalized truncated file.
            cancellationToken.ThrowIfCancellationRequested();

            BeutlAVFException.ThrowIfFailed(BeutlAVFNative.beutl_avf_writer_finish(handle));
        }
    }

    // Returns false once the provider has no more frames.
    private static async ValueTask<bool> WriteVideoFrameAsync(
        AVFWriterSafeHandle handle,
        IFrameProvider frameProvider,
        long frame,
        long frameRateNum,
        long frameRateDen,
        BitmapColorSpace targetColorSpace,
        bool isHdr
    )
    {
        using Bitmap? image = await frameProvider.ReadNextFrame();
        if (image is null)
            return false;

        long ptsNum = frame * frameRateDen;

        bool alreadyTarget =
            !isHdr
            && image.ColorType == BitmapColorType.Bgra8888
            && image.AlphaType == BitmapAlphaType.Premul
            && image.ColorSpace.Equals(targetColorSpace);
        using Bitmap? ownedConverted =
            alreadyTarget ? null
            : isHdr
                // Skia converts the renderer's LinearSrgb working space to the HDR target
                // (e.g. Rec.2020 + PQ, where linear 1.0 is the 203 nit reference white),
                // emitting 16-bit-per-channel unpremultiplied RGBA for the Writer input.
                ? image.Convert(BitmapColorType.Rgba16161616, BitmapAlphaType.Unpremul, targetColorSpace)
            : image.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, targetColorSpace);
        Bitmap converted = ownedConverted ?? image;
        BeutlAVFException.ThrowIfFailed(
            BeutlAVFNative.beutl_avf_writer_append_video(
                handle,
                converted.Data,
                converted.Width,
                converted.Height,
                converted.RowBytes,
                ptsNum,
                (int)frameRateNum
            )
        );
        return true;
    }

    // Returns false once the provider has no more samples.
    private static async ValueTask<bool> WriteAudioFrameAsync(
        AVFWriterSafeHandle handle,
        ISampleProvider sampleProvider,
        long startSample,
        int length
    )
    {
        using var sound = await sampleProvider.ReadNextSamples(length);
        if (sound is null)
            return false;

        if (sound.ChannelCount != sampleProvider.ChannelLayout.ChannelCount)
            throw new InvalidOperationException("The audio buffer does not match the provider channel layout.");

        float[] interleaved = ArrayPool<float>.Shared.Rent(
            checked(sound.SampleCount * sampleProvider.ChannelLayout.ChannelCount)
        );
        try
        {
            AudioConversion.Interleave(sound, interleaved);
            unsafe
            {
                fixed (float* data = interleaved)
                {
                    BeutlAVFException.ThrowIfFailed(
                        BeutlAVFNative.beutl_avf_writer_append_audio(
                            handle,
                            (IntPtr)data,
                            sound.SampleCount,
                            startSample,
                            sound.SampleRate
                        )
                    );
                }
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(interleaved);
        }

        return true;
    }

    private BeutlVideoEncoderConfig BuildVideoConfig()
    {
        bool isHdr = VideoSettings.IsHdr;
        // Force HEVC when HDR is selected — H.264/JPEG have no HDR10 profile in VideoToolbox.
        int codec = isHdr ? (int)AVFVideoEncoderSettings.VideoCodec.HEVC : (int)VideoSettings.Codec.Value;

        var transfer = MapTransfer(VideoSettings.ColorTransfer.Value);
        var primaries = MapPrimaries(VideoSettings.ColorPrimaries.Value);
        var matrix = MapMatrix(VideoSettings.YCbCrMatrix.Value);
        // The MOV/MP4 containers record tags for every codec, so players need not guess.
        VideoColorTags defaults = VideoColorDefaults.Get(
            codec == (int)AVFVideoEncoderSettings.VideoCodec.JPEG ? VideoColorTarget.Jpeg : VideoColorTarget.YCbCr,
            isHdr,
            recordsColor: true
        );
        if (transfer == BitmapColorTransfer.Unknown)
            transfer = defaults.Transfer;
        if (primaries == BitmapColorPrimaries.Unknown)
            primaries = defaults.Primaries;
        if (matrix == BeutlYCbCrMatrix.Unknown)
            matrix = MapMatrix(defaults.Matrix);

        return new BeutlVideoEncoderConfig
        {
            Width = VideoSettings.DestinationSize.Value.Width,
            Height = VideoSettings.DestinationSize.Value.Height,
            SourceWidth = VideoSettings.SourceSize.Value.Width,
            SourceHeight = VideoSettings.SourceSize.Value.Height,
            Codec = codec,
            Bitrate = VideoSettings.Bitrate.Value,
            KeyframeInterval = VideoSettings.KeyframeRate.Value,
            ProfileLevelH264 = (int)VideoSettings.ProfileLevelH264.Value,
            FrameRateNum = (int)VideoSettings.FrameRate.Value.Numerator,
            FrameRateDen = (int)VideoSettings.FrameRate.Value.Denominator,
            JpegQuality = VideoSettings.JPEGQuality.Value,
            IsHdr = isHdr ? 1 : 0,
            ColorTransfer = (int)transfer,
            ColorPrimaries = (int)primaries,
            YCbCrMatrix = (int)matrix,
        };
    }

    internal static void ValidateAudioChannels(AVFAudioEncoderSettings.AudioFormatType format, int channels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        // AVAssetWriter can accept AAC 7.1 settings while silently losing or relabeling speakers.
        if (format == AVFAudioEncoderSettings.AudioFormatType.MPEG4AAC && channels is not (1 or 2 or 6))
            throw new NotSupportedException(
                "AVFoundation AAC supports 1, 2 or 6 channels. Choose Linear PCM, or the FFmpeg encoder, for other channel counts."
            );

        // Apple Lossless uses different speakers for its 4.0 and 7.1 layouts than Beutl does.
        if (format == AVFAudioEncoderSettings.AudioFormatType.AppleLossless && channels is 4 or 8)
            throw new NotSupportedException(
                $"AVFoundation Apple Lossless cannot encode Beutl's {channels}-channel speaker layout. Choose Linear PCM or the FFmpeg encoder to preserve these speakers."
            );
    }

    internal BeutlAudioEncoderConfig BuildAudioConfig(int sourceSampleRate, AudioChannelLayout inputLayout)
    {
        int sampleRate = AudioSettings.SampleRate.Value > 0 ? AudioSettings.SampleRate.Value : sourceSampleRate;
        int flags = 0;
        if (AudioSettings.LinearPcmFloat.Value)
            flags |= 1;
        if (AudioSettings.LinearPcmBigEndian.Value)
            flags |= 2;
        if (AudioSettings.LinearPcmNonInterleaved.Value)
            flags |= 4;

        int channels = AudioSettings.Channels.Value;
        return new BeutlAudioEncoderConfig
        {
            SampleRate = sampleRate,
            ChannelCount = channels,
            FormatFourCC = (int)AudioSettings.Format.Value,
            Bitrate = AudioSettings.Bitrate.Value,
            Quality = (int)AudioSettings.Quality.Value,
            LinearPcmBitDepth = (int)AudioSettings.LinearPcmBitDepth.Value,
            LinearPcmFlags = flags,
            InputChannelCount = inputLayout.ChannelCount,
            InputSpeakerMask = (uint)inputLayout.Speakers,
            OutputSpeakerMask = channels > 0 ? (uint)AudioChannelLayout.GetDefault(channels).Speakers : 0,
        };
    }

    // AVFVideoEncoderSettings exposes a subset of BitmapColorTransfer/BitmapColorPrimaries
    // (shared numeric values for the members AVF exposes); members with no AVF equivalent
    // (e.g. BitmapColorTransfer.Rec2020/TwoDotTwo/Gamma28/Smpte428) are unreachable here, and
    // any not-yet-wired AVF value clamps to Unknown via the default arm.
    private static BitmapColorTransfer MapTransfer(AVFVideoEncoderSettings.ColorTransferCharacteristic t) =>
        t switch
        {
            AVFVideoEncoderSettings.ColorTransferCharacteristic.Srgb => BitmapColorTransfer.Srgb,
            AVFVideoEncoderSettings.ColorTransferCharacteristic.Linear => BitmapColorTransfer.Linear,
            AVFVideoEncoderSettings.ColorTransferCharacteristic.Bt709 => BitmapColorTransfer.Bt709,
            AVFVideoEncoderSettings.ColorTransferCharacteristic.Pq => BitmapColorTransfer.Pq,
            AVFVideoEncoderSettings.ColorTransferCharacteristic.Hlg => BitmapColorTransfer.Hlg,
            AVFVideoEncoderSettings.ColorTransferCharacteristic.Smpte240M => BitmapColorTransfer.Smpte240M,
            _ => BitmapColorTransfer.Unknown,
        };

    private static BitmapColorPrimaries MapPrimaries(AVFVideoEncoderSettings.ColorPrimariesType p) =>
        p switch
        {
            AVFVideoEncoderSettings.ColorPrimariesType.Bt709 => BitmapColorPrimaries.Bt709,
            AVFVideoEncoderSettings.ColorPrimariesType.Rec2020 => BitmapColorPrimaries.Rec2020,
            AVFVideoEncoderSettings.ColorPrimariesType.Dcip3 => BitmapColorPrimaries.Dcip3,
            AVFVideoEncoderSettings.ColorPrimariesType.Smpte170M => BitmapColorPrimaries.Smpte170M,
            _ => BitmapColorPrimaries.Unknown,
        };

    private static BeutlYCbCrMatrix MapMatrix(VideoColorMatrix m) =>
        m switch
        {
            VideoColorMatrix.Bt709 => BeutlYCbCrMatrix.Bt709,
            VideoColorMatrix.Bt601 => BeutlYCbCrMatrix.Bt601,
            VideoColorMatrix.Bt2020 => BeutlYCbCrMatrix.Rec2020,
            _ => BeutlYCbCrMatrix.Unknown,
        };

    private static BeutlYCbCrMatrix MapMatrix(AVFVideoEncoderSettings.YCbCrMatrixType m) =>
        m switch
        {
            AVFVideoEncoderSettings.YCbCrMatrixType.Bt709 => BeutlYCbCrMatrix.Bt709,
            AVFVideoEncoderSettings.YCbCrMatrixType.Bt601 => BeutlYCbCrMatrix.Bt601,
            AVFVideoEncoderSettings.YCbCrMatrixType.Rec2020 => BeutlYCbCrMatrix.Rec2020,
            AVFVideoEncoderSettings.YCbCrMatrixType.Smpte240M => BeutlYCbCrMatrix.Smpte240M,
            _ => BeutlYCbCrMatrix.Unknown,
        };
}
