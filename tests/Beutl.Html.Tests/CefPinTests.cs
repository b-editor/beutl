using System.Runtime.InteropServices;

namespace Beutl.Html.Tests;

public class CefPinTests
{
    private static readonly string[] s_platforms =
    [
        "macosarm64",
        "macosx64",
        "windows64",
        "windowsarm64",
        "linux64",
        "linuxarm64",
    ];

    [TestCaseSource(nameof(s_platforms))]
    public void Every_platform_has_a_download_whose_name_carries_the_pinned_version(string platform)
    {
        CefDistribution? distribution = CefPin.GetDistribution(platform);

        Assert.That(distribution, Is.Not.Null);
        Assert.That(distribution!.FileName, Does.StartWith($"cef_binary_{CefPin.Version}_{platform}"));
        Assert.That(distribution.FileName, Does.EndWith(".tar.xz"));
        // The version has plus signs, which a URL carries escaped.
        Assert.That(
            distribution.Url,
            Is.EqualTo("https://cef-builds.spotifycdn.com/" + Uri.EscapeDataString(distribution.FileName))
        );
        Assert.That(distribution.Url, Does.Contain("%2B"));
        Assert.That(distribution.Sha1, Does.Match("^[0-9a-f]{40}$"));
        Assert.That(distribution.Size, Is.InRange(50_000_000, 600_000_000));
    }

    // The native helper of Linux (native/cef-host) selects the API version of libcef before it runs a process, and has no way
    // to ask the worker which: a move to another CEF build has to change both.
    // The native programs that run CEF's own entry point select the API version themselves: the Linux helper and the Windows host
    // DLL (native/cef-host). A version that differs from the one the worker is built for fails at the first call.
    [TestCase("linux/beutl-cef-helper.c")]
    [TestCase("windows/beutl-cef-host.cpp")]
    public void The_native_hosts_of_the_sandbox_are_built_for_the_pinned_api_version(string source)
    {
        string? directory = AppContext.BaseDirectory;
        while (directory is not null && !File.Exists(Path.Combine(directory, "Beutl.slnx")))
        {
            directory = Path.GetDirectoryName(directory);
        }

        if (directory is null)
        {
            Assert.Ignore("The repository's sources are not next to the tests.");
        }

        string text = File.ReadAllText(Path.Combine(directory!, "native", "cef-host", source));
        System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(
            text,
            @"^#define BEUTL_CEF_API_VERSION (\d+)\r?$",
            System.Text.RegularExpressions.RegexOptions.Multiline
        );

        Assert.That(match.Success, Is.True, $"{source} names the CEF API version it selects");
        Assert.That(int.Parse(match.Groups[1].Value), Is.EqualTo(CefPin.ApiVersion));
    }

    [Test]
    public void The_macOS_download_is_the_client_build_that_carries_the_helper_apps()
    {
        Assert.That(CefPin.GetDistribution("macosarm64")!.Kind, Is.EqualTo("client"));
        Assert.That(CefPin.GetDistribution("macosx64")!.Kind, Is.EqualTo("client"));
        Assert.That(CefPin.GetDistribution("windows64")!.Kind, Is.EqualTo("minimal"));
        Assert.That(CefPin.GetDistribution("linux64")!.Kind, Is.EqualTo("minimal"));
        Assert.That(CefPin.GetDistribution("linuxarm64")!.Kind, Is.EqualTo("minimal"));
    }

    [Test]
    public void Platforms_that_are_not_offered_have_no_download()
    {
        Assert.That(CefPin.GetDistribution("linuxarm"), Is.Null);
        Assert.That(CefPin.GetDistribution("windows32"), Is.Null);
        Assert.That(CefPin.GetDistribution(null), Is.Null);
        Assert.That(CefPin.GetDistribution("freebsd"), Is.Null);
    }

    [Test]
    public void The_processor_picks_the_build_of_the_operating_system()
    {
        if (OperatingSystem.IsMacOS())
        {
            Assert.That(CefPin.GetPlatform(Architecture.Arm64), Is.EqualTo("macosarm64"));
            Assert.That(CefPin.GetPlatform(Architecture.X64), Is.EqualTo("macosx64"));
        }
        else if (OperatingSystem.IsWindows())
        {
            Assert.That(CefPin.GetPlatform(Architecture.Arm64), Is.EqualTo("windowsarm64"));
            Assert.That(CefPin.GetPlatform(Architecture.X64), Is.EqualTo("windows64"));
        }
        else if (OperatingSystem.IsLinux())
        {
            Assert.That(CefPin.GetPlatform(Architecture.X64), Is.EqualTo("linux64"));
            Assert.That(CefPin.GetPlatform(Architecture.Arm64), Is.EqualTo("linuxarm64"));
        }

        Assert.That(CefPin.GetPlatform(Architecture.X86), Is.Null);
    }

    [Test]
    public void The_api_hash_is_a_sha1_for_every_operating_system() =>
        Assert.That(CefPin.ApiHash, Does.Match("^[0-9a-f]{40}$"));
}
