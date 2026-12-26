using System.Runtime.Versioning;
using Beutl.Api.Services;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Beutl.UnitTests.Api;

[TestFixture]
[NonParallelizable]
public partial class PackageInstallerDataTests : PackageInstallerFixture
{
    [Test]
    public void FailedCommitRecord_PreservesPublishedPayloadAndRecoversRegistration()
    {
        const string name = "Beutl.Package.DataTest.CommitRecord";
        LocalPackage old = CreateDataPackage(
            name,
            [PackageKinds.MaterialTag, PackageKinds.TemplateTag],
            "1.0.0",
            [("materials/item.txt", "old"), ("templates/item.txt", "old")]
        );
        LocalPackage current = CreateDataPackage(
            name,
            [PackageKinds.MaterialTag, PackageKinds.TemplateTag],
            "2.0.0",
            [("materials/item.txt", "new"), ("templates/item.txt", "new")]
        );
        _installer.InstallDataPackage(old);
        _repository.UpgradePackagesAndDeferNotifications(new PackageIdentity(name, NuGetVersion.Parse("1.0.0")))();
        string? staging = null;
        _installer.AfterDataInstallStep = step =>
        {
            if (step != "registered")
                return;
            staging = Directory.GetDirectories(Helper.AppRoot, ".data-install-*").Single();
            Track(staging);
            Directory.CreateDirectory(Path.Combine(staging, "install.json.tmp"));
        };
        using (var deployment = _installer.PrepareDataPackage(current, CancellationToken.None))
            Assert.DoesNotThrow(() =>
                deployment.Commit(() =>
                    _repository.UpgradePackagesAndDeferNotifications(
                        new PackageIdentity(name, NuGetVersion.Parse("2.0.0"))
                    )()
                )
            );
        _installer.AfterDataInstallStep = null;
        Assert.That(staging, Is.Not.Null);
        Assert.That(File.ReadAllText(Path.Combine(MaterialsDirectoryOf(name), "item.txt")), Is.EqualTo("new"));
        Assert.That(_repository.ExistsPackage(name, "2.0.0"), Is.True);
        Assert.Throws<IOException>(
            () => _installer.InstallDataPackage(current),
            "Pending recovery must prevent another publication."
        );
        Assert.Throws<IOException>(() => _installer.UninstallDataPackage(name));

        Directory.Delete(Path.Combine(staging!, "install.json.tmp"));
        PackageInstaller.RecoverDataPackageInstalls(_repository);
        Assert.That(Directory.Exists(staging), Is.False);
        Assert.That(File.ReadAllText(Path.Combine(TemplatesDirectoryOf(name), "item.txt")), Is.EqualTo("new"));
        Assert.That(_repository.ExistsPackage(name, "2.0.0"), Is.True);
    }

    [Test]
    public void RegistrationFailure_RestoresBothPayloadsAndCleansJournal()
    {
        const string name = "Beutl.Package.DataTest.RegistrationRollback";
        LocalPackage old = CreateDataPackage(
            name,
            [PackageKinds.MaterialTag, PackageKinds.TemplateTag],
            "1.0.0",
            [("materials/item.txt", "old"), ("templates/item.txt", "old")]
        );
        LocalPackage current = CreateDataPackage(
            name,
            [PackageKinds.MaterialTag, PackageKinds.TemplateTag],
            "2.0.0",
            [("materials/item.txt", "new"), ("templates/item.txt", "new")]
        );
        _installer.InstallDataPackage(old);
        using (var deployment = _installer.PrepareDataPackage(current, CancellationToken.None))
            Assert.Throws<IOException>(() => deployment.Commit(() => throw new IOException("Registration failed.")));
        Assert.That(File.ReadAllText(Path.Combine(MaterialsDirectoryOf(name), "item.txt")), Is.EqualTo("old"));
        Assert.That(File.ReadAllText(Path.Combine(TemplatesDirectoryOf(name), "item.txt")), Is.EqualTo("old"));
        Assert.That(Directory.GetDirectories(Helper.AppRoot, ".data-install-*"), Is.Empty);
    }

