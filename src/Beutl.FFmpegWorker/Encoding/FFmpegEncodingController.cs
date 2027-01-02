using System.Runtime.ExceptionServices;
using Beutl.Audio;
using Beutl.Extensibility;
using Beutl.Logging;
using Beutl.Media;
using FFmpeg.AutoGen.Abstractions;
using FFmpegSharp;
using Microsoft.Extensions.Logging;

namespace Beutl.FFmpegWorker.Encoding;

public class FFmpegEncodingController(string outputFile, FFmpegEncodingSettings settings)
    : EncodingController(outputFile)
{
    private readonly ILogger _logger = Log.CreateLogger<FFmpegEncodingController>();
    private readonly List<string> _warnings = [];

    private bool _isHdr;
    // The video keeps the alpha of its frames, which is then apart from the colors, as in the files that Beutl reads.
    private bool _hasAlpha;
    // FFmpeg gets the frames with 16 bits a channel. An 8 bit format with alpha gets them as it stores them, so that a lossless
    // one loses nothing.
    private bool _isDeep;
    private BitmapColorSpace? _targetColorSpace;
    private MediaFilterGraph? _filterGraph;
    private MediaFilterContext? _bufferSrcCtx;
    private MediaFilterContext? _bufferSinkCtx;
    private MediaFrame? _videoFilterOutputFrame;
    private MediaPacket? _encodePacket;

    private class EncodeState
    {
        public long NextPts { get; set; }
        public long SourceSamplesRead { get; set; }
        public bool SourceExhausted { get; set; }
    }

    public override FFmpegVideoEncoderSettings VideoSettings { get; } = new() { OutputFile = outputFile };

    public override FFmpegAudioEncoderSettings AudioSettings { get; } = new() { OutputFile = outputFile };

    internal bool VideoOnly { get; init; }

    internal bool RejectUnknownOptions { get; set; }

    internal string? PixelFormatName { get; set; }

    internal Dictionary<string, string> ContainerOptions { get; set; } = [];

    // The video options the caller named itself. With RejectUnknownOptions only these must be known to the encoder;
    // defaults it did not name, such as crf for an encoder without one, are left out instead.
    internal IReadOnlyCollection<string> ExplicitVideoOptions { get; set; } = [];

    // What the file was written with, after defaults were filled in and the level raised.
    internal IReadOnlyDictionary<string, string>? WrittenVideoOptions { get; private set; }

    internal string? ColorPrimariesName { get; private set; }

    internal string? ColorTransferName { get; private set; }

    internal string? ColorMatrixName { get; private set; }

    internal string? ColorRangeName { get; private set; }

    internal IReadOnlyList<string> Warnings => _warnings;

    internal string? VideoCodecName { get; private set; }

    internal string? ResolvedPixelFormatName { get; private set; }

    internal string? AudioCodecName { get; private set; }

    internal int? AudioBitrate { get; private set; }

    private void AddWarning(string warning)
    {
        _warnings.Add(warning);
        _logger.LogWarning("{Warning}", warning);
    }

    private static unsafe bool HasAlpha(AVPixelFormat format)
        => format != AVPixelFormat.AV_PIX_FMT_PAL8 && (ffmpeg.av_pix_fmt_desc_get(format)->flags & ffmpeg.AV_PIX_FMT_FLAG_ALPHA) != 0;

    private static unsafe bool IsAbove8Bit(AVPixelFormat format) => ffmpeg.av_pix_fmt_desc_get(format)->comp[0].depth > 8;

    private void InitEncodeFilterGraph(MediaEncoder encoder)
    {
        _filterGraph = new MediaFilterGraph();

        var bufferSrc = new MediaFilter(MediaFilter.VideoSources.Buffer);
        var bufferSink = new MediaFilter(MediaFilter.VideoSinks.Buffersink);

        int width = VideoSettings.SourceSize.Value.Width;
        int height = VideoSettings.SourceSize.Value.Height;
        var srcPixFmt = _isDeep ? AVPixelFormat.AV_PIX_FMT_RGBA64LE : AVPixelFormat.AV_PIX_FMT_BGRA;
        var fps = VideoSettings.FrameRate.Value;
        // The bitmap is full-range RGB, even when the encoded output is limited-range YUV.
        _bufferSrcCtx = _filterGraph.AddVideoSrcFilter(
            bufferSrc, $"video_size={width}x{height}:pix_fmt={(int)srcPixFmt}"
                + $":time_base={fps.Denominator}/{fps.Numerator}:pixel_aspect=1/1"
                + $":frame_rate={fps.Numerator}/{fps.Denominator}:colorspace=gbr:range=pc");
        _bufferSinkCtx = _filterGraph.AddVideoSinkFilter(bufferSink, [encoder.PixFmt]);

        // An output of another aspect ratio gets the whole frame with black bars rather than a stretched one.
        (string scaleStr, string? padStr) = FrameFit.GetFilterArguments(
            VideoSettings.SourceSize.Value, VideoSettings.DestinationSize.Value);
        // Codec tags do not configure swscale. Use the same matrix/range for the pixels and the bitstream.
        scaleStr += $":in_range=pc:out_range={(int)encoder.ColorRange}";
        // swscale rejects matrices it cannot produce; those keep its default matrix, as before the tags were used.
        if (encoder.Colorspace != AVColorSpace.AVCOL_SPC_RGB && ffmpeg.sws_test_colorspace(encoder.Colorspace, 1) > 0)
            scaleStr += $":out_color_matrix={(int)encoder.Colorspace}";
        var scaleFilter = new MediaFilter("scale");
        var scaleCtx = _filterGraph.AddFilter(scaleFilter, scaleStr);

        var formatFilter = new MediaFilter("format");
        var formatStr = $"pix_fmts={ffmpeg.av_get_pix_fmt_name(encoder.PixFmt)}";
        var formatCtx = _filterGraph.AddFilter(formatFilter, formatStr);

        _bufferSrcCtx.LinkTo(0, scaleCtx);
        MediaFilterContext scaled = scaleCtx;
        if (padStr != null)
        {
            scaled = _filterGraph.AddFilter(new MediaFilter("pad"), padStr);
            scaleCtx.LinkTo(0, scaled);
        }

        // A GIF has 256 colors. Those of each frame are picked for it, as the palettes that FFmpeg has by itself show bands.
        if (encoder.PixFmt == AVPixelFormat.AV_PIX_FMT_PAL8)
        {
            var split = _filterGraph.AddFilter(new MediaFilter("split"), "outputs=2");
            var palette = _filterGraph.AddFilter(new MediaFilter("palettegen"), "stats_mode=single:reserve_transparent=0");
            var use = _filterGraph.AddFilter(new MediaFilter("paletteuse"), "new=1:dither=sierra2_4a");
            scaled.LinkTo(0, split);
            split.LinkTo(0, use, 0);
            split.LinkTo(1, palette);
            palette.LinkTo(0, use, 1);
            scaled = use;
        }

        scaled.LinkTo(0, formatCtx);
        formatCtx.LinkTo(0, _bufferSinkCtx);

        _filterGraph.Initialize();
    }

    private unsafe void ConfigureAudioStream(
        OutputFormat outFormat, MediaMuxer muxer,
        MediaFrame audioFrame, ISampleProvider sampleProvider, out MediaEncoder encoder, out MediaStream stream, out AudioResampler swr)
    {
        var codec = AudioSettings.Codec.Value.Equals(CodecRecord.Default)
            ? MediaCodec.FindEncoder(outFormat.AudioCodec)
            : MediaCodec.FindEncoder(AudioSettings.Codec.Value.Name);
        AudioCodecName = codec.Name;
        AVChannelLayout channelLayout = SelectChannelLayout(codec.GetChLayouts().ToArray(), AudioSettings.GetChannelLayout());
        bool retagsSevenPointOne = codec.Name == "aac" && IsSevenPointOne(channelLayout);
        // ADTS and MPEG-TS carry the channel configuration in a 3-bit field per frame, which cannot hold 12.
        if (retagsSevenPointOne && (outFormat.Flags & ffmpeg.AVFMT_GLOBALHEADER) == 0)
        {
            throw new InvalidOperationException(
                $"7.1 AAC cannot be written to {outFormat.Name}: its per-frame header cannot tag the channels as 7.1, "
                + "so players would place them as 7.1 (wide). Use MP4, MOV or MKV, or another codec such as PCM.");
        }

        int sampleRate = AudioSettings.SampleRate.Value;
        var format = (AVSampleFormat)AudioSettings.Format.Value;
        int bitRate = AudioSettings.Bitrate.Value;
        encoder = MediaEncoder.Create(codec, codecContext =>
        {
            int[] supportedSampleRates = codec.GetSupportedSamplerates().ToArray();
            var supportedFmts = codec.GetSampelFmts().ToArray();

            if (channelLayout.nb_channels <= 0)
                throw new InvalidOperationException("Channels must be greater than 0");
            if (bitRate < 0)
                throw new InvalidOperationException("Bitrate must be greater than 0");
            _logger.LogInformation("Supported sample rates: {Rates}", string.Join(", ", supportedSampleRates));
            _logger.LogInformation("Supported sample formats: {Formats}", string.Join(", ", supportedFmts));

            if (sampleRate <= 0)
            {
                sampleRate = supportedSampleRates.FirstOrDefault(44100);
            }
            else if (supportedSampleRates.Length > 0 && supportedSampleRates.All(i => i != sampleRate))
            {
                throw new InvalidOperationException(
                    $"Invalid sample rate.\nSupported sample rates: {string.Join(", ", supportedSampleRates)}");
            }

            if (format == AVSampleFormat.AV_SAMPLE_FMT_NONE)
            {
                format = supportedFmts.FirstOrDefault(AVSampleFormat.AV_SAMPLE_FMT_S16);
            }
            else if (supportedFmts.Length > 0 && supportedFmts.All(i => i != format))
            {
                throw new InvalidOperationException(
                    $"Invalid sample format.\nSupported sample formats: {string.Join(", ", supportedFmts.Cast<FFmpegAudioEncoderSettings.AudioFormat>())}");
            }

            var layouts = codec.GetChLayouts().ToArray();
            if (layouts.Length > 0
                && layouts.All(i => !i.IsContentEqual(channelLayout)))
            {
                throw new InvalidOperationException("Invalid channel layout");
            }

            codecContext.SampleRate = sampleRate;
            codecContext.ChLayout = channelLayout;
            codecContext.SampleFmt = format;
            codecContext.BitRate = bitRate;
            codecContext.TimeBase = new AVRational { num = 1, den = sampleRate };
            codecContext.ThreadCount = ResolveThreadCount(settings.ThreadCount.Value);

            if ((outFormat.Flags & ffmpeg.AVFMT_GLOBALHEADER) != 0)
            {
                codecContext.Flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
            }
        });
        AudioBitrate = (int)encoder.BitRate;
        stream = muxer.AddStream(encoder);
        if (retagsSevenPointOne)
        {
            RetagSevenPointOne(new Span<byte>(stream.Codecpar->extradata, stream.Codecpar->extradata_size));
        }

        int nbsamples = (codec.Capabilities & ffmpeg.AV_CODEC_CAP_VARIABLE_FRAME_SIZE) != 0
            ? 10000
            : encoder.FrameSize;

        // Packed input also supports more than AVFrame.data's eight planes.
        AVChannelLayout srcLayout = ToNativeLayout(sampleProvider.ChannelLayout);
        int srcSampleRate = sampleProvider.SampleRate > 0
            ? checked((int)sampleProvider.SampleRate)
            : encoder.SampleRate;
        audioFrame.ChLayout = srcLayout;
        audioFrame.NbSamples = nbsamples;
        audioFrame.Format = (int)AVSampleFormat.AV_SAMPLE_FMT_FLT;
        audioFrame.SampleRate = srcSampleRate;
        audioFrame.AllocateBuffer();

        // dst: the encoder's format, which resolves Auto (AV_SAMPLE_FMT_NONE) to one the codec supports
        swr = new AudioResampler(
            srcLayout, srcSampleRate, AVSampleFormat.AV_SAMPLE_FMT_FLT,
            encoder.ChLayout, encoder.SampleRate, encoder.SampleFmt,
            nbsamples);
    }

    internal static AVChannelLayout SelectChannelLayout(AVChannelLayout[] layouts, AudioChannelLayout requested)
    {
        foreach (AVChannelLayout layout in layouts)
        {
            if (requested.HasPositions && layout.order == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE
                && layout.u.mask == (uint)requested.Speakers)
                return layout;
        }

        foreach (AVChannelLayout layout in layouts)
        {
            if (layout.nb_channels == requested.ChannelCount)
                return layout;
        }

        return ToNativeLayout(requested);
    }

    private static bool IsSevenPointOne(AVChannelLayout layout) =>
        layout.order == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE && layout.u.mask == (ulong)AudioChannelLayout.Surround71.Speakers;

    // FFmpeg 8's AAC encoder tags 7.1 with channel configuration 7, which ISO 14496-3 defines as 7.1 (wide):
    // CoreAudio and AVFoundation then play FL/FR from Lc/Rc and the side pair from L/R (#3798). Configuration 12
    // (C, L/R, Ls/Rs, Lrs/Rrs, LFE) has the same elements in the same order, so only the AudioSpecificConfig changes.
    // FFmpeg 9 writes 12 itself and is left as it is.
    internal static bool RetagSevenPointOne(Span<byte> audioSpecificConfig)
    {
        // audioObjectType (5 bits, 6 more when escaped), samplingFrequencyIndex (4 bits, 24 more when explicit)
        int bit = (audioSpecificConfig.Length > 0 && audioSpecificConfig[0] >> 3 == 31) ? 11 : 5;
        if (audioSpecificConfig.Length * 8 >= bit + 4 && ReadBits(audioSpecificConfig, bit, 4) == 15)
            bit += 24;
        bit += 4;

        if (audioSpecificConfig.Length * 8 < bit + 4 || ReadBits(audioSpecificConfig, bit, 4) != 7)
            return false;

        WriteBits(audioSpecificConfig, bit, 4, 12);
        return true;
    }

    private static int ReadBits(ReadOnlySpan<byte> data, int bit, int count)
    {
        int value = 0;
        for (int i = bit; i < bit + count; i++)
            value = (value << 1) | ((data[i / 8] >> (7 - i % 8)) & 1);
        return value;
    }

    private static void WriteBits(Span<byte> data, int bit, int count, int value)
    {
        for (int i = 0; i < count; i++)
        {
            int pos = bit + i;
            int mask = 1 << (7 - pos % 8);
            data[pos / 8] = (byte)(((value >> (count - 1 - i)) & 1) != 0 ? data[pos / 8] | mask : data[pos / 8] & ~mask);
        }
    }

    private static AVChannelLayout ToNativeLayout(AudioChannelLayout layout) => layout.HasPositions
        ? new AVChannelLayout
        {
            order = AVChannelOrder.AV_CHANNEL_ORDER_NATIVE,
            nb_channels = layout.ChannelCount,
            u = new AVChannelLayout_u { mask = (uint)layout.Speakers },
        }
        : new AVChannelLayout { order = AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC, nb_channels = layout.ChannelCount };

    // Legacy settings also contain level=4.0. Keep filtering these defaults to the H.264 encoders that parse them (#3434).
    private static bool IsH264Default(AdditionalOption option) =>
        (option.Name.Value, option.Value.Value) is ("profile", "high") or ("preset", "medium") or ("level", "4.0");

    // The options the encoder is opened with: the ones the user set as they are, and the H.264 defaults it takes.
    internal static KeyValuePair<string, string>[] SelectVideoOptions(
        MediaCodec codec, IEnumerable<AdditionalOption> options, IReadOnlyCollection<string>? explicitNames = null)
    {
        bool isH264 = codec.Id == AVCodecID.AV_CODEC_ID_H264;
        var named = new HashSet<string>(explicitNames ?? [], StringComparer.OrdinalIgnoreCase);
        // An option the caller named is kept, even one that looks like an H.264 default, so a strict check can judge it.
        return options
            .Where(item => !string.IsNullOrWhiteSpace(item.Name.Value))
            .Where(item => named.Contains(item.Name.Value)
                           || !IsH264Default(item)
                           || (isH264 && ParsesOption(codec, item.Name.Value, item.Value.Value)))
            .Select(item => new KeyValuePair<string, string>(item.Name.Value, item.Value.Value))
            .ToArray();
    }

    // Whether codec parses value for name as avcodec_open2 would, on a context that is never opened.
    private static unsafe bool ParsesOption(MediaCodec codec, string name, string value)
    {
        AVCodecContext* context = ffmpeg.avcodec_alloc_context3(codec);
        if (context == null) return false;
        try
        {
            return ffmpeg.av_opt_set(context, name, value, ffmpeg.AV_OPT_SEARCH_CHILDREN) >= 0;
        }
        finally
        {
            ffmpeg.avcodec_free_context(&context);
        }
    }

    private static unsafe (List<string> Unknown, List<(string Name, string Value)> Invalid) CheckVideoOptions(
        MediaCodec codec, IEnumerable<KeyValuePair<string, string>> options)
    {
        var unknown = new List<string>();
        var invalid = new List<(string Name, string Value)>();
        AVCodecContext* context = ffmpeg.avcodec_alloc_context3(codec);
        if (context == null)
            throw new InvalidOperationException($"Could not allocate a codec context for {codec.Name}.");
        try
        {
            foreach ((string name, string value) in options)
            {
                int result = ffmpeg.av_opt_set(context, name, value, ffmpeg.AV_OPT_SEARCH_CHILDREN);
                if (result == ffmpeg.AVERROR_OPTION_NOT_FOUND)
                    unknown.Add(name);
                else if (result < 0)
                    invalid.Add((name, value));
            }
        }
        finally
        {
            ffmpeg.avcodec_free_context(&context);
        }

        return (unknown, invalid);
    }

    private unsafe void ConfigureVideoStream(
        OutputFormat outFormat, MediaMuxer muxer,
        MediaFrame videoFrame, out MediaEncoder encoder, out MediaStream stream)
    {
        // A GIF has one codec, with colors of its own. What was set for another file stays aside.
        bool isGif = outFormat.VideoCodec == AVCodecID.AV_CODEC_ID_GIF;
        var codec = isGif || VideoSettings.Codec.Value.Equals(CodecRecord.Default)
            ? MediaCodec.FindEncoder(outFormat.VideoCodec)
            : MediaCodec.FindEncoder(VideoSettings.Codec.Value.Name);
        VideoCodecName = codec.Name;
        int width = VideoSettings.DestinationSize.Value.Width;
        int height = VideoSettings.DestinationSize.Value.Height;
        var fps = VideoSettings.FrameRate.Value;
        var format = isGif ? AVPixelFormat.AV_PIX_FMT_PAL8 : (AVPixelFormat)VideoSettings.Format.Value;
        if (!string.IsNullOrWhiteSpace(PixelFormatName))
        {
            format = ffmpeg.av_get_pix_fmt(PixelFormatName);
            if (format == AVPixelFormat.AV_PIX_FMT_NONE)
                throw new InvalidOperationException($"Unknown pixel format '{PixelFormatName}'.");
        }
        int bitRate = VideoSettings.Bitrate.Value;
        var selectedOptions = SelectVideoOptions(codec, VideoSettings.Options.Value, ExplicitVideoOptions);
        if (H264Level.RaiseIfNeeded(codec.Id, selectedOptions, VideoSettings.DestinationSize.Value, fps) is { } warning)
        {
            AddWarning(warning);
        }

        if (RejectUnknownOptions || isGif)
        {
            (List<string> unknown, List<(string Name, string Value)> invalid) =
                CheckVideoOptions(codec, selectedOptions);
            var explicitNames = new HashSet<string>(ExplicitVideoOptions, StringComparer.OrdinalIgnoreCase);
            var droppedDefaults = new HashSet<string>(
                unknown.Concat(invalid.Select(option => option.Name)).Where(name => !explicitNames.Contains(name)),
                StringComparer.Ordinal);
            if (droppedDefaults.Count > 0)
            {
                selectedOptions = [.. selectedOptions.Where(option => !droppedDefaults.Contains(option.Key))];
                unknown = [.. unknown.Where(explicitNames.Contains)];
                invalid = [.. invalid.Where(option => explicitNames.Contains(option.Name))];
            }

            if (RejectUnknownOptions && unknown.Count > 0)
            {
                throw new InvalidOperationException(
                    $"The {codec.Name} encoder does not know the option(s): {string.Join(", ", unknown.Distinct(StringComparer.Ordinal))}.");
            }

            if (RejectUnknownOptions && invalid.Count > 0)
            {
                throw new InvalidOperationException(string.Join(
                    " ",
                    invalid.Select(option =>
                        $"The {codec.Name} encoder cannot use '{option.Value}' for '{option.Name}'.")));
            }
        }

        var options = new MediaDictionary(selectedOptions);

        encoder = MediaEncoder.Create(codec, codecContext =>
        {
            var supportedPixelFmts = codec.GetPixelFmts().ToArray();

            if (width <= 0 || height <= 0 || fps.ToDouble() <= 0 || bitRate < 0)
                throw new InvalidOperationException("Invalid video settings");
            if (!supportedPixelFmts.Any())
                throw new InvalidOperationException("Invalid video codec");

            if (format == AVPixelFormat.AV_PIX_FMT_NONE)
                format = supportedPixelFmts.First(i => ffmpeg.sws_isSupportedInput(i) != 0);
            else if (supportedPixelFmts.All(i => i != format))
                throw new InvalidOperationException(
                    $"Invalid pixel format.\nSupported pixel formats: {string.Join(", ", supportedPixelFmts)}");
            codecContext.Width = width;
            codecContext.Height = height;
            codecContext.TimeBase =
                new AVRational { num = (int)fps.Denominator, den = (int)fps.Numerator };
            codecContext.Framerate =
                new AVRational { num = (int)fps.Numerator, den = (int)fps.Denominator };
            codecContext.PixFmt = format;
            codecContext.BitRate = bitRate;
            codecContext.GopSize = VideoSettings.KeyframeRate.Value;
            codecContext.ThreadCount = ResolveThreadCount(settings.ThreadCount.Value);

            ConfigureVideoColor(codecContext, outFormat);

            var hwType = HardwareAcceleration.ToHWDeviceType((int)settings.Acceleration.Value);
            codecContext.InitHWDeviceContext(hwType);

            if ((outFormat.Flags & ffmpeg.AVFMT_GLOBALHEADER) != 0)
            {
                codecContext.Flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
            }
        }, options);
        // Read once the encoder is open: an encoder option such as color_primaries is applied then.
        ColorPrimariesName = ffmpeg.av_color_primaries_name(encoder.ColorPrimaries);
        ColorTransferName = ffmpeg.av_color_transfer_name(encoder.ColorTrc);
        ColorMatrixName = ffmpeg.av_color_space_name(encoder.Colorspace);
        ColorRangeName = ffmpeg.av_color_range_name(encoder.ColorRange);
        // FFmpeg leaves the options the encoder did not take in the dictionary; only the rest were written.
        var leftover = new HashSet<string>(options.Keys, StringComparer.Ordinal);
        WrittenVideoOptions = selectedOptions.Where(option => !leftover.Contains(option.Key))
            .GroupBy(option => option.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Value, StringComparer.Ordinal);
        if (!RejectUnknownOptions)
        {
            string[] ignored = [.. leftover.Order(StringComparer.Ordinal)];
            if (ignored.Length > 0)
            {
                AddWarning(
                    $"The {codec.Name} encoder does not know the option(s): {string.Join(", ", ignored)}.");
            }
        }
        ResolvedPixelFormatName = ffmpeg.av_get_pix_fmt_name(encoder.PixFmt);
        stream = muxer.AddStream(encoder);

        // Apple QuickTime requires 'hvc1' sample entry type for HEVC playback
        if (stream.Codecpar->codec_id == AVCodecID.AV_CODEC_ID_HEVC)
        {
            // MKTAG('h','v','c','1')
            stream.Codecpar->codec_tag = 0x31637668;
        }

        _isHdr = ColorSpaceHelper.IsHdrTransfer(encoder.ColorTrc);
        _hasAlpha = HasAlpha(encoder.PixFmt);
        _isDeep = _isHdr || (_hasAlpha && IsAbove8Bit(encoder.PixFmt));
        _targetColorSpace = _isHdr
            ? ColorSpaceHelper.BuildHdrColorSpace(encoder.ColorTrc, encoder.ColorPrimaries)
            : ColorSpaceHelper.BuildTargetColorSpace(encoder.ColorTrc, encoder.ColorPrimaries);

        InitEncodeFilterGraph(encoder);

        videoFrame.Width = VideoSettings.SourceSize.Value.Width;
        videoFrame.Height = VideoSettings.SourceSize.Value.Height;
        videoFrame.Format = _isDeep
            ? (int)AVPixelFormat.AV_PIX_FMT_RGBA64LE
            : (int)AVPixelFormat.AV_PIX_FMT_BGRA;
        videoFrame.ColorPrimaries = encoder.ColorPrimaries;
        videoFrame.ColorTrc = encoder.ColorTrc;
        videoFrame.Colorspace = AVColorSpace.AVCOL_SPC_RGB;
        videoFrame.ColorRange = AVColorRange.AVCOL_RANGE_JPEG;
        videoFrame.AllocateBuffer();
    }

    private unsafe void ConfigureVideoColor(MediaCodecContext context, OutputFormat format)
    {
        // A GIF is sRGB, whatever was set for another file.
        if (context.CodecId != AVCodecID.AV_CODEC_ID_GIF)
        {
            context.ColorTrc = (AVColorTransferCharacteristic)(int)VideoSettings.ColorTrc.Value;
            context.ColorPrimaries = (AVColorPrimaries)(int)VideoSettings.ColorPrimaries.Value;
            context.Colorspace = (AVColorSpace)(int)VideoSettings.ColorSpace.Value;
            context.ColorRange = (AVColorRange)(int)VideoSettings.ColorRange.Value;
        }

        // The bitmap color-space mapper falls back to sRGB for unsupported logarithmic curves.
        if (context.ColorTrc is AVColorTransferCharacteristic.AVCOL_TRC_LOG or AVColorTransferCharacteristic.AVCOL_TRC_LOG_SQRT)
            context.ColorTrc = AVColorTransferCharacteristic.AVCOL_TRC_IEC61966_2_1;
        bool hdr = ColorSpaceHelper.IsHdrTransfer(context.ColorTrc);
        bool rgb = (ffmpeg.av_pix_fmt_desc_get(context.PixFmt)->flags & (ffmpeg.AV_PIX_FMT_FLAG_RGB | ffmpeg.AV_PIX_FMT_FLAG_PAL)) != 0;
        VideoColorTarget target = rgb ? VideoColorTarget.Rgb
            // Every JPEG-family codec follows JFIF, and the mjpeg decoders read them as BT.601.
            : context.CodecId is AVCodecID.AV_CODEC_ID_MJPEG or AVCodecID.AV_CODEC_ID_MJPEGB
                or AVCodecID.AV_CODEC_ID_AMV or AVCodecID.AV_CODEC_ID_LJPEG ? VideoColorTarget.Jpeg
            : context.PixFmt is AVPixelFormat.AV_PIX_FMT_YUVJ420P or AVPixelFormat.AV_PIX_FMT_YUVJ422P
                or AVPixelFormat.AV_PIX_FMT_YUVJ444P or AVPixelFormat.AV_PIX_FMT_YUVJ440P
                or AVPixelFormat.AV_PIX_FMT_YUVJ411P ? VideoColorTarget.FullRangeYCbCr
            : VideoColorTarget.YCbCr;
        VideoColorTags defaults = VideoColorDefaults.Get(target, hdr, RecordsColor(context.CodecId, format));

        // Resolve unspecified values at encode time so saved presets and all callers get the same defaults.
        if (context.ColorTrc == AVColorTransferCharacteristic.AVCOL_TRC_UNSPECIFIED)
            context.ColorTrc = ColorSpaceHelper.ToFFmpeg(defaults.Transfer);
        if (context.ColorPrimaries == AVColorPrimaries.AVCOL_PRI_UNSPECIFIED)
            context.ColorPrimaries = ColorSpaceHelper.ToFFmpeg(defaults.Primaries);
        if (context.Colorspace == AVColorSpace.AVCOL_SPC_UNSPECIFIED)
            context.Colorspace = ColorSpaceHelper.ToFFmpeg(defaults.Matrix);
        if (context.ColorRange == AVColorRange.AVCOL_RANGE_UNSPECIFIED)
            context.ColorRange = ColorSpaceHelper.ToFFmpeg(defaults.Range);
    }

    // Bitstreams with a colour description, or containers that store one for any codec.
    private static bool RecordsColor(AVCodecID codec, OutputFormat format)
        => codec is AVCodecID.AV_CODEC_ID_H264 or AVCodecID.AV_CODEC_ID_HEVC or AVCodecID.AV_CODEC_ID_VVC
            or AVCodecID.AV_CODEC_ID_AV1 or AVCodecID.AV_CODEC_ID_VP9 or AVCodecID.AV_CODEC_ID_MPEG2VIDEO
            or AVCodecID.AV_CODEC_ID_PRORES
            || format.Name is "mov" or "mp4" or "matroska" or "webm";

    public override async ValueTask Encode(IFrameProvider frameProvider, ISampleProvider sampleProvider,
        CancellationToken cancellationToken)
    {
        _warnings.Clear();
        bool encodeVideo = false, encodeAudio = false;
        OutputFormat outputFormat = GuessOutputFormat(OutputFile);
        // A muxer that writes through a stream has no URL, and movflags=+faststart reopens the file by its URL to move the
        // index to the front. Only an encode with container options opens the file by its path, and it does so buffered:
        // MediaMuxer.Create(path) opens it directly, and a packet over 256 KiB then fails with EIO.
        using FileStream? fs = ContainerOptions.Count == 0 ? File.Create(OutputFile) : null;
        using (var muxer = fs is null
            ? BufferedFileMuxer.Create(OutputFile, outputFormat)
            : MediaMuxer.Create(fs, outputFormat))
        using (var videoFrame = new MediaFrame())
        using (var audioFrame = new MediaFrame())
        {
            AudioResampler? swr = null;
            var outFormat = muxer.Format;
            _encodePacket = new MediaPacket();

            var encoders = new List<(MediaEncoder, MediaStream)>();
            (MediaEncoder Encoder, MediaStream Stream)? audioRef = null;
            (MediaEncoder Encoder, MediaStream Stream)? videoRef = null;
            bool headerWritten = false;
            bool encodeCompletedSuccessfully = false;
            try
            {
                if (!VideoOnly && outFormat.AudioCodec != AVCodecID.AV_CODEC_ID_NONE)
                {
                    ConfigureAudioStream(outFormat, muxer, audioFrame, sampleProvider, out var encoder, out var stream, out swr);
                    encoders.Add((encoder, stream));
                    audioRef = (encoder, stream);
                    encodeAudio = true;
                }

                // MP3 names PNG as its video codec for cover art, so the container alone does not decide this.
                if (outFormat.VideoCodec != AVCodecID.AV_CODEC_ID_NONE && frameProvider.FrameCount > 0)
                {
                    ConfigureVideoStream(outFormat, muxer, videoFrame, out var encoder, out var stream);
                    encoders.Add((encoder, stream));
                    videoRef = (encoder, stream);
                    encodeVideo = true;
                }

                muxer.DumpFormat();
                var headerOptions = new MediaDictionary(ContainerOptions);
                muxer.WriteHeader(headerOptions);
                if (headerOptions.Count > 0)
                {
                    string[] unknown = [.. headerOptions.Keys
                        .Distinct(StringComparer.Ordinal)
                        .Order(StringComparer.Ordinal)];
                    string message = $"The {outFormat.Name} muxer "
                        + (RejectUnknownOptions
                            ? $"does not know the option(s): {string.Join(", ", unknown)}."
                            : $"ignored the option(s): {string.Join(", ", unknown)}.");
                    if (RejectUnknownOptions)
                        throw new InvalidOperationException(message);
                    AddWarning(message);
                }
                headerWritten = true;

                var videoState = new EncodeState();
                var audioState = new EncodeState();
                while ((encodeVideo || encodeAudio) && !cancellationToken.IsCancellationRequested)
                {
                    if (encodeVideo &&
                        (!encodeAudio || ffmpeg.av_compare_ts(videoState.NextPts,
                            videoRef!.Value.Encoder.TimeBase,
                            audioState.NextPts, audioRef!.Value.Encoder.TimeBase) <= 0))
                    {
                        encodeVideo = await WriteVideoFrame(
                            muxer, videoRef!.Value.Encoder, videoRef!.Value.Stream, videoFrame, videoState, frameProvider);
                    }
                    else
                    {
                        encodeAudio = await WriteAudioFrame(
                            muxer, swr!, audioRef!.Value.Encoder, audioRef!.Value.Stream, audioFrame, audioState, sampleProvider);
                    }
                }

                // Report cancellation as OperationCanceledException, not success or a muxer error.
                cancellationToken.ThrowIfCancellationRequested();

                encodeCompletedSuccessfully = true;
            }
            finally
            {
                Exception? muxerFinalizationError = headerWritten ? FinalizeMuxer(muxer, encoders) : null;

                ReleaseEncodingResources(encoders, swr);

                // Surface muxer finalization failures to the caller so a truncated
                // output file is not reported as a successful encode. If the try
                // block already failed, let that original exception propagate
                // instead of overwriting it.
                if (encodeCompletedSuccessfully && muxerFinalizationError is not null)
                {
                    ExceptionDispatchInfo.Capture(muxerFinalizationError).Throw();
                }
            }
        }
    }

    private Exception? FinalizeMuxer(MediaMuxer muxer, List<(MediaEncoder, MediaStream)> encoders)
    {
        Exception? error = null;

        // An export that stopped early still holds frames inside its encoders, and only a flush returns them. Each encoder
        // flushes into its own stream, as the encode loop does when it runs to the end, which leaves nothing here.
        // MediaMuxer.FlushCodecs wrote every packet to stream 0 whichever encoder it came from, so a video encoder's
        // packets went to the audio stream of an MP4, where the muxer refused them, and it ignored each write's result.
        foreach ((MediaEncoder encoder, MediaStream stream) in encoders)
        {
            try
            {
                WriteFrame(muxer, encoder, stream, null, _encodePacket!);
            }
            catch (Exception ex)
            {
                // The other encoder and the trailer follow all the same: the partial file still needs its index.
                _logger.LogWarning(
                    ex, "Failed to flush the {MediaType} encoder of {OutputFile}.", encoder.CodecType, OutputFile);
                error ??= ex;
            }
        }

        try
        {
            muxer.WriteTrailer();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to finalize muxer output for {OutputFile}.", OutputFile);
            error ??= ex;
        }

        return error;
    }

    private void ReleaseEncodingResources(List<(MediaEncoder, MediaStream)> encoders, AudioResampler? swr)
    {
        foreach (var (encoder, _) in encoders)
        {
            DisposeQuietly(encoder, nameof(MediaEncoder));
        }
        DisposeQuietly(swr, nameof(AudioResampler));
        DisposeQuietly(_videoFilterOutputFrame, nameof(MediaFrame));
        DisposeQuietly(_encodePacket, nameof(MediaPacket));
        DisposeQuietly(_filterGraph, nameof(MediaFilterGraph));

        _videoFilterOutputFrame = null;
        _encodePacket = null;
        _filterGraph = null;
        _bufferSrcCtx = null;
        _bufferSinkCtx = null;
    }

    private void DisposeQuietly(IDisposable? disposable, string resourceName)
    {
        if (disposable is null) return;
        try
        {
            disposable.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to dispose {Resource} during FFmpeg encoding cleanup.", resourceName);
        }
    }

    private static unsafe OutputFormat GuessOutputFormat(string outputFile)
    {
        OutputFormat outputFormat = OutputFormat.GuessFormat(null, outputFile, null);
        // GuessFormat returns a wrapper even when the native format pointer is null.
        if ((AVOutputFormat*)outputFormat == null)
        {
            throw new InvalidOperationException(
                $"Could not determine FFmpeg output format from the file extension: {outputFile}");
        }

        return outputFormat;
    }

    private static async ValueTask<MediaFrame?> GetAudioFrame(MediaFrame frame, AudioResampler swr, EncodeState state,
        ISampleProvider sampleProvider)
    {
        if (!swr.NeedsResampling)
        {
            int remaining = (int)Math.Min(frame.NbSamples, sampleProvider.SampleCount - state.NextPts);
            if (remaining <= 0)
                return null;

            using var audio = await sampleProvider.ReadNextSamples(frame.NbSamples);
            if (audio is null)
                return null;

            if (audio.ChannelCount != frame.ChLayout.nb_channels)
                throw new InvalidOperationException("The audio buffer does not match the provider channel layout.");

            unsafe
            {
                AudioConversion.Interleave(audio, new Span<float>((void*)frame.Data[0],
                    checked(frame.NbSamples * sampleProvider.ChannelLayout.ChannelCount)));
            }

            MediaFrame converted = swr.Convert(frame);
            // The provider pads its last block; only real samples belong to the exported duration.
            converted.NbSamples = Math.Min(converted.NbSamples, remaining);
            converted.Pts = state.NextPts;
            state.NextPts += converted.NbSamples;

            return converted;
        }

        long totalDstSamples = ffmpeg.av_rescale_rnd(
            sampleProvider.SampleCount, swr.DstSampleRate, swr.SrcSampleRate, AVRounding.AV_ROUND_NEAR_INF);
        long dstRemaining = totalDstSamples - state.NextPts;
        if (dstRemaining <= 0)
            return null;

        int targetSamples = (int)Math.Min(swr.MaxSamples, dstRemaining);
        int srcBlockSize = frame.NbSamples;
        while (swr.BufferedSamples < targetSamples && !state.SourceExhausted)
        {
            long srcRemaining = sampleProvider.SampleCount - state.SourceSamplesRead;
            if (srcRemaining <= 0)
            {
                state.SourceExhausted = true;
                swr.FlushToFifo();
                break;
            }

            using var audio = await sampleProvider.ReadNextSamples(srcBlockSize);
            if (audio is null)
            {
                state.SourceExhausted = true;
                swr.FlushToFifo();
                break;
            }

            if (audio.ChannelCount != frame.ChLayout.nb_channels)
                throw new InvalidOperationException("The audio buffer does not match the provider channel layout.");

            unsafe
            {
                AudioConversion.Interleave(audio, new Span<float>((void*)frame.Data[0],
                    checked(srcBlockSize * sampleProvider.ChannelLayout.ChannelCount)));
            }

            int actualSrcSamples = (int)Math.Min(Math.Min(srcBlockSize, audio.SampleCount), srcRemaining);
            state.SourceSamplesRead += actualSrcSamples;
            swr.FeedToFifo(frame, actualSrcSamples);
        }

        int available = swr.BufferedSamples;
        if (available <= 0)
            return null;

        int outSamples = Math.Min(targetSamples, available);
        MediaFrame resampled = swr.ReadFromFifo(outSamples);
        resampled.Pts = state.NextPts;
        state.NextPts += resampled.NbSamples;
        return resampled;
    }

    private async ValueTask<bool> WriteAudioFrame(
        MediaMuxer muxer, AudioResampler swr, MediaEncoder encoder, MediaStream stream,
        MediaFrame src, EncodeState state,
        ISampleProvider sampleProvider)
    {
        MediaFrame? f = await GetAudioFrame(src, swr, state, sampleProvider);
        return WriteFrame(muxer, encoder, stream, f, _encodePacket!);
    }

    private async ValueTask<MediaFrame?> GetVideoFrame(
        MediaFrame srcFrame, EncodeState state, IFrameProvider frameProvider)
    {
        using Bitmap? bitmap = await frameProvider.ReadNextFrame();
        if (bitmap is null)
            return null;

        BitmapColorType targetColorType = _isDeep ? BitmapColorType.Rgba16161616 : BitmapColorType.Bgra8888;
        BitmapAlphaType targetAlphaType = _isHdr || _hasAlpha ? BitmapAlphaType.Unpremul : BitmapAlphaType.Premul;
        BitmapColorSpace targetColorSpace = _targetColorSpace!;

        if (bitmap.ColorType == targetColorType
            && bitmap.AlphaType == targetAlphaType
            && bitmap.ColorSpace.Equals(targetColorSpace))
        {
            unsafe
            {
                // Already in the encoder's target format/color space (e.g. GPU-converted SDR); copy directly.
                FFmpegUtil.CopyPlane(bitmap.Data, bitmap.RowBytes,
                    (IntPtr)srcFrame.Data[0], srcFrame.Linesize[0],
                    bitmap.Width * bitmap.BytesPerPixel, bitmap.Height);
            }
        }
        else
        {
            bool convertedDirectly;
            unsafe
            {
                // Convert directly into FFmpeg's AVFrame buffer without allocating an intermediate Bitmap.
                convertedDirectly = bitmap.TryConvertInto(
                    (IntPtr)srcFrame.Data[0],
                    srcFrame.Linesize[0],
                    targetColorType,
                    targetAlphaType,
                    targetColorSpace);
            }

            if (!convertedDirectly)
            {
                using var converted = bitmap.Convert(targetColorType, targetAlphaType, targetColorSpace);
                unsafe
                {
                    // FFmpeg aligns each row independently, so its stride can exceed the bitmap's row size.
                    FFmpegUtil.CopyPlane(converted.Data, converted.RowBytes,
                        (IntPtr)srcFrame.Data[0], srcFrame.Linesize[0],
                        converted.Width * converted.BytesPerPixel, converted.Height);
                }
            }
        }

        // AVFilter: 画素形式の変換と寸法合わせ
        const int AV_BUFFERSRC_FLAG_KEEP_REF = 8;
        _bufferSrcCtx!.WriteFrame(srcFrame, AV_BUFFERSRC_FLAG_KEEP_REF);

        _videoFilterOutputFrame ??= new MediaFrame();
        _videoFilterOutputFrame.Unref();
        int ret = _bufferSinkCtx!.GetFrame(_videoFilterOutputFrame);
        if (ret < 0)
        {
            _videoFilterOutputFrame.Unref();
            return null;
        }

        _videoFilterOutputFrame.Pts = state.NextPts;
        state.NextPts += 1;
        return _videoFilterOutputFrame;
    }

    private async ValueTask<bool> WriteVideoFrame(
        MediaMuxer muxer, MediaEncoder encoder,
        MediaStream stream, MediaFrame srcFrame,
        EncodeState state, IFrameProvider frameProvider)
    {
        MediaFrame? f = await GetVideoFrame(srcFrame, state, frameProvider);
        try
        {
            return WriteFrame(muxer, encoder, stream, f, _encodePacket!);
        }
        finally
        {
            f?.Unref();
        }
    }

    private static unsafe bool WriteFrame(MediaMuxer muxer, MediaEncoder encoder, MediaStream stream,
        MediaFrame? frame, MediaPacket packet)
    {
        int ret = encoder.SendFrame(frame);
        if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) || ret == ffmpeg.AVERROR_EOF)
            return frame != null;
        ret.ThrowIfError();

        while (true)
        {
            ret = encoder.ReceivePacket(packet);
            if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) || ret == ffmpeg.AVERROR_EOF)
                break;

            try
            {
                ret.ThrowIfError();
                packet.StreamIndex = stream.Index;
                // Encoders such as libx264 leave a video packet's duration unset, and the muxer needs it for the last
                // sample, which has no next timestamp to take its length from: a one-frame video would otherwise last
                // zero seconds. Each packet holds one frame, so give it one frame interval in the encoder's time base.
                if (packet.Duration == 0 && encoder.CodecType == AVMediaType.AVMEDIA_TYPE_VIDEO)
                    packet.Duration = ffmpeg.av_rescale_q(1, ffmpeg.av_inv_q(encoder.Framerate), encoder.TimeBase);
                ffmpeg.av_packet_rescale_ts(packet, encoder.TimeBase, stream.TimeBase);
                muxer.WritePacket(packet).ThrowIfError();
            }
            finally
            {
                packet.Unref();
            }
        }

        return frame != null;
    }

    private sealed unsafe class AudioResampler : IDisposable
    {
        private readonly AVChannelLayout _dstChLayout;
        private readonly AVSampleFormat _dstFormat;
        private readonly int _srcSampleRate;
        private readonly int _dstSampleRate;
        private readonly int _maxSamples;
        private SwrContext* _swrContext;
        private AVAudioFifo* _fifo;
        private MediaFrame? _scratchFrame;
        private int _scratchCapacity;
        private MediaFrame? _outputFrame;
        private int _outputCapacity;
        private bool _disposed;

        public AudioResampler(
            AVChannelLayout srcChLayout, int srcSampleRate, AVSampleFormat srcFormat,
            AVChannelLayout dstChLayout, int dstSampleRate, AVSampleFormat dstFormat,
            int maxSamples)
        {
            _srcSampleRate = srcSampleRate;
            _dstSampleRate = dstSampleRate;
            _dstFormat = dstFormat;
            _maxSamples = maxSamples;

            fixed (AVChannelLayout* dst = &_dstChLayout)
            {
                ffmpeg.av_channel_layout_copy(dst, &dstChLayout).ThrowIfError();
            }

            try
            {
                fixed (SwrContext** ctx = &_swrContext)
                {
                    ffmpeg.swr_alloc_set_opts2(
                        ctx,
                        &dstChLayout, dstFormat, dstSampleRate,
                        &srcChLayout, srcFormat, srcSampleRate,
                        0, null).ThrowIfError();
                }

                ffmpeg.swr_init(_swrContext).ThrowIfError();
                _outputFrame = new MediaFrame();

                if (NeedsResampling)
                {
                    _fifo = ffmpeg.av_audio_fifo_alloc(dstFormat, _dstChLayout.nb_channels, maxSamples);
                    if (_fifo == null)
                        throw new OutOfMemoryException("Failed to allocate AVAudioFifo.");
                    _scratchFrame = new MediaFrame();
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public int SrcSampleRate => _srcSampleRate;

        public int DstSampleRate => _dstSampleRate;

        public int MaxSamples => _maxSamples;

        public bool NeedsResampling => _srcSampleRate != _dstSampleRate;

        public int BufferedSamples => _fifo != null ? ffmpeg.av_audio_fifo_size(_fifo) : 0;

        public MediaFrame Convert(MediaFrame srcFrame)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            MediaFrame output = _outputFrame!;
            EnsureFrameBuffer(output, ref _outputCapacity, _maxSamples);

            AVFrame* dst = output;
            AVFrame* src = srcFrame;
            int convertedSamples = ffmpeg.swr_convert(
                _swrContext,
                dst->extended_data,
                _maxSamples,
                src->extended_data,
                src->nb_samples).ThrowIfError();

            dst->nb_samples = convertedSamples;
            return output;
        }

        public void FeedToFifo(MediaFrame srcFrame, int inputSamples)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (inputSamples <= 0)
                return;

            int maxOut = ffmpeg.swr_get_out_samples(_swrContext, inputSamples).ThrowIfError();
            if (maxOut <= 0)
                return;

            MediaFrame scratch = _scratchFrame!;
            EnsureFrameBuffer(scratch, ref _scratchCapacity, maxOut);

            AVFrame* dst = scratch;
            AVFrame* src = srcFrame;
            int convertedSamples = ffmpeg.swr_convert(
                _swrContext,
                dst->extended_data,
                maxOut,
                src->extended_data,
                inputSamples).ThrowIfError();

            if (convertedSamples > 0)
            {
                ffmpeg.av_audio_fifo_write(_fifo, (void**)dst->extended_data, convertedSamples).ThrowIfError();
            }
        }

        public void FlushToFifo()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            MediaFrame scratch = _scratchFrame!;
            while (true)
            {
                int maxOut = Math.Max(ffmpeg.swr_get_out_samples(_swrContext, 0).ThrowIfError(), 256);
                EnsureFrameBuffer(scratch, ref _scratchCapacity, maxOut);

                AVFrame* dst = scratch;
                int convertedSamples = ffmpeg.swr_convert(
                    _swrContext,
                    dst->extended_data,
                    maxOut,
                    null,
                    0).ThrowIfError();

                if (convertedSamples <= 0)
                    break;

                ffmpeg.av_audio_fifo_write(_fifo, (void**)dst->extended_data, convertedSamples).ThrowIfError();
            }
        }

        public MediaFrame ReadFromFifo(int sampleCount)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            MediaFrame output = _outputFrame!;
            EnsureFrameBuffer(output, ref _outputCapacity, sampleCount);

            AVFrame* dst = output;
            int read = ffmpeg.av_audio_fifo_read(_fifo, (void**)dst->extended_data, sampleCount).ThrowIfError();
            dst->nb_samples = read;
            return output;
        }

        private void EnsureFrameBuffer(MediaFrame frame, ref int capacity, int requiredSamples)
        {
            AVFrame* dst = frame;
            // Reuse the native buffer whenever the encoder did not retain a reference to it.
            if (dst->buf[0] == null || ffmpeg.av_frame_is_writable(dst) == 0 || capacity < requiredSamples)
            {
                int allocSamples = Math.Max(requiredSamples, _maxSamples);
                frame.Unref();
                fixed (AVChannelLayout* dstLayout = &_dstChLayout)
                {
                    ffmpeg.av_channel_layout_copy(&dst->ch_layout, dstLayout).ThrowIfError();
                }

                dst->format = (int)_dstFormat;
                dst->sample_rate = _dstSampleRate;
                dst->nb_samples = allocSamples;
                frame.AllocateBuffer();
                capacity = allocSamples;
            }

            dst->nb_samples = requiredSamples;
        }

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        ~AudioResampler()
        {
            Dispose(disposing: false);
        }

        private void Dispose(bool disposing)
        {
            if (_disposed)
                return;
            _disposed = true;

            if (disposing)
            {
                _outputFrame?.Dispose();
                _outputFrame = null;
                _scratchFrame?.Dispose();
                _scratchFrame = null;
            }

            if (_fifo != null)
            {
                ffmpeg.av_audio_fifo_free(_fifo);
                _fifo = null;
            }

            fixed (AVChannelLayout* dst = &_dstChLayout)
            {
                ffmpeg.av_channel_layout_uninit(dst);
            }

            fixed (SwrContext** ctx = &_swrContext)
            {
                ffmpeg.swr_free(ctx);
            }
        }
    }

    // The encoding settings' ThreadCount, read as the decoder reads its own: 0 lets FFmpeg choose, a positive
    // count is capped at the processor count, and the default -1 keeps the automatic count of up to 16.
    internal static int ResolveThreadCount(int threadCount)
        => threadCount == 0 ? 0 : Math.Min(Environment.ProcessorCount, threadCount > 0 ? threadCount : 16);
}
