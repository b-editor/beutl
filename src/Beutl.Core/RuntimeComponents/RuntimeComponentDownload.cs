using System.Security.Cryptography;

namespace Beutl.RuntimeComponents;

/// <summary>A file that an installation downloads.</summary>
/// <param name="Url">Where it is.</param>
public sealed record RuntimeComponentDownload(string Url)
{
    /// <summary>The size of the file in bytes, where it is known. A server that announces another one is not read from.</summary>
    public long? Size { get; init; }

    /// <summary>
    /// The checksum of the file, where it is known. A file with another one is refused. Without one, a download that breaks off starts
    /// again instead of going on from there.
    /// </summary>
    public RuntimeComponentChecksum? Checksum { get; init; }

    /// <summary>The media type to ask the server for, where it has more than one to give.</summary>
    public string? Accept { get; init; }

    /// <summary>Where else the same file is, for when it cannot be had here.</summary>
    public RuntimeComponentDownload? Fallback { get; init; }
}

/// <summary>The checksum that a downloaded file must have.</summary>
public sealed class RuntimeComponentChecksum
{
    private readonly byte[] _value;

    private RuntimeComponentChecksum(HashAlgorithmName algorithm, byte[] value)
    {
        Algorithm = algorithm;
        _value = value;
    }

    public HashAlgorithmName Algorithm { get; }

    public static RuntimeComponentChecksum FromHex(HashAlgorithmName algorithm, string value) => new(algorithm, Convert.FromHexString(value));

    public static RuntimeComponentChecksum FromBase64(HashAlgorithmName algorithm, string value) => new(algorithm, Convert.FromBase64String(value));

    internal bool Matches(ReadOnlySpan<byte> hash) => hash.SequenceEqual(_value);

    public override string ToString() => $"{Algorithm.Name} {Convert.ToHexStringLower(_value)}";
}
