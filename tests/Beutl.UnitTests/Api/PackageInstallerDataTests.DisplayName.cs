using Beutl.Api.Services;

namespace Beutl.UnitTests.Api;

public partial class PackageInstallerDataTests
{
    // What the store writes as the title of a data package's nuspec: the name of the release.
    private const string ReleaseTitle = "新しいリリース";

    [Test]
    public void DisplayName_IsTheStoreNameOfThePackageThatInstalledTheDirectory()
    {
        const string name = "Beutl.Package.DataTest.DisplayName";
        LocalPackage package = CreateDataPackage(
            name,
            [PackageKinds.MaterialTag, PackageKinds.TemplateTag],
            "1.0.0",
            [("materials/item.txt", "data"), ("templates/item.txt", "data")]
        );
        WriteTitledNuspec(package, ReleaseTitle);
        _installer.InstallDataPackage(package);
        PackageDisplayNames.Default.Remember(name, "Neon Titles");

        Assert.Multiple(() =>
        {
            Assert.That(
                PackageInstaller.FindDataPackageDisplayName(TemplatesDirectoryOf(name)),
                Is.EqualTo("Neon Titles")
            );
            Assert.That(
                PackageInstaller.FindDataPackageDisplayName(MaterialsDirectoryOf(name)),
                Is.EqualTo("Neon Titles")
            );
            // The way a breadcrumb or a restored tab spells the directory.
            Assert.That(
                PackageInstaller.FindDataPackageDisplayName(TemplatesDirectoryOf(name) + Path.DirectorySeparatorChar),
                Is.EqualTo("Neon Titles")
            );
            Assert.That(
                PackageInstaller.FindDataPackageDisplayName(Path.Combine(TemplatesDirectoryOf(name), "sub")),
                Is.Null
            );
            Assert.That(
                PackageInstaller.FindDataPackageDisplayName(BeutlEnvironment.GetTemplatesDirectoryPath()),
                Is.Null
            );
        });
    }

    // Packages released without renaming the release all carry the same nuspec title.
    [Test]
    public void DisplayName_IsNeverTheTitleOfTheNuspec()
    {
        const string first = "Beutl.Package.DataTest.DisplayNameReleaseA";
        const string second = "Beutl.Package.DataTest.DisplayNameReleaseB";
        foreach (string name in (string[])[first, second])
        {
            LocalPackage package = CreateDataPackage(name, PackageKinds.TemplateTag, ("templates/item.txt", "data"));
            WriteTitledNuspec(package, ReleaseTitle);
            _installer.InstallDataPackage(package);
        }

        // Until the store answers, the directories keep showing their own names.
        Assert.Multiple(() =>
        {
            Assert.That(PackageInstaller.FindDataPackageDisplayName(TemplatesDirectoryOf(first)), Is.Null);
            Assert.That(PackageInstaller.FindDataPackageDisplayName(TemplatesDirectoryOf(second)), Is.Null);
        });

        PackageDisplayNames.Default.Remember(first, "Font Pack");
        PackageDisplayNames.Default.Remember(second, "Lower Thirds");

        Assert.Multiple(() =>
        {
            Assert.That(
                PackageInstaller.FindDataPackageDisplayName(TemplatesDirectoryOf(first)),
                Is.EqualTo("Font Pack")
            );
            Assert.That(
                PackageInstaller.FindDataPackageDisplayName(TemplatesDirectoryOf(second)),
                Is.EqualTo("Lower Thirds")
            );
        });
    }

    [Test]
    public void DisplayName_FollowsTheStore()
    {
        const string name = "Beutl.Package.DataTest.DisplayNameRenamed";
        LocalPackage package = CreateDataPackage(name, PackageKinds.TemplateTag, ("templates/item.txt", "data"));
        _installer.InstallDataPackage(package);

        PackageDisplayNames.Default.Remember(name, "Old Name");
        Assert.That(PackageInstaller.FindDataPackageDisplayName(TemplatesDirectoryOf(name)), Is.EqualTo("Old Name"));

        PackageDisplayNames.Default.Remember(name, "New Name");
        Assert.That(PackageInstaller.FindDataPackageDisplayName(TemplatesDirectoryOf(name)), Is.EqualTo("New Name"));

        // A package the store has no name for.
        PackageDisplayNames.Default.Remember(name, null);
        Assert.That(PackageInstaller.FindDataPackageDisplayName(TemplatesDirectoryOf(name)), Is.Null);
    }

    // The store names a package while it is looked at, before it is installed. Installing it saves the name, so that a
    // start without the store right afterwards still knows it. An extension, which has no data, goes the same way.
    [TestCase(PackageKinds.TemplateTag)]
    [TestCase("audio")]
    public void DisplayName_OfAPackageNamedBeforeItsInstall_IsKnownAtTheNextStart(string tag)
    {
        string name = $"Beutl.Package.DataTest.DisplayNameBeforeInstall.{tag}";
        PackageDisplayNames.Default.Remember(name, "Neon Titles");
        string file = Path.Combine(Helper.AppRoot, "packageDisplayNames.json");
        Assert.That(new PackageDisplayNames(file).Find(name), Is.Null);

        LocalPackage package = CreateDataPackage(name, tag, ("templates/item.txt", "data"));
        using (
            PackageInstaller.DataPackageDeployment deployment = _installer.PrepareDataPackage(
                package,
                CancellationToken.None
            )
        )
        {
            deployment.Commit();
        }

        Assert.That(new PackageDisplayNames(file).Find(name), Is.EqualTo("Neon Titles"));
    }

    [Test]
    public void DisplayName_IsNullForADirectoryNoPackageOwns()
    {
        const string name = "Beutl.Package.DataTest.DisplayNameUnowned";
        LocalPackage package = CreateDataPackage(name, PackageKinds.TemplateTag, ("templates/item.txt", "data"));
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

        // The store happens to list packages named like the user's folders.
        PackageDisplayNames.Default.Remember(name, "Owned Name");
        PackageDisplayNames.Default.Remember(name + ".Own", "Not Theirs");
        PackageDisplayNames.Default.Remember(name + ".Renamed", "Not Theirs");

        Assert.Multiple(() =>
        {
            Assert.That(PackageInstaller.FindDataPackageDisplayName(installed), Is.EqualTo("Owned Name"));
            Assert.That(PackageInstaller.FindDataPackageDisplayName(own), Is.Null);
            Assert.That(PackageInstaller.FindDataPackageDisplayName(renamed), Is.Null);
            Assert.That(PackageInstaller.FindDataPackageDisplayName(elsewhere), Is.Null);
        });
    }

    private static void WriteTitledNuspec(LocalPackage package, string title) =>
        File.WriteAllText(
            Path.Combine(package.InstalledPath!, package.Name + ".nuspec"),
            $"<package><metadata><id>{package.Name}</id><version>{package.Version}</version><title>{title}</title><authors>tests</authors><description>tests</description><tags>{string.Join(' ', package.Tags)}</tags></metadata></package>"
        );
}
