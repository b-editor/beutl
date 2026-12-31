using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Beutl.Models;

/// <summary>
/// Puts chapters into a finished MP4, MOV or M4A file, whichever encoder wrote it. They go in as FFmpeg writes them, in the two ways that
/// players know: a track of texts that the others refer to (QuickTime Player, Apple's frameworks), and a list in the user data (Nero's,
/// for the rest).
/// </summary>
internal static class Mp4ChapterWriter
{
    private const int Header = 8;
    private const int CopyLength = 4 * 1024 * 1024;
    // The list has a byte for how many there are and one for the length of a name.
    private const int MaxListed = 255;
    // A table of contents is a few megabytes for hours of video. More than this is no file of ours.
    private const long MaxMovieLength = 512 * 1024 * 1024;

    /// <summary>
    /// Writes the chapters, which are in the order of their times. <paramref name="opening"/> is the name of what comes before the
    /// first one when that does not begin with the file.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> for a file that is laid out in a way this does not know, or that cannot be written to or become longer. It
    /// stays as it is then. Canceling leaves a file that is no use any more.
    /// </returns>
    public static bool TryWrite(string path, IReadOnlyList<ExportChapter> chapters, string opening, CancellationToken cancellationToken = default)
    {
        FileStream file;
        try
        {
            // Without a buffer, so that what does not fit on the disk is not tried again when the file closes.
            file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, bufferSize: 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        using (file) return TryWrite(file, chapters, opening, cancellationToken);
    }

    internal static bool TryWrite(Stream file, IReadOnlyList<ExportChapter> chapters, string opening, CancellationToken cancellationToken = default)
    {
        List<(string Type, long Start, long Length)> boxes = ReadLayout(file);
        if (boxes.Count(box => box.Type == "moov") != 1) return false;

        (_, long start, long length) = boxes.Single(box => box.Type == "moov");
        if (length > MaxMovieLength) return false;

        byte[] bytes = new byte[length];
        file.Position = start;
        file.ReadExactly(bytes);
        Box movie = Box.Parse(bytes, HeaderLength(bytes))!;
        // One in fragments has its tables elsewhere.
        if (movie.Find("mvhd") is not { } header || movie.Find("mvex") is not null || !movie.All("trak").Any()) return false;

        bool isQuickTime = IsQuickTime(file, boxes);
        (uint scale, double duration) = ReadDuration(header.Body);
        TextTrack? track = TextTrack.Create(chapters, opening, duration);
        if (track is null) return false;

        uint id = Math.Max(1, movie.All("trak").Max(item => ReadTrackId(item)) + 1);
        foreach (Box item in movie.All("trak").Where(IsHeardOrSeen)) Refer(item, id);
        // The place of its samples is not known yet. The box keeps its length when it is.
        Box texts = track.ToBox(id, scale, isQuickTime);
        movie.Children!.Insert(movie.Children.FindLastIndex(box => box.Type == "trak") + 1, texts);
        BinaryPrimitives.WriteUInt32BigEndian(header.Body.AsSpan(header.Body.Length - 4), id + 1);
        List(movie, chapters.Where(chapter => chapter.Start < duration));
        long grown = movie.Length;

        // In each case the file becomes longer first. That is where a full disk shows, and the file is still as it was.
        long end = start + length, whole = file.Length, shift = grown - length;
        if (end == whole)
        {
            track.SetPlace(texts, start + Header);
            byte[] both = [.. track.Samples, .. movie.ToBytes()];
            int over = (int)Math.Min(length, both.Length);
            if (!TryAppend(file, both.AsSpan(over))) return false;

            file.Position = start;
            file.Write(both, 0, over);
            file.SetLength(start + both.Length);
        }
        else if (shift >= 0 && TryMove(movie, texts, end, shift))
        {
            track.SetPlace(texts, whole + shift + Header);
            if (!TryAppend(file, [.. new byte[shift], .. track.Samples])) return false;

            MoveUp(file, end, whole, shift, cancellationToken);
            file.Position = start;
            file.Write(movie.ToBytes());
        }
        else
        {
            // The rest cannot be moved, so the new one goes to the end, and the room of the old one is left empty.
            track.SetPlace(texts, whole + Header);
            if (!TryAppend(file, [.. track.Samples, .. movie.ToBytes()])) return false;

            file.Position = start + 4;
            file.Write("free"u8);
        }

        return true;
    }

    private static bool TryAppend(Stream file, ReadOnlySpan<byte> bytes)
    {
        long length = file.Length;
        try
        {
            file.Position = length;
            file.Write(bytes);
            // Some systems look for the room only when they write to the disk.
            if (file is FileStream real) real.Flush(flushToDisk: true);
            return true;
        }
        catch (IOException)
        {
            file.SetLength(length);
            return false;
        }
    }

    private static List<(string Type, long Start, long Length)> ReadLayout(Stream file)
    {
        var boxes = new List<(string, long, long)>();
        Span<byte> header = stackalloc byte[16];
        for (long at = 0; at + Header <= file.Length;)
        {
            file.Position = at;
            int read = file.ReadAtLeast(header, 16, throwOnEndOfStream: false);
            long length = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (length == 1 && read == 16) length = (long)BinaryPrimitives.ReadUInt64BigEndian(header[8..]);
            // One that goes to the end of the file, whatever its length, has none.
            if (length < Header || at + length > file.Length) return [];

            boxes.Add((Encoding.Latin1.GetString(header.Slice(4, 4)), at, length));
            at += length;
        }

        return boxes;
    }

    private static int HeaderLength(ReadOnlySpan<byte> box) => BinaryPrimitives.ReadUInt32BigEndian(box) == 1 ? 16 : Header;

    private static bool IsQuickTime(Stream file, List<(string Type, long Start, long Length)> boxes)
    {
        if (boxes.FirstOrDefault(box => box.Type == "ftyp") is not { Length: >= 12 } type) return true;

        Span<byte> brand = stackalloc byte[4];
        file.Position = type.Start + Header;
        file.ReadExactly(brand);
        return brand.SequenceEqual("qt  "u8);
    }

    private static (uint Scale, double Duration) ReadDuration(ReadOnlySpan<byte> header)
    {
        bool isLong = header[0] == 1;
        uint scale = BinaryPrimitives.ReadUInt32BigEndian(header[(isLong ? 20 : 12)..]);
        ulong duration = isLong ? BinaryPrimitives.ReadUInt64BigEndian(header[24..]) : BinaryPrimitives.ReadUInt32BigEndian(header[16..]);
        return (scale, scale == 0 ? 0 : duration / (double)scale);
    }

    private static uint ReadTrackId(Box track)
        => track.Find("tkhd") is { Body: var body } ? BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(body[0] == 1 ? 20 : 12)) : 0;

