using Avalonia.Headless.NUnit;
using Beutl.Configuration;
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
}
