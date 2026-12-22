using System.Buffers;
using System.Buffers.Binary;

namespace Beutl.CefWorker.Hosting;

/// <summary>
/// Tells from its bytes whether a file is a picture with more than one frame, which a browser shows one frame after another by itself:
/// a GIF with several frames, an animated WebP, an APNG or an animated AVIF.
/// </summary>
/// <remarks>
/// A page draws such a picture at the time of the seek and not by the browser's clock, so its helper asks which of its files are
/// (a <c>HEAD</c> request, answered by <see cref="FileResourceHandler"/>) and does not read the others a second time. One that the page
/// holds in another way than the src of an &lt;img&gt; the browser still animates, and a page that is served one is looked after for it
/// (#5826). A browser tells the format from the bytes and not from the name of the file, so the bytes are what is read.
/// </remarks>
internal static class MovingPicture
{
    // How much of a GIF is read to count its frames, whatever the blocks of it say: a file that is not through by then is taken for one
    // that moves, as one whose first frame is as large as this. A request of the page waits for the answer.
    internal const long MaxGifBytes = 16 * 1024 * 1024;

    // What the other formats are told from: the header of a WebP, the chunks of a PNG that come before its picture, the header of an AVIF.
    // A GIF is read from its start again.
    internal const int HeadBytes = 64 * 1024;

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>The media type of the file at <paramref name="path"/> where it is such a picture; null for another one, or one that cannot be read.</summary>
    public static string? MovingType(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return MovingType(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The media type of the stream, which has to be seekable and is read from its start, where it holds such a picture.</summary>
    public static string? MovingType(Stream stream)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(HeadBytes);
        try
        {
            int length = 0;
            while (length < HeadBytes)
            {
                int read = stream.Read(buffer, length, HeadBytes - length);
                if (read == 0)
                {
                    break;
                }

                length += read;
            }

            ReadOnlySpan<byte> head = buffer.AsSpan(0, length);
            if (head.StartsWith("GIF8"u8))
            {
                stream.Position = 0;
                return HasSeveralGifFrames(stream) ? "image/gif" : null;
            }

            if (head.StartsWith("RIFF"u8))
            {
                return IsAnimatedWebP(head) ? "image/webp" : null;
            }

            if (head.StartsWith(PngSignature))
            {
                return IsApng(head) ? "image/png" : null;
            }

            return IsAvifSequence(head) ? "image/avif" : null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // A WebP that moves is in the extended format: "RIFF", the size, "WEBP", the chunk "VP8X" (its size, then the flags), and the animation
    // flag is the second bit of the flags.
    private static bool IsAnimatedWebP(ReadOnlySpan<byte> head)
        => head.Length > 20
           && head.Slice(8, 4).SequenceEqual("WEBP"u8)
           && head.Slice(12, 4).SequenceEqual("VP8X"u8)
           && (head[20] & 0x02) != 0;

    // The chunks of a PNG are a length, a type, the data and a check; the animation control of an APNG comes before the first data of the
    // picture.
    private static bool IsApng(ReadOnlySpan<byte> head)
    {
        long offset = PngSignature.Length;
        while (offset + 8 <= head.Length)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(head[(int)offset..]);
            ReadOnlySpan<byte> type = head.Slice((int)offset + 4, 4);
            if (type.SequenceEqual("acTL"u8))
            {
                return true;
            }

            if (type.SequenceEqual("IDAT"u8) || type.SequenceEqual("IEND"u8))
            {
                return false;
            }

            offset += 12L + length;
        }

        return false;
    }

    // An AVIF that moves has the brand "avis" in its file type box: its size, "ftyp", the major brand, the minor version and the others.
    private static bool IsAvifSequence(ReadOnlySpan<byte> head)
    {
        if (head.Length < 16 || !head.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            return false;
        }

        uint size = BinaryPrimitives.ReadUInt32BigEndian(head);
        int end = size < 16 || size > head.Length ? head.Length : (int)size;
        ReadOnlySpan<byte> sequence = "avis"u8;
        if (head.Slice(8, 4).SequenceEqual(sequence))
        {
            return true;
        }

        for (int offset = 16; offset + 4 <= end; offset += 4)
        {
            if (head.Slice(offset, 4).SequenceEqual(sequence))
            {
                return true;
            }
        }

        return false;
    }

    // A GIF is a header, a screen and a table of colors, and then blocks until a trailer: extensions, and pictures that each have a
    // table of their own and data in blocks of up to 255 bytes. It moves when it has a second picture. The reader is given a budget of
    // bytes, however the blocks go (a first picture or an extension of a gigabyte is not read to its end), and a file that is not through
    // within it is taken for one that moves: that is the answer that is looked after. A file that ends early, or is not a GIF, is not.
    private static bool HasSeveralGifFrames(Stream stream)
    {
        var reader = new GifReader(stream, MaxGifBytes);
        return CountsSeveralGifFrames(reader) || reader.OutOfBudget;
    }

    private static bool CountsSeveralGifFrames(GifReader reader)
    {
        // The signature and version, the size of the screen, and its flags, which say whether a table of colors follows.
        if (!reader.Skip(10))
        {
            return false;
        }

        int screen = reader.Read();
        if (screen < 0 || !reader.Skip(2) || ((screen & 0x80) != 0 && !reader.Skip(3L << ((screen & 7) + 1))))
        {
            return false;
        }

        int frames = 0;
        while (true)
        {
            switch (reader.Read())
            {
                // An extension: what it is, and its blocks.
                case 0x21:
                    if (reader.Read() < 0 || !reader.SkipBlocks())
                    {
                        return false;
                    }

                    break;

                // A picture: where it is and how large, its flags (a table of colors of its own may follow), the code size and the data.
                case 0x2C:
                    {
                        if (!reader.Skip(8))
                        {
                            return false;
                        }

                        int flags = reader.Read();
                        if (flags < 0 || ((flags & 0x80) != 0 && !reader.Skip(3L << ((flags & 7) + 1))))
                        {
                            return false;
                        }

                        if (reader.Read() < 0 || !reader.SkipBlocks())
                        {
                            return false;
                        }

                        if (++frames >= 2)
                        {
                            return true;
                        }

                        break;
                    }

                // The trailer, the end of the file, the end of the budget, or something that is not a GIF.
                default:
                    return false;
            }
        }
    }

    // Reads a stream forward through a buffer, and takes no more of it than the budget: a read that would go past it stops the walk, which
    // says so (OutOfBudget) to tell it from a file that ends.
    private sealed class GifReader(Stream stream, long budget)
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private int _length;
        private int _position;
        private long _taken;

        /// <summary>Whether the reading stopped for the budget, and not for the end of the file.</summary>
        public bool OutOfBudget { get; private set; }

        /// <summary>The next byte, or -1 where the file ends or the budget does.</summary>
        public int Read()
        {
            if (!Fill())
            {
                return -1;
            }

            return _buffer[_position++];
        }

        public bool Skip(long count)
        {
            while (count > 0)
            {
                if (!Fill())
                {
                    return false;
                }

                int step = (int)Math.Min(count, _length - _position);
                _position += step;
                count -= step;
            }

            return true;
        }

        /// <summary>Skips the blocks of data that follow, up to the empty one that ends them.</summary>
        public bool SkipBlocks()
        {
            while (true)
            {
                int size = Read();
                if (size < 0)
                {
                    return false;
                }

                if (size == 0)
                {
                    return true;
                }

                if (!Skip(size))
                {
                    return false;
                }
            }
        }

        private bool Fill()
        {
            if (_position < _length)
            {
                return true;
            }

            long left = budget - _taken;
            if (left <= 0)
            {
                OutOfBudget = true;
                return false;
            }

            _length = stream.Read(_buffer, 0, (int)Math.Min(_buffer.Length, left));
            _position = 0;
            _taken += _length;
            return _length > 0;
        }
    }
}
