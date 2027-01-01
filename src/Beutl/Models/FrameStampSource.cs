using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Beutl.Models;

// What the pictures of a saved scene depend on. Two times that give the same stamp give the same pictures. Documents are the files
// of the scene, which are read, and Media the files that it shows, whose size and time are enough. A missing file is part of the
// stamp too. Opened has what the media files were when the editor first saw them: a picture or a video that is open does not follow
// its file, so the frames still show that. Environment tells what else there is, on the thread of Compute.
internal sealed record FrameStampSource(
    ImmutableArray<string> Documents, ImmutableArray<string> Media, ConcurrentDictionary<string, string> Opened, Func<IEnumerable<string>> Environment)
{
    // The page of a web composition names further files beside it.
    internal const int MaxFilesBesidePage = 20000;

    public string Compute()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string document in Documents.Order(StringComparer.Ordinal))
        {
            Append(hash, "document " + document);
            if (File.Exists(document)) hash.AppendData(SHA256.HashData(File.ReadAllBytes(document)));
        }

        foreach (string file in Media.Order(StringComparer.Ordinal))
        {
            if (IsPage(file))
            {
                // Unlike those, it is drawn again when it changes.
                string[] parts = [.. WithFilesBeside(file)];
                foreach (string part in parts.Order(StringComparer.Ordinal))
                    Append(hash, Describe(part));
                // Nothing tells whether the others are the same.
                if (parts.Length > MaxFilesBesidePage) Append(hash, Guid.NewGuid().ToString());
            }
            else
            {
                Append(hash, File.Exists(file) ? Opened.GetOrAdd(file, Describe) : Describe(file));
            }
        }

        foreach (string value in Environment().Order(StringComparer.Ordinal))
            Append(hash, value);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static string Describe(string file)
    {
        var info = new FileInfo(file);
        return info.Exists
            ? string.Create(CultureInfo.InvariantCulture, $"file {file} {info.Length} {info.LastWriteTimeUtc.Ticks}")
            : "missing " + file;
    }

    private static bool IsPage(string file) => Path.GetExtension(file).ToLowerInvariant() is ".html" or ".htm";

    private static IEnumerable<string> WithFilesBeside(string file)
    {
        if (Path.GetDirectoryName(file) is not { } directory || !Directory.Exists(directory)) return [file];

        return Directory.EnumerateFiles(directory, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
            .Take(MaxFilesBesidePage).Prepend(file);
    }

    private static void Append(IncrementalHash hash, string value)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(value));
        hash.AppendData([0]);
    }
}
