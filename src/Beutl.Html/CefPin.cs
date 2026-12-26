using System.Runtime.InteropServices;

namespace Beutl.Html;

/// <summary>
/// The CEF build that Beutl renders HTML with: the one place that names its version and what to download.
/// </summary>
/// <remarks>
/// <para>
/// The worker compiles this file as well (it is linked into Beutl.CefWorker), so keep it free of anything but the BCL.
/// </para>
/// <para>
/// To move to another build, regenerate <c>src/Beutl.CefWorker/Interop/CefStructs.g.cs</c> with
/// <c>build/cef_interop/regenerate.sh</c> from the headers of that build, then copy its entries from
/// <c>https://cef-builds.spotifycdn.com/index.json</c> below. The API hashes are those of
/// <c>include/cef_api_versions.h</c> for <see cref="ApiVersion"/>.
/// </para>
/// </remarks>
internal static class CefPin
{
    /// <summary>The CEF version, as <c>CEF_VERSION</c> in <c>include/cef_version.h</c> writes it.</summary>
    public const string Version = "156.0.35+gee5e2fa+chromium-156.0.8078.149";

    /// <summary>The <c>CEF_API_VERSION</c> that the generated bindings were compiled against.</summary>
    public const int ApiVersion = 15600;

    private const string BaseUrl = "https://cef-builds.spotifycdn.com/";

    /// <summary>
    /// The hash <c>cef_api_hash(<see cref="ApiVersion"/>, 0)</c> returns on this operating system. A library that
    /// returns another one has structs of another layout.
    /// </summary>
    public static string ApiHash =>
        OperatingSystem.IsWindows() ? "8f211699a44daedd96ae2a89bbf3a8f2abc229f3"
        : OperatingSystem.IsMacOS() ? "e01e9208f887490aa249d57f56761ab9c0c3f7ac"
        : "6dc09eb2834fe5b61d7d8c42bbb8d8c27a2bb1b6";

    /// <summary>The key CEF's build index uses for this machine, or null where CEF is not offered.</summary>
    public static string? CurrentPlatform => GetPlatform(RuntimeInformation.ProcessArchitecture);

    public static string? GetPlatform(Architecture architecture)
    {
        if (OperatingSystem.IsWindows())
        {
            return architecture switch
            {
                Architecture.X64 => "windows64",
                Architecture.Arm64 => "windowsarm64",
                _ => null,
            };
        }

        if (OperatingSystem.IsMacOS())
        {
            return architecture switch
            {
                Architecture.X64 => "macosx64",
                Architecture.Arm64 => "macosarm64",
                _ => null,
            };
        }

        if (OperatingSystem.IsLinux())
        {
            return architecture switch
            {
                Architecture.X64 => "linux64",
                Architecture.Arm64 => "linuxarm64",
                _ => null,
            };
        }

        return null;
    }

    /// <summary>The distribution to download for <paramref name="platform"/>, or null when there is none.</summary>
    public static CefDistribution? GetDistribution(string? platform) =>
        platform switch
        {
            // macOS takes the client distribution: the helper apps that CEF launches for its renderer and GPU
            // processes have to be the signed bundles that the CEF project builds, as a managed process cannot
            // enter the macOS sandbox. Its framework is the minimal distribution's.
            "macosarm64" => Create(platform, "client", 105535964, "a08770596d9914473edec83c8f2feadc4320234b"),
            "macosx64" => Create(platform, "client", 117391564, "881db999410aa786f7dda00672dcc4bc24f5c83d"),
            "windows64" => Create(platform, "minimal", 142917796, "637c2ca5b4d0ba851a19dd906517ad4373f8eae6"),
            "windowsarm64" => Create(platform, "minimal", 130222640, "d1dab54342616791468857749e3a247ff0d8689b"),
            "linux64" => Create(platform, "minimal", 262448892, "0a67d621190535e2c959dce5a8d8668cdbbf0fbd"),
            "linuxarm64" => Create(platform, "minimal", 320355300, "367ce2e0ef2e4f61068cbe95efbdff3c0a4b2a52"),
            _ => null,
        };

    public static CefDistribution? CurrentDistribution => GetDistribution(CurrentPlatform);

    private static CefDistribution Create(string platform, string kind, long size, string sha1)
    {
        string fileName = $"cef_binary_{Version}_{platform}_{kind}.tar.xz";
        return new CefDistribution(platform, kind, fileName, BaseUrl + Uri.EscapeDataString(fileName), size, sha1);
    }
}

/// <summary>One file of the CEF build index, as pinned by <see cref="CefPin"/>.</summary>
/// <param name="Sha1">The checksum <c>index.json</c> lists for the file, in lower-case hexadecimal.</param>
internal sealed record CefDistribution(
    string Platform,
    string Kind,
    string FileName,
    string Url,
    long Size,
    string Sha1
);
