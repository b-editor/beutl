using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Editor.VersionControl;
using Beutl.Services;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class SharedMediaFolderServiceTests
{
    [AvaloniaTest]
    public void Add_names_a_folder_after_itself_reuses_its_name_and_numbers_a_clash()
    {
        string work = Directory.CreateTempSubdirectory("beutl-shared-add-").FullName;
        try
        {
            string first = Directory.CreateDirectory(Path.Combine(work, "a", "footage")).FullName;
            string second = Directory.CreateDirectory(Path.Combine(work, "b", "footage")).FullName;
            string third = Directory.CreateDirectory(Path.Combine(work, "c", "footage")).FullName;
            var config = new EditorConfig();
            using var service = new SharedMediaFolderService(config);

            string firstName = service.Add(first);
            string repeated = service.Add(first + Path.DirectorySeparatorChar);
            string secondName = service.Add(second);
            string thirdName = service.Add(third);

            Assert.Multiple(() =>
            {
                Assert.That(firstName, Is.EqualTo("footage"));
                Assert.That(repeated, Is.EqualTo("footage"));
                Assert.That(secondName, Is.EqualTo("footage 2"));
                Assert.That(thirdName, Is.EqualTo("footage 3"));
                Assert.That(service.Current.Locations["footage"], Is.EqualTo(Path.TrimEndingDirectorySeparator(first)));
                Assert.That(service.Current.Locations["footage 2"], Is.EqualTo(Path.TrimEndingDirectorySeparator(second)));
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public void Add_replaces_refused_characters_and_trims_a_trailing_dot_or_space()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("A folder name ending in a dot or holding ':' or '*' cannot be made on Windows.");
        string work = Directory.CreateTempSubdirectory("beutl-shared-sanitize-").FullName;
        try
        {
            var config = new EditorConfig();
            var service = new SharedMediaFolderService(config);

            string replaced = service.Add(Path.Combine(work, "foot:age*."));
            string trimmed = service.Add(Path.Combine(work, "name "));

            Assert.Multiple(() =>
            {
                Assert.That(replaced, Is.EqualTo("foot_age_"));
                Assert.That(trimmed, Is.EqualTo("name"));
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public void Changed_carries_previous_and_current_maps_and_Remove_rebuilds_the_current_one()
    {
        var config = new EditorConfig();
        using var service = new SharedMediaFolderService(config);
        var changes = new List<SharedMediaFoldersChangedEventArgs>();
        service.Changed += (_, e) => changes.Add(e);
        string folderA = Path.Combine(Path.GetTempPath(), "beutl-shared-event-a");
        string folderB = Path.Combine(Path.GetTempPath(), "beutl-shared-event-b");

        service.SetLocation("footage", folderA);
        service.SetLocation("footage", folderB);
        service.Remove("footage");

        Assert.Multiple(() =>
        {
            Assert.That(changes, Has.Count.EqualTo(3));
            Assert.That(changes[0].Previous.Locations, Is.Empty);
            Assert.That(changes[0].Current.Locations["footage"], Is.EqualTo(Path.TrimEndingDirectorySeparator(folderA)));
            Assert.That(changes[1].Previous.Locations["footage"], Is.EqualTo(Path.TrimEndingDirectorySeparator(folderA)));
            Assert.That(changes[1].Current.Locations["footage"], Is.EqualTo(Path.TrimEndingDirectorySeparator(folderB)));
            Assert.That(changes[2].Previous.Locations["footage"], Is.EqualTo(Path.TrimEndingDirectorySeparator(folderB)));
            Assert.That(changes[2].Current.Locations, Is.Empty);
            Assert.That(service.Current.Locations, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task A_named_folder_that_is_a_repository_top_gets_its_remote_and_raises_Changed_once()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-remote-").FullName;
        try
        {
            string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            await GitTestSupport.RunGitAsync(gitPath, footage, "init");
            var config = new EditorConfig();
            config.SharedMediaFolders["footage"] = footage;
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath));
            await service.RefreshRemotesAsync(CancellationToken.None);
            var changes = new List<SharedMediaFoldersChangedEventArgs>();
            service.Changed += (_, e) => changes.Add(e);
            await GitTestSupport.RunGitAsync(
                gitPath,
                footage,
                "remote",
                "add",
                "origin",
                "https://example.com/media.git");

            await service.RefreshRemotesAsync(CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(service.Current.GetRemote("footage"),
                    Is.EqualTo("https://example.com/media.git"));
                Assert.That(changes, Has.Count.EqualTo(1));
                Assert.That(changes[0].Previous.Locations, Is.EqualTo(changes[0].Current.Locations));
                Assert.That(changes[0].Current.Locations["footage"],
                    Is.EqualTo(Path.TrimEndingDirectorySeparator(footage)));
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task A_folder_inside_another_work_tree_and_a_plain_folder_get_no_remote()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-nested-").FullName;
        try
        {
            string outer = Directory.CreateDirectory(Path.Combine(work, "outer")).FullName;
            await GitTestSupport.RunGitAsync(gitPath, outer, "init");
            await GitTestSupport.RunGitAsync(
                gitPath,
                outer,
                "remote",
                "add",
                "origin",
                "https://example.com/outer.git");
            string nested = Directory.CreateDirectory(Path.Combine(outer, "nested")).FullName;
            string plain = Directory.CreateDirectory(Path.Combine(work, "plain")).FullName;
            var config = new EditorConfig();
            config.SharedMediaFolders["nested"] = nested;
            config.SharedMediaFolders["plain"] = plain;
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath));

            await service.RefreshRemotesAsync(CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(service.Current.GetRemote("nested"), Is.Null);
                Assert.That(service.Current.GetRemote("plain"), Is.Null);
                Assert.That(service.Current.Remotes, Is.Empty);
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task A_subfolder_of_the_default_root_that_is_a_repository_top_gets_its_remote()
    {
        using var gitEnvironment = new IsolatedGitEnvironment();
        string gitPath = GitTestSupport.FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-default-").FullName;
        try
        {
            string defaultRoot = Path.Combine(work, "default");
            string footage = Directory.CreateDirectory(Path.Combine(defaultRoot, "footage")).FullName;
            await GitTestSupport.RunGitAsync(gitPath, footage, "init");
            await GitTestSupport.RunGitAsync(
                gitPath,
                footage,
                "remote",
                "add",
                "origin",
                "https://example.com/default-footage.git");
            var config = new EditorConfig();
            using var service = new SharedMediaFolderService(config, CreateLocator(gitPath), defaultRoot);

            await service.RefreshRemotesAsync(CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(service.Current.Locations, Is.Empty);
                Assert.That(service.Current.GetRemote("footage"),
                    Is.EqualTo("https://example.com/default-footage.git"));
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static GitInstallationLocator CreateLocator(string gitPath)
        => new(new VersionControlConfig { GitExecutablePath = { Value = gitPath } });
}
