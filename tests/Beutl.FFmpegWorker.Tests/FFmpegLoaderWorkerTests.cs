using Beutl.Extensions.FFmpeg;
using Beutl.FFmpegWorker;

namespace Beutl.FFmpegWorker.Tests;

[TestFixture]
public class FFmpegLoaderWorkerTests
{
    [Test]
    public void GetRootPath_FindsArchLinuxSystemLibraries()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("Exercises Linux library discovery.");

        string root = FFmpegLoaderWorker.GetRootPath(path => path == "/usr/lib");

        Assert.That(root, Is.EqualTo("/usr/lib"));
    }

    [Test]
    public void GetRootPath_BundledLibrariesTakePrecedenceOverSystemLibraries()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("Exercises Linux library discovery.");
        string bundledPath = Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "ffmpeg");

        string root = FFmpegLoaderWorker.GetRootPath(path => path == bundledPath || path == "/usr/lib");

        Assert.That(root, Is.EqualTo(bundledPath));
    }

    [Test]
    public void GetRootPath_FlatpakCodecsExtraTakesPrecedenceOverRuntimeLibraries()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("Exercises Linux library discovery.");
        string? multiarch = FFmpegNativeRid.GetLinuxMultiarchDirectory();
        if (multiarch == null)
            Assert.Ignore("No multiarch directory for this architecture.");
        string runtime = $"/usr/lib/{multiarch}";
        string codecsExtra = $"{runtime}/codecs-extra/lib";

        string root = FFmpegLoaderWorker.GetRootPath(path => path == runtime || path == codecsExtra);

        Assert.That(root, Is.EqualTo(codecsExtra));
    }
}
