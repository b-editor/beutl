namespace Beutl.FFmpegIpc.Protocol.Messages;

// Dedicated, bounded real-time encoder. Raw pixels/samples use shared memory; only compressed
// packets cross the control pipe. This keeps native FFmpeg in the existing worker process.
// Relayed: the video keeps to what a viewer gets through a TURN relay (see PreviewEncodingFormat).
// Background: every viewer shows the picture only as a blurred backdrop, which needs few frames and bits.
public sealed record PreviewEncoderStart(string SharedMemoryName, int Capacity, int Width, int Height, bool Hdr, bool Audio, bool Relayed,
    bool Background = false);
public sealed record PreviewEncoderFrame(bool KeyFrame);
public sealed record PreviewEncodedPacket(byte[] Data);

// The stream both sides assume: the worker rejects a buffer of any other size and steps each pts
// by one frame or one audio packet. Video is BGRA, or RGBA64 for HDR; audio is interleaved float.
public static class PreviewEncodingFormat
{
    public const int SampleRate = 48000;
    public const int AudioChannels = 2;
    public const int AudioPacketSamples = 960;

    // A TURN relay is paid for by the byte, so video that any viewer receives through one keeps to a
    // small picture and rate. A direct LAN or STUN path costs nothing to relay and gets more of both, unless it loses
    // packets or its viewer asks for the reduced quality.
    // A background stream only has to keep a blurred backdrop moving, wherever it goes.
    public static int FrameRate(bool relayed, bool background = false) => background ? 4 : relayed ? 15 : 30;

    public static int MaxDimension(bool relayed, bool background = false) => background ? 640 : relayed ? 1280 : 1920;

    public static int VideoBitRate(bool hdr, bool relayed, bool background = false) => (hdr, relayed, background) switch
    {
        (false, _, true) => 250_000,
        (true, _, true) => 400_000,
        (false, true, false) => 2_000_000,
        (true, true, false) => 4_000_000,
        (false, false, false) => 8_000_000,
        (true, false, false) => 12_000_000
    };

    public static int BytesPerPixel(bool hdr) => hdr ? 8 : 4;

    // Room for whatever a packet holds, as only the packet says how large the picture is.
    public static int DecodedBytes(bool audio)
        => BufferBytes(MaxDimension(relayed: false), MaxDimension(relayed: false), hdr: false, audio);

    public static int BufferBytes(int width, int height, bool hdr, bool audio)
        => audio ? AudioPacketSamples * AudioChannels * sizeof(float) : checked(width * height * BytesPerPixel(hdr));
}
