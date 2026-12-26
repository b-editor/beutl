using System.Text.Json.Serialization;

namespace Beutl.FFmpegIpc.Protocol.Messages;

public sealed class EncodeStartRequest
{
    public string OutputFile { get; set; } = "";

    // Older hosts omit this field and keep the container's default stream selection.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool VideoOnly { get; set; }

    // Frame provider metadata
    public long FrameCount { get; set; }
    public long FrameRateNum { get; set; }
    public long FrameRateDen { get; set; }

    // Sample provider metadata
    public long SampleCount { get; set; }
    public long ProviderSampleRate { get; set; }
    public int ProviderChannelCount { get; set; } = 2;
    public uint ProviderSpeakerMask { get; set; } = 3;

    // Video settings
    public int SourceWidth { get; set; }
    public int SourceHeight { get; set; }
    public int DestWidth { get; set; }
    public int DestHeight { get; set; }
    public int VideoBitrate { get; set; }
    public int KeyframeRate { get; set; }
    public int PixelFormat { get; set; } // AVPixelFormat as int
    public string? PixelFormatName { get; set; }
    public string VideoCodecName { get; set; } = "Default";
    public FFColorPrimaries ColorPrimaries { get; set; }
    public FFColorTransfer ColorTrc { get; set; }
    public FFColorSpace ColorSpace { get; set; }
    public FFColorRange ColorRange { get; set; }
    public Dictionary<string, string> VideoOptions { get; set; } = [];
    public Dictionary<string, string> ContainerOptions { get; set; } = [];
    public bool RejectUnknownOptions { get; set; }

    // The video options the caller named itself; with RejectUnknownOptions, only these fail the encode when unknown.
    public List<string> ExplicitVideoOptions { get; set; } = [];

    // Audio settings
    public int AudioSampleRate { get; set; }
    public int AudioChannels { get; set; }
    public int AudioBitrate { get; set; }
    public int AudioFormat { get; set; } // AVSampleFormat as int
    public string AudioCodecName { get; set; } = "Default";

    // Global settings
    public int ThreadCount { get; set; } = -1;
    public int Acceleration { get; set; }

    // Names for the four shared buffers, chosen by the host so that it can remove them even when the worker dies
    // before it acknowledges. The worker uses them only when all four are set; older hosts omit them, and the worker
    // then names the buffers itself.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? VideoSharedMemoryName { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? VideoSharedMemoryName2 { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AudioSharedMemoryName { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AudioSharedMemoryName2 { get; set; }

    // The four buffer names of the encode that id identifies, whichever side names them.
    internal static (string Video0, string Video1, string Audio0, string Audio1) SharedMemoryNames(string id) =>
        (
            $"beutl-ffmpeg-encode-video-{id}-0",
            $"beutl-ffmpeg-encode-video-{id}-1",
            $"beutl-ffmpeg-encode-audio-{id}-0",
            $"beutl-ffmpeg-encode-audio-{id}-1"
        );
}

public sealed class EncodeStartAckMessage
{
    public string VideoSharedMemoryName { get; set; } = "";
    public string AudioSharedMemoryName { get; set; } = "";
    public long VideoBufferSize { get; set; }
    public long AudioBufferSize { get; set; }

    // ダブルバッファリング用の2番目のバッファ
    public string VideoSharedMemoryName2 { get; set; } = "";
    public string AudioSharedMemoryName2 { get; set; } = "";
}

public sealed class RequestFrameMessage
{
    public long FrameIndex { get; set; }

    // ダブルバッファリング: 書き込み先バッファのインデックス (0 or 1)
    public int BufferIndex { get; set; }
}

public sealed class ProvideFrameMessage
{
    public int Width { get; set; }
    public int Height { get; set; }
    public int DataLength { get; set; }
    public bool Premul { get; set; }

    // The frame's BitmapColorType as an int, which tells two 8-byte formats (half-float RgbaF16 and integer
    // Rgba16161616) apart; -1 means unset, which the worker refuses.
    public int ColorType { get; set; } = -1;

    // The frame's color space, in the form of IpcColorSpace. A proxy's frames come straight from the decoder, in the
    // video's color space. Without them an integer frame reads as sRGB and a float one as linear sRGB, as a render
    // target's frames are.
    public float[]? TransferFn { get; set; }
    public float[]? ToXyzD50 { get; set; }
}

public sealed class RequestSampleMessage
{
    public long Offset { get; set; }
    public long Length { get; set; }

    // ダブルバッファリング: 書き込み先バッファのインデックス (0 or 1)
    public int BufferIndex { get; set; }
}

public sealed class ProvideSampleMessage
{
    public int NumSamples { get; set; }
    public int DataLength { get; set; }
}

public sealed class EncodeCompleteMessage
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public IReadOnlyList<string> Warnings { get; set; } = [];
    public string? VideoCodecName { get; set; }
    public string? PixelFormatName { get; set; }
    public string? AudioCodecName { get; set; }
    public int? AudioBitrate { get; set; }

    // The video options and the color tags (FFmpeg names) the file was written with.
    public Dictionary<string, string>? VideoOptions { get; set; }
    public string? ColorPrimaries { get; set; }
    public string? ColorTransfer { get; set; }
    public string? ColorMatrix { get; set; }
    public string? ColorRange { get; set; }

    // FFmpeg AVERROR code, if available.
    public int? FFmpegErrorCode { get; set; }
}
