namespace Beutl.UnitTests.Core;

public class BeutlEnvironmentTests
{
    [Test]
    public void GetHomeDirectoryPath_FallsBackToUserProfile_WhenEnvVarUnset()
    {
        string? original = Environment.GetEnvironmentVariable(BeutlEnvironment.HomeVariable);
        try
        {
            Environment.SetEnvironmentVariable(BeutlEnvironment.HomeVariable, null);
            string expected = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".beutl");
            Assert.That(BeutlEnvironment.GetHomeDirectoryPath(), Is.EqualTo(expected));
        }
        finally
        {
            Environment.SetEnvironmentVariable(BeutlEnvironment.HomeVariable, original);
        }
    }

    [Test]
    public void GetHomeDirectoryPath_UsesEnvVar_WhenDirectoryExists()
    {
        string? original = Environment.GetEnvironmentVariable(BeutlEnvironment.HomeVariable);
        string tempDir = Path.Combine(Path.GetTempPath(), $"beutl-env-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            Environment.SetEnvironmentVariable(BeutlEnvironment.HomeVariable, tempDir);
            Assert.That(BeutlEnvironment.GetHomeDirectoryPath(), Is.EqualTo(tempDir));
        }
        finally
        {
            Environment.SetEnvironmentVariable(BeutlEnvironment.HomeVariable, original);
            Directory.Delete(tempDir);
        }
    }

    // The real home instead would let a run that was meant to stay apart write to the user's settings.
    [Test]
    public void GetHomeDirectoryPath_CreatesTheFolderTheEnvVarNames()
    {
        string? original = Environment.GetEnvironmentVariable(BeutlEnvironment.HomeVariable);
        string missing = Path.Combine(Path.GetTempPath(), $"beutl-missing-{Guid.NewGuid():N}");
        try
        {
            Environment.SetEnvironmentVariable(BeutlEnvironment.HomeVariable, missing);
            Assert.That(BeutlEnvironment.GetHomeDirectoryPath(), Is.EqualTo(missing));
            Assert.That(Directory.Exists(missing), Is.True);
        }
        finally
        {
            Environment.SetEnvironmentVariable(BeutlEnvironment.HomeVariable, original);
            if (Directory.Exists(missing))
                Directory.Delete(missing);
        }
    }

    [Test]
    public void GetPackagesDirectoryPath_IsHomeSlashPackages()
    {
        string home = BeutlEnvironment.GetHomeDirectoryPath();
        Assert.That(BeutlEnvironment.GetPackagesDirectoryPath(),
            Is.EqualTo(Path.Combine(home, "packages")));
    }

    [Test]
    public void GetSideloadsDirectoryPath_IsHomeSlashSideloads()
    {
        string home = BeutlEnvironment.GetHomeDirectoryPath();
        Assert.That(BeutlEnvironment.GetSideloadsDirectoryPath(),
            Is.EqualTo(Path.Combine(home, "sideloads")));
    }

    [Test]
    public void GetExtensionDirectoryPath_IsAFolderPerPackage()
    {
        string home = BeutlEnvironment.GetHomeDirectoryPath();
        string path = BeutlEnvironment.GetExtensionDirectoryPath("Contoso.Wave-Tool_2");
        Assert.That(path, Is.EqualTo(Path.Combine(home, "extensions", "Contoso.Wave-Tool_2")));
        Assert.That(Directory.Exists(path), Is.False);
    }

    [TestCase("")]
    [TestCase(" ")]
    [TestCase(".")]
    [TestCase("..")]
    [TestCase("../materials")]
    [TestCase("a/b")]
    [TestCase("a\\b")]
    [TestCase("C:")]
    public void GetExtensionDirectoryPath_RefusesWhatIsNotAPackageId(string packageId)
    {
        Assert.Throws<ArgumentException>(() => BeutlEnvironment.GetExtensionDirectoryPath(packageId));
    }
}
