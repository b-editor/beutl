using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Audio;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using FFmpeg.AutoGen.Abstractions;
using FFmpegSharp;
using Microsoft.Extensions.Logging;

namespace Beutl.FFmpegWorker.Decoding;

public sealed partial class FFmpegReader : MediaReader
{
    private readonly ILogger _logger = Log.CreateLogger<FFmpegReader>();
    private static readonly AVRational s_time_base = new() { num = 1, den = ffmpeg.AV_TIME_BASE };

    // Every reader lives in the same worker process, and frame threading keeps a decoded frame and
    // decoder state alive per thread, so the automatic count stays below FFmpeg's own limit of 16.
    private const int AutoThreadCountLimit = 8;
    private const int KeepFrameReference = 8; // AV_BUFFERSRC_FLAG_KEEP_REF

    // Fixed at open, even if a later decoded frame changes its layout.
    private AVChannelLayout _audioOutputLayout;
    private int AudioBytesPerFrame => _audioOutputLayout.nb_channels * sizeof(float);

    private readonly MediaStream? _audioStream;
    private readonly MediaStream? _videoStream;
    private MediaDemuxer? _demuxer;
    private bool _hasVideo;
    private bool _hasAudio;
    private MediaDecoder? _videoDecoder;
    private MediaDecoder? _audioDecoder;
    private MediaFrame? _currentVideoFrame;
    private MediaFrame? _currentAudioFrame;
    private MediaPacket? _packet;
    // A video packet avcodec_send_packet rejected with EAGAIN; it must be resent before any later packet.
    private MediaPacket? _pendingVideoPacket;
    private bool _hasPendingVideoPacket;
    // An audio packet avcodec_send_packet rejected with EAGAIN; it must be resent before any later packet.
    private MediaPacket? _pendingAudioPacket;
    private bool _hasPendingAudioPacket;
    private AudioFrameConverter? _sampleConverter;
    private long _audioNowTimestamp;
    private long _audioNextTimestamp;
    // The number of the decoded frame after the one on screen; once the stream has ended, where the last frame ends.
    private long _videoNowFrame;
    private bool _videoEnded;
    private long _videoDiscardBefore = long.MinValue;
    // The latest timestamp among packets decoded in full since the last seek.
    private long _videoDecodedPts = long.MinValue;
    private readonly int _thumbnailHeight;
    private bool _keyframesOnly;
    private bool _needsExactSeek;
    private bool _needsAudioSeek;
    // Frames before the first video frame show it, as AVFoundation does.
    private long _firstVideoFrame;
    // A frame stays on screen from its number until the next frame's, as ffmpeg's fps filter presents it.
    private MediaFrame? _shownVideoFrame;
    private long _shownFrameNumber = long.MinValue;
    private int _samplesReturn;
    private bool _currentAudioFrameConverted;
    private bool _audioSeek;
    // The target of a seek whose next frame starts after it; reads from there up to that frame are silence.
    private long _audioSilenceStart = long.MaxValue;
    private double _videoTimeBaseDouble;
    private double _videoAvgFrameRateDouble;
    private MediaFrame? _swVideoFrame;
    private bool _isHWDecoding;
    private bool _isHdr;
    private BitmapColorSpace? _colorspace;
    private MediaFilterGraph? _filterGraph;
    private MediaFilterContext? _bufferSrcCtx;
    private MediaFilterContext? _bufferSinkCtx;
    private MediaFrame? _filterFrame;
    private int _filterWidth;
    private int _filterHeight;
    private AVPixelFormat _filterSrcPixFmt = AVPixelFormat.AV_PIX_FMT_NONE;

