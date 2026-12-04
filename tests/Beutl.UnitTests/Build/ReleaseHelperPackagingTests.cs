using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Build;

// Beutl starts these programs from its own directory. The macOS app of 2.0.0-preview.17 went out without them: a restart
// to apply package changes only quit Beutl, and a crash showed no report.
[TestFixture]
public class ReleaseHelperPackagingTests
{
    [Test]
    public void EveryTargetThatShipsBeutlAddsTheProgramsItStarts()
    {
        string build = File.ReadAllText(Path.Combine(RepositoryPaths.Root, "nukebuild", "Build.cs"));

        Assert.Multiple(() =>
        {
            Assert.That(build, Does.Contain("(\"Beutl.ExceptionHandler\", "));
            Assert.That(build, Does.Contain("(\"Beutl.PackageTools.UI\", "));
            Assert.That(build, Does.Contain("AddHelpers(mainOutput, "));
            Assert.That(build, Does.Contain("AddHelpers(output / \"Beutl.app\" / \"Contents\" / \"MacOS\", "));
        });
    }
}