    // The type of the handler follows four bytes of flags and four that MP4 leaves empty.
    private static bool IsHeardOrSeen(Box track)
        => track.Find("mdia", "hdlr") is { Body.Length: >= 12 } handler && Encoding.Latin1.GetString(handler.Body, 8, 4) is "vide" or "soun";

    // Has a track name the texts as its chapters, beside what else it refers to.
    private static void Refer(Box track, uint id)
    {
        byte[] number = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(number, id);
        var chapters = new Box("chap", number);
        if (track.Find("tref") is { } references)
        {
            references.Open();
            references.Children!.RemoveAll(box => box.Type == "chap");
            references.Children.Add(chapters);
        }
        else
        {
            track.Children!.Insert(track.Children.FindIndex(box => box.Type == "mdia"), new Box("tref", [chapters]));
        }
    }

    private static void List(Box movie, IEnumerable<ExportChapter> chapters)
    {
        ExportChapter[] listed = [.. chapters.Take(MaxListed)];
        var body = new ArrayBufferWriter<byte>();
        body.Write((ReadOnlySpan<byte>)[1, 0, 0, 0, 0, 0, 0, 0, (byte)listed.Length]);
        foreach (ExportChapter chapter in listed)
        {
            // In units of 100 ns.
            BinaryPrimitives.WriteInt64BigEndian(body.GetSpan(8), (long)Math.Round(chapter.Start * 10_000_000));
            body.Advance(8);
            byte[] name = Encode(chapter.Name, MaxListed);
            body.Write((ReadOnlySpan<byte>)[(byte)name.Length]);
            body.Write(name);
        }

        Box? data = movie.Find("udta");
        if (data is null) movie.Children!.Add(data = new Box("udta", new List<Box>()));
        data.Open();
        data.Children!.RemoveAll(box => box.Type == "chpl");
        data.Children.Add(new Box("chpl", body.WrittenSpan.ToArray()));
    }

