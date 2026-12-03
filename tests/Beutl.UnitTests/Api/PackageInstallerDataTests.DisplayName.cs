using Beutl.Api.Services;

namespace Beutl.UnitTests.Api;

public partial class PackageInstallerDataTests
{
    [Test]
    public void DisplayName_IsTheTitleOfThePackageThatInstalledTheDirectory()
    {
        const string name = "Beutl.Package.DataTest.DisplayName";
        LocalPackage package = CreateDataPackage(name, [PackageKinds.MaterialTag, PackageKinds.TemplateTag], "1.0.0",
            [("materials/item.txt", "data"), ("templates/item.txt", "data")]);
        WriteTitledNuspec(package, "Neon Titles");
        _installer.InstallDataPackage(package);

        Assert.Multiple(() =>
        {
            Assert.That(PackageInstaller.FindDataPackageDisplayName(TemplatesDirectoryOf(name)), Is.EqualTo("Neon Titles"));
            Assert.That(PackageInstaller.FindDataPackageDisplayName(MaterialsDirectoryOf(name)), Is.EqualTo("Neon Titles"));
            // The way a breadcrumb or a restored tab spells the directory.
            Assert.That(
                PackageInstaller.FindDataPackageDisplayName(TemplatesDirectoryOf(name) + Path.DirectorySeparatorChar),
                Is.EqualTo("Neon Titles"));
            Assert.That(PackageInstaller.FindDataPackageDisplayName(Path.Combine(TemplatesDirectoryOf(name), "sub")), Is.Null);
            Assert.That(PackageInstaller.FindDataPackageDisplayName(BeutlEnvironment.GetTemplatesDirectoryPath()), Is.Null);
        });
    }

    [Test]
    public void DisplayName_FollowsTheInstalledVersion()
    {
        const string name = "Beutl.Package.DataTest.DisplayNameUpdate";
        LocalPackage old = CreateDataPackage(name, PackageKinds.TemplateTag, "1.0.0", [("templates/item.txt", "old")]);
        LocalPackage current = CreateDataPackage(name, PackageKinds.TemplateTag, "2.0.0", [("templates/item.txt", "new")]);
        WriteTitledNuspec(old, "Old Title");
        WriteTitledNuspec(current, "New Title");

        _installer.InstallDataPackage(old);
        Assert.That(PackageInstaller.FindDataPackageDisplayName(TemplatesDirectoryOf(name)), Is.EqualTo("Old Title"));

        _installer.InstallDataPackage(current);
        Assert.That(PackageInstaller.FindDataPackageDisplayName(TemplatesDirectoryOf(name)), Is.EqualTo("New Title"));
    }

    [Test]
    public void DisplayName_IsNullWhenThePackageStatesNoTitle()
    {
        const string name = "Beutl.Package.DataTest.DisplayNameUntitled";
        LocalPackage package = CreateDataPackage(name, PackageKinds.TemplateTag, ("templates/item.txt", "data"));
        WriteNuspec(package, PackageKinds.TemplateTag);
        _installer.InstallDataPackage(package);

        Assert.That(PackageInstaller.FindDataPackageDisplayName(TemplatesDirectoryOf(name)), Is.Null);
    }

    [Test]
    public void DisplayName_IsNullForADirectoryNoPackageOwns()
    {
        const string name = "Beutl.Package.DataTest.DisplayNameUnowned";
        LocalPackage package = CreateDataPackage(name, PackageKinds.TemplateTag, ("templates/item.txt", "data"));
        WriteTitledNuspec(package, "Owned Title");
        _installer.InstallDataPackage(package);
        string installed = TemplatesDirectoryOf(name);

        // The user's own folder, one they renamed a copy of the package's to, and a copy kept somewhere else.
        string own = Path.Combine(BeutlEnvironment.GetTemplatesDirectoryPath(), name + ".Own");
        string renamed = Path.Combine(BeutlEnvironment.GetTemplatesDirectoryPath(), name + ".Renamed");
        string elsewhere = Path.Combine(Path.GetTempPath(), $"beutl-display-name-{Guid.NewGuid():N}", name);
        Track(own);
        Track(renamed);
        Track(Path.GetDirectoryName(elsewhere)!);
        Directory.CreateDirectory(own);
        foreach (string copy in (string[])[renamed, elsewhere])
        {
            Directory.CreateDirectory(copy);
            File.Copy(Path.Combine(installed, ".beutl-package-owner"), Path.Combine(copy, ".beutl-package-owner"));
        }

        Assert.Multiple(() =>
        {
            Assert.That(PackageInstaller.FindDataPackageDisplayName(installed), Is.EqualTo("Owned Title"));
            Assert.That(PackageInstaller.FindDataPackageDisplayName(own), Is.Null);
            Assert.That(PackageInstaller.FindDataPackageDisplayName(renamed), Is.Null);
            Assert.That(PackageInstaller.FindDataPackageDisplayName(elsewhere), Is.Null);
        });
    }

    [Test]
    public void DisplayName_IsNullWhileTheExtractedPackageIsMissing()
    {
        const string name = "Beutl.Package.DataTest.DisplayNameMissing";
        LocalPackage package = CreateDataPackage(name, PackageKinds.TemplateTag, ("templates/item.txt", "data"));
        WriteTitledNuspec(package, "Missing Title");
        _installer.InstallDataPackage(package);
        // Outside the packages directory: NuGet also finds a package in a sibling whose name starts with its ID.
        string parked = Path.Combine(Helper.AppRoot, $"parked-{Guid.NewGuid():N}");
        Track(parked);
        Directory.Move(package.InstalledPath!, parked);

        Assert.That(PackageInstaller.FindDataPackageDisplayName(TemplatesDirectoryOf(name)), Is.Null);

        Directory.Move(parked, package.InstalledPath!);
        Assert.That(PackageInstaller.FindDataPackageDisplayName(TemplatesDirectoryOf(name)), Is.EqualTo("Missing Title"));
    }

    private static void WriteTitledNuspec(LocalPackage package, string title)
        => File.WriteAllText(
            Path.Combine(package.InstalledPath!, package.Name + ".nuspec"),
            $"<package><metadata><id>{package.Name}</id><version>{package.Version}</version><title>{title}</title><authors>tests</authors><description>tests</description><tags>{string.Join(' ', package.Tags)}</tags></metadata></package>");
}