    public FFmpegReader(string file, MediaOptions options, FFmpegDecodingSettings settings)
    {
        Settings = settings;
        _thumbnailHeight = Math.Clamp(options.VideoThumbnailHeight, 0, 512);
        try
        {
            // MediaDemuxerでファイルを開く
            _demuxer = MediaDemuxer.Open(file);

            bool loadAudio = options.StreamsToLoad.HasFlag(MediaMode.Audio);
            bool loadVideo = options.StreamsToLoad.HasFlag(MediaMode.Video);

            // ストリーム検索
            for (int i = 0; i < _demuxer.Count; i++)
            {
                var stream = _demuxer[i];
                var codecType = stream.CodecparRef.codec_type;
                if (loadVideo && !_hasVideo && codecType == AVMediaType.AVMEDIA_TYPE_VIDEO)
                {
                    _videoStream = stream;
                    _hasVideo = true;
                }

                if (loadAudio && !_hasAudio && codecType == AVMediaType.AVMEDIA_TYPE_AUDIO)
                {
                    _audioStream = stream;
                    _hasAudio = true;
                }
            }

            if (_videoStream == null && _audioStream == null)
            {
                return;
            }

            ConfigureVideoStream();
            ConfigureAudioStream();

            // パケット初期化
            _packet = new MediaPacket();

            if (!HasVideo && !HasAudio)
            {
                return;
            }

            if (HasVideo)
            {
                GrabVideo();
                _firstVideoFrame = _videoNowFrame;
                VideoColorTags colorTags = GetPacketColorSpace(out bool hasIccProfile);
                VideoFieldOrder fieldOrder = ProbeFieldOrder(options.Deinterlace);
                DeinterlaceApplicationStatus deinterlaceStatus = ConfigureDeinterlacing(file, options.Deinterlace);

                var codec = _videoDecoder!.GetCodec();
                var duration = new Rational(_demuxer.Duration, ffmpeg.AV_TIME_BASE);
                var frameRate = new Rational(_videoStream!.AvgFrameRate.num, _videoStream.AvgFrameRate.den);
                if (_deinterlace.FrameRateMode == DeinterlaceFrameRateMode.Field)
                    frameRate = (frameRate * 2).Simplify();

                long frameCount = _deinterlace.Mode == DeinterlaceMode.Off
                    ? (_videoStream.NbFrames > 0 ? GetVideoFrameCount() : 0)
                    : GetDeinterlacedFrameCount(frameRate.ToDouble(), duration.ToDouble());

                VideoInfo = new VideoStreamInfo(
                    codec?.LongName ?? "Unknown",
                    frameCount,
                    new PixelSize(_videoDecoder.Width, _videoDecoder.Height),
                    frameRate)
                {
                    Duration = duration,
                    ColorTags = colorTags,
                    HasIccProfile = hasIccProfile,
                    DetectedFieldOrder = fieldOrder,
                    DeinterlaceStatus = deinterlaceStatus,
                };
            }

            if (HasAudio)
            {
                var codec = _audioDecoder!.GetCodec();
                AudioInfo = new AudioStreamInfo(
                    codec?.Name ?? "Unknown",
                    new Rational(_demuxer!.Duration, ffmpeg.AV_TIME_BASE),
                    _audioDecoder.SampleRate,
                    _audioOutputLayout.nb_channels)
                {
                    ChannelLayout = GetChannelLayout(_audioOutputLayout)
                };
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public FFmpegDecodingSettings Settings { get; }

    private bool UsesSharedDemuxer => _deinterlaceAudioDemuxer == null && _hasVideo && _hasAudio;

    private MediaFrame? ActiveVideoFrame => _isHWDecoding ? _swVideoFrame : _currentVideoFrame;

    public override VideoStreamInfo VideoInfo => field ?? throw new Exception("The stream does not exist.");

    public override AudioStreamInfo AudioInfo => field ?? throw new Exception("The stream does not exist.");

    public override bool HasVideo => _hasVideo;

    public override bool HasAudio => _hasAudio;

    // Set when the audio stream was asked for and found, even if its decoder could not be created.
    internal override bool HasAudioStream => _audioStream != null;

    public bool IsHdr => _isHdr;

    internal bool IsThumbnailReader => _thumbnailHeight > 0;

    internal int AudioConversionCountForTest => _sampleConverter?.ConversionCount ?? 0;

    internal int AudioReconfigureCountForTest => _sampleConverter?.ReconfigureCount ?? 0;

    internal PixelSize GetVideoOutputSize(PixelSize input)
    {
        if (!IsThumbnailReader || input.Height <= _thumbnailHeight)
            return input;

        int width = Math.Max(1, (int)Math.Round(input.Width * (double)_thumbnailHeight / input.Height));
        return new PixelSize(width, _thumbnailHeight);
    }

    public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? result)
    {
        result = null;
        if (_audioDecoder == null || _currentAudioFrame == null) return false;

        int channels = _audioOutputLayout.nb_channels;
        // Decoder側でResampleされるかのチェックのため
        if (length == 0)
        {
            result = new AudioBuffer(AudioInfo.SampleRate, channels, 0);
            return true;
        }

        int valueCount = checked(length * channels);
        float[] interleaved = ArrayPool<float>.Shared.Rent(valueCount);
        try
        {
            // Cleared, so the tail of a short read stays silent.
            Span<float> samples = interleaved.AsSpan(0, valueCount);
            samples.Clear();
            if (!ReadAudio(start, length, MemoryMarshal.AsBytes(samples), out _))
                return false;

            result = new AudioBuffer(AudioInfo.SampleRate, channels, length);
            AudioConversion.Deinterleave(samples, result);
            return true;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(interleaved);
        }
    }

    public unsafe bool ReadAudio(int start, int length, Span<byte> destination, out AudioFrameInfo info)
    {
        info = default;

        if (_audioDecoder == null || _currentAudioFrame == null)
            return false;

        if (length <= 0)
        {
            info = CreateAudioFrameInfo(0);
            return true;
        }

        if (_needsAudioSeek)
        {
            SeekAudio(start);
        }
        else if (!IsInCurrentAudioFrame(start))
        {
            GrabAudio();

            if (!IsInCurrentAudioFrame(start))
            {
                SeekAudio(start);
            }
        }

        int decoded = 0;
        bool needGrab = false;
        int sampleSize = AudioBytesPerFrame;

        // SampleConverterを遅延初期化
        _sampleConverter ??= new AudioFrameConverter(AudioInfo.SampleRate, _audioOutputLayout);

        while ((!needGrab || GrabAudio()) && _currentAudioFrame.NbSamples > 0)
        {
            // The stream has no audio before this frame, either before it starts or in a gap of its timestamps.
            long position = (long)start + decoded;
            if (_audioNowTimestamp > position)
            {
                int silence = (int)Math.Min(_audioNowTimestamp - position, length - decoded);
                destination.Slice(checked(decoded * sampleSize), checked(silence * sampleSize)).Clear();
                decoded += silence;
                position += silence;
                if (decoded >= length)
                {
                    info = CreateAudioFrameInfo(decoded);
                    return true;
                }
            }

            // Convert each decoded audio frame at most once; consecutive sub-slice reads reuse the buffer.
            if (!_currentAudioFrameConverted)
            {
                _samplesReturn = _sampleConverter.ConvertToBuffer(_currentAudioFrame);
                if (_samplesReturn < 0)
                {
                    Debug.WriteLine("swr_convert error.");
                    return false;
                }
                _currentAudioFrameConverted = true;
            }

            int skip = OffsetInFrame(position, _audioNowTimestamp, _samplesReturn);
            if (skip < 0)
            {
                needGrab = true;
                continue;
            }

            int len = Math.Min(_samplesReturn - skip, length - decoded);
            _sampleConverter.GetConvertedBytes(skip, len)
                .CopyTo(destination.Slice(checked(decoded * sampleSize)));
            decoded += len;

            if (decoded >= length)
            {
                info = CreateAudioFrameInfo(decoded);
                return true;
            }

            needGrab = skip + len >= _currentAudioFrame.NbSamples;
        }

        info = CreateAudioFrameInfo(decoded);
        return true;
    }

    // Where a read at the position starts in the frame, or -1 when the frame does not hold that position.
    internal static int OffsetInFrame(long position, long frameStart, int frameSamples)
    {
        long offset = position - frameStart;
        return offset >= 0 && offset < frameSamples ? (int)offset : -1;
    }

    internal static unsafe AVChannelLayout GetOutputLayout(AVChannelLayout decoderLayout)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(decoderLayout.nb_channels);
        // Some decoders only learn their channels from the first frame; keep the legacy stereo output.
        if (decoderLayout.nb_channels == 0)
        {
            return new AVChannelLayout
            {
                order = AVChannelOrder.AV_CHANNEL_ORDER_NATIVE,
                nb_channels = 2,
                u = new AVChannelLayout_u { mask = ffmpeg.AV_CH_LAYOUT_STEREO }
            };
        }

        if (decoderLayout.order == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE)
            return decoderLayout;

        if (decoderLayout.order == AVChannelOrder.AV_CHANNEL_ORDER_CUSTOM)
        {
            // Retyping can free the map. Never retype the decoder's shallow ChLayout copy.
            AVChannelLayout copy = default;
            try
            {
                ffmpeg.av_channel_layout_copy(&copy, &decoderLayout).ThrowIfError();
                if (ffmpeg.av_channel_layout_retype(&copy, AVChannelOrder.AV_CHANNEL_ORDER_NATIVE,
                        ffmpeg.AV_CHANNEL_LAYOUT_RETYPE_FLAG_LOSSLESS) == 0)
                    return copy;
            }
            finally
            {
                ffmpeg.av_channel_layout_uninit(&copy);
            }
        }

        // UNSPEC (and layouts that cannot be represented losslessly) retain their channel indices.
        return new AVChannelLayout { order = AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC, nb_channels = decoderLayout.nb_channels };
    }

    internal static AudioChannelLayout GetChannelLayout(AVChannelLayout layout)
    {
        const ulong speakerBits = (1UL << 18) - 1;
        ulong downmixBits = ffmpeg.AV_CH_STEREO_LEFT | ffmpeg.AV_CH_STEREO_RIGHT;
        if (layout.order != AVChannelOrder.AV_CHANNEL_ORDER_NATIVE || (layout.u.mask & ~(speakerBits | downmixBits)) != 0)
            return AudioChannelLayout.Discrete(layout.nb_channels);

        ulong mask = layout.u.mask & speakerBits;
        // Aliases must also preserve the ascending speaker order of the unchanged native samples.
        // For example, FR+DL is ordered FR,DL in FFmpeg, not FL,FR as a stereo mask would claim.
        if (((layout.u.mask & ffmpeg.AV_CH_STEREO_LEFT) != 0 && (mask & ~(ulong)AudioSpeakers.FrontLeft) != 0)
            || ((layout.u.mask & ffmpeg.AV_CH_STEREO_RIGHT) != 0 && (mask & ~(ulong)AudioChannelLayout.Stereo.Speakers) != 0))
            return AudioChannelLayout.Discrete(layout.nb_channels);

        if ((layout.u.mask & ffmpeg.AV_CH_STEREO_LEFT) != 0)
            mask |= (uint)AudioSpeakers.FrontLeft;
        if ((layout.u.mask & ffmpeg.AV_CH_STEREO_RIGHT) != 0)
            mask |= (uint)AudioSpeakers.FrontRight;
        return BitOperations.PopCount(mask) == layout.nb_channels
            ? new AudioChannelLayout(layout.nb_channels, (AudioSpeakers)mask)
            : AudioChannelLayout.Discrete(layout.nb_channels);
    }

    internal sealed unsafe class AudioFrameConverter : IDisposable
    {
        private readonly AVChannelLayout _dstChLayout;
        private readonly int _dstSampleRate;
        private readonly int _bytesPerSample;
        private SwrContext* _swrContext;
        private bool _inputConfigured;
        private AVChannelLayout _lastInputLayout;
        private int _lastInputSampleRate;
        private int _lastInputFormat;
        private byte* _buffer;
        private int _bufferCapacityBytes;
        private int _convertedSamples;
        private bool _disposed;

        // outputLayout is the pointer-free NATIVE or UNSPEC layout fixed by GetOutputLayout at open.
        public AudioFrameConverter(int sampleRate, AVChannelLayout outputLayout)
        {
            _dstChLayout = outputLayout;
            _dstSampleRate = sampleRate;
            _bytesPerSample = checked(outputLayout.nb_channels * sizeof(float));
            _swrContext = ffmpeg.swr_alloc();
            if (_swrContext == null)
                throw new OutOfMemoryException("Failed to allocate SwrContext.");
        }

        internal int ConversionCount { get; private set; }

        internal int ReconfigureCount { get; private set; }

        public void Reset()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _convertedSamples = 0;
            if (!_inputConfigured || _swrContext == null)
                return;

            // Only resampling keeps filter-delay samples in SwrContext; flushing it avoids bleeding pre-seek audio.
            if (_lastInputSampleRate != _dstSampleRate)
            {
                ffmpeg.swr_close(_swrContext);
                ffmpeg.swr_init(_swrContext).ThrowIfError();
            }
        }

        public int ConvertToBuffer(MediaFrame frame)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ConfigureInput(frame);
            ConversionCount++;

            if (frame.NbSamples <= 0)
            {
                _convertedSamples = 0;
                return 0;
            }

            int maxOutSamples = frame.SampleRate == _dstSampleRate
                ? frame.NbSamples
                : ffmpeg.swr_get_out_samples(_swrContext, frame.NbSamples).ThrowIfError();
            int capacitySamples = Math.Max(frame.NbSamples, maxOutSamples);
            EnsureBufferCapacity(checked(capacitySamples * _bytesPerSample));

            AVFrame* source = frame;
            byte* outPlane = _buffer;
            int count = ffmpeg.swr_convert(_swrContext, &outPlane, capacitySamples,
                source->extended_data, frame.NbSamples).ThrowIfError();
            _convertedSamples = count;
            return count;
        }

