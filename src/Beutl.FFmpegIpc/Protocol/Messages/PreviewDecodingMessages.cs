namespace Beutl.FFmpegIpc.Protocol.Messages;

// The other end of PreviewEncoderStart: what the packets hold is left in the shared memory, which has room for the largest picture that a
// stream has. A picture is BGRA, whatever size it has, and sound is interleaved float.
public sealed record PreviewDecoderStart(string SharedMemoryName, int Capacity, bool Audio);
public sealed record PreviewDecoderPacket(byte[] Data);
// Nothing is set for a packet that nothing has come out of. Samples are those of one channel.
public sealed record PreviewDecodedPacket(int Width = 0, int Height = 0, int Samples = 0);
