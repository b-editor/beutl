using System.Net;
using System.Security.Cryptography;
using Beutl.Html;

namespace Beutl.HeadlessUITests;

/// <summary>A download of CEF that needs no server and unpacks a build of empty files, for what the editor does once CEF is there.</summary>
internal static class FakeCefInstallation
{
    public static CefInstallService CreateService(string home)
    {
        byte[] payload = new byte[64 * 1024];
        new Random(5832).NextBytes(payload);
        var distribution = new CefDistribution(
            "test",
            "minimal",
            "cef_binary_test.tar.xz",
            "https://cef.example/cef_binary_test.tar.xz",
            payload.Length,
            Convert.ToHexStringLower(SHA1.HashData(payload)));
        return new CefInstallService(() => new CefInstaller(
            home,
            distribution,
            () => new HttpClient(new Handler(payload)),
            ExtractFakeBuild));
    }

    // Writes what an archive of the current operating system holds, below the folder every such archive has.
    private static Task ExtractFakeBuild(string archive, string destination, CancellationToken cancellationToken)
    {
        string top = Path.Combine(destination, "cef_binary_test");
        if (OperatingSystem.IsMacOS())
        {
            string root = Path.Combine(top, "Release");
            WriteFile(CefLayout.MacHelperExecutable(root));
            WriteFile(Path.Combine(CefLayout.MacFrameworkDirectory(root), "Chromium Embedded Framework"));
            WriteFile(Path.Combine(CefLayout.MacFrameworkDirectory(root), "Resources", "icudtl.dat"));
        }
        else
        {
            WriteFile(CefLayout.LibraryPath(top));
            WriteFile(Path.Combine(top, "Resources", "icudtl.dat"));
            WriteFile(Path.Combine(top, "Resources", "resources.pak"));
            WriteFile(Path.Combine(top, "Resources", "locales", "en-US.pak"));
            WriteFile(Path.Combine(top, "include", "cef_version.h"));
        }

        WriteFile(Path.Combine(top, "LICENSE.txt"));
        return Task.CompletedTask;
    }

    private static void WriteFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
    }

    private sealed class Handler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
    }
}
