using System.Security.Cryptography;
using Beutl.RuntimeComponents;

namespace Beutl.Html;

// Apart from CefPin.cs, which the worker compiles as well and which has nothing but the BCL.
internal static class CefDistributionExtensions
{
    public static RuntimeComponentDownload ToDownload(this CefDistribution distribution) =>
        new(distribution.Url)
        {
            Size = distribution.Size,
            Checksum = RuntimeComponentChecksum.FromHex(HashAlgorithmName.SHA1, distribution.Sha1),
        };
}
