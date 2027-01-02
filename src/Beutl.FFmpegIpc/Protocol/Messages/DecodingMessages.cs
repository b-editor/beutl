using Beutl.Media;
using Beutl.Media.Decoding;

namespace Beutl.FFmpegIpc.Protocol.Messages;

public sealed class OpenFileRequest
{
    public string FilePath { get; set; } = "";
    public int StreamsToLoad { get; set; } // MediaMode flags
    public int ThreadCount { get; set; } = -1;
    public int Acceleration { get; set; }
    public VideoDeinterlaceOptions Deinterlace { get; set; }
    public int VideoThumbnailHeight { get; set; }
}

public sealed class OpenFileResponse
{
    public int ReaderId { get; set; }
    public bool HasVideo { get; set; }
    public bool HasAudio { get; set; }

    // Whether the file has an audio stream, even when HasAudio is false because its decoder could not be created.
    // False from an older worker.
    public bool HasAudioStream { get; set; }

    // 共有メモリ名 (Worker側で作成済み)
    public string? VideoSharedMemoryName { get; set; }
    public string? AudioSharedMemoryName { get; set; }

    // The size of the audio buffer, which a read never outgrows: the host maps all of it when it first opens the buffer, and
    // then no read opens it by name again. 0 when the worker does not say (an older worker).
    public long AudioBufferSize { get; set; }

    // Video stream info
    public string? VideoCodecName { get; set; }
    public long VideoNumFrames { get; set; }
    public int VideoWidth { get; set; }
    public int VideoHeight { get; set; }
    public long FrameRateNum { get; set; }
    public long FrameRateDen { get; set; }
    public long DurationNum { get; set; }
    public long DurationDen { get; set; }
    public VideoColorTags VideoColorTags { get; set; }
    public bool VideoHasIccProfile { get; set; }
    public VideoFieldOrder DetectedFieldOrder { get; set; }
    public DeinterlaceApplicationStatus DeinterlaceStatus { get; set; }

    // Audio stream info
    public string? AudioCodecName { get; set; }
    public long AudioDurationNum { get; set; }
    public long AudioDurationDen { get; set; }
    public int AudioSampleRate { get; set; }
    public int AudioNumChannels { get; set; }
    public uint AudioSpeakerMask { get; set; } // 0 means discrete channels without speaker positions

    // Whether the worker answers ReadVideoRequest.FindVideoEndLimit. False from an older worker.
    public bool CanFindVideoEnd { get; set; }

    // リングバッファ情報
    public int VideoRingBufferSlotCount { get; set; } // 0 when the file has no video
    public long VideoRingBufferSlotSize { get; set; }
}

public sealed class ReadVideoRequest
{
    public int ReaderId { get; set; }
    public int Frame { get; set; }
    public bool AllowKeyframe { get; set; }

    // When positive, the worker decodes on from Frame toward this frame instead of returning one, and answers
    // with VideoEnd.
    public long FindVideoEndLimit { get; set; }
}

public sealed class ReadVideoResponse
{
    public bool Success { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int BytesPerPixel { get; set; }
    // 共有メモリ名。リサイズにより変更された場合に設定される
    public string? SharedMemoryName { get; set; }
    // Color space can change per frame in some cases
    public float[]? TransferFn { get; set; }
    public float[]? ToXyzD50 { get; set; }
    // リングバッファ: フレームデータの読み取り位置
    public long SlotDataOffset { get; set; }
    // リサイズ時に更新されたリングバッファのサイズ情報
    public long? RingBufferSlotSize { get; set; }
    public int? RingBufferSlotCount { get; set; }

    // The answer to FindVideoEndLimit, or null when the worker cannot tell.
    public long? VideoEnd { get; set; }

    // VideoEnd is only where the search paused; ask again from there.
    public bool VideoEndPending { get; set; }
}

public sealed class ReadAudioRequest
{
    public int ReaderId { get; set; }
    public int Start { get; set; }
    public int Length { get; set; }
}

public sealed class ReadAudioResponse
{
    public bool Success { get; set; }
    public int SampleRate { get; set; }
    public int NumChannels { get; set; }
    public int NumSamples { get; set; }
    public int DataLength { get; set; }
}

public sealed class CloseReaderRequest
{
    public int ReaderId { get; set; }
}