        public ReadOnlySpan<byte> GetConvertedBytes(int skipSamples, int sampleCount)
        {
            if (sampleCount == 0)
                return ReadOnlySpan<byte>.Empty;

            if (skipSamples < 0 || sampleCount < 0 || skipSamples + sampleCount > _convertedSamples)
                throw new ArgumentOutOfRangeException(nameof(skipSamples));

            return new ReadOnlySpan<byte>(_buffer + ((long)skipSamples * _bytesPerSample),
                checked(sampleCount * _bytesPerSample));
        }

        public MediaFrame ConvertFrame(MediaFrame frame)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int count = ConvertToBuffer(frame);
            var output = new MediaFrame
            {
                ChLayout = _dstChLayout,
                SampleRate = _dstSampleRate,
                Format = (int)AVSampleFormat.AV_SAMPLE_FMT_FLT,
                NbSamples = count
            };
            try
            {
                if (count > 0)
                {
                    output.AllocateBuffer();
                    int byteCount = checked(count * _bytesPerSample);
                    Buffer.MemoryCopy(_buffer, output.Data[0], byteCount, byteCount);
                }
                return output;
            }
            catch
            {
                output.Dispose();
                throw;
            }
        }

        private void EnsureBufferCapacity(int requiredBytes)
        {
            if (requiredBytes <= _bufferCapacityBytes)
                return;

            // 32-byte alignment lets libswresample take its aligned AVX2/NEON SIMD paths.
            int newCapacity = Math.Max(requiredBytes, (int)Math.Min((long)_bufferCapacityBytes * 2, int.MaxValue));
            byte* newBuffer = (byte*)NativeMemory.AlignedAlloc((nuint)newCapacity, 32);
            if (_buffer != null)
                NativeMemory.AlignedFree(_buffer);
            _buffer = newBuffer;
            _bufferCapacityBytes = newCapacity;
        }

        private void ConfigureInput(MediaFrame frame)
        {
            var inputLayout = frame.ChLayout;
            if (_dstChLayout.order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC)
            {
                // A discrete output has no positions to rematrix into. Preserve input channel indices.
                inputLayout = new AVChannelLayout
                {
                    order = AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC,
                    nb_channels = inputLayout.nb_channels
                };
            }

            int inputRate = frame.SampleRate;
            int inputFormat = frame.Format;
            if (_inputConfigured
                && _lastInputSampleRate == inputRate
                && _lastInputFormat == inputFormat
                && ChannelLayoutsEqual(in _lastInputLayout, in inputLayout))
            {
                return;
            }

            // Invalidate before reconfiguring so a failed init never leaves a stale match cached.
            _inputConfigured = false;
            var outputLayout = _dstChLayout;
            fixed (SwrContext** context = &_swrContext)
            {
                ffmpeg.swr_alloc_set_opts2(context, &outputLayout, AVSampleFormat.AV_SAMPLE_FMT_FLT, _dstSampleRate,
                    &inputLayout, (AVSampleFormat)inputFormat, inputRate, 0, null).ThrowIfError();
            }
            ffmpeg.swr_init(_swrContext).ThrowIfError();

            // Deep-copy CUSTOM layouts so _lastInputLayout never holds a dangling map pointer after frame disposal.
            fixed (AVChannelLayout* lastLayout = &_lastInputLayout)
            {
                ffmpeg.av_channel_layout_uninit(lastLayout);
                ffmpeg.av_channel_layout_copy(lastLayout, &inputLayout).ThrowIfError();
            }

            _lastInputSampleRate = inputRate;
            _lastInputFormat = inputFormat;
            _inputConfigured = true;
            ReconfigureCount++;
        }

        private static bool ChannelLayoutsEqual(in AVChannelLayout a, in AVChannelLayout b)
        {
            if (a.order == b.order)
            {
                if (a.order == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE)
                    return a.nb_channels == b.nb_channels && a.u.mask == b.u.mask;
                if (a.order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC)
                    return a.nb_channels == b.nb_channels;
            }

            AVChannelLayout left = a;
            AVChannelLayout right = b;
            return ffmpeg.av_channel_layout_compare(&left, &right) == 0;
        }

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        ~AudioFrameConverter()
        {
            Dispose(disposing: false);
        }

        private void Dispose(bool disposing)
        {
            if (_disposed)
                return;
            _disposed = true;
            _inputConfigured = false;
            _convertedSamples = 0;

            fixed (AVChannelLayout* lastLayout = &_lastInputLayout)
            {
                ffmpeg.av_channel_layout_uninit(lastLayout);
            }

            fixed (SwrContext** context = &_swrContext)
            {
                ffmpeg.swr_free(context);
            }

            if (_buffer != null)
            {
                NativeMemory.AlignedFree(_buffer);
                _buffer = null;
                _bufferCapacityBytes = 0;
            }
        }
    }

    private unsafe AudioFrameInfo CreateAudioFrameInfo(int samples)
    {
        return new AudioFrameInfo
        {
            SampleRate = AudioInfo.SampleRate,
            NumChannels = _audioOutputLayout.nb_channels,
            NumSamples = samples,
            DataLength = checked(samples * AudioBytesPerFrame),
        };
    }

    private bool IsInCurrentAudioFrame(int start)
        => _currentAudioFrame is { NbSamples: > 0 }
            && start >= Math.Min(_audioNowTimestamp, _audioSilenceStart)
            && start < _audioNextTimestamp;

    public override unsafe bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        => ReadVideoThumbnail(frame, allowKeyframe: false, out image);

    public override unsafe bool ReadVideoThumbnail(int frame, bool allowKeyframe, [NotNullWhen(true)] out Ref<Bitmap>? image)
    {
        image = null;

        MediaFrame? filterFrame = ReadVideoCore(frame, allowKeyframe);
        if (filterFrame == null) return false;

        // フレームの色空間を取得
        var colorSpace = _colorspace!;
        int width = filterFrame.Width;
        int height = filterFrame.Height;
        var colorType = _isHdr ? BitmapColorType.Rgba16161616 : BitmapColorType.Bgra8888;
        int bytesPerPixel = BytesPerPixel;
        var bmp = new Bitmap(width, height, colorType, BitmapAlphaType.Unpremul, colorSpace);

        try
        {
            FFmpegUtil.CopyPlane((IntPtr)filterFrame.Data[0], filterFrame.Linesize[0],
                bmp.Data, bmp.RowBytes, width * bytesPerPixel, height);
        }
        catch
        {
            bmp.Dispose();
            throw;
        }
        finally
        {
            filterFrame.Unref();
        }

        image = Ref<Bitmap>.Create(bmp);
        return true;
    }

    public unsafe bool ReadVideo(int frame, Span<byte> destination, out VideoFrameInfo info, bool allowKeyframe = false)
    {
        info = default;

        MediaFrame? filterFrame = ReadVideoCore(frame, allowKeyframe);
        if (filterFrame == null) return false;

        try
        {
            // フレームの色空間を取得
            var colorSpace = _colorspace!;
            int width = filterFrame.Width;
            int height = filterFrame.Height;
            int bytesPerPixel = BytesPerPixel;
            int byteCount = checked(width * height * bytesPerPixel);

            info = new VideoFrameInfo
            {
                Width = width,
                Height = height,
                BytesPerPixel = bytesPerPixel,
                ColorSpace = colorSpace,
                DataLength = byteCount,
            };

            if (byteCount > destination.Length)
                return false;

            int dstRowBytes = width * bytesPerPixel;
            fixed (byte* dst = destination)
            {
                FFmpegUtil.CopyPlane((IntPtr)filterFrame.Data[0], filterFrame.Linesize[0],
                    (IntPtr)dst, dstRowBytes, dstRowBytes, height);
            }
            return true;
        }
        finally
        {
            filterFrame.Unref();
        }
    }

    // RGBA64LE (HDR) or BGRA (SDR), matching the format filter InitFilterGraph builds.
    private int BytesPerPixel => FFmpegVideoSlotSizing.GetBytesPerPixel(_isHdr);

    private MediaFrame? ReadVideoCore(int frame, bool allowKeyframe)
    {
        if (_deinterlace.Mode != DeinterlaceMode.Off)
            return ReadDeinterlacedVideo(frame);

        if (_videoStream == null || _videoDecoder == null || _shownVideoFrame == null)
            return null;

        // Leading frames map to the first frame, so reading them again does not seek.
        long target = Math.Max(frame, _firstVideoFrame);
        if (IsThumbnailReader && allowKeyframe && TryReadThumbnailKeyframe(target, out var keyframe))
            return ConvertVideoFrame(keyframe);

        if (_needsExactSeek)
        {
            SeekVideo(target);
            _needsExactSeek = false;
        }

        long skip = target - _videoNowFrame;

        // The frame on screen covers reads up to the next frame's number, and after the last frame, reads past its
        // end have nothing to decode.
        bool settled = IsUsableVideoFrame(_shownVideoFrame) && target >= _shownFrameNumber && (skip < 0 || _videoEnded);
        if (!settled)
        {
            // If the previous grab left the active frame unreferenced (a seek/grab that could not
            // reach a decodable frame), _videoNowFrame no longer describes a usable frame, so `skip`
            // (which can be 0) must not be trusted — force a fresh seek so a later in-range request
            // recovers the frame instead of repeatedly returning the empty one.
            bool currentUsable = !_videoEnded && IsUsableVideoFrame(ActiveVideoFrame);
            if (target < _shownFrameNumber || FFmpegSeekDecision.ShouldReseek(currentUsable, skip))
            {
                SeekVideo(target);
            }
            else
            {
                // Variable frame rate media numbers frames by time, so decode until the next frame starts after the
                // target instead of counting frames.
                while (target >= _videoNowFrame && AdvanceVideo())
                {
                }
            }
        }

        // Drop an unreferenced frame (see above) instead of feeding AV_PIX_FMT_NONE to the buffer source, which throws.
        var videoFrame = _shownVideoFrame;
        if (target >= _videoNowFrame || !IsUsableVideoFrame(videoFrame))
            return null;

        return ConvertVideoFrame(videoFrame);
    }

    // Keeps one search well within the time the host waits for an answer.
    internal TimeSpan VideoEndSearchBudget { get; set; } = TimeSpan.FromSeconds(2);

    // Decodes on from `frame` without seeking until the demuxer and the decoder have nothing left, and returns the
    // frame number where the video ends. Returns `limit` once the video is known to reach it. When the budget runs
    // out first, `pending` is set and the result is the frame to go on from. Null when no frame decodes at `frame`.
    internal long? FindVideoEnd(int frame, long limit, out bool pending)
    {
        pending = false;
        if (_videoStream == null || _videoDecoder == null || _shownVideoFrame == null)
            return null;

        long started = Stopwatch.GetTimestamp();
        bool deinterlaced = _deinterlace.Mode != DeinterlaceMode.Off;
        if (deinterlaced && VideoInfo.NumFrames > 0)
            frame = (int)Math.Min(frame, VideoInfo.NumFrames - 1);

        ReadVideoCore(frame, allowKeyframe: false)?.Unref();

        if (deinterlaced)
        {
            if (!IsUsableVideoFrame(_filteredShownFrame) || _filteredNextReady is null)
                return null;

            while (_filteredNextReady == true)
            {
                if (_filteredNextNumber >= limit)
                    return limit;
                if (_filteredShownNumber > frame && Stopwatch.GetElapsedTime(started) >= VideoEndSearchBudget)
                {
                    pending = true;
                    return _filteredShownNumber;
                }

                (_filteredShownFrame, _filteredNextFrame) = (_filteredNextFrame, _filteredShownFrame);
                _filteredShownNumber = _filteredNextNumber;
                _filteredShownEnd = _filteredNextEnd;
                GrabFilteredFrame();
            }

            return VideoInfo.NumFrames > 0 ? Math.Min(_filteredShownEnd, VideoInfo.NumFrames) : _filteredShownEnd;
        }

        if (!IsUsableVideoFrame(_shownVideoFrame))
            return null;

        while (!_videoEnded)
        {
            if (_videoNowFrame >= limit)
                return limit;
            if (_shownFrameNumber > frame && Stopwatch.GetElapsedTime(started) >= VideoEndSearchBudget)
            {
                pending = true;
                return _shownFrameNumber;
            }

            AdvanceVideo();
        }

        return _videoNowFrame;
    }

    private MediaFrame? ConvertVideoFrame(MediaFrame videoFrame)
    {
        // AVFilterグラフを初期化（入力パラメータ変更時のみ再構築）
        InitFilterGraph(videoFrame);

        // フレームをフィルタグラフに送信
        _bufferSrcCtx!.WriteFrame(videoFrame, KeepFrameReference);

        // フィルタグラフから変換済みフレームを取得
        _filterFrame ??= new MediaFrame();
        int ret = _bufferSinkCtx!.GetFrame(_filterFrame);
        if (ret < 0)
        {
            _filterFrame.Unref();
            return null;
        }

        return _filterFrame;
    }

    private unsafe bool TryReadThumbnailKeyframe(long target, [NotNullWhen(true)] out MediaFrame? frame)
    {
        frame = null;
        if (_demuxer == null || _videoDecoder == null || !double.IsFinite(_videoAvgFrameRateDouble)
            || _videoAvgFrameRateDouble <= 0 || (VideoInfo.NumFrames > 0 && target >= VideoInfo.NumFrames))
            return false;

        long timestamp = ComputeVideoSeekTimestamp(target, VideoOriginTime, _videoAvgFrameRateDouble);
        if (ffmpeg.av_seek_frame(_demuxer, -1, timestamp, ffmpeg.AVSEEK_FLAG_BACKWARD) < 0)
            return false;

        // Switching back to exact reads must restore the decoder's presentation window.
        _needsExactSeek = true;
        if (UsesSharedDemuxer)
            _needsAudioSeek = true;
        ResetVideoDecoder();
        _keyframesOnly = true;
        try
        {
            if (!DecodeNextVideoFrame() || !IsUsableVideoFrame(ActiveVideoFrame))
                return false;

            AVFrame* decoded = ActiveVideoFrame;
            // Open GOPs, sparse keyframes and imprecise seeks fall back to exact sampling.
            if ((decoded->flags & ffmpeg.AV_FRAME_FLAG_KEY) == 0
                || _videoNowFrame > target || target - _videoNowFrame > _videoAvgFrameRateDouble)
                return false;

            frame = ActiveVideoFrame;
            return true;
        }
        finally
        {
            _keyframesOnly = false;
            _videoDecoder.SkipFrame = AVDiscard.AVDISCARD_DEFAULT;
        }
    }

    private unsafe void InitFilterGraph(MediaFrame videoFrame)
    {
        int width = videoFrame.Width;
        int height = videoFrame.Height;
        var srcPixFmt = (AVPixelFormat)videoFrame.Format;

        // 入力パラメータが変わっていなければ再構築不要
        if (MatchesFilterInput(videoFrame))
            return;

        // Invalidate the cache before rebuilding so that if the build below throws, the next
        // call rebuilds from scratch instead of matching a stale cache and reusing a
        // half-initialised graph.
        _filterWidth = 0;
        _filterHeight = 0;
        _filterSrcPixFmt = AVPixelFormat.AV_PIX_FMT_NONE;

        _filterGraph?.Dispose();

        _filterGraph = new MediaFilterGraph();

        var bufferSrc = new MediaFilter(MediaFilter.VideoSources.Buffer);
        var bufferSink = new MediaFilter(MediaFilter.VideoSinks.Buffersink);

        var timeBase = _videoStream!.TimeBase;
        var aspect = videoFrame.SampleAspectRatio;
        var frameRate = _videoStream.AvgFrameRate;

        _bufferSrcCtx =
            _filterGraph.AddVideoSrcFilter(bufferSrc, width, height, srcPixFmt, timeBase, aspect, frameRate);
        var filterInput = _bufferSrcCtx;
        if (_deinterlace.Mode != DeinterlaceMode.Off)
            filterInput = AddDeinterlaceFilter(filterInput);

        var dstPixFmt = _isHdr ? AVPixelFormat.AV_PIX_FMT_RGBA64LE : AVPixelFormat.AV_PIX_FMT_BGRA;
        _bufferSinkCtx = _filterGraph.AddVideoSinkFilter(bufferSink, [dstPixFmt]);

        // HDR (PQ/HLG): RGBA64LEに変換のみ。
        // 輝度マッピングはSkiaの色空間変換で行う（BuildHdrColorSpaceの色空間で基準白が1.0になる）
        // SDR: BGRAに変換
        string pixelFormats = _isHdr ? "pix_fmts=rgba64le" : "pix_fmts=bgra";
        var formatFilter = new MediaFilter("format");
        var formatCtx = _filterGraph.AddFilter(formatFilter, pixelFormats);

        // The conversion is the scaler's, and the one libavfilter inserts takes its default flags. For 4:2:0 and 4:2:2 SDR
        // video those come out up to 2 below the exact value (white at 253) wherever arm64's NEON path does not run: a
        // width that is not a multiple of 16, or an odd height, as screen recordings often have. Both flags make it exact
        // there, at several times the cost, so the sizes that path takes keep it; on x64 they stay up to 1 low. #4293
        // would convert on the GPU instead.
        PixelSize outputSize = GetVideoOutputSize(new PixelSize(width, height));
        bool downscale = outputSize.Width != width || outputSize.Height != height;
        if (downscale || !_isHdr && (width % 16 != 0 || height % 2 != 0))
        {
            string scaleOptions = downscale
                ? FormattableString.Invariant($"w={outputSize.Width}:h={outputSize.Height}:flags=area+accurate_rnd+full_chroma_int")
                : "flags=accurate_rnd+full_chroma_int";
            var scaleCtx = _filterGraph.AddFilter(new MediaFilter("scale"), scaleOptions);
            filterInput.LinkTo(0, scaleCtx);
            scaleCtx.LinkTo(0, formatCtx);
        }
        else
        {
            filterInput.LinkTo(0, formatCtx);
        }

        formatCtx.LinkTo(0, _bufferSinkCtx);

        _filterGraph.Initialize();
        if (_deinterlace.Mode != DeinterlaceMode.Off)
            _filteredTimeBase = ffmpeg.av_q2d(ffmpeg.av_buffersink_get_time_base(_bufferSinkCtx));

        _filterWidth = width;
        _filterHeight = height;
        _filterSrcPixFmt = srcPixFmt;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ClearVideoProbeFrames();
            _filteredNextFrame?.Dispose();
            _filteredShownFrame?.Dispose();
            _deinterlaceAudioDemuxer?.Dispose();
            _filterFrame?.Dispose();
            _filterFrame = null;

            _filterGraph?.Dispose();
            _filterGraph = null;
            _bufferSrcCtx = null;
            _bufferSinkCtx = null;

            _currentAudioFrameConverted = false;
            _sampleConverter?.Dispose();
            _sampleConverter = null;

            _videoDecoder?.Dispose();
            _videoDecoder = null;

            _audioDecoder?.Dispose();
            _audioDecoder = null;

            _swVideoFrame?.Dispose();
            _swVideoFrame = null;

            _currentVideoFrame?.Dispose();
            _currentVideoFrame = null;

            _shownVideoFrame?.Dispose();
            _shownVideoFrame = null;

            _currentAudioFrame?.Dispose();
            _currentAudioFrame = null;

            _packet?.Dispose();
            _packet = null;

            _pendingVideoPacket?.Dispose();
            _pendingVideoPacket = null;

            _pendingAudioPacket?.Dispose();
            _pendingAudioPacket = null;

            _demuxer?.Dispose();
            _demuxer = null;
        }

        base.Dispose(disposing);
    }

    private bool GrabAudio()
    {
        if (_demuxer == null || _audioDecoder == null || _packet == null || _audioStream == null ||
            _currentAudioFrame == null)
            return false;

        _currentAudioFrameConverted = false;
        _currentAudioFrame.Unref();

        // Drain any buffered frames from a multi-frame packet before reading the next packet.
        if (_audioDecoder.ReceiveFrame(_currentAudioFrame) >= 0)
        {
            UpdateAudioTimestamp();
            return true;
        }

        if (DecodePendingAudioPacket())
        {
            UpdateAudioTimestamp();
            return true;
        }

        foreach (var packet in (_deinterlaceAudioDemuxer ?? _demuxer).ReadPackets(_packet))
        {
            if (packet.StreamIndex == _audioStream.Index)
            {
                if (DecodeAudioPacket(packet) || DecodePendingAudioPacket())
                {
                    UpdateAudioTimestamp();
                    return true;
                }
            }
            else if (UsesSharedDemuxer && packet.StreamIndex == _videoStream!.Index)
            {
                _needsExactSeek = true;
            }
        }

        // フラッシュ：残りのフレームを取り出す
        if (DecodeAudioPacket(null))
        {
            UpdateAudioTimestamp();
            return true;
        }

        return false;
    }

    // Unlike MediaDecoder.DecodePacket, keeps a packet that avcodec_send_packet rejects with EAGAIN so it can be
    // resent instead of lost when the demuxer reuses its buffer.
    private unsafe bool DecodeAudioPacket(MediaPacket? packet)
    {
        int ret = _audioDecoder!.SendPacket(packet);
        if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) && packet != null)
        {
            KeepPendingAudioPacket(packet);
        }
        else
        {
            if (packet != null && ReferenceEquals(packet, _pendingAudioPacket))
                DiscardPendingAudioPacket();

            if (ret < 0 && ret != ffmpeg.AVERROR(ffmpeg.EAGAIN) && ret != ffmpeg.AVERROR_EOF)
                ret.ThrowIfError();
        }

        return _audioDecoder.ReceiveFrame(_currentAudioFrame) >= 0;
    }

    private bool DecodePendingAudioPacket()
    {
        for (int attempt = 0; _hasPendingAudioPacket && attempt < 2; attempt++)
        {
            if (DecodeAudioPacket(_pendingAudioPacket))
                return true;
        }

        DiscardPendingAudioPacket();
        return false;
    }

    private unsafe void KeepPendingAudioPacket(MediaPacket packet)
    {
        if (!ReferenceEquals(packet, _pendingAudioPacket))
        {
            _pendingAudioPacket ??= new MediaPacket();
            _pendingAudioPacket.Unref();
            ffmpeg.av_packet_ref(_pendingAudioPacket, packet).ThrowIfError();
        }

        _hasPendingAudioPacket = true;
    }

    private void DiscardPendingAudioPacket()
    {
        _pendingAudioPacket?.Unref();
        _hasPendingAudioPacket = false;
    }

    private void UpdateAudioTimestamp()
    {
        if (_currentAudioFrame == null || _audioStream == null || _audioDecoder == null || _demuxer == null)
            return;

        long? position = _currentAudioFrame.Pts == ffmpeg.AV_NOPTS_VALUE
            ? null
            : SamplePosition(
                (_currentAudioFrame.Pts * ffmpeg.av_q2d(_audioStream.TimeBase)) - (AudioOriginTime * ffmpeg.av_q2d(s_time_base)),
                _audioDecoder.SampleRate);
        long fromPts = position ?? _audioNextTimestamp;

        // A frame over 0.1 s after the previous one follows a gap, as in aresample; less is rounding or drift.
        bool afterGap = fromPts - _audioNextTimestamp > _audioDecoder.SampleRate / 10;
        _audioNowTimestamp = _audioSeek || afterGap ? fromPts : _audioNextTimestamp;
        _audioSeek = false;
        _audioSilenceStart = long.MaxValue;
        _audioNextTimestamp = _audioNowTimestamp + _currentAudioFrame.NbSamples;
    }

    // The sample at the time, or null for a time an int sample position cannot address, as a crafted PTS gives.
    internal static long? SamplePosition(double seconds, int sampleRate)
    {
        double sample = Math.Round(seconds * sampleRate);
        return Math.Abs(sample) <= int.MaxValue ? (long)sample : null;
    }

    // Sample 0 is the container start; WAV gives none, and its timestamps start at 0.
    private long AudioOriginTime => _demuxer!.StartTime == ffmpeg.AV_NOPTS_VALUE ? 0 : _demuxer.StartTime;

    // Frame 0 is the container start; containers with AV_NOPTS_VALUE start time begin at 0.
    private long VideoOriginTime => _demuxer!.StartTime == ffmpeg.AV_NOPTS_VALUE ? 0 : _demuxer.StartTime;

    private unsafe void SeekAudio(long sample_pos)
    {
        if (_demuxer == null || _audioDecoder == null) return;

        long timestamp = sample_pos * 1000000 / _audioDecoder.SampleRate + AudioOriginTime;
        (_deinterlaceAudioDemuxer ?? _demuxer).Seek(timestamp, -1);
        if (UsesSharedDemuxer)
            _needsExactSeek = true;
        _needsAudioSeek = false;
        ffmpeg.avcodec_flush_buffers(_audioDecoder);
        DiscardPendingAudioPacket();
        _sampleConverter?.Reset();
        _currentAudioFrameConverted = false;
        _currentAudioFrame?.Unref();
        _audioNowTimestamp = 0;
        _audioNextTimestamp = 0;
        _audioSilenceStart = long.MaxValue;
        _audioSeek = true;

        while (GrabAudio() && _audioNextTimestamp < sample_pos)
        {
        }

        if (_currentAudioFrame?.NbSamples > 0 && _audioNowTimestamp > sample_pos)
            _audioSilenceStart = sample_pos;
    }

    private static bool IsUsableVideoFrame([NotNullWhen(true)] MediaFrame? frame)
        => frame != null && FFmpegFrameValidation.IsUsableVideoFrame(frame.Format, frame.Width, frame.Height);

    // The decoded frame takes the screen, and the frame after it decodes into the buffers the previous one held.
    private unsafe bool AdvanceVideo()
    {
        if (_isHWDecoding)
            (_shownVideoFrame, _swVideoFrame) = (_swVideoFrame, _shownVideoFrame);
        else
            (_shownVideoFrame, _currentVideoFrame) = (_currentVideoFrame, _shownVideoFrame);
        _shownFrameNumber = _videoNowFrame;

        if (GrabVideo())
            return true;

        // The last frame stays on screen until it ends, and at least for its own number.
        _videoEnded = true;
        long shownPts = GetInputPts(_shownVideoFrame!);
        long shownEnd = shownPts != ffmpeg.AV_NOPTS_VALUE && _shownVideoFrame!.Duration > 0
            ? GetVideoFrameNumber(shownPts + _shownVideoFrame.Duration)
            : _shownFrameNumber + 1;
        _videoNowFrame = Math.Max(_shownFrameNumber + 1, shownEnd);
        return false;
    }

    private bool GrabVideo()
    {
        if (_videoProbeFrames?.TryDequeue(out var probed) == true)
        {
            MoveVideoFrame(probed, ActiveVideoFrame!);
            probed.Dispose();
            _videoNowFrame = GetNowFrame();
            return true;
        }

        return DecodeNextVideoFrame();
    }

    private bool DecodeNextVideoFrame()
    {
        if (_demuxer == null || _videoDecoder == null || _packet == null || _videoStream == null)
            return false;

        if (DecodePendingVideoPacket())
        {
            _videoNowFrame = GetNowFrame();
            return true;
        }

        foreach (var packet in _demuxer.ReadPackets(_packet))
        {
            if (packet.StreamIndex == _videoStream.Index)
            {
                if (DecodeVideoPacket(packet) || DecodePendingVideoPacket())
                {
                    _videoNowFrame = GetNowFrame();
                    return true;
                }
            }
            else if (UsesSharedDemuxer && packet.StreamIndex == _audioStream!.Index)
            {
                _needsAudioSeek = true;
            }
        }

        // フラッシュ：残りのフレームを取り出す
        if (DecodeVideoPacket(null))
        {
            _videoNowFrame = GetNowFrame();
            return true;
        }

        return false;
    }

    // Unlike MediaDecoder.DecodePacket, keeps a packet that avcodec_send_packet rejects with EAGAIN so it can be
    // resent instead of lost when the demuxer reuses its buffer, and copies hardware frame props after the transfer.
    private unsafe bool DecodeVideoPacket(MediaPacket? packet)
    {
        // A seek only needs reference pictures before its target. A packet that presents before a frame
        // already decoded in full, whose number is still at most the target, never reaches the screen.
        // Packet durations cannot tell this: they are decode order intervals, which differ from the
        // presentation intervals around a frame rate change. Decode normally when timestamps are unknown.
        // FFmpeg captures skip_frame per packet.
        bool superseded = _videoDiscardBefore != long.MinValue
            && packet != null && packet.Pts != ffmpeg.AV_NOPTS_VALUE
            && packet.Pts < _videoDecodedPts && GetVideoFrameNumber(_videoDecodedPts) <= _videoDiscardBefore;
        _videoDecoder!.SkipFrame = _keyframesOnly ? AVDiscard.AVDISCARD_NONKEY
            : superseded ? AVDiscard.AVDISCARD_NONREF : AVDiscard.AVDISCARD_DEFAULT;
        int ret = _videoDecoder!.SendPacket(packet);
        if (ret >= 0 && !superseded && packet != null && packet.Pts != ffmpeg.AV_NOPTS_VALUE)
            _videoDecodedPts = Math.Max(_videoDecodedPts, packet.Pts);
        if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) && packet != null)
        {
            KeepPendingVideoPacket(packet);
        }
        else
        {
            if (packet != null && ReferenceEquals(packet, _pendingVideoPacket))
                DiscardPendingVideoPacket();

            if (ret < 0 && ret != ffmpeg.AVERROR(ffmpeg.EAGAIN) && ret != ffmpeg.AVERROR_EOF)
                ret.ThrowIfError();
        }

        // Like DecodePacket, a receive error ends this packet without throwing.
        if (_videoDecoder.ReceiveFrame(_currentVideoFrame) < 0)
            return false;

        if (_isHWDecoding)
            TransferHardwareFrame(_currentVideoFrame!, _swVideoFrame!);

        return true;
    }

    // Resends the rejected packet before anything read after it. Receiving the pending output makes the
    // decoder accept the resend, so a second attempt only fails if the decoder breaks that contract.
    private bool DecodePendingVideoPacket()
    {
        for (int attempt = 0; _hasPendingVideoPacket && attempt < 2; attempt++)
        {
            if (DecodeVideoPacket(_pendingVideoPacket))
                return true;
        }

        DiscardPendingVideoPacket();
        return false;
    }

    private unsafe void KeepPendingVideoPacket(MediaPacket packet)
    {
        if (!ReferenceEquals(packet, _pendingVideoPacket))
        {
            _pendingVideoPacket ??= new MediaPacket();
            _pendingVideoPacket.Unref();
            ffmpeg.av_packet_ref(_pendingVideoPacket, packet).ThrowIfError();
        }

        _hasPendingVideoPacket = true;
    }

    private void DiscardPendingVideoPacket()
    {
        _pendingVideoPacket?.Unref();
        _hasPendingVideoPacket = false;
    }

    private static unsafe void TransferHardwareFrame(AVFrame* hwFrame, AVFrame* swFrame)
    {
        if (hwFrame->hw_frames_ctx == null)
        {
            // The decoder produced a software frame despite the device context.
            ffmpeg.av_frame_unref(swFrame);
            ffmpeg.av_frame_ref(swFrame, hwFrame).ThrowIfError();
            return;
        }

        // Downloading into the previous frame's buffers avoids a full-frame allocation per decode, which is
        // only valid while nothing else references them and the downloaded geometry is unchanged.
        var framesContext = (AVHWFramesContext*)hwFrame->hw_frames_ctx->data;
        if (swFrame->buf[0] != null
            && (ffmpeg.av_frame_is_writable(swFrame) == 0
                || swFrame->width != hwFrame->width
                || swFrame->height != hwFrame->height
                || (AVPixelFormat)swFrame->format != framesContext->sw_format))
        {
            ffmpeg.av_frame_unref(swFrame);
        }

        ffmpeg.av_frame_side_data_free(&swFrame->side_data, &swFrame->nb_side_data);
        ffmpeg.av_dict_free(&swFrame->metadata);

        ffmpeg.av_hwframe_transfer_data(swFrame, hwFrame, 0).ThrowIfError();
        ffmpeg.av_frame_copy_props(swFrame, hwFrame).ThrowIfError();
    }

    // Both video seek paths run this right after moving the demuxer.
    private unsafe void ResetVideoDecoder()
    {
        ffmpeg.avcodec_flush_buffers(_videoDecoder);
        ClearVideoProbeFrames();
        DiscardPendingVideoPacket();
        _videoDecodedPts = long.MinValue;
    }

    private unsafe void SeekVideo(long frame)
    {
        if (_demuxer == null || _videoDecoder == null) return;

        void SeekOnly(long targetFrame)
        {
            long timestamp = ComputeVideoSeekTimestamp(targetFrame, VideoOriginTime, _videoAvgFrameRateDouble);
            _demuxer.Seek(timestamp, -1);
            if (UsesSharedDemuxer)
                _needsAudioSeek = true;
            ResetVideoDecoder();
            _shownVideoFrame!.Unref();
            _shownFrameNumber = long.MinValue;
            _videoEnded = false;
            GrabVideo();
        }

        _videoDiscardBefore = frame;
        try
        {
            SeekOnly(frame);
            // 移動先が目的地より進んでいることがあるためその場合は戻る
            long f = frame - (_videoNowFrame - frame) - 3;
            while (_videoNowFrame > frame)
            {
                if (f < 0) f = 0;
                SeekOnly(f);
                if (f == 0) break;
                f -= 30;
            }

            // The last frame that starts by the target takes the screen, or the first one when none does.
            if (IsUsableVideoFrame(ActiveVideoFrame))
            {
                while (AdvanceVideo() && _videoNowFrame <= frame)
                {
                }
            }
        }
        finally
        {
            _videoDiscardBefore = long.MinValue;
            _videoDecoder.SkipFrame = AVDiscard.AVDISCARD_DEFAULT;
        }
    }

    // Counts from the container start, like the seek target in SeekVideo.
    private unsafe long GetNowFrame()
    {
        var frame = ActiveVideoFrame;
        if (frame == null || _demuxer == null) return 0;
        long pts = GetInputPts(frame);
        if (pts == ffmpeg.AV_NOPTS_VALUE)
            return _shownFrameNumber >= 0 ? _shownFrameNumber + 1 : 0;
        return GetVideoFrameNumber(pts);
    }

    private long GetVideoFrameNumber(long pts)
        => ComputeVideoFrameNumber(pts, VideoOriginTime, _videoTimeBaseDouble, _videoAvgFrameRateDouble);

    internal static long ComputeVideoFrameNumber(long pts, long originTime, double timeBase, double avgFrameRate)
    {
        if (pts == ffmpeg.AV_NOPTS_VALUE)
            return 0;

        long origin = originTime == ffmpeg.AV_NOPTS_VALUE ? 0 : originTime;
        double seconds = pts * timeBase - origin / (double)ffmpeg.AV_TIME_BASE;
        return (long)(seconds * avgFrameRate + 0.5);
    }

    internal static long ComputeVideoSeekTimestamp(long targetFrame, long originTime, double avgFrameRate)
    {
        long origin = originTime == ffmpeg.AV_NOPTS_VALUE ? 0 : originTime;
        return (long)Math.Round(targetFrame * (double)ffmpeg.AV_TIME_BASE / avgFrameRate,
            MidpointRounding.AwayFromZero) + origin;
    }

    // The frame number where the stream ends. The sample count also holds samples an edit list hides, and variable
    // frame rate media does not have one frame per number.
    private long GetVideoFrameCount()
    {
        if (_videoStream!.StartTime == ffmpeg.AV_NOPTS_VALUE || _videoStream.Duration <= 0)
            return _firstVideoFrame + _videoStream.NbFrames;

        return GetVideoFrameNumber(_videoStream.StartTime + _videoStream.Duration);
    }

    private void ConfigureVideoStream()
    {
        if (!_hasVideo || _videoStream == null) return;

        AVHWDeviceType? hwDeviceType = HardwareAcceleration.ToHWDeviceType((int)Settings.Acceleration.Value);

        try
        {
            // デコーダー作成
            _videoDecoder = MediaDecoder.CreateDecoder(
                _videoStream.CodecparRef,
                ctx =>
                {
                    ApplyThreadCount(ctx);

                    if (Settings.Acceleration.Value != FFmpegDecodingSettings.AccelerationOptions.Software)
                    {
                        try
                        {
                            // 1のとき成功
                            int result = ctx.InitHWDeviceContext(hwDeviceType);
                            _isHWDecoding = result != 0;
                        }
                        catch
                        {
                            _logger.LogWarning(
                                "Failed to initialize HW device context, falling back to software decoding");
                            _isHWDecoding = false;
                        }
                    }
                });
        }
        catch
        {
            _logger.LogError("Failed to create video decoder");
            _hasVideo = false;
            return;
        }

        if (_videoDecoder == null)
        {
            _hasVideo = false;
            return;
        }

        // フレーム初期化
        _currentVideoFrame = new MediaFrame();
        _shownVideoFrame = new MediaFrame();
        if (_isHWDecoding)
        {
            _swVideoFrame = new MediaFrame();
        }

        // TimeBase計算
        _videoTimeBaseDouble = ffmpeg.av_q2d(_videoStream.TimeBase);
        _videoAvgFrameRateDouble = ffmpeg.av_q2d(_videoStream.AvgFrameRate);
    }

    private void ApplyThreadCount(MediaCodecContext ctx)
    {
        if (Settings.ThreadCount.Value != 0)
        {
            ctx.ThreadCount = Math.Min(
                Environment.ProcessorCount,
                Settings.ThreadCount.Value > 0 ? Settings.ThreadCount.Value : AutoThreadCountLimit);
        }
        else
        {
            ctx.ThreadCount = 0;
        }
    }

    private void ConfigureAudioStream()
    {
        if (!_hasAudio || _audioStream == null) return;

        try
        {
            // デコーダー作成
            _audioDecoder = MediaDecoder.CreateDecoder(
                _audioStream.CodecparRef,
                ctx =>
                {
                    ApplyThreadCount(ctx);
                    // Without it, FFmpeg keeps the PTS of a frame whose leading samples it skips (MP3 and Opus delay).
                    ctx.PktTimebase = _audioStream.TimeBase;
                });
        }
        catch
        {
            _logger.LogError("Failed to create audio decoder");
            _hasAudio = false;
            return;
        }

        if (_audioDecoder == null)
        {
            _hasAudio = false;
            return;
        }

        _audioOutputLayout = GetOutputLayout(_audioDecoder.ChLayout);

        // フレーム初期化
        _currentAudioFrame = new MediaFrame();
        // The first frame takes its position from the PTS, as after a seek.
        _audioSeek = true;
    }

    private unsafe VideoColorTags GetPacketColorSpace(out bool hasIccProfile)
    {
        AVCodecParameters* codec = _videoStream!.Codecpar;
        VideoColorTags tags = ColorSpaceHelper.ReadTags(codec);
        _isHdr = BitmapColorSpaceMapping.IsHdrTransfer(tags.Transfer);

        AVPacketSideData* psd = ffmpeg.av_packet_side_data_get(
            codec->coded_side_data,
            codec->nb_coded_side_data,
            AVPacketSideDataType.AV_PKT_DATA_ICC_PROFILE);
        if (psd != null)
        {
            _colorspace = BitmapColorSpace.CreateIcc(new ReadOnlySpan<byte>(psd->data, (int)psd->size));
        }
        hasIccProfile = _colorspace != null;

        _colorspace ??= _isHdr
            ? BitmapColorSpaceMapping.BuildHdrColorSpace(tags.Transfer, tags.Primaries)
            : BitmapColorSpaceMapping.BuildTargetColorSpace(tags.Transfer, tags.Primaries);

        _logger.LogInformation("Video color space: {ColorSpace} ({Hdr})", _colorspace, _isHdr ? "HDR" : "SDR");
        return tags;
    }
}

public struct VideoFrameInfo
{
    public int Width;
    public int Height;
    public int BytesPerPixel;
    public BitmapColorSpace ColorSpace;
    public int DataLength;
}

public struct AudioFrameInfo
{
    public int SampleRate;
    public int NumChannels;
    public int NumSamples;
    public int DataLength;
}
