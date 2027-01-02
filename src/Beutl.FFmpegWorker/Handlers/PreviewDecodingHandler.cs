using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.SharedMemory;
using FFmpeg.AutoGen.Abstractions;

namespace Beutl.FFmpegWorker.Handlers;

// Decodes one track of a preview stream, as PreviewEncodingHandler makes it on another computer.
internal sealed unsafe class PreviewDecodingHandler : IDisposable
{
    private SharedMemoryBuffer? _buffer;
    private PreviewDecoderStart? _settings;
    private AVCodecContext* _codec;
    private AVFrame* _frame;
    private AVPacket* _packet;
    private SwsContext* _scale;
    private (int Width, int Height, int Format) _scaled;

    internal bool IsActive => _settings != null || _buffer != null || _codec != null;

    internal IpcMessage Start(IpcMessage message)
    {
        Dispose();
        var settings = message.RequirePayload<PreviewDecoderStart>(MessageType.StartPreviewDecoder);
        if (settings.Capacity != PreviewEncodingFormat.DecodedBytes(settings.Audio)) throw new ArgumentException("Invalid preview decoder buffer.");
        _settings = settings;
        try
        {
            _buffer = SharedMemoryBuffer.Open(settings.SharedMemoryName, settings.Capacity);
            AVCodecID id = settings.Audio ? AVCodecID.AV_CODEC_ID_OPUS : AVCodecID.AV_CODEC_ID_VP8;
            AVCodec* decoder = ffmpeg.avcodec_find_decoder(id);
            if (decoder == null) throw new NotSupportedException($"The installed FFmpeg does not decode {id}.");
            _codec = ffmpeg.avcodec_alloc_context3(decoder);
            _frame = ffmpeg.av_frame_alloc();
            _packet = ffmpeg.av_packet_alloc();
            if (_codec == null || _frame == null || _packet == null) throw new OutOfMemoryException();
            // A frame for each thread would show every picture some frames later.
            _codec->thread_count = 2;
            _codec->thread_type = ffmpeg.FF_THREAD_SLICE;
            _codec->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
            if (settings.Audio)
            {
                _codec->sample_rate = PreviewEncodingFormat.SampleRate;
                ffmpeg.av_channel_layout_default(&_codec->ch_layout, PreviewEncodingFormat.AudioChannels);
            }
            else
            {
                // A larger one is refused before there is any memory for it.
                _codec->max_pixels = settings.Capacity / PreviewEncodingFormat.BytesPerPixel(hdr: false);
            }

            Check(ffmpeg.avcodec_open2(_codec, decoder, null));
            return IpcMessage.CreateSimple(message.Id, MessageType.StartPreviewDecoderResult);
        }
        catch { Dispose(); throw; }
    }

    internal IpcMessage Decode(IpcMessage message)
    {
        var settings = _settings ?? throw new InvalidOperationException("Preview decoder has not started.");
        byte[] data = message.RequirePayload<PreviewDecoderPacket>(MessageType.DecodePreviewPacket).Data;
        // FFmpeg would take it for the end of the stream.
        if (data.Length == 0) return IpcMessage.Create(message.Id, MessageType.DecodePreviewPacketResult, new PreviewDecodedPacket());

        Check(ffmpeg.av_new_packet(_packet, data.Length));
        int result;
        try
        {
            data.CopyTo(new Span<byte>(_packet->data, _packet->size));
            result = ffmpeg.avcodec_send_packet(_codec, _packet);
        }
        finally { ffmpeg.av_packet_unref(_packet); }

        if (result >= 0) result = ffmpeg.avcodec_receive_frame(_codec, _frame);
        // One that the decoder does not take leaves nothing to show, and the next one can be good again. EINVAL is a picture that builds on
        // another one before there is any.
        if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_INVALIDDATA || result == ffmpeg.AVERROR(ffmpeg.EINVAL))
            return IpcMessage.Create(message.Id, MessageType.DecodePreviewPacketResult, new PreviewDecodedPacket());

        Check(result);
        byte* target = _buffer!.AcquirePointer();
        try
        {
            return IpcMessage.Create(message.Id, MessageType.DecodePreviewPacketResult,
                settings.Audio ? CopySamples(target, settings.Capacity) : CopyPicture(target, settings.Capacity));
        }
        finally
        {
            _buffer.ReleasePointer();
            ffmpeg.av_frame_unref(_frame);
        }
    }

    private PreviewDecodedPacket CopyPicture(byte* target, int capacity)
    {
        (int width, int height) = (_frame->width, _frame->height);
        if (PreviewEncodingFormat.BufferBytes(width, height, hdr: false, audio: false) > capacity) throw new ArgumentException("The preview picture is too large.");
        if (_scale == null || _scaled != (width, height, _frame->format))
        {
            if (_scale != null) ffmpeg.sws_freeContext(_scale);
            _scale = ffmpeg.sws_getContext(
                width, height, (AVPixelFormat)_frame->format, width, height, AVPixelFormat.AV_PIX_FMT_BGRA, (int)SwsFlags.SWS_BILINEAR, null, null, null);
            if (_scale == null) throw new InvalidOperationException("Could not create preview color conversion.");
            // The colors that the encoder writes. VP8 has no room to say so.
            int4 matrix = *(int4*)ffmpeg.sws_getCoefficients(ffmpeg.SWS_CS_ITU709);
            Check(ffmpeg.sws_setColorspaceDetails(_scale, matrix, 0, matrix, 1, 0, 1 << 16, 1 << 16));
            _scaled = (width, height, _frame->format);
        }

        byte_ptr4 planes = default;
        int4 strides = default;
        planes[0] = target;
        strides[0] = width * PreviewEncodingFormat.BytesPerPixel(hdr: false);
        Check(ffmpeg.sws_scale(_scale, _frame->data, _frame->linesize, 0, height, planes, strides));
        return new PreviewDecodedPacket(width, height);
    }

    private PreviewDecodedPacket CopySamples(byte* target, int capacity)
    {
        const int channels = PreviewEncodingFormat.AudioChannels;
        int samples = _frame->nb_samples;
        if (samples * channels * sizeof(float) > capacity || _frame->ch_layout.nb_channels != channels) throw new ArgumentException("Unexpected preview sound.");
        float* output = (float*)target;
        switch ((AVSampleFormat)_frame->format)
        {
            case AVSampleFormat.AV_SAMPLE_FMT_FLTP:
                for (uint channel = 0; channel < channels; channel++)
                {
                    float* input = (float*)_frame->data[channel];
                    for (int i = 0; i < samples; i++) output[i * channels + channel] = input[i];
                }

                break;
            case AVSampleFormat.AV_SAMPLE_FMT_FLT:
                new ReadOnlySpan<float>(_frame->data[0], samples * channels).CopyTo(new Span<float>(output, samples * channels));
                break;
            default:
                throw new NotSupportedException($"Unexpected preview sound format {_frame->format}.");
        }

        return new PreviewDecodedPacket(Samples: samples);
    }

    private static void Check(int result)
    {
        if (result < 0) throw new InvalidOperationException($"Preview decoding failed (FFmpeg {result}).");
    }

    public void Dispose()
    {
        if (_scale != null) { ffmpeg.sws_freeContext(_scale); _scale = null; }
        if (_frame != null) { var frame = _frame; ffmpeg.av_frame_free(&frame); _frame = null; }
        if (_packet != null) { var packet = _packet; ffmpeg.av_packet_free(&packet); _packet = null; }
        if (_codec != null) { var codec = _codec; ffmpeg.avcodec_free_context(&codec); _codec = null; }
        _buffer?.Dispose(); _buffer = null; _settings = null;
    }
}
