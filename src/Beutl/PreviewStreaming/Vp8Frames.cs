namespace Beutl.PreviewStreaming;

internal readonly record struct Vp8Frame(byte[] Data, uint Timestamp, bool IsKey);

// The frames of a VP8 stream (RFC 7741) out of its packets, which come in their order. Each frame builds on the one before it, so after a
// loss there is none until the next that needs none (NeedsKeyFrame).
internal sealed class Vp8Frames
{
    // Far more than any encoder makes of a preview, in bytes.
    internal const int MaxSize = 4 * 1024 * 1024;

    private readonly List<byte> _frame = [];
    private bool _hasBegun;
    private uint _timestamp;

    public bool NeedsKeyFrame { get; private set; } = true;

    public Vp8Frame? Add(RtpPacket packet)
    {
        if (packet.HasGap) Drop();
        if (!TryReadPayload(packet.Payload.Span, out bool begins, out ReadOnlySpan<byte> payload)) return null;

        if (begins)
        {
            if (_hasBegun) Drop();
            _frame.Clear();
            _hasBegun = true;
            _timestamp = packet.Timestamp;
        }

        if (!_hasBegun) return null;

        if (packet.Timestamp != _timestamp || payload.Length > MaxSize - _frame.Count)
        {
            Drop();
            return null;
        }

        _frame.AddRange(payload);
        if (!packet.IsLast) return null;

        _hasBegun = false;
        if (_frame.Count == 0) return null;

        // The lowest bit of the frame's tag is clear for one that needs no other.
        bool isKey = (_frame[0] & 1) == 0;
        if (NeedsKeyFrame && !isKey) return null;

        NeedsKeyFrame = false;
        return new Vp8Frame([.. _frame], packet.Timestamp, isKey);
    }

    // Also when a picture is left out after this, on which the next ones build.
    public void Drop()
    {
        _hasBegun = false;
        NeedsKeyFrame = true;
    }

    private static bool TryReadPayload(ReadOnlySpan<byte> packet, out bool begins, out ReadOnlySpan<byte> payload)
    {
        begins = false;
        payload = default;
        if (packet.IsEmpty) return false;

        int at = 1;
        begins = (packet[0] & 0x10) != 0 && (packet[0] & 0x07) == 0;
        if ((packet[0] & 0x80) != 0)
        {
            if (packet.Length < 2) return false;
            byte extension = packet[at++];
            // The number of the picture, in one byte or two, then the layers.
            if ((extension & 0x80) != 0)
            {
                if (packet.Length <= at) return false;
                at += (packet[at] & 0x80) != 0 ? 2 : 1;
            }

            if ((extension & 0x40) != 0) at++;
            if ((extension & 0x30) != 0) at++;
        }

        if (packet.Length < at) return false;

        payload = packet[at..];
        return true;
    }
}
