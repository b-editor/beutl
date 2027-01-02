using Avalonia.Headless.NUnit;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.PackageTools.UI.Models;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class PackageInstallerLicenseTests
{
    [AvaloniaTest]
    public async Task A_manual_install_asks_for_the_license_of_a_dependency_that_a_refused_install_left()
    {
        using var config = new AppRootFileBackup("nuget.config");
        Directory.CreateDirectory(Helper.LocalSourcePath);
        File.WriteAllText(config.Path, $"<configuration><packageSources><clear /><add key=\"Local\" value=\"{Helper.LocalSourcePath}\" /></packageSources></configuration>");
        var root = new PackageIdentity($"Licensed.{Guid.NewGuid():N}", new NuGetVersion(1, 0, 0));
        var dependency = new PackageIdentity(root.Id + ".Dependency", root.Version);
        byte[] rootBytes = TestPackages.CreateExtensionNupkg(root, dependency: dependency);
        string rootFile = Helper.GetNupkgFilePath(root.Id, root.Version.ToString());
        string dependencyFile = Helper.GetNupkgFilePath(dependency.Id, dependency.Version.ToString());
        string staging = Directory.CreateTempSubdirectory("beutl-license-").FullName;
        string archive = Path.Combine(staging, $"{root.Id}.{root.Version}.nupkg");
        using var http = new HttpClient();
        await using var app = new BeutlApiApplication(http, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());
        var installer = app.GetResource<PackageInstaller>();
        try
        {
            File.WriteAllBytes(dependencyFile, TestPackages.CreateExtensionNupkg(dependency, requireLicenseAcceptance: true));
            File.WriteAllBytes(archive, rootBytes);
            await Assert.ThatAsync(() => installer.ResolveExtensionInstallAsync(new ExtensionInstallArchive(root, archive), default),
                Throws.TypeOf<PackageLicenseRequiredException>());
            Assert.That(Helper.PackagePathResolver.GetInstalledPath(dependency), Is.Not.Null);

            File.WriteAllBytes(rootFile, rootBytes);
            PackageInstallContext context = installer.PrepareForInstall(root.Id, root.Version.ToString(), force: true);
            await installer.ResolveDependencies(context, null);

            var licenses = new AcceptLicenseTaskModel(app, context);
            Assert.That(licenses.Licenses.Value?.Select(item => item.Package), Is.EqualTo(new[] { dependency }));
        }
        finally
        {
            TestPackages.Delete([rootFile, dependencyFile, staging,
                Helper.PackagePathResolver.GetInstallPath(root), Helper.PackagePathResolver.GetInstallPath(dependency)]);
        }
    }
}
