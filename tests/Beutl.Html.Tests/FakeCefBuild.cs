using System.IO.Compression;
using System.Security.Cryptography;

namespace Beutl.Html.Tests;

// A build of CEF whose files are empty, in an archive that is arranged as the real ones for the current operating system are.
internal sealed class FakeCefBuild
{
    private const string Top = "cef_binary_test";

    public FakeCefBuild(string platform = "test", bool isComplete = true)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach (string path in isComplete ? GetFiles() : [Path.Combine(Top, "Release", "other.txt")])
                zip.CreateEntry(path.Replace(Path.DirectorySeparatorChar, '/'));
        }

        Archive = stream.ToArray();
        Distribution = new CefDistribution(
            platform,
            "minimal",
            "cef_binary_test.zip",
            "https://cef.example/cef_binary_test.zip",
            Archive.Length,
            Convert.ToHexStringLower(SHA1.HashData(Archive))
        );
    }

    public byte[] Archive { get; }

    public CefDistribution Distribution { get; }

    private static string[] GetFiles()
    {
        string release = Path.Combine(Top, "Release");
        string resources = Path.Combine(Top, "Resources");
        string license = Path.Combine(Top, "LICENSE.txt");
        return OperatingSystem.IsMacOS()
            ?
            [
                CefLayout.MacHelperExecutable(release),
                Path.Combine(CefLayout.MacFrameworkDirectory(release), "Chromium Embedded Framework"),
                Path.Combine(CefLayout.MacFrameworkDirectory(release), "Resources", "icudtl.dat"),
                license,
            ]
            :
            [
                CefLayout.LibraryPath(Top),
                // The archive keeps the resource files in a folder beside Release.
                Path.Combine(resources, "icudtl.dat"),
                Path.Combine(resources, "resources.pak"),
                Path.Combine(resources, "locales", "en-US.pak"),
                Path.Combine(Top, "include", "cef_version.h"),
                license,
            ];
    }
}