    // Whole characters of a name that takes no more than so many bytes.
    private static byte[] Encode(string name, int max)
    {
        while (Encoding.UTF8.GetByteCount(name) > max) name = name[..^(char.IsLowSurrogate(name[^1]) ? 2 : 1)];
        return Encoding.UTF8.GetBytes(name);
    }

    // Adds the shift to the places of what lies behind the movie. False when one of them would not fit any more, and none has changed.
    private static bool TryMove(Box movie, Box texts, long from, long shift)
    {
        (Box Table, int Width)[] tables =
        [
            .. movie.All("trak").Where(track => track != texts).Select(track => track.Find("mdia", "minf", "stbl")).OfType<Box>()
                .SelectMany(table => table.All("stco").Select(box => (box, 4)).Concat(table.All("co64").Select(box => (box, 8)))),
        ];
        foreach (bool applies in (ReadOnlySpan<bool>)[false, true])
        {
            foreach ((Box table, int width) in tables)
            {
                int count = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(table.Body.AsSpan(4)), (uint)((table.Body.Length - 8) / width));
                for (int i = 0; i < count; i++)
                {
                    Span<byte> place = table.Body.AsSpan(8 + (i * width), width);
                    long at = width == 4 ? BinaryPrimitives.ReadUInt32BigEndian(place) : BinaryPrimitives.ReadInt64BigEndian(place);
                    if (at < from) continue;
                    if (width == 4 && at + shift > uint.MaxValue) return false;
                    if (!applies) continue;

                    if (width == 4) BinaryPrimitives.WriteUInt32BigEndian(place, (uint)(at + shift));
                    else BinaryPrimitives.WriteInt64BigEndian(place, at + shift);
                }
            }
        }

