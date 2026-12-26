using System.Security.Cryptography;
using Beutl.Media.Decoding;

namespace Beutl.Media.Proxy;

internal static class ProxyPathUtilities
{
    public static string BuildRelativePath(
        ProxyFingerprint fingerprint,
        ProxyPreset preset,
        Guid? generation = null,
        VideoDeinterlaceOptions deinterlace = default
    )
    {
        string key = $"{fingerprint.AbsolutePath}|{fingerprint.FileSizeBytes}|{fingerprint.MtimeUtc:O}";
        deinterlace = deinterlace.Normalize();
        if (deinterlace != VideoDeinterlaceOptions.Default)
            key += FormattableString.Invariant(
                $"|{(int)deinterlace.Mode}|{(int)deinterlace.FieldOrder}|{(int)deinterlace.Method}|{(int)deinterlace.FrameRateMode}"
            );

        byte[] hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key));
        string dir = Convert.ToHexString(hash).ToLowerInvariant();
        string name = preset.ToString().ToLowerInvariant();
        return generation is { } id ? $"{dir}/{name}.{id:N}.mp4" : $"{dir}/{name}.mp4";
    }

    public static string ResolveRelativePath(string storeRootPath, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeRootPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        if (IsRootedProxyPath(relativePath))
            throw new ArgumentException("Proxy path must be relative.", nameof(relativePath));

        string root = Path.GetFullPath(storeRootPath);
        string candidate = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));

        if (!IsUnderDirectory(candidate, root))
            throw new ArgumentException("Proxy path must stay inside the store root.", nameof(relativePath));

        return candidate;
    }

    public static bool TryResolveRelativePath(string storeRootPath, string relativePath, out string fullPath)
    {
        try
        {
            fullPath = ResolveRelativePath(storeRootPath, relativePath);
            return true;
        }
        catch
        {
            fullPath = string.Empty;
            return false;
        }
    }

    public static bool IsGeneratedProxyTempPath(string storeRootPath, string path) =>
        IsGeneratedProxyTaggedPath(storeRootPath, path, "tmp");

    // Older regenerations could leave <preset>.<guid>.bak.mp4 after an interrupted file swap.
    // Keep recognizing those legacy backups so reconciliation can reclaim them.
    public static bool IsGeneratedProxyBackupPath(string storeRootPath, string path) =>
        IsGeneratedProxyTaggedPath(storeRootPath, path, "bak");

    private static bool IsGeneratedProxyTaggedPath(string storeRootPath, string path, string tag)
    {
        if (!TryGetProxyFileParts(storeRootPath, path, out string[] parts))
            return false;

        if (parts.Length is not (3 or 4) || !parts[^1].Equals(tag, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!Guid.TryParseExact(parts[1], "N", out _))
            return false;

        if (parts.Length == 4 && !Guid.TryParseExact(parts[2], "N", out _))
            return false;

        return IsPresetName(parts[0]);
    }

    public static bool IsGeneratedProxyFinalPath(string storeRootPath, string path)
    {
        if (!TryGetProxyFileParts(storeRootPath, path, out string[] parts))
            return false;

        if (parts.Length != 1 && (parts.Length != 2 || !Guid.TryParseExact(parts[1], "N", out _)))
            return false;

        return IsPresetName(parts[0]);
    }

    private static bool IsPresetName(string value)
    {
        return Enum.GetNames<ProxyPreset>().Any(name => value.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryGetProxyFileParts(string storeRootPath, string path, out string[] parts)
    {
        parts = [];
        string fullPath = Path.GetFullPath(path);
        string root = Path.GetFullPath(storeRootPath);
        if (!IsUnderDirectory(fullPath, root))
            return false;

        string? directory = Path.GetDirectoryName(fullPath);
        string? hashDirectory = directory == null ? null : Path.GetFileName(directory);
        if (hashDirectory is not { Length: 64 } || !hashDirectory.All(IsLowerHex))
            return false;

        string? hashParent = Path.GetDirectoryName(directory);
        if (hashParent == null || !AreSameDirectory(hashParent, root))
            return false;

        string fileName = Path.GetFileName(fullPath);
        if (!fileName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            return false;

        parts = Path.GetFileNameWithoutExtension(fileName).Split('.');
        return true;
    }

    private static bool IsRootedProxyPath(string path)
    {
        return Path.IsPathRooted(path)
            || path.Contains('\\')
            || path.StartsWith('/')
            || path.StartsWith('\\')
            || (path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':');
    }

    private static bool IsUnderDirectory(string candidate, string root)
    {
        string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string normalizedCandidate = Path.GetFullPath(candidate);
        string rootWithSeparator = normalizedRoot + Path.DirectorySeparatorChar;

        return normalizedCandidate.StartsWith(rootWithSeparator, PathComparison);
    }

    private static bool AreSameDirectory(string left, string right)
    {
        string normalizedLeft = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left));
        string normalizedRight = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right));

        return string.Equals(normalizedLeft, normalizedRight, PathComparison);
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool IsLowerHex(char c) => c is >= '0' and <= '9' or >= 'a' and <= 'f';
}
