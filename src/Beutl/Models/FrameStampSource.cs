using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Beutl.Models;

// What the pictures of a saved scene depend on. Two times that give the same stamp give the same pictures. Documents are the files
// of the scene, which are read, and Media the files that it shows, whose size and time are enough. A missing file is part of the
// stamp too. Environment tells what else there is, on the thread of Compute.
internal sealed record FrameStampSource(ImmutableArray<string> Documents, ImmutableArray<string> Media, Func<IEnumerable<string>> Environment)
{
    // The page of a web composition names further files beside it.
    private const int MaxFilesBesidePage = 2000;

    public string Compute()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string document in Documents.Order(StringComparer.Ordinal))
        {
            Append(hash, "document " + document);
            if (File.Exists(document)) hash.AppendData(SHA256.HashData(File.ReadAllBytes(document)));
        }

        foreach (string file in Media.SelectMany(WithFilesBeside).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var info = new FileInfo(file);
            Append(hash, info.Exists
                ? string.Create(CultureInfo.InvariantCulture, $"media {file} {info.Length} {info.LastWriteTimeUtc.Ticks}")
                : "missing " + file);
        }

        foreach (string value in Environment().Order(StringComparer.Ordinal))
            Append(hash, value);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static IEnumerable<string> WithFilesBeside(string file)
    {
        if (Path.GetExtension(file).ToLowerInvariant() is not (".html" or ".htm")
            || Path.GetDirectoryName(file) is not { } directory || !Directory.Exists(directory))
        {
            return [file];
        }

        return Directory.EnumerateFiles(directory, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
            .Take(MaxFilesBesidePage).Prepend(file);
    }

    private static void Append(IncrementalHash hash, string value)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(value));
        hash.AppendData([0]);
    }
}