        return true;
    }

    // Moves what lies between the two places towards the end, which is read first, so that nothing is written over before it is read.
    private static void MoveUp(Stream file, long from, long to, long shift, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyLength);
        try
        {
            for (long end = to; end > from;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int length = (int)Math.Min(buffer.Length, end - from);
                end -= length;
                file.Position = end;
                file.ReadExactly(buffer, 0, length);
                file.Position = end + shift;
                file.Write(buffer, 0, length);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // A box with its bytes, or with the boxes in it.
    private sealed class Box
    {
        private byte[]? _body;
        // What follows the last box inside, such as the zero that ends the user data of QuickTime.
        private byte[] _rest = [];

        public Box(string type, byte[] body) => (Type, _body) = (type, body);

        public Box(string type, List<Box> children) => (Type, Children) = (type, children);

        public string Type { get; }

        public List<Box>? Children { get; private set; }

        public byte[] Body => _body ?? throw new InvalidOperationException($"{Type} holds boxes.");

        // The movie is never as long as to need the longer header.
        public long Length => Header + (Children is null ? _body!.Length : Children.Sum(child => child.Length) + _rest.Length);

        // Null when the bytes are no box. A length that goes beyond them says the same.
        public static Box? Parse(ReadOnlySpan<byte> bytes, int header = Header)
        {
            var box = new Box(Encoding.Latin1.GetString(bytes.Slice(4, 4)), bytes[header..].ToArray());
            if (box.Type is "moov" or "trak" or "mdia" or "minf" or "stbl") box.Open();
            return box;
        }

        // Reads the boxes inside.
        public void Open()
        {
            if (Children is not null) return;

            ReadOnlySpan<byte> rest = _body;
            Children = [];
            while (rest.Length >= Header && BinaryPrimitives.ReadUInt32BigEndian(rest) is >= Header and var length && length <= rest.Length)
            {
                Children.Add(Parse(rest[..(int)length])!);
                rest = rest[(int)length..];
            }

            _rest = rest.ToArray();
            _body = null;
        }

        public Box? Find(string type) => Children?.Find(child => child.Type == type);

        public Box? Find(params ReadOnlySpan<string> path)
        {
            Box? box = this;
            foreach (string type in path) box = box?.Find(type);
            return box;
        }

        public IEnumerable<Box> All(string type) => Children?.Where(child => child.Type == type) ?? [];

        public byte[] ToBytes()
        {
            byte[] bytes = new byte[Length];
            Write(bytes);
            return bytes;
        }

        private int Write(Span<byte> to)
        {
            BinaryPrimitives.WriteUInt32BigEndian(to, (uint)Length);
            Encoding.Latin1.GetBytes(Type, to[4..]);
            int at = Header;
            if (Children is null)
            {
                _body.CopyTo(to[at..]);
                return at + _body!.Length;
            }

            foreach (Box child in Children) at += child.Write(to[at..]);
            _rest.CopyTo(to[at..]);
            return at + _rest.Length;
        }
    }

    // The names as the samples of a track, each for as long as its chapter.
    private sealed class TextTrack
    {
        // As fine as the frames of any video. A length of 32 bits is enough for 13 hours, and the coarse one for more than a month.
        private const uint FineScale = 90_000;
        private const uint CoarseScale = 1000;
        private const double FineLimit = 12 * 3600;

        private readonly uint _scale;
        private readonly (byte[] Text, uint Duration)[] _samples;

        private TextTrack(uint scale, (byte[], uint)[] samples)
        {
            (_scale, _samples) = (scale, samples);
            var data = new ArrayBufferWriter<byte>();
            WriteInt(data, (uint)(Header + _samples.Sum(sample => sample.Text.Length)));
            data.Write("mdat"u8);
            foreach ((byte[] text, _) in _samples) data.Write(text);
            Samples = data.WrittenSpan.ToArray();
        }

        // A box with all of them.
        public byte[] Samples { get; }

        // Null when there is no chapter before the end.
        public static TextTrack? Create(IReadOnlyList<ExportChapter> chapters, string opening, double duration)
        {
            uint scale = duration < FineLimit ? FineScale : CoarseScale;
            long end = (long)Math.Round(duration * scale);
            var starts = new List<(long At, string Name)>();
            foreach (ExportChapter chapter in chapters)
            {
                long at = (long)Math.Round(chapter.Start * scale);
                if (at < end && (starts.Count == 0 || at > starts[^1].At)) starts.Add((at, chapter.Name));
            }

            if (starts.Count == 0) return null;

            if (starts[0].At > 0) starts.Insert(0, (0, opening));
            return new TextTrack(scale,
            [
                .. starts.Select((start, i) => (CreateSample(start.Name), (uint)((i + 1 < starts.Count ? starts[i + 1].At : end) - start.At))),
            ]);
        }

        // The length of the text, the text, and that it is in UTF-8.
        private static byte[] CreateSample(string name)
        {
            byte[] text = Encode(name, ushort.MaxValue);
            byte[] sample = new byte[2 + text.Length + 12];
            BinaryPrimitives.WriteUInt16BigEndian(sample, (ushort)text.Length);
            text.CopyTo(sample, 2);
            BinaryPrimitives.WriteUInt32BigEndian(sample.AsSpan(2 + text.Length), 12);
            "encd"u8.CopyTo(sample.AsSpan(6 + text.Length));
            BinaryPrimitives.WriteUInt32BigEndian(sample.AsSpan(10 + text.Length), 0x100);
            return sample;
        }

        public Box ToBox(uint id, uint movieScale, bool isQuickTime)
        {
            uint duration = (uint)_samples.Sum(sample => (long)sample.Duration);
            uint movieDuration = (uint)Math.Min(uint.MaxValue, Math.Round(duration / (double)_scale * movieScale));
            byte[] matrix = Convert.FromHexString("000100000000000000000000000000000001000000000000000000000000000040000000");
            var information = new List<Box>
            {
                new("gmhd",
                [
                    // Of no picture and no sound.
                    new Box("gmin", Convert.FromHexString("00000000004080008000800000000000")),
                    new Box("text", matrix),
                ]),
                new("dinf", [new Box("dref", Convert.FromHexString("00000000000000010000000C75726C2000000001"))]),
                new("stbl",
                [
                    new Box("stsd", Convert.FromHexString(
                        "00000000" + "00000001" + "0000003B" + "74657874" + "000000000000" + "0001"
                        // Black on nothing, without a frame, in the only font.
                        + "00000001" + "0000" + "00000000" + "0000000000000000" + "00000000" + "0001" + "0000" + "00000000"
                        + "0000000D" + "66746162" + "0001" + "0001" + "00")),
                    new Box("stts", Bytes([0, (uint)_samples.Length, .. _samples.SelectMany(sample => (uint[])[1, sample.Duration])])),
                    new Box("stsc", Bytes([0, 1, 1, (uint)_samples.Length, 1])),
                    new Box("stsz", Bytes([0, 0, (uint)_samples.Length, .. _samples.Select(sample => (uint)sample.Text.Length)])),
                    new Box("co64", new byte[16]),
                ]),
            };
            if (isQuickTime) information.Insert(1, new Box("hdlr", CreateHandler("dhlr", "url ", isQuickTime)));

            return new Box("trak",
            [
                // It belongs to the movie and is not shown.
                new Box("tkhd",
                [
                    .. Bytes([2, 0, 0, id, 0, movieDuration, 0, 0, 0, 0]), .. matrix, .. Bytes([0, 0]),
                ]),
                new Box("edts", [new Box("elst", Bytes([0, 1, movieDuration, 0, 0x10000]))]),
                new Box("mdia",
                [
                    // The language is not known.
                    new Box("mdhd", Bytes([0, 0, 0, _scale, duration, 0x55C40000])),
                    new Box("hdlr", CreateHandler(isQuickTime ? "mhlr" : "\0\0\0\0", "text", isQuickTime)),
                    new Box("minf", information),
                ]),
            ]);
        }

        // QuickTime has the length before a name, and MP4 a zero after it.
        private static byte[] CreateHandler(string kind, string type, bool isQuickTime)
        {
            const string Name = "Chapters";
            return
            [
                0, 0, 0, 0, .. Encoding.Latin1.GetBytes(kind + type), .. new byte[12],
                .. Encoding.Latin1.GetBytes(isQuickTime ? (char)Name.Length + Name : Name + '\0'),
            ];
        }

        public void SetPlace(Box track, long at)
        {
            Span<byte> table = track.Find("mdia", "minf", "stbl", "co64")!.Body;
            BinaryPrimitives.WriteUInt32BigEndian(table[4..], 1);
            BinaryPrimitives.WriteInt64BigEndian(table[8..], at);
        }

        private static byte[] Bytes(ReadOnlySpan<uint> numbers)
        {
            byte[] bytes = new byte[numbers.Length * 4];
            for (int i = 0; i < numbers.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(i * 4), numbers[i]);
            return bytes;
        }

        private static void WriteInt(ArrayBufferWriter<byte> to, uint number)
        {
            BinaryPrimitives.WriteUInt32BigEndian(to.GetSpan(4), number);
            to.Advance(4);
        }
    }
}
