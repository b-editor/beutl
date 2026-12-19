namespace Beutl.Html;

/// <summary>
/// Where the files of an installed CEF distribution are, on each operating system.
/// </summary>
/// <remarks>The worker compiles this file as well (it is linked into Beutl.CefWorker), so keep it free of anything but the BCL.</remarks>
internal static class CefLayout
{
    private const string MacBundleName = "cefclient.app";
    private const string MacHelperName = "cefclient Helper";

    /// <summary>The folder that holds the install of <paramref name="version"/> below the Beutl home.</summary>
    public static string GetInstallDirectory(string homeDirectory, string version)
        => Path.Combine(homeDirectory, "cef", version);

    /// <summary>The bundle the macOS distribution carries its framework and helper apps in.</summary>
    public static string MacMainBundle(string root) => Path.Combine(root, MacBundleName);

    public static string MacFrameworkDirectory(string root)
        => Path.Combine(MacMainBundle(root), "Contents", "Frameworks", "Chromium Embedded Framework.framework");

    /// <summary>The executable CEF starts for every child process on macOS; it picks the variant for the GPU and renderer itself.</summary>
    public static string MacHelperExecutable(string root)
        => Path.Combine(MacMainBundle(root), "Contents", "Frameworks", MacHelperName + ".app", "Contents", "MacOS", MacHelperName);

    public static string ReleaseDirectory(string root) => Path.Combine(root, "Release");

    /// <summary>
    /// Where CEF's resource files are on Windows and Linux: in <c>Release</c>, next to the library. CEF looks for its ICU data
    /// and the pak files beside the library whatever its resources path says, and the archive keeps them in a folder of their
    /// own, so the installer moves them in.
    /// </summary>
    public static string ResourcesDirectory(string root) => ReleaseDirectory(root);

    public static string LibraryPath(string root)
    {
        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(MacFrameworkDirectory(root), "Chromium Embedded Framework");
        }

        return Path.Combine(ReleaseDirectory(root), OperatingSystem.IsWindows() ? "libcef.dll" : "libcef.so");
    }

    /// <summary>Whether <paramref name="root"/> holds everything the worker needs to start CEF.</summary>
    public static bool IsComplete(string root)
    {
        if (!File.Exists(LibraryPath(root)))
        {
            return false;
        }

        if (OperatingSystem.IsMacOS())
        {
            return File.Exists(MacHelperExecutable(root))
                && File.Exists(Path.Combine(MacFrameworkDirectory(root), "Resources", "icudtl.dat"));
        }

        return File.Exists(Path.Combine(ResourcesDirectory(root), "icudtl.dat"))
            && File.Exists(Path.Combine(ResourcesDirectory(root), "resources.pak"));
    }
}
