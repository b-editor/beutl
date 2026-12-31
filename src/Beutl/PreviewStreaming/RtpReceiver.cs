using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;

namespace Beutl.PreviewStreaming;

// A packet of a track in its turn. IsLast is set for the last one of a frame. HasGap is set when some before it are lost for good.
internal readonly record struct RtpPacket(uint Timestamp, bool IsLast, bool HasGap, ReadOnlyMemory<byte> Payload);

// Puts the packets of one track in their order again, and asks the sender for those that do not come. Not thread-safe.
internal sealed class RtpReceiver(Action<byte[]> report)
{
    // How far the packets may be apart, those that wait for an earlier one and those that are missing: about a second of the video at its
    // best quality. The sender keeps fewer to send again.
    internal const int Capacity = 1024;
    // The sender has 512 packets to send again, and what comes later than this is not shown in time.
    internal static readonly TimeSpan Patience = TimeSpan.FromMilliseconds(200);
    // Long enough for one that only came after its successor, and for an answer on most ways.
    internal static readonly TimeSpan AskInterval = TimeSpan.FromMilliseconds(40);
    private const int HeaderSize = 12;
    // Of this end. Nothing is sent that could be mistaken for its own.
    private const uint Reporter = 1;

    private readonly Dictionary<long, RtpPacket> _waiting = [];
    // Since when one is missing, and when it was asked for last.
    private readonly SortedDictionary<long, (TimeSpan Since, TimeSpan? Asked)> _missing = [];
    // The sequence numbers go on beyond 16 bits here.
    private long _next = -1;
    private long _highest;
    private bool _hasGap;
    private uint _source;

    // Update has something to do, also when nothing comes.
    public bool IsMissing => _missing.Count > 0;

    // What is in order now is added to ready.
    public void Add(ReadOnlyMemory<byte> packet, TimeSpan now, List<RtpPacket> ready)
    {
        if (!TryRead(packet, out ushort number, out RtpPacket read)) return;

        if (_next < 0)
        {
            _next = _highest = number + 0x10000L;
        }
        else
        {
            long at = _highest + (short)(number - (ushort)_highest);
            if (at < _next) return;

            if (at - _next >= Capacity)
            {
                // The connection was gone for so long that nothing of it comes any more.
                _waiting.Clear();
                _missing.Clear();
                _next = _highest = at;
                _hasGap = true;
            }

            for (long missing = _highest + 1; missing < at; missing++) _missing[missing] = (now, null);
            _missing.Remove(at);
            _highest = Math.Max(_highest, at);
            _waiting[at] = read;
            Update(now, ready);
            return;
        }

        _waiting[_next] = read;
        Update(now, ready);
    }

    // Also while nothing comes, as when the last packets of a picture that stays are missing.
    public void Update(TimeSpan now, List<RtpPacket> ready)
    {
        if (_next < 0) return;

        while (_missing.Count > 0 && _missing.First() is var (oldest, (since, _)) && now - since >= Patience) _missing.Remove(oldest);
        for (; _next <= _highest && !_missing.ContainsKey(_next); _next++)
        {
            if (_waiting.Remove(_next, out RtpPacket packet))
            {
                ready.Add(packet with { HasGap = _hasGap });
                _hasGap = false;
            }
            else
            {
                _hasGap = true;
            }
        }

        long[] asked = [.. _missing.Where(missing => missing.Value.Asked is not { } at || now - at >= AskInterval).Select(missing => missing.Key)];
        if (asked.Length == 0) return;

        foreach (long number in asked) _missing[number] = (_missing[number].Since, now);
        report(CreateRequest(asked));
    }

    // Asks for a picture that needs none before it.
    public void RequestKeyFrame()
    {
        if (_next < 0) return;

        byte[] packet = new byte[HeaderSize];
        WriteFeedbackHeader(packet, type: 206);
        report(packet);
    }

    private bool TryRead(ReadOnlyMemory<byte> packet, out ushort number, [NotNullWhen(true)] out RtpPacket read)
    {
        ReadOnlySpan<byte> data = packet.Span;
        number = 0;
        read = default;
        // Version 2, and none of the reports, which come the same way (RFC 5761).
        if (data.Length < HeaderSize || data[0] >> 6 != 2 || data[1] is >= 192 and <= 223) return false;

        int start = HeaderSize + (data[0] & 0x0f) * 4;
        if ((data[0] & 0x10) != 0)
        {
            if (data.Length < start + 4) return false;
            start += 4 + BinaryPrimitives.ReadUInt16BigEndian(data[(start + 2)..]) * 4;
        }

        int end = data.Length - ((data[0] & 0x20) != 0 ? data[^1] : 0);
        if (start > end) return false;

        number = BinaryPrimitives.ReadUInt16BigEndian(data[2..]);
        _source = BinaryPrimitives.ReadUInt32BigEndian(data[8..]);
        read = new RtpPacket(BinaryPrimitives.ReadUInt32BigEndian(data[4..]), (data[1] & 0x80) != 0, false, packet[start..end]);
        return true;
    }

    // A generic NACK (RFC 4585): the first of up to 17 packets, and a bit for each of the 16 after it.
    private byte[] CreateRequest(long[] numbers)
    {
        var parts = new List<(ushort First, ushort Following)>();
        for (int i = 0; i < numbers.Length;)
        {
            long first = numbers[i++];
            int following = 0;
            for (; i < numbers.Length && numbers[i] - first <= 16; i++) following |= 1 << (int)(numbers[i] - first - 1);
            parts.Add(((ushort)first, (ushort)following));
        }

        byte[] packet = new byte[HeaderSize + parts.Count * 4];
        WriteFeedbackHeader(packet, type: 205);
        for (int i = 0; i < parts.Count; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(HeaderSize + i * 4), parts[i].First);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(HeaderSize + i * 4 + 2), parts[i].Following);
        }

        return packet;
    }

    private void WriteFeedbackHeader(Span<byte> packet, byte type)
    {
        packet[0] = 0x81;
        packet[1] = type;
        BinaryPrimitives.WriteUInt16BigEndian(packet[2..], (ushort)(packet.Length / 4 - 1));
        BinaryPrimitives.WriteUInt32BigEndian(packet[4..], Reporter);
        BinaryPrimitives.WriteUInt32BigEndian(packet[8..], _source);
    }
}
