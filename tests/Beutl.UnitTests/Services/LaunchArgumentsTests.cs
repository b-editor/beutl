using Beutl.Services;

namespace Beutl.UnitTests.Services;

// The project files that Beutl is started with (#5308), made full paths by the start, whose working directory they are relative
// to (#5307).
[TestFixture]
public sealed class LaunchArgumentsTests
{
    [TestCase("project.bep", true)]
    [TestCase("folder/project.bep", true)]
    [TestCase("-option", false)]
    [TestCase("--option=value", false)]
    [TestCase("beutl://install?package=Sample", false)]
    [TestCase("BEUTL://unknown", false)]
    [TestCase("", false)]
    [TestCase("  ", false)]
    public void Tells_project_files_from_links_and_options(string argument, bool isProjectFile)
    {
        Assert.That(LaunchArguments.IsProjectFile(argument), Is.EqualTo(isProjectFile));
    }

    [Test]
    public void Makes_the_project_files_full_paths_and_leaves_the_rest()
    {
        string relative = Path.Combine("folder", "project.bep");
        string full = Path.Combine(Environment.CurrentDirectory, relative);
        const string link = "beutl://install?package=Sample";

        Assert.Multiple(() =>
        {
            Assert.That(
                LaunchArguments.Resolve([relative, link, "--option"]),
                Is.EqualTo(new[] { full, link, "--option" })
            );
            Assert.That(
                LaunchArguments.GetProjectFiles([link, relative, "--option", full]),
                Is.EqualTo(new[] { full, full })
            );
        });
    }
}