    [Test]
    public void HeldPublicationLock_PreventsNewWrites()
    {
        const string name = "Beutl.Package.DataTest.PublicationLock";
        LocalPackage package = CreateDataPackage(name, PackageKinds.MaterialTag, ("materials/item.txt", "new"));
        using var held = new FileStream(
            Path.Combine(Helper.AppRoot, ".data-install.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None
        );
        Assert.Throws<IOException>(() => _installer.InstallDataPackage(package));
        Assert.That(Directory.Exists(MaterialsDirectoryOf(name)), Is.False);
    }

    [Test]
    public void CancellationAfterStaging_LeavesPublishedDataAndRegistrationUnchanged()
    {
        const string name = "Beutl.Package.DataTest.CancelStaged";
        LocalPackage old = CreateDataPackage(name, PackageKinds.MaterialTag, "1.0.0", [("materials/data.txt", "old")]);
        LocalPackage current = CreateDataPackage(
            name,
            PackageKinds.MaterialTag,
            "2.0.0",
            [("materials/data.txt", "new")]
        );
        _repository.UpgradePackagesAndDeferNotifications(new PackageIdentity(name, NuGetVersion.Parse("1.0.0")))();
        _installer.InstallDataPackage(old);
        using var cancellation = new CancellationTokenSource();
        using (var deployment = _installer.PrepareDataPackage(current, cancellation.Token))
        {
            Assert.That(Directory.GetDirectories(Helper.AppRoot, ".data-install-*"), Is.Not.Empty);
            cancellation.Cancel();
            Assert.Throws<OperationCanceledException>(deployment.Commit);
            Assert.That(File.ReadAllText(Path.Combine(MaterialsDirectoryOf(name), "data.txt")), Is.EqualTo("old"));
            Assert.That(_repository.ExistsPackage(name, "2.0.0"), Is.False);
        }
        Assert.That(Directory.GetDirectories(Helper.AppRoot, ".data-install-*"), Is.Empty);
    }

    [Test]
    public void CancellationAfterPublication_DoesNotRevertACommittedDeployment()
    {
        const string name = "Beutl.Package.DataTest.CancelCommitted";
        LocalPackage package = CreateDataPackage(name, PackageKinds.MaterialTag, ("materials/data.txt", "committed"));
        using var cancellation = new CancellationTokenSource();
        using (var deployment = _installer.PrepareDataPackage(package, cancellation.Token))
        {
            deployment.Commit();
            cancellation.Cancel();
            _repository.UpgradePackagesAndDeferNotifications(new PackageIdentity(name, NuGetVersion.Parse("1.0.0")))();
        }
        Assert.That(File.ReadAllText(Path.Combine(MaterialsDirectoryOf(name), "data.txt")), Is.EqualTo("committed"));
        Assert.That(_repository.ExistsPackage(name, "1.0.0"), Is.True);
    }

    [TestCase("{")]
    [TestCase("null")]
    [TestCase("{}")]
    [TestCase("[]")]
    [TestCase("directory")]
    public void InvalidOwnerMarker_DoesNotAuthorizeLegacyReplacementOrDeletion(string contents)
    {
        const string name = "Beutl.Package.DataTest.InvalidOwner";
        LocalPackage package = CreateDataPackage(name, PackageKinds.MaterialTag, ("materials/new.txt", "package"));
        WriteNuspec(package, PackageKinds.MaterialTag);
        _repository.UpgradePackagesAndDeferNotifications(new PackageIdentity(name, NuGetVersion.Parse("1.0.0")))();
        string directory = MaterialsDirectoryOf(name);
        Directory.CreateDirectory(directory);
        string userFile = Path.Combine(directory, "mine.txt");
        File.WriteAllText(userFile, "user data");
        string marker = Path.Combine(directory, ".beutl-package-owner");
        if (contents == "directory")
            Directory.CreateDirectory(marker);
        else
            File.WriteAllText(marker, contents);

        Assert.Throws<IOException>(() => _installer.InstallDataPackage(package));
        Assert.That(_installer.UninstallDataPackage(name), Is.True);
        Assert.That(File.ReadAllText(userFile), Is.EqualTo("user data"));

        // Only actual absence enables the legacy fallback.
        if (contents == "directory")
            Directory.Delete(marker);
        else
            File.Delete(marker);
        Assert.DoesNotThrow(() => _installer.InstallDataPackage(package));
        Assert.That(File.Exists(userFile), Is.False);
        Assert.That(File.ReadAllText(Path.Combine(directory, "new.txt")), Is.EqualTo("package"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void FailedPayloadRepair_PreservesRetryStateAndProcessesOtherPackages(bool clean)
    {
        const string name = "Beutl.Package.DataTest.RepairFailure";
        var oldId = new PackageIdentity(name, NuGetVersion.Parse("1.0.0"));
        var newId = new PackageIdentity(name, NuGetVersion.Parse("2.0.0"));
        LocalPackage old = CreateDataPackage(name, PackageKinds.MaterialTag, "1.0.0", [("materials/item.txt", "old")]);
        LocalPackage current = CreateDataPackage(
            name,
            PackageKinds.MaterialTag,
            "2.0.0",
            [("materials/item.txt", "new")]
        );
        WriteNuspec(old, PackageKinds.MaterialTag);
        LocalPackage other = CreateDataPackage(
            name + ".Other",
            PackageKinds.MaterialTag,
            ("materials/other.txt", "other")
        );
        var otherId = new PackageIdentity(other.Name, NuGetVersion.Parse(other.Version));
        RestoreRegistrations(oldId, newId, otherId);
        _installer.InstallDataPackage(current);
        _installer.InstallDataPackage(other);
        PackageIdentity[] removed = [newId, otherId];
        IReadOnlyList<string> failures;
        using (
            var blocked = new FileStream(
                Path.Combine(old.InstalledPath!, "materials/item.txt"),
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None
            )
        )
        {
            if (clean)
            {
                var context = new PackageCleanContext(removed, 1);
                _installer.Clean(context, new Progress<double>());
                failures = context.FailedPackages;
            }
            else
            {
                var context = new PackageUninstallContext(newId, current.InstalledPath)
                {
                    UnnecessaryPackages = removed,
                };
                _installer.Uninstall(context, new Progress<double>());
                failures = context.FailedPackages;
            }
        }
        Assert.That(failures, Is.EquivalentTo(new[] { current.InstalledPath }));
        Assert.That(Directory.Exists(current.InstalledPath), Is.True);
        Assert.That(_repository.ExistsPackage(name, "2.0.0"), Is.True);
        Assert.That(File.ReadAllText(Path.Combine(MaterialsDirectoryOf(name), "item.txt")), Is.EqualTo("new"));
        Assert.That(Directory.Exists(other.InstalledPath), Is.False);
        Assert.That(Directory.Exists(MaterialsDirectoryOf(other.Name)), Is.False);
    }

    [Test]
    public void UninstallOldIdentityKeepsCurrentPayload()
    {
        const string name = "Beutl.Package.DataTest.UninstallOld";
        var oldId = new PackageIdentity(name, NuGetVersion.Parse("1.0.0"));
        var newId = new PackageIdentity(name, NuGetVersion.Parse("2.0.0"));
        LocalPackage old = CreateDataPackage(name, [PackageKinds.MaterialTag], "1.0.0", [("materials/a.png", "old")]);
        LocalPackage current = CreateDataPackage(
            name,
            [PackageKinds.MaterialTag],
            "2.0.0",
            [("materials/a.png", "new")]
        );
        _repository.UpgradePackagesAndDeferNotifications(newId)();
        _installer.InstallDataPackage(current);
        _installer.Uninstall(
            new PackageUninstallContext(oldId, old.InstalledPath) { UnnecessaryPackages = [oldId] },
            new Progress<double>()
        );
        Assert.That(_repository.ExistsPackage(newId), Is.True);
        Assert.That(
            File.Exists(Path.Combine(MaterialsDirectoryOf(name), "a.png")),
            Is.True,
            "Current version still owns this material"
        );
    }

    [Test]
    public void FailedInstallKeepsPreviousPayload()
    {
        const string name = "Beutl.Package.DataTest.InstallFailure";
        LocalPackage old = CreateDataPackage(name, [PackageKinds.MaterialTag], "1.0.0", [("materials/a.png", "old")]);
        LocalPackage current = CreateDataPackage(
            name,
            [PackageKinds.MaterialTag],
            "2.0.0",
            [("materials/a.png", "new")]
        );
        _installer.InstallDataPackage(old);
        string unreadable = Path.Combine(current.InstalledPath!, "materials", "a.png");
        using (new FileStream(unreadable, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => _installer.InstallDataPackage(current));
        }
        Assert.That(
            File.Exists(Path.Combine(MaterialsDirectoryOf(name), "a.png")),
            Is.True,
            "Failed update must preserve the installed material"
        );
    }

    [Test]
    public void FailedSecondPayloadPublicationRestoresFirstPayload()
    {
        const string name = "Beutl.Package.DataTest.PublishRollback";
        LocalPackage old = CreateDataPackage(name, PackageKinds.MaterialTag, ("materials/a.png", "old"));
        _installer.InstallDataPackage(old);
        LocalPackage current = CreateDataPackage(
            name,
            [PackageKinds.MaterialTag, PackageKinds.TemplateTag],
            "2.0.0",
            [("materials/a.png", "new"), ("templates/title.json", "new")]
        );
        string obstruction = TemplatesDirectoryOf(name);
        Directory.CreateDirectory(Path.GetDirectoryName(obstruction)!);
        File.WriteAllText(obstruction, "existing file");
        try
        {
            Assert.Throws<IOException>(() => _installer.InstallDataPackage(current));
            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllText(Path.Combine(MaterialsDirectoryOf(name), "a.png")), Is.EqualTo("old"));
                Assert.That(File.ReadAllText(obstruction), Is.EqualTo("existing file"));
                Assert.That(
                    Directory.GetDirectories(BeutlEnvironment.GetHomeDirectoryPath(), ".data-install-*"),
                    Is.Empty
                );
            });
        }
        finally
        {
            File.Delete(obstruction);
        }
    }

    [Test]
    public void FailedSecondPayloadStagingKeepsBothPreviousPayloads()
    {
        const string name = "Beutl.Package.DataTest.StageRollback";
        string[] tags = [PackageKinds.MaterialTag, PackageKinds.TemplateTag];
        LocalPackage old = CreateDataPackage(
            name,
            tags,
            "1.0.0",
            [("materials/a.png", "old"), ("templates/title.json", "old")]
        );
        _installer.InstallDataPackage(old);
        LocalPackage current = CreateDataPackage(
            name,
            tags,
            "2.0.0",
            [("materials/a.png", "new"), ("templates/title.json", "new")]
        );
        using (
            new FileStream(
                Path.Combine(current.InstalledPath!, "templates", "title.json"),
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None
            )
        )
            Assert.Throws<IOException>(() => _installer.InstallDataPackage(current));
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(Path.Combine(MaterialsDirectoryOf(name), "a.png")), Is.EqualTo("old"));
            Assert.That(File.ReadAllText(Path.Combine(TemplatesDirectoryOf(name), "title.json")), Is.EqualTo("old"));
        });
    }

    [Test]
    public void MaterialInstallAndUninstall_PreserveUnownedTemplateDirectory()
    {
        const string name = "Beutl.Package.DataTest.Unowned";
        LocalPackage package = CreateDataPackage(name, PackageKinds.MaterialTag, ("materials/a.png", "package"));
        string userDirectory = TemplatesDirectoryOf(name);
        Directory.CreateDirectory(userDirectory);
        string userFile = Path.Combine(userDirectory, "mine.json");
        File.WriteAllText(userFile, "user template");
        _installer.InstallDataPackage(package);
        Assert.That(File.ReadAllText(userFile), Is.EqualTo("user template"));
        _installer.UninstallDataPackage(name);
        Assert.That(File.ReadAllText(userFile), Is.EqualTo("user template"));
    }

    [TestCase("2.0.0", false)]
    [TestCase("2.0", false)]
    [TestCase("2.0.0", true)]
    public void RemovingPublishedVersion_RestoresSurvivingVersionPayload(string ownerVersion, bool missingSurvivor)
    {
        const string name = "Beutl.Package.DataTest.Downgrade";
        var oldId = new PackageIdentity(name, NuGetVersion.Parse("1.0.0"));
        var newId = new PackageIdentity(name, NuGetVersion.Parse("2.0.0"));
        LocalPackage old = CreateDataPackage(name, [PackageKinds.MaterialTag], "1.0.0", [("materials/a.png", "old")]);
        LocalPackage current = CreateDataPackage(
            name,
            [PackageKinds.MaterialTag],
            "2.0.0",
            [("materials/a.png", "new")]
        );
        WriteNuspec(old, PackageKinds.MaterialTag);
        RestoreRegistrations(oldId, newId);
        _installer.InstallDataPackage(current);
        File.WriteAllText(
            Path.Combine(MaterialsDirectoryOf(name), ".beutl-package-owner"),
            System.Text.Json.JsonSerializer.Serialize(new { Name = name, Version = ownerVersion })
        );
        if (missingSurvivor)
            Directory.Delete(old.InstalledPath!, true);
        _installer.Uninstall(
            new PackageUninstallContext(newId, current.InstalledPath) { UnnecessaryPackages = [newId] },
            new Progress<double>()
        );
        if (missingSurvivor)
            Assert.That(Directory.Exists(MaterialsDirectoryOf(name)), Is.False);
        else
            Assert.That(File.ReadAllText(Path.Combine(MaterialsDirectoryOf(name), "a.png")), Is.EqualTo("old"));
    }

    [Test]
    public void RemovingPublishedVersion_ReportsFailure_WhileTheOwnerFileCannotBeRead()
    {
        const string name = "Beutl.Package.DataTest.DowngradeRetry";
        var oldId = new PackageIdentity(name, NuGetVersion.Parse("1.0.0"));
        var newId = new PackageIdentity(name, NuGetVersion.Parse("2.0.0"));
        LocalPackage old = CreateDataPackage(name, [PackageKinds.MaterialTag], "1.0.0", [("materials/a.png", "old")]);
        LocalPackage current = CreateDataPackage(
            name,
            [PackageKinds.MaterialTag],
            "2.0.0",
            [("materials/a.png", "new")]
        );
        WriteNuspec(old, PackageKinds.MaterialTag);
        RestoreRegistrations(oldId, newId);
        _installer.InstallDataPackage(current);
        string payload = Path.Combine(MaterialsDirectoryOf(name), "a.png");

        using (HoldOwnerFile(MaterialsDirectoryOf(name)))
            Assert.That(RemovePackage(false, newId, current.InstalledPath!, 0), Is.Not.Empty);
        Assert.Multiple(() =>
        {
            Assert.That(_repository.ExistsPackage(newId), Is.True);
            Assert.That(File.ReadAllText(payload), Is.EqualTo("new"));
        });

        Assert.That(RemovePackage(false, newId, current.InstalledPath!, 0), Is.Empty);
        Assert.That(File.ReadAllText(payload), Is.EqualTo("old"));
    }

    [TestCase(new[] { PackageKinds.MaterialTag }, PackageKind.Material)]
    [TestCase(new[] { "fonts", PackageKinds.TemplateTag }, PackageKind.Template)]
    [TestCase(new[] { "blur", "effect" }, PackageKind.Extension)]
    // LocalPackage yields [""] for a nuspec with no <tags> element.
    [TestCase(new[] { "" }, PackageKind.Extension)]
    [TestCase(null, PackageKind.Extension)]
    // "material" is an ordinary tag plenty of unrelated packages carry (e.g. Material
    // Design themes), so only the prefixed marker classifies a package.
    [TestCase(new[] { "material", "design", "theme" }, PackageKind.Extension)]
    [TestCase(new[] { PackageKinds.TemplateTag, PackageKinds.MaterialTag }, PackageKind.Both)]
    public void GetPackageKind_ReadsTheReservedTags(string[]? tags, PackageKind expected)
    {
        Assert.That(tags.GetPackageKind(), Is.EqualTo(expected));
    }

    [Test]
    public void VisibleTags_DropsOnlyTheReservedTags()
    {
        Assert.That(
            new[] { PackageKinds.MaterialTag, "fonts", "cc0" }.VisibleTags(),
            Is.EqualTo(new[] { "fonts", "cc0" })
        );
    }

    [Test]
    public void ToQueryValue_MatchesTheServerVocabulary()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PackageKindFilter.All.ToQueryValue(), Is.EqualTo("all"));
            Assert.That(PackageKindFilter.Extension.ToQueryValue(), Is.EqualTo("extension"));
            Assert.That(PackageKindFilter.Material.ToQueryValue(), Is.EqualTo("material"));
            Assert.That(PackageKindFilter.Template.ToQueryValue(), Is.EqualTo("template"));
        });
    }

    [Test]
    public void InstallDataPackage_CopiesTemplatesIntoTheWatchedDirectory()
    {
        LocalPackage package = CreateDataPackage(
            "Beutl.Package.DataTest.Templates",
            PackageKinds.TemplateTag,
            ("templates/title.json", "{}"),
            ("templates/lower-thirds/name.json", "{}")
        );

        _installer.InstallDataPackage(package);

        string root = TemplatesDirectoryOf(package.Name);
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(root, "title.json")), Is.True);
            Assert.That(
                File.Exists(Path.Combine(root, "lower-thirds", "name.json")),
                Is.True,
                "nested template files must survive the copy"
            );
        });
    }

    [Test]
    public void InstallDataPackage_CopiesMaterialsRecursively()
    {
        LocalPackage package = CreateDataPackage(
            "Beutl.Package.DataTest.Materials",
            PackageKinds.MaterialTag,
            ("materials/logo.png", "png"),
            ("materials/audio/sting.wav", "wav")
        );

        _installer.InstallDataPackage(package);

        string root = MaterialsDirectoryOf(package.Name);
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(root, "logo.png")), Is.True);
            Assert.That(File.Exists(Path.Combine(root, "audio", "sting.wav")), Is.True);
            Assert.That(
                Directory.Exists(TemplatesDirectoryOf(package.Name)),
                Is.False,
                "a material package must not create a templates directory"
            );
        });
    }

    [Test]
    public void InstallDataPackage_CopiesBothPayloads_WhenBothKindsAreTagged()
    {
        LocalPackage package = CreateDataPackage(
            "Beutl.Package.DataTest.Both",
            [PackageKinds.MaterialTag, PackageKinds.TemplateTag],
            "1.0.0",
            [("materials/logo.png", "png"), ("templates/title.json", "{}")]
        );

        _installer.InstallDataPackage(package);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(MaterialsDirectoryOf(package.Name), "logo.png")), Is.True);
            Assert.That(File.Exists(Path.Combine(TemplatesDirectoryOf(package.Name), "title.json")), Is.True);
        });
    }

    [Test]
    public void InstallDataPackage_DropsFilesTheNewVersionNoLongerShips()
    {
        const string Name = "Beutl.Package.DataTest.Update";
        LocalPackage first = CreateDataPackage(
            Name,
            PackageKinds.TemplateTag,
            ("templates/old.json", "{}"),
            ("templates/kept.json", "{}")
        );
        _installer.InstallDataPackage(first);

        LocalPackage second = CreateDataPackage(
            Name,
            PackageKinds.TemplateTag,
            version: "2.0.0",
            files: [("templates/kept.json", "{ \"v\": 2 }")]
        );
        _installer.InstallDataPackage(second);

        string root = TemplatesDirectoryOf(Name);
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(root, "old.json")), Is.False);
            Assert.That(File.ReadAllText(Path.Combine(root, "kept.json")), Is.EqualTo("{ \"v\": 2 }"));
        });
    }

    [TestCase("materials", "templates")]
    [TestCase("templates", "materials")]
    public void UpgradeWithOmittedEnabledPayload_PreservesItsInstalledContents(string omitted, string updated)
    {
        const string name = "Beutl.Package.DataTest.OmittedPayload";
        string[] tags = [PackageKinds.MaterialTag, PackageKinds.TemplateTag];
        LocalPackage old = CreateDataPackage(
            name,
            tags,
            "1.0.0",
            [("materials/item.txt", "old"), ("templates/item.txt", "old")]
        );
        LocalPackage next = CreateDataPackage(name, tags, "2.0.0", [(updated + "/item.txt", "new")]);
        _installer.InstallDataPackage(old);
        string kept = omitted == "materials" ? MaterialsDirectoryOf(name) : TemplatesDirectoryOf(name);
        byte[] marker = File.ReadAllBytes(Path.Combine(kept, ".beutl-package-owner"));

        _installer.InstallDataPackage(next);

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(Path.Combine(kept, "item.txt")), Is.EqualTo("old"));
            Assert.That(File.ReadAllBytes(Path.Combine(kept, ".beutl-package-owner")), Is.EqualTo(marker));
            string replaced = updated == "materials" ? MaterialsDirectoryOf(name) : TemplatesDirectoryOf(name);
            Assert.That(File.ReadAllText(Path.Combine(replaced, "item.txt")), Is.EqualTo("new"));
        });
        Assert.That(_installer.UninstallDataPackage(name), Is.True);
        Assert.That(Directory.Exists(kept), Is.False, "Preserved data must remain owned and removable.");
    }

    [Test]
    public void InstallDataPackage_LeavesNothingBehind_WhenThePackageShipsNoPayload()
    {
        LocalPackage package = CreateDataPackage("Beutl.Package.DataTest.Empty", PackageKinds.MaterialTag);

        Assert.DoesNotThrow(() => _installer.InstallDataPackage(package));

        Assert.That(Directory.Exists(MaterialsDirectoryOf(package.Name)), Is.False);
    }

    [Test]
    public void InstallDataPackage_Rejects_AnExtensionPackage()
    {
        LocalPackage package = CreateDataPackage(
            "Beutl.Package.DataTest.Extension",
            tag: "effects",
            files: [("templates/a.json", "{}")]
        );

        Assert.Throws<ArgumentException>(() => _installer.InstallDataPackage(package));
    }

    [Test]
    public void UninstallDataPackage_RemovesBothPayloadDirectories()
    {
        const string Name = "Beutl.Package.DataTest.Uninstall";
        LocalPackage templates = CreateDataPackage(
            Name,
            [PackageKinds.TemplateTag, PackageKinds.MaterialTag],
            "1.0.0",
            [("templates/a.json", "{}"), ("materials/a.png", "image")]
        );
        _installer.InstallDataPackage(templates);

        bool removed = _installer.UninstallDataPackage(Name);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True);
            Assert.That(Directory.Exists(TemplatesDirectoryOf(Name)), Is.False);
            Assert.That(Directory.Exists(MaterialsDirectoryOf(Name)), Is.False);
        });
    }

    [Test]
    public void UninstallDataPackage_Succeeds_WhenThereIsNothingToRemove()
    {
        Assert.That(_installer.UninstallDataPackage("Beutl.Package.DataTest.Absent"), Is.True);
    }

    [Test]
    public void UninstallDataPackage_KeepsReportingFailure_WhileThePayloadCannotBeRemoved([Values] bool holdsOwnerFile)
    {
        const string Name = "Beutl.Package.DataTest.Undeletable";
        LocalPackage materials = CreateDataPackage(Name, PackageKinds.MaterialTag, ("materials/a.png", "png"));
        _installer.InstallDataPackage(materials);

        string payload = MaterialsDirectoryOf(Name);
        using (holdsOwnerFile ? HoldOwnerFile(payload) : BlockDeletion(payload))
        {
            Assert.Multiple(() =>
            {
                // Every attempt must keep reporting failure: the caller drops the
                // package's repository entry — the only record of this payload — as
                // soon as removal reports success.
                Assert.That(_installer.UninstallDataPackage(Name), Is.False);
                Assert.That(_installer.UninstallDataPackage(Name), Is.False);
                Assert.That(Directory.Exists(payload), Is.True);
            });
        }

        Assert.That(_installer.UninstallDataPackage(Name), Is.True);
    }

    // Makes the directory's contents undeletable: on Unix by clearing the parent's write
    // permission, on Windows by holding an exclusive handle on the file inside it.
    private static IDisposable BlockDeletion(string directory)
    {
        string file = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).First();
        if (OperatingSystem.IsWindows())
        {
            return File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None);
        }

        UnixFileMode original = File.GetUnixFileMode(directory);
        File.SetUnixFileMode(directory, original & ~UnixFileMode.UserWrite);
        return new UnixModeRestore(directory, original);
    }

    // As another program does for a moment: nobody else can read which package owns the directory.
    private static FileStream HoldOwnerFile(string directory) =>
        File.Open(Path.Combine(directory, ".beutl-package-owner"), FileMode.Open, FileAccess.Read, FileShare.None);

    [UnsupportedOSPlatform("windows")]
    private sealed class UnixModeRestore(string directory, UnixFileMode mode) : IDisposable
    {
        public void Dispose() => File.SetUnixFileMode(directory, mode);
    }

    [TestCase("..")]
    [TestCase("../evil")]
    [TestCase("")]
    public void UninstallDataPackage_Rejects_ANameThatEscapesTheHomeDirectory(string name)
    {
        Assert.Throws<ArgumentException>(() => _installer.UninstallDataPackage(name));
    }

    [Test]
    public void UninstallDataPackage_WhenRegistryRestoreFailed_KeepsThePayload()
    {
        const string Name = "Beutl.Package.DataTest.BlockedUninstall";
        LocalPackage package = CreateDataPackage(Name, PackageKinds.MaterialTag, "1.0.0", [("materials/a.png", "x")]);
        _installer.InstallDataPackage(package);
        File.WriteAllText(Path.Combine(Helper.AppRoot, "installedPackages.json"), "{ this is not a package array");
        ReloadRepository();

        bool removed = _installer.UninstallDataPackage(Name);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.False);
            Assert.That(Directory.Exists(MaterialsDirectoryOf(Name)), Is.True);
            Assert.That(File.Exists(Path.Combine(MaterialsDirectoryOf(Name), "a.png")), Is.True);
        });
    }

    [Test]
    public void Clean_KeepsThePayload_WhenANewerIdentityOfTheSameIdSurvives()
    {
        // An update cleans the old identity while the new one keeps the payload
        // directory, which is keyed by package id alone.
        const string Name = "Beutl.Package.DataTest.CleanUpdate";
        var oldIdentity = new PackageIdentity(Name, NuGetVersion.Parse("1.0.0"));
        var newIdentity = new PackageIdentity(Name, NuGetVersion.Parse("2.0.0"));
        LocalPackage old = CreateDataPackage(Name, [PackageKinds.MaterialTag], "1.0.0", [("materials/a.png", "old")]);
        LocalPackage current = CreateDataPackage(
            Name,
            [PackageKinds.MaterialTag],
            "2.0.0",
            [("materials/a.png", "new")]
        );
        _installer.InstallDataPackage(current);
        _repository.UpgradePackagesAndDeferNotifications(newIdentity)();

        _installer.Clean(new PackageCleanContext([oldIdentity], 0), new Progress<double>());

        Assert.Multiple(() =>
        {
            Assert.That(Directory.Exists(MaterialsDirectoryOf(Name)), Is.True);
            Assert.That(File.ReadAllText(Path.Combine(MaterialsDirectoryOf(Name), "a.png")), Is.EqualTo("new"));
            Assert.That(Directory.Exists(old.InstalledPath!), Is.False);
        });
    }

    [Test]
    public void PayloadDeletionFailure_KeepsTheExtractedPackageForARetry(
        [Values] bool clean,
        [Values] bool holdsOwnerFile
    )
    {
        // PrepareForClean rediscovers candidates from extracted package directories, and
        // UninstallViewModel keys its failure state off FailedPackages, so a payload that
        // could not be deleted has to be reported and leave everything needed to retry.
        const string Name = "Beutl.Package.DataTest.RemovalRetry";
        var identity = new PackageIdentity(Name, NuGetVersion.Parse("1.0.0"));
        LocalPackage package = CreateDataPackage(Name, [PackageKinds.MaterialTag], "1.0.0", [("materials/a.png", "x")]);
        _installer.InstallDataPackage(package);
        _repository.UpgradePackagesAndDeferNotifications(identity)();

        IReadOnlyList<string> failures;
        string payload = MaterialsDirectoryOf(Name);
        using (holdsOwnerFile ? HoldOwnerFile(payload) : BlockDeletion(payload))
        {
            failures = RemovePackage(clean, identity, package.InstalledPath!, 0);
        }

        Assert.Multiple(() =>
        {
            Assert.That(failures, Is.Not.Empty);
            Assert.That(Directory.Exists(package.InstalledPath), Is.True);
            Assert.That(_repository.ExistsPackage(identity), Is.True);
            Assert.That(Directory.Exists(MaterialsDirectoryOf(Name)), Is.True);
        });

        RemovePackage(clean, identity, package.InstalledPath!, 0);

        Assert.Multiple(() =>
        {
            Assert.That(Directory.Exists(MaterialsDirectoryOf(Name)), Is.False);
            Assert.That(Directory.Exists(package.InstalledPath), Is.False);
            Assert.That(_repository.ExistsPackage(identity), Is.False);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Removal_RemovesThePayloadDirectory_WhenTheLastIdentityGoes(bool clean)
    {
        var identity = new PackageIdentity("Beutl.Package.DataTest.FullRemoval", NuGetVersion.Parse("1.0.0"));
        LocalPackage package = CreateDataPackage(identity.Id, PackageKinds.MaterialTag, ("materials/logo.png", "png"));
        _installer.InstallDataPackage(package);
        _repository.UpgradePackagesAndDeferNotifications(identity)();

        RemovePackage(clean, identity, package.InstalledPath!, 1);

        Assert.Multiple(() =>
        {
            Assert.That(Directory.Exists(MaterialsDirectoryOf(identity.Id)), Is.False);
            Assert.That(Directory.Exists(package.InstalledPath), Is.False);
            Assert.That(_repository.ExistsPackage(identity), Is.False);
        });
    }

    [Test]
    public void Uninstall_RemovesThePayload_EvenWhenTheExtractedPackageIsGone()
    {
        var identity = new PackageIdentity("Beutl.Package.DataTest.Orphan", NuGetVersion.Parse("1.0.0"));
        LocalPackage package = CreateDataPackage(identity.Id, PackageKinds.TemplateTag, ("templates/a.json", "{}"));
        _installer.InstallDataPackage(package);
        _repository.UpgradePackagesAndDeferNotifications(identity)();

        string installedPath = package.InstalledPath;
        Directory.Delete(installedPath, recursive: true);

        _installer.Uninstall(
            new PackageUninstallContext(identity, installedPath) { UnnecessaryPackages = [identity] },
            new Progress<double>()
        );

        Assert.That(Directory.Exists(TemplatesDirectoryOf(identity.Id)), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void MissingLegacyMetadata_PreservesRegistrationAndReportsFailureUntilRepair(bool clean)
    {
        const string name = "Beutl.Package.DataTest.MissingLegacyMetadata";
        var identity = new PackageIdentity(name, NuGetVersion.Parse("1.0.0"));
        LocalPackage package = CreateDataPackage(
            name,
            [PackageKinds.MaterialTag, PackageKinds.TemplateTag],
            "1.0.0",
            [("materials/item.txt", "material"), ("templates/item.json", "template")]
        );
        _repository.UpgradePackagesAndDeferNotifications(identity)();
        _installer.InstallDataPackage(package);
        File.Delete(Path.Combine(MaterialsDirectoryOf(name), ".beutl-package-owner"));
        File.Delete(Path.Combine(TemplatesDirectoryOf(name), ".beutl-package-owner"));
        string installedPath = package.InstalledPath!;
        Directory.Delete(installedPath, true);

        LocalPackage other = CreateDataPackage(
            name + ".Other",
            PackageKinds.MaterialTag,
            ("materials/other.txt", "other")
        );
        var otherIdentity = new PackageIdentity(other.Name, NuGetVersion.Parse(other.Version));
        _repository.UpgradePackagesAndDeferNotifications(otherIdentity)();
        _installer.InstallDataPackage(other);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            IReadOnlyList<string> failures = Remove([identity, otherIdentity]);
            Assert.Multiple(() =>
            {
                Assert.That(failures, Is.EqualTo(new[] { installedPath }));
                Assert.That(_repository.ExistsPackage(identity), Is.True);
                Assert.That(
                    File.ReadAllText(Path.Combine(MaterialsDirectoryOf(name), "item.txt")),
                    Is.EqualTo("material")
                );
                Assert.That(
                    File.ReadAllText(Path.Combine(TemplatesDirectoryOf(name), "item.json")),
                    Is.EqualTo("template")
                );
                Assert.That(_repository.ExistsPackage(otherIdentity), Is.False);
                Assert.That(Directory.Exists(MaterialsDirectoryOf(other.Name)), Is.False);
            });
        }

        // Restoring the installed metadata supplies proof of ownership for the legacy directories.
        Directory.CreateDirectory(installedPath);
        WriteNuspec(package, $"{PackageKinds.MaterialTag} {PackageKinds.TemplateTag}");
        File.WriteAllText(Path.Combine(installedPath, name + ".1.0.0.nupkg"), "");
        Assert.That(Remove([identity]), Is.Empty);
        Assert.Multiple(() =>
        {
            Assert.That(_repository.ExistsPackage(identity), Is.False);
            Assert.That(Directory.Exists(MaterialsDirectoryOf(name)), Is.False);
            Assert.That(Directory.Exists(TemplatesDirectoryOf(name)), Is.False);
        });

        IReadOnlyList<string> Remove(PackageIdentity[] identities)
        {
            if (clean)
            {
                var context = new PackageCleanContext(identities, 1);
                _installer.Clean(context, new Progress<double>());
                return context.FailedPackages;
            }
            else
            {
                var context = new PackageUninstallContext(identity, installedPath)
                {
                    UnnecessaryPackages = identities,
                    SizeToBeReleased = 1,
                };
                _installer.Uninstall(context, new Progress<double>());
                return context.FailedPackages;
            }
        }
    }

    [Test]
    public void TypeChange_DoesNotForgetAPayloadWhoseOwnerIsUnknown([Values] bool holdsOwnerFile)
    {
        const string name = "Beutl.Package.DataTest.LegacyTypeChange";
        var oldIdentity = new PackageIdentity(name, NuGetVersion.Parse("1.0.0"));
        var newIdentity = new PackageIdentity(name, NuGetVersion.Parse("2.0.0"));
        LocalPackage old = CreateDataPackage(name, PackageKinds.MaterialTag, ("materials/item.txt", "legacy"));
        _repository.UpgradePackagesAndDeferNotifications(oldIdentity)();
        _installer.InstallDataPackage(old);
        using FileStream? held = holdsOwnerFile ? HoldOwnerFile(MaterialsDirectoryOf(name)) : null;
        if (!holdsOwnerFile)
        {
            File.Delete(Path.Combine(MaterialsDirectoryOf(name), ".beutl-package-owner"));
            Directory.Delete(old.InstalledPath!, true);
        }

        LocalPackage extension = CreateDataPackage(name, "effects", "2.0.0", []);
        using var deployment = _installer.PrepareDataPackage(extension, CancellationToken.None);
        Assert.Throws<IOException>(() =>
            deployment.Commit(() => _repository.UpgradePackagesAndDeferNotifications(newIdentity)())
        );
        Assert.Multiple(() =>
        {
            Assert.That(_repository.ExistsPackage(oldIdentity), Is.True);
            Assert.That(_repository.ExistsPackage(newIdentity), Is.False);
            Assert.That(File.ReadAllText(Path.Combine(MaterialsDirectoryOf(name), "item.txt")), Is.EqualTo("legacy"));
        });
    }

    private static string TemplatesDirectoryOf(string packageName)
    {
        return Path.Combine(BeutlEnvironment.GetTemplatesDirectoryPath(), packageName);
    }

    private static string MaterialsDirectoryOf(string packageName)
    {
        return Path.Combine(BeutlEnvironment.GetMaterialsDirectoryPath(), packageName);
    }

    private static void WriteNuspec(LocalPackage package, string tags) =>
        File.WriteAllText(
            Path.Combine(package.InstalledPath!, package.Name + ".nuspec"),
            $"<package><metadata><id>{package.Name}</id><version>{package.Version}</version><authors>tests</authors><description>tests</description><tags>{tags}</tags></metadata></package>"
        );

    private LocalPackage CreateDataPackage(
        string name,
        string tag,
        params (string RelativePath, string Content)[] files
    )
    {
        return CreateDataPackage(name, tag, "1.0.0", files);
    }

    private LocalPackage CreateDataPackage(
        string name,
        string tag,
        string version,
        (string RelativePath, string Content)[] files
    )
    {
        return CreateDataPackage(name, [tag], version, files);
    }

    private LocalPackage CreateDataPackage(
        string name,
        string[] tags,
        string version,
        (string RelativePath, string Content)[] files
    )
    {
        string directory = Path.Combine(Helper.InstallPath, $"{name}.{version}");
        Directory.CreateDirectory(directory);
        Track(directory);
        Track(TemplatesDirectoryOf(name));
        Track(MaterialsDirectoryOf(name));

        foreach ((string relativePath, string content) in files)
        {
            string file = Path.Combine(directory, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }

        // GetInstalledPath keys off the package's .nupkg, so InstalledPackageRepository
        // cannot register the identity without one.
        File.WriteAllText(Path.Combine(directory, $"{name}.{version}.nupkg"), "");

        return new LocalPackage
        {
            Name = name,
            Version = version,
            Tags = [.. tags],
            InstalledPath = directory,
        };
    }
}
