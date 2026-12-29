using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Beutl.Media.Decoding;

namespace Beutl.Matting;

// Names a media file by what is in it, so that its mattes are found again after it was moved, and on another computer. Reading all of a
// long video would take seconds: its length and pieces from all over it tell two files apart as well.
internal sealed class MediaKeys
{
    private const int Pieces = 16;
    private const int PieceSize = 64 * 1024;
    private readonly ConcurrentDictionary<string, (long Length, DateTime Written, string Key)> _keys = new(StringComparer.Ordinal);

    // Throws what opening a file throws.
    public string Get(string path, VideoDeinterlaceOptions deinterlace)
    {
        var file = new FileInfo(path);
        if (!_keys.TryGetValue(path, out (long Length, DateTime Written, string Key) known)
            || known.Length != file.Length || known.Written != file.LastWriteTimeUtc)
        {
            known = (file.Length, file.LastWriteTimeUtc, Read(path));
            _keys[path] = known;
        }

        return deinterlace == default
            ? known.Key
            : $"{known.Key}-{Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(deinterlace.ToString()))[..4])}";
    }

    private static string Read(string path)
    {
        using FileStream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(length, stream.Length);
        hash.AppendData(length);
        var piece = new byte[PieceSize];
        long step = Math.Max(PieceSize, (stream.Length - PieceSize) / (Pieces - 1));
        for (long position = 0; position < stream.Length; position += step)
        {
            stream.Position = position;
            hash.AppendData(piece, 0, stream.ReadAtLeast(piece, PieceSize, throwOnEndOfStream: false));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset().AsSpan(0, 16));
    }
}
